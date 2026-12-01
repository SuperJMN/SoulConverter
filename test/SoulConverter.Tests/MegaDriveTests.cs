using System.Text.Json.Nodes;
using SoulConverter.Tests.Support;

namespace SoulConverter.Tests;

/// <summary>
/// Sega Mega Drive (YM2612 + SN76489) as both source and target: FM algorithms, pitch math,
/// ADSR envelopes, stereo panning, brightness-to-duty mapping, CH3 special mode, dual-chip FM+PSG,
/// CH6 DAC playback and NES DPCM-to-DAC transcoding, polyphony reduction, and loop preservation.
/// </summary>
public sealed class MegaDriveTests
{
    private static readonly int[] CarrierMasks = [0x08, 0x08, 0x08, 0x08, 0x0A, 0x0E, 0x0E, 0x0F];
    private static readonly int[] OpRegOffsets = [0x00, 0x08, 0x04, 0x0C];

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void Every_ym2612_algorithm_sounds_when_a_carrier_operator_is_audible(int algorithm)
    {
        var carriers = CarrierMasks[algorithm];
        var firstCarrier = Enumerable.Range(0, 4).First(op => (carriers & (1 << op)) != 0);
        int[] tls = [127, 127, 127, 127];
        tls[firstCarrier] = 0;
        var carrierOnly = BuildSingleFmNote(channel: 0, algorithm: algorithm, opTl: tls, freqHz: 440.0, frames: 6);

        var carrierResult = VgmConverter.Convert(carrierOnly, SoundChip.Nes2A03);

        Assert.False(carrierResult.IsSilent);
        var played = ScoreDecoder.Decode(SoundChip.Nes2A03, carrierResult.Vgm)[2][0];
        Assert.True(played.Playing);
        Assert.InRange(played.Hz, 435.0, 445.0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void Modulator_only_operators_produce_silence_on_algorithms_with_modulators(int algorithm)
    {
        var carriers = CarrierMasks[algorithm];
        var firstMod = Enumerable.Range(0, 4).First(op => (carriers & (1 << op)) == 0);
        int[] tls = [127, 127, 127, 127];
        tls[firstMod] = 0;
        var modOnly = BuildSingleFmNote(channel: 0, algorithm: algorithm, opTl: tls, freqHz: 440.0, frames: 6);

        var modResult = VgmConverter.Convert(modOnly, SoundChip.Nes2A03);

        Assert.True(modResult.IsSilent, $"algorithm {algorithm} with only modulator OP{firstMod + 1} audible should be silent");
    }

    [Theory]
    [InlineData(0, 220.0)]  // MUL=0 -> 0.5x
    [InlineData(1, 440.0)]  // MUL=1 -> 1x
    [InlineData(2, 880.0)]  // MUL=2 -> 2x
    [InlineData(4, 1760.0)] // MUL=4 -> 4x
    public void Pitch_combines_f_number_block_and_carrier_multiplier(int mul, double expectedHz)
    {
        var source = BuildSingleFmNote(channel: 0, algorithm: 0, opTl: [127, 127, 127, 0], freqHz: 440.0, frames: 6, carrierMul: mul);

        var result = VgmConverter.Convert(source, SoundChip.Nes2A03);

        var played = ScoreDecoder.Decode(SoundChip.Nes2A03, result.Vgm)[2][0];
        Assert.True(played.Playing);
        var cents = Math.Abs(1200.0 * Math.Log2(played.Hz / expectedHz));
        Assert.True(cents < 15.0, $"MUL={mul}: got {played.Hz:0.0} Hz, expected {expectedHz:0.0} Hz ({cents:0.1} cents)");
    }

    [Fact]
    public void Adsr_envelope_decays_to_sustain_and_releases_on_key_off()
    {
        // Fast attack (AR=31), decaying to sustain level SL=4 (12 dB = ~25% amplitude, vol ~4),
        // held until frame 20, then key-off with fast release (RR=15).
        var (fnum, block) = EncodeFmFreq(440.0);
        var frames = Enumerable.Range(0, 28).Select(_ => new List<byte>()).ToArray();
        frames[0].AddRange(TestVgm.Ym(0, 0xB0, 0x00));
        frames[0].AddRange(TestVgm.Ym(0, 0xB4, 0xC0));
        frames[0].AddRange(TestVgm.Ym(0, 0x3C, 0x01)); // OP4 MUL=1
        frames[0].AddRange(TestVgm.Ym(0, 0x4C, 0x00)); // OP4 TL=0
        frames[0].AddRange(TestVgm.Ym(0, 0x5C, 0x1F)); // OP4 AR=31 (instant)
        frames[0].AddRange(TestVgm.Ym(0, 0x6C, 0x14)); // OP4 D1R=20 (fast decay)
        frames[0].AddRange(TestVgm.Ym(0, 0x7C, 0x00)); // OP4 D2R=0 (infinite sustain)
        frames[0].AddRange(TestVgm.Ym(0, 0x8C, 0x4F)); // OP4 SL=4 (12 dB), RR=15
        frames[0].AddRange(TestVgm.Ym(0, 0xA4, (block << 3) | (fnum >> 8)));
        frames[0].AddRange(TestVgm.Ym(0, 0xA0, fnum & 0xFF));
        frames[0].AddRange(TestVgm.Ym(0, 0x28, 0x80)); // key-on OP4 ch0
        frames[20].AddRange(TestVgm.Ym(0, 0x28, 0x00)); // key-off ch0

        var source = TestVgm.Md([.. frames.Select(f => f.ToArray())]);
        var result = VgmConverter.Convert(source, SoundChip.Nes2A03);
        var decoded = ScoreDecoder.Decode(SoundChip.Nes2A03, result.Vgm);

        Assert.True(decoded[0][0].Volume >= 13, $"attack peak {decoded[0][0].Volume}");
        Assert.InRange(decoded[14][0].Volume, 2, 6); // decayed to sustain ~12 dB below peak
        Assert.Equal(decoded[14][0].Volume, decoded[18][0].Volume); // held steady at sustain
        Assert.False(decoded[24][0].Playing); // released to silence after key-off
    }

    [Fact]
    public void Panning_mutes_unrouted_fm_channels_and_reports_one_sided_panning_on_mono_targets()
    {
        var unrouted = BuildSingleFmNote(channel: 0, algorithm: 0, opTl: [127, 127, 127, 0], freqHz: 440.0, frames: 6, pan: 0x00);
        Assert.True(VgmConverter.Convert(unrouted, SoundChip.Nes2A03).IsSilent);

        var leftOnly = BuildSingleFmNote(channel: 0, algorithm: 0, opTl: [127, 127, 127, 0], freqHz: 440.0, frames: 6, pan: 0x80);
        var result = VgmConverter.Convert(leftOnly, SoundChip.Nes2A03);

        Assert.False(result.IsSilent);
        Assert.Contains(result.Warnings, warning => warning.Code == WarningCodes.Stereo);
    }

    [Theory]
    [InlineData(6, 5, 0)]  // heavy modulation + feedback -> 12.5% duty (0)
    [InlineData(18, 2, 1)] // moderate modulation -> 25% duty (1)
    [InlineData(48, 0, 2)] // clean / light modulation -> 50% duty (2)
    public void Modulator_depth_guides_pulse_duty_cycle_on_pulse_targets(int modTl, int feedback, int expectedDuty)
    {
        // Algorithm 2: OP1 modulates OP4 directly.
        var source = BuildSingleFmNote(channel: 0, algorithm: 2, opTl: [modTl, 127, 127, 0], freqHz: 440.0, frames: 6, feedback: feedback);

        var result = VgmConverter.Convert(source, SoundChip.Nes2A03);

        var pulseControl = TestVgm.Writes(result.Vgm).First(write => write.Register == 0x00 && (write.Value & 0x0F) > 0).Value;
        Assert.Equal(expectedDuty, (pulseControl >> 6) & 3);
    }

    [Fact]
    public void Channel_3_special_mode_extracts_distinct_operator_pitches_as_separate_voices()
    {
        // Enable CH3 special mode (0x27 = 0x40), Algorithm 7 (all 4 operators are carriers),
        // playing a C4 (261.6 Hz) / E4 (329.6 Hz) / G4 (392.0 Hz) triad on CH3 alone.
        var (fnC, blC) = EncodeFmFreq(261.63);
        var (fnE, blE) = EncodeFmFreq(329.63);
        var (fnG, blG) = EncodeFmFreq(392.00);

        var init = new List<byte>();
        init.AddRange(TestVgm.Ym(0, 0x27, 0x40)); // CH3 special mode
        init.AddRange(TestVgm.Ym(0, 0xB2, 0x07)); // CH3 Algorithm 7
        init.AddRange(TestVgm.Ym(0, 0xB6, 0xC0)); // CH3 L+R
        for (var op = 0; op < 4; op++)
        {
            var off = OpRegOffsets[op] + 2; // ch 2
            init.AddRange(TestVgm.Ym(0, 0x30 + off, 0x01));
            init.AddRange(TestVgm.Ym(0, 0x40 + off, op < 3 ? 0x04 : 0x7F)); // OP1, OP2, OP3 audible; OP4 muted
            init.AddRange(TestVgm.Ym(0, 0x50 + off, 0x1F));
            init.AddRange(TestVgm.Ym(0, 0x60 + off, 0x00));
            init.AddRange(TestVgm.Ym(0, 0x70 + off, 0x00));
            init.AddRange(TestVgm.Ym(0, 0x80 + off, 0x0F));
        }

        // OP1=A9/AD, OP2=AA/AE, OP3=A8/AC
        init.AddRange(TestVgm.Ym(0, 0xAD, (blC << 3) | (fnC >> 8)));
        init.AddRange(TestVgm.Ym(0, 0xA9, fnC & 0xFF));
        init.AddRange(TestVgm.Ym(0, 0xAE, (blE << 3) | (fnE >> 8)));
        init.AddRange(TestVgm.Ym(0, 0xAA, fnE & 0xFF));
        init.AddRange(TestVgm.Ym(0, 0xAC, (blG << 3) | (fnG >> 8)));
        init.AddRange(TestVgm.Ym(0, 0xA8, fnG & 0xFF));
        init.AddRange(TestVgm.Ym(0, 0x28, 0x72)); // key-on OP1+OP2+OP3 on CH3

        var source = TestVgm.Md(init.ToArray(), [], [], [], [], []);
        var result = VgmConverter.Convert(source, SoundChip.Sn76489);

        var played = ScoreDecoder.Decode(SoundChip.Sn76489, result.Vgm)[2];
        var freqs = new[] { played[0].Hz, played[1].Hz, played[2].Hz }.Order().ToArray();
        Assert.True(played[0].Playing && played[1].Playing && played[2].Playing);
        Assert.InRange(freqs[0], 255.0, 268.0);
        Assert.InRange(freqs[1], 322.0, 338.0);
        Assert.InRange(freqs[2], 384.0, 400.0);
    }

    [Fact]
    public void Dual_chip_ym2612_and_companion_sn76489_merge_into_one_timeline()
    {
        // FM ch0 plays bass (130.8 Hz); companion SN76489 plays tone 0 (440 Hz), tone 1 (329.6 Hz), and white noise.
        var (fnBass, blBass) = EncodeFmFreq(130.81);
        var pLead = Psg.Period(440.0);
        var pHarm = Psg.Period(329.63);

        var init = new List<byte>();
        init.AddRange(SetupSimpleFmVoice(0, fnBass, blBass, tl: 2));
        init.AddRange(TestVgm.PsgWrite(0x80 | (pLead & 0x0F)));
        init.AddRange(TestVgm.PsgWrite(pLead >> 4));
        init.AddRange(TestVgm.PsgWrite(0x91));
        init.AddRange(TestVgm.PsgWrite(0xA0 | (pHarm & 0x0F)));
        init.AddRange(TestVgm.PsgWrite(pHarm >> 4));
        init.AddRange(TestVgm.PsgWrite(0xB2));
        init.AddRange(TestVgm.PsgWrite(0xE4)); // white noise fixed rate 0
        init.AddRange(TestVgm.PsgWrite(0xF1));

        var source = TestVgm.Md(init.ToArray(), [], [], [], [], []);
        var result = VgmConverter.Convert(source, SoundChip.Nes2A03);

        var frame = ScoreDecoder.Decode(SoundChip.Nes2A03, result.Vgm)[2];
        Assert.True(frame[0].Playing && frame[1].Playing && frame[2].Playing && frame[3].Playing);
        Assert.InRange(frame[0].Hz, 434.0, 446.0); // lead -> pulse 1
        Assert.InRange(frame[1].Hz, 324.0, 336.0); // harmony -> pulse 2
        Assert.InRange(frame[2].Hz, 128.0, 134.0); // bass -> triangle
    }

    [Fact]
    public void Channel_6_dac_samples_trigger_percussion_on_game_boy_and_warn_when_dropped()
    {
        // Synthetic 8-bit PCM snare burst (broadband noisy crack decaying over ~45 ms at 8820 Hz = 400 bytes).
        var rng = new Random(42);
        var snarePcm = new byte[400];
        for (var i = 0; i < snarePcm.Length; i++)
        {
            var env = Math.Exp(-i / 100.0);
            var val = ((rng.NextDouble() * 2.0) - 1.0) * env;
            snarePcm[i] = (byte)Math.Clamp((int)Math.Round((val * 120.0) + 128.0), 0, 255);
        }

        // Play the DAC burst via 0xE0 + 0x85 (every 5 VGM samples = 8820 Hz) across ~3 frames,
        // while also keeping FM ch6 keyed on to confirm DAC mode silences FM ch6.
        var commands = new List<byte>();
        commands.AddRange(TestVgm.Ym(0, 0x2B, 0x80)); // DAC enable on CH6
        commands.AddRange(TestVgm.Ym(1, 0xB6, 0xC0)); // CH6 L+R
        commands.AddRange(SetupSimpleFmVoice(5, 1083, 4, tl: 0)); // FM CH6 keyed on, must be silenced by DAC mode
        commands.Add(0xE0);
        commands.AddRange(BitConverter.GetBytes(0u));
        for (var i = 0; i < snarePcm.Length; i++)
        {
            commands.Add(0x85); // write DAC + wait 5 samples
        }

        var source = TestVgm.MdLooping(null, includePsgClock: true, pcmBank: snarePcm, commands.ToArray(), [], [], [], []);

        var dropped = VgmConverter.Convert(source, SoundChip.GameBoyDmg);
        Assert.True(dropped.IsSilent, "FM ch6 is silenced by DAC mode and DAC is dropped with DpcmStrategy.Off");
        Assert.Contains(dropped.Warnings, warning => warning.Code == WarningCodes.DpcmDropped);

        var safe = VgmConverter.Convert(source, SoundChip.GameBoyDmg, new ConversionOptions { Dpcm = DpcmStrategy.Safe });
        Assert.False(safe.IsSilent, "DAC percussion is re-synthesised on Game Boy noise channel");
        Assert.True(safe.Report["dpcm"]!["placed"]!.GetValue<int>() >= 1);

        var toSms = VgmConverter.Convert(source, SoundChip.Sn76489);
        Assert.Contains(toSms.Warnings, warning => warning.Code == WarningCodes.DpcmDropped);
    }

    [Fact]
    public void Polyphony_reducer_collapses_detuned_chorus_double_so_all_three_musical_parts_survive()
    {
        // 4 FM channels:
        // FM0: Lead 440 Hz (TL=2)
        // FM1: Detuned chorus double of Lead at 443 Hz (+12 cents, TL=6)
        // FM2: Harmony 329.63 Hz (TL=4)
        // FM3: Bass 130.81 Hz (TL=2)
        var (fnLead, blLead) = EncodeFmFreq(440.0);
        var (fnChorus, blChorus) = EncodeFmFreq(443.0);
        var (fnHarm, blHarm) = EncodeFmFreq(329.63);
        var (fnBass, blBass) = EncodeFmFreq(130.81);

        var init = new List<byte>();
        init.AddRange(SetupSimpleFmVoice(0, fnLead, blLead, tl: 2));
        init.AddRange(SetupSimpleFmVoice(1, fnChorus, blChorus, tl: 6));
        init.AddRange(SetupSimpleFmVoice(2, fnHarm, blHarm, tl: 4));
        init.AddRange(SetupSimpleFmVoice(3, fnBass, blBass, tl: 2));

        var source = TestVgm.Md(init.ToArray(), [], [], [], [], [], [], []);
        var result = VgmConverter.Convert(source, SoundChip.Nes2A03);

        var poly = result.Report["polyphony"]!.AsObject();
        Assert.Equal(4, poly["source_active_channels"]!.GetValue<int>());
        Assert.Equal(1, poly["chorus_channels_merged"]!.GetValue<int>());
        Assert.Equal(0, poly["overflow_frames"]!.GetValue<int>());
        Assert.Contains(result.Warnings, warning => warning.Code == WarningCodes.PolyphonyReduced);

        var frame = ScoreDecoder.Decode(SoundChip.Nes2A03, result.Vgm)[3];
        Assert.InRange(frame[0].Hz, 434.0, 446.0); // Lead -> Pulse 1
        Assert.InRange(frame[1].Hz, 324.0, 336.0); // Harmony -> Pulse 2
        Assert.InRange(frame[2].Hz, 128.0, 134.0); // Bass -> Triangle
    }

    [Fact]
    public void Polyphony_reducer_collapses_delayed_echo_track()
    {
        // 4 FM channels: Lead plays frames 0..8, Echo repeats Lead 2 frames later (frames 2..10) quieter,
        // Harmony plays frames 0..10, Bass plays frames 0..10.
        var (fnLead, blLead) = EncodeFmFreq(523.25);
        var (fnHarm, blHarm) = EncodeFmFreq(329.63);
        var (fnBass, blBass) = EncodeFmFreq(130.81);

        var frames = Enumerable.Range(0, 12).Select(_ => new List<byte>()).ToArray();
        frames[0].AddRange(SetupSimpleFmVoice(0, fnLead, blLead, tl: 2));
        frames[0].AddRange(SetupSimpleFmVoice(2, fnHarm, blHarm, tl: 4));
        frames[0].AddRange(SetupSimpleFmVoice(3, fnBass, blBass, tl: 2));
        frames[2].AddRange(SetupSimpleFmVoice(1, fnLead, blLead, tl: 10)); // delayed echo of FM0
        frames[8].AddRange(TestVgm.Ym(0, 0x28, 0)); // key-off FM0
        frames[10].AddRange(TestVgm.Ym(0, 0x28, 1)); // key-off FM1

        var source = TestVgm.Md([.. frames.Select(f => f.ToArray())]);
        var result = VgmConverter.Convert(source, SoundChip.Sn76489);

        var poly = result.Report["polyphony"]!.AsObject();
        Assert.Equal(1, poly["chorus_channels_merged"]!.GetValue<int>());
        Assert.Equal(0, poly["overflow_frames"]!.GetValue<int>());

        var decoded = ScoreDecoder.Decode(SoundChip.Sn76489, result.Vgm)[4];
        Assert.InRange(decoded[0].Hz, 515.0, 532.0);
        Assert.InRange(decoded[1].Hz, 324.0, 336.0);
        Assert.InRange(decoded[2].Hz, 128.0, 134.0);
    }

    [Fact]
    public void Polyphony_reducer_prioritizes_active_attacks_over_long_release_tails()
    {
        // 6 FM channels:
        // FM0..FM2 start at frame 0 (200, 300, 400 Hz) with slow release (RR=3), keyed off at frame 4.
        // FM3..FM5 attack fresh at frame 6 (150, 500, 700 Hz) and stay held through frame 14.
        var frames = Enumerable.Range(0, 16).Select(_ => new List<byte>()).ToArray();
        double[] oldFreqs = [200.0, 300.0, 400.0];
        double[] newFreqs = [150.0, 500.0, 700.0];

        for (var i = 0; i < 3; i++)
        {
            var (fn, bl) = EncodeFmFreq(oldFreqs[i]);
            frames[0].AddRange(SetupSimpleFmVoice(i, fn, bl, tl: 2, releaseRate: 3));
            frames[4].AddRange(TestVgm.Ym(0, 0x28, i)); // key-off -> enters slow release tail
        }

        for (var i = 0; i < 3; i++)
        {
            var (fn, bl) = EncodeFmFreq(newFreqs[i]);
            frames[6].AddRange(SetupSimpleFmVoice(i + 3, fn, bl, tl: 2, releaseRate: 15));
        }

        var source = TestVgm.Md([.. frames.Select(f => f.ToArray())]);
        var result = VgmConverter.Convert(source, SoundChip.Sn76489);

        var poly = result.Report["polyphony"]!.AsObject();
        Assert.True(poly["overflow_frames"]!.GetValue<int>() > 0);
        Assert.Contains(result.Warnings, warning => warning.Code == WarningCodes.PolyphonyReduced);

        // On frame 8, the 3 freshly attacking voices (150, 500, 700 Hz) must hold all 3 target slots.
        var decoded = ScoreDecoder.Decode(SoundChip.Sn76489, result.Vgm)[8];
        var activeFreqs = new[] { decoded[0].Hz, decoded[1].Hz, decoded[2].Hz }.Order().ToArray();
        Assert.InRange(activeFreqs[0], 146.0, 154.0);
        Assert.InRange(activeFreqs[1], 492.0, 508.0);
        Assert.InRange(activeFreqs[2], 690.0, 710.0);
    }

    [Fact]
    public void Mega_drive_target_declares_both_ym2612_and_sn76489_clocks()
    {
        var result = VgmConverter.Convert(DemoSongs.FourChannel(), SoundChip.MegaDriveYm2612);

        Assert.Equal(7670454u, TestVgm.Clock(result.Vgm, 0x2C));
        Assert.Equal(3579545u, TestVgm.Clock(result.Vgm, 0x0C));
        Assert.Equal(SoundChip.MegaDriveYm2612, VgmConverter.DetectChip(result.Vgm));
    }

    [Fact]
    public void Dac_stream_control_commands_0x90_to_0x95_are_decoded_for_mega_drive_sources()
    {
        // Synthetic 8-bit PCM snare burst played via VGM 1.60 DAC Stream Control (0x90/0x91/0x92/0x95/0x94).
        var rng = new Random(7);
        var snarePcm = new byte[400];
        for (var i = 0; i < snarePcm.Length; i++)
        {
            var env = Math.Exp(-i / 100.0);
            var val = ((rng.NextDouble() * 2.0) - 1.0) * env;
            snarePcm[i] = (byte)Math.Clamp((int)Math.Round((val * 120.0) + 128.0), 0, 255);
        }

        var commands = new List<byte>();
        commands.AddRange(TestVgm.Ym(0, 0x2B, 0x80)); // enable CH6 DAC
        commands.AddRange(TestVgm.Ym(1, 0xB6, 0xC0)); // pan CH6 L+R
        commands.AddRange([0x90, 0x00, 0x02, 0x00, 0x2A]); // setup stream 0 -> YM2612 port 0 reg 0x2A
        commands.AddRange([0x91, 0x00, 0x00, 0x01, 0x00]); // stream 0 -> bank 0, step 1, base 0
        commands.AddRange([0x92, 0x00, .. BitConverter.GetBytes(8820u)]); // 8820 Hz
        commands.AddRange([0x95, 0x00, 0x00, 0x00, 0x00]); // start fast block 0, non-looping

        var source = TestVgm.MdLooping(
            null,
            includePsgClock: true,
            pcmBank: snarePcm,
            commands.ToArray(),
            [],
            [],
            [],
            [0x94, 0x00]);

        var safe = VgmConverter.Convert(source, SoundChip.GameBoyDmg, new ConversionOptions { Dpcm = DpcmStrategy.Safe });

        Assert.False(safe.IsSilent);
        Assert.True(safe.Report["dpcm"]!["placed"]!.GetValue<int>() >= 1);

        // Also exercise 0x93 Start Stream with explicit offset and command-count length (mode 1).
        var explicitStart = new List<byte>();
        explicitStart.AddRange(TestVgm.Ym(0, 0x2B, 0x80));
        explicitStart.AddRange(TestVgm.Ym(1, 0xB6, 0xC0));
        explicitStart.AddRange([0x90, 0x00, 0x02, 0x00, 0x2A]);
        explicitStart.AddRange([0x91, 0x00, 0x00, 0x01, 0x00]);
        explicitStart.AddRange([0x92, 0x00, .. BitConverter.GetBytes(8820u)]);
        explicitStart.AddRange([0x93, 0x00, .. BitConverter.GetBytes(0u), 0x01, .. BitConverter.GetBytes((uint)snarePcm.Length)]);

        var source93 = TestVgm.MdLooping(null, includePsgClock: true, pcmBank: snarePcm, explicitStart.ToArray(), [], [], [], []);
        var safe93 = VgmConverter.Convert(source93, SoundChip.GameBoyDmg, new ConversionOptions { Dpcm = DpcmStrategy.Safe });

        Assert.False(safe93.IsSilent);
        Assert.True(safe93.Report["dpcm"]!["placed"]!.GetValue<int>() >= 1);
    }

    [Fact]
    public void Mega_drive_target_distinguishes_pulse_duties_and_triangle_timbre()
    {
        // Convert three single-voice NES notes (12.5% pulse, 50% pulse, triangle) to Mega Drive and
        // verify observable timbre differences: high-frequency spectral brightness drops from 12.5%
        // pulse -> 50% pulse -> triangle, and converting back to NES preserves brighter duty for 12.5%.
        var pulse12 = TestVgm.Nes([(0x4015, 0x01), (0x4000, 0x3F), (0x4001, 0x08), (0x4002, 0xFD), (0x4003, 0x08)], [], [], [], []);
        var pulse50 = TestVgm.Nes([(0x4015, 0x01), (0x4000, 0xBF), (0x4001, 0x08), (0x4002, 0xFD), (0x4003, 0x08)], [], [], [], []);
        var triangle = TestVgm.Nes([(0x4015, 0x04), (0x4008, 0xFF), (0x400A, 0x7E), (0x400B, 0x08)], [], [], [], []);

        var md12 = VgmConverter.Convert(pulse12, SoundChip.MegaDriveYm2612, new ConversionOptions { Analyze = true });
        var md50 = VgmConverter.Convert(pulse50, SoundChip.MegaDriveYm2612, new ConversionOptions { Analyze = true });
        var mdTri = VgmConverter.Convert(triangle, SoundChip.MegaDriveYm2612, new ConversionOptions { Analyze = true });

        // Round-tripping to NES preserves 12.5% (duty 0) vs 50% (duty 2).
        var back12 = VgmConverter.Convert(md12.Vgm, SoundChip.Nes2A03);
        var back50 = VgmConverter.Convert(md50.Vgm, SoundChip.Nes2A03);
        var duty12 = (TestVgm.Writes(back12.Vgm).First(w => w.Register == 0x00 && (w.Value & 0x0F) > 0).Value >> 6) & 3;
        var duty50 = (TestVgm.Writes(back50.Vgm).First(w => w.Register == 0x00 && (w.Value & 0x0F) > 0).Value >> 6) & 3;
        Assert.Equal(0, duty12);
        Assert.Equal(2, duty50);

        // Rendered audio of 50% pulse has more high-harmonic energy (derivative RMS / RMS) than warm triangle.
        Assert.True(Brightness(md50.TargetAudio!) > Brightness(mdTri.TargetAudio!));

        static double Brightness(double[] samples)
        {
            double diffSq = 0.0, energy = 0.0;
            for (var i = 1; i < samples.Length; i++)
            {
                var d = samples[i] - samples[i - 1];
                diffSq += d * d;
                energy += samples[i] * samples[i];
            }

            return energy > 0 ? Math.Sqrt(diffSq / energy) : 0.0;
        }
    }

    [Fact]
    public void Mega_drive_target_preserves_game_boy_and_game_gear_stereo_panning()
    {
        // Game Boy: CH1 left-only (NR51 bit 4 = 0x10), CH2 right-only (NR51 bit 1 = 0x02).
        var dmgSource = TestVgm.Dmg(
            [
                (0xFF26, 0x80), (0xFF24, 0x77), (0xFF25, 0x12),
                (0xFF11, 0x80), (0xFF12, 0xF0), (0xFF13, 0xD6), (0xFF14, 0x86),
                (0xFF16, 0x80), (0xFF17, 0xF0), (0xFF18, 0xD6), (0xFF19, 0x86),
            ],
            []);

        var dmgToMd = VgmConverter.Convert(dmgSource, SoundChip.MegaDriveYm2612);
        var panWrites = TestVgm.AllWrites(dmgToMd.Vgm).Where(write => write.Command == 0x52 && write.Register is 0xB4 or 0xB5).ToList();

        Assert.Contains(panWrites, write => write.Register == 0xB4 && write.Value == 0x80); // FM1 Left only
        Assert.Contains(panWrites, write => write.Register == 0xB5 && write.Value == 0x40); // FM2 Right only

        // Game Gear: command 0x4F = 0x01 routes tone 0 right-only.
        byte[] ggCommands = [0x4F, 0x01, 0x50, 0x8E, 0x50, 0x0F, 0x50, 0x90, 0x62, 0x62, 0x66];
        var ggToMd = VgmConverter.Convert(TestVgm.Raw(0x0C, ggCommands), SoundChip.MegaDriveYm2612);
        Assert.Contains(TestVgm.AllWrites(ggToMd.Vgm), write => write.Command == 0x52 && write.Register == 0xB4 && write.Value == 0x40);
    }

    [Fact]
    public void Mega_drive_target_transcodes_nes_dpcm_to_ym2612_channel_6_dac_with_zero_voice_stealing()
    {
        var result = VgmConverter.Convert(DemoSongs.DrumKit(), SoundChip.MegaDriveYm2612, new ConversionOptions { Analyze = true });

        Assert.False(result.IsSilent);
        Assert.DoesNotContain(result.Warnings, warning => warning.Code == WarningCodes.DpcmDropped);

        var bank = TestVgm.PcmBank(result.Vgm);
        Assert.NotEmpty(bank);

        var allWrites = TestVgm.AllWrites(result.Vgm);
        Assert.Contains(allWrites, write => write.Command == 0x52 && write.Register == 0x2B && write.Value == 0x80); // DAC enabled
        Assert.Contains(allWrites, write => write.Command == 0xE0);                                                 // PCM bank seeks
        Assert.Contains(allWrites, write => write.Command is >= 0x80 and <= 0x8F);                                  // DAC writes + waits

        var dac = result.Report["dac"]!.AsObject();
        Assert.Equal(3, dac["samples"]!.GetValue<int>()); // kick, snare, hat
        Assert.Equal(16, dac["hits"]!.GetValue<int>());
        Assert.Equal(bank.Length, dac["bank_bytes"]!.GetValue<int>());
        Assert.Contains("YM2612 DAC", result.Summary, StringComparison.Ordinal);

        // Reference render includes both FM and DAC so envelope correlation beats a target that drops DPCM.
        var withoutDrums = VgmConverter.Convert(DemoSongs.DrumKit(), SoundChip.Sn76489, new ConversionOptions { Analyze = true });
        var metrics = result.Report["metrics"]!.AsObject();
        var mdEnvelope = metrics["envelope_correlation"]!.GetValue<double>();
        var smsEnvelope = withoutDrums.Report["metrics"]!["envelope_correlation"]!.GetValue<double>();
        Assert.True(mdEnvelope > smsEnvelope, $"Mega Drive envelope {mdEnvelope:0.000} should exceed DPCM-less SN76489 {smsEnvelope:0.000}");
        Assert.True(metrics["spectral_correlation"]!.GetValue<double>() > 0.90, result.Summary);

        // Loop point survives even with interleaved DAC commands.
        Assert.Equal(TestVgm.FrameSamples, TestVgm.LoopSample(result.Vgm));
        Assert.Equal(TestVgm.TotalSamples(DemoSongs.DrumKit()), TestVgm.TotalSamples(result.Vgm));
    }

    [Fact]
    public void Mega_drive_target_transcodes_sampled_bass_rate_variants_into_the_pcm_bank()
    {
        var result = VgmConverter.Convert(DemoSongs.SampledBass(), SoundChip.MegaDriveYm2612);

        Assert.False(result.IsSilent);
        Assert.DoesNotContain(result.Warnings, warning => warning.Code == WarningCodes.DpcmDropped);
        var dac = result.Report["dac"]!.AsObject();
        Assert.Equal(4, dac["samples"]!.GetValue<int>()); // 4 distinct playback rates (12, 13, 14, 15)
        Assert.Equal(11, dac["hits"]!.GetValue<int>());
        Assert.NotEmpty(TestVgm.PcmBank(result.Vgm));
    }

    [Fact]
    public void Mega_drive_target_tracks_volume_dynamics_through_tl_without_rekeying_mid_note()
    {
        // Decaying NES pulse 1 envelope (period 1: steps down over several frames without retrigger).
        var source = TestVgm.Nes(
            [(0x4015, 0x01), (0x4000, 0x81), (0x4001, 0x08), (0x4002, 0xFD), (0x4003, 0x08)],
            [], [], [], [], [], [], []);

        var result = VgmConverter.Convert(source, SoundChip.MegaDriveYm2612);
        var writes = TestVgm.AllWrites(result.Vgm).Where(write => write.Command == 0x52).ToList();

        var keyOns = writes.Where(write => write.Register == 0x28 && (write.Value & 0xF0) != 0).ToList();
        var carrierTls = writes.Where(write => write.Register == 0x4C && write.Value < 127).Select(write => write.Value).ToList();

        Assert.Single(keyOns);
        Assert.True(carrierTls.Count >= 4, $"expected smooth TL decay steps, got {carrierTls.Count}");
        Assert.Equal(carrierTls.Order(), carrierTls); // monotonically increasing attenuation
    }

    [Fact]
    public void A_dpcm_only_nes_log_with_rom_data_plays_on_mega_drive_dac()
    {
        // Build a synthetic 2A03 log that ONLY plays a DPCM sample (no pulse, triangle or noise).
        var rom = new byte[65];
        for (var i = 0; i < rom.Length; i++)
        {
            rom[i] = (byte)(i % 4 < 2 ? 0xFF : 0x00); // alternating rise/fall wave
        }

        var plain = TestVgm.Nes(
            [(0x4015, 0x0F)],
            [(0x4010, 0x0F), (0x4012, 0x00), (0x4013, 0x04), (0x4015, 0x1F)],
            [], [], [], []);
        byte[] block = [0x67, 0x66, 0xC2, .. BitConverter.GetBytes((uint)(rom.Length + 2)), 0x00, 0xC0, .. rom];
        byte[] source = [.. plain[..0x100], .. block, .. plain[0x100..]];

        var result = VgmConverter.Convert(source, SoundChip.MegaDriveYm2612);

        Assert.False(result.IsSilent);
        Assert.NotEmpty(TestVgm.PcmBank(result.Vgm));
        Assert.Contains(TestVgm.AllWrites(result.Vgm), write => write.Command is >= 0x80 and <= 0x8F);
    }

    [Fact]
    public void Loop_points_survive_conversions_to_and_from_mega_drive()
    {
        var nesLoop = DemoSongs.FourChannel(loop: true);
        var toMd = VgmConverter.Convert(nesLoop, SoundChip.MegaDriveYm2612);
        Assert.Equal(TestVgm.LoopSample(nesLoop), TestVgm.LoopSample(toMd.Vgm));

        var mdLoop = TestVgm.MdLooping(
            loopFrame: 2,
            includePsgClock: true,
            pcmBank: null,
            SetupSimpleFmVoice(0, 1083, 4, tl: 2),
            [],
            [],
            [],
            []);
        foreach (var target in new[] { SoundChip.Nes2A03, SoundChip.GameBoyDmg, SoundChip.Sn76489 })
        {
            var converted = VgmConverter.Convert(mdLoop, target);
            Assert.Equal(2 * TestVgm.FrameSamples, TestVgm.LoopSample(converted.Vgm));
            Assert.Equal(5 * TestVgm.FrameSamples, TestVgm.TotalSamples(converted.Vgm));
        }
    }

    [Fact]
    public void Mega_drive_dac_drums_transcode_natively_to_nes_dpcm_blocks_and_improve_envelope_correlation()
    {
        var kick = TestVgm.SyntheticKickPcm(rateHz: 8820, length: 600);
        var snare = TestVgm.SyntheticSnarePcm(seed: 42, length: 500);
        byte[] bank = [.. kick, .. snare];

        var (fnLead, blLead) = EncodeFmFreq(440.0);
        var frames = Enumerable.Range(0, 24).Select(_ => new List<byte>()).ToArray();
        frames[0].AddRange(SetupSimpleFmVoice(0, fnLead, blLead, tl: 10));
        frames[0].AddRange(TestVgm.Ym(0, 0x2B, 0x80)); // enable CH6 DAC
        frames[0].AddRange(TestVgm.Ym(1, 0xB6, 0xC0));
        TestVgm.AppendMdDacPlay(frames[1], offset: 0, count: kick.Length, waitSamples: 5);
        TestVgm.AppendMdDacPlay(frames[8], offset: kick.Length, count: snare.Length, waitSamples: 5);
        TestVgm.AppendMdDacPlay(frames[15], offset: 0, count: kick.Length, waitSamples: 5);

        var source = TestVgm.MdLooping(null, includePsgClock: true, pcmBank: bank, [.. frames.Select(f => f.ToArray())]);

        var toNes = VgmConverter.Convert(source, SoundChip.Nes2A03, new ConversionOptions { Analyze = true });
        var toSmsDropped = VgmConverter.Convert(source, SoundChip.Sn76489, new ConversionOptions { Analyze = true });

        Assert.False(toNes.IsSilent);
        Assert.DoesNotContain(toNes.Warnings, warning => warning.Code == WarningCodes.DpcmDropped);

        var blocks = TestVgm.NesDmcBlocks(toNes.Vgm);
        Assert.Equal(2, blocks.Count);
        Assert.All(blocks, block =>
        {
            Assert.InRange(block.Address, 0xC000, 0xFFFF);
            Assert.Equal(0, block.Address % 64);
            Assert.Equal(1, block.Payload.Length % 16);
            Assert.True(block.Address + block.Payload.Length <= 0x10000);
        });

        // Independently decode the 1-bit DPCM kick block and confirm it faithfully tracks the source PCM waveform.
        var decodedKick = TestVgm.DecodeNesDmc(blocks[0].Payload);
        var kickRateIndex = TestVgm.Writes(toNes.Vgm).First(w => w.Register == 0x10).Value & 0x0F;
        double[] dmcRates = [428, 380, 340, 320, 286, 254, 226, 214, 190, 160, 142, 128, 106, 84, 72, 54];
        var dmcRateHz = TestVgm.NesClock / dmcRates[kickRateIndex];
        var correlation = WaveformCorrelation(kick, 8820.0, decodedKick, dmcRateHz);
        Assert.True(correlation > 0.75, $"decoded 1-bit DPCM kick should closely correlate with source PCM (got {correlation:0.000})");

        var writes = TestVgm.Writes(toNes.Vgm);
        Assert.Single(writes, w => w.Register == 0x11 && w.Value == 64);
        Assert.Equal(3, writes.Count(w => w.Register == 0x10));
        Assert.Equal(3, writes.Count(w => w.Register == 0x12));
        Assert.Equal(3, writes.Count(w => w.Register == 0x13));
        Assert.Equal(3, writes.Count(w => w.Register == 0x15 && w.Value == 0x1F));
        Assert.All(writes.Where(w => w.Register == 0x15), w => Assert.Equal(0x0F, w.Value & 0x0F));
        Assert.Equal(
            [0, (blocks[1].Address - 0xC000) / 64, 0],
            writes.Where(w => w.Register == 0x12).Select(w => w.Value));

        var dmc = toNes.Report["dmc"]!.AsObject();
        Assert.Equal(2, dmc["samples"]!.GetValue<int>());
        Assert.Equal(3, dmc["hits"]!.GetValue<int>());
        Assert.Equal(0, dmc["dropped_overflow"]!.GetValue<int>());
        Assert.Contains("NES DMC", toNes.Summary, StringComparison.Ordinal);

        var nesEnvelope = toNes.Report["metrics"]!["envelope_correlation"]!.GetValue<double>();
        var droppedEnvelope = toSmsDropped.Report["metrics"]!["envelope_correlation"]!.GetValue<double>();
        Assert.True(nesEnvelope > droppedEnvelope, $"NES DPCM envelope {nesEnvelope:0.000} should beat dropped-DAC SN76489 {droppedEnvelope:0.000}");
    }

    [Fact]
    public void Overlapping_mega_drive_dac_hit_re_centers_4011_and_retriggers_4015_cleanly()
    {
        // Trigger a second drum right after a first drum while the quantized DMC playback is still
        // in flight: $4011 must re-center to 64 and $4015 must clear then set bit 4 on both hits.
        var kick = TestVgm.SyntheticKickPcm(rateHz: 8820, length: 800);
        var snare = TestVgm.SyntheticSnarePcm(seed: 7, length: 400);
        byte[] bank = [.. kick, .. snare];

        var commands = new List<byte>();
        commands.AddRange(TestVgm.Ym(0, 0x2B, 0x80));
        commands.AddRange(TestVgm.Ym(1, 0xB6, 0xC0));
        TestVgm.AppendMdDacPlay(commands, offset: 0, count: 600, waitSamples: 5); // ~68 ms played, padded DMC is longer
        // Immediately start snare on the next 0xE0 seek (cuts kick burst, leaving <1 frame gap).
        TestVgm.AppendMdDacPlay(commands, offset: kick.Length, count: snare.Length, waitSamples: 5);

        var source = TestVgm.MdLooping(null, includePsgClock: true, pcmBank: bank, commands.ToArray(), [], [], []);
        var result = VgmConverter.Convert(source, SoundChip.Nes2A03);

        var writes = TestVgm.Writes(result.Vgm);
        Assert.Equal(2, writes.Count(w => w.Register == 0x11 && w.Value == 64));
        Assert.Equal(2, writes.Count(w => w.Register == 0x15 && w.Value == 0x0F));
        Assert.Equal(2, writes.Count(w => w.Register == 0x15 && w.Value == 0x1F));
    }

    [Fact]
    public void Mega_drive_dac_artifact_is_skipped_and_duplicate_waveforms_share_one_nes_dmc_block()
    {
        var snare = TestVgm.SyntheticSnarePcm(seed: 99, length: 400);
        var ramp = new byte[120];
        for (var i = 0; i < ramp.Length; i++)
        {
            ramp[i] = (byte)(128 + (i / 2)); // one-way DC ramp -> Artifact
        }

        // Put the same snare twice in the PCM bank at two distinct offsets plus the artifact ramp.
        byte[] bank = [.. snare, .. ramp, .. snare];
        var frames = Enumerable.Range(0, 16).Select(_ => new List<byte>()).ToArray();
        frames[0].AddRange(TestVgm.Ym(0, 0x2B, 0x80));
        frames[0].AddRange(TestVgm.Ym(1, 0xB6, 0xC0));
        TestVgm.AppendMdDacPlay(frames[1], offset: 0, count: snare.Length, waitSamples: 5);
        TestVgm.AppendMdDacPlay(frames[6], offset: snare.Length, count: ramp.Length, waitSamples: 5);
        TestVgm.AppendMdDacPlay(frames[10], offset: snare.Length + ramp.Length, count: snare.Length, waitSamples: 5);

        var source = TestVgm.MdLooping(null, includePsgClock: true, pcmBank: bank, [.. frames.Select(f => f.ToArray())]);
        var result = VgmConverter.Convert(source, SoundChip.Nes2A03);

        Assert.False(result.IsSilent);
        Assert.DoesNotContain(result.Warnings, warning => warning.Code == WarningCodes.DpcmDropped);
        Assert.Single(TestVgm.NesDmcBlocks(result.Vgm));
        var dmc = result.Report["dmc"]!.AsObject();
        Assert.Equal(1, dmc["samples"]!.GetValue<int>());
        Assert.Equal(2, dmc["hits"]!.GetValue<int>());
        Assert.Equal(1, dmc["skipped_artifacts"]!.GetValue<int>());
    }

    [Fact]
    public void Mega_drive_dac_exceeding_16kb_nes_dmc_window_warns_and_skips_cleanly()
    {
        // Five distinct 28000-sample bursts at 22050 Hz (~1.27 s each -> ~3393 bytes encoded, 3456 bytes
        // 64-byte aligned): four fit in the 16384-byte DMC window (13824 bytes), and the fifth overflows.
        var samples = Enumerable.Range(1, 5).Select(seed => TestVgm.SyntheticSnarePcm(seed, length: 28000, decayDivisor: 9000.0)).ToArray();
        var bank = samples.SelectMany(sample => sample).ToArray();

        var frames = new List<byte[]>();
        var init = new List<byte>();
        init.AddRange(TestVgm.Ym(0, 0x2B, 0x80));
        init.AddRange(TestVgm.Ym(1, 0xB6, 0xC0));
        frames.Add([.. init]);

        var offset = 0;
        foreach (var sample in samples)
        {
            var hit = new List<byte>();
            TestVgm.AppendMdDacPlay(hit, offset, sample.Length, waitSamples: 2);
            frames.Add([.. hit]);
            frames.Add([]);
            offset += sample.Length;
        }

        var source = TestVgm.MdLooping(null, includePsgClock: true, pcmBank: bank, [.. frames]);
        var result = VgmConverter.Convert(source, SoundChip.Nes2A03);

        Assert.False(result.IsSilent);
        Assert.Contains(result.Warnings, warning => warning.Code == WarningCodes.DpcmDropped);
        var blocks = TestVgm.NesDmcBlocks(result.Vgm);
        Assert.Equal(4, blocks.Count);
        Assert.All(blocks, block =>
        {
            Assert.Equal(0, block.Address % 64);
            Assert.True(block.Address >= 0xC000 && block.Address + block.Payload.Length <= 0x10000);
        });
        var dmc = result.Report["dmc"]!.AsObject();
        Assert.Equal(4, dmc["hits"]!.GetValue<int>());
        Assert.Equal(1, dmc["dropped_overflow"]!.GetValue<int>());
    }

    [Fact]
    public void Back_to_back_mega_drive_dac_drums_without_a_seek_split_on_a_playback_rate_jump()
    {
        // A low-rate kick (8820 Hz, wait 5) immediately followed by a high-rate snare (22050 Hz, wait 2)
        // stored contiguously in the PCM bank with no 0xE0 seek between them must split into two timed hits.
        var kick = new byte[400];
        for (var i = 0; i < kick.Length; i++)
        {
            var env = Math.Exp(-i / 180.0);
            var hz = 160.0 - (90.0 * i / kick.Length);
            kick[i] = (byte)Math.Clamp(128 + (int)Math.Round(110.0 * env * Math.Sin(2.0 * Math.PI * hz * i / 8820.0)), 0, 255);
        }

        var snare = new byte[600];
        var rng = new Random(7);
        for (var i = 0; i < snare.Length; i++)
        {
            var env = Math.Exp(-i / 220.0);
            snare[i] = (byte)Math.Clamp(128 + (int)Math.Round(100.0 * env * ((rng.NextDouble() * 2.0) - 1.0)), 0, 255);
        }

        var bank = new byte[kick.Length + snare.Length];
        kick.CopyTo(bank, 0);
        snare.CopyTo(bank, kick.Length);

        var frame0 = new List<byte>();
        frame0.AddRange(TestVgm.Ym(0, 0x2B, 0x80));
        frame0.AddRange(TestVgm.Ym(1, 0xB6, 0xC0));
        frame0.Add(0xE0);
        frame0.AddRange([0, 0, 0, 0]);
        for (var i = 0; i < kick.Length; i++)
        {
            frame0.Add(0x85); // 5 samples/step (~8820 Hz)
        }

        for (var i = 0; i < snare.Length; i++)
        {
            frame0.Add(0x82); // 2 samples/step (~22050 Hz)
        }

        var frames = new byte[12][];
        frames[0] = [.. frame0];
        for (var i = 1; i < frames.Length; i++)
        {
            frames[i] = [];
        }

        var source = TestVgm.MdLooping(null, includePsgClock: false, pcmBank: bank, frames);
        var toNes = VgmConverter.Convert(source, SoundChip.Nes2A03);

        var triggers = TestVgm.Writes(toNes.Vgm).Where(w => w.Register == 0x15 && (w.Value & 0x10) != 0).ToList();
        Assert.Equal(2, triggers.Count);
        var spacingMs = (triggers[1].Sample - triggers[0].Sample) * 1000.0 / 44100.0;
        Assert.InRange(spacingMs, 35.0, 60.0); // kick is 400 * 5 = 2000 samples (~45.4 ms)
    }

    [Fact]
    public void Mega_drive_to_nes_with_active_dmc_attenuates_pulses_to_balance_the_ducked_triangle_and_drums()
    {
        var (fnLead, blLead) = EncodeFmFreq(440.0);
        var (fnBass, blBass) = EncodeFmFreq(130.81);
        var kick = new byte[400];
        for (var i = 0; i < kick.Length; i++)
        {
            var env = Math.Exp(-i / 180.0);
            kick[i] = (byte)Math.Clamp(128 + (int)Math.Round(110.0 * env * Math.Sin(2.0 * Math.PI * 110.0 * i / 8820.0)), 0, 255);
        }

        var frame0 = new List<byte>();
        frame0.AddRange(SetupSimpleFmVoice(0, fnLead, blLead, tl: 0));
        frame0.AddRange(SetupSimpleFmVoice(1, fnBass, blBass, tl: 0));
        frame0.AddRange(TestVgm.Ym(0, 0x2B, 0x80));
        frame0.AddRange(TestVgm.Ym(1, 0xB6, 0xC0));
        TestVgm.AppendMdDacPlay(frame0, offset: 0, count: kick.Length, waitSamples: 5);

        var frames = new byte[6][];
        frames[0] = [.. frame0];
        for (var i = 1; i < frames.Length; i++)
        {
            frames[i] = [];
        }

        var source = TestVgm.MdLooping(null, includePsgClock: false, pcmBank: kick, frames);
        var toNes = VgmConverter.Convert(source, SoundChip.Nes2A03);

        var pulse1Vol = ScoreDecoder.Decode(SoundChip.Nes2A03, toNes.Vgm)[0][0].Volume;
        Assert.InRange(pulse1Vol, 7, 11); // attenuated below full-scale 15 to match ducked triangle and DPCM
    }

    [Fact]
    public void Eight_bit_noise_drums_upgrade_to_dac_kick_snare_and_fm_hats_without_stealing_melodic_channels()
    {
        // Three continuous SN76489 melodic tones occupy FM CH1..CH3 throughout, while the noise
        // channel plays: kick (low rate, decaying), closed hat (high rate, 2 frames), snare
        // (mid rate, decaying), and open hat (high rate, longer decay).
        var p0 = Psg.Period(440.0);
        var p1 = Psg.Period(329.63);
        var p2 = Psg.Period(130.81);
        var frames = Enumerable.Range(0, 48).Select(_ => new List<int>()).ToArray();

        frames[0].AddRange([0x80 | (p0 & 0x0F), p0 >> 4, 0x92]);
        frames[0].AddRange([0xA0 | (p1 & 0x0F), p1 >> 4, 0xB3]);
        frames[0].AddRange([0xC0 | (p2 & 0x0F), p2 >> 4, 0xD2]);

        // Frame 2: low-rate noise kick (0xE6 = 1748 Hz white), decaying over 6 frames.
        frames[2].AddRange([0xE6, 0xF1]);
        frames[4].Add(0xF5);
        frames[6].Add(0xFA);
        frames[8].Add(0xFF);

        // Frame 12: high-rate closed hi-hat (0xE4 = 6991 Hz white), 2 frames (~33 ms).
        frames[12].AddRange([0xE4, 0xF2]);
        frames[14].Add(0xFF);

        // Frame 18: mid-rate snare (0xE5 = 3496 Hz white), decaying over 8 frames (~133 ms).
        frames[18].AddRange([0xE5, 0xF1]);
        frames[20].Add(0xF4);
        frames[22].Add(0xF8);
        frames[24].Add(0xFC);
        frames[26].Add(0xFF);

        // Frame 30: high-rate open hi-hat (0xE4 = 6991 Hz white), decaying over 9 frames (~150 ms).
        frames[30].AddRange([0xE4, 0xF1]);
        frames[33].Add(0xF5);
        frames[36].Add(0xF9);
        frames[38].Add(0xFD);
        frames[39].Add(0xFF);

        var source = TestVgm.Sn([.. frames.Select(f => f.ToArray())]);
        var kit = VgmConverter.Convert(source, SoundChip.MegaDriveYm2612, new ConversionOptions { MegaDriveDrums = MegaDriveDrums.Kit, Analyze = true });

        Assert.False(kit.IsSilent);
        var drums = kit.Report["md_drums"]!.AsObject();
        Assert.Equal("kit", drums["mode"]!.GetValue<string>());
        Assert.Equal(1, drums["kick"]!.GetValue<int>());
        Assert.Equal(1, drums["snare"]!.GetValue<int>());
        Assert.Equal(1, drums["closed_hat"]!.GetValue<int>());
        Assert.Equal(1, drums["open_hat"]!.GetValue<int>());
        Assert.Equal(0, drums["passthrough_noise"]!.GetValue<int>());
        Assert.Contains("Mega Drive drum kit", kit.Summary, StringComparison.Ordinal);

        // Independent VGM inspection: CH6 DAC bank carries kick + snare; CH4 FM carries both hats; PSG untouched.
        var bank = TestVgm.PcmBank(kit.Vgm);
        Assert.NotEmpty(bank);
        var writes = TestVgm.AllWrites(kit.Vgm);
        Assert.Contains(writes, w => w.Command == 0x52 && w.Register == 0x2B && w.Value == 0x80); // DAC on
        var seeks = writes.Where(w => w.Command == 0xE0).ToList();
        Assert.Equal(2, seeks.Count);
        Assert.Equal(2 * TestVgm.FrameSamples, seeks[0].Sample);
        Assert.Equal(18 * TestVgm.FrameSamples, seeks[1].Sample);
        Assert.NotEqual(seeks[0].Value, seeks[1].Value); // distinct kick and snare slices in PCM bank
        Assert.Contains(writes, w => w.Command == 0x84); // 11025 Hz DAC step

        // Hats play on spare FM CH4 (keyCode 4 -> 0xF4), with closed hat decaying faster than open hat,
        // and a hardware-safe key-off gap (>= 2 samples) preceding the second key-on.
        var hatKeyOns = writes.Where(w => w.Command == 0x52 && w.Register == 0x28 && w.Value == 0xF4).ToList();
        Assert.Equal(2, hatKeyOns.Count);
        Assert.Equal(12 * TestVgm.FrameSamples, hatKeyOns[0].Sample);
        Assert.Equal(30 * TestVgm.FrameSamples, hatKeyOns[1].Sample);
        var hatKeyOff = Assert.Single(writes, w => w.Command == 0x52 && w.Register == 0x28 && w.Value == 0x04);
        Assert.True(hatKeyOns[1].Sample - hatKeyOff.Sample >= 2, $"FM key-off ({hatKeyOff.Sample}) must precede key-on ({hatKeyOns[1].Sample}) by >= 2 samples for real YM2612 hardware");
        var hatD1rs = writes.Where(w => w.Command == 0x53 && w.Register == 0x16C).Select(w => w.Value).ToList();
        Assert.True(hatD1rs[0] > hatD1rs[^1], $"closed hat D1R ({hatD1rs[0]}) should decay faster than open hat D1R ({hatD1rs[^1]})");

        // Melodic CH1..CH3 key on once at sample 0 and are never stolen for percussion.
        Assert.Single(writes, w => w.Command == 0x52 && w.Register == 0x28 && w.Value == 0x90);
        Assert.Single(writes, w => w.Command == 0x52 && w.Register == 0x28 && w.Value == 0x91);
        Assert.Single(writes, w => w.Command == 0x52 && w.Register == 0x28 && w.Value == 0x92);
        Assert.DoesNotContain(writes, w => w.Command == 0x50); // no raw PSG noise emitted when all noise upgraded

        // Analyze render works cleanly and has audible output.
        Assert.NotNull(kit.TargetAudio);
        Assert.Contains(kit.TargetAudio!, sample => Math.Abs(sample) > 0.05);
    }

    [Fact]
    public void Sustained_non_percussive_noise_passes_through_to_sn76489_untouched()
    {
        // Frames 0..19: flat sustained wind/engine noise (0xE5, atten=2).
        // Frames 22..29: decaying snare burst (0xE5, atten=1 -> 12 -> 15).
        var frames = Enumerable.Range(0, 34).Select(_ => new List<int>()).ToArray();
        frames[0].AddRange([0xE5, 0xF2]);
        frames[20].Add(0xFF);
        frames[22].AddRange([0xE5, 0xF1]);
        frames[24].Add(0xF5);
        frames[26].Add(0xF9);
        frames[28].Add(0xFD);
        frames[30].Add(0xFF);

        var source = TestVgm.Sn([.. frames.Select(f => f.ToArray())]);
        var kit = VgmConverter.Convert(source, SoundChip.MegaDriveYm2612, new ConversionOptions { MegaDriveDrums = MegaDriveDrums.Kit });

        var drums = kit.Report["md_drums"]!.AsObject();
        Assert.Equal(1, drums["passthrough_noise"]!.GetValue<int>());
        Assert.Equal(1, drums["snare"]!.GetValue<int>());

        var writes = TestVgm.AllWrites(kit.Vgm);
        // Sustained wind stays on SN76489 at sample 0 and mutes at frame 20; never fires on PSG at frame 22.
        Assert.Contains(writes, w => w.Command == 0x50 && w.Sample == 0 && w.Value == 0xF2);
        Assert.Contains(writes, w => w.Command == 0x50 && w.Sample == 20 * TestVgm.FrameSamples && w.Value == 0xFF);
        Assert.DoesNotContain(writes, w => w.Command == 0x50 && w.Sample >= 22 * TestVgm.FrameSamples && (w.Value & 0xF0) == 0xF0 && (w.Value & 0x0F) < 15);
        // Upgraded snare triggers on CH6 DAC at frame 22.
        Assert.Single(writes, w => w.Command == 0xE0 && w.Sample == 22 * TestVgm.FrameSamples);
    }

    [Fact]
    public void Back_to_back_noise_hits_split_on_volume_jumps_and_scale_dac_velocity()
    {
        // Loud snare (atten=0 -> 14) immediately followed without silence by a soft ghost snare (atten=8 -> 14 -> 15).
        var frames = Enumerable.Range(0, 20).Select(_ => new List<int>()).ToArray();
        frames[0].AddRange([0xE5, 0xF0]);
        frames[2].Add(0xF4);
        frames[4].Add(0xF8);
        frames[6].Add(0xFC);
        frames[7].Add(0xFE);
        frames[8].Add(0xF8); // sharp upward jump from atten=14 to atten=8 (soft ghost snare)
        frames[10].Add(0xFA);
        frames[12].Add(0xFC);
        frames[14].Add(0xFE);
        frames[16].Add(0xFF);

        var source = TestVgm.Sn([.. frames.Select(f => f.ToArray())]);
        var kit = VgmConverter.Convert(source, SoundChip.MegaDriveYm2612, new ConversionOptions { MegaDriveDrums = MegaDriveDrums.Kit });

        var drums = kit.Report["md_drums"]!.AsObject();
        Assert.Equal(2, drums["snare"]!.GetValue<int>());
        Assert.Equal(0, drums["passthrough_noise"]!.GetValue<int>());

        var bank = TestVgm.PcmBank(kit.Vgm);
        var seeks = TestVgm.AllWrites(kit.Vgm).Where(w => w.Command == 0xE0).ToList();
        Assert.Equal(2, seeks.Count);
        Assert.Equal(0, seeks[0].Sample);
        Assert.Equal(8 * TestVgm.FrameSamples, seeks[1].Sample);
        Assert.NotEqual(seeks[0].Value, seeks[1].Value); // two velocity tiers in PCM bank

        var loudLen = seeks[1].Value - seeks[0].Value;
        var loudPeak = bank.Skip(seeks[0].Value).Take(loudLen).Max(b => Math.Abs(b - 128));
        var softPeak = bank.Skip(seeks[1].Value).Max(b => Math.Abs(b - 128));
        Assert.True(loudPeak > softPeak + 20, $"loud snare peak ({loudPeak}) should clearly exceed soft ghost snare peak ({softPeak})");
    }

    [Fact]
    public void Nes_dpcm_drum_kit_upgrades_cleanly_preserving_loop_while_faithful_mode_stays_verbatim()
    {
        var source = DemoSongs.DrumKit(loop: true);

        var faithful = VgmConverter.Convert(source, SoundChip.MegaDriveYm2612);
        var kit = VgmConverter.Convert(source, SoundChip.MegaDriveYm2612, new ConversionOptions { MegaDriveDrums = MegaDriveDrums.Kit, Analyze = true });

        // Faithful default mode is untouched: no md_drums section, all 16 hits stay on DAC, zero FM CH4 writes.
        Assert.Null(faithful.Report["md_drums"]);
        Assert.Equal(16, faithful.Report["dac"]!["hits"]!.GetValue<int>());
        Assert.DoesNotContain(TestVgm.AllWrites(faithful.Vgm), w => w.Command == 0x52 && w.Register == 0x28 && w.Value == 0xF4);

        // Kit mode upgrades kick/snare to procedural DAC and hats to FM CH4, preserving exact loop and duration.
        var drums = kit.Report["md_drums"]!.AsObject();
        Assert.Equal(4, drums["kick"]!.GetValue<int>());
        Assert.Equal(4, drums["snare"]!.GetValue<int>());
        Assert.Equal(8, drums["closed_hat"]!.GetValue<int>());
        Assert.Equal(0, drums["verbatim_dac"]!.GetValue<int>());
        Assert.Equal(8, kit.Report["dac"]!["hits"]!.GetValue<int>()); // 4 kicks + 4 snares on CH6 DAC
        Assert.Equal(8, TestVgm.AllWrites(kit.Vgm).Count(w => w.Command == 0x52 && w.Register == 0x28 && w.Value == 0xF4)); // 8 hats on FM CH4

        Assert.Equal(TestVgm.LoopSample(source), TestVgm.LoopSample(kit.Vgm));
        Assert.Equal(TestVgm.TotalSamples(source), TestVgm.TotalSamples(kit.Vgm));
        Assert.True(kit.Report["metrics"]!["spectral_correlation"]!.GetValue<double>() > 0.85, kit.Summary);
    }

    [Fact]
    public void Nes_dpcm_tom_and_simultaneous_noise_hat_upgrade_without_fighting_on_dac_and_skip_artifacts()
    {
        // Build a synthetic NES log with:
        // - 0xC000: kick sample (from DemoSongs.DrumKit)
        // - 0xC200: synthetic decaying pitched tom sample (300 -> 210 Hz downward sweep -> DpcmRole.Tom)
        // - 0xC400: one-way ramp artifact (0xFF bytes -> DpcmRole.Artifact, must be skipped)
        // - Frame 1: DPCM kick + simultaneous 1-frame high-rate NES noise hat ($400E = 3, 55.9 kHz)
        // - Frame 16: DPCM tom -> FM CH5 with downward pitch drop
        // - Frame 32: artifact sample -> skipped
        var kickBytes = TestVgm.NesDmcBlocks(DemoSongs.DrumKit())[0].Payload;
        var tomBytes = TestVgm.SyntheticNesDmcTom(byteLength: 321); // ~77 ms at rate 15 (33144 Hz)
        var artifactBytes = Enumerable.Repeat((byte)0xFF, 65).ToArray();
        var kickLenReg = (kickBytes.Length - 1) / 16;
        var tomLenReg = (tomBytes.Length - 1) / 16;
        var artLenReg = (artifactBytes.Length - 1) / 16;

        var frames = Enumerable.Range(0, 42).Select(_ => new List<(int, int)>()).ToArray();
        frames[0].AddRange([(0x4015, 0x0F), (0x4017, 0x40)]);
        // Frame 1: DPCM kick + 1-frame NES noise hi-hat on exact same tick
        frames[1].AddRange([
            (0x4010, 0x0F), (0x4012, 0x00), (0x4013, kickLenReg), (0x4015, 0x1F),
            (0x400C, 0x1C), (0x400E, 0x03), (0x400F, 0xF8),
        ]);
        frames[2].Add((0x400C, 0x10)); // silence 1-frame hat
        // Frame 16: pitched tom at 0xC200 ((0xC200 - 0xC000) / 64 = 8)
        frames[16].AddRange([(0x4010, 0x0F), (0x4012, 0x08), (0x4013, tomLenReg), (0x4015, 0x0F), (0x4015, 0x1F)]);
        // Frame 32: one-way ramp artifact at 0xC400 ((0xC400 - 0xC000) / 64 = 16)
        frames[32].AddRange([(0x4010, 0x0F), (0x4012, 0x10), (0x4013, artLenReg), (0x4015, 0x0F), (0x4015, 0x1F)]);

        var plain = TestVgm.Nes([.. frames.Select(f => f.ToArray())]);
        byte[] blockKick = [0x67, 0x66, 0xC2, .. BitConverter.GetBytes((uint)(kickBytes.Length + 2)), 0x00, 0xC0, .. kickBytes];
        byte[] blockTom = [0x67, 0x66, 0xC2, .. BitConverter.GetBytes((uint)(tomBytes.Length + 2)), 0x00, 0xC2, .. tomBytes];
        byte[] blockArt = [0x67, 0x66, 0xC2, .. BitConverter.GetBytes((uint)(artifactBytes.Length + 2)), 0x00, 0xC4, .. artifactBytes];
        byte[] source = [.. plain[..0x100], .. blockKick, .. blockTom, .. blockArt, .. plain[0x100..]];

        var kit = VgmConverter.Convert(source, SoundChip.MegaDriveYm2612, new ConversionOptions { MegaDriveDrums = MegaDriveDrums.Kit });

        var drums = kit.Report["md_drums"]!.AsObject();
        Assert.Equal(1, drums["kick"]!.GetValue<int>());
        Assert.Equal(1, drums["tom"]!.GetValue<int>());
        Assert.Equal(1, drums["closed_hat"]!.GetValue<int>());
        Assert.Equal(1, drums["skipped_artifacts"]!.GetValue<int>());

        var writes = TestVgm.AllWrites(kit.Vgm);
        // Frame 1 fires BOTH CH6 DAC kick and FM CH4 hat on the exact same sample without conflict.
        Assert.Contains(writes, w => w.Command == 0xE0 && w.Sample == TestVgm.FrameSamples);
        Assert.Contains(writes, w => w.Command == 0x52 && w.Register == 0x28 && w.Value == 0xF4 && w.Sample == TestVgm.FrameSamples);
        // Frame 16 fires FM CH5 tom (keyCode 5 -> 0xF5) with pitch-drop frequency writes on port 1 0xA1 (0x1A1).
        Assert.Single(writes, w => w.Command == 0x52 && w.Register == 0x28 && w.Value == 0xF5 && w.Sample == 16 * TestVgm.FrameSamples);
        Assert.True(writes.Count(w => w.Command == 0x53 && w.Register == 0x1A1) >= 2, "FM tom should pitch-bend down on attack");
        // Artifact at frame 32 produces no DAC seek.
        Assert.DoesNotContain(writes, w => w.Command == 0xE0 && w.Sample >= 32 * TestVgm.FrameSamples);
    }

    [Fact]
    public void Nes_tonal_sampled_bass_stays_verbatim_on_mega_drive_dac_in_kit_mode()
    {
        var source = DemoSongs.SampledBass();
        var faithful = VgmConverter.Convert(source, SoundChip.MegaDriveYm2612);
        var kit = VgmConverter.Convert(source, SoundChip.MegaDriveYm2612, new ConversionOptions { MegaDriveDrums = MegaDriveDrums.Kit });

        Assert.False(kit.IsSilent);
        var drums = kit.Report["md_drums"]!.AsObject();
        Assert.Equal(11, drums["verbatim_dac"]!.GetValue<int>());
        Assert.Equal(0, drums["kick"]!.GetValue<int>());
        Assert.Equal(0, drums["snare"]!.GetValue<int>());
        Assert.Equal(0, drums["tom"]!.GetValue<int>());
        Assert.Equal(4, kit.Report["dac"]!["samples"]!.GetValue<int>());
        Assert.Equal(11, kit.Report["dac"]!["hits"]!.GetValue<int>());
        Assert.Equal(TestVgm.PcmBank(faithful.Vgm), TestVgm.PcmBank(kit.Vgm));
    }

    [Fact]
    public void Noise_drum_during_verbatim_tonal_dpcm_bass_stays_on_sn76489_instead_of_cutting_the_bass()
    {
        // Take DemoSongs.SampledBass()'s tonal bass sample played at 4 rates (so it classifies as
        // DpcmRole.Tonal) and trigger a mid-rate decaying noise snare while a bass note is playing.
        var bassBlock = TestVgm.NesDmcBlocks(DemoSongs.SampledBass())[0];
        var lenReg = (bassBlock.Payload.Length - 1) / 16;
        var frames = Enumerable.Range(0, 56).Select(_ => new List<(int, int)>()).ToArray();
        frames[0].AddRange([(0x4015, 0x0F), (0x4017, 0x40)]);
        // Four distinct rates establish the bass as a melodic tonal instrument.
        frames[1].AddRange([(0x4010, 0x0F), (0x4012, 0x00), (0x4013, lenReg), (0x4015, 0x1F)]);
        frames[14].AddRange([(0x4010, 0x0E), (0x4012, 0x00), (0x4013, lenReg), (0x4015, 0x0F), (0x4015, 0x1F)]);
        frames[27].AddRange([(0x4010, 0x0D), (0x4012, 0x00), (0x4013, lenReg), (0x4015, 0x0F), (0x4015, 0x1F)]);
        frames[40].AddRange([(0x4010, 0x0C), (0x4012, 0x00), (0x4013, lenReg), (0x4015, 0x0F), (0x4015, 0x1F)]);
        // Frame 3 (mid-way through the first tonal bass note): decaying mid-band NES noise snare ($400E = 10, 4710 Hz).
        frames[3].AddRange([(0x400C, 0x1E), (0x400E, 0x0A), (0x400F, 0xF8)]);
        frames[5].Add((0x400C, 0x19));
        frames[7].Add((0x400C, 0x14));
        frames[9].Add((0x400C, 0x10));

        var plain = TestVgm.Nes([.. frames.Select(f => f.ToArray())]);
        byte[] block = [0x67, 0x66, 0xC2, .. BitConverter.GetBytes((uint)(bassBlock.Payload.Length + 2)), 0x00, 0xC0, .. bassBlock.Payload];
        byte[] source = [.. plain[..0x100], .. block, .. plain[0x100..]];

        var kit = VgmConverter.Convert(source, SoundChip.MegaDriveYm2612, new ConversionOptions { MegaDriveDrums = MegaDriveDrums.Kit });

        var drums = kit.Report["md_drums"]!.AsObject();
        Assert.Equal(4, drums["verbatim_dac"]!.GetValue<int>());
        Assert.Equal(0, drums["snare"]!.GetValue<int>());
        Assert.Equal(1, drums["passthrough_noise"]!.GetValue<int>());

        var writes = TestVgm.AllWrites(kit.Vgm);
        // Only the 4 tonal bass seeks hit CH6 DAC; the snare stays on SN76489 so the bass is never cut off.
        Assert.Equal(4, writes.Count(w => w.Command == 0xE0));
        Assert.Contains(writes, w => w.Command == 0x50 && w.Sample == 3 * TestVgm.FrameSamples);
    }

    [Fact]
    public void Simultaneous_dpcm_kick_and_noise_snare_keeps_snare_on_psg_while_same_role_merges_cleanly()
    {
        var kickBytes = TestVgm.NesDmcBlocks(DemoSongs.DrumKit())[0].Payload;
        var kickLenReg = (kickBytes.Length - 1) / 16;

        var frames = Enumerable.Range(0, 32).Select(_ => new List<(int, int)>()).ToArray();
        frames[0].AddRange([(0x4015, 0x0F), (0x4017, 0x40)]);
        // Frame 1: DPCM kick + full decaying noise snare ($400E = 10, 4710 Hz) on the same tick -> snare stays on PSG.
        frames[1].AddRange([
            (0x4010, 0x0F), (0x4012, 0x00), (0x4013, kickLenReg), (0x4015, 0x1F),
            (0x400C, 0x1E), (0x400E, 0x0A), (0x400F, 0xF8),
        ]);
        frames[3].Add((0x400C, 0x19));
        frames[5].Add((0x400C, 0x14));
        frames[7].Add((0x400C, 0x10));
        // Frame 16: DPCM kick + low decaying noise kick ($400E = 14, 880 Hz) on the same tick -> merged into DPCM kick.
        frames[16].AddRange([
            (0x4010, 0x0F), (0x4012, 0x00), (0x4013, kickLenReg), (0x4015, 0x0F), (0x4015, 0x1F),
            (0x400C, 0x1E), (0x400E, 0x0E), (0x400F, 0xF8),
        ]);
        frames[18].Add((0x400C, 0x18));
        frames[20].Add((0x400C, 0x13));
        frames[22].Add((0x400C, 0x10));

        var plain = TestVgm.Nes([.. frames.Select(f => f.ToArray())]);
        byte[] block = [0x67, 0x66, 0xC2, .. BitConverter.GetBytes((uint)(kickBytes.Length + 2)), 0x00, 0xC0, .. kickBytes];
        byte[] source = [.. plain[..0x100], .. block, .. plain[0x100..]];

        var kit = VgmConverter.Convert(source, SoundChip.MegaDriveYm2612, new ConversionOptions { MegaDriveDrums = MegaDriveDrums.Kit });

        var drums = kit.Report["md_drums"]!.AsObject();
        Assert.Equal(2, drums["kick"]!.GetValue<int>());
        Assert.Equal(1, drums["passthrough_noise"]!.GetValue<int>());
        Assert.Equal(1, drums["merged_noise"]!.GetValue<int>());

        var writes = TestVgm.AllWrites(kit.Vgm);
        Assert.Equal(2, writes.Count(w => w.Command == 0xE0)); // 2 DPCM kicks, no duplicate same-tick DAC seeks
        Assert.Contains(writes, w => w.Command == 0x50 && w.Sample == TestVgm.FrameSamples); // frame 1 noise snare preserved on PSG
        Assert.DoesNotContain(writes, w => w.Command == 0x50 && w.Sample >= 16 * TestVgm.FrameSamples && (w.Value & 0xF0) == 0xF0 && (w.Value & 0x0F) < 15);
    }

    [Fact]
    public void Procedural_dac_hit_crossing_loop_point_resyncs_pcm_bank_offset_at_loop()
    {
        // Trigger a decaying SN76489 kick at frame 1 (rings for ~135 ms = ~8 frames on CH6 DAC)
        // while the loop point sits right at frame 3 (~33 ms into the procedural kick).
        var frames = Enumerable.Range(0, 14).Select(_ => new List<int>()).ToArray();
        frames[1].AddRange([0xE6, 0xF1]);
        frames[3].Add(0xF5);
        frames[5].Add(0xFA);
        frames[7].Add(0xFF);

        var source = TestVgm.SnLooping(loopFrame: 3, [.. frames.Select(f => f.ToArray())]);
        var kit = VgmConverter.Convert(source, SoundChip.MegaDriveYm2612, new ConversionOptions { MegaDriveDrums = MegaDriveDrums.Kit });

        var loopSample = 3 * TestVgm.FrameSamples;
        Assert.Equal(loopSample, TestVgm.LoopSample(kit.Vgm));
        Assert.Equal(14 * TestVgm.FrameSamples, TestVgm.TotalSamples(kit.Vgm));
        Assert.Equal(1, kit.Report["md_drums"]!["kick"]!.GetValue<int>());
        Assert.Equal(1, kit.Report["dac"]!["samples"]!.GetValue<int>());
        Assert.Equal(1, kit.Report["dac"]!["hits"]!.GetValue<int>());

        // Because the single procedural kick started at frame 1 and crosses the loop marker at frame 3
        // (~1470 samples / 4 = 368 bytes into the kick), MdWriter must re-sync the PCM bank pointer
        // right at the loop point to the exact mid-sample continuation offset, not a second drum entry.
        var seeks = TestVgm.AllWrites(kit.Vgm).Where(w => w.Command == 0xE0).ToList();
        Assert.Equal(2, seeks.Count);
        Assert.Equal(TestVgm.FrameSamples, seeks[0].Sample);
        Assert.Equal(0, seeks[0].Value);
        Assert.Equal(loopSample, seeks[1].Sample);
        Assert.InRange(seeks[1].Value, 360, 375);
    }

    [Fact]
    public void Game_boy_noise_percussion_upgrades_to_mega_drive_kit_and_preserves_hat_stereo_panning()
    {
        // DMG CH4 noise:
        // Frame 0: low-rate decaying kick (NR43 = 0x71 -> 1024 Hz, NR42 = 0xF1 envelope down)
        // Frame 12: high-rate short closed hat (NR43 = 0x21 -> 65.5 kHz) panned left-only (NR51 = 0x80)
        // Frame 20: mid-rate decaying snare (NR43 = 0x51 -> 4096 Hz, NR42 = 0xE1 envelope down) panned center
        var frames = Enumerable.Range(0, 32).Select(_ => new List<(int, int)>()).ToArray();
        frames[0].AddRange([(0xFF26, 0x80), (0xFF24, 0x77), (0xFF25, 0x88), (0xFF21, 0xF1), (0xFF22, 0x71), (0xFF23, 0x80)]);
        frames[8].Add((0xFF21, 0x00));
        frames[12].AddRange([(0xFF25, 0x80), (0xFF21, 0xD0), (0xFF22, 0x21), (0xFF23, 0x80)]);
        frames[14].Add((0xFF21, 0x00));
        frames[20].AddRange([(0xFF25, 0x88), (0xFF21, 0xE1), (0xFF22, 0x51), (0xFF23, 0x80)]);
        frames[29].Add((0xFF21, 0x00));

        var source = TestVgm.Dmg([.. frames.Select(f => f.ToArray())]);
        var kit = VgmConverter.Convert(source, SoundChip.MegaDriveYm2612, new ConversionOptions { MegaDriveDrums = MegaDriveDrums.Kit });

        var drums = kit.Report["md_drums"]!.AsObject();
        Assert.Equal(1, drums["kick"]!.GetValue<int>());
        Assert.Equal(1, drums["snare"]!.GetValue<int>());
        Assert.Equal(1, drums["closed_hat"]!.GetValue<int>());
        Assert.Equal(0, drums["passthrough_noise"]!.GetValue<int>());

        // Left-only hi-hat panning reaches YM2612 CH4 (port 1, register 0xB4 -> 0x1B4 = 0x80).
        Assert.Contains(TestVgm.AllWrites(kit.Vgm), w => w.Command == 0x53 && w.Register == 0x1B4 && w.Value == 0x80);
    }

    [Fact]
    public void Kit_mode_leaves_mega_drive_melodic_fm_headroom_so_dac_drums_punch_over_the_mix()
    {
        var source = DemoSongs.DrumKit();
        var faithful = VgmConverter.Convert(source, SoundChip.MegaDriveYm2612, new ConversionOptions { MegaDriveDrums = MegaDriveDrums.Faithful });
        var kit = VgmConverter.Convert(source, SoundChip.MegaDriveYm2612, new ConversionOptions { MegaDriveDrums = MegaDriveDrums.Kit });

        static int MinActiveCarrierTl(byte[] vgm) =>
            TestVgm.AllWrites(vgm)
                .Where(w => w.Command == 0x52 && w.Register is 0x4C or 0x4D or 0x4E && w.Value < 127)
                .Min(w => w.Value);

        var faithfulMinTl = MinActiveCarrierTl(faithful.Vgm);
        var kitMinTl = MinActiveCarrierTl(kit.Vgm);

        Assert.True(faithfulMinTl <= 4, $"faithful melodic FM should stay near full scale, got TL={faithfulMinTl}");
        Assert.True(kitMinTl >= 12, $"kit melodic FM must leave YM2612 headroom over 8-bit DAC drums (TL >= 12), got TL={kitMinTl}");
        Assert.True(kitMinTl <= 24, $"kit melodic FM should stay audible in commercial MD range (TL <= 24), got TL={kitMinTl}");
    }

    private static double WaveformCorrelation(byte[] sourcePcm, double sourceRateHz, double[] decoded, double decodedRateHz)
    {
        var count = Math.Min(sourcePcm.Length, (int)(decoded.Length * sourceRateHz / decodedRateHz));
        double sumA = 0.0, sumB = 0.0;
        var a = new double[count];
        var b = new double[count];
        for (var i = 0; i < count; i++)
        {
            a[i] = (sourcePcm[i] - 128) / 128.0;
            var pos = i * (decodedRateHz / sourceRateHz);
            var lo = Math.Clamp((int)Math.Floor(pos), 0, decoded.Length - 1);
            var hi = Math.Min(lo + 1, decoded.Length - 1);
            b[i] = decoded[lo] + ((pos - lo) * (decoded[hi] - decoded[lo]));
            sumA += a[i];
            sumB += b[i];
        }

        var meanA = sumA / count;
        var meanB = sumB / count;
        double num = 0.0, denA = 0.0, denB = 0.0;
        for (var i = 0; i < count; i++)
        {
            var da = a[i] - meanA;
            var db = b[i] - meanB;
            num += da * db;
            denA += da * da;
            denB += db * db;
        }

        return num / Math.Sqrt(denA * denB);
    }

    private static (int FNum, int Block) EncodeFmFreq(double hz)
    {
        for (var block = 0; block <= 7; block++)
        {
            var fnum = Math.Round(hz * 144.0 * (1 << (21 - block)) / TestVgm.Ym2612Clock);
            if (fnum <= 2047)
            {
                return ((int)Math.Max(1, fnum), block);
            }
        }

        return (2047, 7);
    }

    private static byte[] SetupSimpleFmVoice(int channel, int fnum, int block, int tl, int releaseRate = 15)
    {
        var port = channel < 3 ? 0 : 1;
        var off = channel % 3;
        var keyCh = channel < 3 ? channel : channel + 1;
        var bytes = new List<byte>();
        bytes.AddRange(TestVgm.Ym(port, 0xB0 + off, 0x00)); // Alg 0
        bytes.AddRange(TestVgm.Ym(port, 0xB4 + off, 0xC0)); // L+R
        for (var op = 0; op < 4; op++)
        {
            var regOff = OpRegOffsets[op] + off;
            bytes.AddRange(TestVgm.Ym(port, 0x30 + regOff, 0x01));
            bytes.AddRange(TestVgm.Ym(port, 0x40 + regOff, op == 3 ? tl : 127));
            bytes.AddRange(TestVgm.Ym(port, 0x50 + regOff, 0x1F)); // AR=31
            bytes.AddRange(TestVgm.Ym(port, 0x60 + regOff, 0x00));
            bytes.AddRange(TestVgm.Ym(port, 0x70 + regOff, 0x00));
            bytes.AddRange(TestVgm.Ym(port, 0x80 + regOff, releaseRate & 0x0F));
        }

        bytes.AddRange(TestVgm.Ym(port, 0xA4 + off, (block << 3) | (fnum >> 8)));
        bytes.AddRange(TestVgm.Ym(port, 0xA0 + off, fnum & 0xFF));
        bytes.AddRange(TestVgm.Ym(0, 0x28, 0x80 | keyCh)); // key-on OP4
        return [.. bytes];
    }

    private static byte[] BuildSingleFmNote(
        int channel,
        int algorithm,
        int[] opTl,
        double freqHz,
        int frames,
        int carrierMul = 1,
        int pan = 0xC0,
        int feedback = 0)
    {
        var port = channel < 3 ? 0 : 1;
        var off = channel % 3;
        var keyCh = channel < 3 ? channel : channel + 1;
        var (fnum, block) = EncodeFmFreq(freqHz);

        var init = new List<byte>();
        init.AddRange(TestVgm.Ym(port, 0xB0 + off, ((feedback & 7) << 3) | (algorithm & 7)));
        init.AddRange(TestVgm.Ym(port, 0xB4 + off, pan));
        for (var op = 0; op < 4; op++)
        {
            var regOff = OpRegOffsets[op] + off;
            init.AddRange(TestVgm.Ym(port, 0x30 + regOff, carrierMul & 0x0F));
            init.AddRange(TestVgm.Ym(port, 0x40 + regOff, opTl[op] & 0x7F));
            init.AddRange(TestVgm.Ym(port, 0x50 + regOff, 0x1F)); // AR=31
            init.AddRange(TestVgm.Ym(port, 0x60 + regOff, 0x00));
            init.AddRange(TestVgm.Ym(port, 0x70 + regOff, 0x00));
            init.AddRange(TestVgm.Ym(port, 0x80 + regOff, 0x0F));
        }

        init.AddRange(TestVgm.Ym(port, 0xA4 + off, (block << 3) | (fnum >> 8)));
        init.AddRange(TestVgm.Ym(port, 0xA0 + off, fnum & 0xFF));
        init.AddRange(TestVgm.Ym(0, 0x28, 0xF0 | keyCh)); // key-on all 4 operators

        var allFrames = new byte[frames][];
        allFrames[0] = [.. init];
        for (var i = 1; i < frames; i++)
        {
            allFrames[i] = [];
        }

        return TestVgm.Md(allFrames);
    }

    [Fact]
    public void Raw_direct_2a_dac_hits_with_z80_bus_stall_and_tail_trim_deduplicate_into_one_sample()
    {
        // Mimics a SoulRipper Mega Drive rip: no 0x67 PCM bank and no 0xE0 seeks, only raw 0x52 0x2A
        // writes spaced with 0x70-0x7F/0x61 sub-frame waits, idle neutral 0x80 bytes, a brief 68k
        // Z80-BUSREQ stall mid-hit, a slightly trimmed tail, and an early hit choked by a snare.
        var kick = TestVgm.SyntheticKickPcm(rateHz: 8820, length: 500);
        var snare = TestVgm.SyntheticSnarePcm(seed: 42, length: 400);

        var stream = new List<byte>();
        stream.AddRange(TestVgm.Ym(0, 0x2B, 0x80)); // DAC enable
        stream.AddRange(TestVgm.Ym(1, 0xB6, 0xC0)); // CH6 L+R

        // Idle neutral 0x80 writes before the first drum must not open a bogus burst.
        AppendRawDac(stream, Enumerable.Repeat((byte)0x80, 40).ToArray(), waitSamples: 5);
        AppendWait(stream, 1000);

        // Hit 1: full 500-byte kick at 8820 Hz (wait 5).
        AppendRawDac(stream, kick, waitSamples: 5);
        AppendWait(stream, 1500);

        // Hit 2: same kick interrupted mid-way by a 200-sample (~4.5 ms) 68k BUSREQ stall.
        AppendRawDac(stream, kick, waitSamples: 5, stallAtIndex: 200, stallSamples: 200);
        AppendWait(stream, 1500);

        // Hit 3: same kick with a slightly trimmed tail (460 bytes = 92% of full length).
        AppendRawDac(stream, kick[..460], waitSamples: 5);
        AppendWait(stream, 1500);

        // Hit 4: same kick choked early at 220 bytes, followed 10.5 ms later by a distinct snare.
        AppendRawDac(stream, kick[..220], waitSamples: 5);
        AppendWait(stream, 460); // > 10 ms burst gap, < 25 ms choke window
        AppendRawDac(stream, snare, waitSamples: 5);
        AppendWait(stream, 1500);

        var source = BuildRawMdVgm(stream, ymClock: 7670454, psgClock: 3579545, rateHz: 60);

        var analyzed = VgmConverter.AnalyzeDpcm(source);
        Assert.Equal(2, analyzed.Count);
        Assert.Equal(DpcmRole.Kick, analyzed[0].Role);
        Assert.NotEqual(analyzed[0].Address, analyzed[1].Address);
        Assert.True(analyzed[1].Role is DpcmRole.Snare or DpcmRole.Hat);

        var toNes = VgmConverter.Convert(source, SoundChip.Nes2A03);
        Assert.False(toNes.IsSilent);
        Assert.Equal(2, TestVgm.NesDmcBlocks(toNes.Vgm).Count);
        var dmc = toNes.Report["dmc"]!.AsObject();
        Assert.Equal(2, dmc["samples"]!.GetValue<int>());
        Assert.Equal(5, dmc["hits"]!.GetValue<int>());
        Assert.Equal(0, dmc["dropped_overflow"]!.GetValue<int>());

        var toGb = VgmConverter.Convert(source, SoundChip.GameBoyDmg, new ConversionOptions { Dpcm = DpcmStrategy.Safe });
        Assert.False(toGb.IsSilent);
        var gbDpcm = toGb.Report["dpcm"]!.AsObject();
        Assert.Equal(2, gbDpcm["samples"]!.AsArray().Count);
        Assert.Equal(5, gbDpcm["placed"]!.GetValue<int>());
    }

    [Fact]
    public void Raw_direct_2a_dac_sample_played_at_multiple_rates_groups_under_one_address()
    {
        // A sustained periodic bass sample played via raw 0x52 0x2A writes at three distinct playback
        // rates (with slight length variation) must share one synthetic address so song-context
        // analysis recognizes it as a melodic instrument.
        var bass = new byte[1200];
        for (var i = 0; i < bass.Length; i++)
        {
            var env = 0.4 + (0.6 * Math.Exp(-i / 900.0));
            var wave = Math.Sin(2.0 * Math.PI * 110.0 * i / 8820.0)
                + (0.35 * Math.Sin(4.0 * Math.PI * 110.0 * i / 8820.0));
            bass[i] = (byte)Math.Clamp(128 + (int)Math.Round(wave * env * 85.0), 0, 255);
        }

        var stream = new List<byte>();
        stream.AddRange(TestVgm.Ym(0, 0x2B, 0x80));
        stream.AddRange(TestVgm.Ym(1, 0xB6, 0xC0));
        AppendRawDac(stream, bass, waitSamples: 4);       // 11025 Hz
        AppendWait(stream, 1000);
        AppendRawDac(stream, bass[..1150], waitSamples: 5); // 8820 Hz (slightly shorter)
        AppendWait(stream, 1000);
        AppendRawDac(stream, bass[..1100], waitSamples: 6); // 7350 Hz (slightly shorter)
        AppendWait(stream, 1000);

        var source = BuildRawMdVgm(stream, ymClock: 7670454, psgClock: 3579545, rateHz: 60);

        var analyzed = VgmConverter.AnalyzeDpcm(source);
        Assert.Equal(3, analyzed.Count);
        Assert.Single(analyzed.Select(sample => sample.Address).Distinct());
        Assert.All(analyzed, sample => Assert.Equal(DpcmRole.Tonal, sample.Role));
    }

    [Fact]
    public void Pal_mega_drive_log_uses_50hz_header_rate_by_default_and_respects_explicit_tick_hz()
    {
        const double palYmClock = 7600489.0;
        const int palPsgClock = 3546893;
        var (fnum, block) = EncodeFmFreq(440.0, palYmClock);

        var stream = new List<byte>();
        stream.AddRange(SetupSimpleFmVoice(0, fnum, block, tl: 2));
        for (var frame = 0; frame < 6; frame++)
        {
            AppendWait(stream, 887); // ~49.70 Hz PAL Mega Drive frame wait (SoulRipper format)
        }

        var source = BuildRawMdVgm(stream, ymClock: (uint)palYmClock, psgClock: palPsgClock, rateHz: 50);

        var auto = VgmConverter.Convert(source, SoundChip.Nes2A03);
        Assert.Equal(50.0, auto.Report["settings"]!["tick_hz"]!.GetValue<double>());
        Assert.Equal(50u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(auto.Vgm.AsSpan(0x24)));
        var played = ScoreDecoder.Decode(SoundChip.Nes2A03, auto.Vgm)[2][0];
        Assert.True(played.Playing);
        var cents = Math.Abs(1200.0 * Math.Log2(played.Hz / 440.0));
        Assert.True(cents < 15.0, $"PAL Mega Drive 440 Hz landed at {played.Hz:0.0} Hz ({cents:0.1} cents off)");

        var forced = VgmConverter.Convert(source, SoundChip.Nes2A03, new ConversionOptions { TickHz = 60.0 });
        Assert.Equal(60.0, forced.Report["settings"]!["tick_hz"]!.GetValue<double>());
        Assert.Equal(60u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(forced.Vgm.AsSpan(0x24)));
    }

    [Fact]
    public void High_ratio_slow_to_fast_raw_dac_jump_splits_on_the_exact_boundary_and_deduplicates_repeats()
    {
        // Slow 5512.5 Hz hit (step 8, 300 bytes) immediately followed by a fast 22050 Hz hit
        // (step 2, 400 bytes) with no pause or 0xE0 seek, then the same fast hit played standalone.
        // Splitting on the exact boundary keeps the fast hit's leading bytes clean so it deduplicates.
        var slowKick = TestVgm.SyntheticKickPcm(rateHz: 5512.5, length: 300);
        var fastSnare = TestVgm.SyntheticSnarePcm(seed: 13, length: 400);

        var stream = new List<byte>();
        stream.AddRange(TestVgm.Ym(0, 0x2B, 0x80));
        stream.AddRange(TestVgm.Ym(1, 0xB6, 0xC0));
        AppendRawDac(stream, slowKick, waitSamples: 8);
        AppendRawDac(stream, fastSnare, waitSamples: 2);
        AppendWait(stream, 1500);
        AppendRawDac(stream, fastSnare, waitSamples: 2);
        AppendWait(stream, 1500);

        var source = BuildRawMdVgm(stream, ymClock: 7670454, psgClock: 3579545, rateHz: 60);

        var analyzed = VgmConverter.AnalyzeDpcm(source);
        Assert.Equal(2, analyzed.Count);
        Assert.Equal(300, analyzed[0].Length);
        Assert.Equal(400, analyzed[1].Length);

        var toNes = VgmConverter.Convert(source, SoundChip.Nes2A03);
        var dmc = toNes.Report["dmc"]!.AsObject();
        Assert.Equal(2, dmc["samples"]!.GetValue<int>());
        Assert.Equal(3, dmc["hits"]!.GetValue<int>());
    }

    private static (int FNum, int Block) EncodeFmFreq(double hz, double clockHz)
    {
        for (var block = 0; block <= 7; block++)
        {
            var fnum = Math.Round(hz * 144.0 * (1 << (21 - block)) / clockHz);
            if (fnum <= 2047)
            {
                return ((int)Math.Max(1, fnum), block);
            }
        }

        return (2047, 7);
    }

    private static void AppendRawDac(List<byte> target, byte[] pcm, int waitSamples, int stallAtIndex = -1, int stallSamples = 0)
    {
        for (var i = 0; i < pcm.Length; i++)
        {
            target.AddRange(TestVgm.Ym(0, 0x2A, pcm[i]));
            var wait = i == stallAtIndex ? stallSamples : waitSamples;
            AppendWait(target, wait);
        }
    }

    private static void AppendWait(List<byte> target, int samples)
    {
        if (samples <= 0)
        {
            return;
        }

        if (samples <= 16)
        {
            target.Add((byte)(0x70 + samples - 1));
            return;
        }

        while (samples > 0)
        {
            var chunk = Math.Min(samples, 65535);
            target.Add(0x61);
            target.Add((byte)(chunk & 0xFF));
            target.Add((byte)(chunk >> 8));
            samples -= chunk;
        }
    }

    private static byte[] BuildRawMdVgm(List<byte> commands, uint ymClock, uint psgClock, uint rateHz)
    {
        var body = new List<byte>(commands) { 0x66 };
        var header = new byte[0x100];
        "Vgm "u8.CopyTo(header);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x04), (uint)(header.Length + body.Count - 4));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x08), 0x161);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x0C), psgClock);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x24), rateHz);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x28), 0x0009);
        header[0x2A] = 16;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x2C), ymClock);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x34), 0x100 - 0x34);
        return [.. header, .. body];
    }
}
