using System.Buffers.Binary;

namespace SoulConverter.Tests.Support;

/// <summary>One register write of a log, at a VGM sample position.</summary>
public readonly record struct Write(int Sample, int Register, int Value);

/// <summary>One chip/DAC command write of a log, including its VGM opcode.</summary>
public readonly record struct CommandWrite(int Sample, int Command, int Register, int Value);

/// <summary>
/// Builds and reads VGM logs for the tests, on its own: nothing here goes through the library, so
/// a test compares what the library wrote with an independent reading of it.
/// </summary>
public static class TestVgm
{
    public const int FrameSamples = 735;
    public const double NesClock = 1789773;
    public const double PsgClock = 3579545;
    public const double Ym2612Clock = 7670454;

    /// <summary>A 2A03 log: one 60 Hz frame per entry, registers as $40xx addresses.</summary>
    public static byte[] Nes(params (int Address, int Value)[][] frames) =>
        Build(0x84, 1789773, frames.Select(frame => frame.SelectMany(write => new byte[] { 0xB4, (byte)(write.Address - 0x4000), (byte)write.Value })), null);

    /// <summary>A DMG log: one 60 Hz frame per entry, registers as $FFxx addresses.</summary>
    public static byte[] Dmg(params (int Address, int Value)[][] frames) => DmgLooping(null, frames);

    public static byte[] DmgLooping(int? loopFrame, params (int Address, int Value)[][] frames) =>
        Build(0x80, 4194304, frames.Select(frame => frame.SelectMany(write => new byte[] { 0xB3, (byte)(write.Address - 0xFF10), (byte)write.Value })), loopFrame);

    /// <summary>An SN76489 log: one 60 Hz frame of PSG bytes per entry.</summary>
    public static byte[] Sn(params int[][] frames) => SnLooping(null, frames);

    public static byte[] SnLooping(int? loopFrame, params int[][] frames) =>
        Build(0x0C, 3579545, frames.Select(frame => frame.SelectMany(value => new byte[] { 0x50, (byte)value })), loopFrame);

    public static byte[] NesLooping(int? loopFrame, params (int Address, int Value)[][] frames) =>
        Build(0x84, 1789773, frames.Select(frame => frame.SelectMany(write => new byte[] { 0xB4, (byte)(write.Address - 0x4000), (byte)write.Value })), loopFrame);

    /// <summary>A Mega Drive (YM2612 + SN76489) log from raw per-frame VGM command bytes.</summary>
    public static byte[] Md(params byte[][] frames) => MdLooping(null, includePsgClock: true, pcmBank: null, frames);

    /// <summary>A Mega Drive log with optional loop frame, optional SN76489 clock, and optional PCM data bank.</summary>
    public static byte[] MdLooping(int? loopFrame, bool includePsgClock, byte[]? pcmBank, params byte[][] frames)
    {
        var commands = new List<byte>();
        if (pcmBank is { Length: > 0 })
        {
            commands.Add(0x67);
            commands.Add(0x66);
            commands.Add(0x00);
            commands.AddRange(BitConverter.GetBytes((uint)pcmBank.Length));
            commands.AddRange(pcmBank);
        }

        var count = 0;
        int? loopOffset = null;
        foreach (var frame in frames)
        {
            if (loopFrame == count)
            {
                loopOffset = commands.Count;
            }

            commands.AddRange(frame);
            commands.Add(0x62);
            count++;
        }

        commands.Add(0x66);
        var header = Header(count);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x2C), (uint)Ym2612Clock);
        if (includePsgClock)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x0C), (uint)PsgClock);
        }

        if (loopOffset is { } offset && loopFrame is { } loop)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x1C), (uint)(header.Length + offset - 0x1C));
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x20), (uint)((count - loop) * FrameSamples));
        }

        return [.. header, .. commands];
    }

    /// <summary>Encodes a YM2612 port 0/1 register write command.</summary>
    public static byte[] Ym(int port, int register, int value) => [port == 0 ? (byte)0x52 : (byte)0x53, (byte)register, (byte)value];

    /// <summary>Encodes an SN76489 data write command.</summary>
    public static byte[] PsgWrite(int value) => [0x50, (byte)value];

    /// <summary>A log whose header declares a clock at <paramref name="clockOffset"/> and whose body is <paramref name="commands"/>.</summary>
    public static byte[] Raw(int clockOffset, params byte[] commands)
    {
        var header = Header(1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(clockOffset), 1_000_000);
        return [.. header, .. commands];
    }

    /// <summary>Every chip write of a log, in order, whatever the chip.</summary>
    public static List<Write> Writes(byte[] vgm)
    {
        var writes = new List<Write>();
        Walk(vgm, (sample, command, register, value) =>
        {
            if (command is 0xB3 or 0xB4 or 0x50 or 0x52 or 0x53)
            {
                writes.Add(new Write(sample, register, value));
            }
        });
        return writes;
    }

    /// <summary>Every chip, seek, and DAC write of a log with its VGM command byte.</summary>
    public static List<CommandWrite> AllWrites(byte[] vgm)
    {
        var writes = new List<CommandWrite>();
        Walk(vgm, (sample, command, register, value) =>
        {
            if (command is 0xB3 or 0xB4 or 0x50 or 0x4F or 0x52 or 0x53 or 0xE0 or (>= 0x80 and <= 0x8F))
            {
                writes.Add(new CommandWrite(sample, command, register, value));
            }
        });
        return writes;
    }

    /// <summary>Extracts the concatenated YM2612 PCM data bank (<c>0x67</c> type <c>0x00</c>).</summary>
    public static byte[] PcmBank(byte[] vgm)
    {
        var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(vgm.AsSpan(0x34)) + 0x34;
        var bank = new List<byte>();
        while (offset < vgm.Length)
        {
            var command = vgm[offset];
            if (command == 0x66)
            {
                break;
            }

            if (command == 0x67)
            {
                var blockType = vgm[offset + 2];
                var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(vgm.AsSpan(offset + 3));
                if (blockType == 0x00)
                {
                    bank.AddRange(vgm.AsSpan(offset + 7, size));
                }

                offset += 7 + size;
                continue;
            }

            offset += command switch
            {
                0xB3 or 0xB4 or 0x52 or 0x53 or 0x61 => 3,
                0x50 or 0x4F => 2,
                0xE0 => 5,
                _ => 1,
            };
        }

        return [.. bank];
    }

    /// <summary>Extracts NES APU RAM write blocks (<c>0x67</c> type <c>0xC2</c>) as (address, payload) pairs.</summary>
    public static List<(int Address, byte[] Payload)> NesDmcBlocks(byte[] vgm)
    {
        var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(vgm.AsSpan(0x34)) + 0x34;
        var blocks = new List<(int, byte[])>();
        while (offset < vgm.Length)
        {
            var command = vgm[offset];
            if (command == 0x66)
            {
                break;
            }

            if (command == 0x67)
            {
                var blockType = vgm[offset + 2];
                var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(vgm.AsSpan(offset + 3));
                if (blockType == 0xC2 && size >= 2)
                {
                    var address = BinaryPrimitives.ReadUInt16LittleEndian(vgm.AsSpan(offset + 7));
                    var payload = vgm.AsSpan(offset + 9, size - 2).ToArray();
                    blocks.Add((address, payload));
                }

                offset += 7 + size;
                continue;
            }

            offset += command switch
            {
                0xB3 or 0xB4 or 0x52 or 0x53 or 0x61 => 3,
                0x50 or 0x4F => 2,
                0xE0 => 5,
                _ => 1,
            };
        }

        return blocks;
    }

    /// <summary>
    /// Independent 2A03 1-bit DPCM decoder for test verification: decodes <paramref name="payload"/>
    /// LSB-first starting from centered level 64 (±2 steps clamped to 0..127), normalized to [-1, 1].
    /// </summary>
    public static double[] DecodeNesDmc(byte[] payload)
    {
        var output = new double[payload.Length * 8];
        var level = 64;
        var cursor = 0;
        foreach (var value in payload)
        {
            for (var bit = 0; bit < 8; bit++)
            {
                if ((value & (1 << bit)) != 0)
                {
                    if (level <= 125)
                    {
                        level += 2;
                    }
                }
                else if (level >= 2)
                {
                    level -= 2;
                }

                output[cursor++] = (level - 64) / 64.0;
            }
        }

        return output;
    }

    /// <summary>Synthetic 8-bit unsigned PCM kick drum (downward-swept sine with exponential decay).</summary>
    public static byte[] SyntheticKickPcm(double rateHz, int length)
    {
        var pcm = new byte[length];
        var phase = 0.0;
        for (var i = 0; i < length; i++)
        {
            var t = i / rateHz;
            var freq = 55.0 + (140.0 * Math.Exp(-t / 0.02));
            phase += 2.0 * Math.PI * freq / rateHz;
            var env = Math.Exp(-t / 0.045);
            pcm[i] = (byte)Math.Clamp((int)Math.Round((Math.Sin(phase) * env * 120.0) + 128.0), 0, 255);
        }

        return pcm;
    }

    /// <summary>Synthetic 8-bit unsigned PCM snare drum (decaying broadband noise).</summary>
    public static byte[] SyntheticSnarePcm(int seed, int length, double decayDivisor = 120.0)
    {
        var rng = new Random(seed);
        var pcm = new byte[length];
        for (var i = 0; i < length; i++)
        {
            var val = ((rng.NextDouble() * 2.0) - 1.0) * Math.Exp(-i / decayDivisor);
            pcm[i] = (byte)Math.Clamp((int)Math.Round((val * 120.0) + 128.0), 0, 255);
        }

        return pcm;
    }

    /// <summary>Synthetic 1-bit NES DPCM pitched tom (downward-swept decaying mid-band drum at rate 15).</summary>
    public static byte[] SyntheticNesDmcTom(int byteLength = 321)
    {
        const double rateHz = NesClock / 54.0;
        var totalBits = byteLength * 8;
        var payload = new byte[byteLength];
        var level = 64.0;
        var phase = 0.0;
        for (var i = 0; i < totalBits; i++)
        {
            var t = i / rateHz;
            var freq = 280.0 + (120.0 * Math.Exp(-t / 0.025));
            phase += (2.0 * Math.PI * freq) / rateHz;
            var target = 64.0 + (50.0 * Math.Exp(-t / 0.045) * Math.Sin(phase));
            if (target >= level)
            {
                payload[i >> 3] |= (byte)(1 << (i & 7));
                level = Math.Min(126.0, level + 2.0);
            }
            else
            {
                level = Math.Max(0.0, level - 2.0);
            }
        }

        return payload;
    }

    /// <summary>Appends a Mega Drive <c>0xE0</c> seek and <paramref name="count"/> <c>0x8n</c> DAC commands.</summary>
    public static void AppendMdDacPlay(List<byte> target, int offset, int count, int waitSamples)
    {
        target.Add(0xE0);
        target.AddRange(BitConverter.GetBytes((uint)offset));
        var command = (byte)(0x80 | waitSamples);
        for (var i = 0; i < count; i++)
        {
            target.Add(command);
        }
    }

    /// <summary>The command bytes a log uses.</summary>
    public static SortedSet<int> Commands(byte[] vgm)
    {
        var commands = new SortedSet<int>();
        Walk(vgm, (_, command, _, _) => commands.Add(command));
        return commands;
    }

    public static int TotalSamples(byte[] vgm) => (int)BinaryPrimitives.ReadUInt32LittleEndian(vgm.AsSpan(0x18));

    /// <summary>The sample the log loops back to, or null without a loop.</summary>
    public static int? LoopSample(byte[] vgm) =>
        BinaryPrimitives.ReadUInt32LittleEndian(vgm.AsSpan(0x1C)) == 0
            ? null
            : TotalSamples(vgm) - (int)BinaryPrimitives.ReadUInt32LittleEndian(vgm.AsSpan(0x20));

    public static uint Clock(byte[] vgm, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(vgm.AsSpan(offset));

    /// <summary>The writes of a log grouped by 60 Hz frame, up to its last frame.</summary>
    public static List<List<Write>> Frames(byte[] vgm)
    {
        var count = Math.Max(1, (int)Math.Ceiling(TotalSamples(vgm) / (double)FrameSamples));
        var frames = Enumerable.Range(0, count).Select(_ => new List<Write>()).ToList();
        foreach (var write in Writes(vgm))
        {
            frames[Math.Min(count - 1, write.Sample / FrameSamples)].Add(write);
        }

        return frames;
    }

    private static void Walk(byte[] vgm, Action<int, int, int, int> visit)
    {
        var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(vgm.AsSpan(0x34)) + 0x34;
        var sample = 0;
        while (offset < vgm.Length)
        {
            var command = vgm[offset];
            switch (command)
            {
                case 0x66:
                    visit(sample, command, 0, 0);
                    return;
                case 0xB3 or 0xB4 or 0x52:
                    visit(sample, command, vgm[offset + 1], vgm[offset + 2]);
                    offset += 3;
                    break;
                case 0x53:
                    visit(sample, command, 0x100 | vgm[offset + 1], vgm[offset + 2]);
                    offset += 3;
                    break;
                case 0x50 or 0x4F:
                    visit(sample, command, 0, vgm[offset + 1]);
                    offset += 2;
                    break;
                case 0x61:
                    visit(sample, command, 0, 0);
                    sample += BinaryPrimitives.ReadUInt16LittleEndian(vgm.AsSpan(offset + 1));
                    offset += 3;
                    break;
                case 0x62:
                    visit(sample, command, 0, 0);
                    sample += FrameSamples;
                    offset++;
                    break;
                case 0x63:
                    visit(sample, command, 0, 0);
                    sample += 882;
                    offset++;
                    break;
                case >= 0x70 and <= 0x7F:
                    visit(sample, command, 0, 0);
                    sample += (command & 0x0F) + 1;
                    offset++;
                    break;
                case 0x67:
                    var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(vgm.AsSpan(offset + 3));
                    visit(sample, command, vgm[offset + 2], size);
                    offset += 7 + size;
                    break;
                case 0xE0:
                    visit(sample, command, 0, (int)BinaryPrimitives.ReadUInt32LittleEndian(vgm.AsSpan(offset + 1)));
                    offset += 5;
                    break;
                case >= 0x80 and <= 0x8F:
                    visit(sample, command, 0x2A, command & 0x0F);
                    sample += command & 0x0F;
                    offset++;
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected VGM command 0x{command:X2} at 0x{offset:X}.");
            }
        }
    }

    private static byte[] Build(int clockOffset, uint clock, IEnumerable<IEnumerable<byte>> frames, int? loopFrame)
    {
        var commands = new List<byte>();
        var count = 0;
        int? loopOffset = null;
        foreach (var frame in frames)
        {
            if (loopFrame == count)
            {
                loopOffset = commands.Count;
            }

            commands.AddRange(frame);
            commands.Add(0x62);
            count++;
        }

        commands.Add(0x66);
        var header = Header(count);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(clockOffset), clock);
        if (loopOffset is { } offset && loopFrame is { } loop)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x1C), (uint)(header.Length + offset - 0x1C));
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x20), (uint)((count - loop) * FrameSamples));
        }

        return [.. header, .. commands];
    }

    private static byte[] Header(int frames)
    {
        var header = new byte[0x100];
        "Vgm "u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x08), 0x161);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x18), (uint)(frames * FrameSamples));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x34), 0x100 - 0x34);
        return header;
    }
}
