using SoulConverter.Tests.Support;

namespace SoulConverter.Tests;

public sealed class SpcPlaybackTests
{
    private static double[] Render(byte[] source) => VgmConverter.Convert(source, SoundChip.Sn76489,
        new ConversionOptions { Analyze = true }).SourceAudio!;

    [Fact]
    public void Text_ID666_fades_the_audio_and_the_arrangement()
    {
        var input = SpcTests.Snapshot();
        "00500"u8.CopyTo(input.AsSpan(0xac));
        var result = VgmConverter.Convert(input, SoundChip.Sn76489, new ConversionOptions { Analyze = true });
        var samples = result.SourceAudio!;
        var frames = ScoreDecoder.Decode(result.Target, result.OutputBytes);

        Assert.Equal(66150, samples.Length);
        Assert.InRange(samples[^1000..].Max(Math.Abs) / samples[..1000].Max(Math.Abs), 0.04, 0.05);
        Assert.True(frames[85][0].Volume < frames[60][0].Volume);
    }

    [Fact]
    public void Binary_ID666_has_a_four_byte_fade_after_the_play_time()
    {
        var input = SpcTests.Snapshot();
        new byte[] { 1, 0, 0, 250, 0, 0, 0 }.CopyTo(input, 0xa9);

        var samples = Render(input);

        Assert.Equal(55125, samples.Length);
        Assert.InRange(samples[^1000..].Max(Math.Abs) / samples[..1000].Max(Math.Abs), 0.08, 0.10);
    }

    [Fact]
    public void A_repeating_driver_loops_but_a_held_tone_does_not()
    {
        var input = SpcTests.Snapshot();
        "003"u8.CopyTo(input.AsSpan(0xa9));
        // Retrigger the same sample every twenty 25 ms timer events.
        byte[] code = [0x8f, 200, 0xfa, 0x8f, 1, 0xf1,
            0x8f, 0x4c, 0xf2, 0x8f, 0x80, 0xf3,
            0xcd, 20, 0xe4, 0xfd, 0xf0, 0xfc, 0x1d, 0xd0, 0xf9, 0x2f, 0xef];
        code.CopyTo(input, 0x300);

        var loop = VgmConverter.Convert(input, SoundChip.Sn76489);
        var held = VgmConverter.Convert(SpcTests.Snapshot(), SoundChip.Sn76489);
        var timed = VgmConverter.Convert(input, SoundChip.Sn76489, new ConversionOptions { DurationSeconds = 2.5 });

        Assert.Equal(0, TestVgm.LoopSample(loop.OutputBytes));
        Assert.Equal(22050, TestVgm.TotalSamples(loop.OutputBytes));
        Assert.Null(TestVgm.LoopSample(held.OutputBytes));
        Assert.Null(TestVgm.LoopSample(timed.OutputBytes));
        Assert.Equal(110250, TestVgm.TotalSamples(timed.OutputBytes));
    }

    [Fact]
    public void Echo_is_a_delayed_copy_of_the_voice_even_with_the_dry_mix_muted()
    {
        var input = SpcTests.Snapshot();
        var dsp = input.AsSpan(0x10100);
        dsp[0x0c] = dsp[0x1c] = 0;
        dsp[0x4d] = 128;
        dsp[0x2c] = dsp[0x3c] = dsp[0x7f] = 127;
        dsp[0x6d] = 0x30;
        dsp[0x7d] = 2;

        var samples = Render(input);

        Assert.All(samples.Take(1400), v => Assert.Equal(0, v));
        Assert.Contains(samples[1420..1500], v => Math.Abs(v) > 0.5);
    }

    [Fact]
    public void A_muted_lower_voice_still_modulates_the_next_voices_pitch()
    {
        var input = SpcTests.Snapshot();
        input[0x304] = 0xc0;
        input[0x10167] = 127;
        input[0x10163] = 1;
        var plain = Render(input);
        input[0x1012d] = 128;

        var modulated = Render(input);

        Assert.True(plain.Zip(modulated, (a, b) => Math.Abs(a - b)).Average() > 0.2);
    }

    [Fact]
    public void The_reference_uses_the_BRR_loop_after_a_long_attack()
    {
        var input = SpcTests.Snapshot();
        // 600 blocks, beyond the original 8192-sample analysis window.
        for (var i = 0; i < 600; i++)
            input.AsSpan(0x500 + i * 9, 9).Fill(0);
        var tail = 0x500 + 600 * 9;
        new byte[] { 0xc3, 0x77, 0x77, 0x77, 0x77, 0x99, 0x99, 0x99, 0x99 }.CopyTo(input, tail);
        BitConverter.GetBytes((ushort)(tail - 256)).CopyTo(input, 0x402);
        input[0x10173] = 16;

        var samples = Render(input);
        var result = VgmConverter.Convert(input, SoundChip.Nes2A03);
        Assert.False(result.IsSilent);

        Assert.All(samples.Take(12000), v => Assert.Equal(0, v));
        Assert.Contains(samples[^2000..], v => Math.Abs(v) > 0.5);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    public void Harmonic_content_guides_the_NES_duty(int duty, int expected)
    {
        var source = TestVgm.Nes([(0x4015, 1), (0x4000, 0x3f | duty << 6), (0x4002, 253), (0x4003, 248)], [], []);
        var spc = VgmConverter.Convert(source, SoundChip.SnesDsp);

        var back = VgmConverter.Convert(spc.OutputBytes, SoundChip.Nes2A03);

        Assert.Contains(TestVgm.Writes(back.OutputBytes), w => w.Register == 0 && w.Value >> 6 == expected && (w.Value & 15) > 0);
    }
}
