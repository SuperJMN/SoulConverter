using System.Buffers.Binary;
using System.Text;
using SoulConverter.Model;
using SoulConverter.Vgm;

namespace SoulConverter.Spc;

internal static class SpcReader
{
    private const int ClockHz = 1_024_000;
    private const int Units = 64_000;

    public static bool Recognize(ReadOnlySpan<byte> data, string name)
    {
        if (!data.StartsWith("SNES-SPC700 Sound File Data"u8)) return false;
        if (data.Length < 0x10180 || data[0x21] != 26 || data[0x22] != 26)
            throw new VgmFormatException($"{name}: incomplete SPC header, RAM or DSP registers");
        return true;
    }

    public static MusicalTimeline Read(byte[] data, string name, double rate, SoundChip target, bool useDac = true)
    {
        var (length, loop) = Timing(data, name);
        var count = (int)Math.Ceiling(length * rate / Units);
        if (count > 120000) throw new VgmFormatException($"{name}: SPC playback exceeds 120000 ticks");
        var ram = data[0x100..0x10100];
        var dsp = new SoundDsp(ram, data[0x10100..0x10180]);
        var cpu = new Spc700(ram, data, dsp);
        var snapshots = new List<SpcVoice[]>(count);
        for (var i = 0; i < count; i++)
        {
            var clock = (int)Math.Round(Math.Min((i + 1) / rate, (double)length / Units) * ClockHz);
            cpu.RunUntil(clock);
            snapshots.Add(dsp.Frame(clock));
        }
        var mix = new SpcArrangement(snapshots, target, useDac);
        var frames = snapshots.Select((voices, i) => mix.Frame(voices, i, (int)Math.Round(i * VgmLog.SampleRate / rate))).ToList();
        int? loopFrame = loop is { } start ? Math.Min(count - 1, (int)Math.Round(start * rate / Units)) : null;
        string Field(int p) => Encoding.Latin1.GetString(data, p, 32).Split('\0')[0].Trim();
        var gd3 = data[0x23] == 26 ? Encoding.Unicode.GetBytes(string.Join('\0', Field(0x2e), "",
            Field(0x4e), "", "SNES", "", Field(data[0xac] < 32 ? 0xb0 : 0xb1), "")) : null;
        var log = new VgmLog
        {
            Chip = SoundChip.SnesDsp, ClockHz = ClockHz, Version = 0, Gd3 = gd3,
            TotalSamples = Math.Max(1, (int)Math.Round((double)length * VgmLog.SampleRate / Units)),
            LoopSample = loopFrame is int f ? frames[f].Sample : null,
            DspWriteCount = dsp.Writes,
        };
        return new MusicalTimeline
        {
            Log = log, TickHz = rate, TotalSamples = log.TotalSamples,
            LoopFrame = loopFrame, Frames = frames, OnGrid = true, PcmSamples = mix.Samples,
            Percussion = mix.Percussion,
        };
    }

    // ID666 is a duration in seconds. Only xid6 gives a real loop point.
    // Keep a single pass so the chip writer can repeat it without its intro.
    private static (int Length, int? Loop) Timing(ReadOnlySpan<byte> data, string name)
    {
        int intro = 0, repeat = 0, end = 0;
        if (data.Length >= 0x10204 && data.Slice(0x10200, 4).SequenceEqual("xid6"u8))
        {
            if (data.Length < 0x10208) throw new VgmFormatException($"{name}: incomplete xid6 header");
            var size = BinaryPrimitives.ReadUInt32LittleEndian(data[0x10204..]);
            if (size > data.Length - 0x10208) throw new VgmFormatException($"{name}: truncated xid6 chunk");
            var tags = data.Slice(0x10208, (int)size);
            while (!tags.IsEmpty)
            {
                if (tags.Length < 4) throw new VgmFormatException($"{name}: incomplete xid6 item");
                var n = tags[1] == 0 ? 0 : BinaryPrimitives.ReadUInt16LittleEndian(tags[2..]);
                if (n > tags.Length - 4) throw new VgmFormatException($"{name}: truncated xid6 item");
                if (tags[1] == 4 && n == 4)
                {
                    var value = BinaryPrimitives.ReadInt32LittleEndian(tags[4..]);
                    switch (tags[0])
                    {
                        case 0x30: intro = value; break;
                        case 0x31: repeat = value; break;
                        case 0x32: end = value; break;
                    }
                }
                tags = tags[Math.Min(tags.Length, 4 + ((n + 3) & ~3))..];
            }
        }
        var length = (long)intro + (repeat > 0 ? repeat : end);
        if (length == 0 && data[0x23] == 26)
        {
            var field = data.Slice(0xa9, 3);
            var text = Encoding.ASCII.GetString(field).Trim('\0', ' ');
            if (text.Length != 0)
            {
                if (!int.TryParse(text, out var seconds))
                    seconds = field[0] | field[1] << 8 | field[2] << 16;
                length = (long)seconds * Units;
            }
        }
        if (length == 0) length = 180 * Units;
        if (intro < 0 || repeat < 0 || length is < 1 or > 600 * Units)
            throw new VgmFormatException($"{name}: invalid SPC duration (maximum 10 minutes)");
        return ((int)length, repeat > 0 ? intro : null);
    }
}
