namespace SoulConverter.Spc;

// DSP pitch is a playback speed: $1000 plays one BRR sample per output
// sample. Infer the root frequency once per instrument, before any mixing.
internal sealed record Instrument(double Hz, double Level, int Length, bool Loops, float[]? Pcm = null)
{
    public static Instrument Decode(byte[] ram, int start, int loop)
    {
        var wave = new double[8192];
        int prev = 0, older = 0, length = 0;
        var address = start;
        var loops = false;
        var loopIndex = -1;
        // A corrupt sample may have no end flag, even after wrapping RAM.
        for (var block = 0; block < 65536 / 9; block++)
        {
            if (address == loop) loopIndex = length;
            var header = ram[address];
            if (length < wave.Length)
            {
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
                    wave[length + i] = prev / 16384.0;
                }
            }
            length += 16;
            if ((header & 1) != 0)
            {
                loops = (header & 2) != 0;
                break;
            }
            address = (address + 9) & 65535;
        }

        const int analysisLength = 3072;
        var count = Math.Min(analysisLength, length);
        if (loops && loopIndex >= 0 && length < analysisLength)
        {
            for (var i = length; i < analysisLength; i++) wave[i] = wave[i - length + loopIndex];
            count = analysisLength;
        }

        double energy = 0;
        foreach (var sample in wave.AsSpan(0, count)) energy += sample * sample;
        var level = Math.Sqrt(energy / count);
        if (level < 0.0001) return new Instrument(0, 0, length, loops);
        // Prefer a stable sustain over the often noisy attack.
        var window = wave.AsSpan(count / 3, count - count / 3);
        var hz = Fundamental(window);
        // Keep short, non-looping BRR hits at their native sample rate for DPCM.
        var pcm = !loops && length <= wave.Length ? Array.ConvertAll(wave[..length], x => (float)x) : null;
        return new Instrument(hz, Math.Min(1, level * 4), length, loops, pcm);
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
