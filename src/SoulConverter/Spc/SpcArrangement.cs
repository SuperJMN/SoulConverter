using SoulConverter.Dmg;
using SoulConverter.Model;

namespace SoulConverter.Spc;

internal readonly record struct SpcVoice(Instrument? Instrument, int Pitch, int Volume, bool Trigger,
    bool Left, bool Right, bool Release, double NoiseHz)
{
    public double Rate => Pitch * (32000.0 / 4096);
    public double Hz => (Instrument?.Hz ?? 0) * Pitch / 4096;
}

// Inspect how each one-shot sample is used across the song. A low drum can
// have a strong fundamental, but playing it on the triangle displaces the bass.
internal sealed class SpcArrangement
{
    private readonly Dictionary<Instrument, (Timbre Timbre, double Hz)> fmDrums = [];
    private readonly HashSet<Instrument> effects = [];
    private readonly Dictionary<Instrument, SampleRef?> drums = [];
    public Dictionary<SampleRef, DecodedSample> Samples { get; } = [];
    public List<PcmHit> Percussion { get; } = [];
    private readonly bool useDac;
    private bool noisePlaying;
    private readonly bool[] playing = new bool[8];
    private int busyUntil;
    private int priority;

    public SpcArrangement(List<SpcVoice[]> snapshots, SoundChip target, bool useDac = true)
    {
        this.useDac = useDac;
        if (target == SoundChip.SnesDsp) return; // Reference playback uses the original samples.
        var crowded = snapshots.Any(frame => frame.Count(v => v.Hz >= 16) > 3);
        var hits = snapshots.SelectMany(frame => frame)
            .Where(v => v.Trigger && v.NoiseHz == 0 && v.Pitch > 0 && v.Instrument is { Loops: false })
            .GroupBy(v => v.Instrument!)
            .OrderByDescending(group => group.Key.Hz == 0).ThenByDescending(group => group.Count());
        // Leave cartridge space for code and other assets. A packed DMC
        // sample at rate 15 takes just over 4 KiB per second plus alignment.
        var budget = 6144;
        foreach (var group in hits)
        {
            var instrument = group.Key;
            var hit = group.OrderByDescending(v => v.Volume).First();
            var duration = instrument.Length / hit.Rate;
            if (duration is < 0.02 or > 0.9) continue;
            var rates = group.GroupBy(v => Math.Round(12 * Math.Log2(v.Rate))).OrderByDescending(g => g.Count()).ToList();
            if (rates.Count > 2) continue;
            var rate = rates[0].First().Rate;
            var decoded = new DecodedSample(new SampleRef(0, instrument.Length, 0, rate), instrument.Pcm, rate);
            var features = Dpcm.ExtractFeatures(decoded);
            var role = Dpcm.Classify(features).Role;
            if (role == DpcmRole.NoiseSfx && features.Duration >= 0.25 && !features.PercussiveDecay)
            {
                effects.Add(instrument);
                continue;
            }
            if (target == SoundChip.MegaDriveYm2612)
            {
                if (FmDrum(instrument, rate, group.Count(), features, role) is { } drum) fmDrums[instrument] = drum;
                continue;
            }
            if (instrument.Hz > 0 && !features.PercussiveDecay && (!crowded || group.Count() < 4 || hit.Hz > 160)) continue;
            duration = instrument.Length / rate;
            var cost = (int)Math.Ceiling(duration * 4200) + 80;
            if (target == SoundChip.Nes2A03 && cost <= budget && duration <= 0.9)
            {
                var sample = new SampleRef(Samples.Count, instrument.Length, 0, rate, duration);
                // The encoder normally brings every hit to full scale. Keep
                // quieter drums behind the melody even when struck repeatedly.
                var gain = Math.Clamp(hit.Volume / 12.0, 0.18, 0.6);
                Samples.Add(sample, new DecodedSample(sample, instrument.Pcm, rate, gain));
                drums.Add(instrument, sample);
                budget -= cost;
            }
            else if (instrument.Hz > 0)
            {
                drums.Add(instrument, null);
            }
        }
    }

    // A snare's resonant body can look like a bass note. Check the
    // sample's actual decay and spectral balance at its usual pitch.
    private static (Timbre, double)? FmDrum(Instrument instrument, double rate, int hits, SampleFeatures features, DpcmRole role)
    {
        if (instrument.Hz > 0 && (hits < 3 || instrument.Hz * rate / 32000 >= 180)) return null;
        if (instrument.Hz > 0 && !features.PercussiveDecay) return null;
        if (instrument.Hz == 0 && (role == DpcmRole.Hat || features.High > 0.4 && features.EffectiveDuration > 0.12))
            return (Timbre.Cymbal, Math.Clamp(features.CentroidHz / 12, 150, 280));
        if (role == DpcmRole.Kick || features.Low > 0.65 && features.High < 0.08)
            return (Timbre.Kick, Math.Clamp(features.PitchHz, 52, 96));

        // Follow the measured shell resonance. The noisy attack has its own
        // carrier and no longer needs a transposed fundamental to cut through.
        var bodyHz = features.PitchConfidence >= 0.35 ? Math.Clamp(features.PitchHz, 78, 165) : 146;
        return (Timbre.Snare, bodyHz);
    }

    public MusicalFrame Frame(SpcVoice[] voices, int index, int sample)
    {
        var tones = new ToneVoice[voices.Length];
        // An untouched register and a key-off are different on the NES.
        var noise = new NoiseVoice(Addressed: noisePlaying, Started: false);
        var dmc = new SampleVoice();
        for (var i = 0; i < voices.Length; i++)
        {
            tones[i] = new ToneVoice(Addressed: playing[i]);
            playing[i] = false;
            var v = voices[i];
            if (v.Instrument is not { } instrument) continue;
            if (v.NoiseHz == 0 && fmDrums.TryGetValue(instrument, out var kit))
            {
                if (useDac)
                {
                    if (v.Trigger && v.Rate > 0)
                    {
                        var gain = Math.Min(1, kit.Timbre switch
                        {
                            Timbre.Snare => 0.30 + v.Volume * 0.20,
                            Timbre.Kick => 0.30 + v.Volume * 0.14,
                            _ => 0.12 + v.Volume * 0.07,
                        });
                        Percussion.Add(new PcmHit(sample, instrument.Pcm, v.Rate, gain));
                    }
                    continue;
                }
                tones[i] = new ToneVoice(true, kit.Hz, v.Volume, Timbre: kit.Timbre, Retriggered: v.Trigger, VoiceId: i);
                playing[i] = true;
                continue;
            }
            if (v.NoiseHz == 0 && drums.TryGetValue(instrument, out var drum))
            {
                if (!v.Trigger) continue;
                if (drum != null)
                {
                    // A single DMC cannot mix hits. Let a cymbal ring over
                    // softer drum rolls instead of restarting it on every beat.
                    if (sample >= busyUntil || v.Volume >= priority)
                    {
                        dmc = new SampleVoice(true, drum, Started: true);
                        priority = v.Volume;
                        busyUntil = sample + (int)(drum.DurationSeconds * Vgm.VgmLog.SampleRate);
                    }
                }
                else if (noise.Volume == 0)
                {
                    noise = new NoiseVoice(true, v.Pitch * 2, 1, Retriggered: true);
                }
                continue;
            }
            if (v.NoiseHz > 0 || instrument.Hz == 0 || effects.Contains(instrument))
            {
                var rate = v.NoiseHz > 0 ? v.NoiseHz : v.Pitch * 2;
                if (v.Volume > noise.Volume) noise = new NoiseVoice(true, rate, v.Volume, Retriggered: v.Trigger);
                continue;
            }
            if (v.Hz < 16) continue;
            tones[i] = new ToneVoice(true, v.Hz, v.Volume, Duty: instrument.Duty, Brightness: instrument.Brightness, Timbre: Timbre.Wave, Retriggered: v.Trigger,
                PanLeft: v.Left, PanRight: v.Right, InRelease: v.Release, VoiceId: i);
            playing[i] = true;
        }
        noisePlaying = noise.Playing;
        return new MusicalFrame
        {
            Index = index, Sample = sample, AllTones = tones, Noise = noise, Dmc = dmc,
            StereoSplit = tones.Any(tone => tone.IsOneSided),
        };
    }
}
