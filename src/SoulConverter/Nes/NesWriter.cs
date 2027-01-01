using System.Globalization;
using System.Text.Json.Nodes;
using SoulConverter.Dmg;
using SoulConverter.Model;
using SoulConverter.Vgm;

namespace SoulConverter.Nes;

/// <summary>
/// Turns musical state into 2A03 register writes, each frame at its own sample position: tone 1
/// and 2 on the pulses, tone 3 on the triangle, noise on noise. Volumes are written as constant
/// volume, so an envelope the source ran arrives as the volume changes it produced; the triangle
/// has no volume and plays on or off. A voice the source never addressed is not written.
/// </summary>
internal static class NesWriter
{
    private const double CpuHz = VgmWriter.NesClockHz;
    private const double NoiseWarnCents = 200.0;
    private const double GainCapPercentile = 95.0;
    private const double TriangleLoudnessWeight = 1.5;
    private const double TriangleVariationWeight = 1.0;

    // On the 2A03 non-linear TND mixer, holding the DMC DAC at its centered level 64 ducks the
    // triangle's peak-to-peak swing from ~0.246 down to ~0.161 (~0.653x).
    private const double DmcTriangleScale = 0.653;

    public static ChipWriteResult Write(MusicalTimeline source, ConversionOptions options)
    {
        var reduction = PolyphonyReducer.Reduce(source, maxTones: 3);
        var timeline = reduction.Timeline;
        var dmcPlan = NesDmcEncoder.Plan(timeline, options.DpcmRoles);
        var (toneMapping, volumeGain) = PlanAssignment(timeline, hasDmc: dmcPlan.PlacedHits > 0);
        var writes = new List<RegisterWrite>();
        var stats = new Stats();
        var pulses = new[] { new Channel(), new Channel() };
        var triangle = new Channel();
        var noise = new Channel();
        var statusWritten = false;
        var dmcInitialized = false;
        var dmcEndSample = 0;
        var dmcLooping = false;

        foreach (var frame in timeline.Frames)
        {
            var sample = frame.Sample;
            foreach (var on in frame.PowerWrites)
            {
                writes.Add(new RegisterWrite(sample, 0x15, on ? 0x0F : 0x00));
                statusWritten = true;
                if (!on)
                {
                    pulses[0] = new Channel();
                    pulses[1] = new Channel();
                    triangle = new Channel();
                    noise = new Channel();
                    dmcEndSample = 0;
                    dmcLooping = false;
                }
            }

            var pulse1Voice = frame.Tone(toneMapping[0]);
            var pulse2Voice = frame.Tone(toneMapping[1]);
            var triangleVoice = frame.Tone(toneMapping[2]);

            if (!statusWritten && (pulse1Voice.Addressed || pulse2Voice.Addressed || triangleVoice.Addressed || frame.Noise.Addressed))
            {
                writes.Add(new RegisterWrite(sample, 0x15, 0x0F));
                statusWritten = true;
            }

            UpdatePulse(writes, sample, 0x00, pulses[0], pulse1Voice, volumeGain, stats, timeline.Source == SoundChip.SnesDsp);
            UpdatePulse(writes, sample, 0x04, pulses[1], pulse2Voice, volumeGain, stats, timeline.Source == SoundChip.SnesDsp);
            UpdateTriangle(writes, sample, triangle, triangleVoice, stats);
            UpdateNoise(writes, sample, noise, frame.Noise, timeline.Source == SoundChip.SnesDsp ? 1 : volumeGain, stats);

            if (frame.Dmc is { Started: true, Sample: { } sampleRef } && dmcPlan.Entries.TryGetValue(sampleRef, out var dmcEntry))
            {
                // Initialize $4011 to centered level 64 on first use, and re-center when cutting an
                // in-flight sample mid-way so the next delta-encoded hit starts from 64 without clipping.
                if (!dmcInitialized || sample < dmcEndSample)
                {
                    writes.Add(new RegisterWrite(sample, 0x11, 64));
                    dmcInitialized = true;
                }

                // Always clear bit 4 before loading the next sample so an in-flight DMC hit (including
                // one still ringing across a loop wraparound) stops and setting bit 4 retriggers cleanly,
                // while preserving bits 0..3.
                writes.Add(new RegisterWrite(sample, 0x15, 0x0F));
                statusWritten = true;

                var control = (frame.Dmc.Looping ? 0x40 : 0x00) | (dmcEntry.RateIndex & 0x0F);
                writes.Add(new RegisterWrite(sample, 0x10, control));
                writes.Add(new RegisterWrite(sample, 0x12, dmcEntry.AddressByte));
                writes.Add(new RegisterWrite(sample, 0x13, dmcEntry.LengthByte));
                writes.Add(new RegisterWrite(sample, 0x15, 0x1F));
                dmcLooping = frame.Dmc.Looping;
                dmcEndSample = dmcLooping ? int.MaxValue : sample + dmcEntry.DurationSamples;
            }
            else if (dmcLooping && !frame.Dmc.Playing)
            {
                writes.Add(new RegisterWrite(sample, 0x15, 0x0F));
                dmcEndSample = 0;
                dmcLooping = false;
            }
        }

        var writer = new VgmWriter(SoundChip.Nes2A03);
        foreach (var block in dmcPlan.Blocks)
        {
            writer.WriteNesDmcBlock(block.Address, block.Payload);
        }

        foreach (var write in writes)
        {
            MarkLoop(writer, timeline.LoopSample, write.Sample);
            writer.WaitUntil(write.Sample);
            writer.Write(write.Register, write.Value);
        }

        var totalSamples = Math.Max(timeline.TotalSamples, writer.Sample);
        MarkLoop(writer, timeline.LoopSample, totalSamples);
        var vgm = writer.Finish(totalSamples, timeline.Log.Gd3, $"Converted from {timeline.Source.DisplayName()} by SoulConverter", VgmWriter.HeaderRateFor(timeline.TickHz));

        var result = new ChipWriteResult
        {
            Vgm = vgm,
            Silent = !timeline.Frames.Any(frame => frame.AnyVoicePlaying) && dmcPlan.PlacedHits == 0,
            RegisterWrites = writes.Count,
            ToneMapping = toneMapping,
        };
        result.Output["loop_sample"] = timeline.LoopSample;

        var log = timeline.Log;
        var noiseCents = new JsonObject();
        foreach (var (index, cents) in stats.NoiseErrorCents.OrderBy(entry => entry.Key))
        {
            noiseCents[index.ToString(CultureInfo.InvariantCulture)] = Math.Round(cents, 1);
        }

        string[] toneNames = timeline.Source switch
        {
            SoundChip.GameBoyDmg => ["DMG CH1", "DMG CH2", "DMG CH3"],
            SoundChip.MegaDriveYm2612 => ["MD voice 1", "MD voice 2", "MD voice 3"],
            _ => ["tone 0", "tone 1", "tone 2"],
        };
        var noiseName = timeline.Source == SoundChip.GameBoyDmg ? "DMG CH4" : "noise";
        var mappingSection = new JsonObject
        {
            ["pulse1"] = $"{toneNames[toneMapping[0]]} -> NES pulse 1",
            ["pulse2"] = $"{toneNames[toneMapping[1]]} -> NES pulse 2",
            ["wave"] = $"{toneNames[toneMapping[2]]} -> NES triangle; its waveform and volume are approximated",
            ["noise"] = $"{noiseName} -> NES noise",
            ["wave_ram_writes"] = log.Chip == SoundChip.GameBoyDmg ? log.Writes.Count(write => write.Register >= GameBoy.WaveRamBase) : 0,
            ["volume_updates"] = stats.VolumeUpdates,
            ["pulse_period_updates"] = stats.PulsePeriods,
            ["wave_period_updates"] = stats.WavePeriods,
            ["noise_period_updates"] = stats.NoisePeriods,
            ["noise_error_cents"] = noiseCents,
        };
        if (dmcPlan.PlacedHits > 0)
        {
            mappingSection["dmc"] = $"{(timeline.Source == SoundChip.MegaDriveYm2612 ? "YM2612 DAC" : "samples")} -> NES DMC (1-bit DPCM)";
        }

        result.Sections["mapping"] = mappingSection;

        if (dmcPlan.PlacedHits > 0 || dmcPlan.DroppedOverflow > 0)
        {
            result.Sections["dmc"] = new JsonObject
            {
                ["samples"] = dmcPlan.Blocks.Count,
                ["rom_bytes"] = dmcPlan.TotalRomBytes,
                ["hits"] = dmcPlan.PlacedHits,
                ["skipped_artifacts"] = dmcPlan.SkippedArtifacts,
                ["dropped_overflow"] = dmcPlan.DroppedOverflow,
            };
        }

        if (reduction.Stats is { } polyStats)
        {
            result.Sections["polyphony"] = polyStats.ToJson();
            if (polyStats.ToWarning(SoundChip.Nes2A03) is { } polyWarning)
            {
                result.Warnings.Add(polyWarning);
            }
        }

        var triangleSource = toneMapping[2];
        if (timeline.Frames.Any(frame => frame.Tone(triangleSource).Playing))
        {
            result.Warnings.Add(timeline.Source switch
            {
                SoundChip.GameBoyDmg => new ConversionWarning(WarningCodes.Timbre, "The Game Boy wave table has no NES equivalent; it plays with the fixed 2A03 triangle waveform, at one volume."),
                SoundChip.MegaDriveYm2612 => new ConversionWarning(WarningCodes.Timbre, "Mega Drive FM timbres play with 2A03 pulses and the fixed-volume triangle."),
                SoundChip.SnesDsp => new ConversionWarning(WarningCodes.Timbre, "The NES triangle plays its SPC part at fixed volume."),
                _ => new ConversionWarning(WarningCodes.Timbre, $"SN76489 tone {triangleSource} plays on the 2A03 triangle, which has its own waveform and no volume control."),
            });
        }

        if (dmcPlan.DroppedOverflow > 0)
        {
            result.Warnings.Add(new ConversionWarning(
                WarningCodes.DpcmDropped,
                $"{dmcPlan.DroppedOverflow} of {dmcPlan.PlayableHits} DAC sample hit(s) exceeded the NES 2A03's 16 KB DMC address window ($C000-$FFFF) and were dropped."));
        }
        else if (dmcPlan.TotalTriggers > 0 && !dmcPlan.HasSampleData)
        {
            result.Warnings.Add(new ConversionWarning(
                WarningCodes.DpcmDropped,
                "Source sample triggers had no PCM data to transcode to the NES 2A03 DMC."));
        }

        if (timeline.Source is SoundChip.Sn76489 or SoundChip.MegaDriveYm2612 && timeline.Frames.Any(frame => frame.Noise is { Playing: true, Short: true }))
        {
            result.Warnings.Add(new ConversionWarning(WarningCodes.PeriodicNoise, "The PSG's periodic noise plays as the 2A03's short-mode noise, at a different pitch."));
        }

        if (timeline.Frames.Any(frame => frame.StereoSplit))
        {
            result.Warnings.Add(new ConversionWarning(WarningCodes.Stereo, "Stereo panning plays as mono on the 2A03."));
        }

        foreach (var (index, cents) in stats.NoiseErrorCents.OrderBy(entry => entry.Key))
        {
            if (Math.Abs(Math.Round(cents, 1)) > NoiseWarnCents)
            {
                result.Warnings.Add(new ConversionWarning(
                    WarningCodes.NoiseMapping,
                    string.Create(CultureInfo.InvariantCulture, $"NES noise period {index} is {Math.Round(cents, 1):+0;-0} cents off the source's noise rate; the 2A03 has no closer one.")));
            }
        }

        return result;
    }

    private static void MarkLoop(VgmWriter writer, int? loopSample, int next)
    {
        if (loopSample is { } loop && !writer.HasLoop && writer.Sample <= loop && loop <= next)
        {
            writer.WaitUntil(loop);
            writer.MarkLoop();
        }
    }

    private static void UpdatePulse(List<RegisterWrite> writes, int sample, int register, Channel channel, ToneVoice voice, double volumeGain, Stats stats, bool preservePhase)
    {
        if (!voice.Addressed)
        {
            return;
        }

        var period = voice.FrequencyHz > 0 ? Period(voice.FrequencyHz, 16.0) : channel.Period ?? 0x7FF;
        var control = (voice.Duty << 6) | 0x30 | ScaledVolume(voice.Playing, voice.Volume, voice.LinearLevel, volumeGain);
        if (voice.Retriggered || (voice.Playing && !channel.Keyed))
        {
            writes.Add(new RegisterWrite(sample, register, control));

            // The sweep unit silences a pulse whose target period overflows, which with the adder
            // on means every note under about 109 Hz; negating keeps the target in range.
            writes.Add(new RegisterWrite(sample, register + 1, 0x08));
            writes.Add(new RegisterWrite(sample, register + 2, period & 0xFF));
            writes.Add(new RegisterWrite(sample, register + 3, 0xF8 | ((period >> 8) & 0x07)));
            channel.Period = period;
            channel.Control = control;
            channel.Keyed = true;
            stats.PulsePeriods++;
            return;
        }

        if (channel.Control != control)
        {
            writes.Add(new RegisterWrite(sample, register, control));
            channel.Control = control;
            stats.VolumeUpdates++;
        }

        if (voice.FrequencyHz > 0 && channel.Period != period)
        {
            writes.Add(new RegisterWrite(sample, register + 2, period & 0xFF));
            // Writing the high byte also restarts the pulse sequencer. Let
            // vibrato run continuously while it stays in the same page.
            if (!preservePhase || channel.Period >> 8 != period >> 8)
            {
                writes.Add(new RegisterWrite(sample, register + 3, 0xF8 | ((period >> 8) & 0x07)));
            }
            channel.Period = period;
            stats.PulsePeriods++;
        }
    }

    private static void UpdateTriangle(List<RegisterWrite> writes, int sample, Channel channel, ToneVoice voice, Stats stats)
    {
        if (!voice.Addressed)
        {
            return;
        }

        var period = voice.FrequencyHz > 0 ? Period(voice.FrequencyHz, 32.0) : channel.Period ?? 0x7FF;
        var control = voice.Playing ? 0xFF : 0x00;
        if (voice.Retriggered || (voice.Playing && !channel.Keyed))
        {
            writes.Add(new RegisterWrite(sample, 0x08, control));
            writes.Add(new RegisterWrite(sample, 0x0A, period & 0xFF));
            writes.Add(new RegisterWrite(sample, 0x0B, 0xF8 | ((period >> 8) & 0x07)));
            channel.Period = period;
            channel.Control = control;
            channel.Keyed = true;
            stats.WavePeriods++;
            return;
        }

        var periodChanged = voice.FrequencyHz > 0 && channel.Period != period;
        if (channel.Control != control)
        {
            writes.Add(new RegisterWrite(sample, 0x08, control));
            channel.Control = control;

            // Silencing the triangle through $4008 clears its linear counter and lets its length
            // counter run out, and neither comes back until $400B is written again.
            if (control != 0 && !periodChanged)
            {
                writes.Add(new RegisterWrite(sample, 0x0B, 0xF8 | ((period >> 8) & 0x07)));
            }
        }

        if (periodChanged)
        {
            writes.Add(new RegisterWrite(sample, 0x0A, period & 0xFF));
            writes.Add(new RegisterWrite(sample, 0x0B, 0xF8 | ((period >> 8) & 0x07)));
            channel.Period = period;
            stats.WavePeriods++;
        }
    }

    private static void UpdateNoise(List<RegisterWrite> writes, int sample, Channel channel, NoiseVoice voice, double volumeGain, Stats stats)
    {
        if (!voice.Addressed)
        {
            return;
        }

        var (index, cents) = NearestNoise(voice.ClockRateHz);
        var noise = index | (voice.Short ? 0x80 : 0);
        var control = 0x30 | ScaledVolume(voice.Playing, voice.Volume, voice.LinearLevel, volumeGain);
        if (voice.Retriggered || (voice.Playing && !channel.Keyed))
        {
            writes.Add(new RegisterWrite(sample, 0x0C, control));
            writes.Add(new RegisterWrite(sample, 0x0E, noise));
            writes.Add(new RegisterWrite(sample, 0x0F, 0xF8));
            channel.Period = noise;
            channel.Control = control;
            channel.Keyed = true;
            stats.NoisePeriods++;
            stats.NoiseErrorCents[index] = cents;
            return;
        }

        if (channel.Control != control)
        {
            writes.Add(new RegisterWrite(sample, 0x0C, control));
            channel.Control = control;
            stats.VolumeUpdates++;
        }

        if (voice.Started && channel.Period != noise)
        {
            writes.Add(new RegisterWrite(sample, 0x0E, noise));
            channel.Period = noise;
            stats.NoisePeriods++;
            stats.NoiseErrorCents[index] = cents;
        }
    }

    // The 2A03 triangle has no volume control, a fixed loud output (roughly equal to a full-scale
    // pulse), and half the pitch resolution. For SN76489 (three identical square waves), keep <= 2
    // active voices on the pulses and, when all three sound, pick the lowest, loudest, steadiest
    // voice for the triangle. For Mega Drive and SPC, PolyphonyReducer already assigned lead/harmony/bass
    // to slots 0/1/2 (keeping <= 2 voices off slot 2). Whenever the triangle
    // sounds, lift the pulses and (except on SPC) noise to match its fixed level, capped at the 95th percentile so
    // only isolated peaks clip.
    private static (int[] ToneMapping, double VolumeGain) PlanAssignment(MusicalTimeline timeline, bool hasDmc)
    {
        if (timeline.Source is not (SoundChip.Sn76489 or SoundChip.MegaDriveYm2612 or SoundChip.SnesDsp))
        {
            return ([0, 1, 2], 1.0);
        }

        var frequencies = new[] { new List<double>(), new List<double>(), new List<double>() };
        var levels = new[] { new List<double>(), new List<double>(), new List<double>() };
        var noiseLevels = new List<double>();
        foreach (var frame in timeline.Frames)
        {
            for (var channel = 0; channel < 3; channel++)
            {
                var tone = frame.Tone(channel);
                if (tone.Playing && tone.FrequencyHz > 0)
                {
                    frequencies[channel].Add(tone.FrequencyHz);
                    levels[channel].Add(tone.LinearLevel);
                }
            }

            if (frame.Noise.Playing && frame.Noise.LinearLevel > 0)
            {
                noiseLevels.Add(frame.Noise.LinearLevel);
            }
        }

        var triangleScale = hasDmc ? DmcTriangleScale : 1.0;
        if (timeline.Source is SoundChip.MegaDriveYm2612 or SoundChip.SnesDsp)
        {
            if (levels[2].Count == 0)
            {
                return ([0, 1, 2], hasDmc ? DmcTriangleScale : 1.0);
            }

            var triangleRms = Math.Sqrt(levels[2].Average(level => level * level));
            var pulseLevels = new List<double>(levels[0].Count + levels[1].Count + noiseLevels.Count);
            pulseLevels.AddRange(levels[0]);
            pulseLevels.AddRange(levels[1]);
            // SPC voices already include the DSP master volume. Balance
            // the pulses against the fixed triangle before DMC ducking.
            if (timeline.Source == SoundChip.SnesDsp)
            {
                return ([0, 1, 2], triangleScale * ComputeTriangleGain(triangleRms, pulseLevels, 1, allowAttenuate: false));
            }
            pulseLevels.AddRange(noiseLevels);
            return ([0, 1, 2], ComputeTriangleGain(triangleRms, pulseLevels, triangleScale, allowAttenuate: hasDmc));
        }

        var active = Enumerable.Range(0, 3).Where(channel => levels[channel].Count > 0).ToArray();
        if (active.Length <= 2)
        {
            if (!active.Contains(2))
            {
                return ([0, 1, 2], 1.0);
            }

            if (active.Contains(0))
            {
                return ([0, 2, 1], 1.0);
            }

            if (active.Contains(1))
            {
                return ([1, 2, 0], 1.0);
            }

            return ([2, 0, 1], 1.0);
        }

        var rms = new double[3];
        var medianHz = new double[3];
        var variation = new double[3];
        for (var channel = 0; channel < 3; channel++)
        {
            var channelLevels = levels[channel];
            var mean = channelLevels.Average();
            var meanSq = channelLevels.Average(level => level * level);
            var variance = channelLevels.Average(level => (level - mean) * (level - mean));
            rms[channel] = Math.Sqrt(meanSq);
            variation[channel] = mean > 0 ? Math.Sqrt(variance) / mean : 0.0;
            frequencies[channel].Sort();
            medianHz[channel] = frequencies[channel][frequencies[channel].Count / 2];
        }

        var maxRms = rms.Max();
        var triangleChannel = 2;
        var bestScore = double.PositiveInfinity;
        for (var channel = 0; channel < 3; channel++)
        {
            var score = Math.Log2(medianHz[channel])
                - (TriangleLoudnessWeight * Math.Log2(rms[channel] / maxRms))
                + (TriangleVariationWeight * variation[channel]);

            // Tie-break toward higher channel indices so identical voices keep [0, 1, 2].
            if (score <= bestScore + 1e-6)
            {
                bestScore = score;
                triangleChannel = channel;
            }
        }

        var pulseChannels = Enumerable.Range(0, 3).Where(channel => channel != triangleChannel).ToArray();
        int[] mapping = [pulseChannels[0], pulseChannels[1], triangleChannel];

        var otherLevels = new List<double>(levels[pulseChannels[0]].Count + levels[pulseChannels[1]].Count + noiseLevels.Count);
        otherLevels.AddRange(levels[pulseChannels[0]]);
        otherLevels.AddRange(levels[pulseChannels[1]]);
        otherLevels.AddRange(noiseLevels);
        return (mapping, ComputeTriangleGain(rms[triangleChannel], otherLevels, triangleScale, allowAttenuate: false));
    }

    // When DMC sits centered at $4011 = 64, the 2A03 TND mixer ducks the triangle by ~0.65x and
    // leaves DPCM percussion quieter than full-scale pulses; allowing gain < 1.0 pulls the pulses
    // down to match the ducked triangle and drums instead of letting pulses overpower the mix.
    private static double ComputeTriangleGain(double triangleRms, List<double> otherLevels, double triangleScale, bool allowAttenuate)
    {
        if (otherLevels.Count == 0 || triangleRms <= 0)
        {
            return allowAttenuate ? triangleScale : 1.0;
        }

        var idealGain = triangleScale / triangleRms;
        var capLevel = Percentile(otherLevels, GainCapPercentile);
        var maxSafeGain = capLevel > 0 ? 1.0 / capLevel : idealGain;
        var minGain = allowAttenuate ? 0.45 : 1.0;
        var upperBound = allowAttenuate ? Math.Min(triangleScale, maxSafeGain) : maxSafeGain;
        return Math.Clamp(idealGain, minGain, Math.Max(minGain, upperBound));
    }

    // Without scaling (gain == 1), keep the source's 0-15 volume as-is; when boosting or
    // attenuating, scale from the unquantised linear level to avoid double-rounding.
    private static int ScaledVolume(bool playing, int volume, double linearLevel, double gain) =>
        !playing
            ? 0
            : Math.Abs(gain - 1.0) < 1e-6
                ? Math.Clamp(volume, 0, 15)
                : Math.Clamp((int)Math.Round(15.0 * linearLevel * gain), 1, 15);

    private static double Percentile(List<double> values, double percent)
    {
        values.Sort();
        var rank = percent / 100.0 * (values.Count - 1);
        var lower = (int)Math.Floor(rank);
        var upper = Math.Min(lower + 1, values.Count - 1);
        return values[lower] + ((rank - lower) * (values[upper] - values[lower]));
    }

    // The 2A03 timer value of a frequency: cpu / (divider * (period + 1)).
    private static int Period(double frequencyHz, double divider) =>
        (int)Math.Clamp(Math.Round((CpuHz / (divider * frequencyHz)) - 1), 0, 0x7FF);

    // The nearest of the sixteen noise periods on a log scale, and its error in cents.
    private static (int Index, double Cents) NearestNoise(double targetHz)
    {
        if (targetHz <= 0)
        {
            return (0, 0.0);
        }

        var best = 0;
        var bestError = double.PositiveInfinity;
        for (var index = 0; index < NesApu.NoisePeriodTable.Length; index++)
        {
            var error = Math.Abs(Math.Log2(CpuHz / NesApu.NoisePeriodTable[index] / targetHz));
            if (error < bestError)
            {
                best = index;
                bestError = error;
            }
        }

        return (best, 1200.0 * Math.Log2(CpuHz / NesApu.NoisePeriodTable[best] / targetHz));
    }

    private sealed class Channel
    {
        public int? Period;
        public int? Control;

        /// <summary>The channel's length counter has been loaded, so a volume is enough to make it sound.</summary>
        public bool Keyed;
    }

    private sealed class Stats
    {
        public int VolumeUpdates;
        public int PulsePeriods;
        public int WavePeriods;
        public int NoisePeriods;

        public Dictionary<int, double> NoiseErrorCents { get; } = [];
    }
}
