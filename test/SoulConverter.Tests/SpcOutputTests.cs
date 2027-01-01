using SoulConverter.Tests.Support;

namespace SoulConverter.Tests;

public sealed class SpcOutputTests
{
    [Theory]
    [InlineData(SoundChip.Nes2A03)]
    [InlineData(SoundChip.GameBoyDmg)]
    [InlineData(SoundChip.Sn76489)]
    [InlineData(SoundChip.MegaDriveYm2612)]
    public void Each_source_produces_an_audible_standalone_snapshot(SoundChip chip)
    {
        var source = ScoreEncoder.Encode(chip, Score.Tune);
        var result = VgmConverter.Convert(source, SoundChip.SnesDsp, new ConversionOptions { Analyze = true });
        var player = new SpcProbe(result.OutputBytes);
        player.PlayTo(0.1);

        Assert.Equal(SoundChip.SnesDsp, VgmConverter.DetectChip(result.OutputBytes));
        Assert.False(result.IsSilent);
        Assert.Contains(player.Writes, w => w.Address == 0x4c && w.Value != 0);
        Assert.Contains(result.TargetAudio!, v => Math.Abs(v) > 0.01);
        Assert.Equal(result.OutputBytes, VgmConverter.Convert(result.OutputBytes, SoundChip.SnesDsp).OutputBytes);
        Assert.False(VgmConverter.Convert(result.OutputBytes, chip).IsSilent);
    }

    [Fact]
    public void The_player_restores_pitch_stereo_and_volume_at_the_loop_without_repeating_the_intro()
    {
        var source = TestVgm.DmgLooping(1,
            [(0xff25, 0x10), (0xff11, 0x80), (0xff12, 0xf0), (0xff13, 0), (0xff14, 0x87)],
            [(0xff25, 1), (0xff12, 0x50), (0xff14, 0x87)], [], [(0xff25, 0)], [], []);
        var player = new SpcProbe(VgmConverter.Convert(source, SoundChip.SnesDsp).OutputBytes);
        player.PlayTo(0.01);
        var full = player[0];
        var sample = player.Sample(0);
        Assert.Equal(0, sample.Loop);
        Assert.Equal(16, sample.Wave.Count(v => v > 0));
        Assert.InRange(player.Rate(0) / sample.Wave.Length, 511.8, 512.2);
        Assert.True(full > 0);
        Assert.Equal(0, player[1]);

        player.PlayTo(0.06);
        Assert.Equal(1, player[0x5c] & 1);
        player.PlayTo(0.11);
        Assert.Equal(0, player[0]);
        Assert.InRange(player[1], full / 3 - 1, full / 3 + 1);
        Assert.Equal(0, player[0x5c] & 1);
        var starts = player.Writes.Where(w => w.Address == 0x4c).Select(w => w.Seconds);
        Assert.Collection(starts, t => Assert.InRange(t, 0, 0.001), t => Assert.InRange(t, 0.016, 0.018),
            t => Assert.InRange(t, 0.1, 0.101));
    }

    [Fact]
    public void Game_Boy_wave_RAM_keeps_the_order_and_values_of_all_nibbles()
    {
        var wave = Enumerable.Range(0, 16).Select(i => (0xff30 + i, 16 * i + 15 - i));
        var input = TestVgm.Dmg([.. wave, (0xff1a, 128), (0xff1c, 32), (0xff1d, 0), (0xff1e, 0x87)], []);
        var player = new SpcProbe(VgmConverter.Convert(input, SoundChip.SnesDsp).OutputBytes);
        player.PlayTo(0.01);

        var expected = Enumerable.Range(0, 16).SelectMany(i => new[] { (i - 8) / 8.0, (7 - i) / 8.0 });
        Assert.Equal(expected, player.Sample(0).Wave);
    }

    [Fact]
    public void Dpcm_is_preserved_in_BRR_alongside_pulse_and_hardware_noise()
    {
        var tom = TestVgm.SyntheticNesDmcTom();
        var plain = TestVgm.Nes([(0x4015, 15), (0x4000, 0xbf), (0x4002, 0xfd), (0x4003, 0xf8),
            (0x400c, 0x3f), (0x400e, 8), (0x400f, 0xf8), (0x4010, 15), (0x4012, 0), (0x4013, 20), (0x4015, 31)], [], [], [], []);
        byte[] source = [.. plain[..256], 0x67, 0x66, 0xc2, .. BitConverter.GetBytes(tom.Length + 2), 0, 0xc0, .. tom, .. plain[256..]];
        var player = new SpcProbe(VgmConverter.Convert(source, SoundChip.SnesDsp).OutputBytes);
        player.PlayTo(0.01);

        Assert.Equal(0xc1, player[0x4c]);
        Assert.Equal(0x40, player[0x3d]);
        Assert.InRange(player[0x6c] & 31, 1, 31);
        Assert.InRange(player.Rate(7), 33140, 33149);
        var hit = player.Sample(7);
        Assert.Null(hit.Loop);
        Assert.InRange(Error(TestVgm.DecodeNesDmc(tom), hit.Wave), 0, 0.04);
    }

    [Fact]
    public void Sampled_bass_changes_pitch_without_duplicating_the_BRR_sample()
    {
        var tom = TestVgm.SyntheticNesDmcTom();
        var plain = TestVgm.Nes([(0x4010, 15), (0x4012, 0), (0x4013, 20), (0x4015, 16)],
            [(0x4015, 0), (0x4010, 14), (0x4015, 16)], []);
        byte[] source = [.. plain[..256], 0x67, 0x66, 0xc2, .. BitConverter.GetBytes(tom.Length + 2), 0, 0xc0, .. tom, .. plain[256..]];
        var player = new SpcProbe(VgmConverter.Convert(source, SoundChip.SnesDsp).OutputBytes);
        player.PlayTo(0.01);
        var first = player[0x74];
        Assert.InRange(player.Rate(7), 33140, 33149);

        player.PlayTo(0.03);

        Assert.Equal(first, player[0x74]);
        Assert.InRange(player.Rate(7), 24853, 24863);
        Assert.Equal(2, player.Writes.Count(w => w.Address == 0x4c && w.Value == 128));
    }

    [Fact]
    public void An_explicit_xid6_end_keeps_repeated_effects_finite_on_round_trip()
    {
        int[][] burst = [[0x8e, 15, 0x90], .. Enumerable.Repeat(Array.Empty<int>(), 14),
            [0x9f], .. Enumerable.Repeat(Array.Empty<int>(), 14)];
        var source = TestVgm.Sn([.. burst, .. burst, .. burst]);
        var snapshot = VgmConverter.Convert(source, SoundChip.SnesDsp);

        var restored = VgmConverter.Convert(snapshot.OutputBytes, SoundChip.Sn76489);

        Assert.Null(TestVgm.LoopSample(restored.OutputBytes));
        Assert.Equal(TestVgm.TotalSamples(source), TestVgm.TotalSamples(restored.OutputBytes));
    }

    [Fact]
    public void A_left_only_DAC_hit_stays_on_the_left_in_the_SPC()
    {
        var kick = TestVgm.SyntheticKickPcm(8820, 600);
        List<byte> commands = [.. TestVgm.Ym(0, 0x2b, 128), .. TestVgm.Ym(1, 0xb6, 0x80)];
        TestVgm.AppendMdDacPlay(commands, 0, kick.Length, 5);
        var source = TestVgm.MdLooping(null, true, kick, commands.ToArray(), []);
        var player = new SpcProbe(VgmConverter.Convert(source, SoundChip.SnesDsp).OutputBytes);

        player.PlayTo(0.01);

        Assert.True(player[0x70] > 0);
        Assert.Equal(0, player[0x71]);
    }

    [Fact]
    public void Mega_Drive_DAC_keeps_its_sample_rate_and_waveform()
    {
        var kick = TestVgm.SyntheticKickPcm(8820, 600);
        var commands = new List<byte>(TestVgm.Ym(0, 0x2b, 128));
        TestVgm.AppendMdDacPlay(commands, 0, kick.Length, 5);
        var source = TestVgm.MdLooping(null, true, kick, commands.ToArray(), []);
        var player = new SpcProbe(VgmConverter.Convert(source, SoundChip.SnesDsp).OutputBytes);
        player.PlayTo(0.01);

        Assert.Equal(128, player[0x4c]);
        Assert.InRange(player.Rate(7), 8815, 8825);
        Assert.InRange(Error(kick.Select(v => (v - 128) / 128.0), player.Sample(7).Wave), 0, 0.06);
    }

    [Fact]
    public void An_oversized_DAC_stream_is_resampled_to_fit_and_still_plays_to_the_end()
    {
        var stream = TestVgm.SyntheticSnarePcm(42, 130000, 90000);
        var commands = new List<byte>(TestVgm.Ym(0, 0x2b, 128));
        TestVgm.AppendMdDacPlay(commands, 0, stream.Length, 2);
        var input = TestVgm.MdLooping(null, true, stream, commands.ToArray(), []);

        var result = VgmConverter.Convert(input, SoundChip.SnesDsp);
        var player = new SpcProbe(result.OutputBytes);
        player.PlayTo(0.01);

        Assert.Contains(result.Warnings, w => w.Code == WarningCodes.SpcCapacity);
        Assert.InRange(result.Report["output"]!["duration_seconds"]!.GetValue<double>(), 5.9, 6);
        Assert.InRange(player.Sample(7).Wave.Length / player.Rate(7), 5.89, 5.91);
        player.PlayTo(6);
        Assert.Equal(255, player[0x5c]);
    }

    private static double Error(IEnumerable<double> source, double[] target) =>
        Math.Sqrt(source.Select((v, i) => Math.Pow(v - target[i], 2)).Average());

    [Fact]
    public void A_full_sequence_stops_on_a_complete_frame_and_warns()
    {
        var frames = Enumerable.Range(0, 18000).Select(i => new[] { 0x8e, 15, 0x90 + i % 2 }).ToArray();
        var result = VgmConverter.Convert(TestVgm.Sn(frames), SoundChip.SnesDsp);
        var player = new SpcProbe(result.OutputBytes);
        player.PlayTo(0.05);

        Assert.Contains(result.Warnings, w => w.Code == WarningCodes.SpcCapacity);
        Assert.InRange(result.Report["output"]!["duration_seconds"]!.GetValue<double>(), 1, 299);
        Assert.Equal(0, player.Sample(0).Loop);
    }
}
