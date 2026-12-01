using SoulConverter.Model;
using SoulConverter.Vgm;

namespace SoulConverter.Dmg;

/// <summary>One DMG hardware envelope setting (<c>NRx2</c>): initial volume, direction and 64 Hz pace.</summary>
internal readonly record struct FittedEnvelope(int InitialVolume, bool Increase, int Pace)
{
    /// <summary>The <c>NR12</c>/<c>NR22</c>/<c>NR42</c> register byte.</summary>
    public int RegisterByte => (InitialVolume << 4) | (Increase ? 0x08 : 0x00) | Pace;

    /// <summary>The hardware volume after <paramref name="elapsedClocks"/> ticks of the 64 Hz envelope clock.</summary>
    public int VolumeAfterClocks(int elapsedClocks)
    {
        if (Pace == 0 || elapsedClocks <= 0)
        {
            return InitialVolume;
        }

        var steps = elapsedClocks / Pace;
        return Increase
            ? Math.Min(15, InitialVolume + steps)
            : Math.Max(0, InitialVolume - steps);
    }
}

/// <summary>Per-tick source loudness and trigger state for one envelope-capable DMG channel.</summary>
internal readonly record struct EnvelopeSample(
    bool Playing,
    double TargetVolume,
    bool Retriggered,
    bool ConstantVolume,
    int EnvelopePeriod);

/// <summary>
/// Fits Game Boy DMG 64 Hz hardware envelopes (<c>NR12</c>/<c>NR22</c>/<c>NR42</c>) to a voice's
/// per-tick volume trajectory so software volume fades play smoothly without 60 Hz phase-resetting
/// retriggers.
/// </summary>
internal static class EnvelopeFitter
{
    public const double ReanchorErrorThreshold = 4.0;
    public const double AudibleFloor = 1.5;

    private const double EnvelopePeriodSamples = VgmLog.SampleRate / 64.0;
    private const double ReattackStepJump = 3.0;
    private const double ReattackMinDecay = 2.0;
    private const double ReattackMinRise = 2.5;
    private const double ReattackLagThreshold = 2.5;
    private const double TailSilencePenalty = 2.0;
    private const double RetriggerPenaltyAt60Hz = 36.0;

    /// <summary>
    /// Counts how many 64 Hz envelope clocks have fired at or before each frame's sample position,
    /// matching the <c>&lt;=</c> clock boundary used by <see cref="Analysis.DmgSynth"/>.
    /// </summary>
    public static int[] BuildClockCounts(IReadOnlyList<MusicalFrame> frames)
    {
        var counts = new int[frames.Count];
        var count = 0;
        var nextClock = EnvelopePeriodSamples;
        for (var index = 0; index < frames.Count; index++)
        {
            var sample = frames[index].Sample;
            while ((int)Math.Round(nextClock) <= sample)
            {
                count++;
                nextClock += EnvelopePeriodSamples;
            }

            counts[index] = count;
        }

        return counts;
    }

    /// <summary>
    /// Returns true when the currently running hardware envelope has drifted far enough from the
    /// source trajectory (or gone silent while the source stays audible, or missed a legato
    /// re-attack) that re-anchoring with a fresh fitted envelope is warranted.
    /// </summary>
    public static bool NeedsReanchor(
        int hardwareVolume,
        double targetVolume,
        double previousTarget,
        double peakSinceAnchor,
        double troughSinceAnchor)
    {
        if (Math.Abs(hardwareVolume - targetVolume) >= ReanchorErrorThreshold)
        {
            return true;
        }

        if (hardwareVolume == 0 && targetVolume >= AudibleFloor)
        {
            return true;
        }

        var legatoReattack = targetVolume >= previousTarget + ReattackStepJump
            || (peakSinceAnchor - troughSinceAnchor >= ReattackMinDecay && targetVolume >= troughSinceAnchor + ReattackMinRise);
        return legatoReattack && targetVolume - hardwareVolume >= ReattackLagThreshold;
    }

    /// <summary>
    /// Picks the best <c>(initialVolume 1..15, increase, pace 0..7)</c> envelope starting at
    /// <paramref name="start"/> for the contiguous note span ahead.
    /// </summary>
    public static FittedEnvelope Fit(ReadOnlySpan<EnvelopeSample> samples, ReadOnlySpan<int> clockCounts, int start, double tickHz)
    {
        var end = FindWindowEnd(samples, start);
        var length = end - start;
        var first = samples[start];
        var startClock = clockCounts[start];
        var preferredPace = first.ConstantVolume ? 0 : GbEnvelopePeriod(first.EnvelopePeriod);
        var roundedStart = Math.Clamp((int)Math.Round(first.TargetVolume), 1, 15);
        var retriggerPenalty = RetriggerPenaltyAt60Hz * (tickHz / 60.0);

        var best = new FittedEnvelope(roundedStart, false, preferredPace);
        var bestCost = double.PositiveInfinity;
        var bestTieBreak = int.MaxValue;

        for (var initial = 1; initial <= 15; initial++)
        {
            Consider(samples, clockCounts, start, length, startClock, preferredPace, roundedStart, retriggerPenalty, new FittedEnvelope(initial, false, 0), ref best, ref bestCost, ref bestTieBreak);

            for (var pace = 1; pace <= 7; pace++)
            {
                Consider(samples, clockCounts, start, length, startClock, preferredPace, roundedStart, retriggerPenalty, new FittedEnvelope(initial, false, pace), ref best, ref bestCost, ref bestTieBreak);
                Consider(samples, clockCounts, start, length, startClock, preferredPace, roundedStart, retriggerPenalty, new FittedEnvelope(initial, true, pace), ref best, ref bestCost, ref bestTieBreak);
            }
        }

        return best;
    }

    private static void Consider(
        ReadOnlySpan<EnvelopeSample> samples,
        ReadOnlySpan<int> clockCounts,
        int start,
        int length,
        int startClock,
        int preferredPace,
        int roundedStart,
        double retriggerPenalty,
        FittedEnvelope candidate,
        ref FittedEnvelope best,
        ref double bestCost,
        ref int bestTieBreak)
    {
        var sse = 0.0;
        var valid = 0;

        for (var offset = 0; offset < length; offset++)
        {
            var target = samples[start + offset].TargetVolume;
            var predicted = candidate.VolumeAfterClocks(clockCounts[start + offset] - startClock);
            var diff = predicted - target;
            if (Math.Abs(diff) >= ReanchorErrorThreshold || (predicted == 0 && target >= AudibleFloor))
            {
                break;
            }

            sse += diff * diff;
            if (predicted == 0 && target > 0.0)
            {
                sse += TailSilencePenalty;
            }

            valid++;
        }

        if (valid == 0)
        {
            return;
        }

        var cost = (sse + (valid < length ? retriggerPenalty : 0.0)) / valid;

        // On equal cost (e.g. single-tick notes), prefer the source's natural pace (0 for
        // constant-volume notes, mapped hardware pace for decaying envelopes), downward/flat
        // direction, and initial volume closest to the attack tick.
        var tieBreak = (candidate.Pace == preferredPace ? 0 : 100 + candidate.Pace)
            + (candidate.Increase ? 20 : 0)
            + Math.Abs(candidate.InitialVolume - roundedStart);

        if (cost < bestCost - 1e-9 || (Math.Abs(cost - bestCost) <= 1e-9 && tieBreak < bestTieBreak))
        {
            best = candidate;
            bestCost = cost;
            bestTieBreak = tieBreak;
        }
    }

    // The closest Game Boy envelope step (1/64 s units) to a NES step ((V+1)/240 s).
    private static int GbEnvelopePeriod(int sourcePeriod) => Math.Clamp((int)Math.Round(64.0 * (sourcePeriod + 1) / 240.0), 1, 7);

    // Scans forward over one contiguous note span. Pitch changes alone do not end the window:
    // vibrato, portamento and arpeggios update NRx3/NRx4 without bit 7 so the DMG does not
    // phase-reset, while legato new notes without a hardware trigger (e.g. SN76489) are detected
    // by their upward volume re-attack.
    private static int FindWindowEnd(ReadOnlySpan<EnvelopeSample> samples, int start)
    {
        var peak = samples[start].TargetVolume;
        var trough = peak;
        var previous = peak;
        var end = start + 1;

        while (end < samples.Length)
        {
            var sample = samples[end];
            if (!sample.Playing || sample.Retriggered)
            {
                break;
            }

            var volume = sample.TargetVolume;
            if (volume >= previous + ReattackStepJump
                || (peak - trough >= ReattackMinDecay && volume >= trough + ReattackMinRise))
            {
                break;
            }

            if (volume > peak)
            {
                peak = volume;
                trough = volume;
            }
            else if (volume < trough)
            {
                trough = volume;
            }

            previous = volume;
            end++;
        }

        return end;
    }
}
