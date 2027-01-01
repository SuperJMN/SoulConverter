using System.Buffers.Binary;
using System.Text;
using SoulConverter.Analysis;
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

    public static MusicalTimeline Read(byte[] data, string name, ConversionOptions options, SoundChip target,
        out RenderedAudio? reference)
    {
        reference = null;
        var rate = options.TickHz;
        var (length, loop, fade, text, inferLoop) = Timing(data, name, options.DurationSeconds);
        var count = (int)Math.Ceiling(length * rate / Units);
        if (count > 120000) throw new VgmFormatException($"{name}: SPC playback exceeds 120000 ticks");
        var ram = data[0x100..0x10100];
        var audio = options.Analyze ? new float[(length + 1) / 2] : null;
        var dsp = new SoundDsp(ram, data[0x10100..0x10180], audio);
        var cpu = new Spc700(ram, data, dsp);
        var snapshots = new List<SpcVoice[]>(count);
        for (var i = 0; i < count; i++)
        {
            var clock = (int)Math.Round(Math.Min((i + 0.5) / rate, (double)length / Units) * ClockHz);
            cpu.RunUntil(clock);
            snapshots.Add(dsp.Frame(clock));
        }
        var endClock = length * (ClockHz / Units);
        cpu.RunUntil(endClock);
        dsp.Finish(endClock);
        int? loopFrame = loop is { } start ? Math.Min(count - 1, (int)Math.Round(start * rate / Units)) : null;
        if (target != SoundChip.SnesDsp && inferLoop && FindLoop(snapshots, rate) is { } detected)
        {
            loopFrame = detected.Start;
            length = (int)Math.Round(detected.End * Units / rate);
            snapshots.RemoveRange(detected.End, count - detected.End);
        }
        double Gain(double t) => fade == 0 ? 1 : Math.Clamp((length - t * Units) / fade, 0, 1);
        if (fade > 0)
        {
            for (var i = 0; i < snapshots.Count; i++)
            {
                var gain = Gain(i / rate);
                if (gain >= 1) continue;
                var voices = snapshots[i];
                for (var j = 0; j < voices.Length; j++)
                {
                    var volume = (int)Math.Round(voices[j].Volume * gain);
                    voices[j] = volume == 0 ? default : voices[j] with { Volume = volume };
                }
            }
        }
        var mix = new SpcArrangement(snapshots, target, options.SpcUseDac);
        var frames = snapshots.Select((voices, i) => mix.Frame(voices, i, (int)Math.Round(i * VgmLog.SampleRate / rate))).ToList();
        string Field(int p) => Encoding.Latin1.GetString(data, p, 32).Split('\0')[0].Trim();
        var gd3 = data[0x23] == 26 ? Encoding.Unicode.GetBytes(string.Join('\0', Field(0x2e), "",
            Field(0x4e), "", "SNES", "", Field(text ? 0xb1 : 0xb0), "", "", "", "", "")) : null;
        var log = new VgmLog
        {
            Chip = SoundChip.SnesDsp, ClockHz = ClockHz, Version = 0, Gd3 = gd3,
            TotalSamples = Math.Max(1, (int)Math.Round((double)length * VgmLog.SampleRate / Units)),
            LoopSample = loopFrame is int f ? frames[f].Sample : null,
            DspWriteCount = dsp.Writes,
        };
        var timeline = new MusicalTimeline
        {
            Log = log, TickHz = rate, TotalSamples = log.TotalSamples,
            LoopFrame = loopFrame, Frames = frames, OnGrid = true, PcmSamples = mix.Samples,
            Percussion = mix.Percussion,
        };
        if (audio != null)
        {
            var samples = new double[log.TotalSamples];
            for (var i = 0; i < samples.Length; i++)
            {
                var t = i / (double)VgmLog.SampleRate;
                var position = t * 32000;
                var j = (int)position;
                var next = audio[Math.Min(j + 1, audio.Length - 1)];
                samples[i] = (audio[j] + (next - audio[j]) * (position - j)) * Gain(t);
            }
            // Metrics compare three pitched roles and noise. The waveform
            // above always contains the original eight voices.
            var reduced = PolyphonyReducer.Reduce(timeline).Timeline;
            reference = new RenderedAudio(samples, TimelineSynth.Frequencies(reduced.Frames));
        }
        return timeline;
    }

    // Match three complete passes at the end, allowing an intro and a
    // partial final pass. A held note or a silent tail is not a loop.
    private static (int Start, int End)? FindLoop(List<SpcVoice[]> frames, double rate)
    {
        var n = frames.Count;
        bool Equal(int a, int b) => frames[n - 1 - a].AsSpan().SequenceEqual(frames[n - 1 - b]);
        // Z lengths on the reversed frame sequence keep long sustains linear.
        var z = new int[n];
        int left = 0, right = 0;
        for (var period = 1; period * 3 <= n; period++)
        {
            var match = period < right ? Math.Min(right - period, z[period - left]) : 0;
            while (period + match < n && Equal(match, period + match)) match++;
            z[period] = match;
            if (period + match > right) { left = period; right = period + match; }
            if (match < 2 * period || period < rate / 2) continue;
            var start = n - period - match;
            if (frames.TakeLast(period).Any(f => f.Any(v => v.Trigger)))
                return (start, start + period);
            break;
        }
        return null;
    }

    private static (int Length, int? Loop, int Fade, bool Text, bool InferLoop) Timing(ReadOnlySpan<byte> data, string name, double? duration)
    {
        int intro = 0, repeat = 0, end = 0, fade = 0;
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
                        case 0x33: fade = value; break;
                    }
                }
                tags = tags[Math.Min(tags.Length, 4 + ((n + 3) & ~3))..];
            }
        }
        var length = (long)intro + (repeat > 0 ? repeat : end);
        // ID666 has no text/binary discriminator. A binary artist starts
        // one byte earlier, so byte $b0 is only a digit in a text fade.
        var seconds = Encoding.Latin1.GetString(data.Slice(0xa9, 3)).Trim('\0', ' ');
        var milliseconds = Encoding.Latin1.GetString(data.Slice(0xac, 5)).Trim('\0', ' ');
        var text = seconds.All(char.IsAsciiDigit) && milliseconds.All(char.IsAsciiDigit)
            && !data.Slice(0x9e, 4).ContainsAnyExceptInRange((byte)0, (byte)127);
        if (length == 0 && data[0x23] == 26)
        {
            if (text)
            {
                int.TryParse(seconds, out var play);
                int.TryParse(milliseconds, out var ms);
                length = (long)play * Units;
                fade = ms * 64;
            }
            else
            {
                length = (long)(data[0xa9] | data[0xaa] << 8 | data[0xab] << 16) * Units;
                var ms = BinaryPrimitives.ReadUInt32LittleEndian(data[0xac..]);
                fade = (int)Math.Min(int.MaxValue, (long)ms * 64);
            }
        }
        if (length == 0) length = 180 * Units;
        if (repeat > 0) fade = 0;
        length += fade;
        if (duration is { } requested)
        {
            if (!(requested > 0 && requested <= 600))
                throw new ArgumentOutOfRangeException(nameof(duration), "SPC duration must be in (0, 600] seconds.");
            length = Math.Max(1, (int)Math.Round(requested * Units));
            repeat = fade = 0;
        }
        if (intro < 0 || repeat < 0 || fade < 0 || length is < 1 or > 600 * Units)
            throw new VgmFormatException($"{name}: invalid SPC duration (maximum 10 minutes)");
        // An xid6 ending marks a finite track even when its last bars repeat.
        var inferLoop = duration == null && repeat == 0 && end == 0 && fade == 0;
        return ((int)length, repeat > 0 ? intro : null, fade, text, inferLoop);
    }
}
