namespace SoulConverter.Spc;

// DSP pitch is a playback speed: $1000 plays one BRR sample per output
// sample. Infer the root frequency once per instrument, before any mixing.
internal sealed record Instrument(double Hz, double Level, float[] Pcm, int LoopStart, double Brightness)
{
    public int Length => Pcm.Length;
    public bool Loops => LoopStart >= 0;
    public int LoopLength => Loops ? Length - LoopStart : 0;
    public int Duty => Brightness switch { > 0.45 => 0, > 0.29 => 1, _ => 2 };

    public static Instrument Decode(byte[] ram, int start, int loop)
    {
        var wave = new List<float>();
        int prev = 0, older = 0, length = 0;
        var address = start;
        var loops = false;
        var loopIndex = -1;
        // A corrupt sample may have no end flag, even after wrapping RAM.
        for (var block = 0; block < 65536 / 9; block++)
        {
            if (address == loop) loopIndex = length;
            var header = ram[address];
            var shift = header >> 4;
            for (var i = 0; i < 16; i++)
            {
                var pair = ram[(address + 1 + i / 2) & 65535];
                var nibble = ((i & 1) == 0 ? pair >> 4 : pair & 15);
                if (nibble >= 8) nibble -= 16;
                var value = shift <= 12 ? nibble << shift >> 1 : nibble & ~2047;
                value += (header >> 2 & 3) switch
                {
                    1 => prev + (-prev >> 4),
                    2 => 2 * prev + (-3 * prev >> 5) - older + (older >> 4),
                    3 => 2 * prev + (-13 * prev >> 6) - older + (3 * older >> 4),
                    _ => 0,
                };
                older = prev;
                prev = (short)(Math.Clamp(value, -32768, 32767) << 1) >> 1;
                wave.Add(prev / 16384f);
            }
            length += 16;
            if ((header & 1) != 0)
            {
                loops = (header & 2) != 0;
                break;
            }
            address = (address + 9) & 65535;
        }

        var pcm = wave.ToArray();
        if (!loops) loopIndex = -1;
        Span<double> analysis = stackalloc double[3072];
        // For a looped instrument, measure its sustain even if the attack
        // alone is longer than the analysis window.
        var count = loopIndex < 0 ? Math.Min(length, analysis.Length) : analysis.Length;
        var period = length - loopIndex;
        double energy = 0, sum = 0, edges = 0, previous = 0;
        for (var i = 0; i < count; i++)
        {
            var value = pcm[loopIndex < 0 ? i : loopIndex + i % period];
            analysis[i] = value;
            sum += value;
            energy += value * value;
            edges += (value - previous) * (value - previous);
            previous = value;
        }
        var level = Math.Sqrt(energy / count);
        // Relative high-frequency energy from the first difference. Scale
        // by period so transposing a waveform does not change its duty.
        var window = analysis[(count / 3)..count];
        var hz = level < 0.0001 ? 0 : Fundamental(window);
        if (loopIndex >= 0 && period <= 128 && hz > 0)
        {
            var cycles = Math.Round(hz * period / 32000);
            if (cycles >= 1 && Math.Abs(hz * period / 32000 - cycles) < 0.1)
                hz = 32000 * cycles / period;
        }
        var acEnergy = energy - sum * sum / count;
        var brightness = hz <= 0 || acEnergy <= 0 ? 0 : Math.Clamp(edges / acEnergy * (32000 / hz) / 32, 0, 1);
        return new Instrument(hz, Math.Min(1, level * 4), pcm, loopIndex, brightness);
    }

    // Cumulative mean normalized difference (YIN). The first strong local
    // minimum avoids choosing a lower octave when a period repeats exactly.
    private static double Fundamental(ReadOnlySpan<double> wave)
    {
        var n = wave.Length / 2;
        Span<double> difference = stackalloc double[n];
        double sum = 0;
        var best = 0;
        for (var lag = 1; lag < n; lag++)
        {
            double error = 0;
            for (var i = 0; i < n; i++)
            {
                var delta = wave[i] - wave[i + lag];
                error += delta * delta;
            }
            sum += error;
            difference[lag] = sum == 0 ? 1 : error * lag / sum;
            var mid = lag - 1;
            if (mid < 4 || difference[mid] >= difference[mid - 1] || difference[mid] > difference[lag]) continue;
            if (best == 0 || difference[mid] < difference[best]) best = mid;
            if (difference[mid] < 0.15) break;
        }
        if (best == 0 || difference[best] > 0.45) return 0;
        var left = difference[best - 1] - difference[best];
        var right = difference[best + 1] - difference[best];
        return 32000 / (best + 0.5 * (left - right) / (left + right));
    }
}
