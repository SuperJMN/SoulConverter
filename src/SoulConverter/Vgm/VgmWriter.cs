using System.Buffers.Binary;
using System.Text;

namespace SoulConverter.Vgm;

/// <summary>
/// Builds a VGM 1.61 log for one chip out of timed register writes. The output keeps to the
/// commands every importer reads: the chip's write command, <c>0x61</c>/<c>0x62</c> waits and
/// <c>0x66</c>. The GD3 tag sits after <c>0x66</c>, where no consumer reads it as a command.
/// </summary>
internal sealed class VgmWriter(SoundChip chip)
{
    public const int NesClockHz = 1789773;
    public const int DmgClockHz = 4194304;
    public const int SnClockHz = 3579545;
    public const int Ym2612ClockHz = 7670454;

    private const int HeaderSize = 0x100;
    private const int MaxWait = 0xFFFF;
    private const int FrameWait60Hz = 735;
    private const int Gd3FieldCount = 11;

    private readonly List<byte> data = [];
    private int sample;
    private int? loopDataOffset;
    private int? loopSample;

    public int Sample => sample;

    public int RegisterWrites { get; private set; }

    public void WaitUntil(int target)
    {
        if (target < sample)
        {
            throw new InvalidOperationException($"A write goes back in time ({target} < {sample}).");
        }

        var samples = target - sample;
        while (samples > 0)
        {
            if (samples == FrameWait60Hz)
            {
                data.Add(0x62);
                break;
            }

            var chunk = Math.Min(samples, MaxWait);
            data.Add(0x61);
            data.Add((byte)(chunk & 0xFF));
            data.Add((byte)(chunk >> 8));
            samples -= chunk;
        }

        sample = target;
    }

    /// <summary>Marks the current position as the loop point.</summary>
    public void MarkLoop()
    {
        loopDataOffset = data.Count;
        loopSample = sample;
    }

    public bool HasLoop => loopDataOffset is not null;

    public void Write(int register, int value)
    {
        switch (chip)
        {
            case SoundChip.Nes2A03:
                if (register is < 0 or > 0x1F)
                {
                    throw new InvalidOperationException($"Register 0x{register:X2} is outside the base NES 2A03 range.");
                }

                data.Add(0xB4);
                data.Add((byte)register);
                break;
            case SoundChip.GameBoyDmg:
                if (!(register is >= 0 and <= 0x16 or >= 0x20 and <= 0x2F))
                {
                    throw new InvalidOperationException(
                        $"Register 0x{register:X2} is outside the importable DMG range (0x00-0x16, 0x20-0x2F).");
                }

                data.Add(0xB3);
                data.Add((byte)register);
                break;
            case SoundChip.Sn76489:
                data.Add(0x50);
                break;
            default:
                throw new InvalidOperationException($"Use the chip-specific write methods for {chip.DisplayName()}.");
        }

        data.Add((byte)value);
        RegisterWrites++;
    }

    public void WriteYm2612(int port, int register, int value)
    {
        if (chip != SoundChip.MegaDriveYm2612)
        {
            throw new InvalidOperationException("YM2612 writes require a Mega Drive target.");
        }

        data.Add(port == 0 ? (byte)0x52 : (byte)0x53);
        data.Add((byte)register);
        data.Add((byte)value);
        RegisterWrites++;
    }

    public void WritePsg(int value)
    {
        if (chip is not (SoundChip.Sn76489 or SoundChip.MegaDriveYm2612))
        {
            throw new InvalidOperationException("SN76489 writes require an SN76489 or Mega Drive target.");
        }

        data.Add(0x50);
        data.Add((byte)value);
        RegisterWrites++;
    }

    public void WritePcmDataBank(ReadOnlySpan<byte> pcm)
    {
        if (chip != SoundChip.MegaDriveYm2612)
        {
            throw new InvalidOperationException("YM2612 PCM data banks require a Mega Drive target.");
        }

        data.Add(0x67);
        data.Add(0x66);
        data.Add(0x00);
        var length = pcm.Length;
        data.Add((byte)(length & 0xFF));
        data.Add((byte)((length >> 8) & 0xFF));
        data.Add((byte)((length >> 16) & 0xFF));
        data.Add((byte)((length >> 24) & 0xFF));
        data.AddRange(pcm);
    }

    /// <summary>Emits a VGM <c>0x67</c> type <c>0xC2</c> NES APU RAM write block placed within <c>$C000-$FFFF</c>.</summary>
    public void WriteNesDmcBlock(int address, ReadOnlySpan<byte> payload)
    {
        if (chip != SoundChip.Nes2A03)
        {
            throw new InvalidOperationException("NES DMC data blocks require a NES 2A03 target.");
        }

        if (address is < 0xC000 or > 0xFFFF || (address & 0x3F) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(address), address, "NES DMC address must be 64-byte aligned within 0xC000-0xFFFF.");
        }

        if (payload.Length == 0 || address + payload.Length > 0x10000)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), payload.Length, "NES DMC block must be non-empty and fit within 0xC000-0xFFFF.");
        }

        data.Add(0x67);
        data.Add(0x66);
        data.Add(0xC2);
        var size = payload.Length + 2;
        data.Add((byte)(size & 0xFF));
        data.Add((byte)((size >> 8) & 0xFF));
        data.Add((byte)((size >> 16) & 0xFF));
        data.Add((byte)((size >> 24) & 0xFF));
        data.Add((byte)(address & 0xFF));
        data.Add((byte)((address >> 8) & 0xFF));
        data.AddRange(payload);
    }

    public void SeekPcmBank(int offset)
    {
        if (chip != SoundChip.MegaDriveYm2612)
        {
            throw new InvalidOperationException("PCM bank seeks require a Mega Drive target.");
        }

        data.Add(0xE0);
        data.Add((byte)(offset & 0xFF));
        data.Add((byte)((offset >> 8) & 0xFF));
        data.Add((byte)((offset >> 16) & 0xFF));
        data.Add((byte)((offset >> 24) & 0xFF));
    }

    /// <summary>Emits a VGM <c>0x80</c>-<c>0x8F</c> command: write one byte from the PCM bank to DAC and wait 0..15 samples.</summary>
    public void WriteDacAndWait(int waitSamples)
    {
        if (chip != SoundChip.MegaDriveYm2612)
        {
            throw new InvalidOperationException("YM2612 DAC commands require a Mega Drive target.");
        }

        if (waitSamples is < 0 or > 15)
        {
            throw new ArgumentOutOfRangeException(nameof(waitSamples), waitSamples, "DAC wait must be between 0 and 15 samples.");
        }

        data.Add((byte)(0x80 | waitSamples));
        sample += waitSamples;
        RegisterWrites++;
    }

    public byte[] Finish(int totalSamples, byte[]? gd3Source, string note, int rateHz = 60)
    {
        totalSamples = Math.Max(totalSamples, sample);
        WaitUntil(totalSamples);
        data.Add(0x66);

        var gd3 = BuildGd3(gd3Source, note);
        var gd3Position = HeaderSize + data.Count;
        var header = new byte[HeaderSize];
        "Vgm "u8.CopyTo(header);
        Put(header, 0x04, gd3Position + gd3.Length - 0x04);
        Put(header, 0x08, 0x00000161);
        Put(header, 0x14, gd3Position - 0x14);
        Put(header, 0x18, totalSamples);
        if (loopDataOffset is { } offset && loopSample is { } loop)
        {
            Put(header, 0x1C, HeaderSize + offset - 0x1C);
            Put(header, 0x20, totalSamples - loop);
        }

        Put(header, 0x24, rateHz);
        Put(header, 0x34, HeaderSize - 0x34);
        switch (chip)
        {
            case SoundChip.Nes2A03:
                Put(header, 0x84, NesClockHz);
                break;
            case SoundChip.GameBoyDmg:
                Put(header, 0x80, DmgClockHz);
                break;
            case SoundChip.Sn76489:
                Put(header, 0x0C, SnClockHz);
                header[0x28] = 0x09; // the Sega PSG's feedback pattern
                header[0x2A] = 16;   // and its 16-bit shift register
                break;
            case SoundChip.MegaDriveYm2612:
                Put(header, 0x0C, SnClockHz);
                Put(header, 0x2C, Ym2612ClockHz);
                header[0x28] = 0x09;
                header[0x2A] = 16;
                break;
        }

        return [.. header, .. data, .. gd3];
    }

    private byte[] BuildGd3(byte[]? source, string note)
    {
        var fields = new string[Gd3FieldCount];
        Array.Fill(fields, string.Empty);
        if (source is { Length: > 0 })
        {
            var parts = Encoding.Unicode.GetString(source).Split('\0');
            for (var index = 0; index < Math.Min(Gd3FieldCount, parts.Length); index++)
            {
                fields[index] = parts[index];
            }
        }

        fields[4] = chip switch
        {
            SoundChip.Nes2A03 => "NES",
            SoundChip.GameBoyDmg => "Game Boy",
            SoundChip.MegaDriveYm2612 => "Sega Mega Drive",
            _ => "Sega Master System",
        };
        fields[5] = string.Empty;
        fields[10] = $"{fields[10]}\n{note}".Trim();

        var body = new List<byte>();
        foreach (var field in fields)
        {
            body.AddRange(Encoding.Unicode.GetBytes(field));
            body.Add(0);
            body.Add(0);
        }

        var tag = new byte[12 + body.Count];
        "Gd3 "u8.CopyTo(tag);
        Put(tag, 4, 0x100);
        Put(tag, 8, body.Count);
        body.CopyTo(tag, 12);
        return tag;
    }

    /// <summary>Standard VGM header rate (<c>0x24</c>) matching a timeline's grid (50 Hz for PAL, 60 Hz otherwise).</summary>
    public static int HeaderRateFor(double tickHz) => Math.Abs(tickHz - 50.0) < 0.5 ? 50 : 60;

    private static void Put(byte[] target, int offset, int value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(target.AsSpan(offset), unchecked((uint)value));
}
