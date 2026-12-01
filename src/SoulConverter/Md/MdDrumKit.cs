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
    public const double HatBaseFrequencyHz = 580.0;

    // Carrier D1R rates for closed (~38 ms to -48 dB) vs. open/crash (~230 ms to -48 dB) hi-hat decay.
    public const int ClosedHatDecay1Rate = 22;
    public const int OpenHatDecay1Rate = 17;

    // Mix levels for FM drums relative to melodic FM voices.
    public const double HatMixGain = 0.95;
    public const double TomMixGain = 0.95;

    // Tom pitch-drop envelope: starts ~4.3 semitones sharp and settles to target pitch over ~36 ms.
    public static readonly (int OffsetSamples, double PitchRatio)[] TomPitchSteps =
    [
        (0, 1.28),
        (441, 1.12),   // +10 ms
        (970, 1.04),   // +22 ms
        (1588, 1.00),  // +36 ms
    ];

    private const double KickDurationSeconds = 0.135;
    private const double SnareDurationSeconds = 0.165;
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
            DrumVelocity.Soft => 0.42,
            DrumVelocity.Medium => 0.70,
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

    // Classic Genesis-style punchy snare: resonant ~185 Hz drum shell + 330 Hz overtone +
    // bright high-passed snare-wire noise crack + smooth fade to 0x80.
    private static byte[] SynthesizeSnare(double gain)
    {
        var length = (int)Math.Round(SnareDurationSeconds * DacRateHz);
        var pcm = new byte[length];
        var bodyPhase = 0.0;
        var overtonePhase = 0.0;
        var fadeSamples = (int)Math.Round(0.016 * DacRateHz);
        var state = 0x534E4152u; // deterministic PRNG state
        var prevNoise = 0.0;
        var hpPrev = 0.0;

        // 1-pole high-pass (~1100 Hz at 11025 Hz) so snare wires stay crisp and don't muddy the low end.
        const double hpAlpha = 0.58;

        for (var i = 0; i < length; i++)
        {
            var t = i / DacRateHz;

            // Drum shell tone dropping from ~255 Hz to ~180 Hz.
            var bodyFreq = 180.0 + (75.0 * Math.Exp(-t / 0.009));
            bodyPhase += (2.0 * Math.PI * bodyFreq) / DacRateHz;
            overtonePhase += (2.0 * Math.PI * 335.0) / DacRateHz;
            var shell = (Math.Sin(bodyPhase) * Math.Exp(-t / 0.028) * 0.68)
                + (Math.Sin(overtonePhase) * Math.Exp(-t / 0.017) * 0.24);

            // Bright high-passed snare wires.
            var white = NextNoise(ref state);
            var hp = hpAlpha * (hpPrev + white - prevNoise);
            prevNoise = white;
            hpPrev = hp;
            var wires = hp * Math.Exp(-t / 0.052) * 0.92;

            var attack = i < 2 ? (i + 1) / 2.0 : 1.0;
            var remaining = length - 1 - i;
            var tail = remaining < fadeSamples ? 0.5 * (1.0 - Math.Cos(Math.PI * remaining / fadeSamples)) : 1.0;

            var raw = Math.Tanh((shell + wires) * 1.25) * attack * tail * gain;
            pcm[i] = ToUnsigned8(raw);
        }

        return pcm;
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
        (byte)Math.Clamp((int)Math.Round((sample * 124.0) + 128.0), 0, 255);
}
