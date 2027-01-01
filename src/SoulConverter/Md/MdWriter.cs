using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using SoulConverter.Analysis;
using SoulConverter.Dmg;
using SoulConverter.Model;
using SoulConverter.Sn;
using SoulConverter.Vgm;

namespace SoulConverter.Md;

/// <summary>
/// Turns musical state into a Sega Mega Drive VGM log declaring YM2612 (7670454 Hz) and SN76489
/// (3579545 Hz). Tonal voices play on YM2612 FM channels using patches matched to the source
/// timbre (12.5%/25%/50% pulse, triangle, wave), preserving TL volume dynamics and L/R stereo
/// panning; noise plays on the onboard SN76489; and NES DPCM samples are transcoded into a
/// <c>0x67</c> type <c>0x00</c> PCM bank played natively on YM2612 channel 6 in DAC mode.
/// </summary>
internal static partial class MdWriter
{
    private const double FmClock = VgmWriter.Ym2612ClockHz;
    private const double PsgClock = VgmWriter.SnClockHz;
    private const int MaxPsgPeriod = 0x3FF;
    private const double FixedNoiseMaxErrorOctaves = 0.35;

    // Onboard SN76489 fixed noise clock rates (rate 0, 1, 2).
    private static readonly double[] PsgNoiseRates = [PsgClock / 512.0, PsgClock / 1024.0, PsgClock / 2048.0];

    // Timbre-matched 2-op patches on Algorithm 2: (S1 + (S2->S3)) -> S4, with S2/S3 muted so S1
    // (with feedback FB) modulates the sole carrier S4.
    private static readonly FmPatch PatchPulse12_5 = new(Feedback: 5, ModMul: 1, ModTl: 12);
    private static readonly FmPatch PatchPulse25 = new(Feedback: 2, ModMul: 1, ModTl: 20);
    private static readonly FmPatch PatchPulse50 = new(Feedback: 0, ModMul: 2, ModTl: 28);
    private static readonly FmPatch PatchTriangle = new(Feedback: 0, ModMul: 2, ModTl: 44);
    private static readonly FmPatch PatchWave = new(Feedback: 1, ModMul: 1, ModTl: 32);

    public static ChipWriteResult Write(MusicalTimeline source, ConversionOptions options)
    {
        var timeline = source.ToGrid();
        var arrangement = source.Source == SoundChip.SnesDsp ? FmArrangement.Arrange(timeline) : null;
        timeline = arrangement?.Timeline ?? timeline;
        var frames = timeline.Frames;
        var events = new List<MdEvent>();
        var sequence = 0;
        var upgradeDrums = arrangement is null && options.MegaDriveDrums == MegaDriveDrums.Kit;
        var sourceToneCount = frames.Count > 0 ? frames.Max(frame => frame.ToneCount) : 3;

        List<byte> pcmBank;
        int dacSamples;
        int dacHits;
        bool hasDac;
        bool fmDrumsSounded = false;
        MdDrumPlan? drumPlan = null;

        // 1. Build CH6 DAC bank and schedule DAC / FM percussion depending on drum mode.
        if (source.Percussion.Count > 0)
        {
            hasDac = true;
            dacHits = source.Percussion.Count;
            dacSamples = source.Percussion.Select(hit => hit.Waveform).Distinct().Count();
            pcmBank = SchedulePercussion(source, events, ref sequence);
        }
        else if (upgradeDrums)
        {
            var spareBeforeDac = Math.Max(0, 5 - sourceToneCount);
            drumPlan = MdDrumClassifier.Plan(
                timeline,
                options,
                allowFmHats: spareBeforeDac >= 1,
                allowFmToms: spareBeforeDac >= 2);
            (pcmBank, var kitEntries, var verbatimEntries, dacSamples, dacHits) = BuildKitDacBank(timeline, drumPlan);
            hasDac = pcmBank.Count > 0 && dacHits > 0;
            if (hasDac)
            {
                ScheduleKitDacPlayback(timeline, drumPlan, kitEntries, verbatimEntries, events, ref sequence);
            }
        }
        else
        {
            (pcmBank, var dacEntries, dacHits) = BuildDacBank(timeline);
            dacSamples = dacEntries.Count;
            hasDac = pcmBank.Count > 0 && dacHits > 0;
            if (hasDac)
            {
                ScheduleDacPlayback(timeline, dacEntries, events, ref sequence);
            }
        }

        if (hasDac)
        {
            events.Add(MdEvent.Ym(0, sequence++, 0, 0x2B, 0x80));
            events.Add(MdEvent.Ym(0, sequence++, 0, 0x2A, 0x80));
            events.Add(MdEvent.Ym(0, sequence++, 1, 0xB6, 0xC0));
        }

        // 2. Map tonal voices onto YM2612 FM channels (0..4 if DAC uses CH6, else 0..5).
        var maxFmChannels = hasDac ? 5 : 6;
        var toneCount = Math.Min(maxFmChannels, sourceToneCount);
        var fmStates = Enumerable.Range(0, toneCount).Select(_ => new FmChannelState()).ToArray();
        var fmSounded = false;
        var mixGain = arrangement == null ? 1.0 : SpcMixGain(frames);

        // 2b. Place upgraded FM hi-hats and toms on spare FM channels (CH4 / CH5), never stealing melodic channels.
        if (drumPlan is not null)
        {
            var hatChannel = toneCount < maxFmChannels ? toneCount : -1;
            var tomChannel = toneCount + 1 < maxFmChannels
                ? toneCount + 1
                : (drumPlan.FmHatHits.Count == 0 ? hatChannel : -1);

            if (hatChannel >= 0 && drumPlan.FmHatHits.Count > 0)
            {
                ScheduleFmHats(drumPlan.FmHatHits, hatChannel, timeline.TotalSamples, timeline.LoopSample, events, ref sequence);
                fmDrumsSounded = true;
            }

            if (tomChannel >= 0 && drumPlan.FmTomHits.Count > 0)
            {
                ScheduleFmToms(drumPlan.FmTomHits, tomChannel, timeline.TotalSamples, timeline.LoopSample, events, ref sequence);
                fmDrumsSounded = true;
            }
        }

        // 3. Map noise (or passthrough non-percussive noise in kit mode) onto the onboard SN76489 noise channel.
        var noiseSounds = drumPlan is null
            ? frames.Any(frame => NoiseAudible(frame.Noise))
            : frames.Where((frame, idx) => NoiseAudible(frame.Noise) && !drumPlan.NoiseUpgradedTick[idx]).Any();
        int? lastNoiseControl = null;
        int? lastNoiseAtten = null;
        int? lastTone2Period = null;
        var tone2Muted = false;
        var noiseSplit = false;

        for (var index = 0; index < frames.Count; index++)
        {
            var frame = frames[index];
            var sample = frame.Sample;

            for (var ch = 0; ch < toneCount; ch++)
            {
                // On a repeat the chip still holds the last frame. Re-establish
                // the six slots here, including those silent at the loop point.
                if (arrangement is not null && index == timeline.LoopFrame)
                {
                    events.Add(MdEvent.Ym(sample, sequence++, 0, 0x28, ch < 3 ? ch : ch + 1));
                    fmStates[ch] = new FmChannelState();
                }
                var voice = ch < frame.ToneCount ? frame.Tone(ch) : default;
                if (mixGain < 1 && voice.Playing)
                    voice = voice with { Amplitude = voice.LinearLevel * mixGain };
                fmSounded |= UpdateFmChannel(events, ref sequence, sample, ch, voice, fmStates[ch], upgradeDrums);
            }

            if (noiseSounds)
            {
                var noise = frame.Noise;
                var audible = NoiseAudible(noise) && (drumPlan is null || !drumPlan.NoiseUpgradedTick[index]);
                noiseSplit |= audible && noise.PanLeft != noise.PanRight;
                UpdatePsgNoise(events, ref sequence, sample, noise, audible, ref lastNoiseControl, ref lastNoiseAtten, ref lastTone2Period, ref tone2Muted);
            }
        }

        // 4. Emit the VGM stream in strict chronological order, preserving loop point and compact 0x8n DAC waits.
        events.Sort(static (a, b) =>
        {
            var cmp = a.Sample.CompareTo(b.Sample);
            if (cmp != 0)
            {
                return cmp;
            }

            cmp = a.Priority.CompareTo(b.Priority);
            return cmp != 0 ? cmp : a.Sequence.CompareTo(b.Sequence);
        });

        var writer = new VgmWriter(SoundChip.MegaDriveYm2612);
        if (hasDac)
        {
            writer.WritePcmDataBank(CollectionsMarshal.AsSpan(pcmBank));
        }

        var loopSample = timeline.LoopSample;
        var totalSamples = Math.Max(timeline.TotalSamples, events.Count > 0 ? events[^1].Sample : 0);
        var pcmOffset = 0;

        for (var index = 0; index < events.Count; index++)
        {
            var ev = events[index];
            var justMarkedLoop = MarkLoopIfDue(writer, loopSample, ev.Sample);
            if (justMarkedLoop && hasDac && NextDacEventIsContinuation(events, index))
            {
                // Re-sync the PCM bank pointer right after the loop marker when a DAC hit crosses the loop.
                writer.SeekPcmBank(pcmOffset);
            }

            if (ev.Sample > writer.Sample)
            {
                writer.WaitUntil(ev.Sample);
            }

            switch (ev.Kind)
            {
                case EventKind.Ym2612:
                    writer.WriteYm2612(ev.Port, ev.Register, ev.Value);
                    break;
                case EventKind.Psg:
                    writer.WritePsg(ev.Value);
                    break;
                case EventKind.PcmSeek:
                    writer.SeekPcmBank(ev.Value);
                    pcmOffset = ev.Value;
                    break;
                case EventKind.DacByte:
                    var nextSample = index + 1 < events.Count ? events[index + 1].Sample : totalSamples;
                    if (loopSample is { } loop && !writer.HasLoop && loop > writer.Sample)
                    {
                        nextSample = Math.Min(nextSample, loop);
                    }

                    var wait = Math.Clamp(nextSample - writer.Sample, 0, 15);
                    writer.WriteDacAndWait(wait);
                    pcmOffset++;
                    break;
            }
        }

        MarkLoopIfDue(writer, loopSample, totalSamples);
        var vgm = writer.Finish(totalSamples, timeline.Log.Gd3, $"Converted from {timeline.Source.DisplayName()} by SoulConverter", VgmWriter.HeaderRateFor(timeline.TickHz));

        var result = new ChipWriteResult
        {
            Vgm = vgm,
            Silent = !fmSounded && !noiseSounds && !hasDac && !fmDrumsSounded,
            RegisterWrites = writer.RegisterWrites,
        };
        if (arrangement?.Stats is { } stats)
        {
            result.Sections["polyphony"] = stats.ToJson();
            var hits = frames.SelectMany(frame => frame.AllTones!).Where(t => t.Retriggered && FmArrangement.IsDrum(t.Timbre));
            result.Output["fm_percussion"] = new JsonObject(hits.GroupBy(t => t.Timbre)
                .Select(g => KeyValuePair.Create(g.Key.ToString().ToLowerInvariant(), (JsonNode?)JsonValue.Create(g.Count()))));
            if (stats.ToWarning(SoundChip.MegaDriveYm2612) is { } warning) result.Warnings.Add(warning);
        }
        result.Output["ticks"] = frames.Count;
        result.Output["loop_tick"] = timeline.LoopFrame;

        if (hasDac)
        {
            result.Sections["dac"] = new JsonObject
            {
                ["bank_bytes"] = pcmBank.Count,
                ["samples"] = dacSamples,
                ["hits"] = dacHits,
            };
        }

        if (drumPlan is not null)
        {
            result.Sections["md_drums"] = drumPlan.Stats.ToJson();
        }

        if (noiseSplit)
        {
            result.Warnings.Add(new ConversionWarning(
                WarningCodes.Stereo,
                "noise stereo panning plays as mono on the Mega Drive SN76489"));
        }

        // Report missing sample ROM if the source triggered DPCM without any sample data.
        var romMissing = drumPlan is null ? !hasDac : !drumPlan.HasRomData;
        if (romMissing && frames.Any(frame => frame.Dmc is { Started: true, Sample.Length: > 1 } || frame.Dmc.DirectLevel != 0))
        {
            result.Warnings.Add(new ConversionWarning(
                WarningCodes.DpcmDropped,
                "DPCM triggers had no sample ROM data to transcode to the YM2612 DAC"));
        }

        return result;
    }

    private static bool NextDacEventIsContinuation(List<MdEvent> events, int startIndex)
    {
        for (var i = startIndex; i < events.Count; i++)
        {
            if (events[i].Kind == EventKind.PcmSeek)
            {
                return false;
            }

            if (events[i].Kind == EventKind.DacByte)
            {
                return true;
            }
        }

        return false;
    }

    private static bool MarkLoopIfDue(VgmWriter writer, int? loopSample, int nextSample)
    {
        if (loopSample is { } loop && !writer.HasLoop && writer.Sample <= loop && loop <= nextSample)
        {
            writer.WaitUntil(loop);
            writer.MarkLoop();
            return true;
        }

        return false;
    }

    private static bool UpdateFmChannel(
        List<MdEvent> events,
        ref int sequence,
        int sample,
        int channel,
        ToneVoice voice,
        FmChannelState state,
        bool kitMix)
    {
        var port = channel < 3 ? 0 : 1;
        var chOffset = channel % 3;
        var keyCode = channel < 3 ? channel : channel + 1;
        var amplitude = EffectiveAmplitude(voice, kitMix);
        var audible = voice.Playing && voice.FrequencyHz > 0.0 && amplitude > 0.0;

        if (!audible)
        {
            if (state.Active)
            {
                events.Add(MdEvent.Ym(sample, sequence++, 0, 0x28, keyCode));
                SetCarrierTl(events, ref sequence, sample, port, chOffset, state, 127);
                state.Active = false;
            }

            return false;
        }

        var patch = SelectPatch(voice);
        var (fnum, block) = Ym2612.EncodeFrequency(voice.FrequencyHz, FmClock);
        var tl = Ym2612.LinearToTotalLevel(amplitude);
        var pan = (voice.PanLeft ? 0x80 : 0) | (voice.PanRight ? 0x40 : 0);
        if (pan == 0)
        {
            pan = 0xC0;
        }

        var role = IsSpcPatch(voice.Timbre) ? voice.Timbre : (Timbre?)null;
        var noteOn = !state.Active || voice.Retriggered || state.Role != role;
        if (noteOn && state.Active)
        {
            events.Add(MdEvent.Ym(sample, sequence++, 0, 0x28, keyCode));
        }

        if (role != null)
        {
            if (state.Role != voice.Timbre)
            {
                InitSpcChannel(events, ref sequence, sample, port, chOffset, voice.Timbre);
                state.CarrierTl = -1;
                state.Role = voice.Timbre;
            }
        }
        else if (!state.Initialized || state.Role != null)
        {
            state.Role = null;
            state.CarrierTl = -1;
            InitFmChannel(events, ref sequence, sample, port, chOffset, patch);
            state.Initialized = true;
            state.Patch = patch;
        }
        else if (state.Patch != patch)
        {
            ApplyPatch(events, ref sequence, sample, port, chOffset, patch);
            state.Patch = patch;
        }

        if (state.Pan != pan)
        {
            events.Add(MdEvent.Ym(sample, sequence++, port, 0xB4 + chOffset, pan));
            state.Pan = pan;
        }

        if (state.FNum != fnum || state.Block != block)
        {
            var high = ((block & 0x07) << 3) | ((fnum >> 8) & 0x07);
            var low = fnum & 0xFF;
            events.Add(MdEvent.Ym(sample, sequence++, port, 0xA4 + chOffset, high));
            events.Add(MdEvent.Ym(sample, sequence++, port, 0xA0 + chOffset, low));
            state.FNum = fnum;
            state.Block = block;
        }

        SetCarrierTl(events, ref sequence, sample, port, chOffset, state, tl);

        if (noteOn)
        {
            // SPC instruments use all four operators, the simpler patches use S1 and S4.
            events.Add(MdEvent.Ym(sample, sequence++, 0, 0x28, (state.Role != null ? 0xF0 : 0x90) | keyCode));
        }

        state.Active = true;
        return true;
    }

    private static void InitFmChannel(List<MdEvent> events, ref int sequence, int sample, int port, int chOffset, FmPatch patch)
    {
        // Mute unused operators S2 (+0x08) and S3 (+0x04), set instant attack/release on active ops S1 (+0x00) and S4 (+0x0C).
        int[] offsets = [0x00, 0x08, 0x04, 0x0C];
        for (var op = 0; op < 4; op++)
        {
            var regOff = offsets[op] + chOffset;
            var mul = op == 0 ? patch.ModMul : 1;
            var tl = op == 0 ? patch.ModTl : 127; // S4 TL set right after; S2/S3 stay muted at 127
            events.Add(MdEvent.Ym(sample, sequence++, port, 0x30 + regOff, mul & 0x0F));
            events.Add(MdEvent.Ym(sample, sequence++, port, 0x40 + regOff, tl & 0x7F));
            events.Add(MdEvent.Ym(sample, sequence++, port, 0x50 + regOff, 0x1F)); // AR = 31 (instant)
            events.Add(MdEvent.Ym(sample, sequence++, port, 0x60 + regOff, 0x00)); // D1R = 0
            events.Add(MdEvent.Ym(sample, sequence++, port, 0x70 + regOff, 0x00)); // D2R = 0 (infinite sustain)
            events.Add(MdEvent.Ym(sample, sequence++, port, 0x80 + regOff, 0x0F)); // SL = 0, RR = 15 (fast release)
            events.Add(MdEvent.Ym(sample, sequence++, port, 0x90 + regOff, 0x00)); // SSG-EG off
        }

        // Algorithm 2 + feedback on S1.
        events.Add(MdEvent.Ym(sample, sequence++, port, 0xB0 + chOffset, ((patch.Feedback & 0x07) << 3) | 0x02));
    }

    private static void ApplyPatch(List<MdEvent> events, ref int sequence, int sample, int port, int chOffset, FmPatch patch)
    {
        events.Add(MdEvent.Ym(sample, sequence++, port, 0x30 + chOffset, patch.ModMul & 0x0F));
        events.Add(MdEvent.Ym(sample, sequence++, port, 0x40 + chOffset, patch.ModTl & 0x7F));
        events.Add(MdEvent.Ym(sample, sequence++, port, 0xB0 + chOffset, ((patch.Feedback & 0x07) << 3) | 0x02));
    }

    private static void SetCarrierTl(List<MdEvent> events, ref int sequence, int sample, int port, int chOffset, FmChannelState state, int tl)
    {
        if (state.CarrierTl != tl)
        {
            events.Add(MdEvent.Ym(sample, sequence++, port, 0x4C + chOffset, tl & 0x7F));
            if (state.Role is Timbre.Snare or Timbre.Cymbal)
            {
                var attack = Math.Min(127, tl + (state.Role == Timbre.Snare ? 5 : 4));
                events.Add(MdEvent.Ym(sample, sequence++, port, 0x48 + chOffset, attack));
            }
            state.CarrierTl = tl;
        }
    }

    private static double EffectiveAmplitude(ToneVoice voice, bool kitMix)
    {
        if (!voice.Playing)
        {
            return 0.0;
        }

        // Balance the NES fixed-level triangle slightly below full-scale pulses in faithful mode.
        // In kit mode, give melodic FM voices authentic Mega Drive headroom (TL 14..22, matching
        // commercial YM2612 mixes) so full-scale 8-bit DAC kicks and snares punch over the melody.
        if (voice.Timbre == Timbre.Triangle)
        {
            return kitMix ? MdDrumKit.MelodicBassMixGain : 0.85;
        }

        var level = Math.Clamp(voice.LinearLevel, 0.0, 1.0);
        return kitMix ? level * MdDrumKit.MelodicLeadMixGain : level;
    }

    private static FmPatch SelectPatch(ToneVoice voice) => voice.Timbre switch
    {
        Timbre.Noise => new FmPatch(7, 13, 2),
        Timbre.Triangle => PatchTriangle,
        Timbre.Wave => PatchWave,
        Timbre.Square => PatchPulse50,
        Timbre.Pulse => voice.Duty switch
        {
            0 => PatchPulse12_5,
            1 or 3 => PatchPulse25,
            _ => PatchPulse50,
        },
        _ => PatchPulse50,
    };

    private static bool NoiseAudible(NoiseVoice noise) => noise.Playing && noise.LinearLevel > 0.0 && noise.ClockRateHz > 0.0;

    private static void UpdatePsgNoise(
        List<MdEvent> events,
        ref int sequence,
        int sample,
        NoiseVoice noise,
        bool audible,
        ref int? lastControl,
        ref int? lastAtten,
        ref int? lastTone2Period,
        ref bool tone2Muted)
    {
        if (audible)
        {
            var (control, tone2Period) = SelectPsgNoise(noise);
            if (tone2Period is { } period)
            {
                if (!tone2Muted)
                {
                    events.Add(MdEvent.Psg(sample, sequence++, 0xDF)); // keep PSG tone 2 muted while it clocks noise
                    tone2Muted = true;
                }

                if (lastTone2Period != period)
                {
                    events.Add(MdEvent.Psg(sample, sequence++, 0xC0 | (period & 0x0F)));
                    events.Add(MdEvent.Psg(sample, sequence++, (period >> 4) & 0x3F));
                    lastTone2Period = period;
                }
            }

            if (control != lastControl || noise.Retriggered)
            {
                events.Add(MdEvent.Psg(sample, sequence++, 0xE0 | control));
                lastControl = control;
            }
        }

        var atten = !audible
            ? 15
            : Math.Clamp((int)Math.Round(-20.0 * Math.Log10(Math.Min(noise.LinearLevel, 1.0)) / 2.0), 0, 14);
        if (lastAtten != atten)
        {
            events.Add(MdEvent.Psg(sample, sequence++, 0xF0 | atten));
            lastAtten = atten;
        }
    }

    // Uses one of the three fixed PSG noise rates when close, or clocks noise from silent PSG tone 2
    // so wider-range NES/DMG noise frequencies land accurately.
    private static (int Control, int? Tone2Period) SelectPsgNoise(NoiseVoice noise)
    {
        var bestFixed = 0;
        var bestError = double.PositiveInfinity;
        for (var candidate = 0; candidate < PsgNoiseRates.Length; candidate++)
        {
            var error = Math.Abs(Math.Log2(noise.ClockRateHz / PsgNoiseRates[candidate]));
            if (error < bestError)
            {
                bestError = error;
                bestFixed = candidate;
            }
        }

        var modeBit = noise.Short ? 0x00 : 0x04;
        if (bestError <= FixedNoiseMaxErrorOctaves)
        {
            return (modeBit | bestFixed, null);
        }

        var period = (int)Math.Clamp(Math.Round(PsgClock / (32.0 * noise.ClockRateHz)), 1, MaxPsgPeriod);
        return (modeBit | 0x03, period);
    }

    private static (List<byte> Bank, Dictionary<SampleRef, DacBankEntry> Entries, int Hits) BuildDacBank(MusicalTimeline timeline)
    {
        var bank = new List<byte>();
        var entries = new Dictionary<SampleRef, DacBankEntry>();
        var rom = timeline.Log.DpcmRom;
        var preDecoded = timeline.PcmSamples;
        var hits = 0;

        if (rom.Count == 0 && (preDecoded is null || preDecoded.Count == 0))
        {
            return (bank, entries, 0);
        }

        foreach (var frame in timeline.Frames)
        {
            if (frame.Dmc is not { Started: true, Sample: { } sampleRef })
            {
                continue;
            }

            hits++;
            if (entries.ContainsKey(sampleRef))
            {
                continue;
            }

            var decoded = preDecoded is not null && preDecoded.TryGetValue(sampleRef, out var existing)
                ? existing
                : Dpcm.Decode(rom, sampleRef);
            if (decoded.Waveform.Length == 0)
            {
                continue;
            }

            entries[sampleRef] = AppendDecodedToBank(bank, decoded);
        }

        return (bank, entries, hits);
    }

    private static void ScheduleDacPlayback(
        MusicalTimeline timeline,
        Dictionary<SampleRef, DacBankEntry> entries,
        List<MdEvent> events,
        ref int sequence)
    {
        var frames = timeline.Frames;
        var starts = new List<(int FrameIndex, int Sample, SampleRef Ref, bool Looping)>();
        for (var index = 0; index < frames.Count; index++)
        {
            if (frames[index].Dmc is { Started: true, Sample: { } sampleRef } && entries.ContainsKey(sampleRef))
            {
                starts.Add((index, frames[index].Sample, sampleRef, frames[index].Dmc.Looping));
            }
        }

        for (var i = 0; i < starts.Count; i++)
        {
            var (frameIndex, startSample, sampleRef, looping) = starts[i];
            var entry = entries[sampleRef];
            var nextStartSample = i + 1 < starts.Count ? starts[i + 1].Sample : timeline.TotalSamples;

            // Stop early if the source explicitly silenced the sample channel before the next trigger.
            var endSample = nextStartSample;
            var silencedEarly = false;
            var nextFrameLimit = i + 1 < starts.Count ? starts[i + 1].FrameIndex : frames.Count;
            for (var f = frameIndex + 1; f < nextFrameLimit; f++)
            {
                if (!frames[f].Dmc.Playing)
                {
                    if (frames[f].Sample < endSample)
                    {
                        endSample = frames[f].Sample;
                        silencedEarly = true;
                    }

                    break;
                }
            }

            if (endSample <= startSample)
            {
                continue;
            }

            EmitDacTrigger(entry, startSample, endSample, looping, silencedEarly, events, ref sequence);
        }
    }

    private static void EmitDacTrigger(
        DacBankEntry entry,
        int startSample,
        int endSample,
        bool looping,
        bool silencedEarly,
        List<MdEvent> events,
        ref int sequence)
    {
        events.Add(MdEvent.Seek(startSample, sequence++, entry.Offset));
        var t = startSample;
        var pos = 0;
        var centered = false;
        while (t < endSample)
        {
            events.Add(MdEvent.Dac(t, sequence++));
            pos++;
            t += entry.Step;
            if (pos >= entry.Length)
            {
                if (looping && t < endSample)
                {
                    events.Add(MdEvent.Seek(t, sequence++, entry.Offset));
                    pos = 0;
                }
                else
                {
                    // Play the trailing neutral 0x80 byte to return the DAC to center.
                    if (t < endSample)
                    {
                        events.Add(MdEvent.Dac(t, sequence++));
                        centered = true;
                    }

                    break;
                }
            }
        }

        // If truncated early by a channel mute (not another sample starting immediately), reset DAC to center.
        if (silencedEarly && !centered)
        {
            events.Add(MdEvent.Ym(endSample, sequence++, 0, 0x2A, 0x80));
        }
    }

    private static (
        List<byte> Bank,
        Dictionary<(KitDacDrum Drum, DrumVelocity Velocity), DacBankEntry> KitEntries,
        Dictionary<SampleRef, DacBankEntry> VerbatimEntries,
        int SampleCount,
        int Hits) BuildKitDacBank(MusicalTimeline timeline, MdDrumPlan plan)
    {
        var bank = new List<byte>();
        var kitEntries = new Dictionary<(KitDacDrum, DrumVelocity), DacBankEntry>();
        var verbatimEntries = new Dictionary<SampleRef, DacBankEntry>();
        var rom = timeline.Log.DpcmRom;
        var preDecoded = timeline.PcmSamples;
        var hits = 0;

        foreach (var trigger in plan.DacHits)
        {
            if (trigger.KitDrum is { } drum)
            {
                hits++;
                var key = (drum, trigger.Velocity);
                if (!kitEntries.ContainsKey(key))
                {
                    var pcm = MdDrumKit.SynthesizeDac(drum, trigger.Velocity);
                    var offset = bank.Count;
                    bank.AddRange(pcm);
                    bank.Add(0x80); // neutral center tail
                    kitEntries[key] = new DacBankEntry(offset, pcm.Length, MdDrumKit.DacStepSamples);
                }
            }
            else if (trigger.VerbatimSample is { } sampleRef)
            {
                if (!verbatimEntries.TryGetValue(sampleRef, out var entry))
                {
                    var decoded = preDecoded is not null && preDecoded.TryGetValue(sampleRef, out var existing)
                        ? existing
                        : Dpcm.Decode(rom, sampleRef);
                    if (decoded.Waveform.Length == 0)
                    {
                        continue;
                    }

                    entry = AppendDecodedToBank(bank, decoded);
                    verbatimEntries[sampleRef] = entry;
                }

                hits++;
            }
        }

        return (bank, kitEntries, verbatimEntries, kitEntries.Count + verbatimEntries.Count, hits);
    }

    private static DacBankEntry AppendDecodedToBank(List<byte> bank, DecodedSample decoded)
    {
        var targetRate = Math.Clamp(decoded.RateHz, 2940.0, 11025.0);
        var step = Math.Clamp((int)Math.Round(VgmLog.SampleRate / targetRate), 4, 15);
        var dacRate = VgmLog.SampleRate / (double)step;
        var length = Math.Max(1, (int)Math.Round(decoded.DurationSeconds * dacRate));
        var offset = bank.Count;

        var positions = Dsp.Linspace(0, decoded.Waveform.Length - 1, length);
        for (var i = 0; i < length; i++)
        {
            var sampleVal = Dsp.Interpolate(decoded.Waveform, positions[i]);
            bank.Add((byte)Math.Clamp((int)Math.Round((sampleVal * 127.0) + 128.0), 0, 255));
        }

        bank.Add(0x80);
        return new DacBankEntry(offset, length, step);
    }

    private static void ScheduleKitDacPlayback(
        MusicalTimeline timeline,
        MdDrumPlan plan,
        Dictionary<(KitDacDrum Drum, DrumVelocity Velocity), DacBankEntry> kitEntries,
        Dictionary<SampleRef, DacBankEntry> verbatimEntries,
        List<MdEvent> events,
        ref int sequence)
    {
        var frames = timeline.Frames;
        var triggers = plan.DacHits;

        for (var i = 0; i < triggers.Count; i++)
        {
            var trigger = triggers[i];
            DacBankEntry? entry = trigger.KitDrum is { } drum
                ? kitEntries.GetValueOrDefault((drum, trigger.Velocity))
                : trigger.VerbatimSample is { } sampleRef
                    ? verbatimEntries.GetValueOrDefault(sampleRef)
                    : null;
            if (entry is null)
            {
                continue;
            }

            var startSample = trigger.StartSample;
            var nextStartSample = i + 1 < triggers.Count ? triggers[i + 1].StartSample : timeline.TotalSamples;
            var endSample = Math.Min(nextStartSample, timeline.TotalSamples);
            var silencedEarly = false;

            // Only verbatim DPCM samples obey explicit DMC channel silence; procedural drums ring out
            // naturally until finished or choked by the next CH6 DAC trigger.
            if (trigger.VerbatimSample is not null)
            {
                var nextFrameLimit = i + 1 < triggers.Count ? triggers[i + 1].FrameIndex : frames.Count;
                for (var f = trigger.FrameIndex + 1; f < nextFrameLimit; f++)
                {
                    if (!frames[f].Dmc.Playing)
                    {
                        if (frames[f].Sample < endSample)
                        {
                            endSample = frames[f].Sample;
                            silencedEarly = true;
                        }

                        break;
                    }
                }
            }

            if (endSample <= startSample)
            {
                continue;
            }

            EmitDacTrigger(entry, startSample, endSample, trigger.Looping, silencedEarly, events, ref sequence);
        }
    }

    // Lead time (in 44.1 kHz VGM samples) between FM drum key-off and the next key-on.
    // On real YM2612 silicon and cycle-accurate emulators (e.g. Nuked OPN2), key-on/off is latched
    // once per FM output sample (~53.2 kHz), so a zero-delay off+on can be coalesced and skip the
    // retrigger; 2 VGM samples (~45 us, >2 FM cycles) guarantees a clean envelope restart.
    private const int FmKeyOffLeadSamples = 2;

    private static void ScheduleFmHats(
        List<FmHatTrigger> hits,
        int channel,
        int totalSamples,
        int? loopSample,
        List<MdEvent> events,
        ref int sequence)
    {
        var port = channel < 3 ? 0 : 1;
        var chOffset = channel % 3;
        var keyCode = channel < 3 ? channel : channel + 1;

        var initialized = false;
        var crossedLoop = false;
        var prevSample = -1;
        var lastD1r = -1;
        var lastTl = -1;
        var lastPan = -1;

        foreach (var hit in hits)
        {
            var sample = hit.StartSample;
            var d1r = hit.IsOpen ? MdDrumKit.OpenHatDecay1Rate : MdDrumKit.ClosedHatDecay1Rate;
            var tl = Ym2612.LinearToTotalLevel(Math.Clamp(hit.Amplitude, 0.05, 1.0) * MdDrumKit.HatMixGain);
            var pan = (hit.PanLeft ? 0x80 : 0) | (hit.PanRight ? 0x40 : 0);
            if (pan == 0)
            {
                pan = 0xC0;
            }

            var forceRefresh = loopSample is { } loop && !crossedLoop && sample >= loop;
            if (forceRefresh)
            {
                crossedLoop = true;
            }

            if (!initialized)
            {
                // Metallic bronze 4-op hi-hat on Algorithm 2: (S1[FB=5] + (S2 -> S3)) -> S4.
                // Moderate modulator TLs (22-28) + FB=5 keep clear metallic cymbal shimmer instead
                // of turning into a harsh chaotic white-noise wash that sounds like 8-bit PSG noise.
                WriteOperator(events, ref sequence, sample, port, 0x00 + chOffset, mul: 13, tl: 24, ar: 31, d1r: 18, d2r: 12, sl: 15, rr: 14);
                WriteOperator(events, ref sequence, sample, port, 0x08 + chOffset, mul: 7, tl: 28, ar: 31, d1r: 20, d2r: 12, sl: 15, rr: 14);
                WriteOperator(events, ref sequence, sample, port, 0x04 + chOffset, mul: 11, tl: 22, ar: 31, d1r: 20, d2r: 12, sl: 15, rr: 14);
                WriteOperator(events, ref sequence, sample, port, 0x0C + chOffset, mul: 15, tl: tl, ar: 31, d1r: d1r, d2r: 14, sl: 15, rr: 14);

                events.Add(MdEvent.Ym(sample, sequence++, port, 0xB0 + chOffset, (5 << 3) | 0x02));
                events.Add(MdEvent.Ym(sample, sequence++, port, 0xB4 + chOffset, pan));

                var (fnum, block) = Ym2612.EncodeFrequency(MdDrumKit.HatBaseFrequencyHz, FmClock);
                events.Add(MdEvent.Ym(sample, sequence++, port, 0xA4 + chOffset, ((block & 0x07) << 3) | ((fnum >> 8) & 0x07)));
                events.Add(MdEvent.Ym(sample, sequence++, port, 0xA0 + chOffset, fnum & 0xFF));

                initialized = true;
                lastD1r = d1r;
                lastTl = tl;
                lastPan = pan;
            }
            else
            {
                var offSample = Math.Max(prevSample + 1, sample - FmKeyOffLeadSamples);
                events.Add(MdEvent.Ym(Math.Min(offSample, sample), sequence++, 0, 0x28, keyCode));
                if (forceRefresh || lastD1r != d1r)
                {
                    events.Add(MdEvent.Ym(sample, sequence++, port, 0x6C + chOffset, d1r & 0x1F));
                    lastD1r = d1r;
                }

                if (forceRefresh || lastTl != tl)
                {
                    events.Add(MdEvent.Ym(sample, sequence++, port, 0x4C + chOffset, tl & 0x7F));
                    lastTl = tl;
                }

                if (forceRefresh || lastPan != pan)
                {
                    events.Add(MdEvent.Ym(sample, sequence++, port, 0xB4 + chOffset, pan));
                    lastPan = pan;
                }
            }

            // Key-on all 4 operators (S1..S4).
            events.Add(MdEvent.Ym(sample, sequence++, 0, 0x28, 0xF0 | keyCode));
            prevSample = sample;
        }

        // Release the channel just before the loop wraps so the first post-loop hit always sees a key-off edge.
        if (initialized && loopSample is not null && totalSamples - prevSample > FmKeyOffLeadSamples)
        {
            events.Add(MdEvent.Ym(totalSamples - FmKeyOffLeadSamples, sequence++, 0, 0x28, keyCode));
        }
    }

    private static void ScheduleFmToms(
        List<FmTomTrigger> hits,
        int channel,
        int totalSamples,
        int? loopSample,
        List<MdEvent> events,
        ref int sequence)
    {
        var port = channel < 3 ? 0 : 1;
        var chOffset = channel % 3;
        var keyCode = channel < 3 ? channel : channel + 1;

        var initialized = false;
        var crossedLoop = false;
        var prevSample = -1;
        var lastTl = -1;

        for (var i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            var sample = hit.StartSample;
            var nextStart = i + 1 < hits.Count ? hits[i + 1].StartSample : totalSamples;
            var tl = Ym2612.LinearToTotalLevel(Math.Clamp(hit.Amplitude, 0.1, 1.0) * MdDrumKit.TomMixGain);

            var forceRefresh = loopSample is { } loop && !crossedLoop && sample >= loop;
            if (forceRefresh)
            {
                crossedLoop = true;
            }

            if (!initialized)
            {
                // Pitched FM tom on Algorithm 2: fast skin-slap modulators (S1, S2->S3) + resonant carrier S4.
                WriteOperator(events, ref sequence, sample, port, 0x00 + chOffset, mul: 1, tl: 22, ar: 31, d1r: 22, d2r: 12, sl: 15, rr: 14);
                WriteOperator(events, ref sequence, sample, port, 0x08 + chOffset, mul: 3, tl: 34, ar: 31, d1r: 26, d2r: 14, sl: 15, rr: 14);
                WriteOperator(events, ref sequence, sample, port, 0x04 + chOffset, mul: 1, tl: 28, ar: 31, d1r: 24, d2r: 14, sl: 15, rr: 14);
                WriteOperator(events, ref sequence, sample, port, 0x0C + chOffset, mul: 1, tl: tl, ar: 31, d1r: 17, d2r: 12, sl: 15, rr: 12);

                events.Add(MdEvent.Ym(sample, sequence++, port, 0xB0 + chOffset, (3 << 3) | 0x02));
                events.Add(MdEvent.Ym(sample, sequence++, port, 0xB4 + chOffset, 0xC0));

                initialized = true;
                lastTl = tl;
            }
            else
            {
                var offSample = Math.Max(prevSample + 1, sample - FmKeyOffLeadSamples);
                events.Add(MdEvent.Ym(Math.Min(offSample, sample), sequence++, 0, 0x28, keyCode));
                if (forceRefresh || lastTl != tl)
                {
                    events.Add(MdEvent.Ym(sample, sequence++, port, 0x4C + chOffset, tl & 0x7F));
                    lastTl = tl;
                }
            }

            var (attackFnum, attackBlock) = Ym2612.EncodeFrequency(hit.FrequencyHz * MdDrumKit.TomPitchSteps[0].PitchRatio, FmClock);
            events.Add(MdEvent.Ym(sample, sequence++, port, 0xA4 + chOffset, ((attackBlock & 0x07) << 3) | ((attackFnum >> 8) & 0x07)));
            events.Add(MdEvent.Ym(sample, sequence++, port, 0xA0 + chOffset, attackFnum & 0xFF));
            events.Add(MdEvent.Ym(sample, sequence++, 0, 0x28, 0xF0 | keyCode));
            prevSample = sample;

            // Pitch-drop steps settle smoothly onto the tom's measured fundamental pitch.
            for (var step = 1; step < MdDrumKit.TomPitchSteps.Length; step++)
            {
                var (offsetSamples, ratio) = MdDrumKit.TomPitchSteps[step];
                var stepSample = sample + offsetSamples;
                if (stepSample >= nextStart - FmKeyOffLeadSamples || stepSample >= totalSamples - FmKeyOffLeadSamples)
                {
                    break;
                }

                var (fnum, block) = Ym2612.EncodeFrequency(hit.FrequencyHz * ratio, FmClock);
                events.Add(MdEvent.Ym(stepSample, sequence++, port, 0xA4 + chOffset, ((block & 0x07) << 3) | ((fnum >> 8) & 0x07)));
                events.Add(MdEvent.Ym(stepSample, sequence++, port, 0xA0 + chOffset, fnum & 0xFF));
            }
        }

        if (initialized && loopSample is not null && totalSamples - prevSample > FmKeyOffLeadSamples)
        {
            events.Add(MdEvent.Ym(totalSamples - FmKeyOffLeadSamples, sequence++, 0, 0x28, keyCode));
        }
    }

    private static void WriteOperator(
        List<MdEvent> events,
        ref int sequence,
        int sample,
        int port,
        int regOff,
        int mul,
        int tl,
        int ar,
        int d1r,
        int d2r,
        int sl,
        int rr)
    {
        events.Add(MdEvent.Ym(sample, sequence++, port, 0x30 + regOff, mul & 0x0F));
        events.Add(MdEvent.Ym(sample, sequence++, port, 0x40 + regOff, tl & 0x7F));
        events.Add(MdEvent.Ym(sample, sequence++, port, 0x50 + regOff, ar & 0x1F));
        events.Add(MdEvent.Ym(sample, sequence++, port, 0x60 + regOff, d1r & 0x1F));
        events.Add(MdEvent.Ym(sample, sequence++, port, 0x70 + regOff, d2r & 0x1F));
        events.Add(MdEvent.Ym(sample, sequence++, port, 0x80 + regOff, ((sl & 0x0F) << 4) | (rr & 0x0F)));
        events.Add(MdEvent.Ym(sample, sequence++, port, 0x90 + regOff, 0x00));
    }

    private readonly record struct FmPatch(int Feedback, int ModMul, int ModTl);

    private sealed class FmChannelState
    {
        public bool Initialized;
        public bool Active;
        public FmPatch Patch;
        public Timbre? Role;
        public int FNum = -1;
        public int Block = -1;
        public int CarrierTl = -1;
        public int Pan = -1;
    }

    private sealed record DacBankEntry(int Offset, int Length, int Step);

    private enum EventKind
    {
        Ym2612,
        Psg,
        PcmSeek,
        DacByte,
    }

    private readonly record struct MdEvent(int Sample, int Priority, int Sequence, EventKind Kind, int Port, int Register, int Value)
    {
        public static MdEvent Ym(int sample, int sequence, int port, int register, int value) =>
            new(sample, 0, sequence, EventKind.Ym2612, port, register, value);

        public static MdEvent Psg(int sample, int sequence, int value) =>
            new(sample, 1, sequence, EventKind.Psg, 0, 0, value);

        public static MdEvent Seek(int sample, int sequence, int offset) =>
            new(sample, 2, sequence, EventKind.PcmSeek, 0, 0, offset);

        public static MdEvent Dac(int sample, int sequence) =>
            new(sample, 3, sequence, EventKind.DacByte, 0, 0, 0);
    }
}
