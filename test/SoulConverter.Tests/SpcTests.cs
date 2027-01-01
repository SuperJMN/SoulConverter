using System.Buffers.Binary;
using SoulConverter.Tests.Support;

namespace SoulConverter.Tests;

public sealed class SpcTests
{
    // One looping BRR square on voice 7. Only the CPU can start the note.
    // Pitch $0400 plays a 16-sample cycle at a quarter of 32 kHz.
    internal static byte[] Snapshot()
    {
        var data = new byte[0x10200];
        "SNES-SPC700 Sound File Data v0.30\x1a\x1a\x1a\x1e"u8.CopyTo(data);
        "001"u8.CopyTo(data.AsSpan(0xa9));
        data[0x26] = 2;
        byte[] code = [0x8f, 0x4c, 0xf2, 0x8f, 0x80, 0xf3, 0xff];
        code.CopyTo(data, 0x300);
        byte[] directory = [0, 4, 0, 4];
        directory.CopyTo(data, 0x400);
        byte[] sample = [0xc3, 0x77, 0x77, 0x77, 0x77, 0x99, 0x99, 0x99, 0x99];
        sample.CopyTo(data, 0x500);
        var dsp = data.AsSpan(0x10100);
        dsp[0x5d] = 3;
        dsp[0x0c] = dsp[0x1c] = dsp[0x70] = dsp[0x71] = dsp[0x77] = 127;
        dsp[0x73] = 4;
        return data;
    }

    // Two steady 500/250 Hz BRR test tones. The lower voice starts
    // after 250 ms, so per-frame normalization would pump the first one.
    private static byte[] TwoLevels(byte upper, byte lower)
    {
        var data = Snapshot();
        var dsp = data.AsSpan(0x10100);
        dsp[0x70] = dsp[0x71] = upper;
        dsp[0] = dsp[1] = lower;
        dsp[7] = 127;
        dsp[3] = 2;
        byte[] code = [
            0x8f, 200, 0xfa, 0x8f, 1, 0xf1,
            0xcd, 10, 0xe4, 0xfd, 0xf0, 0xfc, 0x1d, 0xd0, 0xf9,
            0x8f, 0x4c, 0xf2, 0x8f, 1, 0xf3, 0xff,
        ];
        code.CopyTo(data, 0x306);
        return data;
    }

    [Fact]
    public void Three_tones_and_noise_leave_room_for_their_combined_peak_on_psg()
    {
        var data = TwoLevels(26, 26);
        var dsp = data.AsSpan(0x10100);
        dsp[0x10] = dsp[0x11] = dsp[0x20] = dsp[0x21] = 26;
        dsp[0x17] = dsp[0x27] = 127;
        dsp[0x13] = 1;
        dsp[0x23] = 3;
        dsp[0x3d] = 4;
        dsp[0x6c] = 0x18;
        data[0x304] = 0x86;

        var result = VgmConverter.Convert(data, SoundChip.Sn76489);
        var frames = ScoreDecoder.Decode(result.Target, result.Vgm);

        Assert.Equal(frames[8][0], frames[25][0]);
        Assert.All(frames[25], voice => Assert.InRange(voice.Volume, 9, 10));
    }

    [Theory]
    [InlineData(SoundChip.Sn76489, VolumeMode.Envelope)]
    [InlineData(SoundChip.GameBoyDmg, VolumeMode.Envelope)]
    [InlineData(SoundChip.GameBoyDmg, VolumeMode.Retrigger)]
    public void Quiet_parts_share_one_gain_with_the_louder_entrance(SoundChip target, VolumeMode mode)
    {
        var result = VgmConverter.Convert(TwoLevels(13, 26), target, new ConversionOptions { VolumeMode = mode });
        var frames = ScoreDecoder.Decode(target, result.Vgm);

        Assert.False(frames[8][1].Playing);
        Assert.Equal(frames[8][0], frames[25][0]);
        Assert.InRange(frames[25][0].Volume, 7, 8);
        Assert.Equal(15, frames[25][1].Volume);
    }

    [Theory]
    [InlineData(SoundChip.Sn76489)]
    [InlineData(SoundChip.GameBoyDmg)]
    public void A_full_scale_entrance_leaves_the_quiet_part_alone(SoundChip target)
    {
        var result = VgmConverter.Convert(TwoLevels(13, 64), target);
        var frames = ScoreDecoder.Decode(target, result.Vgm);

        Assert.InRange(frames[8][0].Volume, 2.9, 3.1);
        Assert.Equal(frames[8][0], frames[25][0]);
        Assert.Equal(15, frames[25][1].Volume);
    }

    [Theory]
    [InlineData(SoundChip.Sn76489)]
    [InlineData(SoundChip.GameBoyDmg)]
    public void A_very_soft_duet_keeps_its_dynamics_below_full_scale(SoundChip target)
    {
        var result = VgmConverter.Convert(TwoLevels(5, 13), target);
        var frame = ScoreDecoder.Decode(target, result.Vgm)[25];

        Assert.InRange(frame[0].Volume, 2, 3);
        Assert.InRange(frame[1].Volume, 7, 8);
    }

    [Theory]
    [InlineData(SoundChip.Sn76489)]
    [InlineData(SoundChip.GameBoyDmg)]
    public void A_full_scale_noise_hit_also_limits_the_gain(SoundChip target)
    {
        var data = TwoLevels(13, 26);
        var dsp = data.AsSpan(0x10100);
        dsp[0x10] = dsp[0x11] = dsp[0x17] = 127;
        dsp[0x3d] = 2;
        dsp[0x6c] = 0x18;
        data[0x304] = 0x82;

        var result = VgmConverter.Convert(data, target);
        var frame = ScoreDecoder.Decode(target, result.Vgm)[25];

        Assert.Equal(15, frame[3].Volume);
        Assert.InRange(frame[0].Volume, 2.9, 3.1);
    }

    [Theory]
    [InlineData(SoundChip.Sn76489)]
    [InlineData(SoundChip.GameBoyDmg)]
    public void A_single_soft_tone_keeps_its_level(SoundChip target)
    {
        var data = Snapshot();
        data[0x10170] = data[0x10171] = 13;

        var result = VgmConverter.Convert(data, target);
        var frame = ScoreDecoder.Decode(target, result.Vgm)[25];

        Assert.InRange(frame[0].Volume, 2.9, 3.1);
    }

    [Theory]
    [InlineData(SoundChip.Sn76489)]
    [InlineData(SoundChip.Nes2A03)]
    [InlineData(SoundChip.GameBoyDmg)]
    [InlineData(SoundChip.MegaDriveYm2612)]
    public void A_voice_outside_the_target_slots_keeps_its_pitch(SoundChip target)
    {
        var input = Snapshot();
        var result = VgmConverter.Convert(input, target);
        var frames = ScoreDecoder.Decode(target, result.Vgm);

        Assert.Equal(SoundChip.SnesDsp, VgmConverter.DetectChip(input));
        Assert.Equal(SoundChip.SnesDsp, result.Source);
        Assert.Equal(target, VgmConverter.DetectChip(result.Vgm));
        Assert.False(result.IsSilent);
        Assert.Contains(frames[20], v => v.Playing && v.Hz is > 490 and < 510);
        Assert.Equal(44100, BinaryPrimitives.ReadInt32LittleEndian(result.Vgm.AsSpan(0x18)));
    }

    [Theory]
    [InlineData(SoundChip.Sn76489, 0)]
    [InlineData(SoundChip.Nes2A03, 0)]
    [InlineData(SoundChip.Nes2A03, 0x80)]
    public void A_driver_waiting_on_timer_zero_releases_the_key(SoundChip target, byte noiseMask)
    {
        var data = Snapshot();
        data[0x1013d] = noiseMask;
        data[0x1016c] = 0x18;
        byte[] code = [
            0x8f, 200, 0xfa, 0x8f, 1, 0xf1, // Timer 0 every 25 ms
            0xcd, 10, 0xe4, 0xfd, 0xf0, 0xfc, 0x1d, 0xd0, 0xf9,
            0x8f, 0x5c, 0xf2, 0x8f, 0x80, 0xf3, 0xff,
        ];
        code.CopyTo(data, 0x306);
        var result = VgmConverter.Convert(data, target);
        var frames = ScoreDecoder.Decode(result.Target, result.Vgm);

        Assert.Contains(frames[12], v => v.Playing);
        Assert.DoesNotContain(frames[17], v => v.Playing);
    }

    [Fact]
    public void A_short_unpitched_BRR_sample_uses_the_NES_DMC_instead_of_sustained_noise()
    {
        var data = Snapshot();
        WriteDrum(data);

        var result = VgmConverter.Convert(data, SoundChip.Nes2A03);
        var writes = TestVgm.Writes(result.Vgm);

        Assert.False(result.IsSilent);
        Assert.Single(VgmConverter.AnalyzeDpcm(result.Vgm));
        Assert.Contains(writes, w => w.Register == 0x15 && (w.Value & 16) != 0);
        Assert.DoesNotContain(writes, w => w.Register == 0x0f);
    }

    [Theory]
    [InlineData(SoundChip.Nes2A03)]
    [InlineData(SoundChip.GameBoyDmg)]
    [InlineData(SoundChip.Sn76489)]
    public void An_accompaniment_attack_does_not_displace_the_held_lead_or_bass(SoundChip target)
    {
        var data = Snapshot();
        var dsp = data.AsSpan(0x10100);
        // Keep the 500 Hz lead on voice 7. Two higher parts enter after 250 ms.
        dsp[0] = dsp[1] = dsp[0x10] = dsp[0x11] = dsp[0x20] = dsp[0x21] = 32;
        dsp[7] = dsp[0x17] = dsp[0x27] = 127;
        dsp[3] = 1;
        dsp[0x13] = 6;
        dsp[0x23] = 8;
        data[0x304] = 0x81;
        byte[] code = [
            0x8f, 200, 0xfa, 0x8f, 1, 0xf1,
            0xcd, 10, 0xe4, 0xfd, 0xf0, 0xfc, 0x1d, 0xd0, 0xf9,
            0x8f, 0x4c, 0xf2, 0x8f, 6, 0xf3, 0xff,
        ];
        code.CopyTo(data, 0x306);

        var result = VgmConverter.Convert(data, target);
        var frames = ScoreDecoder.Decode(target, result.Vgm);

        Assert.All(frames.Take(55), frame => Assert.True(frame[0].Playing && frame[0].Hz is > 490 and < 510));
        Assert.All(frames.Take(55), frame => Assert.True(frame[2].Playing && frame[2].Hz is > 120 and < 130));
        Assert.True(frames[20][1].Playing);
    }

    [Fact]
    public void Xid6_takes_precedence_over_the_rounded_ID666_play_time()
    {
        byte[] data = [.. Snapshot(), .. "xid6"u8.ToArray(), 16, 0, 0, 0,
            0x30, 4, 4, 0, 0x80, 0x3e, 0, 0,  // 0.25 s
            0x31, 4, 4, 0, 0, 0x7d, 0, 0];   // 0.50 s
        var result = VgmConverter.Convert(data, SoundChip.Sn76489);

        Assert.Equal(33075, BitConverter.ToInt32(result.Vgm, 0x18));
        Assert.Equal(22050, BitConverter.ToInt32(result.Vgm, 0x20));
    }

    [Fact]
    public void Unpitched_hits_stay_on_fm_when_converting_for_mega_drive()
    {
        var data = Snapshot();
        data[0x1013d] = 0x80;
        data[0x1016c] = 0x18;

        var result = VgmConverter.Convert(data, SoundChip.MegaDriveYm2612);

        Assert.False(result.IsSilent);
        Assert.Contains("0x52", result.Report["output"]!["commands"]!.ToString());
        Assert.DoesNotContain("0x50", result.Report["output"]!["commands"]!.ToString());
    }

    [Fact]
    public void Analysis_labels_its_synthesized_reference()
    {
        var result = VgmConverter.Convert(Snapshot(), SoundChip.Nes2A03, new ConversionOptions { Analyze = true });

        Assert.Contains("synthesis", result.Summary);
        Assert.Contains(result.SourceAudio!, sample => sample != 0);
        Assert.Contains(result.TargetAudio!, sample => sample != 0);
    }

    [Fact]
    public void Incomplete_snapshots_and_tags_are_rejected()
    {
        Assert.Throws<VgmFormatException>(() => VgmConverter.Convert(Snapshot()[..512], SoundChip.GameBoyDmg));
        byte[] data = [.. Snapshot(), .. "xid6"u8.ToArray(), 32, 0, 0, 0];
        Assert.Throws<VgmFormatException>(() => VgmConverter.Convert(data, SoundChip.GameBoyDmg));
    }

    [Fact]
    public void The_fixed_triangle_and_sample_channel_do_not_drown_out_a_quiet_SPC_lead()
    {
        var data = Snapshot();
        WriteDrum(data);
        // Three low-volume sustained voices share a separate looping sample.
        data.AsSpan(0x404, 4).Fill(0);
        data[0x405] = data[0x407] = 8;
        new byte[] { 0xc3, 0x77, 0x77, 0x77, 0x77, 0x99, 0x99, 0x99, 0x99 }.CopyTo(data, 0x900);
        var dsp = data.AsSpan(0x10100);
        for (var i = 0; i < 3; i++)
        {
            var offset = i * 16;
            dsp[offset] = dsp[offset + 1] = 16;
            dsp[offset + 3] = (byte)(4 >> i);
            dsp[offset + 4] = 1;
            dsp[offset + 7] = 127;
        }
        data[0x304] = 0x87;

        var result = VgmConverter.Convert(data, SoundChip.Nes2A03);
        var frame = ScoreDecoder.Decode(result.Target, result.Vgm)[10];

        Assert.Single(VgmConverter.AnalyzeDpcm(result.Vgm));
        Assert.True(frame[2].Playing);
        Assert.True(frame[0].Playing);
        Assert.InRange(frame[0].Volume, 8, 15);
    }

    [Fact]
    public void Mega_Drive_plays_the_BRR_waveform_on_the_DAC()
    {
        var data = Snapshot();
        WriteDrum(data);
        var result = VgmConverter.Convert(data, SoundChip.MegaDriveYm2612);
        var bank = TestVgm.PcmBank(result.Vgm);
        var writes = TestVgm.AllWrites(result.Vgm);

        // The first 50 ms span three frames at 60 Hz. No fractional
        // VGM waits are available, so check the actual time of every byte.
        var times = writes.Where(w => w.Command is >= 0x80 and <= 0x8F && w.Sample < 2205)
            .Select(w => w.Sample);
        Assert.Equal(Enumerable.Range(0, 800).Select(i => i * 44100 / 16000), times);
        Assert.Contains(bank, b => b < 128);
        Assert.Contains(bank, b => b > 128);
        Assert.Contains(writes, w => w.Register == 0x2b && w.Value == 0x80);
        Assert.DoesNotContain(writes, w => w.Register == 0x28 && w.Value == 0xf6);
        Assert.Equal(1, result.Report["dac"]!["hits"]!.GetValue<int>());
    }

    [Fact]
    public void Mega_Drive_gives_a_short_BRR_hit_a_decaying_FM_voice_alongside_the_lead()
    {
        var data = Snapshot();
        WriteDrum(data);
        // Keep a sustained 500 Hz voice alongside the drum on voice 7.
        data[0x405] = data[0x407] = 8;
        new byte[] { 0xc3, 0x77, 0x77, 0x77, 0x77, 0x99, 0x99, 0x99, 0x99 }.CopyTo(data, 0x900);
        var dsp = data.AsSpan(0x10100);
        dsp[0] = dsp[1] = dsp[7] = 127;
        dsp[3] = 4;
        dsp[4] = 1;
        data[0x304] = 0x81;

        var result = VgmConverter.Convert(data, SoundChip.MegaDriveYm2612, new ConversionOptions { SpcUseDac = false });
        var frames = ScoreDecoder.Decode(result.Target, result.Vgm);
        var writes = TestVgm.AllWrites(result.Vgm);

        Assert.Equal(1, result.Report["output"]!["fm_percussion"]!["snare"]!.GetValue<int>());
        // The snare uses two independent carriers. The noisy attack
        // decays faster than the drum body, and both are muted on release.
        Assert.Contains(writes, w => w.Register == 0xb1 && (w.Value & 7) == 4);
        var attackDecay = writes.First(w => w.Register == 0x69).Value;
        var bodyDecay = writes.First(w => w.Register == 0x6d).Value;
        Assert.True(attackDecay > bodyDecay && bodyDecay > 0);
        Assert.Contains(writes, w => w.Register == 0x49 && w.Value < 127);
        Assert.Equal(127, writes.Last(w => w.Register == 0x49).Value);
        Assert.Equal(127, writes.Last(w => w.Register == 0x4d).Value);
        Assert.DoesNotContain(writes, w => w.Command is not (0x52 or 0x53));
        Assert.Equal(2, frames[0].Count(v => v.Playing));
        Assert.InRange(Assert.Single(frames[15], v => v.Playing).Hz, 490, 510);
    }

    [Fact]
    public void Mega_Drive_uses_distinct_four_operator_sounds_for_bass_and_lead()
    {
        var data = Snapshot();
        var dsp = data.AsSpan(0x10100);
        dsp[0] = dsp[1] = dsp[7] = 127;
        dsp[3] = 1;
        data[0x304] = 0x81;

        var result = VgmConverter.Convert(data, SoundChip.MegaDriveYm2612);
        var writes = TestVgm.AllWrites(result.Vgm);

        Assert.Equal(2, writes.Count(w => w.Register == 0x28 && (w.Value & 0xf0) == 0xf0));
        Assert.NotEqual(writes.First(w => w.Register == 0x38).Value, writes.First(w => w.Register == 0x39).Value);
        Assert.Empty(result.Report["output"]!["fm_percussion"]!.AsObject());
    }

    [Fact]
    public void Loud_SPC_chords_leave_headroom_on_Mega_Drive()
    {
        var data = Snapshot();
        var dsp = data.AsSpan(0x10100);
        for (var voice = 0; voice < 6; voice++)
        {
            dsp[voice * 16] = dsp[voice * 16 + 1] = dsp[voice * 16 + 7] = 127;
            dsp[voice * 16 + 3] = (byte)(voice + 1);
        }
        data[0x304] = 0x3f;

        var result = VgmConverter.Convert(data, SoundChip.MegaDriveYm2612);
        var chord = ScoreDecoder.Decode(result.Target, result.Vgm)[10];

        Assert.All(chord.Take(3), voice => Assert.True(voice.Playing && voice.Volume < 10));
    }

    private static void WriteDrum(byte[] data)
    {
        // Forty blocks of deterministic aperiodic BRR, with no loop.
        var random = new Random(7);
        for (var block = 0; block < 40; block++)
        {
            var start = 0x500 + block * 9;
            data[start] = 0xc0;
            random.NextBytes(data.AsSpan(start + 1, 8));
        }
        data[0x500 + 39 * 9] |= 1;
    }
}
