using SoulConverter.Dmg;
using SoulConverter.Model;

namespace SoulConverter.Spc;

internal sealed class BrrBank(byte[] ram)
{
    internal readonly record struct Sample(int Index, double Rate);
    // A bass line can play the same ROM bytes at many rates. The pitch
    // register changes, but only one copy belongs in the BRR directory.
    private readonly Dictionary<(int Address, int Length, bool Loop, int BankRate), (int Index, double Scale)> samples = [];
    private readonly Dictionary<UInt128, int> waves = [];
    private readonly int[] pulses = new int[4];
    private int triangle;
    public int Start { get; private set; } = SpcImage.BankEnd;
    public int Count { get; private set; }
    public bool Limited { get; private set; }

    public void Initialize()
    {
        ReadOnlySpan<int> widths = [4, 8, 16, 24];
        for (var duty = 0; duty < 4; duty++)
        {
            var width = widths[duty];
            pulses[duty] = Wave(i => i < width ? 15 : 0);
        }
        triangle = Wave(i => GameBoy.TriangleWave[i]);
    }

    // One signed nibble per step, filter zero. Both BRR blocks are
    // independent so the loop never depends on a previous predictor state.
    private int Wave(Func<int, int> nibble)
    {
        Span<float> pcm = stackalloc float[32];
        for (var i = 0; i < pcm.Length; i++) pcm[i] = (nibble(i) - 8) / 8f;
        return Store(pcm, true);
    }

    public int Tone(ToneVoice tone, UInt128 wave, int reserve)
    {
        if (tone.Timbre == Timbre.Triangle) return triangle;
        if (tone.Timbre != Timbre.Wave) return pulses[tone.Duty & 3];
        if (waves.TryGetValue(wave, out var index)) return index;
        if (Count >= 256 || Start - reserve < 18)
        {
            Limited = true;
            return triangle;
        }
        return waves[wave] = Wave(i => (int)(wave >> ((31 - i) * 4) & 15));
    }

    public Sample? Pcm(MusicalTimeline timeline, SampleRef source, bool loop, int reserve)
    {
        var key = (source.Address, source.Length, loop, timeline.Source == SoundChip.Nes2A03 ? 0 : source.RateIndex);
        if (samples.TryGetValue(key, out var cached))
            return new Sample(cached.Index, source.RateHz * cached.Scale);
        if (Count >= 256 || Start - reserve < 9)
        {
            Limited = true;
            return null;
        }
        var decoded = timeline.PcmSamples?.GetValueOrDefault(source) ?? Dpcm.Decode(timeline.Log.DpcmRom, source);
        var wave = decoded.Waveform;
        if (wave.Length == 0) return null;
        var rate = decoded.RateHz;
        // Leave space for the sequence. Downsample long DAC streams rather
        // than cutting the sample off in the middle of a note.
        var maxLength = (Start - reserve) / 9 * 16;
        var length = Math.Min(maxLength, wave.Length);
        if (length < wave.Length || loop && length % 16 != 0)
        {
            Limited |= length < wave.Length;
            length = (length + 15) / 16 * 16;
            var scaled = new float[length];
            for (var i = 0; i < length; i++)
            {
                var begin = (int)((long)i * wave.Length / length);
                var end = Math.Max(begin + 1, (int)((long)(i + 1) * wave.Length / length));
                double sum = 0;
                for (var j = begin; j < end; j++) sum += wave[j];
                scaled[i] = (float)(sum / (end - begin));
            }
            rate *= (double)length / wave.Length;
            wave = scaled;
        }
        var sample = new Sample(Store(wave, loop), rate);
        samples[key] = (sample.Index, rate / source.RateHz);
        return sample;
    }

    private int Store(ReadOnlySpan<float> pcm, bool loop)
    {
        var blocks = (pcm.Length + 15) / 16;
        Start -= blocks * 9;
        var entry = SpcImage.Directory + Count * 4;
        SpcImage.Word(ram, entry, Start);
        SpcImage.Word(ram, entry + 2, Start);
        for (var b = 0; b < blocks; b++)
        {
            var src = pcm.Slice(b * 16, Math.Min(16, pcm.Length - b * 16));
            var address = Start + b * 9;
            var peak = 0f;
            foreach (var value in src) peak = Math.Max(peak, Math.Abs(value));
            var shift = 0;
            while (shift < 12 && peak * 32768 > 7 * (1 << shift)) shift++;
            ram[address] = (byte)(shift << 4 | (b == blocks - 1 ? loop ? 3 : 1 : 0));
            for (var i = 0; i < src.Length; i++)
            {
                var nibble = Math.Clamp((int)Math.Round(src[i] * 32768 / (1 << shift)), -8, 7);
                ram[address + 1 + i / 2] |= (byte)((nibble & 15) << (i % 2 == 0 ? 4 : 0));
            }
        }
        return Count++;
    }
}
