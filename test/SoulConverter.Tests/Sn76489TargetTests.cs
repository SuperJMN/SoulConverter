using System.Buffers.Binary;
using System.Text.Json.Nodes;
using SoulConverter.Tests.Support;

namespace SoulConverter.Tests;

/// <summary>What a 2A03 or DMG log becomes on the SN76489 of the Master System and Game Gear.</summary>
public sealed class Sn76489TargetTests
{
    [Fact]
    public void A_nes_pulse_becomes_a_psg_tone_at_its_frequency_and_volume()
    {
        // Pulse 1: constant volume 15, 50% duty, timer 253 (440 Hz).
        var result = ToPsg(TestVgm.Nes(
            [(0x4015, 0x01), (0x4000, 0xBF), (0x4002, 0xFD), (0x4003, 0x08)],
            []));

        var states = Psg.States(result.Vgm);
        Assert.Equal(Psg.Period(TestVgm.NesClock / (16.0 * 254)), states[0][0]);
        Assert.Equal(0, states[0][1]);
        Assert.Equal(states[0], states[1]);
        Assert.DoesNotContain(result.Warnings, warning => warning.Code == WarningCodes.Duty);
    }

    [Fact]
    public void A_nes_envelope_decays_and_the_length_counter_ends_the_note()
    {
        // Pulse 2: a decaying envelope (period 0: one step per quarter frame) with a long length,
        // then a short note: length index 3 (2 half frames).
        var result = ToPsg(TestVgm.Nes(
            [(0x4015, 0x02), (0x4004, 0x80), (0x4006, 0xFD), (0x4007, 0x08)],
            [],
            [],
            [(0x4007, 0x18)],
            [],
            [],
            []));

        var attenuations = Psg.States(result.Vgm).Select(state => state[3]).ToArray();
        Assert.True(attenuations[1] < attenuations[2] && attenuations[2] < attenuations[3], $"attenuations {string.Join(',', attenuations)}");
        Assert.Equal(15, attenuations[6]);
    }

    [Fact]
    public void The_nes_triangle_and_noise_take_the_third_tone_and_the_noise_channel()
    {
        var result = ToPsg(TestVgm.Nes(
            [(0x4015, 0x0C), (0x4008, 0xFF), (0x400A, 0x7E), (0x400B, 0x08), (0x400C, 0x3A), (0x400E, 0x83), (0x400F, 0x08)],
            [],
            []));

        var state = Psg.States(result.Vgm)[1];
        Assert.Equal(Psg.Period(TestVgm.NesClock / (32.0 * 127)), state[4]);
        Assert.Equal(Psg.Attenuation(12), state[5]);  // the triangle has no volume; it plays at 12
        Assert.Equal(0, state[6] & 0x04);             // short mode: periodic noise
        Assert.Equal(Psg.Attenuation(10), state[7]);  // constant volume 10
    }

    [Fact]
    public void What_the_psg_cannot_play_is_reported_once_each()
    {
        // A 12.5% pulse below the PSG's range, over two frames, while a DPCM sample plays.
        var result = ToPsg(TestVgm.Nes(
            [(0x4010, 0x0F), (0x4013, 0x10), (0x4015, 0x11), (0x4000, 0x3F), (0x4001, 0x08), (0x4002, 0xFF), (0x4003, 0x0F)],
            [(0x4000, 0x7F)],
            []));

        Assert.Single(result.Warnings, warning => warning.Code == WarningCodes.DpcmDropped);
        Assert.Single(result.Warnings, warning => warning.Code == WarningCodes.Duty);
        Assert.Single(result.Warnings, warning => warning.Code == WarningCodes.Transposed);
    }

    [Fact]
    public void Dmc_registers_without_a_sample_playing_lose_nothing()
    {
        var result = ToPsg(TestVgm.Nes(
            [(0x4015, 0x11), (0x4000, 0xBF), (0x4002, 0xFD), (0x4003, 0x08), (0x4010, 0x00)],
            [(0x4010, 0x00)]));

        Assert.DoesNotContain(result.Warnings, warning => warning.Code == WarningCodes.DpcmDropped);
    }

    [Fact]
    public void Writes_that_only_set_up_or_silence_a_channel_do_not_claim_it()
    {
        // Pulse 1, the triangle and noise are silenced; only pulse 2 plays.
        var result = ToPsg(TestVgm.Nes(
            [(0x4015, 0x0F), (0x4000, 0x30), (0x4008, 0x80), (0x400C, 0x30), (0x4004, 0xBF), (0x4006, 0xFD), (0x4007, 0x08)],
            []));

        Assert.Equal([1], Psg.ChannelsWritten(result.Vgm));
        Assert.DoesNotContain(result.Warnings, warning => warning.Code is WarningCodes.Duty or WarningCodes.Timbre);
    }

    [Fact]
    public void A_converted_effect_writes_only_the_channels_its_source_uses()
    {
        var result = ToPsg(TestVgm.Nes([(0x4015, 0x08), (0x400C, 0x3F), (0x400E, 0x04), (0x400F, 0x08)], []));

        Assert.Equal([3], Psg.ChannelsWritten(result.Vgm));
    }

    [Fact]
    public void The_nes_five_step_frame_counter_clocks_envelopes_more_slowly()
    {
        // A decaying envelope steps once per quarter frame: 240 times a second in 4-step mode, 192
        // in 5-step mode, so after a few frames the 5-step one is louder.
        (int, int)[] note = [(0x4015, 0x01), (0x4000, 0x80), (0x4001, 0x08), (0x4002, 0xFD), (0x4003, 0x08)];
        var fourStep = Psg.States(ToPsg(TestVgm.Nes(note, [], [], [])).Vgm);
        var fiveStep = Psg.States(ToPsg(TestVgm.Nes([(0x4017, 0x80), .. note], [], [], [])).Vgm);

        Assert.True(fiveStep[3][1] < fourStep[3][1], $"5-step attenuation {fiveStep[3][1]}, 4-step {fourStep[3][1]}");
    }

    [Fact]
    public void A_low_nes_note_rises_by_octaves_to_fit_the_psg_period()
    {
        // Timer $6FF: about 62.4 Hz, under the PSG's 109.3 Hz floor; one octave up fits. The sweep
        // negates so its target stays in range and the note plays, as games set it.
        var result = ToPsg(TestVgm.Nes([(0x4015, 0x01), (0x4000, 0xBF), (0x4001, 0x08), (0x4002, 0xFF), (0x4003, 0x0E)]));

        var octaveUp = 2 * TestVgm.NesClock / (16.0 * 0x700);
        Assert.InRange(TestVgm.PsgClock / (32 * Psg.States(result.Vgm)[0][0]), octaveUp * 0.99, octaveUp * 1.01);
        Assert.Contains(result.Warnings, warning => warning.Code == WarningCodes.Transposed);
    }

    [Fact]
    public void A_low_note_stays_on_the_lowest_period_when_transposing_is_off()
    {
        var result = VgmConverter.Convert(
            TestVgm.Nes([(0x4015, 0x01), (0x4000, 0xBF), (0x4001, 0x08), (0x4002, 0xFF), (0x4003, 0x0E)]),
            SoundChip.Sn76489,
            new ConversionOptions { TransposeOutOfRange = false });

        Assert.Equal(0x3FF, Psg.States(result.Vgm)[0][0]);
        Assert.DoesNotContain(result.Warnings, warning => warning.Code == WarningCodes.Transposed);
    }

    [Fact]
    public void A_game_boy_square_wave_and_noise_take_the_psg_channels()
    {
        var result = ToPsg(TestVgm.Dmg(
            [
                (0xFF26, 0x80), (0xFF25, 0xFF),
                (0xFF11, 0x80), (0xFF12, 0xF0), (0xFF13, 0xD6), (0xFF14, 0x86),  // square 1: 1750 (439.8 Hz), volume 15
                (0xFF1A, 0x80), (0xFF1C, 0x40), (0xFF1D, 0xD6), (0xFF1E, 0x86),  // wave: 50% level
                (0xFF21, 0xA0), (0xFF22, 0x31), (0xFF23, 0x80),                   // noise: volume 10, shift 3, divisor 1
            ],
            []));

        var state = Psg.States(result.Vgm)[0];
        Assert.Equal(Psg.Period(131072.0 / 298), state[0]);
        Assert.Equal(0, state[1]);
        Assert.Equal(Psg.Period(65536.0 / 298), state[4]);
        Assert.Equal(Psg.Attenuation(7), state[5]);
        Assert.Equal(0x04, state[6] & 0x04); // 15-bit LFSR: white noise
        Assert.Equal(Psg.Attenuation(10), state[7]);
        Assert.Contains(result.Warnings, warning => warning.Code == WarningCodes.Timbre && warning.Message.Contains("wave channel", StringComparison.Ordinal));
    }

    [Fact]
    public void The_game_boy_master_volume_scales_every_channel()
    {
        var result = ToPsg(TestVgm.Dmg(
            [(0xFF26, 0x80), (0xFF24, 0x33), (0xFF25, 0xFF), (0xFF11, 0x80), (0xFF12, 0xF0), (0xFF13, 0xD6), (0xFF14, 0x86)]));

        Assert.Equal(Psg.Attenuation(8), Psg.States(result.Vgm)[0][1]); // volume 15 at half master volume
    }

    [Fact]
    public void Turning_the_game_boy_apu_off_clears_its_channels()
    {
        var result = ToPsg(TestVgm.Dmg(
            [(0xFF26, 0x80), (0xFF25, 0xFF), (0xFF24, 0x77), (0xFF11, 0x80), (0xFF12, 0xF0), (0xFF13, 0xD6), (0xFF14, 0x86)],
            [(0xFF26, 0x00), (0xFF26, 0x80), (0xFF14, 0x86)]));

        var states = Psg.States(result.Vgm);
        Assert.Equal(0, states[0][1]);
        Assert.Equal(15, states[1][1]); // the retrigger finds NR12, NR51 and NR50 cleared
    }

    [Fact]
    public void A_game_boy_channel_routed_to_neither_output_is_silent()
    {
        var result = ToPsg(TestVgm.Dmg(
            [(0xFF26, 0x80), (0xFF25, 0xDD), (0xFF16, 0x80), (0xFF17, 0xF0), (0xFF18, 0xD6), (0xFF19, 0x86)]));

        Assert.Equal(15, Psg.States(result.Vgm)[0][3]); // square 2 is channel 1, routed nowhere
        Assert.True(result.IsSilent);
    }

    [Fact]
    public void A_game_boy_channel_on_one_side_only_plays_and_the_lost_panning_is_reported()
    {
        var result = ToPsg(TestVgm.Dmg(
            [(0xFF26, 0x80), (0xFF25, 0x01), (0xFF11, 0x80), (0xFF12, 0xF0), (0xFF13, 0xD6), (0xFF14, 0x86)]));

        Assert.Equal(0, Psg.States(result.Vgm)[0][1]);
        Assert.Contains(result.Warnings, warning => warning.Code == WarningCodes.Stereo);
    }

    [Fact]
    public void A_held_note_is_written_once_not_every_frame()
    {
        var result = ToPsg(TestVgm.Nes(
            [(0x4015, 0x01), (0x4000, 0xBF), (0x4002, 0xFD), (0x4003, 0x08)],
            [], [], [], [], [], [], []));

        Assert.Equal(3, TestVgm.Writes(result.Vgm).Count); // the period's two bytes and the attenuation
    }

    [Fact]
    public void A_noise_restart_rewrites_the_noise_control_to_restart_the_psg_generator()
    {
        (int, int)[] hit = [(0x400C, 0x3F), (0x400E, 0x04), (0x400F, 0x08)];
        var result = ToPsg(TestVgm.Nes([(0x4015, 0x08), .. hit], [], hit, []));

        var controlWrites = TestVgm.Writes(result.Vgm).Where(write => (write.Value & 0xF0) == 0xE0).Select(write => write.Sample);
        Assert.Equal([0, 2 * TestVgm.FrameSamples], controlWrites);
    }

    [Fact]
    public void The_loop_point_lands_on_the_same_frame()
    {
        var result = ToPsg(TestVgm.NesLooping(
            2,
            [(0x4015, 0x01), (0x4000, 0xBF), (0x4002, 0xFD), (0x4003, 0x08)],
            [],
            [(0x4000, 0xB8)],
            []));

        Assert.Equal(2 * TestVgm.FrameSamples, TestVgm.LoopSample(result.Vgm));
    }

    [Fact]
    public void Nes_dpcm_drums_stay_dropped_with_off_and_play_on_noise_only_with_safe()
    {
        var off = ToPsg(DemoSongs.DrumKit());
        var safe = ToPsg(DemoSongs.DrumKit(), new ConversionOptions { Dpcm = DpcmStrategy.Safe });

        Assert.Contains(off.Warnings, warning => warning.Code == WarningCodes.DpcmDropped);
        Assert.Equal(0, Dpcm(off)["placed"]!.GetValue<int>());
        Assert.Equal(16, Dpcm(off)["hits"]!.GetValue<int>());
        Assert.DoesNotContain(3, Psg.ChannelsWritten(off.Vgm));

        Assert.DoesNotContain(safe.Warnings, warning => warning.Code == WarningCodes.DpcmDropped);
        Assert.Equal(16, Dpcm(safe)["placed"]!.GetValue<int>());
        Assert.Equal(["noise"], Dpcm(safe)["per_host"]!.AsObject().Select(entry => entry.Key));

        var offStates = Psg.States(off.Vgm);
        var safeStates = Psg.States(safe.Vgm);
        Assert.True(safeStates[1][7] < 15, "first kick sounds on PSG noise");
        Assert.Equal(15, safeStates[8][7]); // noise silences cleanly between hits
        Assert.Equal(offStates.Select(s => (s[0], s[1], s[2], s[3], s[4], s[5])), safeStates.Select(s => (s[0], s[1], s[2], s[3], s[4], s[5])));
    }

    [Fact]
    public void Nes_dpcm_percussion_on_psg_improves_envelope_correlation_and_onset_recall()
    {
        var off = ToPsg(DemoSongs.DrumKit(), new ConversionOptions { Analyze = true, Dpcm = DpcmStrategy.Off });
        var safe = ToPsg(DemoSongs.DrumKit(), new ConversionOptions { Analyze = true, Dpcm = DpcmStrategy.Safe });
        var balanced = ToPsg(DemoSongs.DrumKit(), new ConversionOptions { Analyze = true, Dpcm = DpcmStrategy.Balanced });
        var full = ToPsg(DemoSongs.DrumKit(), new ConversionOptions { Analyze = true, Dpcm = DpcmStrategy.Full });

        var placed = new[] { off, safe, balanced, full }.Select(r => Dpcm(r)["placed"]!.GetValue<int>()).ToArray();
        Assert.Equal(0, placed[0]);
        Assert.Equal(placed.Order(), placed);

        var offEnv = off.Report["metrics"]!["envelope_correlation"]!.GetValue<double>();
        var balancedEnv = balanced.Report["metrics"]!["envelope_correlation"]!.GetValue<double>();
        var offRecall = off.Report["metrics"]!["onsets"]!["recall"]!.GetValue<double>();
        var balancedRecall = balanced.Report["metrics"]!["onsets"]!["recall"]!.GetValue<double>();
        Assert.True(balancedEnv > offEnv, $"balanced envelope {balancedEnv:0.000} should exceed off {offEnv:0.000}");
        Assert.True(balancedRecall > offRecall, $"balanced onset recall {balancedRecall:0.000} should exceed off {offRecall:0.000}");
    }

    [Fact]
    public void Borrowed_psg_tone_sweeps_a_kick_and_restores_the_interrupted_melody_cleanly()
    {
        // First: tone 0 plays a loud 440 Hz melody (vol 12) while tone 1 is idle, so balanced
        // borrows idle tone 1 for the downward-swept kick and silences it cleanly on release.
        var kickRom = DemoKickRom();
        var frames = new (int, int)[14][];
        frames[0] = [(0x4015, 0x0F), (0x4000, 0xBC), (0x4001, 0x08), (0x4002, 0xFD), (0x4003, 0x08)]; // 440 Hz vol 12
        frames[1] = [];
        frames[2] = [(0x4010, 0x0F), (0x4012, 0x00), (0x4013, (kickRom.Length - 1) / 16), (0x4015, 0x1F)];
        for (var i = 3; i < frames.Length; i++)
        {
            frames[i] = [];
        }

        var plain = TestVgm.Nes(frames);
        byte[] block = [0x67, 0x66, 0xC2, .. BitConverter.GetBytes((uint)(kickRom.Length + 2)), 0x00, 0xC0, .. kickRom];
        byte[] source = [.. plain[..0x100], .. block, .. plain[0x100..]];

        var balanced = ToPsg(source, new ConversionOptions { Dpcm = DpcmStrategy.Balanced });
        var states = Psg.States(balanced.Vgm);

        Assert.True(states[2][3] < 15, "kick attacks on borrowed tone 1");
        Assert.True(states[3][2] > states[2][2], $"kick period sweeps downward in pitch: {states[2][2]} -> {states[3][2]}");
        Assert.Equal(15, states[10][3]); // cleanly silenced after release
        Assert.Equal(Psg.Period(TestVgm.NesClock / (16.0 * 254)), states[10][0]); // tone 0 untouched

        // Second: occupy all 3 tones (tone 0 quiet vol 1, tone 1/2 loud) so Full mode borrows
        // active tone 0 for the kick and restores both its 440 Hz period and attenuation afterwards.
        frames[0] =
        [
            (0x4015, 0x0F),
            (0x4000, 0xB1), (0x4001, 0x08), (0x4002, 0xFD), (0x4003, 0x08), // pulse 1: 440 Hz vol 1
            (0x4004, 0xBF), (0x4005, 0x08), (0x4006, 0xC9), (0x4007, 0x08), // pulse 2: ~554 Hz vol 15
            (0x4008, 0xFF), (0x400A, 0x54), (0x400B, 0x08),                 // triangle: ~658 Hz
        ];
        var busyPlain = TestVgm.Nes(frames);
        byte[] busySource = [.. busyPlain[..0x100], .. block, .. busyPlain[0x100..]];
        var full = ToPsg(busySource, new ConversionOptions { Dpcm = DpcmStrategy.Full });
        var fullStates = Psg.States(full.Vgm);
        var expected440 = Psg.Period(TestVgm.NesClock / (16.0 * 254));

        Assert.Equal(expected440, fullStates[1][0]); // playing 440 Hz before kick
        Assert.True(fullStates[2][0] > expected440, "tone 0 borrowed for low swept kick");
        Assert.Equal(expected440, fullStates[10][0]); // original 440 Hz period restored after kick
        Assert.Equal(Psg.Attenuation(1), fullStates[10][1]); // original attenuation restored after kick
    }

    [Fact]
    public void Mega_drive_dac_drums_re_synthesise_on_psg_with_dpcm_strategies()
    {
        var kick = TestVgm.SyntheticKickPcm(rateHz: 8820, length: 600);
        var snare = TestVgm.SyntheticSnarePcm(seed: 17, length: 450, decayDivisor: 110.0);
        byte[] bank = [.. kick, .. snare];

        // Kick starts at frame 1 (600 * 5 = 3000 samples ≈ 4.1 frames), so frame entry 10 lands at ~frame 14.
        var frames = Enumerable.Range(0, 22).Select(_ => new List<byte>()).ToArray();
        frames[0].AddRange(TestVgm.Ym(0, 0x2B, 0x80));
        frames[0].AddRange(TestVgm.Ym(1, 0xB6, 0xC0));
        TestVgm.AppendMdDacPlay(frames[1], offset: 0, count: kick.Length, waitSamples: 5);
        TestVgm.AppendMdDacPlay(frames[10], offset: kick.Length, count: snare.Length, waitSamples: 5);
        var source = TestVgm.MdLooping(null, includePsgClock: true, pcmBank: bank, [.. frames.Select(f => f.ToArray())]);

        var off = ToPsg(source, new ConversionOptions { Analyze = true, Dpcm = DpcmStrategy.Off });
        var safe = ToPsg(source, new ConversionOptions { Analyze = true, Dpcm = DpcmStrategy.Safe });
        var balanced = ToPsg(source, new ConversionOptions { Analyze = true, Dpcm = DpcmStrategy.Balanced });

        Assert.True(off.IsSilent);
        Assert.Contains(off.Warnings, warning => warning.Code == WarningCodes.DpcmDropped);

        Assert.False(safe.IsSilent);
        Assert.DoesNotContain(safe.Warnings, warning => warning.Code == WarningCodes.DpcmDropped);
        Assert.Equal(2, Dpcm(safe)["placed"]!.GetValue<int>());
        Assert.Equal(["noise"], Dpcm(safe)["per_host"]!.AsObject().Select(entry => entry.Key));
        Assert.Equal([3], Psg.ChannelsWritten(safe.Vgm));

        Assert.False(balanced.IsSilent);
        Assert.Equal(2, Dpcm(balanced)["placed"]!.GetValue<int>());
        var balancedStates = Psg.States(balanced.Vgm);
        Assert.True(balancedStates[1][1] < 15, "kick sweeps tone 0 in balanced mode");
        Assert.True(balancedStates[2][0] > balancedStates[1][0], "kick sweeps downward in pitch");
        Assert.Equal(15, balancedStates[8][1]); // borrowed tone 0 silenced cleanly after release
        Assert.True(balancedStates[14][7] < 15, "snare hits PSG noise");
        Assert.Equal(15, balancedStates[22][7]); // noise silenced cleanly after release

        Assert.True(
            balanced.Report["metrics"]!["envelope_correlation"]!.GetValue<double>() > off.Report["metrics"]!["envelope_correlation"]!.GetValue<double>(),
            "re-synthesised DAC drums improve envelope correlation over silent off mode");
    }

    [Fact]
    public void A_psg_percussion_hit_reaching_the_final_frame_is_silenced_before_loop_wraparound()
    {
        // Looping track: tone 0 plays 440 Hz from frame 0, loop starts at frame 1, and a kick fires
        // on the final frame (frame 4) so its span reaches frames.Count. At TotalSamples the borrowed
        // channel must be silenced (0xBF / att 15) and the loop frame must re-establish tone 0's state.
        var kickRom = DemoKickRom();
        var plain = TestVgm.NesLooping(
            loopFrame: 1,
            [(0x4015, 0x0F), (0x4000, 0xBC), (0x4001, 0x08), (0x4002, 0xFD), (0x4003, 0x08)],
            [],
            [],
            [],
            [(0x4010, 0x0F), (0x4012, 0x00), (0x4013, (kickRom.Length - 1) / 16), (0x4015, 0x1F)]);
        byte[] block = [0x67, 0x66, 0xC2, .. BitConverter.GetBytes((uint)(kickRom.Length + 2)), 0x00, 0xC0, .. kickRom];
        byte[] source = [.. plain[..0x100], .. block, .. plain[0x100..]];
        var loopOffset = BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(0x1C));
        BinaryPrimitives.WriteUInt32LittleEndian(source.AsSpan(0x1C), loopOffset + (uint)block.Length);

        var result = ToPsg(source, new ConversionOptions { Dpcm = DpcmStrategy.Balanced });

        var totalSamples = TestVgm.TotalSamples(result.Vgm);
        var endWrites = TestVgm.Writes(result.Vgm).Where(w => w.Sample == totalSamples).Select(w => w.Value).ToList();
        Assert.Contains(0xBF, endWrites); // borrowed idle tone 1 silenced (ch 1 att 15) at end of loop

        var loopSample = TestVgm.LoopSample(result.Vgm);
        Assert.Equal(TestVgm.FrameSamples, loopSample);
        var loopWrites = TestVgm.Writes(result.Vgm).Where(w => w.Sample == loopSample).Select(w => w.Value).ToList();
        Assert.Contains(loopWrites, value => (value & 0xF0) == 0x80); // tone 0 period re-synced at loop entry
        Assert.Contains(loopWrites, value => (value & 0xF0) == 0x90); // tone 0 attenuation re-synced at loop entry
    }

    [Fact]
    public void Sampled_bass_plays_on_psg_tones_with_balanced_and_stays_quiet_with_safe()
    {
        var safe = ToPsg(DemoSongs.SampledBass(), new ConversionOptions { Dpcm = DpcmStrategy.Safe });
        var balanced = ToPsg(DemoSongs.SampledBass(), new ConversionOptions { Dpcm = DpcmStrategy.Balanced });

        Assert.Equal(0, Dpcm(safe)["placed"]!.GetValue<int>());
        Assert.True(Dpcm(balanced)["placed"]!.GetValue<int>() > 0);
        Assert.DoesNotContain("noise", Dpcm(balanced)["per_host"]!.AsObject().Select(entry => entry.Key));
    }

    private static ConversionResult ToPsg(byte[] source, ConversionOptions? options = null) =>
        VgmConverter.Convert(source, SoundChip.Sn76489, options);

    private static JsonObject Dpcm(ConversionResult result) => result.Report["dpcm"]!.AsObject();

    // Decodes the first 0xC2 DPCM sample (kick) from DemoSongs.DrumKit without touching library internals.
    private static byte[] DemoKickRom() => TestVgm.NesDmcBlocks(DemoSongs.DrumKit())[0].Payload;
}
