using System.Globalization;
using SoulConverter.Dmg;
using SoulConverter.Model;
using SoulConverter.Spc;
using SoulConverter.Vgm;

namespace SoulConverter.Sn;

/// <summary>
/// Turns musical state into SN76489 writes, one 60 Hz (or tick) frame at a time: each tone voice
/// becomes one PSG tone, its frequency a period and its volume an attenuation; noise becomes noise.
/// Only voices that sound at some point are written, so a converted sound effect owns only those
/// channels and not ones its source merely sets up or silences. When a DPCM strategy is enabled,
/// source DPCM/DAC percussion (and melodic samples in balanced/full modes) is re-synthesised on
/// PSG noise or borrowed tone channels, always restoring borrowed channels cleanly afterwards.
/// </summary>
internal static class SnWriter
{
    private const double PsgClock = VgmWriter.SnClockHz;
    private const int MaxPeriod = 0x3FF;
    private const int Silent = 15;
    private const int TriangleVolume = 12;

    // The PSG noise generator steps at clock/512, /1024 or /2048 (noise rates 0-2).
    private static readonly double[] NoiseRates = [PsgClock / 512, PsgClock / 1024, PsgClock / 2048];

    public static ChipWriteResult Write(MusicalTimeline source, ConversionOptions options)
    {
        var reduction = PolyphonyReducer.Reduce(source, maxTones: 3);
        var timeline = reduction.Timeline.ToGrid();
        var lift = SpcLift(reduction);
        var frames = timeline.Frames;
        var preset = Preset.For(options.Dpcm);
        var plan = Allocator.Plan(timeline, timeline.Log.DpcmRom, preset, options.DpcmRoles, SnPercussion.CreateTarget(options.TransposeOutOfRange));
        var activePlan = preset.Enabled ? plan : null;
        var tones = frames.Select(frame => new[] { Tone(frame.Tone1), Tone(frame.Tone2), Tone(frame.Tone3) }).ToList();

        // A channel the source only set up or silenced is not claimed.
        var sounding = Enumerable.Range(0, 3).Where(channel => tones.Any(frame => frame[channel].Audible)).ToHashSet();
        var noiseSounds = frames.Any(frame => NoiseAudible(frame.Noise));
        var transposed = false;
        var lastPeriod = new int?[3];
        var lastAttenuation = new int?[4];
        int? noiseControl = null;

        var writer = new VgmWriter(SoundChip.Sn76489);
        for (var index = 0; index < frames.Count; index++)
        {
            writer.WaitUntil(frames[index].Sample);
            if (timeline.LoopFrame == index)
            {
                writer.MarkLoop();
                if (activePlan is not null && activePlan.Stats.Placed > 0)
                {
                    // Re-sync cached PSG state at the loop entry so percussion borrowed near the
                    // end of the track cannot leave stale periods or attenuations after wraparound.
                    Array.Fill(lastPeriod, null);
                    Array.Fill(lastAttenuation, null);
                    noiseControl = null;
                }
            }

            for (var channel = 0; channel < 3; channel++)
            {
                var host = (Host)channel;
                if (activePlan?.ActiveVoice(host, index) is { } borrowed && borrowed.Recipe.Steps is { Count: > 0 } steps)
                {
                    var step = steps[Math.Min(index - borrowed.Tick, steps.Count - 1)];
                    if (step.Period is { } period)
                    {
                        WriteTonePeriod(writer, lastPeriod, channel, period);
                    }

                    transposed |= step.Transposed;
                    WriteAttenuation(writer, lastAttenuation, channel, step.Volume);
                }
                else if (sounding.Contains(channel))
                {
                    var tone = tones[index][channel];
                    if (tone.Audible)
                    {
                        var period = Period(tone.Frequency, options.TransposeOutOfRange, ref transposed);
                        WriteTonePeriod(writer, lastPeriod, channel, period);
                    }

                    WriteAttenuation(writer, lastAttenuation, channel, tone.Audible ? tone.Volume : 0, lift);
                }
                else if (activePlan is not null && activePlan.ReleasedAt(index).Contains(host))
                {
                    WriteAttenuation(writer, lastAttenuation, channel, 0);
                }
            }

            if (activePlan?.ActiveVoice(Host.Ch4, index) is { } borrowedNoise && borrowedNoise.Recipe.Steps is { Count: > 0 } noiseSteps)
            {
                var step = noiseSteps[Math.Min(index - borrowedNoise.Tick, noiseSteps.Count - 1)];
                var isAttack = index == borrowedNoise.Tick;
                if (step.NoiseControl is { } control && (control != noiseControl || isAttack))
                {
                    writer.Write(0, 0xE0 | control);
                    noiseControl = control;
                }

                WriteAttenuation(writer, lastAttenuation, 3, step.Volume);
            }
            else if (noiseSounds)
            {
                // A silent noise keeps its control, so it is not rewritten for nothing. A restart
                // rewrites it, which restarts the PSG generator too.
                var noise = frames[index].Noise;
                var audible = NoiseAudible(noise);
                var control = audible ? NoiseControl(noise) : noiseControl ?? 0;
                if (control != noiseControl || (noise.Retriggered && audible))
                {
                    writer.Write(0, 0xE0 | control);
                    noiseControl = control;
                }

                WriteAttenuation(writer, lastAttenuation, 3, audible ? noise.Volume : 0, lift);
            }
            else if (activePlan is not null && activePlan.ReleasedAt(index).Contains(Host.Ch4))
            {
                WriteAttenuation(writer, lastAttenuation, 3, 0);
            }
        }

        // Silence any percussion voice whose span reached the final frame so it does not keep
        // sounding past the end of the track or leak across a loop jump.
        if (activePlan is not null)
        {
            var tailReleases = activePlan.ReleasedAt(frames.Count);
            if (tailReleases.Count > 0)
            {
                writer.WaitUntil(timeline.TotalSamples);
                foreach (var host in tailReleases)
                {
                    WriteAttenuation(writer, lastAttenuation, (int)host, 0);
                }
            }
        }

        var vgm = writer.Finish(timeline.TotalSamples, timeline.Log.Gd3, $"Converted from {timeline.Source.DisplayName()} by SoulConverter", VgmWriter.HeaderRateFor(timeline.TickHz));
        var result = new ChipWriteResult
        {
            Vgm = vgm,
            Silent = sounding.Count == 0 && !noiseSounds && plan.Stats.Placed == 0,
            RegisterWrites = writer.RegisterWrites,
        };
        result.Output["ticks"] = frames.Count;
        if (lift > 0) result.Output["spc_gain_db"] = 2 * lift;
        result.Output["loop_tick"] = timeline.LoopFrame;
        if (plan.Stats.Hits != 0 || timeline.Log.DpcmRom.Count != 0)
        {
            result.Sections["dpcm"] = plan.ToReportSection(timeline.Log);
        }

        if (reduction.Stats is { } polyStats)
        {
            result.Sections["polyphony"] = polyStats.ToJson();
            if (polyStats.ToWarning(SoundChip.Sn76489) is { } polyWarning)
            {
                result.Warnings.Add(polyWarning);
            }
        }

        AddLosses(result, timeline, plan, transposed);
        return result;
    }

    private static int SpcLift(PolyphonyReduction reduction)
    {
        var lift = Math.Min(SpcLevels.MaxSteps, Attenuation(SpcLevels.Peak(reduction)));
        if (lift == 0) return 0;

        // Four full-scale channels can clip together in libvgm. Leave one channel
        // of headroom in the summed mix, counting the actual 2 dB steps.
        static double Level(int volume) => SnPsg.Amplitude(Attenuation(volume));
        foreach (var frame in reduction.Timeline.Frames)
        {
            if (!frame.Noise.Playing) continue;
            var sum = Level(frame.Tone1.Volume) + Level(frame.Tone2.Volume)
                + Level(frame.Tone3.Volume) + Level(frame.Noise.Volume);
            while (lift > 0 && sum > 3 * SnPsg.Amplitude(lift)) lift--;
        }
        return lift;
    }

    /// <summary>A linear volume 0-15 as a PSG attenuation in 2 dB steps; 0 is silent (15).</summary>
    public static int Attenuation(int volume)
    {
        if (volume <= 0)
        {
            return Silent;
        }

        var decibels = 20 * Math.Log10(15.0 / Math.Min(volume, 15));
        return Math.Clamp((int)Math.Round(decibels / 2), 0, Silent - 1);
    }

    private static void WriteTonePeriod(VgmWriter writer, int?[] lastPeriod, int channel, int period)
    {
        if (lastPeriod[channel] != period)
        {
            writer.Write(0, 0x80 | (channel << 5) | (period & 0x0F));
            writer.Write(0, (period >> 4) & 0x3F);
            lastPeriod[channel] = period;
        }
    }

    private static void WriteAttenuation(VgmWriter writer, int?[] last, int channel, int volume, int lift = 0)
    {
        var attenuation = volume > 0 ? Math.Max(0, Attenuation(volume) - lift) : Silent;
        if (last[channel] != attenuation)
        {
            writer.Write(0, 0x90 | (channel << 5) | attenuation);
            last[channel] = attenuation;
        }
    }

    // The 2A03 triangle has no volume; it plays at 12, where it balances the pulses.
    private static (double Frequency, int Volume, bool Audible) Tone(ToneVoice voice)
    {
        var volume = voice.Timbre == Timbre.Triangle ? TriangleVolume : voice.Volume;
        var audible = voice.Playing && volume > 0 && voice.FrequencyHz > 0;
        return (voice.FrequencyHz, volume, audible);
    }

    private static bool NoiseAudible(NoiseVoice noise) => noise.Playing && noise.Volume > 0 && noise.ClockRateHz > 0;

    // The PSG period of a frequency: clock / (32 * period). Notes too low for its 10 bits rise by
    // octaves, or stay on the lowest note when transposing is off.
    private static int Period(double frequency, bool allowTranspose, ref bool transposed)
    {
        var period = Math.Round(PsgClock / (32 * frequency));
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

    // The nearest of the three noise rates on a log scale, with the periodic or white feedback.
    private static int NoiseControl(NoiseVoice noise)
    {
        var rate = 0;
        for (var candidate = 1; candidate < NoiseRates.Length; candidate++)
        {
            if (Math.Abs(Math.Log(noise.ClockRateHz / NoiseRates[candidate])) < Math.Abs(Math.Log(noise.ClockRateHz / NoiseRates[rate])))
            {
                rate = candidate;
            }
        }

        return (noise.Short ? 0x00 : 0x04) | rate;
    }

    private static void AddLosses(ChipWriteResult result, MusicalTimeline timeline, AllocationPlan plan, bool transposed)
    {
        var frames = timeline.Frames;
        var log = timeline.Log;
        var nes = timeline.Source == SoundChip.Nes2A03;
        if (frames.Any(frame => OffDuty(frame.Tone1) || OffDuty(frame.Tone2)))
        {
            result.Warnings.Add(new ConversionWarning(
                WarningCodes.Duty,
                $"{(nes ? "pulse" : "square")} duty cycles other than 50% play as square waves on the SN76489"));
        }

        if (frames.Any(frame => Tone(frame.Tone3).Audible))
        {
            result.Warnings.Add(new ConversionWarning(
                WarningCodes.Timbre,
                timeline.Source switch
                {
                    SoundChip.Nes2A03 => "the triangle wave plays as a square wave on the SN76489",
                    SoundChip.MegaDriveYm2612 => "FM voices play as square waves on the SN76489",
                    _ => "the wave channel plays as a square tone on the SN76489",
                }));
        }

        if (frames.Any(frame => NoiseAudible(frame.Noise)))
        {
            result.Warnings.Add(new ConversionWarning(WarningCodes.NoiseMapping, "noise pitch is limited to the SN76489's three noise rates"));
            if (frames.Any(frame => NoiseAudible(frame.Noise) && frame.Noise.Short))
            {
                result.Warnings.Add(new ConversionWarning(
                    WarningCodes.PeriodicNoise,
                    $"{(nes ? "short-mode" : timeline.Source == SoundChip.MegaDriveYm2612 ? "PSG periodic" : "7-bit")} noise plays as periodic noise on the SN76489"));
            }
        }

        var hasSampleActivity = frames.Any(frame => frame.Dmc is { Started: true, Sample.Length: > 1 } || frame.Dmc.DirectLevel != 0);
        var hasSampleData = log.DpcmRom.Count != 0 || timeline.PcmSamples is { Count: > 0 };
        var label = timeline.Source == SoundChip.MegaDriveYm2612 ? "YM2612 DAC" : "DPCM";
        if (!plan.Preset.Enabled && hasSampleActivity)
        {
            result.Warnings.Add(new ConversionWarning(
                WarningCodes.DpcmDropped,
                $"{label} samples are dropped: the SN76489 has no sample channel; re-synthesise them with the safe, balanced or full DPCM strategy"));
        }
        else if (plan.Preset.Enabled)
        {
            if (hasSampleActivity && !hasSampleData)
            {
                result.Warnings.Add(new ConversionWarning(
                    WarningCodes.DpcmDropped,
                    $"{label} triggers had no sample data to re-synthesise on the SN76489"));
            }
            else if (plan.Stats.Hits != 0)
            {
                var missed = plan.Stats.DroppedTooCostly + plan.Stats.DroppedNoHost;
                if (missed != 0)
                {
                    result.Warnings.Add(new ConversionWarning(
                        WarningCodes.DpcmHitsDropped,
                        $"{missed} of {plan.Stats.Hits} {label} hits were dropped because no SN76489 channel was free enough to carry them."));
                }

                foreach (var (sample, analysis) in plan.Analyses.OrderByDescending(entry => plan.HitCounts.GetValueOrDefault(entry.Key)))
                {
                    if (!analysis.Overridden && analysis.Confidence < 0.35 && plan.HitCounts.GetValueOrDefault(sample) > 1)
                    {
                        result.Warnings.Add(new ConversionWarning(
                            WarningCodes.DpcmLowConfidence,
                            string.Create(CultureInfo.InvariantCulture, $"sample 0x{sample.Address:X4} was classified as {analysis.Role.ToName()} with low confidence ({analysis.Confidence:0.00}); listen to it and force its role if it is wrong.")));
                    }
                }
            }
        }

        var directDacWrites = log.Writes.Count(write => log.Chip == SoundChip.Nes2A03 && write.Register == 0x11);
        if (directDacWrites > 50 && log.DpcmRom.Count == 0)
        {
            result.Warnings.Add(new ConversionWarning(
                WarningCodes.PcmStream,
                $"{directDacWrites} direct writes to $4011 with no sample data: this song streams PCM in software (usually speech), which cannot be re-synthesised and is not converted."));
        }

        if (frames.Any(frame => frame.StereoSplit))
        {
            result.Warnings.Add(new ConversionWarning(WarningCodes.Stereo, "stereo panning plays as mono on the SN76489"));
        }

        if (transposed)
        {
            result.Warnings.Add(new ConversionWarning(
                WarningCodes.Transposed,
                string.Create(CultureInfo.InvariantCulture, $"notes below {PsgClock / (32 * MaxPeriod):0} Hz are raised by octaves on the SN76489")));
        }

        static bool OffDuty(ToneVoice voice) => Tone(voice).Audible && voice.Timbre == Timbre.Pulse && voice.Duty != 2;
    }
}
