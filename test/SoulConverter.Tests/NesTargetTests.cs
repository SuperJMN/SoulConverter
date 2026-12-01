using SoulConverter.Tests.Support;

namespace SoulConverter.Tests;

/// <summary>What a DMG or SN76489 log becomes on the NES 2A03.</summary>
public sealed class NesTargetTests
{
    private static readonly (int, int)[] PowerOn = [(0xFF26, 0x80), (0xFF24, 0x77), (0xFF25, 0xFF)];

    [Fact]
    public void The_channels_are_enabled_before_anything_else_is_written()
    {
        var result = ToNes(TestVgm.Dmg([.. PowerOn, (0xFF11, 0x80), (0xFF12, 0xF0), (0xFF13, 0xD6), (0xFF14, 0x86)], []));

        Assert.Equal(new Write(0, 0x15, 0x0F), TestVgm.Writes(result.Vgm)[0]);
        Assert.Equal(1789773u, TestVgm.Clock(result.Vgm, 0x84));
        Assert.Equal(0u, TestVgm.Clock(result.Vgm, 0x80));
    }

    [Fact]
    public void A_game_boy_length_counter_ends_the_note()
    {
        // Square 1 with a length of 16 steps of 1/256 s: 62.5 ms, under four frames.
        var result = ToNes(TestVgm.Dmg(
            [.. PowerOn, (0xFF11, 0x80 | (64 - 16)), (0xFF12, 0xF0), (0xFF13, 0xD6), (0xFF14, 0xC6)],
            [], [], [], [], [], [], []));

        var pulse = ScoreDecoder.Decode(SoundChip.Nes2A03, result.Vgm).Select(frame => frame[0].Playing).ToArray();
        Assert.True(pulse[1], "the note plays");
        Assert.False(pulse[5], "the length counter stopped it");
    }

    [Fact]
    public void A_game_boy_sweep_arrives_as_pitch_changes()
    {
        // Square 1 sweeping up: every 1/128 s the period grows by 1/128 of itself.
        var result = ToNes(TestVgm.Dmg(
            [.. PowerOn, (0xFF10, 0x17), (0xFF11, 0x80), (0xFF12, 0xF0), (0xFF13, 0x00), (0xFF14, 0x84)],
            [], [], [], [], [], [], []));

        var pitch = ScoreDecoder.Decode(SoundChip.Nes2A03, result.Vgm).Select(frame => frame[0].Hz).ToArray();
        Assert.True(pitch[6] > pitch[0] * 1.05, $"{pitch[0]:0.0} Hz then {pitch[6]:0.0} Hz");
    }

    [Fact]
    public void A_game_boy_envelope_arrives_as_volume_steps()
    {
        // Square 1 fading from 15 one step every 1/64 s: one step inside the first frame, and silent
        // after a quarter of a second.
        var frames = Enumerable.Repeat(Array.Empty<(int, int)>(), 20).ToArray();
        var result = ToNes(TestVgm.Dmg([[.. PowerOn, (0xFF11, 0x80), (0xFF12, 0xF1), (0xFF13, 0xD6), (0xFF14, 0x86)], .. frames]));

        var volumes = ScoreDecoder.Decode(SoundChip.Nes2A03, result.Vgm).Select(frame => frame[0].Volume).ToArray();
        Assert.Equal(14, volumes[0]);
        Assert.InRange(volumes[7], 6, 9);
        Assert.Equal(0, volumes[16]);
        Assert.Equal(volumes.OrderDescending(), volumes);
    }

    [Fact]
    public void A_wave_channel_that_rests_comes_back_on_the_same_note()
    {
        // The wave channel is turned down for half a second and up again, without a trigger: the
        // triangle's counters ran out meanwhile and have to be loaded again.
        var rest = Enumerable.Repeat(Array.Empty<(int, int)>(), 30).ToArray();
        var result = ToNes(TestVgm.Dmg(
        [
            [.. PowerOn, (0xFF1A, 0x80), (0xFF1C, 0x20), (0xFF1D, 0xD6), (0xFF1E, 0x86)],
            [], [],
            [(0xFF1C, 0x00)],
            .. rest,
            [(0xFF1C, 0x20)],
            [], [], [],
        ]));

        var triangle = ScoreDecoder.Decode(SoundChip.Nes2A03, result.Vgm).Select(frame => frame[2].Playing).ToArray();
        Assert.True(triangle[1], "the first note plays");
        Assert.False(triangle[20], "the rest is silent");
        Assert.True(triangle[36], "the note comes back");
    }

    [Fact]
    public void A_low_square_note_is_not_muted_by_the_sweep_unit()
    {
        // Square 1 at 70 Hz: a 2A03 timer above $400, which the sweep unit silences unless it negates.
        var period = (int)Math.Round(2048 - (131072 / 70.0));
        var result = ToNes(TestVgm.Dmg(
            [.. PowerOn, (0xFF11, 0x80), (0xFF12, 0xF0), (0xFF13, period & 0xFF), (0xFF14, 0x80 | (period >> 8))],
            [], []));

        var pulse = ScoreDecoder.Decode(SoundChip.Nes2A03, result.Vgm)[1][0];
        Assert.True(pulse.Playing);
        Assert.InRange(pulse.Hz, 69.0, 71.0);
    }

    [Fact]
    public void A_voice_the_source_never_addressed_is_not_written()
    {
        var result = ToNes(TestVgm.Dmg([(0xFF26, 0x80), (0xFF16, 0x80), (0xFF17, 0xF0), (0xFF18, 0xD6), (0xFF19, 0x86)], []));

        Assert.Equal([0x04, 0x05, 0x06, 0x07, 0x15], TestVgm.Writes(result.Vgm).Select(write => write.Register).Distinct().Order());
    }

    [Fact]
    public void Turning_the_game_boy_apu_off_turns_the_nes_channels_off()
    {
        var result = ToNes(TestVgm.Dmg(
            [.. PowerOn, (0xFF11, 0x80), (0xFF12, 0xF0), (0xFF13, 0xD6), (0xFF14, 0x86)],
            [],
            [(0xFF26, 0x00)],
            []));

        Assert.Equal(new Write(2 * TestVgm.FrameSamples, 0x15, 0x00), TestVgm.Writes(result.Vgm)[^1]);
    }

    [Fact]
    public void A_write_keeps_its_own_sample_position()
    {
        // A note 300 samples into the log, which no 60 Hz grid has a line for.
        byte[] commands = [0xB3, 0x16, 0x80, 0x61, 0x2C, 0x01, 0xB3, 0x02, 0xF0, 0xB3, 0x04, 0x87, 0x62, 0x66];
        var source = TestVgm.Raw(0x80, commands);

        var result = ToNes(source);

        Assert.Contains(new Write(300, 0x00, 0x3F), TestVgm.Writes(result.Vgm));
    }

    [Fact]
    public void The_loop_point_keeps_its_sample()
    {
        var result = ToNes(TestVgm.DmgLooping(
            2,
            [.. PowerOn, (0xFF11, 0x80), (0xFF12, 0xF0), (0xFF13, 0xD6), (0xFF14, 0x86)],
            [], [], [], []));

        Assert.Equal(2 * TestVgm.FrameSamples, TestVgm.LoopSample(result.Vgm));
        Assert.Equal(5 * TestVgm.FrameSamples, TestVgm.TotalSamples(result.Vgm));
    }

    [Fact]
    public void The_wave_table_is_reported_as_lost()
    {
        var result = ToNes(TestVgm.Dmg([.. PowerOn, (0xFF1A, 0x80), (0xFF1C, 0x20), (0xFF1D, 0xD6), (0xFF1E, 0x86)], []));

        Assert.Contains(result.Warnings, warning => warning.Code == WarningCodes.Timbre);
    }

    [Fact]
    public void Periodic_psg_noise_becomes_short_mode_noise_and_is_reported()
    {
        // Noise control %011: periodic, rate 3 is not used here; rate 0, attenuation 0.
        var result = ToNes(TestVgm.Sn([0xE0, 0xF0], []));

        var mode = TestVgm.Writes(result.Vgm).Single(write => write.Register == 0x0E).Value & 0x80;
        Assert.Equal(0x80, mode);
        Assert.Contains(result.Warnings, warning => warning.Code == WarningCodes.PeriodicNoise);
    }

    [Fact]
    public void A_psg_noise_clocked_by_the_third_tone_follows_its_pitch()
    {
        // Tone 2 at period $100 (437 Hz), silent, clocking white noise (control %111).
        var result = ToNes(TestVgm.Sn([0xC0, 0x10, 0xE7, 0xF0], []));

        var noise = ScoreDecoder.Decode(SoundChip.Nes2A03, result.Vgm)[0][3];
        Assert.True(noise.Playing);
        Assert.InRange(noise.Hz, 437.0 / 2, 437.0 * 2);
    }

    [Fact]
    public void A_game_gear_channel_routed_to_one_side_plays_and_the_panning_is_reported()
    {
        // Command 0x4F is the Game Gear stereo byte: tone 0 to the right speaker only.
        byte[] commands = [0x4F, 0x01, 0x50, 0x8E, 0x50, 0x0F, 0x50, 0x90, 0x62, 0x62, 0x66];
        var result = ToNes(TestVgm.Raw(0x0C, commands));

        Assert.True(ScoreDecoder.Decode(SoundChip.Nes2A03, result.Vgm)[0][0].Playing);
        Assert.Contains(result.Warnings, warning => warning.Code == WarningCodes.Stereo);
    }

    [Fact]
    public void Psg_assigns_the_bass_tone_to_the_nes_triangle_and_keeps_a_quiet_third_tone_on_a_pulse()
    {
        // Tone 0: 440 Hz melody (att 3); tone 1: 165 Hz loud bass (att 2); tone 2: 880 Hz quiet harmony fading from att 6 to 10.
        var p0 = Psg.Period(440.0);
        var p1 = Psg.Period(165.0);
        var p2 = Psg.Period(880.0);
        var result = VgmConverter.Convert(
            TestVgm.Sn(
                [
                    0x80 | (p0 & 0x0F), p0 >> 4, 0x93,
                    0xA0 | (p1 & 0x0F), p1 >> 4, 0xB2,
                    0xC0 | (p2 & 0x0F), p2 >> 4, 0xD6,
                ],
                [],
                [0xDA],
                []),
            SoundChip.Nes2A03,
            new ConversionOptions { Analyze = true });

        var frames = ScoreDecoder.Decode(SoundChip.Nes2A03, result.Vgm);
        Assert.InRange(frames[0][0].Hz, 435.0, 445.0);
        Assert.InRange(frames[0][1].Hz, 870.0, 890.0);
        Assert.InRange(frames[0][2].Hz, 160.0, 170.0);
        Assert.True(frames[0][1].Volume > frames[2][1].Volume, $"tone 2 fade preserved on pulse 2: {frames[0][1].Volume} -> {frames[2][1].Volume}");
        Assert.Equal("tone 1 -> NES triangle; its waveform and volume are approximated", result.Report["mapping"]!["wave"]!.GetValue<string>());
        Assert.Equal("tone 2 -> NES pulse 2", result.Report["mapping"]!["pulse2"]!.GetValue<string>());
        Assert.Equal(1.0, result.Report["metrics"]!["channels"]!["pulse2"]!["activity_agreement"]!.GetValue<double>());
    }

    [Fact]
    public void Psg_with_headroom_scales_pulse_and_noise_volumes_to_match_the_fixed_triangle()
    {
        // All channels sit well below full scale (att >= 3), while tone 1 (bass) takes the fixed-level triangle.
        var p0 = Psg.Period(440.0);
        var p1 = Psg.Period(165.0);
        var p2 = Psg.Period(880.0);
        var result = ToNes(TestVgm.Sn(
            [
                0x80 | (p0 & 0x0F), p0 >> 4, 0x94,
                0xA0 | (p1 & 0x0F), p1 >> 4, 0xB3,
                0xC0 | (p2 & 0x0F), p2 >> 4, 0xD8,
                0xE5, 0xF4,
            ],
            []));

        var frame = ScoreDecoder.Decode(SoundChip.Nes2A03, result.Vgm)[0];
        Assert.True(frame[0].Volume > 6, $"pulse 1 lifted from unscaled 6 to {frame[0].Volume}");
        Assert.True(frame[1].Volume > 2, $"pulse 2 lifted from unscaled 2 to {frame[1].Volume}");
        Assert.True(frame[3].Volume > 6, $"noise lifted from unscaled 6 to {frame[3].Volume}");
        Assert.True(frame[0].Volume > frame[1].Volume, $"relative balance preserved: pulse 1 ({frame[0].Volume}) > pulse 2 ({frame[1].Volume})");
    }

    [Fact]
    public void Psg_using_only_two_tones_keeps_both_on_pulses_and_leaves_the_triangle_unused()
    {
        var p0 = Psg.Period(440.0);
        var p2 = Psg.Period(880.0);
        var result = ToNes(TestVgm.Sn(
            [
                0x80 | (p0 & 0x0F), p0 >> 4, 0x94,
                0xC0 | (p2 & 0x0F), p2 >> 4, 0xD8,
            ],
            []));

        var frame = ScoreDecoder.Decode(SoundChip.Nes2A03, result.Vgm)[0];
        Assert.InRange(frame[0].Hz, 435.0, 445.0);
        Assert.InRange(frame[1].Hz, 870.0, 890.0);
        Assert.False(frame[2].Playing, "the triangle stays silent when two pulses are enough");
        Assert.Equal(6, frame[0].Volume);
        Assert.Equal(2, frame[1].Volume);
        Assert.DoesNotContain(result.Warnings, warning => warning.Code == WarningCodes.Timbre);
    }

    [Fact]
    public void Psg_with_only_tone_2_or_tones_1_and_2_still_avoids_the_triangle()
    {
        var p1 = Psg.Period(330.0);
        var p2 = Psg.Period(660.0);

        var solo = ToNes(TestVgm.Sn([0xC0 | (p2 & 0x0F), p2 >> 4, 0xD4], []));
        var soloFrame = ScoreDecoder.Decode(SoundChip.Nes2A03, solo.Vgm)[0];
        Assert.InRange(soloFrame[0].Hz, 650.0, 670.0);
        Assert.False(soloFrame[2].Playing);
        Assert.DoesNotContain(solo.Warnings, warning => warning.Code == WarningCodes.Timbre);

        var pair = ToNes(TestVgm.Sn([0xA0 | (p1 & 0x0F), p1 >> 4, 0xB4, 0xC0 | (p2 & 0x0F), p2 >> 4, 0xD6], []));
        var pairFrame = ScoreDecoder.Decode(SoundChip.Nes2A03, pair.Vgm)[0];
        Assert.InRange(pairFrame[0].Hz, 325.0, 335.0);
        Assert.InRange(pairFrame[1].Hz, 650.0, 670.0);
        Assert.False(pairFrame[2].Playing);
        Assert.DoesNotContain(pair.Warnings, warning => warning.Code == WarningCodes.Timbre);
    }

    [Fact]
    public void Psg_with_three_identical_tones_keeps_the_positional_assignment()
    {
        var period = Psg.Period(440.0);
        var result = ToNes(TestVgm.Sn(
            [
                0x80 | (period & 0x0F), period >> 4, 0x90,
                0xA0 | (period & 0x0F), period >> 4, 0xB0,
                0xC0 | (period & 0x0F), period >> 4, 0xD0,
            ],
            []));

        Assert.Equal("tone 0 -> NES pulse 1", result.Report["mapping"]!["pulse1"]!.GetValue<string>());
        Assert.Equal("tone 1 -> NES pulse 2", result.Report["mapping"]!["pulse2"]!.GetValue<string>());
        Assert.Equal("tone 2 -> NES triangle; its waveform and volume are approximated", result.Report["mapping"]!["wave"]!.GetValue<string>());
    }

    [Fact]
    public void Psg_gain_does_not_boost_when_a_pulse_voice_is_already_at_full_scale()
    {
        // Tone 0 at full scale (440 Hz, att 0), tone 2 quiet (880 Hz, att 8), tone 1 bass (130 Hz, att 2 -> triangle).
        // Even though tone 1 sits below full scale, the 95th-percentile cap stops tone 0 from clipping,
        // so pulse volumes stay unboosted.
        var p0 = Psg.Period(440.0);
        var p1 = Psg.Period(130.0);
        var p2 = Psg.Period(880.0);
        var result = ToNes(TestVgm.Sn(
            [
                0x80 | (p0 & 0x0F), p0 >> 4, 0x90,
                0xA0 | (p1 & 0x0F), p1 >> 4, 0xB2,
                0xC0 | (p2 & 0x0F), p2 >> 4, 0xD8,
            ],
            []));

        var frame = ScoreDecoder.Decode(SoundChip.Nes2A03, result.Vgm)[0];
        Assert.Equal(15, frame[0].Volume);
        Assert.Equal(2, frame[1].Volume);
    }

    [Fact]
    public void Mega_drive_with_headroom_scales_pulse_and_noise_volumes_to_match_the_fixed_triangle()
    {
        // Three FM voices at moderate TL (well below full scale) + PSG noise at att 4.
        // PolyphonyReducer maps highest pitch (880 Hz, TL=16 -> ~0.25) -> pulse 1,
        // middle pitch (440 Hz, TL=24 -> ~0.125) -> pulse 2, bass (130 Hz, TL=16 -> ~0.25) -> triangle.
        var init = new List<byte>();
        init.AddRange(SetupFmTone(0, 880.0, tl: 16));
        init.AddRange(SetupFmTone(1, 440.0, tl: 24));
        init.AddRange(SetupFmTone(2, 130.81, tl: 16));
        init.AddRange(TestVgm.PsgWrite(0xE5));
        init.AddRange(TestVgm.PsgWrite(0xF4));

        var result = ToNes(TestVgm.Md(init.ToArray(), [], [], []));

        var frame = ScoreDecoder.Decode(SoundChip.Nes2A03, result.Vgm)[1];
        Assert.True(frame[2].Playing, "bass plays on the 2A03 triangle");
        Assert.True(frame[0].Volume > 4, $"pulse 1 lifted from unscaled ~4 to {frame[0].Volume}");
        Assert.True(frame[1].Volume > 2, $"pulse 2 lifted from unscaled ~2 to {frame[1].Volume}");
        Assert.True(frame[3].Volume > 6, $"noise lifted from unscaled 6 to {frame[3].Volume}");
        Assert.True(frame[0].Volume > frame[1].Volume, $"relative balance preserved: pulse 1 ({frame[0].Volume}) > pulse 2 ({frame[1].Volume})");
    }

    private static byte[] SetupFmTone(int channel, double hz, int tl)
    {
        var block = 0;
        var fnum = 1;
        for (var b = 0; b <= 7; b++)
        {
            var candidate = Math.Round(hz * 144.0 * (1 << (21 - b)) / TestVgm.Ym2612Clock);
            if (candidate <= 2047)
            {
                block = b;
                fnum = (int)Math.Max(1, candidate);
                break;
            }
        }

        int[] opOffsets = [0x00, 0x08, 0x04, 0x0C];
        var bytes = new List<byte>();
        bytes.AddRange(TestVgm.Ym(0, 0xB0 + channel, 0x00));
        bytes.AddRange(TestVgm.Ym(0, 0xB4 + channel, 0xC0));
        for (var op = 0; op < 4; op++)
        {
            var regOff = opOffsets[op] + channel;
            bytes.AddRange(TestVgm.Ym(0, 0x30 + regOff, 0x01));
            bytes.AddRange(TestVgm.Ym(0, 0x40 + regOff, op == 3 ? tl : 127));
            bytes.AddRange(TestVgm.Ym(0, 0x50 + regOff, 0x1F));
            bytes.AddRange(TestVgm.Ym(0, 0x60 + regOff, 0x00));
            bytes.AddRange(TestVgm.Ym(0, 0x70 + regOff, 0x00));
            bytes.AddRange(TestVgm.Ym(0, 0x80 + regOff, 0x0F));
        }

        bytes.AddRange(TestVgm.Ym(0, 0xA4 + channel, (block << 3) | (fnum >> 8)));
        bytes.AddRange(TestVgm.Ym(0, 0xA0 + channel, fnum & 0xFF));
        bytes.AddRange(TestVgm.Ym(0, 0x28, 0x80 | channel));
        return [.. bytes];
    }

    private static ConversionResult ToNes(byte[] source) => VgmConverter.Convert(source, SoundChip.Nes2A03);
}
