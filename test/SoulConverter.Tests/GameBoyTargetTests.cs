using System.Text.Json.Nodes;
using SoulConverter.Tests.Support;

namespace SoulConverter.Tests;

/// <summary>What a log becomes on the Game Boy DMG, including what happens to the NES sample channel.</summary>
public sealed class GameBoyTargetTests
{
    private const int NR10 = 0x00, NR12 = 0x02, NR14 = 0x04, NR30 = 0x0A, NR32 = 0x0C, NR34 = 0x0E, NR42 = 0x11, NR44 = 0x13;

    public static TheoryData<string, DpcmStrategy> SongsAndStrategies()
    {
        var data = new TheoryData<string, DpcmStrategy>();
        foreach (var song in new[] { "four-channel", "drum-kit", "sampled-bass" })
        {
            foreach (var strategy in Enum.GetValues<DpcmStrategy>())
            {
                data.Add(song, strategy);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(SongsAndStrategies))]
    public void The_log_stays_inside_what_a_strict_importer_reads(string song, DpcmStrategy strategy)
    {
        var result = ToGameBoy(Song(song), new ConversionOptions { Dpcm = strategy });

        Assert.Subset(new SortedSet<int> { 0x61, 0x62, 0x66, 0xB3 }, TestVgm.Commands(result.Vgm));
        Assert.All(TestVgm.Writes(result.Vgm), write => Assert.True(write.Register is <= 0x16 or (>= 0x20 and <= 0x2F), $"register 0x{write.Register:X2}"));
        Assert.Equal(4194304u, TestVgm.Clock(result.Vgm, 0x80));
        Assert.Equal(0u, TestVgm.Clock(result.Vgm, 0x84));
    }

    [Theory]
    [MemberData(nameof(SongsAndStrategies))]
    public void The_length_and_the_loop_point_survive(string song, DpcmStrategy strategy)
    {
        var source = Song(song);

        var result = ToGameBoy(source, new ConversionOptions { Dpcm = strategy });

        Assert.Equal(TestVgm.TotalSamples(source), TestVgm.TotalSamples(result.Vgm));
        Assert.Equal(TestVgm.FrameSamples, TestVgm.LoopSample(result.Vgm));
    }

    [Fact]
    public void Bass_below_the_game_boy_floor_is_raised_by_whole_octaves_and_reported()
    {
        // Triangle timer $7FF: 27.3 Hz, under the wave channel's 32 Hz floor.
        var result = ToGameBoy(TestVgm.Nes([(0x4015, 0x04), (0x4008, 0xFF), (0x400A, 0xFF), (0x400B, 0xFF)], [], []));

        var played = ScoreDecoder.Decode(SoundChip.GameBoyDmg, result.Vgm)[2][2];
        Assert.True(played.Playing);
        Assert.InRange(played.Hz, 54.0, 55.2);
        Assert.Contains(result.Warnings, warning => warning.Code == WarningCodes.Transposed && warning.Message.StartsWith("triangle", StringComparison.Ordinal));
    }

    [Fact]
    public void Clamping_instead_of_transposing_keeps_the_note_on_the_lowest_pitch_and_reports_nothing()
    {
        var result = ToGameBoy(
            TestVgm.Nes([(0x4015, 0x04), (0x4008, 0xFF), (0x400A, 0xFF), (0x400B, 0xFF)], [], []),
            new ConversionOptions { TransposeOutOfRange = false });

        var played = ScoreDecoder.Decode(SoundChip.GameBoyDmg, result.Vgm)[2][2];
        Assert.True(played.Playing);
        Assert.Equal(32.0, played.Hz);
        Assert.DoesNotContain(result.Warnings, warning => warning.Code == WarningCodes.Transposed);
    }

    [Fact]
    public void Envelope_mode_is_smaller_than_retrigger_mode()
    {
        var retrigger = ToGameBoy(DemoSongs.FourChannel(), new ConversionOptions { VolumeMode = VolumeMode.Retrigger });
        var envelope = ToGameBoy(DemoSongs.FourChannel(), new ConversionOptions { VolumeMode = VolumeMode.Envelope });

        Assert.True(envelope.Vgm.Length < retrigger.Vgm.Length, $"envelope {envelope.Vgm.Length} bytes, retrigger {retrigger.Vgm.Length}");
    }

    [Fact]
    public void Envelope_mode_hands_a_decaying_note_to_the_game_boy_envelope_unit()
    {
        // Pulse 1 with a decaying envelope of period 3: (3 + 1) / 240 s per step, which is one
        // Game Boy envelope step of 1/64 s.
        var result = ToGameBoy(
            TestVgm.Nes([(0x4015, 0x01), (0x4000, 0x83), (0x4002, 0xFD), (0x4003, 0x08)], [], [], [], [], []),
            new ConversionOptions { VolumeMode = VolumeMode.Envelope });

        var volumeWrites = TestVgm.Writes(result.Vgm).Where(write => write.Register == NR12 && write.Value != 0).Select(write => write.Value);
        Assert.Equal([0xF1], volumeWrites);
    }

    [Fact]
    public void Software_fading_nes_square_fits_a_single_hardware_envelope_without_mid_note_retriggers()
    {
        // Software volume table (const=1) descending 10..2 across 9 frames with no mid-note $4003 writes.
        var frames = new (int, int)[][]
        {
            [(0x4015, 0x01), (0x4000, 0x9A), (0x4002, 0xFD), (0x4003, 0x08)],
            [(0x4000, 0x99)],
            [(0x4000, 0x98)],
            [(0x4000, 0x97)],
            [(0x4000, 0x96)],
            [(0x4000, 0x95)],
            [(0x4000, 0x94)],
            [(0x4000, 0x93)],
            [(0x4000, 0x92)],
        };

        // Default VolumeMode is Envelope.
        var result = ToGameBoy(TestVgm.Nes(frames));

        Assert.Equal("envelope", result.Report["settings"]!["volume_mode"]!.GetValue<string>());
        var writes = TestVgm.Writes(result.Vgm);
        Assert.Single(writes, write => write.Register == NR14 && (write.Value & 0x80) != 0);

        var nr12 = writes.Single(write => write.Register == NR12 && write.Value != 0).Value;
        Assert.Equal(0, nr12 & 0x08); // downward envelope
        Assert.True((nr12 & 0x07) > 0, $"expected non-zero fitted pace, got NR12=0x{nr12:X2}");

        var decoded = DecodeDmgEnvelopeVolumes(result.Vgm, channel: 0);
        int[] expected = [10, 9, 8, 7, 6, 5, 4, 3, 2];
        Assert.Equal(expected.Length, decoded.Length);
        Assert.All(expected.Zip(decoded), pair => Assert.InRange(pair.Second, pair.First - 1, pair.First + 1));
    }

    [Fact]
    public void Short_attack_swell_then_software_decay_fits_one_envelope_without_retriggering()
    {
        // Classic NES driver swell-then-decay curve: [8, 9, 10, 10, 9, 8, 7, 5, 4, 3].
        int[] volumes = [8, 9, 10, 10, 9, 8, 7, 5, 4, 3];
        var frames = new (int, int)[volumes.Length][];
        frames[0] = [(0x4015, 0x01), (0x4000, 0x90 | volumes[0]), (0x4002, 0xFD), (0x4003, 0x08)];
        for (var index = 1; index < volumes.Length; index++)
        {
            frames[index] = [(0x4000, 0x90 | volumes[index])];
        }

        var result = ToGameBoy(TestVgm.Nes(frames));

        var writes = TestVgm.Writes(result.Vgm);
        Assert.Single(writes, write => write.Register == NR14 && (write.Value & 0x80) != 0);

        var decoded = DecodeDmgEnvelopeVolumes(result.Vgm, channel: 0);
        Assert.Equal(volumes.Length, decoded.Length);
        Assert.All(volumes.Zip(decoded), pair => Assert.InRange(pair.Second, pair.First - 2, pair.First + 2));
    }

    [Fact]
    public void Sn76489_fading_tone_fits_a_hardware_envelope_without_mid_note_retriggers()
    {
        // Tone 0 at 440 Hz (period 254 = 0x0FE) fading by 2 dB per frame over 8 frames.
        var frames = new int[][]
        {
            [0x8E, 0x0F, 0x90],
            [0x91],
            [0x92],
            [0x93],
            [0x94],
            [0x95],
            [0x96],
            [0x97],
        };

        var result = ToGameBoy(TestVgm.Sn(frames));

        var writes = TestVgm.Writes(result.Vgm);
        Assert.Single(writes, write => write.Register == NR14 && (write.Value & 0x80) != 0);

        var nr12 = writes.Single(write => write.Register == NR12 && write.Value != 0).Value;
        Assert.Equal(0, nr12 & 0x08);
        Assert.True((nr12 & 0x07) > 0, $"expected non-zero fitted pace, got NR12=0x{nr12:X2}");

        var decoded = DecodeDmgEnvelopeVolumes(result.Vgm, channel: 0);
        Assert.True(decoded[0] >= 12, $"initial volume {decoded[0]}");
        Assert.True(decoded[^1] < decoded[0] - 4, $"tail volume {decoded[^1]} should decay well below {decoded[0]}");
    }

    [Fact]
    public void Mega_drive_fm_decaying_note_fits_a_single_hardware_envelope_without_mid_note_retriggers()
    {
        // YM2612 FM channel 0 (Alg 0, OP4 carrier) with instant attack (AR=31) and steady decay
        // (D1R=14, SL=15) held for 14 frames so the FM ADSR decays smoothly.
        var frame0 = new List<byte>();
        frame0.AddRange(TestVgm.Ym(0, 0xB0, 0x00)); // Alg 0: OP4 sole carrier
        frame0.AddRange(TestVgm.Ym(0, 0xB4, 0xC0)); // L+R
        foreach (var off in new[] { 0x00, 0x04, 0x08, 0x0C })
        {
            frame0.AddRange(TestVgm.Ym(0, 0x30 + off, 0x01)); // MUL = 1
            frame0.AddRange(TestVgm.Ym(0, 0x40 + off, 0x7F)); // TL = 127 (silent)
            frame0.AddRange(TestVgm.Ym(0, 0x50 + off, 0x1F)); // AR = 31 (instant)
            frame0.AddRange(TestVgm.Ym(0, 0x60 + off, 0x0E)); // D1R = 14 (smooth audible decay)
            frame0.AddRange(TestVgm.Ym(0, 0x70 + off, 0x00)); // D2R = 0
            frame0.AddRange(TestVgm.Ym(0, 0x80 + off, 0xFF)); // SL = 15, RR = 15
        }

        // 440 Hz on YM2612: block 4, fnum 1211 (0x4BB).
        frame0.AddRange(TestVgm.Ym(0, 0x4C, 0x00)); // OP4 TL = 0 (full volume)
        frame0.AddRange(TestVgm.Ym(0, 0xA4, (4 << 3) | (0x4BB >> 8)));
        frame0.AddRange(TestVgm.Ym(0, 0xA0, 0x4BB & 0xFF));
        frame0.AddRange(TestVgm.Ym(0, 0x28, 0x80)); // Key-on OP4, ch 0

        var frames = Enumerable.Repeat(Array.Empty<byte>(), 14).ToArray();
        frames[0] = [.. frame0];

        var result = ToGameBoy(TestVgm.Md(frames));

        var writes = TestVgm.Writes(result.Vgm);
        Assert.Single(writes, write => write.Register == NR14 && (write.Value & 0x80) != 0);

        var nr12 = writes.Single(write => write.Register == NR12 && write.Value != 0).Value;
        Assert.Equal(0, nr12 & 0x08);
        Assert.True((nr12 & 0x07) > 0, $"expected non-zero fitted FM pace, got NR12=0x{nr12:X2}");

        var decoded = DecodeDmgEnvelopeVolumes(result.Vgm, channel: 0);
        Assert.True(decoded[0] >= 12, $"initial FM volume {decoded[0]}");
        Assert.True(decoded[^1] < decoded[0] - 4, $"tail FM volume {decoded[^1]} should decay well below {decoded[0]}");
    }

    [Fact]
    public void Held_note_with_a_sharp_reattack_reanchors_and_stays_audible()
    {
        // Continuous NES square with no silence and no $4003 retrigger: decays 12..2 then re-attacks 12..2.
        int[] volumes = [12, 10, 8, 6, 4, 2, 12, 10, 8, 6, 4, 2];
        var frames = new (int, int)[volumes.Length][];
        frames[0] = [(0x4015, 0x01), (0x4000, 0x90 | volumes[0]), (0x4002, 0xFD), (0x4003, 0x08)];
        for (var index = 1; index < volumes.Length; index++)
        {
            frames[index] = [(0x4000, 0x90 | volumes[index])];
        }

        var result = ToGameBoy(TestVgm.Nes(frames));

        var triggers = TestVgm.Writes(result.Vgm).Count(write => write.Register == NR14 && (write.Value & 0x80) != 0);
        Assert.Equal(2, triggers);

        var decoded = DecodeDmgEnvelopeVolumes(result.Vgm, channel: 0);
        Assert.True(decoded[6] >= 9, $"expected re-anchored attack at frame 6 to be loud, got {decoded[6]}");
        Assert.True(decoded[11] > 0, $"expected second decay tail to remain audible, got {decoded[11]}");
    }

    [Fact]
    public void Software_fading_noise_fits_a_single_hardware_envelope_without_mid_note_retriggers()
    {
        int[] volumes = [12, 11, 10, 9, 8, 7, 6, 5];
        var frames = new (int, int)[volumes.Length][];
        frames[0] = [(0x4015, 0x08), (0x400C, 0x30 | volumes[0]), (0x400E, 0x04), (0x400F, 0xF8)];
        for (var index = 1; index < volumes.Length; index++)
        {
            frames[index] = [(0x400C, 0x30 | volumes[index])];
        }

        var result = ToGameBoy(TestVgm.Nes(frames));

        var writes = TestVgm.Writes(result.Vgm);
        Assert.Single(writes, write => write.Register == NR44 && (write.Value & 0x80) != 0);

        var nr42 = writes.Single(write => write.Register == NR42 && write.Value != 0).Value;
        Assert.Equal(0, nr42 & 0x08);
        Assert.True((nr42 & 0x07) > 0, $"expected non-zero fitted noise pace, got NR42=0x{nr42:X2}");

        var decoded = DecodeDmgEnvelopeVolumes(result.Vgm, channel: 3);
        Assert.Equal(volumes.Length, decoded.Length);
        Assert.All(volumes.Zip(decoded), pair => Assert.InRange(pair.Second, pair.First - 1, pair.First + 1));
    }

    [Fact]
    public void Software_fading_nes_square_fits_a_single_envelope_at_higher_tick_rates()
    {
        int[] volumes = [10, 9, 8, 7, 6, 5, 4, 3, 2];
        var frames = new (int, int)[volumes.Length][];
        frames[0] = [(0x4015, 0x01), (0x4000, 0x90 | volumes[0]), (0x4002, 0xFD), (0x4003, 0x08)];
        for (var index = 1; index < volumes.Length; index++)
        {
            frames[index] = [(0x4000, 0x90 | volumes[index])];
        }

        var result = ToGameBoy(TestVgm.Nes(frames), new ConversionOptions { TickHz = 120 });

        var writes = TestVgm.Writes(result.Vgm);
        Assert.Single(writes, write => write.Register == NR14 && (write.Value & 0x80) != 0);

        var nr12 = writes.Single(write => write.Register == NR12 && write.Value != 0).Value;
        Assert.Equal(0, nr12 & 0x08);
        Assert.True((nr12 & 0x07) > 0, $"expected non-zero fitted pace at 120 Hz, got NR12=0x{nr12:X2}");

        var decoded = DecodeDmgEnvelopeVolumes(result.Vgm, channel: 0);
        Assert.Equal(volumes.Length, decoded.Length);
        Assert.All(volumes.Zip(decoded), pair => Assert.InRange(pair.Second, pair.First - 1, pair.First + 1));
    }

    [Fact]
    public void Envelope_mode_restores_a_fitted_envelope_after_dpcm_borrows_the_channel()
    {
        // High-pitched software-fading pulse 1 note cut mid-note by a DPCM kick while the other
        // channels are busy so the allocator borrows CH1 (the swept square) and hands it back.
        var kick = TestVgm.NesDmcBlocks(DemoSongs.DrumKit()).Single(block => block.Address == 0xC000).Payload;
        int[] volumes = [14, 14, 13, 13, 12, 12, 11, 11, 10, 10, 9, 9, 8, 8, 7, 7, 6, 6, 5, 5];
        var frames = volumes.Select(volume => new (int Address, int Value)[] { (0x4000, 0x90 | volume) }).ToArray();
        frames[0] =
        [
            (0x4015, 0x0F),
            (0x4000, 0x90 | volumes[0]), (0x4002, 0x7E), (0x4003, 0x08), // Pulse 1: fading 880 Hz
            (0x4004, 0xBF), (0x4006, 0x5E), (0x4007, 0x08),              // Pulse 2: steady loud high tone
            (0x4008, 0xFF), (0x400A, 0x3E), (0x400B, 0x08),              // Triangle: steady high tone
            (0x400C, 0x3F), (0x400E, 0x04), (0x400F, 0xF8),              // Noise: steady loud noise
        ];
        frames[4] = [.. frames[4], (0x4010, 0x0F), (0x4012, 0x00), (0x4013, (kick.Length - 1) / 16), (0x4015, 0x1F)];

        var result = ToGameBoy(NesWithSample(kick, frames), new ConversionOptions { Dpcm = DpcmStrategy.Full });

        Assert.True(Dpcm(result)["per_host"]!["ch1"]?.GetValue<int>() > 0, $"expected CH1 to be borrowed, got {Dpcm(result).ToJsonString()}");
        var writes = TestVgm.Writes(result.Vgm);
        var restoreSample = writes.Last(write => write.Register == NR10 && write.Value == 0x00).Sample;
        Assert.True(restoreSample > 0, "expected NR10 to be cleared when returning CH1 after borrow");

        var resumedNr12 = writes.Where(write => write.Sample >= restoreSample && write.Register == NR12 && write.Value != 0).Select(write => write.Value).Single();
        Assert.Equal(0, resumedNr12 & 0x08);
        Assert.True((resumedNr12 & 0x07) > 0, $"expected non-zero fitted pace on resumed CH1, got NR12=0x{resumedNr12:X2}");
        Assert.Single(writes, write => write.Sample >= restoreSample && write.Register == NR14 && (write.Value & 0x80) != 0);

        var decoded = DecodeDmgEnvelopeVolumes(result.Vgm, channel: 0);
        Assert.InRange(decoded[^1], 4, 6);
    }

    [Fact]
    public void Retrigger_mode_still_retriggers_on_every_volume_step_when_explicitly_requested()
    {
        var frames = new (int, int)[][]
        {
            [(0x4015, 0x01), (0x4000, 0x9A), (0x4002, 0xFD), (0x4003, 0x08)],
            [(0x4000, 0x99)],
            [(0x4000, 0x98)],
            [(0x4000, 0x97)],
            [(0x4000, 0x96)],
            [(0x4000, 0x95)],
            [(0x4000, 0x94)],
            [(0x4000, 0x93)],
            [(0x4000, 0x92)],
        };

        var result = ToGameBoy(TestVgm.Nes(frames), new ConversionOptions { VolumeMode = VolumeMode.Retrigger });

        Assert.Equal("retrigger", result.Report["settings"]!["volume_mode"]!.GetValue<string>());
        var writes = TestVgm.Writes(result.Vgm);
        Assert.Equal(9, writes.Count(write => write.Register == NR14 && (write.Value & 0x80) != 0));
        Assert.Equal([0xA0, 0x90, 0x80, 0x70, 0x60, 0x50, 0x40, 0x30, 0x20], writes.Where(write => write.Register == NR12 && write.Value != 0).Select(write => write.Value));
    }

    [Fact]
    public void A_finer_grid_costs_more_bytes_and_keeps_the_length()
    {
        var coarse = ToGameBoy(DemoSongs.FourChannel(), new ConversionOptions { TickHz = 60 });
        var fine = ToGameBoy(DemoSongs.FourChannel(), new ConversionOptions { TickHz = 240 });

        Assert.True(fine.Vgm.Length > coarse.Vgm.Length, $"240 Hz {fine.Vgm.Length} bytes, 60 Hz {coarse.Vgm.Length}");
        Assert.Equal(TestVgm.TotalSamples(coarse.Vgm), TestVgm.TotalSamples(fine.Vgm));
    }

    [Fact]
    public void The_bass_rests_through_the_output_level_and_the_wave_channel_is_started_once()
    {
        // A triangle note, a rest, and another note. Triggering CH3 again or switching its DAC off
        // would click on every note of the bass line.
        (int, int)[] note = [(0x4008, 0xFF), (0x400A, 0x7E), (0x400B, 0x08)];
        var result = ToGameBoy(TestVgm.Nes([(0x4015, 0x04), .. note], [], [], [(0x4008, 0x80)], [], [], note, [], []));

        var writes = TestVgm.Writes(result.Vgm);
        Assert.Equal([0x00, 0x80], writes.Where(write => write.Register == NR30).Select(write => write.Value));
        Assert.Single(writes, write => write.Register == NR34 && (write.Value & 0x80) != 0);
        Assert.Equal([0x20, 0x00, 0x20], writes.Where(write => write.Register == NR32).Select(write => write.Value));
    }

    [Fact]
    public void A_square_third_tone_loads_a_square_into_wave_ram()
    {
        var result = ToGameBoy(TestVgm.Sn([0xC0 | 0x0E, 0x0F, 0xD0]));

        var waveRam = TestVgm.Writes(result.Vgm).Where(write => write.Register >= 0x20).Select(write => write.Value);
        Assert.Equal([.. Enumerable.Repeat(0xFF, 8), .. Enumerable.Repeat(0x00, 8)], waveRam);
    }

    [Fact]
    public void The_sample_channel_is_dropped_by_default_and_the_loss_is_reported()
    {
        var result = ToGameBoy(DemoSongs.DrumKit());

        Assert.Equal(DpcmStrategy.Off, result.Dpcm);
        Assert.Equal(16, Dpcm(result)["hits"]!.GetValue<int>());
        Assert.Equal(0, Dpcm(result)["placed"]!.GetValue<int>());
        Assert.Contains(result.Warnings, warning => warning.Code == WarningCodes.DpcmDropped);
    }

    [Fact]
    public void The_report_names_every_distinct_sample_and_what_it_is_taken_for()
    {
        var result = ToGameBoy(DemoSongs.DrumKit());

        var roles = Dpcm(result)["samples"]!.AsArray().ToDictionary(sample => sample!["address"]!.GetValue<string>(), sample => sample!["role"]!.GetValue<string>());
        Assert.Equal(new Dictionary<string, string> { ["0xC000"] = "kick", ["0xC180"] = "snare", ["0xC280"] = "hat" }, roles);
    }

    [Fact]
    public void A_bolder_strategy_never_plays_fewer_hits()
    {
        var placed = new[] { DpcmStrategy.Off, DpcmStrategy.Safe, DpcmStrategy.Balanced, DpcmStrategy.Full }
            .Select(strategy => Dpcm(ToGameBoy(DemoSongs.DrumKit(), new ConversionOptions { Dpcm = strategy }))["placed"]!.GetValue<int>())
            .ToArray();

        Assert.Equal(0, placed[0]);
        Assert.True(placed[1] > 0, "the safe strategy plays drums");
        Assert.Equal(placed.Order(), placed);
    }

    [Fact]
    public void The_safe_strategy_only_ever_borrows_the_noise_channel()
    {
        var result = ToGameBoy(DemoSongs.DrumKit(), new ConversionOptions { Dpcm = DpcmStrategy.Safe });

        Assert.Equal(["ch4"], Dpcm(result)["per_host"]!.AsObject().Select(entry => entry.Key));
    }

    [Fact]
    public void Re_synthesised_drums_sound_where_the_noise_channel_was_free()
    {
        // The drum kit song plays no NES noise at all, so every noise frame is a drum.
        var off = ScoreDecoder.Decode(SoundChip.GameBoyDmg, ToGameBoy(DemoSongs.DrumKit()).Vgm);
        var safe = ScoreDecoder.Decode(SoundChip.GameBoyDmg, ToGameBoy(DemoSongs.DrumKit(), new ConversionOptions { Dpcm = DpcmStrategy.Safe }).Vgm);

        Assert.DoesNotContain(off, frame => frame[3].Playing);
        Assert.True(safe[1][3].Playing, "the first kick sounds on the frame it was triggered");
    }

    [Fact]
    public void A_borrowed_square_is_handed_back_with_its_sweep_cleared()
    {
        var result = ToGameBoy(DemoSongs.DrumKit(), new ConversionOptions { Dpcm = DpcmStrategy.Full });

        Assert.Equal(0x00, TestVgm.Writes(result.Vgm).Last(write => write.Register == NR10).Value);
    }

    [Fact]
    public void A_sample_played_at_many_rates_is_recognised_as_an_instrument_and_played_on_the_wave_channel()
    {
        var result = ToGameBoy(DemoSongs.SampledBass(), new ConversionOptions { Dpcm = DpcmStrategy.Balanced });

        Assert.All(Dpcm(result)["samples"]!.AsArray(), sample => Assert.Equal("tonal", sample!["role"]!.GetValue<string>()));
        var hosts = Dpcm(result)["per_host"]!.AsObject();
        Assert.True(hosts["ch3"]!.GetValue<int>() > Dpcm(result)["placed"]!.GetValue<int>() / 2, hosts.ToJsonString());
    }

    [Fact]
    public void A_sampled_bass_is_left_out_by_the_strategy_that_never_touches_the_melody()
    {
        var result = ToGameBoy(DemoSongs.SampledBass(), new ConversionOptions { Dpcm = DpcmStrategy.Safe });

        Assert.Equal(0, Dpcm(result)["placed"]!.GetValue<int>());
    }

    [Fact]
    public void A_role_forced_by_hand_reaches_the_report()
    {
        var result = ToGameBoy(
            DemoSongs.DrumKit(),
            new ConversionOptions { Dpcm = DpcmStrategy.Safe, DpcmRoles = new Dictionary<int, DpcmRole> { [0xC000] = DpcmRole.Snare } });

        var kick = Dpcm(result)["samples"]!.AsArray().Single(sample => sample!["address"]!.GetValue<string>() == "0xC000")!;
        Assert.Equal("snare", kick["role"]!.GetValue<string>());
        Assert.True(kick["overridden"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(0xFF)] // the DAC walked one way to a new level
    [InlineData(0x55)] // encoded silence: the level only dithers by one step
    public void A_sample_that_is_not_a_sound_is_never_played_as_a_drum(int fill)
    {
        var rom = Enumerable.Repeat((byte)fill, 65).ToArray();
        var source = NesWithSample(rom, [(0x4015, 0x0F)], [(0x4010, 0x0F), (0x4012, 0x00), (0x4013, 0x04), (0x4015, 0x1F)], [], [], [], []);

        var result = ToGameBoy(source, new ConversionOptions { Dpcm = DpcmStrategy.Full });

        Assert.Equal("artifact", Dpcm(result)["samples"]![0]!["role"]!.GetValue<string>());
        Assert.Equal(0, Dpcm(result)["placed"]!.GetValue<int>());
        Assert.True(result.IsSilent);
    }

    private static ConversionResult ToGameBoy(byte[] source, ConversionOptions? options = null) =>
        VgmConverter.Convert(source, SoundChip.GameBoyDmg, options);

    private static JsonObject Dpcm(ConversionResult result) => result.Report["dpcm"]!.AsObject();

    private static byte[] Song(string name) => name switch
    {
        "four-channel" => DemoSongs.FourChannel(),
        "drum-kit" => DemoSongs.DrumKit(),
        _ => DemoSongs.SampledBass(),
    };

    // Independent 64 Hz DMG envelope decoder on the 60 Hz frame grid, reading only the emitted VGM bytes.
    private static int[] DecodeDmgEnvelopeVolumes(byte[] vgm, int channel)
    {
        const double EnvelopePeriodSamples = 44100.0 / 64.0;
        var volumeRegister = channel switch { 0 => NR12, 1 => 0x07, _ => NR42 };
        var triggerRegister = channel switch { 0 => NR14, 1 => 0x09, _ => NR44 };

        var writes = TestVgm.Writes(vgm);
        var frameCount = Math.Max(1, (int)Math.Ceiling(TestVgm.TotalSamples(vgm) / (double)TestVgm.FrameSamples));
        var volumes = new int[frameCount];
        var writeIndex = 0;
        var nextClock = EnvelopePeriodSamples;
        var nrx2 = 0;
        var enabled = false;
        var volume = 0;
        var increase = false;
        var pace = 0;
        var timer = 0;

        for (var frame = 0; frame < frameCount; frame++)
        {
            var sample = frame * TestVgm.FrameSamples;
            while ((int)Math.Round(nextClock) <= sample)
            {
                if (enabled && pace > 0 && --timer <= 0)
                {
                    timer = pace;
                    volume = Math.Clamp(volume + (increase ? 1 : -1), 0, 15);
                }

                nextClock += EnvelopePeriodSamples;
            }

            while (writeIndex < writes.Count && writes[writeIndex].Sample <= sample)
            {
                var write = writes[writeIndex++];
                if (write.Register == volumeRegister)
                {
                    nrx2 = write.Value;
                    enabled &= (nrx2 & 0xF8) != 0;
                }
                else if (write.Register == triggerRegister && (write.Value & 0x80) != 0)
                {
                    enabled = (nrx2 & 0xF8) != 0;
                    volume = nrx2 >> 4;
                    increase = (nrx2 & 0x08) != 0;
                    pace = nrx2 & 0x07;
                    timer = pace;
                }
            }

            volumes[frame] = enabled ? volume : 0;
        }

        return volumes;
    }

    // A 2A03 log with sample data at $C000, as a 0xC2 data block ahead of the first frame.
    private static byte[] NesWithSample(byte[] rom, params (int Address, int Value)[][] frames)
    {
        var plain = TestVgm.Nes(frames);
        byte[] block = [0x67, 0x66, 0xC2, .. BitConverter.GetBytes((uint)(rom.Length + 2)), 0x00, 0xC0, .. rom];
        return [.. plain[..0x100], .. block, .. plain[0x100..]];
    }
}
