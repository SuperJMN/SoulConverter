using System.Globalization;
using SoulConverter.Dmg;
using SoulConverter.Vgm;

namespace SoulConverter.Sn;

/// <summary>
/// Frame-driven percussion and melodic DPCM/DAC synthesis recipes for the SN76489 PSG. Unlike the
/// Game Boy DMG, the SN76489 has no hardware envelopes, pitch sweeps or length counters, so each
/// recipe provides explicit per-tick periods, noise control bytes and linear volumes.
/// </summary>
internal static class SnPercussion
{
    private const double PsgClock = VgmWriter.SnClockHz;
    private const int MaxPeriod = 0x3FF;
    private const double NoiseCentroidRatio = 4.0;
    private const double KickEndHz = 110.0;
    private const double KickBodyPitchHz = 125.0;

    private static readonly double[] FixedNoiseRates = [PsgClock / 512.0, PsgClock / 1024.0, PsgClock / 2048.0];

    public static AllocatorTarget CreateTarget(bool allowTranspose) => new(
        (analysis, tickHz, heldSeconds, allowTonalHosts, allowLayers) =>
            Candidates(analysis, tickHz, heldSeconds, allowTonalHosts, allowLayers, allowTranspose),
        host => host == Host.Ch3 ? 1.15 : 1.0,
        HostName);

    public static string HostName(Host host) => host switch
    {
        Host.Ch1 => "tone0",
        Host.Ch2 => "tone1",
        Host.Ch3 => "tone2",
        _ => "noise",
    };

    private static List<Recipe> Candidates(
        SampleAnalysis analysis,
        double tickHz,
        double heldSeconds,
        bool allowTonalHosts,
        bool allowLayers,
        bool allowTranspose)
    {
        var recipes = new List<Recipe>();
        switch (analysis.Role)
        {
            case DpcmRole.Kick:
                if (allowTonalHosts)
                {
                    recipes.Add(KickTone(analysis, Host.Ch1, tickHz));
                    recipes.Add(KickTone(analysis, Host.Ch2, tickHz));
                    recipes.Add(KickTone(analysis, Host.Ch3, tickHz));
                }

                recipes.Add(KickNoise(analysis, tickHz));
                break;

            case DpcmRole.Snare:
                recipes.Add(SnareNoise(analysis, tickHz));
                if (allowTonalHosts && allowLayers)
                {
                    recipes.Add(SnareBody(analysis, Host.Ch2, tickHz));
                    recipes.Add(SnareBody(analysis, Host.Ch1, tickHz));
                    recipes.Add(SnareBody(analysis, Host.Ch3, tickHz));
                }

                break;

            case DpcmRole.Hat:
                recipes.Add(HatNoise(analysis, tickHz));
                break;

            case DpcmRole.Tom:
                if (allowTonalHosts)
                {
                    recipes.Add(TomTone(analysis, Host.Ch1, tickHz, allowTranspose));
                    recipes.Add(TomTone(analysis, Host.Ch2, tickHz, allowTranspose));
                    recipes.Add(TomTone(analysis, Host.Ch3, tickHz, allowTranspose));
                }

                recipes.Add(SnareNoise(analysis, tickHz));
                break;

            case DpcmRole.Tonal:
                if (allowTonalHosts)
                {
                    recipes.Add(TonalTone(analysis, Host.Ch3, tickHz, heldSeconds, allowTranspose));
                    recipes.Add(TonalTone(analysis, Host.Ch2, tickHz, heldSeconds, allowTranspose));
                    recipes.Add(TonalTone(analysis, Host.Ch1, tickHz, heldSeconds, allowTranspose));
                }

                break;

            case DpcmRole.NoiseSfx:
                recipes.Add(SnareNoise(analysis, tickHz));
                break;
        }

        return recipes;
    }

    // Downward-swept low square kick (160-220 Hz down to ~110 Hz) with punchy attack and smooth decay.
    private static Recipe KickTone(SampleAnalysis analysis, Host host, double tickHz)
    {
        var f = analysis.Features;
        var basePitch = f.PitchHz is >= 30.0 and <= 400.0 ? f.PitchHz : 105.0;
        var startHz = Math.Clamp(basePitch * 1.8, 160.0, 220.0);
        var body = Math.Clamp(Math.Max(f.EffectiveDuration * 1.8, analysis.Decoded.DurationSeconds * 0.55), 0.065, 0.13);
        var frameCount = Math.Max(3, Frames(body, tickHz));
        var steps = new VoiceStep[frameCount];
        for (var i = 0; i < frameCount; i++)
        {
            var t = frameCount > 1 ? i / (double)(frameCount - 1) : 0.0;
            var hz = startHz * Math.Pow(KickEndHz / startHz, t);
            var volume = PunchDecayVolume(15, 3, i, frameCount, holdFrames: 2);
            steps[i] = new VoiceStep(Period(hz, allowTranspose: false, out _), null, volume);
        }

        return new Recipe(
            host,
            DpcmRole.Kick,
            frameCount,
            [],
            f.Amplitude,
            Text($"swept square kick {startHz:0}->{KickEndHz:0} Hz over {body * 1000:0} ms"),
            KickBodyPitchHz,
            steps);
    }

    // Low white noise thump (fixed rate 2 = 1748 Hz): holds peak for a punchy attack before decaying.
    private static Recipe KickNoise(SampleAnalysis analysis, double tickHz)
    {
        var f = analysis.Features;
        var body = Math.Clamp(Math.Max(f.EffectiveDuration * 2.0, analysis.Decoded.DurationSeconds * 0.55), 0.065, 0.12);
        var frameCount = Math.Max(4, Frames(body, tickHz));
        var steps = DecayNoiseSteps(control: 0x04 | 2, startVolume: 15, endVolume: 3, frameCount, holdFrames: 2);
        return new Recipe(
            Host.Ch4,
            DpcmRole.Kick,
            frameCount,
            [],
            f.Amplitude,
            Text($"low noise thump at {FixedNoiseRates[2]:0} Hz over {body * 1000:0} ms"),
            Steps: steps);
    }

    // Broadband white noise snare matched to the sample's spectral centroid, with full-scale punch
    // and a tail long enough to cut through three square tones.
    private static Recipe SnareNoise(SampleAnalysis analysis, double tickHz)
    {
        var f = analysis.Features;
        var body = Math.Clamp(Math.Max(f.EffectiveDuration * 2.0, analysis.Decoded.DurationSeconds * 0.8), 0.08, 0.18);
        var frameCount = Math.Max(5, Frames(body, tickHz));
        var rate = NearestFixedNoiseRate(Math.Max(200.0, f.CentroidHz * NoiseCentroidRatio));
        var steps = DecayNoiseSteps(control: 0x04 | rate, startVolume: 15, endVolume: 3, frameCount, holdFrames: 2);
        return new Recipe(
            Host.Ch4,
            DpcmRole.Snare,
            frameCount,
            [],
            f.Amplitude,
            Text($"white noise at {FixedNoiseRates[rate]:0} Hz for centroid {f.CentroidHz:0} Hz over {body * 1000:0} ms"),
            Steps: steps);
    }

    // Short mid-range square body layered under a snare in Full mode when a tone channel is idle.
    private static Recipe SnareBody(SampleAnalysis analysis, Host host, double tickHz)
    {
        var f = analysis.Features;
        var body = Math.Clamp(f.EffectiveDuration * 0.5, 0.02, 0.05);
        var pitch = Math.Clamp(f.CentroidHz * 0.35, 180.0, 450.0);
        var frameCount = Frames(body, tickHz);
        var period = Period(pitch, allowTranspose: false, out _);
        var steps = new VoiceStep[frameCount];
        for (var i = 0; i < frameCount; i++)
        {
            var t = frameCount > 1 ? i / (double)(frameCount - 1) : 0.0;
            steps[i] = new VoiceStep(period, null, DecayVolume(9, 2, t));
        }

        return new Recipe(
            host,
            DpcmRole.Snare,
            frameCount,
            [],
            f.Amplitude * 0.5,
            Text($"square body layer at {pitch:0} Hz over {body * 1000:0} ms"),
            pitch,
            steps);
    }

    // Crisp bright white noise hi-hat (fixed rate 0 = 6991 Hz). Periodic mode on SN76489 is a
    // tonal 1/16 pulse wave rather than metallic LFSR noise, so hats stay on white noise.
    private static Recipe HatNoise(SampleAnalysis analysis, double tickHz)
    {
        var f = analysis.Features;
        var body = Math.Clamp(f.EffectiveDuration, 0.025, 0.06);
        var frameCount = Math.Max(2, Frames(body, tickHz));
        var steps = DecayNoiseSteps(control: 0x04, startVolume: 13, endVolume: 3, frameCount, holdFrames: 1);
        return new Recipe(
            Host.Ch4,
            DpcmRole.Hat,
            frameCount,
            [],
            f.Amplitude * 0.7,
            Text($"white noise tick at {FixedNoiseRates[0]:0} Hz over {body * 1000:0} ms"),
            Steps: steps);
    }

    // Pitched tom/timpani on a borrowed square channel, keeping its measured pitch.
    private static Recipe TomTone(SampleAnalysis analysis, Host host, double tickHz, bool allowTranspose)
    {
        var f = analysis.Features;
        var body = Math.Clamp(analysis.Decoded.DurationSeconds, 0.05, 0.22);
        var pitch = f.PitchHz > 0.0 ? f.PitchHz : 180.0;
        var frameCount = Frames(body, tickHz);
        var bendRatio = f.PitchSlope < -0.05 ? 0.85 : 1.0;
        var steps = new VoiceStep[frameCount];
        for (var i = 0; i < frameCount; i++)
        {
            var t = frameCount > 1 ? i / (double)(frameCount - 1) : 0.0;
            var hz = pitch * Math.Pow(bendRatio, t);
            var period = Period(hz, allowTranspose, out var transposed);
            steps[i] = new VoiceStep(period, null, DecayVolume(13, 2, t), transposed);
        }

        return new Recipe(
            host,
            DpcmRole.Tom,
            frameCount,
            [],
            f.Amplitude,
            Text($"square tom at {pitch:0} Hz over {body * 1000:0} ms"),
            pitch,
            steps);
    }

    // Sampled bass / melodic DPCM note on a borrowed square channel.
    private static Recipe TonalTone(SampleAnalysis analysis, Host host, double tickHz, double heldSeconds, bool allowTranspose)
    {
        var f = analysis.Features;
        var pitch = f.PitchHz is >= 30.0 and <= 2000.0 ? f.PitchHz : 110.0;
        var frameCount = Frames(heldSeconds, tickHz);
        var period = Period(pitch, allowTranspose, out var transposed);
        var steps = new VoiceStep[frameCount];
        for (var i = 0; i < frameCount; i++)
        {
            steps[i] = new VoiceStep(period, null, 12, transposed);
        }

        return new Recipe(
            host,
            DpcmRole.Tonal,
            frameCount,
            [],
            f.Amplitude,
            Text($"square note at {pitch:0} Hz"),
            pitch,
            steps);
    }

    private static VoiceStep[] DecayNoiseSteps(int control, int startVolume, int endVolume, int frameCount, int holdFrames = 1)
    {
        var steps = new VoiceStep[frameCount];
        for (var i = 0; i < frameCount; i++)
        {
            steps[i] = new VoiceStep(null, control, PunchDecayVolume(startVolume, endVolume, i, frameCount, holdFrames));
        }

        return steps;
    }

    private static int PunchDecayVolume(int startVolume, int endVolume, int frameIndex, int frameCount, int holdFrames)
    {
        var hold = Math.Min(Math.Max(1, holdFrames), frameCount);
        if (frameIndex < hold || frameCount <= hold)
        {
            return Math.Clamp(startVolume, 1, 15);
        }

        var progress = (frameIndex - hold + 1) / (double)(frameCount - hold);
        return DecayVolume(startVolume, endVolume, progress);
    }

    private static int DecayVolume(int startVolume, int endVolume, double progress)
    {
        var ratio = endVolume / (double)Math.Max(1, startVolume);
        return Math.Clamp((int)Math.Round(startVolume * Math.Pow(ratio, progress)), 1, 15);
    }

    private static int NearestFixedNoiseRate(double targetHz)
    {
        var best = 0;
        for (var candidate = 1; candidate < FixedNoiseRates.Length; candidate++)
        {
            if (Math.Abs(Math.Log(targetHz / FixedNoiseRates[candidate])) < Math.Abs(Math.Log(targetHz / FixedNoiseRates[best])))
            {
                best = candidate;
            }
        }

        return best;
    }

    private static int Period(double frequencyHz, bool allowTranspose, out bool transposed)
    {
        transposed = false;
        var period = Math.Round(PsgClock / (32.0 * frequencyHz));
        if (!allowTranspose)
        {
            return (int)Math.Clamp(period, 1, MaxPeriod);
        }

        while (period > MaxPeriod)
        {
            period = Math.Floor((period + 1) / 2);
            transposed = true;
        }

        return (int)Math.Max(1, period);
    }

    private static int Frames(double seconds, double tickHz) => Math.Max(1, (int)Math.Ceiling(seconds * tickHz));

    private static string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
