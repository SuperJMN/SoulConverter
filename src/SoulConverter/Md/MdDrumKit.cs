using SoulConverter.Vgm;

namespace SoulConverter.Md;

/// <summary>Procedural DAC drum pieces stored in the YM2612 channel 6 PCM bank.</summary>
internal enum KitDacDrum
{
    Kick,
    Snare,
}

/// <summary>Discrete loudness tiers for procedural DAC drum hits.</summary>
internal enum DrumVelocity
{
    Soft,
    Medium,
    Loud,
}

/// <summary>
/// 100% self-contained procedural Mega Drive drum kit: synthesises punchy 8-bit unsigned PCM
/// kicks and snares (centered at <c>0x80</c>) for YM2612 channel 6 DAC at 11025 Hz (<c>0x84</c>
/// step = 4 VGM samples), plus defines the YM2612 FM hi-hat/crash and pitched tom synthesis
/// parameters for spare FM channels so hats and toms never choke kicks or snares on the DAC.
/// </summary>
internal static class MdDrumKit
{
    /// <summary>VGM samples between consecutive DAC writes (44100 / 4 = 11025 Hz, single-byte <c>0x84</c>).</summary>
    public const int DacStepSamples = 4;

    public const double DacRateHz = VgmLog.SampleRate / (double)DacStepSamples; // 11025 Hz

    // Metallic FM hi-hat / crash base pitch (Hz) before inharmonic MUL multipliers (13, 7, 11, 15).
    public const double HatBaseFrequencyHz = 980.0;

    // Carrier D1R rates for closed (~25 ms to -48 dB) vs. open/crash (~115 ms to -48 dB) hi-hat decay.
    public const int ClosedHatDecay1Rate = 25;
    public const int OpenHatDecay1Rate = 20;

    // Real Mega Drive mix headroom (matching Sonic 2 / Streets of Rage YM2612 hardware balance):
    // on YM2612 silicon the 8-bit DAC (0..255) shares full scale with a single FM channel at TL=0,
    // so melodic FM voices sit at TL 14..22 while DAC kicks/snares punch at full scale above them.
    public const double MelodicLeadMixGain = 0.22;  // full-volume lead -> TL 17..22
    public const double MelodicBassMixGain = 0.30;  // triangle bass -> TL 14
    public const double HatMixGain = 0.26;          // crisp FM hats -> TL 15..19 (just above leads)
    public const double TomMixGain = 0.48;          // punchy FM toms -> TL 8..11

    // Tom pitch-drop envelope: starts ~4.3 semitones sharp and settles to target pitch over ~36 ms.
    public static readonly (int OffsetSamples, double PitchRatio)[] TomPitchSteps =
    [
        (0, 1.28),
        (441, 1.12),   // +10 ms
        (970, 1.04),   // +22 ms
        (1588, 1.00),  // +36 ms
    ];

    private const double KickDurationSeconds = 0.145;
    private const double SnareDurationSeconds = 0.172;
    private const double SoftVelocityMax = 0.42;
    private const double MediumVelocityMax = 0.74;

    /// <summary>Maps a linear amplitude in 0..1 to one of three discrete DAC velocity tiers.</summary>
    public static DrumVelocity QuantizeVelocity(double linearAmplitude) => linearAmplitude switch
    {
        <= SoftVelocityMax => DrumVelocity.Soft,
        <= MediumVelocityMax => DrumVelocity.Medium,
        _ => DrumVelocity.Loud,
    };

    /// <summary>
    /// Synthesises an 8-bit unsigned PCM drum waveform centered at <c>0x80</c> at
    /// <see cref="DacRateHz"/>, scaled to <paramref name="velocity"/> and faded cleanly to
    /// <c>0x80</c> at the tail.
    /// </summary>
    public static byte[] SynthesizeDac(KitDacDrum drum, DrumVelocity velocity)
    {
        var gain = velocity switch
        {
            DrumVelocity.Soft => 0.68,
            DrumVelocity.Medium => 0.85,
            _ => 1.00,
        };

        return drum switch
        {
            KitDacDrum.Kick => SynthesizeKick(gain),
            _ => SynthesizeSnare(gain),
        };
    }

    // Classic Genesis-style punchy kick: fast pitch drop (165 -> 48 Hz) + crisp beater click
    // transient + warm saturation + smooth fade to 0x80.
    private static byte[] SynthesizeKick(double gain)
    {
        var length = (int)Math.Round(KickDurationSeconds * DacRateHz);
        var pcm = new byte[length];
        var phase = 0.0;
        var clickPhase = 0.0;
        var fadeSamples = (int)Math.Round(0.012 * DacRateHz);
        var state = 0x4B49434Bu; // deterministic PRNG state for subtle beater transient

        for (var i = 0; i < length; i++)
        {
            var t = i / DacRateHz;

            // Body pitch sweep: 165 Hz -> 48 Hz over ~16 ms time constant.
            var freq = 48.0 + (117.0 * Math.Exp(-t / 0.016));
            phase += (2.0 * Math.PI * freq) / DacRateHz;
            var body = Math.Sin(phase) * Math.Exp(-t / 0.048);

            // Initial beater click: short high-frequency sine + tiny noise snap in first ~4 ms.
            var clickFreq = 900.0 + (1400.0 * Math.Exp(-t / 0.0012));
            clickPhase += (2.0 * Math.PI * clickFreq) / DacRateHz;
            var noise = NextNoise(ref state);
            var click = ((0.65 * Math.Sin(clickPhase)) + (0.35 * noise)) * Math.Exp(-t / 0.0022) * 0.42;

            // Gentle 2-sample attack ramp avoids a harsh DC step at sample 0.
            var attack = i < 2 ? (i + 1) / 2.0 : 1.0;

            // Smooth cosine fade-out on the tail so the waveform settles on 0x80 with zero pop.
            var remaining = length - 1 - i;
            var tail = remaining < fadeSamples ? 0.5 * (1.0 - Math.Cos(Math.PI * remaining / fadeSamples)) : 1.0;

            // Warm soft clipping for Genesis punch.
            var raw = Math.Tanh(((body * 1.15) + click) * 1.30) * attack * tail * gain;
            pcm[i] = ToUnsigned8(raw);
        }

        return pcm;
    }

    // Warm, woody 16-bit Mega Drive studio snare (Sonic 2 / classic 80s acoustic-cavity style):
    // energy concentrated in the 140-800 Hz woody drum shell & cavity resonances with controlled
    // snare-wire rattle and multi-tap studio room reflections instead of harsh white-noise hiss.
    private static byte[] SynthesizeSnare(double gain)
    {
        var length = (int)Math.Round(SnareDurationSeconds * DacRateHz);
        const int warmup = 128;
        var noise = new double[length + warmup];
        var state = 0x534E4152u; // deterministic PRNG state
        for (var i = 0; i < noise.Length; i++)
        {
            noise[i] = NextNoise(ref state);
        }

        // Unit-RMS 2-pole RBJ bandpass cavity noise bands so mix weights control band energy directly.
        var cSub = BandpassNormalized(noise, 106.0, 2.2, warmup);
        var cBody = BandpassNormalized(noise, 245.0, 2.0, warmup);
        var cWood1 = BandpassNormalized(noise, 545.0, 2.4, warmup);
        var cWood2 = BandpassNormalized(noise, 685.0, 3.0, warmup);
        var cWire = BandpassNormalized(noise, 1250.0, 1.8, warmup);
        var cSizzle = BandpassNormalized(noise, 2600.0, 1.4, warmup);

        // Multi-tap studio room built predominantly from the warm woody mid-cavity bands.
        var roomSource = new double[length];
        for (var i = 0; i < length; i++)
        {
            roomSource[i] = (cSub[i] * 0.72)
                + (cBody[i] * 1.75)
                + (cWood1[i] * 1.12)
                + (cWood2[i] * 0.65)
                + (cWire[i] * 0.16)
                + (cSizzle[i] * 0.30);
        }

        // Early room reflections (in samples at 11025 Hz: ~6, 13.5, 23, 35, 50 ms).
        ReadOnlySpan<(int Delay, double Weight)> taps =
        [
            (67, 0.48),
            (149, 0.39),
            (257, 0.31),
            (389, 0.23),
            (547, 0.16),
        ];

        var rawBuffer = new double[length];
        var subPhase = 0.0;
        var shellPhase = 0.0;
        var woodPhase = 0.0;
        var fadeSamples = (int)Math.Round(0.015 * DacRateHz);
        var peak = 0.0;

        for (var i = 0; i < length; i++)
        {
            var t = i / DacRateHz;

            // Acoustic snare shell modes:
            // 1) bottom resonant head low thump (~125 -> 100 Hz)
            // 2) main wooden batter shell (~303 -> 235 Hz)
            // 3) woody hoop/shell knock (~760 -> 675 Hz)
            var subFreq = 100.0 + (25.0 * Math.Exp(-t / 0.016));
            var shellFreq = 235.0 + (68.0 * Math.Exp(-t / 0.012));
            var woodFreq = 675.0 + (85.0 * Math.Exp(-t / 0.009));
            subPhase += (2.0 * Math.PI * subFreq) / DacRateHz;
            shellPhase += (2.0 * Math.PI * shellFreq) / DacRateHz;
            woodPhase += (2.0 * Math.PI * woodFreq) / DacRateHz;

            var shell = (Math.Sin(subPhase) * Math.Exp(-t / 0.038) * 1.15)
                + (Math.Sin(shellPhase) * Math.Exp(-t / 0.038) * 2.95)
                + (Math.Sin(woodPhase) * Math.Exp(-t / 0.022) * 1.35);

            // Punchy woody stick-crack transient (~5.5 ms) preserves natural acoustic crest factor.
            var stick = ((cBody[i] * 1.70)
                + (cWood1[i] * 1.50)
                + (cWood2[i] * 1.05)
                + (cWire[i] * 0.24)
                + (cSizzle[i] * 0.78)) * Math.Exp(-t / 0.0055);

            // Warm cavity resonance + restrained snare-wire rattle.
            var body = ((cSub[i] * 1.05)
                + (cBody[i] * 2.25)
                + (cWood1[i] * 1.30)
                + (cWood2[i] * 0.72)
                + (cWire[i] * 0.14)
                + (cSizzle[i] * 0.32)) * Math.Exp(-t / 0.052);

            // Studio room bloom (~9 ms rise, ~88 ms warm decay).
            var room = roomSource[i] * 0.35;
            for (var tap = 0; tap < taps.Length; tap++)
            {
                var idx = i - taps[tap].Delay;
                if (idx >= 0)
                {
                    room += roomSource[idx] * taps[tap].Weight;
                }
            }

            var roomEnv = (1.0 - Math.Exp(-t / 0.009)) * Math.Exp(-t / 0.088);
            var roomSignal = room * 0.36 * roomEnv;

            // Warm analog console saturation for full 8-bit DAC perceived punch.
            var mixed = Math.Tanh((shell + stick + body + roomSignal) * 0.22);

            var attack = i < 2 ? (i + 1) / 2.0 : 1.0;
            var remaining = length - 1 - i;
            var tail = remaining < fadeSamples ? 0.5 * (1.0 - Math.Cos(Math.PI * remaining / fadeSamples)) : 1.0;
            var shaped = mixed * attack * tail;
            rawBuffer[i] = shaped;
            var abs = Math.Abs(shaped);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        var scale = peak > 1e-9 ? (0.99 * gain) / peak : 0.0;
        var pcm = new byte[length];
        for (var i = 0; i < length; i++)
        {
            pcm[i] = ToUnsigned8(rawBuffer[i] * scale);
        }

        return pcm;
    }

    // 2-pole RBJ constant-0dB-peak bandpass filter, pre-warmed by warmup samples and normalized to unit RMS.
    private static double[] BandpassNormalized(double[] input, double centerHz, double q, int warmup)
    {
        var w0 = (2.0 * Math.PI * centerHz) / DacRateHz;
        var alpha = Math.Sin(w0) / (2.0 * q);
        var cosW0 = Math.Cos(w0);
        var a0 = 1.0 + alpha;
        var b0 = alpha / a0;
        var b2 = -alpha / a0;
        var a1 = (-2.0 * cosW0) / a0;
        var a2 = (1.0 - alpha) / a0;

        var output = new double[input.Length - warmup];
        var x1 = 0.0;
        var x2 = 0.0;
        var y1 = 0.0;
        var y2 = 0.0;
        var sumSq = 0.0;

        for (var i = 0; i < input.Length; i++)
        {
            var x = input[i];
            var y = (b0 * x) + (b2 * x2) - (a1 * y1) - (a2 * y2);
            x2 = x1;
            x1 = x;
            y2 = y1;
            y1 = y;

            if (i >= warmup)
            {
                output[i - warmup] = y;
                sumSq += y * y;
            }
        }

        var rms = Math.Sqrt(sumSq / output.Length);
        if (rms > 1e-9)
        {
            var invRms = 1.0 / rms;
            for (var i = 0; i < output.Length; i++)
            {
                output[i] *= invRms;
            }
        }

        return output;
    }

    // Deterministic xorshift32 PRNG returning values in [-1, 1].
    private static double NextNoise(ref uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return ((state / (double)uint.MaxValue) * 2.0) - 1.0;
    }

    private static byte ToUnsigned8(double sample) =>
        (byte)Math.Clamp((int)Math.Round((sample * 126.0) + 128.0), 0, 255);
}
