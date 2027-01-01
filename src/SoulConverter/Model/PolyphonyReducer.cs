using System.Text.Json.Nodes;

namespace SoulConverter.Model;

/// <summary>Facts about how a multi-voice timeline was reduced to a target's voice budget.</summary>
internal sealed record PolyphonyStats(
    int SourceActiveChannels,
    int TargetVoiceBudget,
    int ChorusChannelsMerged,
    int MaxSimultaneousVoices,
    int OverflowFrames,
    int DroppedVoiceFrames)
{
    public bool Reduced => ChorusChannelsMerged > 0 || OverflowFrames > 0;

    public JsonObject ToJson() => new()
    {
        ["source_active_channels"] = SourceActiveChannels,
        ["target_voice_budget"] = TargetVoiceBudget,
        ["chorus_channels_merged"] = ChorusChannelsMerged,
        ["max_simultaneous_voices"] = MaxSimultaneousVoices,
        ["overflow_frames"] = OverflowFrames,
        ["dropped_voice_frames"] = DroppedVoiceFrames,
    };

    public ConversionWarning? ToWarning(SoundChip target)
    {
        if (!Reduced)
        {
            return null;
        }

        var parts = new List<string>();
        if (ChorusChannelsMerged > 0)
        {
            parts.Add($"{ChorusChannelsMerged} chorus/echo track{(ChorusChannelsMerged == 1 ? string.Empty : "s")} collapsed");
        }

        if (OverflowFrames > 0)
        {
            parts.Add($"up to {MaxSimultaneousVoices} simultaneous tones reduced to {TargetVoiceBudget} over {OverflowFrames} tick{(OverflowFrames == 1 ? string.Empty : "s")}");
        }

        return new ConversionWarning(
            WarningCodes.PolyphonyReduced,
            $"polyphony reduced for {target.DisplayName()}: {string.Join("; ", parts)}");
    }
}

/// <summary>The reduced 3-tone timeline together with what was merged or dropped.</summary>
internal sealed record PolyphonyReduction(MusicalTimeline Timeline, PolyphonyStats? Stats);

/// <summary>
/// Maps a multi-voice <see cref="MusicalTimeline"/> (e.g. Mega Drive's 6 FM + 3 PSG tones, or
/// future multi-voice chips) down to an 8-bit target's 3-tone budget while preserving musical
/// clarity: collapses detuned chorus doubles and short echo tracks first, assigns bass/melody/
/// harmony roles, and prioritizes fresh attacks and held parts over release tails when more than
/// three voices overlap.
/// </summary>
internal static class PolyphonyReducer
{
    private const double ChorusPitchToleranceCents = 45.0;
    private const double ChorusAmplitudeTolerance = 1.15;
    private const double ChorusOverlapThreshold = 0.80;
    private const double MaxEchoLagSeconds = 0.12;
    private const double BassCeilingHz = 240.0;

    public static PolyphonyReduction Reduce(MusicalTimeline source, int maxTones = 3)
    {
        if (maxTones != 3)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTones), maxTones, "Only 3-tone reduction is supported.");
        }

        if (!source.HasMultiVoice)
        {
            return new PolyphonyReduction(source, null);
        }

        var timeline = source.ToGrid();
        var frames = timeline.Frames;
        if (frames.Count == 0)
        {
            return new PolyphonyReduction(timeline, new PolyphonyStats(0, maxTones, 0, 0, 0, 0));
        }

        var maxChannels = frames.Max(frame => frame.ToneCount);
        var tracks = AnalyzeTracks(frames, maxChannels);
        var active = tracks.Where(track => track.ActiveCount > 0).ToList();
        var sourceActiveChannels = active.Count;

        if (sourceActiveChannels == 0)
        {
            var emptyFrames = frames.Select(frame => new MusicalFrame
            {
                Index = frame.Index,
                Sample = frame.Sample,
                Tone1 = new ToneVoice(Addressed: false),
                Tone2 = new ToneVoice(Addressed: false),
                Tone3 = new ToneVoice(Addressed: false),
                Noise = frame.Noise,
                Dmc = frame.Dmc,
                PowerWrites = frame.PowerWrites,
                StereoSplit = frame.Noise.Playing && frame.Noise.PanLeft != frame.Noise.PanRight,
            }).ToList();

            return new PolyphonyReduction(
                CloneTimeline(timeline, emptyFrames),
                new PolyphonyStats(0, maxTones, 0, 0, 0, 0));
        }

        // Stage 1: Collapse detuned chorus doubles and delayed echo tracks when the arrangement
        // exceeds the target's voice budget.
        var collapsed = new HashSet<int>();
        if (active.Count > maxTones)
        {
            // SPC drivers also use a delayed voice for a quieter echo.
            var delay = timeline.Source == SoundChip.SnesDsp ? 0.2 : MaxEchoLagSeconds;
            var maxLag = Math.Clamp((int)Math.Round(delay * timeline.TickHz), 1, 12);
            DetectChorusAndEchoes(frames, active, maxLag, collapsed);
        }

        var remaining = active.Where(track => !collapsed.Contains(track.Channel)).ToList();
        var chorusMerged = collapsed.Count;

        // Stage 2: Fast static role assignment when remaining tracks fit inside the 3-tone budget.
        if (remaining.Count <= maxTones)
        {
            var slots = AssignStaticSlots(remaining);
            var mappedFrames = new List<MusicalFrame>(frames.Count);
            var peak = 0;
            foreach (var frame in frames)
            {
                var tone1 = SlotVoice(frame, slots[0]);
                var tone2 = SlotVoice(frame, slots[1]);
                var tone3 = SlotVoice(frame, slots[2]);
                var sounding = (tone1.Playing ? 1 : 0) + (tone2.Playing ? 1 : 0) + (tone3.Playing ? 1 : 0);
                peak = Math.Max(peak, sounding);
                mappedFrames.Add(new MusicalFrame
                {
                    Index = frame.Index,
                    Sample = frame.Sample,
                    Tone1 = tone1,
                    Tone2 = tone2,
                    Tone3 = tone3,
                    Noise = frame.Noise,
                    Dmc = frame.Dmc,
                    PowerWrites = frame.PowerWrites,
                    StereoSplit = SurvivingStereoSplit(tone1, tone2, tone3, frame.Noise),
                });
            }

            return new PolyphonyReduction(
                CloneTimeline(timeline, mappedFrames),
                new PolyphonyStats(sourceActiveChannels, maxTones, chorusMerged, peak, 0, 0));
        }

        // Stage 3: Dynamic per-frame allocation when more than 3 tracks remain.
        return ReduceDynamic(timeline, remaining, sourceActiveChannels, chorusMerged, maxTones);
    }

    private static List<TrackProfile> AnalyzeTracks(List<MusicalFrame> frames, int maxChannels)
    {
        var profiles = new List<TrackProfile>(maxChannels);
        for (var channel = 0; channel < maxChannels; channel++)
        {
            var freqs = new List<double>();
            var ampSum = 0.0;
            var attacks = 0;
            var pitchChanges = 0;
            var lastFreq = 0.0;
            for (var tick = 0; tick < frames.Count; tick++)
            {
                var frame = frames[tick];
                if (channel >= frame.ToneCount)
                {
                    continue;
                }

                var tone = frame.Tone(channel);
                if (!tone.Playing || tone.FrequencyHz <= 0.0)
                {
                    continue;
                }

                freqs.Add(tone.FrequencyHz);
                ampSum += tone.LinearLevel;
                if (tone.Retriggered)
                {
                    attacks++;
                }

                if (lastFreq > 0.0 && Math.Abs(1200.0 * Math.Log2(tone.FrequencyHz / lastFreq)) > 50.0)
                {
                    pitchChanges++;
                }

                lastFreq = tone.FrequencyHz;
            }

            freqs.Sort();
            var median = freqs.Count == 0 ? 0.0 : freqs[freqs.Count / 2];
            var meanAmp = freqs.Count == 0 ? 0.0 : ampSum / freqs.Count;
            profiles.Add(new TrackProfile(channel, freqs.Count, median, meanAmp, attacks, pitchChanges));
        }

        return profiles;
    }

    // Detects detuned chorus doubles (lag = 0) and delayed echo tracks (lag = 1..maxLag).
    // Hosts are processed from loudest/most active down so the primary voice survives.
    private static void DetectChorusAndEchoes(List<MusicalFrame> frames, List<TrackProfile> active, int maxLag, HashSet<int> collapsed)
    {
        var ordered = active
            .OrderByDescending(track => track.ActiveCount * track.MeanAmplitude)
            .ThenBy(track => track.Channel)
            .ToList();

        for (var shadowIdx = ordered.Count - 1; shadowIdx >= 0; shadowIdx--)
        {
            var shadow = ordered[shadowIdx];
            if (collapsed.Contains(shadow.Channel))
            {
                continue;
            }

            for (var hostIdx = 0; hostIdx < ordered.Count; hostIdx++)
            {
                var host = ordered[hostIdx];
                if (host.Channel == shadow.Channel || collapsed.Contains(host.Channel))
                {
                    continue;
                }

                // Prefer keeping the louder / earlier host on lag 0; for delayed echoes, the
                // leading track is always the host regardless of index order.
                var minLag = hostIdx < shadowIdx ? 0 : 1;
                if (IsChorusOrEcho(frames, host, shadow, minLag, maxLag))
                {
                    collapsed.Add(shadow.Channel);
                    break;
                }
            }
        }
    }

    private static bool IsChorusOrEcho(List<MusicalFrame> frames, TrackProfile host, TrackProfile shadow, int minLag, int maxLag)
    {
        if (shadow.ActiveCount == 0)
        {
            return false;
        }

        // Fast reject: median frequencies must be within ~1 semitone for a unison chorus/echo.
        if (Math.Abs(1200.0 * Math.Log2(shadow.MedianHz / host.MedianHz)) > 100.0)
        {
            return false;
        }

        for (var lag = minLag; lag <= maxLag; lag++)
        {
            var matched = 0;
            var checkedFrames = 0;
            for (var tick = lag; tick < frames.Count; tick++)
            {
                var sFrame = frames[tick];
                if (shadow.Channel >= sFrame.ToneCount)
                {
                    continue;
                }

                var sTone = sFrame.Tone(shadow.Channel);
                if (!sTone.Playing || sTone.FrequencyHz <= 0.0)
                {
                    continue;
                }

                checkedFrames++;
                var hFrame = frames[tick - lag];
                if (host.Channel >= hFrame.ToneCount)
                {
                    continue;
                }

                var hTone = hFrame.Tone(host.Channel);
                if (!hTone.Playing || hTone.FrequencyHz <= 0.0)
                {
                    continue;
                }

                var cents = Math.Abs(1200.0 * Math.Log2(sTone.FrequencyHz / hTone.FrequencyHz));
                if (cents <= ChorusPitchToleranceCents && sTone.LinearLevel <= hTone.LinearLevel * ChorusAmplitudeTolerance)
                {
                    matched++;
                }
            }

            if (checkedFrames > 0 && matched / (double)checkedFrames >= ChorusOverlapThreshold)
            {
                return true;
            }
        }

        return false;
    }

    // Assigns <= 3 surviving channels to [melody (0), harmony (1), bass (2)].
    // When 3 channels exist, the lowest pitch goes to slot 2 (bass/triangle/wave), highest to slot 0,
    // middle to slot 1 — matching both musical roles and Score.Tune's [melody, harmony, bass] layout.
    // When <= 2 channels exist, keep them on slots 0 and 1 so 8-bit pulse channels preserve dynamics.
    private static int[] AssignStaticSlots(List<TrackProfile> remaining)
    {
        int[] slots = [-1, -1, -1];
        if (remaining.Count == 1)
        {
            slots[0] = remaining[0].Channel;
            return slots;
        }

        if (remaining.Count == 2)
        {
            var ordered = remaining.OrderByDescending(track => track.MedianHz).ThenBy(track => track.Channel).ToList();
            slots[0] = ordered[0].Channel;
            slots[1] = ordered[1].Channel;
            return slots;
        }

        // 3 channels: pick bass (lowest median pitch, tie-break toward higher channel index).
        var bass = remaining
            .OrderBy(track => track.MedianHz)
            .ThenByDescending(track => track.Channel)
            .First();
        var uppers = remaining
            .Where(track => track.Channel != bass.Channel)
            .OrderByDescending(track => track.MedianHz)
            .ThenBy(track => track.Channel)
            .ToList();

        slots[0] = uppers[0].Channel;
        slots[1] = uppers[1].Channel;
        slots[2] = bass.Channel;
        return slots;
    }

    private static PolyphonyReduction ReduceDynamic(
        MusicalTimeline timeline,
        List<TrackProfile> remaining,
        int sourceActiveChannels,
        int chorusMerged,
        int maxTones)
    {
        var frames = timeline.Frames;
        var allowed = remaining.Select(track => track.Channel).ToHashSet();

        // Identify primary bass track (lowest median pitch, preferring steady/loud bass lines)
        // and primary lead track (prominent melodic voice above bass).
        var primaryBass = remaining
            .OrderBy(track => track.MedianHz)
            .ThenByDescending(track => track.MeanAmplitude)
            .First().Channel;

        var spc = timeline.Source == SoundChip.SnesDsp;
        var leadCandidates = remaining.Where(track => track.Channel != primaryBass).ToList();
        var primaryLead = leadCandidates
            .OrderByDescending(track => spc
                ? track.MeanAmplitude * Math.Sqrt(track.ActiveCount) * (track.MedianHz is >= 240 and <= 1800 ? 1.25 : 1)
                : (track.MeanAmplitude * Math.Sqrt(track.ActiveCount)) + (0.2 * track.PitchChanges) + (track.MedianHz is >= 240.0 and <= 1800.0 ? 2.0 : 0.0))
            .ThenBy(track => track.Channel)
            .First().Channel;

        var reducedFrames = new List<MusicalFrame>(frames.Count);
        var prevSlotChannel = new[] { -1, -1, -1 };
        var ticksSinceAttack = new Dictionary<int, int>();
        var maxSimultaneous = 0;
        var overflowFrames = 0;
        var droppedVoiceFrames = 0;

        foreach (var frame in frames)
        {
            var playing = new List<(int Channel, ToneVoice Voice)>();
            for (var channel = 0; channel < frame.ToneCount; channel++)
            {
                if (!allowed.Contains(channel))
                {
                    continue;
                }

                var tone = frame.Tone(channel);
                if (tone.Playing && tone.FrequencyHz > 0.0)
                {
                    if (tone.Retriggered || !ticksSinceAttack.ContainsKey(channel))
                    {
                        ticksSinceAttack[channel] = 0;
                    }
                    else
                    {
                        ticksSinceAttack[channel]++;
                    }

                    playing.Add((channel, tone));
                }
                else
                {
                    ticksSinceAttack.Remove(channel);
                }
            }

            maxSimultaneous = Math.Max(maxSimultaneous, playing.Count);

            // Score each playing voice to pick up to 3 winners.
            List<(int Channel, ToneVoice Voice)> winners;
            if (spc)
            {
                // Pick the lead and bass first. A new attack in the backing
                // parts must not interrupt a sustained melody or move it to
                // the fixed-volume triangle. Keep a rest in the bass line.
                winners = playing.Where(item => item.Channel == primaryBass || item.Channel == primaryLead).ToList();
                var freePulses = winners.Any(item => item.Channel == primaryLead) ? 1 : 2;
                winners.AddRange(playing.Where(item => item.Channel != primaryBass && item.Channel != primaryLead)
                    .OrderByDescending(item => item.Voice.Volume + (prevSlotChannel.Contains(item.Channel) ? 1 : 0))
                    .Take(freePulses));
            }
            else if (playing.Count <= maxTones)
            {
                winners = playing;
            }
            else
            {
                var lowestHz = playing.Min(item => item.Voice.FrequencyHz);
                var highestHz = playing.Max(item => item.Voice.FrequencyHz);
                var prevSet = prevSlotChannel.Where(channel => channel >= 0).ToHashSet();

                winners = playing
                    .OrderByDescending(item => Priority(item.Channel, item.Voice, primaryBass, primaryLead, lowestHz, highestHz, ticksSinceAttack.GetValueOrDefault(item.Channel, 99), prevSet.Contains(item.Channel)))
                    .ThenBy(item => item.Channel)
                    .Take(maxTones)
                    .ToList();
            }

            if (playing.Count > winners.Count)
            {
                overflowFrames++;
                droppedVoiceFrames += playing.Count - winners.Count;
            }

            // Place winners into the 3 target slots [0 = melody, 1 = harmony, 2 = bass] with stickiness.
            var assignedChannel = new[] { -1, -1, -1 };
            var assignedVoice = new ToneVoice[3];
            var unplaced = new List<(int Channel, ToneVoice Voice)>();

            // First, keep primary bass on slot 2 if it's playing.
            var bassWinner = winners.FirstOrDefault(item => item.Channel == primaryBass);
            if (bassWinner.Voice.Playing)
            {
                assignedChannel[2] = bassWinner.Channel;
                assignedVoice[2] = bassWinner.Voice;
            }

            if (spc)
            {
                var lead = winners.FirstOrDefault(item => item.Channel == primaryLead);
                if (lead.Voice.Playing)
                {
                    assignedChannel[0] = primaryLead;
                    assignedVoice[0] = lead.Voice;
                }
            }

            // Next, keep any surviving voice in its previous slot if still free.
            foreach (var item in winners)
            {
                if (item.Channel == assignedChannel[2] || item.Channel == assignedChannel[0])
                {
                    continue;
                }

                var previousSlot = Array.IndexOf(prevSlotChannel, item.Channel);
                if (previousSlot >= 0 && assignedChannel[previousSlot] == -1)
                {
                    assignedChannel[previousSlot] = item.Channel;
                    assignedVoice[previousSlot] = item.Voice;
                }
                else
                {
                    unplaced.Add(item);
                }
            }

            // Place newly entering voices by role: bass -> slot 2, lead/highest -> slot 0, rest -> slot 1 or any free slot.
            unplaced.Sort((left, right) => right.Voice.FrequencyHz.CompareTo(left.Voice.FrequencyHz));
            foreach (var item in unplaced)
            {
                int slot;
                if (!spc && assignedChannel[2] == -1 && (item.Channel == primaryBass || (item.Voice.FrequencyHz <= BassCeilingHz && unplaced.Count > 1 && item.Channel == unplaced[^1].Channel)))
                {
                    slot = 2;
                }
                else if (assignedChannel[0] == -1 && (item.Channel == primaryLead || item.Channel == unplaced[0].Channel))
                {
                    slot = 0;
                }
                else if (assignedChannel[1] == -1)
                {
                    slot = 1;
                }
                else if (assignedChannel[0] == -1)
                {
                    slot = 0;
                }
                else
                {
                    slot = 2;
                }

                assignedChannel[slot] = item.Channel;
                assignedVoice[slot] = item.Voice;
            }

            // Mark retrigger when a newly active (non-release) source voice enters a target slot.
            for (var slot = 0; slot < 3; slot++)
            {
                if (assignedChannel[slot] >= 0)
                {
                    var switched = prevSlotChannel[slot] != assignedChannel[slot];
                    if (spc && assignedChannel[slot] != primaryLead && slot != 2)
                    {
                        assignedVoice[slot] = assignedVoice[slot] with { Volume = Math.Max(1, (int)Math.Round(assignedVoice[slot].Volume * 0.7)) };
                    }
                    assignedVoice[slot] = assignedVoice[slot] with
                    {
                        Retriggered = assignedVoice[slot].Retriggered || (switched && !assignedVoice[slot].InRelease),
                        Addressed = true,
                    };
                }
                else
                {
                    assignedVoice[slot] = new ToneVoice(Playing: false, Addressed: prevSlotChannel[slot] >= 0 || reducedFrames.Count > 0);
                }

                prevSlotChannel[slot] = assignedChannel[slot];
            }

            reducedFrames.Add(new MusicalFrame
            {
                Index = frame.Index,
                Sample = frame.Sample,
                Tone1 = assignedVoice[0],
                Tone2 = assignedVoice[1],
                Tone3 = assignedVoice[2],
                Noise = frame.Noise,
                Dmc = frame.Dmc,
                PowerWrites = frame.PowerWrites,
                StereoSplit = SurvivingStereoSplit(assignedVoice[0], assignedVoice[1], assignedVoice[2], frame.Noise),
            });
        }

        return new PolyphonyReduction(
            CloneTimeline(timeline, reducedFrames),
            new PolyphonyStats(sourceActiveChannels, maxTones, chorusMerged, maxSimultaneous, overflowFrames, droppedVoiceFrames));
    }

    private static double Priority(
        int channel,
        ToneVoice voice,
        int primaryBass,
        int primaryLead,
        double lowestHz,
        double highestHz,
        int ageTicks,
        bool wasPlaying)
    {
        var score = 0.0;

        // Active notes strongly beat release tails.
        if (voice.InRelease)
        {
            score -= 3.5;
            score += voice.LinearLevel * 1.0;
        }
        else
        {
            score += 4.0;
            score += voice.LinearLevel * 2.0;
            if (voice.Retriggered || ageTicks <= 1)
            {
                score += 2.5;
            }
        }

        if (channel == primaryBass)
        {
            score += 3.0;
        }
        else if (channel == primaryLead)
        {
            score += 2.5;
        }
        else
        {
            if (voice.FrequencyHz <= lowestHz * 1.02 && voice.FrequencyHz <= BassCeilingHz)
            {
                score += 1.5;
            }
            else if (voice.FrequencyHz >= highestHz * 0.98)
            {
                score += 1.0;
            }
        }

        if (wasPlaying && !voice.InRelease)
        {
            score += 0.8;
        }

        return score;
    }

    private static bool SurvivingStereoSplit(ToneVoice t1, ToneVoice t2, ToneVoice t3, NoiseVoice noise) =>
        (t1.Playing && t1.IsOneSided)
        || (t2.Playing && t2.IsOneSided)
        || (t3.Playing && t3.IsOneSided)
        || (noise.Playing && noise.PanLeft != noise.PanRight);

    private static ToneVoice SlotVoice(MusicalFrame frame, int channel) =>
        channel >= 0 && channel < frame.ToneCount ? frame.Tone(channel) : new ToneVoice(Addressed: false);

    private static MusicalTimeline CloneTimeline(MusicalTimeline source, List<MusicalFrame> frames) => new()
    {
        Log = source.Log,
        TickHz = source.TickHz,
        Frames = frames,
        OnGrid = true,
        LoopFrame = source.LoopFrame,
        TotalSamples = source.TotalSamples,
        PcmSamples = source.PcmSamples,
    };

    private sealed record TrackProfile(
        int Channel,
        int ActiveCount,
        double MedianHz,
        double MeanAmplitude,
        int Attacks,
        int PitchChanges);
}
