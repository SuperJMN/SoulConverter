using SoulConverter.Dmg;
using SoulConverter.Model;
using SoulConverter.Vgm;
using static SoulConverter.Spc.SpcImage;

namespace SoulConverter.Spc;

internal sealed class SpcWriter
{
    private readonly byte[] ram = new byte[65536];
    private readonly BrrBank bank;
    private readonly int[] cache = new int[128];
    private readonly int[] owners = new int[8];
    private readonly List<byte> changes = [];
    private int cursor = Sequence, writes, active, keyOn, elapsed;
    private bool reduced, clipped, audible;
    private int peakVolume;

    private SpcWriter()
    {
        bank = new BrrBank(ram);
        bank.Initialize();
        Array.Fill(owners, -1);
        Array.Fill(cache, -1);
    }

    public static ChipWriteResult Write(MusicalTimeline timeline, ConversionOptions options) =>
        new SpcWriter().Encode(timeline.ToGrid(), options.SourceName);

    private ChipWriteResult Encode(MusicalTimeline grid, string? name)
    {
        var noise = grid.Frames.Any(f => f.Noise.Playing);
        var pcm = grid.Frames.Any(f => f.Dmc.Sample != null);
        var budget = 8 - (noise ? 1 : 0) - (pcm ? 1 : 0);
        var maxTones = grid.Frames.Count == 0 ? 0 : grid.Frames.Max(f =>
            f.AllTones?.Count(t => t.Playing) ?? 3);
        peakVolume = Math.Min(48, 192 / Math.Max(1, Math.Min(budget, maxTones) + 8 - budget));
        var waveWrites = grid.Log.Writes;
        var waveCursor = 0;
        UInt128 wave = 0;
        var repeat = 0;
        int? intro = null;
        var end = Math.Max(1, (int)Math.Round(grid.TotalSamples * (double)TimerHz / VgmLog.SampleRate));
        var limit = Math.Min(600 * TimerHz, (int)(120000 * TimerHz / grid.TickHz));
        var trimmed = end > limit;
        end = Math.Min(end, limit);

        foreach (var frame in grid.Frames)
        {
            var time = (int)Math.Round(frame.Sample * (double)TimerHz / VgmLog.SampleRate);
            if (time >= end) break;
            // Keep space for a complete frame and a clean key-off, even
            // when the next sample would fill the rest of the bank.
            var reserve = cursor + 128 + (time - elapsed + 126) / 127;
            if (reserve > bank.Start)
            {
                trimmed = true;
                end = Math.Max(1, Math.Min(time, elapsed + (bank.Start - cursor - 4) * 127));
                break;
            }
            var loop = grid.LoopFrame == frame.Index;
            if (loop)
            {
                Array.Fill(cache, -1);
                Array.Fill(owners, -1);
                active = 0;
            }
            if (grid.Source == SoundChip.GameBoyDmg)
            {
                while (waveCursor < waveWrites.Count && waveWrites[waveCursor].Sample <= frame.Sample)
                {
                    var w = waveWrites[waveCursor++];
                    var offset = w.Register - GameBoy.WaveRamBase;
                    if (offset is < 0 or >= 16) continue;
                    var shift = (15 - offset) * 8;
                    wave = (wave & ~((UInt128)255 << shift)) | ((UInt128)w.Value << shift);
                }
            }

            changes.Clear();
            keyOn = 0;
            var previous = active;
            active = 0;
            for (var slot = 0; slot < budget; slot++)
                if (owners[slot] >= 0 && !frame.Tone(owners[slot]).Playing) owners[slot] = -1;
            for (var i = 0; i < frame.ToneCount; i++)
            {
                var tone = frame.Tone(i);
                if (!tone.Playing) continue;
                var slot = Array.IndexOf(owners, i, 0, budget);
                var fresh = slot < 0;
                if (fresh) slot = Array.IndexOf(owners, -1, 0, budget);
                if (slot < 0) { reduced = true; continue; }
                owners[slot] = i;
                var sample = bank.Tone(tone, wave, reserve);
                Voice(slot, sample, tone.FrequencyHz * 32, tone.LinearLevel,
                    tone.PanLeft, tone.PanRight, fresh || tone.Retriggered);
            }
            if (noise)
            {
                Set(0x3d, 1 << budget);
                if (frame.Noise is { Playing: true } n)
                {
                    Set(0x6c, 0x20 | SoundDsp.NoiseClock(n.ClockRateHz));
                    Voice(budget, 0, 32000, n.LinearLevel * 0.65, n.PanLeft, n.PanRight, n.Retriggered);
                }
            }
            // Reserve at least the waits through the end and the release.
            // A long DAC stream can otherwise consume all space on tick 0.
            var sampleReserve = reserve + (end - time + 126) / 127 + 128;
            if (frame.Dmc is { Sample: { } source } dmc && (dmc.Started || dmc.Playing)
                && bank.Pcm(grid, source, dmc.Looping, sampleReserve) is { } hit)
            {
                Voice(7, hit.Index, hit.Rate, 1, dmc.PanLeft, dmc.PanRight, dmc.Started && !dmc.Looping);
            }
            keyOn |= active & ~previous;
            Set(0x5c, active ^ 255);
            if (keyOn != 0) changes.AddRange([0x4c, (byte)keyOn]);
            if (changes.Count == 0 && !loop) continue;
            Wait(time);
            if (loop) { repeat = cursor; intro = time; }
            changes.CopyTo(ram, cursor);
            cursor += changes.Count;
            writes += changes.Count / 2;
        }

        if (end - elapsed > (bank.Start - cursor - 4) * 127)
        {
            trimmed = true;
            end = elapsed + (bank.Start - cursor - 4) * 127;
        }
        Wait(end);
        if (intro == null || trimmed)
        {
            intro = null;
            ram[cursor++] = 0x5c;
            ram[cursor++] = 255;
            writes++;
            repeat = cursor;
            ram[cursor++] = 0xff; // Wait in silence after a one-shot.
        }
        ram[cursor++] = 0x80;
        var result = new ChipWriteResult
        {
            Vgm = Build(ram, repeat, end, intro, grid.Log.Gd3, name),
            RegisterWrites = writes,
            Silent = !audible,
        };
        result.Output["duration_seconds"] = end / (double)TimerHz;
        result.Output["loop_start_seconds"] = intro / (double)TimerHz;
        result.Output["brr_bytes"] = BankEnd - bank.Start;
        result.Output["brr_samples"] = bank.Count;
        result.Output["sequence_bytes"] = cursor - Sequence;
        if (trimmed || bank.Limited)
            result.Warnings.Add(new(WarningCodes.SpcCapacity,
                $"SPC limits (64 KiB RAM, 256 samples, 10 minutes, 120000 ticks). Sequence shortened: {trimmed}. Samples reduced or omitted: {bank.Limited}."));
        if (reduced) result.Warnings.Add(new(WarningCodes.PolyphonyReduced, "Simultaneous tones exceeded the free S-DSP voices."));
        if (clipped) result.Warnings.Add(new(WarningCodes.Timbre, "Some playback rates exceeded the S-DSP pitch range."));
        if (grid.Source == SoundChip.MegaDriveYm2612)
            result.Warnings.Add(new(WarningCodes.Timbre, "FM tones use pulse waves selected by brightness."));
        return result;
    }

    private void Wait(int time)
    {
        while (elapsed < time)
        {
            var delta = Math.Min(127, time - elapsed);
            ram[cursor++] = (byte)(128 + delta);
            elapsed += delta;
        }
    }

    private void Voice(int slot, int sample, double rate, double level, bool left, bool right, bool trigger)
    {
        var offset = slot * 16;
        var volume = Math.Clamp((int)Math.Round(level * peakVolume), 1, 127);
        var pitch = (int)Math.Round(rate * 4096 / 32000);
        clipped |= pitch > 16383;
        pitch = Math.Clamp(pitch, 1, 16383);
        // A muted DAC can be routed back to either side mid-sample.
        audible |= left || right;
        active |= 1 << slot;
        if (trigger || cache[offset + 4] != sample) keyOn |= 1 << slot;
        Set(offset, left ? volume : 0);
        Set(offset + 1, right ? volume : 0);
        Set(offset + 2, pitch & 255);
        Set(offset + 3, pitch >> 8);
        Set(offset + 4, sample);
    }

    private void Set(int address, int value)
    {
        if (cache[address] == value) return;
        cache[address] = value;
        changes.Add((byte)address);
        changes.Add((byte)value);
    }
}
