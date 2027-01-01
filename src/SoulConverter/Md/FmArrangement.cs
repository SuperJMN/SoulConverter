using SoulConverter.Model;

namespace SoulConverter.Md;

// Keep the PSG free for effects. DAC playback owns channel six for the whole song.
internal static class FmArrangement
{
    internal static bool IsDrum(Timbre timbre) => timbre is Timbre.Kick or Timbre.Snare or Timbre.Cymbal;

    public static PolyphonyReduction Arrange(MusicalTimeline source)
    {
        var slots = source.Percussion.Count > 0 ? 5 : 6;
        var (lead, bass) = FindParts(source);
        var owners = Enumerable.Repeat(-1, slots).ToArray();
        var patches = new Timbre?[slots];
        var attacks = new int[8];
        var velocities = new double[8];
        var frames = new List<MusicalFrame>(source.Frames.Count);
        var used = new HashSet<int>();
        int peak = 0, overflow = 0, dropped = 0;
        foreach (var frame in source.Frames)
        {
            var active = new List<ToneVoice>(8);
            foreach (var t in frame.AllTones!)
            {
                if (!t.Playing) continue;
                if (t.Retriggered)
                {
                    attacks[t.VoiceId] = frame.Index;
                    velocities[t.VoiceId] = t.LinearLevel;
                }
                var age = (frame.Index - attacks[t.VoiceId]) / source.TickHz;
                var role = t.Timbre != Timbre.Wave ? t.Timbre
                    : t.VoiceId == lead ? Timbre.Brass : t.VoiceId == bass ? Timbre.Bass : Timbre.Strings;
                // Let the drum skin settle after the initial strike. A drum
                // that lost its attack must not enter late on a freed channel.
                if (IsDrum(role) && !t.Retriggered && !owners.Contains(t.VoiceId)) continue;
                // Keep the original attack velocity through a roll. The
                // YM2612 operator envelopes take care of the decay.
                var velocity = velocities[t.VoiceId];
                var (ratio, level) = role switch
                {
                    Timbre.Kick => (1 + 0.65 * Math.Exp(-age / 0.018), 0.34 + velocity * 0.90),
                    Timbre.Snare => (1 + 0.28 * Math.Exp(-age / 0.018), 0.080 + velocity * 1.45),
                    Timbre.Cymbal => (1 + 0.18 * Math.Exp(-age / 0.06), 0.13 + velocity * 0.52),
                    Timbre.Brass => (1.0, t.LinearLevel * 1.24),
                    Timbre.Bass => (1.0, t.LinearLevel * 1.36),
                    _ => (1.0, t.LinearLevel * 0.75),
                };
                active.Add(t with { Timbre = role, FrequencyHz = t.FrequencyHz * ratio, Amplitude = Math.Min(1, level) });
            }
            if (frame.Noise is { Playing: true } hit)
            {
                active.Add(new ToneVoice(true, Math.Clamp(hit.ClockRateHz / 16, 90, 1500),
                    hit.Volume, Timbre: Timbre.Noise, Retriggered: hit.Retriggered, VoiceId: 8));
            }
            foreach (var tone in active) used.Add(tone.VoiceId);
            peak = Math.Max(peak, active.Count);
            if (active.Count > slots)
            {
                overflow++;
                dropped += active.Count - slots;
                active = active.OrderByDescending(t => t.Timbre is Timbre.Brass or Timbre.Bass)
                    .ThenByDescending(t => IsDrum(t.Timbre) || t.Timbre == Timbre.Noise)
                    .ThenByDescending(t => t.Volume + (t.Retriggered ? 3 : 0) + (owners.Contains(t.VoiceId) ? 2 : 0))
                    .Take(slots).ToList();
            }

            var mapped = new ToneVoice[slots];
            foreach (var tone in active)
            {
                var old = Array.IndexOf(owners, tone.VoiceId);
                if (old >= 0) mapped[old] = tone;
            }
            // Reuse idle instruments before loading another 29-register
            // patch. Keep the lead and bass patches warm during rests.
            foreach (var tone in active)
            {
                if (owners.Contains(tone.VoiceId)) continue;
                var free = FindSlot(mapped, patches, tone.Timbre);
                mapped[free] = tone with { Retriggered = true };
            }
            for (var i = 0; i < slots; i++)
            {
                owners[i] = mapped[i].Playing ? mapped[i].VoiceId : -1;
                if (mapped[i].Playing) patches[i] = mapped[i].Timbre;
            }
            frames.Add(new MusicalFrame { Index = frame.Index, Sample = frame.Sample, AllTones = mapped });
        }
        var timeline = new MusicalTimeline
        {
            Log = source.Log, TickHz = source.TickHz, OnGrid = true, Frames = frames,
            TotalSamples = source.TotalSamples, LoopFrame = source.LoopFrame,
        };
        return new PolyphonyReduction(timeline, new PolyphonyStats(used.Count, slots, 0, peak, overflow, dropped));
    }

    private static int FindSlot(ToneVoice[] mapped, Timbre?[] patches, Timbre role)
    {
        var free = -1;
        var lowestCost = int.MaxValue;
        for (var i = 0; i < mapped.Length; i++)
        {
            if (mapped[i].Playing) continue;
            if (patches[i] == role) return i;
            var cost = patches[i] switch { null => 0, Timbre.Brass or Timbre.Bass => 2, _ => 1 };
            if (cost >= lowestCost) continue;
            free = i;
            lowestCost = cost;
        }
        return free;
    }

    // Follow the most prominent sustained upper part, even while the
    // melody crosses a harmony line. Echoes are generally much softer.
    private static (int Lead, int Bass) FindParts(MusicalTimeline source)
    {
        var energy = new double[8];
        var frequency = new double[8];
        var ticks = new int[8];
        foreach (var frame in source.Frames)
        foreach (var t in frame.AllTones!)
        {
            if (!t.Playing || t.Timbre != Timbre.Wave) continue;
            energy[t.VoiceId] += t.Volume * t.Volume;
            frequency[t.VoiceId] += t.FrequencyHz;
            ticks[t.VoiceId]++;
        }

        var parts = Enumerable.Range(0, ticks.Length).Where(i => ticks[i] > 0).ToArray();
        var bass = parts.Where(i => frequency[i] / ticks[i] < 165)
            .OrderByDescending(i => energy[i]).FirstOrDefault(-1);
        var lead = parts.Where(i => i != bass)
            .OrderByDescending(i => energy[i] * (frequency[i] / ticks[i] >= 240 ? 1.5 : 1)).FirstOrDefault(-1);
        return (lead, bass);
    }
}
