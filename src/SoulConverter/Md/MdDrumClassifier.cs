using System.Text.Json.Nodes;
using SoulConverter.Dmg;
using SoulConverter.Model;

namespace SoulConverter.Md;

internal enum NoiseDrumRole
{
    Passthrough,
    Kick,
    Snare,
    ClosedHat,
    OpenHat,
}

internal sealed record DacDrumTrigger(
    int FrameIndex,
    int StartSample,
    KitDacDrum? KitDrum,
    DrumVelocity Velocity,
    SampleRef? VerbatimSample,
    bool Looping,
    bool IsFromDmc);

internal sealed record FmHatTrigger(
    int FrameIndex,
    int StartSample,
    bool IsOpen,
    double Amplitude,
    bool PanLeft,
    bool PanRight);

internal sealed record FmTomTrigger(
    int FrameIndex,
    int StartSample,
    double FrequencyHz,
    double Amplitude);

internal sealed class MdDrumStats
{
    public int Kicks;
    public int Snares;
    public int ClosedHats;
    public int OpenHats;
    public int Toms;
    public int PassthroughNoise;
    public int MergedNoise;
    public int VerbatimDac;
    public int SkippedArtifacts;

    public JsonObject ToJson() => new()
    {
        ["mode"] = "kit",
        ["kick"] = Kicks,
        ["snare"] = Snares,
        ["closed_hat"] = ClosedHats,
        ["open_hat"] = OpenHats,
        ["tom"] = Toms,
        ["passthrough_noise"] = PassthroughNoise,
        ["merged_noise"] = MergedNoise,
        ["verbatim_dac"] = VerbatimDac,
        ["skipped_artifacts"] = SkippedArtifacts,
    };
}

internal sealed class MdDrumPlan
{
    public required bool[] NoiseUpgradedTick { get; init; }

    public required List<DacDrumTrigger> DacHits { get; init; }

    public required List<FmHatTrigger> FmHatHits { get; init; }

    public required List<FmTomTrigger> FmTomHits { get; init; }

    public required MdDrumStats Stats { get; init; }

    public required bool HasRomData { get; init; }
}

/// <summary>
/// Segments 8-bit noise channels into discrete runs and classifies percussive hits (kick, snare,
/// closed hat, open hat/crash) while keeping sustained non-percussive noise (wind, engines,
/// continuous SFX) as passthrough on the Mega Drive's SN76489. For NES sources with DPCM samples,
/// reuses <see cref="Dpcm.AnalyzeAll"/> to upgrade drum roles into the Mega Drive kit while
/// preserving melodic <see cref="DpcmRole.Tonal"/> bass verbatim on CH6 DAC and skipping
/// <see cref="DpcmRole.Artifact"/> blips.
/// </summary>
internal static class MdDrumClassifier
{
    private const double LowRateCeilingHz = 2400.0;
    private const double HighRateFloorSnHz = 6500.0;
    private const double HighRateFloorDmgHz = 11500.0;
    private const double HighRateFloorNesHz = 24000.0;
    private const double ShortBurstSeconds = 0.055;
    private const double ShortEffectiveSeconds = 0.040;
    private const double ShortEffectiveMaxTotalSeconds = 0.068;
    private const double SustainedEndRatio = 0.80;
    private const double MaxDrumTotalSeconds = 0.65;
    private const double MaxDrumEffectiveSeconds = 0.35;
    private const double MinTomHz = 75.0;
    private const double MaxTomHz = 480.0;
    private const double DefaultTomHz = 150.0;

    public static MdDrumPlan Plan(MusicalTimeline timeline, ConversionOptions options, bool allowFmHats, bool allowFmToms)
    {
        var frames = timeline.Frames;
        var noiseUpgraded = new bool[frames.Count];
        var dacHits = new List<DacDrumTrigger>();
        var fmHats = new List<FmHatTrigger>();
        var fmToms = new List<FmTomTrigger>();
        var stats = new MdDrumStats();

        var rom = timeline.Log.DpcmRom;
        var preDecoded = timeline.PcmSamples;
        var hasRomData = rom.Count > 0 || (preDecoded is { Count: > 0 });

        var verbatimDacBusy = new bool[frames.Count];
        var dmcDacRolesByTick = new Dictionary<int, KitDacDrum?>();
        var dmcHatStartTicks = new HashSet<int>();

        // 1. Classify source DPCM/PCM hits first so drum upgrades and verbatim tonal bass establish
        //    CH6 DAC ownership before noise bursts are merged in.
        if (hasRomData)
        {
            var dmcStarts = new List<(int FrameIndex, int Sample, SampleRef Ref, bool Looping)>();
            for (var index = 0; index < frames.Count; index++)
            {
                if (frames[index].Dmc is { Started: true, Sample: { } sampleRef })
                {
                    dmcStarts.Add((index, frames[index].Sample, sampleRef, frames[index].Dmc.Looping));
                }
            }

            if (dmcStarts.Count > 0)
            {
                var analyses = Dpcm.AnalyzeAll(rom, dmcStarts.Select(s => s.Ref), options.DpcmRoles, preDecoded);
                for (var i = 0; i < dmcStarts.Count; i++)
                {
                    var (frameIndex, startSample, sampleRef, looping) = dmcStarts[i];
                    if (startSample >= timeline.TotalSamples || !analyses.TryGetValue(sampleRef, out var analysis))
                    {
                        continue;
                    }

                    if (analysis.Decoded.Waveform.Length == 0)
                    {
                        continue;
                    }

                    var amp = Math.Clamp(analysis.Features.Amplitude * 1.25, 0.35, 1.0);
                    switch (analysis.Role)
                    {
                        case DpcmRole.Artifact:
                            stats.SkippedArtifacts++;
                            break;

                        case DpcmRole.Kick:
                            dacHits.Add(new DacDrumTrigger(
                                frameIndex,
                                startSample,
                                KitDacDrum.Kick,
                                MdDrumKit.QuantizeVelocity(amp),
                                null,
                                false,
                                IsFromDmc: true));
                            dmcDacRolesByTick[frameIndex] = KitDacDrum.Kick;
                            stats.Kicks++;
                            break;

                        case DpcmRole.Snare:
                            dacHits.Add(new DacDrumTrigger(
                                frameIndex,
                                startSample,
                                KitDacDrum.Snare,
                                MdDrumKit.QuantizeVelocity(amp),
                                null,
                                false,
                                IsFromDmc: true));
                            dmcDacRolesByTick[frameIndex] = KitDacDrum.Snare;
                            stats.Snares++;
                            break;

                        case DpcmRole.Hat:
                            if (allowFmHats)
                            {
                                var isOpen = analysis.Features.EffectiveDuration > ShortBurstSeconds;
                                fmHats.Add(new FmHatTrigger(frameIndex, startSample, isOpen, amp, PanLeft: true, PanRight: true));
                                dmcHatStartTicks.Add(frameIndex);
                                if (isOpen)
                                {
                                    stats.OpenHats++;
                                }
                                else
                                {
                                    stats.ClosedHats++;
                                }
                            }
                            else
                            {
                                KeepVerbatim(frameIndex, startSample, sampleRef, looping, i, analysis);
                            }

                            break;

                        case DpcmRole.Tom:
                            if (allowFmToms)
                            {
                                var pitchHz = analysis.Features.PitchHz > 0.0
                                    ? Math.Clamp(analysis.Features.PitchHz, MinTomHz, MaxTomHz)
                                    : DefaultTomHz;
                                fmToms.Add(new FmTomTrigger(frameIndex, startSample, pitchHz, amp));
                                stats.Toms++;
                            }
                            else
                            {
                                KeepVerbatim(frameIndex, startSample, sampleRef, looping, i, analysis);
                            }

                            break;

                        default: // DpcmRole.Tonal, DpcmRole.NoiseSfx
                            KeepVerbatim(frameIndex, startSample, sampleRef, looping, i, analysis);
                            break;
                    }
                }

                void KeepVerbatim(int frameIndex, int startSample, SampleRef sampleRef, bool looping, int startListIndex, SampleAnalysis analysis)
                {
                    dacHits.Add(new DacDrumTrigger(
                        frameIndex,
                        startSample,
                        null,
                        DrumVelocity.Loud,
                        sampleRef,
                        looping,
                        IsFromDmc: true));
                    dmcDacRolesByTick[frameIndex] = null;
                    stats.VerbatimDac++;

                    var nextFrameLimit = startListIndex + 1 < dmcStarts.Count ? dmcStarts[startListIndex + 1].FrameIndex : frames.Count;
                    var endSample = looping
                        ? timeline.TotalSamples
                        : startSample + (int)Math.Ceiling(analysis.Decoded.DurationSeconds * Vgm.VgmLog.SampleRate);
                    for (var f = frameIndex; f < nextFrameLimit; f++)
                    {
                        if (f > frameIndex && !frames[f].Dmc.Playing)
                        {
                            break;
                        }

                        if (!looping && frames[f].Sample >= endSample)
                        {
                            break;
                        }

                        verbatimDacBusy[f] = true;
                    }
                }
            }
        }

        // 2. Segment and classify the source noise channel.
        var runs = SegmentNoise(timeline);
        foreach (var run in runs)
        {
            var (role, peakAmplitude, panLeft, panRight) = ClassifyNoiseRun(timeline, run);
            if (role == NoiseDrumRole.Passthrough)
            {
                stats.PassthroughNoise++;
                continue;
            }

            var startFrame = run.StartFrame;
            var startSample = frames[startFrame].Sample;
            if (startSample >= timeline.TotalSamples)
            {
                continue;
            }

            switch (role)
            {
                case NoiseDrumRole.ClosedHat:
                case NoiseDrumRole.OpenHat:
                    if (!allowFmHats)
                    {
                        stats.PassthroughNoise++;
                        break;
                    }

                    MarkUpgraded(noiseUpgraded, run);
                    if (!dmcHatStartTicks.Contains(startFrame))
                    {
                        var isOpen = role == NoiseDrumRole.OpenHat;
                        fmHats.Add(new FmHatTrigger(startFrame, startSample, isOpen, peakAmplitude, panLeft, panRight));
                        if (isOpen)
                        {
                            stats.OpenHats++;
                        }
                        else
                        {
                            stats.ClosedHats++;
                        }
                    }

                    break;

                case NoiseDrumRole.Kick:
                case NoiseDrumRole.Snare:
                    // Do not cut off a sustained verbatim tonal DPCM bass note on CH6 DAC.
                    if (verbatimDacBusy[startFrame])
                    {
                        stats.PassthroughNoise++;
                        break;
                    }

                    var kitDrum = role == NoiseDrumRole.Kick ? KitDacDrum.Kick : KitDacDrum.Snare;
                    if (dmcDacRolesByTick.TryGetValue(startFrame, out var dmcRole))
                    {
                        // If a DPCM drum of the same role (or a 1-2 tick decorative burst) lands on
                        // the exact same tick, merge it into the DPCM CH6 DAC hit; if a distinct
                        // full-length noise drum (e.g. snare over DPCM kick) lands simultaneously,
                        // keep it on the SN76489 so neither drum disappears.
                        var isDecorative = (run.EndFrame - run.StartFrame) <= 2;
                        if (dmcRole == kitDrum || isDecorative)
                        {
                            MarkUpgraded(noiseUpgraded, run);
                            stats.MergedNoise++;
                        }
                        else
                        {
                            stats.PassthroughNoise++;
                        }

                        break;
                    }

                    MarkUpgraded(noiseUpgraded, run);
                    dacHits.Add(new DacDrumTrigger(
                        startFrame,
                        startSample,
                        kitDrum,
                        MdDrumKit.QuantizeVelocity(peakAmplitude),
                        null,
                        false,
                        IsFromDmc: false));
                    if (kitDrum == KitDacDrum.Kick)
                    {
                        stats.Kicks++;
                    }
                    else
                    {
                        stats.Snares++;
                    }

                    break;
            }
        }

        dacHits.Sort(static (a, b) =>
        {
            var cmp = a.StartSample.CompareTo(b.StartSample);
            return cmp != 0 ? cmp : a.FrameIndex.CompareTo(b.FrameIndex);
        });
        fmHats.Sort(static (a, b) => a.StartSample.CompareTo(b.StartSample));
        fmToms.Sort(static (a, b) => a.StartSample.CompareTo(b.StartSample));

        return new MdDrumPlan
        {
            NoiseUpgradedTick = noiseUpgraded,
            DacHits = dacHits,
            FmHatHits = fmHats,
            FmTomHits = fmToms,
            Stats = stats,
            HasRomData = hasRomData,
        };
    }

    private static List<NoiseRun> SegmentNoise(MusicalTimeline timeline)
    {
        var frames = timeline.Frames;
        var runs = new List<NoiseRun>();
        var minRetriggerGapTicks = Math.Max(2, (int)Math.Round(0.035 * timeline.TickHz));

        var inRun = false;
        var runStart = 0;
        var runPeak = 0.0;
        var prevLevel = 0.0;
        var prevRate = 0.0;
        var prevShort = false;

        for (var i = 0; i < frames.Count; i++)
        {
            var noise = frames[i].Noise;
            var audible = NoiseAudible(noise);
            if (!audible)
            {
                if (inRun)
                {
                    runs.Add(new NoiseRun(runStart, i));
                    inRun = false;
                }

                continue;
            }

            var level = Math.Clamp(noise.LinearLevel, 0.0, 1.0);
            var rate = noise.ClockRateHz;

            if (!inRun)
            {
                inRun = true;
                runStart = i;
                runPeak = level;
                prevLevel = level;
                prevRate = rate;
                prevShort = noise.Short;
                continue;
            }

            var rateDiffOctaves = Math.Abs(Math.Log2(rate / prevRate));
            var modeChanged = noise.Short != prevShort;
            var hasDecayed = prevLevel < runPeak * 0.85;
            var upwardJump = prevLevel < runPeak * 0.82 && level >= prevLevel * 1.60 && (level - prevLevel) >= 0.08;

            // Some NES drivers (e.g. Capcom's sweeping snare) step the noise rate smoothly downward
            // every tick while volume decays; keep that sweep as one snare instead of slicing it up.
            var downwardSweep = rate < prevRate && level <= prevLevel && rateDiffOctaves < 1.1;
            var bigRateJump = !downwardSweep && (rateDiffOctaves >= 0.85 || (rateDiffOctaves >= 0.55 && (level >= prevLevel || noise.Retriggered)));
            var retriggerSplit = noise.Retriggered
                && !downwardSweep
                && (level > prevLevel * 1.15
                    || rateDiffOctaves >= 0.25
                    || modeChanged
                    || hasDecayed
                    || (i - runStart) >= minRetriggerGapTicks);

            if (modeChanged || upwardJump || bigRateJump || retriggerSplit)
            {
                runs.Add(new NoiseRun(runStart, i));
                runStart = i;
                runPeak = level;
            }
            else if (level > runPeak)
            {
                runPeak = level;
            }

            prevLevel = level;
            prevRate = rate;
            prevShort = noise.Short;
        }

        if (inRun)
        {
            runs.Add(new NoiseRun(runStart, frames.Count));
        }

        return runs;
    }

    private static (NoiseDrumRole Role, double PeakAmplitude, bool PanLeft, bool PanRight) ClassifyNoiseRun(MusicalTimeline timeline, NoiseRun run)
    {
        var frames = timeline.Frames;
        var count = run.EndFrame - run.StartFrame;
        var durationSec = count / timeline.TickHz;

        var startLevel = Math.Clamp(frames[run.StartFrame].Noise.LinearLevel, 0.0, 1.0);
        var endLevel = Math.Clamp(frames[run.EndFrame - 1].Noise.LinearLevel, 0.0, 1.0);
        var peakLevel = startLevel;
        var peakOffset = 0;

        for (var offset = 1; offset < count; offset++)
        {
            var level = Math.Clamp(frames[run.StartFrame + offset].Noise.LinearLevel, 0.0, 1.0);
            if (level > peakLevel)
            {
                peakLevel = level;
                peakOffset = offset;
            }
        }

        var decayTarget = peakLevel * 0.25;
        var effectiveTicks = count;
        for (var offset = peakOffset; offset < count; offset++)
        {
            var level = Math.Clamp(frames[run.StartFrame + offset].Noise.LinearLevel, 0.0, 1.0);
            if (level < decayTarget)
            {
                effectiveTicks = offset;
                break;
            }
        }

        var effectiveSec = effectiveTicks / timeline.TickHz;

        // Geometric mean of attack-window clock rates weighted by amplitude so the struck timbre
        // drives classification even if the tail shifts slightly.
        var attackLimit = Math.Min(count, Math.Max(1, peakOffset + 2));
        double logRateSum = 0.0, weightSum = 0.0;
        for (var offset = 0; offset < attackLimit; offset++)
        {
            var n = frames[run.StartFrame + offset].Noise;
            var w = Math.Max(0.01, Math.Clamp(n.LinearLevel, 0.0, 1.0));
            logRateSum += w * Math.Log2(n.ClockRateHz);
            weightSum += w;
        }

        var repRateHz = Math.Pow(2.0, logRateSum / weightSum);
        var peakNoise = frames[run.StartFrame + peakOffset].Noise;
        var isShort = peakNoise.Short;
        var panLeft = peakNoise.PanLeft;
        var panRight = peakNoise.PanRight;

        // 1. Separate percussive bursts from sustained/non-percussive noise (wind, engines, SFX).
        if (durationSec <= ShortBurstSeconds)
        {
            if (isShort && durationSec > 0.035 && endLevel >= 0.85 * peakLevel)
            {
                return (NoiseDrumRole.Passthrough, peakLevel, panLeft, panRight);
            }
        }
        else
        {
            // Very long sustained noise (wind, engines, waves) stays on SN76489.
            if (durationSec > MaxDrumTotalSeconds && effectiveSec > MaxDrumEffectiveSeconds)
            {
                return (NoiseDrumRole.Passthrough, peakLevel, panLeft, panRight);
            }

            // Slow fade-in swell is not a struck drum.
            if (peakOffset > 2 && (peakOffset / (double)count) > 0.35 && startLevel < 0.50 * peakLevel)
            {
                return (NoiseDrumRole.Passthrough, peakLevel, panLeft, panRight);
            }

            // A run held near its peak instead of decaying is continuous noise, not percussion.
            if (endLevel >= SustainedEndRatio * peakLevel)
            {
                return (NoiseDrumRole.Passthrough, peakLevel, panLeft, panRight);
            }
        }

        // 2. Classify the percussive burst by clock rate band, decay duration, and short/periodic mode.
        var startRateHz = frames[run.StartFrame].Noise.ClockRateHz;
        var endRateHz = frames[run.EndFrame - 1].Noise.ClockRateHz;
        var sweptDownSnare = durationSec > ShortBurstSeconds && endRateHz <= startRateHz * 0.40;
        var highRateHz = timeline.Source switch
        {
            SoundChip.Sn76489 => HighRateFloorSnHz,
            SoundChip.Nes2A03 => HighRateFloorNesHz,
            _ => HighRateFloorDmgHz,
        };
        NoiseDrumRole role;
        if (sweptDownSnare)
        {
            role = NoiseDrumRole.Snare;
        }
        else if (repRateHz <= LowRateCeilingHz)
        {
            // Low periodic SN76489 noise is typically a pitched bass voice, not a kick drum.
            role = isShort && timeline.Source == SoundChip.Sn76489
                ? NoiseDrumRole.Passthrough
                : NoiseDrumRole.Kick;
        }
        else if (repRateHz >= highRateHz)
        {
            role = durationSec <= ShortBurstSeconds || (effectiveSec <= ShortEffectiveSeconds && durationSec <= ShortEffectiveMaxTotalSeconds)
                ? NoiseDrumRole.ClosedHat
                : NoiseDrumRole.OpenHat;
        }
        else
        {
            if (durationSec <= ShortBurstSeconds)
            {
                role = NoiseDrumRole.ClosedHat;
            }
            else if (isShort && repRateHz >= HighRateFloorSnHz)
            {
                role = NoiseDrumRole.OpenHat;
            }
            else
            {
                role = NoiseDrumRole.Snare;
            }
        }

        return (role, peakLevel, panLeft, panRight);
    }

    private static void MarkUpgraded(bool[] upgraded, NoiseRun run)
    {
        for (var i = run.StartFrame; i < run.EndFrame; i++)
        {
            upgraded[i] = true;
        }
    }

    private static bool NoiseAudible(NoiseVoice noise) =>
        noise.Playing && noise.LinearLevel > 0.0 && noise.ClockRateHz > 0.0;

    private readonly record struct NoiseRun(int StartFrame, int EndFrame);
}
