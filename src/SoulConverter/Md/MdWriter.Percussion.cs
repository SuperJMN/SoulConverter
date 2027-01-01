using SoulConverter.Model;
using SoulConverter.Vgm;

namespace SoulConverter.Md;

internal static partial class MdWriter
{
    // One DAC has to carry every overlapping roll, kick and cymbal tail.
    // Mix first, then reuse identical 1/60 s slices of the resulting waveform.
    private static List<byte> SchedulePercussion(MusicalTimeline song, List<MdEvent> events, ref int sequence)
    {
        const int rate = 16_000;
        const int clock = VgmLog.SampleRate;
        // A DAC byte spans two or three VGM clocks. Derive both positions
        // from absolute time so rounding never drifts across the song.
        static int DacIndex(int time) => (int)(((long)time * rate + clock - 1) / clock);
        static int VgmTime(int index) => (int)((long)index * clock / rate);
        var mix = new float[DacIndex(song.TotalSamples)];
        foreach (var hit in song.Percussion)
        {
            var start = DacIndex(hit.Sample);
            var stride = hit.Rate / rate;
            var wave = hit.Waveform;
            // Box-filter high-pitched BRR attacks before downsampling.
            var taps = (int)Math.Ceiling(stride);
            for (var i = 0; start + i < mix.Length && i * stride < wave.Length; i++)
            {
                double sum = 0;
                for (var k = 0; k < taps; k++)
                {
                    var x = (i + (double)k / taps) * stride;
                    if (x >= wave.Length) break;
                    var j = (int)x;
                    sum += wave[j] + (wave[Math.Min(j + 1, wave.Length - 1)] - wave[j]) * (x - j);
                }
                mix[start + i] += (float)(sum * hit.Gain / taps);
            }
        }

        var bank = new List<byte>();
        var offsets = new Dictionary<string, int>();
        var bytes = new byte[(rate + 59) / 60];
        var centered = true;
        for (var time = 0; time < song.TotalSamples; time += clock / 60)
        {
            var i = DacIndex(time);
            var length = Math.Min(DacIndex(time + clock / 60), mix.Length) - i;
            for (var j = 0; j < length; j++)
                bytes[j] = (byte)Math.Clamp(128 + (int)Math.Round(127 * mix[i + j]), 0, 255);
            if (!bytes.AsSpan(0, length).ContainsAnyExcept((byte)128))
            {
                if (!centered) events.Add(MdEvent.Ym(VgmTime(i), sequence++, 0, 0x2A, 128));
                centered = true;
                continue;
            }

            var key = Convert.ToBase64String(bytes, 0, length);
            if (!offsets.TryGetValue(key, out var offset))
            {
                offsets[key] = offset = bank.Count;
                bank.AddRange(bytes.AsSpan(0, length));
            }
            events.Add(MdEvent.Seek(VgmTime(i), sequence++, offset));
            for (var j = 0; j < length; j++) events.Add(MdEvent.Dac(VgmTime(i + j), sequence++));
            centered = bytes[length - 1] == 128;
        }
        return bank;
    }
}
