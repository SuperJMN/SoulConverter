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

    // Mix levels for FM drums relative to melodic FM voices: tuck metallic hats back so they sit
    // like crisp bronze studio hi-hats instead of a chaotic noise wash.
    public const double HatMixGain = 0.52;
    public const double TomMixGain = 0.90;

    // Tom pitch-drop envelope: starts ~4.3 semitones sharp and settles to target pitch over ~36 ms.
    public static readonly (int OffsetSamples, double PitchRatio)[] TomPitchSteps =
    [
        (0, 1.28),
        (441, 1.12),   // +10 ms
        (970, 1.04),   // +22 ms
        (1588, 1.00),  // +36 ms
    ];

    private const double KickDurationSeconds = 0.145;
    private const double SnareDurationSeconds = 0.215;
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

    // Classic 80s gated-reverb Genesis snare (LinnDrum / Streets of Rage style):
    // short acoustic drumhead thwack (no long electronic sine beep) + crisp snare-wire slap +
    // dense multi-tap room noise inside a flat-top gated envelope that slams shut cleanly.
    private static byte[] SynthesizeSnare(double gain)
    {
        var length = (int)Math.Round(SnareDurationSeconds * DacRateHz);
        var pcm = new byte[length];
        var rawBuffer = new double[length];
        var headPhase = 0.0;
        var mode1Phase = 0.0;
        var mode2Phase = 0.0;
        var fadeSamples = (int)Math.Round(0.018 * DacRateHz);
        var state = 0x534E4152u; // deterministic PRNG state
        var prevNoise = 0.0;
        var hpWire = 0.0;
        var hpRoom = 0.0;
        var lpRoom = 0.0;

        // High-pass for crisp snare wire slap (~1.6 kHz) and band-shaped room noise (~550 Hz - 4.2 kHz).
        const double hpWireAlpha = 0.48;
        const double hpRoomAlpha = 0.74;
        const double lpRoomAlpha = 0.72;

        // Early room reflections (in samples at 11025 Hz: ~9, 17, 29, 43 ms) for 80s room density.
        ReadOnlySpan<(int Delay, double Weight)> taps =
        [
            (99, 0.42),
            (187, 0.34),
            (320, 0.26),
            (474, 0.20),
        ];

        var roomDry = new double[length];
        for (var i = 0; i < length; i++)
        {
            var t = i / DacRateHz;

            // Punchy 80s snare shell ("thwack/pock") dropping 255 -> 175 Hz with woody membrane
            // modes: strong enough to read immediately as a real acoustic snare instead of noise.
            var headFreq = 175.0 + (80.0 * Math.Exp(-t / 0.011));
            headPhase += (2.0 * Math.PI * headFreq) / DacRateHz;
            mode1Phase += (2.0 * Math.PI * (headFreq * 1.59)) / DacRateHz;
            mode2Phase += (2.0 * Math.PI * (headFreq * 2.14)) / DacRateHz;
            var head = (Math.Sin(headPhase) * Math.Exp(-t / 0.036) * 0.85)
                + (Math.Sin(mode1Phase) * Math.Exp(-t / 0.018) * 0.28)
                + (Math.Sin(mode2Phase) * Math.Exp(-t / 0.011) * 0.14);

            var white = NextNoise(ref state);
            hpWire = hpWireAlpha * (hpWire + white - prevNoise);
            hpRoom = hpRoomAlpha * (hpRoom + white - prevNoise);
            prevNoise = white;
            lpRoom += lpRoomAlpha * (hpRoom - lpRoom);

            // Initial sharp stick + wire crack in the first ~18 ms.
            var snap = hpWire * Math.Exp(-t / 0.015) * 0.85;

            // Feed band-shaped noise into the multi-tap room buffer.
            roomDry[i] = lpRoom;
            var room = lpRoom;
            for (var tap = 0; tap < taps.Length; tap++)
            {
                var idx = i - taps[tap].Delay;
                if (idx >= 0)
                {
                    room += roomDry[idx] * taps[tap].Weight;
                }
            }

            // Classic 80s gated reverb envelope: holds wide behind the shell punch until ~105 ms, then gates shut.
            double gateEnv;
            if (t < 0.105)
            {
                gateEnv = 0.65 + (0.35 * Math.Exp(-t / 0.040));
            }
            else
            {
                var gateProgress = Math.Clamp((t - 0.105) / 0.075, 0.0, 1.0);
                gateEnv = 0.67 * Math.Pow(1.0 - gateProgress, 2.4);
            }

            var gatedRoom = room * gateEnv * 0.44;
            rawBuffer[i] = head + snap + gatedRoom;
        }

        for (var i = 0; i < length; i++)
        {
            var attack = i < 2 ? (i + 1) / 2.0 : 1.0;
            var remaining = length - 1 - i;
            var tail = remaining < fadeSamples ? 0.5 * (1.0 - Math.Cos(Math.PI * remaining / fadeSamples)) : 1.0;

            // Warm 80s console/DAC saturation.
            var shaped = Math.Tanh(rawBuffer[i] * 1.35) * attack * tail * gain;
            pcm[i] = ToUnsigned8(shaped);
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
