using SoulConverter.Dmg;
using SoulConverter.Model;
using SoulConverter.Sn;
using SoulConverter.Vgm;

namespace SoulConverter.Md;

/// <summary>
/// Transcription-oriented Sega Mega Drive (YM2612 + companion SN76489) model. Replays port 0/1 FM
/// register writes, per-operator ADSR envelopes, channel 3 special mode, channel 6 DAC sample
/// bursts, and companion PSG writes onto a fixed tick grid, producing a multi-voice
/// <see cref="MusicalTimeline"/> (6 FM voices + 3 PSG tones + optional CH3 special voices + PSG
/// noise + DAC sample events).
/// </summary>
internal sealed class Ym2612
{
    public const int ChannelCount = 6;
    public const int OperatorsPerChannel = 4;

    // Carrier bitmasks (bit 0 = S1/OP1, bit 1 = S2/OP2, bit 2 = S3/OP3, bit 3 = S4/OP4) for algorithms 0-7.
    public static readonly int[] AlgorithmCarrierMasks =
    [
        0b1000, // 0: S1 -> S2 -> S3 -> S4
        0b1000, // 1: (S1 + S2) -> S3 -> S4
        0b1000, // 2: (S1 + (S2 -> S3)) -> S4
        0b1000, // 3: ((S1 -> S2) + S3) -> S4
        0b1010, // 4: (S1 -> S2) + (S3 -> S4)
        0b1110, // 5: S1 -> (S2 + S3 + S4)
        0b1110, // 6: (S1 -> S2) + S3 + S4
        0b1111, // 7: S1 + S2 + S3 + S4
    ];

    // Direct modulator bitmasks feeding at least one carrier, for brightness estimation.
    public static readonly int[] AlgorithmModulatorMasks =
    [
        0b0100, // 0: S3 -> S4
        0b0100, // 1: S3 -> S4
        0b0101, // 2: S1, S3 -> S4
        0b0110, // 3: S2, S3 -> S4
        0b0101, // 4: S1 -> S2, S3 -> S4
        0b0001, // 5: S1 -> S2, S3, S4
        0b0001, // 6: S1 -> S2
        0b0000, // 7: none (additive)
    ];

    // Register slot index ((reg >> 2) & 3) -> operator index (0=S1, 1=S2, 2=S3, 3=S4).
    // On YM2612, register order is +0=S1, +4=S3, +8=S2, +C=S4.
    public static readonly int[] RegisterSlotToOp = [0, 2, 1, 3];
    public static readonly int[] OpToRegisterOffset = [0x00, 0x08, 0x04, 0x0C];

    private const double AudibleAmplitudeThreshold = 0.015; // ~-36.5 dB
    private const double MaxEgAttenuation = 1023.0;
    private const int DacBurstGapSamples = 441; // 10 ms silence splits consecutive DAC hits
    private const int DacChokeGapSamples = 1102; // 25 ms: a shorter prefix followed immediately by another hit was choked
    private const int MinDacBurstSamples = 8;
    private const int MinPrefixMatchSamples = 16;
    private const double CanonicalTailLengthRatio = 0.85;

    private readonly double clockHz;
    private readonly double egRateHz;
    private readonly FmChannel[] channels = [.. Enumerable.Range(0, ChannelCount).Select(_ => new FmChannel())];
    private readonly SnPsg psg;
    private bool ch3SpecialMode;
    private bool ch3SpecialEverUsed;
    private bool dacEnabled;

    private Ym2612(double clockHz, double psgClockHz)
    {
        this.clockHz = clockHz;
        egRateHz = clockHz / 432.0; // clock / 144 FM samples / 3 EG prescaler
        psg = new SnPsg(psgClockHz);
    }

    /// <summary>Base channel frequency in Hz before operator MUL.</summary>
    public static double BaseFrequency(int fnum, int block, double clockHz) =>
        fnum <= 0 ? 0.0 : fnum * clockHz / (144.0 * (1 << (21 - Math.Clamp(block, 0, 7))));

    public static double MultiplierFactor(int mul) => mul == 0 ? 0.5 : mul;

    /// <summary>Encodes a frequency in Hz as YM2612 (F-Number, Block) for MUL=1, maximising 11-bit resolution.</summary>
    public static (int FNum, int Block) EncodeFrequency(double frequencyHz, double clockHz)
    {
        if (frequencyHz <= 0.0)
        {
            return (0, 0);
        }

        // Start from block 0 (highest possible F-Number) and step up octaves until F-Number fits in 11 bits.
        for (var block = 0; block <= 7; block++)
        {
            var fnum = Math.Round(frequencyHz * 144.0 * (1 << (21 - block)) / clockHz);
            if (fnum <= 2047.0)
            {
                return ((int)Math.Clamp(fnum, 1, 2047), block);
            }
        }

        return (2047, 7);
    }

    /// <summary>Converts 10-bit EG+TL attenuation (0..1023, 0.09375 dB/step) to linear amplitude (0..1).</summary>
    public static double AttenuationToLinear(double atten10Bit) =>
        atten10Bit >= 1020.0 ? 0.0 : Math.Pow(10.0, -(atten10Bit * 0.09375) / 20.0);

    /// <summary>Converts linear amplitude (0..1) to YM2612 TL (0..127, 0.75 dB/step).</summary>
    public static int LinearToTotalLevel(double linear) =>
        linear <= 0.0 ? 127 : Math.Clamp((int)Math.Round(-20.0 * Math.Log10(Math.Min(linear, 1.0)) / 0.75), 0, 127);

    /// <summary>Average 10-bit attenuation increment per EG clock tick for an effective 6-bit YM2612 rate (0..63).</summary>
    public static double EgRateStepsPerTick(int effectiveRate)
    {
        if (effectiveRate <= 3)
        {
            return 0.0;
        }

        var r = Math.Min(63, effectiveRate);
        if (r >= 60)
        {
            return 8.0;
        }

        if (r >= 48)
        {
            var baseStep = 1 << ((r - 48) >> 2);
            var frac = (r & 3) switch
            {
                0 => 1.0,
                1 => 1.25,
                2 => 1.5,
                _ => 1.75,
            };
            return baseStep * frac;
        }

        var shift = 11 - (r >> 2);
        var avgInc = (r & 3) switch
        {
            0 => 0.5,
            1 => 0.625,
            2 => 0.75,
            _ => 0.875,
        };
        return avgInc / (1 << shift);
    }

    /// <summary>Replays a Mega Drive (YM2612 + optional SN76489) log into a multi-voice musical timeline.</summary>
    public static MusicalTimeline Replay(VgmLog log, double tickHz)
    {
        if (!(tickHz > 0))
        {
            throw new ArgumentOutOfRangeException(nameof(tickHz), tickHz, "The tick rate must be positive.");
        }

        var psgClock = log.SecondaryClockHz > 0 ? log.SecondaryClockHz : VgmWriter.SnClockHz;
        var chip = new Ym2612(log.ClockHz, psgClock);
        var samplesPerTick = VgmLog.SampleRate / tickHz;
        var tickCount = Math.Max(1, (int)Math.Ceiling(log.TotalSamples / samplesPerTick));

        // Pre-scan channel 3 special mode usage so every frame has a uniform voice slot layout.
        // On real YM2612 hardware, any non-zero value in bits 7-6 of 0x27 enables per-operator CH3 frequencies.
        chip.ch3SpecialEverUsed = log.Writes.Any(write => write.Register == 0x27 && (write.Value & 0xC0) != 0);

        // Extract triggered 8-bit PCM sample bursts from channel 6 DAC writes.
        var (dacBursts, pcmSamples) = ExtractDacBursts(log.Writes, samplesPerTick, tickCount);
        var burstByStartTick = new Dictionary<int, DacBurst>();
        foreach (var burst in dacBursts)
        {
            burstByStartTick.TryAdd(burst.StartTick, burst);
        }

        var frames = new List<MusicalFrame>(tickCount);
        var writes = log.Writes;
        var writeIndex = 0;
        var currentSample = 0;
        DacBurst? activeBurst = null;

        for (var index = 0; index < tickCount; index++)
        {
            var targetSample = (int)Math.Round(index * samplesPerTick);
            while (writeIndex < writes.Count && writes[writeIndex].Sample <= targetSample)
            {
                var write = writes[writeIndex++];
                if (write.Sample > currentSample)
                {
                    chip.AdvanceSamples(write.Sample - currentSample);
                    currentSample = write.Sample;
                }

                chip.ApplyWrite(write.Register, write.Value);
            }

            if (targetSample > currentSample)
            {
                chip.AdvanceSamples(targetSample - currentSample);
                currentSample = targetSample;
            }

            var dacStarted = false;
            if (burstByStartTick.TryGetValue(index, out var startedBurst))
            {
                activeBurst = startedBurst;
                dacStarted = true;
            }
            else if (activeBurst is not null && index > activeBurst.EndTick)
            {
                activeBurst = null;
            }

            var dmcVoice = activeBurst is not null
                ? new SampleVoice(
                    Playing: true,
                    Sample: activeBurst.Ref,
                    Started: dacStarted,
                    ElapsedSeconds: Math.Max(0.0, (targetSample - activeBurst.StartSample) / (double)VgmLog.SampleRate),
                    PanLeft: chip.channels[5].PanLeft,
                    PanRight: chip.channels[5].PanRight)
                : default;

            frames.Add(chip.Snapshot(index, targetSample, dmcVoice));
        }

        return new MusicalTimeline
        {
            Log = log,
            TickHz = tickHz,
            Frames = frames,
            OnGrid = true,
            LoopFrame = log.LoopSample is { } loop ? Math.Min(tickCount - 1, (int)Math.Round(loop / samplesPerTick)) : null,
            TotalSamples = log.TotalSamples,
            PcmSamples = pcmSamples.Count > 0 ? pcmSamples : null,
        };
    }

    private void AdvanceSamples(int sampleCount)
    {
        if (sampleCount <= 0)
        {
            return;
        }

        var deltaEgTicks = sampleCount * (egRateHz / VgmLog.SampleRate);
        foreach (var channel in channels)
        {
            channel.AdvanceEnvelopes(deltaEgTicks);
        }
    }

    private void ApplyWrite(int register, int value)
    {
        if (register == VgmLogReader.MdPsgDataRegister)
        {
            psg.Write(value);
            return;
        }

        if (register == VgmLogReader.MdPsgStereoRegister)
        {
            psg.WriteStereo(value);
            return;
        }

        if (register == VgmLogReader.MdPcmSeekRegister)
        {
            return;
        }

        var port = (register & VgmLogReader.MdPort1Offset) != 0 ? 1 : 0;
        var reg = register & 0xFF;

        if (port == 0)
        {
            switch (reg)
            {
                case 0x27:
                    ch3SpecialMode = (value & 0xC0) != 0;
                    return;
                case 0x28:
                    ApplyKeyOnOff(value);
                    return;
                case 0x2A:
                    return;
                case 0x2B:
                    dacEnabled = (value & 0x80) != 0;
                    return;
                // Channel 3 special mode per-operator frequencies: A9/AD=OP1, AA/AE=OP2, A8/AC=OP3.
                case 0xAD:
                    channels[2].OpFreqLatch[0] = value;
                    return;
                case 0xA9:
                    channels[2].CommitOpFrequency(0, value);
                    return;
                case 0xAE:
                    channels[2].OpFreqLatch[1] = value;
                    return;
                case 0xAA:
                    channels[2].CommitOpFrequency(1, value);
                    return;
                case 0xAC:
                    channels[2].OpFreqLatch[2] = value;
                    return;
                case 0xA8:
                    channels[2].CommitOpFrequency(2, value);
                    return;
            }
        }

        var chOffset = reg & 0x03;
        if (chOffset == 3)
        {
            return;
        }

        var chIndex = (port * 3) + chOffset;
        var ch = channels[chIndex];

        if (reg is >= 0x30 and <= 0x9F)
        {
            var opIndex = RegisterSlotToOp[(reg >> 2) & 0x03];
            ch.WriteOperator(reg & 0xF0, opIndex, value);
            return;
        }

        switch (reg & 0xFC)
        {
            case 0xA4:
                ch.FreqLatch = value;
                if (chIndex == 2)
                {
                    ch.OpFreqLatch[3] = value;
                }

                break;
            case 0xA0:
                ch.CommitFrequency(value);
                if (chIndex == 2)
                {
                    ch.CommitOpFrequency(3, value);
                }

                break;
            case 0xB0:
                ch.Feedback = (value >> 3) & 0x07;
                ch.Algorithm = value & 0x07;
                ch.Addressed = true;
                break;
            case 0xB4:
                ch.PanLeft = (value & 0x80) != 0;
                ch.PanRight = (value & 0x40) != 0;
                ch.Addressed = true;
                break;
        }
    }

    private void ApplyKeyOnOff(int value)
    {
        var raw = value & 0x07;
        var chIndex = raw switch
        {
            0 or 1 or 2 => raw,
            4 or 5 or 6 => raw - 1,
            _ => -1,
        };
        if (chIndex < 0)
        {
            return;
        }

        var mask = (value >> 4) & 0x0F;
        channels[chIndex].SetKeyOnMask(mask);
    }

    private MusicalFrame Snapshot(int index, int sample, SampleVoice dmcVoice)
    {
        var psgFrame = psg.Snapshot(index, sample);
        var totalSlots = ch3SpecialEverUsed ? 12 : 9;
        var allTones = new ToneVoice[totalSlots];
        var split = psgFrame.StereoSplit;

        for (var ch = 0; ch < ChannelCount; ch++)
        {
            if (ch == 5 && dacEnabled)
            {
                allTones[ch] = new ToneVoice(Playing: false, Addressed: channels[ch].Addressed, Timbre: Timbre.Fm, VoiceId: ch);
                channels[ch].ClearRetrigger();
                continue;
            }

            if (ch == 2 && ch3SpecialMode && ch3SpecialEverUsed)
            {
                var (primary, extras) = SnapshotCh3Special(channels[2]);
                allTones[2] = primary;
                allTones[9] = extras[0];
                allTones[10] = extras[1];
                allTones[11] = extras[2];
                split |= primary.Playing && primary.IsOneSided;
                foreach (var extra in extras)
                {
                    split |= extra.Playing && extra.IsOneSided;
                }
            }
            else
            {
                var voice = SnapshotChannel(channels[ch], ch);
                allTones[ch] = voice;
                split |= voice.Playing && voice.IsOneSided;
                if (ch == 2 && ch3SpecialEverUsed)
                {
                    allTones[9] = new ToneVoice(Addressed: false, Timbre: Timbre.Fm, VoiceId: 9);
                    allTones[10] = new ToneVoice(Addressed: false, Timbre: Timbre.Fm, VoiceId: 10);
                    allTones[11] = new ToneVoice(Addressed: false, Timbre: Timbre.Fm, VoiceId: 11);
                }
            }

            channels[ch].ClearRetrigger();
        }

        // Append companion SN76489 tones as voices 6, 7, 8.
        allTones[6] = psgFrame.Tone1 with { VoiceId = 6 };
        allTones[7] = psgFrame.Tone2 with { VoiceId = 7 };
        allTones[8] = psgFrame.Tone3 with { VoiceId = 8 };

        return new MusicalFrame
        {
            Index = index,
            Sample = sample,
            Tone1 = allTones[0],
            Tone2 = allTones[1],
            Tone3 = allTones[2],
            AllTones = allTones,
            Noise = psgFrame.Noise,
            Dmc = dmcVoice,
            StereoSplit = split,
        };
    }

    private ToneVoice SnapshotChannel(FmChannel ch, int voiceId)
    {
        var routed = ch.PanLeft || ch.PanRight;
        if (!routed)
        {
            return new ToneVoice(
                Playing: false,
                Timbre: Timbre.Fm,
                Addressed: ch.Addressed,
                PanLeft: false,
                PanRight: false,
                VoiceId: voiceId);
        }

        var carrierMask = AlgorithmCarrierMasks[ch.Algorithm];
        var ampSum = 0.0;
        var maxCarrierAmp = 0.0;
        var anyCarrierKeyed = false;

        Span<double> carrierAmps = stackalloc double[OperatorsPerChannel];
        for (var op = 0; op < OperatorsPerChannel; op++)
        {
            if ((carrierMask & (1 << op)) == 0)
            {
                continue;
            }

            var amp = ch.Operators[op].LinearOutput();
            carrierAmps[op] = amp;
            ampSum += amp;
            if (amp > maxCarrierAmp)
            {
                maxCarrierAmp = amp;
            }

            anyCarrierKeyed |= ch.Operators[op].KeyOn;
        }

        var totalAmp = Math.Clamp(ampSum, 0.0, 1.0);
        var baseFreq = BaseFrequency(ch.FNum, ch.Block, clockHz);

        // Fundamental pitch: among carriers within 12 dB (0.25x amplitude) of the loudest carrier,
        // take the lowest MUL so harmonic-stacking patches (e.g. Alg 4/7) track the fundamental.
        var bestMul = double.PositiveInfinity;
        for (var op = 0; op < OperatorsPerChannel; op++)
        {
            if ((carrierMask & (1 << op)) == 0)
            {
                continue;
            }

            if (carrierAmps[op] >= maxCarrierAmp * 0.25 && carrierAmps[op] > 0.0)
            {
                bestMul = Math.Min(bestMul, MultiplierFactor(ch.Operators[op].Mul));
            }
        }

        if (double.IsPositiveInfinity(bestMul))
        {
            bestMul = 1.0;
        }

        var freqHz = baseFreq * bestMul;
        var playing = totalAmp >= AudibleAmplitudeThreshold && freqHz > 0.0;
        var volume = playing ? Math.Clamp((int)Math.Round(totalAmp * 15.0), 1, 15) : 0;
        var brightness = EstimateBrightness(ch);
        var duty = BrightnessToDuty(brightness);

        return new ToneVoice(
            Playing: playing,
            FrequencyHz: playing ? freqHz : 0.0,
            Volume: volume,
            Duty: duty,
            Timbre: Timbre.Fm,
            Retriggered: ch.Retriggered && playing,
            Addressed: ch.Addressed,
            Amplitude: playing ? totalAmp : 0.0,
            PanLeft: ch.PanLeft,
            PanRight: ch.PanRight,
            Brightness: brightness,
            InRelease: playing && !anyCarrierKeyed,
            VoiceId: voiceId);
    }

    private (ToneVoice Primary, ToneVoice[] Extras) SnapshotCh3Special(FmChannel ch)
    {
        var carrierMask = AlgorithmCarrierMasks[ch.Algorithm];
        var routed = ch.PanLeft || ch.PanRight;
        var brightness = EstimateBrightness(ch);
        var duty = BrightnessToDuty(brightness);

        // Collect frequencies of active carriers to see if operators carry distinct pitches.
        var activeCarriers = new List<(int Op, double Freq, double Amp, bool KeyOn)>();
        if (routed)
        {
            for (var op = 0; op < OperatorsPerChannel; op++)
            {
                if ((carrierMask & (1 << op)) == 0)
                {
                    continue;
                }

                var amp = ch.Operators[op].LinearOutput();
                var freq = BaseFrequency(ch.OpFNum[op], ch.OpBlock[op], clockHz) * MultiplierFactor(ch.Operators[op].Mul);
                if (amp >= AudibleAmplitudeThreshold && freq > 0.0)
                {
                    activeCarriers.Add((op, freq, amp, ch.Operators[op].KeyOn));
                }
            }
        }

        // If 0 or 1 carrier sounds, or all carriers share essentially the same pitch, treat as one voice
        // using the active carrier's own per-operator frequency (not A2/A6, which belongs only to OP4).
        var distinctPitches = activeCarriers.Count > 1 && activeCarriers.Any(item =>
            Math.Abs(1200.0 * Math.Log2(item.Freq / activeCarriers[0].Freq)) > 50.0);

        if (!distinctPitches)
        {
            ToneVoice single;
            if (activeCarriers.Count == 0)
            {
                single = new ToneVoice(Playing: false, Timbre: Timbre.Fm, Addressed: ch.Addressed, PanLeft: ch.PanLeft, PanRight: ch.PanRight, VoiceId: 2);
            }
            else
            {
                var amp = Math.Clamp(activeCarriers.Sum(item => item.Amp), 0.0, 1.0);
                var freq = activeCarriers.Min(item => item.Freq);
                var anyKeyed = activeCarriers.Any(item => item.KeyOn);
                var anyRetrig = activeCarriers.Any(item => ch.OpRetriggered[item.Op]);
                single = new ToneVoice(
                    Playing: true,
                    FrequencyHz: freq,
                    Volume: Math.Clamp((int)Math.Round(amp * 15.0), 1, 15),
                    Duty: duty,
                    Timbre: Timbre.Fm,
                    Retriggered: anyRetrig,
                    Addressed: ch.Addressed,
                    Amplitude: amp,
                    PanLeft: ch.PanLeft,
                    PanRight: ch.PanRight,
                    Brightness: brightness,
                    InRelease: !anyKeyed,
                    VoiceId: 2);
            }

            return (single,
            [
                new ToneVoice(Addressed: false, Timbre: Timbre.Fm, VoiceId: 9),
                new ToneVoice(Addressed: false, Timbre: Timbre.Fm, VoiceId: 10),
                new ToneVoice(Addressed: false, Timbre: Timbre.Fm, VoiceId: 11),
            ]);
        }

        // Slot 2 gets OP4 (if sounding), slots 9/10/11 get OP1/OP2/OP3 respectively.
        ToneVoice ForOp(int op, int voiceId)
        {
            var match = activeCarriers.FirstOrDefault(item => item.Op == op);
            if (match.Amp < AudibleAmplitudeThreshold)
            {
                return new ToneVoice(Playing: false, Timbre: Timbre.Fm, Addressed: ch.Addressed, PanLeft: ch.PanLeft, PanRight: ch.PanRight, VoiceId: voiceId);
            }

            var amp = Math.Clamp(match.Amp, 0.0, 1.0);
            return new ToneVoice(
                Playing: true,
                FrequencyHz: match.Freq,
                Volume: Math.Clamp((int)Math.Round(amp * 15.0), 1, 15),
                Duty: duty,
                Timbre: Timbre.Fm,
                Retriggered: ch.OpRetriggered[op],
                Addressed: ch.Addressed,
                Amplitude: amp,
                PanLeft: ch.PanLeft,
                PanRight: ch.PanRight,
                Brightness: brightness,
                InRelease: !match.KeyOn,
                VoiceId: voiceId);
        }

        return (ForOp(3, 2), [ForOp(0, 9), ForOp(1, 10), ForOp(2, 11)]);
    }

    private static double EstimateBrightness(FmChannel ch)
    {
        var modMask = AlgorithmModulatorMasks[ch.Algorithm];
        var maxMod = 0.0;
        for (var op = 0; op < OperatorsPerChannel; op++)
        {
            if ((modMask & (1 << op)) != 0)
            {
                maxMod = Math.Max(maxMod, ch.Operators[op].LinearOutput());
            }
        }

        // OP1 self-feedback adds harmonics whenever OP1 is active.
        var op1Amp = ch.Operators[0].LinearOutput();
        var fbBoost = op1Amp > 0.05 ? (ch.Feedback / 24.0) * Math.Min(1.0, op1Amp * 2.0) : 0.0;
        return Math.Clamp(maxMod + fbBoost, 0.0, 1.0);
    }

    private static int BrightnessToDuty(double brightness) => brightness switch
    {
        >= 0.45 => 0, // 12.5% pulse: bright / brassy FM
        >= 0.14 => 1, // 25% pulse: rich FM
        _ => 2,       // 50% square: clean / warm FM
    };

    private static (List<DacBurst> Bursts, Dictionary<SampleRef, DecodedSample> Samples) ExtractDacBursts(
        List<RegisterWrite> writes,
        double samplesPerTick,
        int tickCount)
    {
        var rawBursts = new List<(int? SeekOffset, List<(int Sample, byte Value)> Points)>();
        var dacOn = false;
        int? pendingSeek = null;
        int? currentSeek = null;
        List<(int Sample, byte Value)>? current = null;
        var lastDacSample = -1;
        var silentSinceSample = -1;

        void Flush()
        {
            if (current is { Count: >= MinDacBurstSamples })
            {
                // Trim leading and trailing neutral 0x80 silence (from continuous-DAC drivers).
                var first = 0;
                while (first < current.Count && Math.Abs(current[first].Value - 128) <= 2)
                {
                    first++;
                }

                var last = current.Count - 1;
                while (last >= first && Math.Abs(current[last].Value - 128) <= 2)
                {
                    last--;
                }

                if (last - first + 1 >= MinDacBurstSamples)
                {
                    rawBursts.Add((currentSeek, current.GetRange(first, last - first + 1)));
                }
            }

            current = null;
            currentSeek = null;
            silentSinceSample = -1;
        }

        foreach (var write in writes)
        {
            if (write.Register == 0x2B)
            {
                var next = (write.Value & 0x80) != 0;
                if (next != dacOn)
                {
                    Flush();
                    dacOn = next;
                }
            }
            else if (write.Register == VgmLogReader.MdPcmSeekRegister)
            {
                Flush();
                pendingSeek = write.Value;
            }
            else if (write.Register == 0x2A && dacOn)
            {
                var isNeutral = Math.Abs(write.Value - 128) <= 2;
                if (current is null)
                {
                    if (isNeutral)
                    {
                        lastDacSample = write.Sample;
                        continue;
                    }

                    current = [];
                    currentSeek = pendingSeek;
                    pendingSeek = null;
                    silentSinceSample = -1;
                }
                else if (lastDacSample >= 0 && write.Sample - lastDacSample >= DacBurstGapSamples)
                {
                    Flush();
                    if (isNeutral)
                    {
                        lastDacSample = write.Sample;
                        continue;
                    }

                    current = [];
                    currentSeek = pendingSeek;
                    pendingSeek = null;
                    silentSinceSample = -1;
                }
                else if (isNeutral)
                {
                    if (silentSinceSample < 0)
                    {
                        silentSinceSample = write.Sample;
                    }
                    else if (write.Sample - silentSinceSample >= DacBurstGapSamples)
                    {
                        // A sustained neutral-level run splits continuous-DAC streams into distinct hits.
                        Flush();
                        lastDacSample = write.Sample;
                        continue;
                    }
                }
                else
                {
                    silentSinceSample = -1;
                }

                current.Add((write.Sample, (byte)write.Value));
                lastDacSample = write.Sample;
            }
        }

        Flush();

        // Back-to-back DAC hits stored contiguously in the VGM PCM bank often have no 0xE0 seek
        // between them (e.g. an 8 kHz kick immediately followed by a 23 kHz snare). Split any raw
        // burst wherever the local sample rate jumps abruptly so each drum keeps its own rate and beat.
        var splitBursts = new List<(int? SeekOffset, List<(int Sample, byte Value)> Points)>(rawBursts.Count);
        foreach (var (seekOffset, points) in rawBursts)
        {
            SplitOnRateJumps(seekOffset, points, splitBursts);
        }

        var candidates = new List<DacCandidate>(splitBursts.Count);
        var syntheticGroups = new List<(int Address, byte[] CanonicalBytes)>();

        foreach (var (seekOffset, points) in splitBursts)
        {
            var stepSamples = EstimateStepSamples(points, 0, points.Count);

            // Quantise to half-sample spacing so tiny Z80 refresh jitter does not split identical
            // repeated drums into distinct samples.
            var quantizedDt = Math.Max(1.0, Math.Round(stepSamples * 2.0) / 2.0);
            var rateHz = Math.Round(Math.Clamp(VgmLog.SampleRate / quantizedDt, 1000.0, 44100.0), 1);

            var rawBytes = new byte[points.Count];
            var waveform = new float[points.Count];
            var peak = 0f;
            for (var index = 0; index < points.Count; index++)
            {
                var value = points[index].Value;
                rawBytes[index] = value;
                var sampleVal = (value - 128) / 128.0f;
                waveform[index] = sampleVal;
                peak = Math.Max(peak, Math.Abs(sampleVal));
            }

            // Ignore flat silence (constant 0x80 neutral DAC writes).
            if (peak < 0.02f)
            {
                continue;
            }

            int address;
            if (seekOffset is { } knownOffset)
            {
                address = knownOffset;
            }
            else
            {
                address = ResolveSyntheticAddress(syntheticGroups, rawBytes);
            }

            var startSample = points[0].Sample;
            var endSample = points[^1].Sample + (int)Math.Round(stepSamples);
            candidates.Add(new DacCandidate(
                Address: address,
                RateIndex: (int)Math.Clamp(Math.Round(rateHz), 1, 44100),
                RateHz: rateHz,
                RawBytes: rawBytes,
                Waveform: waveform,
                StartSample: startSample,
                EndSample: endSample));
        }

        // For each (address, rate), find the longest observed capture so slightly trimmed tails or
        // hits choked early by the next drum reuse the canonical waveform instead of spawning
        // duplicate samples (which would waste the 16 KB NES DMC bank and fragment reports).
        var longestByKey = new Dictionary<(int Address, int RateIndex), DacCandidate>();
        foreach (var candidate in candidates)
        {
            var key = (candidate.Address, candidate.RateIndex);
            if (!longestByKey.TryGetValue(key, out var longest) || candidate.RawBytes.Length > longest.RawBytes.Length)
            {
                longestByKey[key] = candidate;
            }
        }

        var bursts = new List<DacBurst>(candidates.Count);
        var pcmSamples = new Dictionary<SampleRef, DecodedSample>();

        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            var canonical = candidate;
            var longest = longestByKey[(candidate.Address, candidate.RateIndex)];
            if (candidate.RawBytes.Length < longest.RawBytes.Length
                && longest.RawBytes.AsSpan(0, candidate.RawBytes.Length).SequenceEqual(candidate.RawBytes))
            {
                var minorTailTrim = candidate.RawBytes.Length >= longest.RawBytes.Length * CanonicalTailLengthRatio;
                var chokedByNext = i + 1 < candidates.Count
                    && candidates[i + 1].StartSample - candidate.EndSample <= DacChokeGapSamples;
                if (minorTailTrim || chokedByNext)
                {
                    canonical = longest;
                }
            }

            var sampleRef = new SampleRef(
                Address: canonical.Address,
                Length: canonical.RawBytes.Length,
                RateIndex: canonical.RateIndex,
                CustomRateHz: canonical.RateHz,
                CustomDurationSeconds: canonical.RawBytes.Length / canonical.RateHz);

            if (!pcmSamples.ContainsKey(sampleRef))
            {
                pcmSamples[sampleRef] = new DecodedSample(sampleRef, canonical.Waveform, canonical.RateHz);
            }

            var startTick = Math.Clamp((int)Math.Round(candidate.StartSample / samplesPerTick), 0, tickCount - 1);
            var endTick = Math.Clamp((int)Math.Round(candidate.EndSample / samplesPerTick), startTick, tickCount - 1);
            bursts.Add(new DacBurst(sampleRef, candidate.StartSample, startTick, endTick));
        }

        return (bursts, pcmSamples);
    }

    private static int ResolveSyntheticAddress(List<(int Address, byte[] CanonicalBytes)> groups, byte[] rawBytes)
    {
        for (var i = 0; i < groups.Count; i++)
        {
            var (address, canonical) = groups[i];
            if (IsSameSample(rawBytes, canonical))
            {
                if (rawBytes.Length > canonical.Length)
                {
                    groups[i] = (address, rawBytes);
                }

                return address;
            }
        }

        var nextAddress = 0x100000 + (groups.Count * 0x100);
        groups.Add((nextAddress, rawBytes));
        return nextAddress;
    }

    private static bool IsSameSample(byte[] a, byte[] b)
    {
        var minLength = Math.Min(a.Length, b.Length);
        if (minLength < MinPrefixMatchSamples)
        {
            return a.Length == b.Length && a.AsSpan().SequenceEqual(b);
        }

        return a.AsSpan(0, minLength).SequenceEqual(b.AsSpan(0, minLength));
    }

    private static double EstimateStepSamples(List<(int Sample, byte Value)> points, int start, int count)
    {
        if (count <= 1)
        {
            return 5.0;
        }

        var deltaCount = count - 1;
        var deltas = new int[deltaCount];
        for (var i = 0; i < deltaCount; i++)
        {
            deltas[i] = Math.Max(0, points[start + i + 1].Sample - points[start + i].Sample);
        }

        Array.Sort(deltas);
        var median = deltas[deltaCount / 2];
        if (median <= 0)
        {
            var span = points[start + count - 1].Sample - points[start].Sample;
            return span > 0 ? span / (double)deltaCount : 5.0;
        }

        // Exclude outlier gaps (such as brief 68000 Z80-BUSREQ stalls during VBlank) while preserving
        // fractional playback rates that alternate between adjacent integer sample steps.
        var outlierLimit = Math.Max(median * 2.5, median + 4.0);
        long sum = 0;
        var kept = 0;
        for (var i = 0; i < deltaCount; i++)
        {
            if (deltas[i] <= outlierLimit)
            {
                sum += deltas[i];
                kept++;
            }
        }

        return kept > 0 ? sum / (double)kept : median;
    }

    private static void SplitOnRateJumps(
        int? seekOffset,
        List<(int Sample, byte Value)> points,
        List<(int? SeekOffset, List<(int Sample, byte Value)> Points)> output)
    {
        const int window = 64;
        const double jumpRatio = 1.6;
        if (points.Count < window * 2)
        {
            output.Add((seekOffset, points));
            return;
        }

        var segmentStart = 0;
        var index = window;
        while (index < points.Count - window)
        {
            var prevSpan = points[index].Sample - points[index - window].Sample;
            var nextSpan = points[index + window].Sample - points[index].Sample;
            if (prevSpan > 0 && nextSpan > 0)
            {
                var spanRatio = Math.Max(prevSpan / (double)nextSpan, nextSpan / (double)prevSpan);
                if (spanRatio >= jumpRatio)
                {
                    // Confirm with stall-resistant step estimates so a brief Z80-BUSREQ stall inside
                    // one window does not split a single constant-rate drum into two hits.
                    var prevStep = EstimateStepSamples(points, index - window, window + 1);
                    var nextStep = EstimateStepSamples(points, index, window + 1);
                    var robustRatio = prevStep > 0 && nextStep > 0
                        ? Math.Max(prevStep / nextStep, nextStep / prevStep)
                        : 1.0;
                    if (robustRatio >= jumpRatio)
                    {
                        // Refine the split point around `index` using raw half-window spans, which
                        // peak uniquely on the true rate transition instead of plateauing when the
                        // outlier filter trims slow steps inside a mostly-fast window.
                        var half = window / 2;
                        var bestSplit = index;
                        var bestRatio = 0.0;
                        var low = Math.Max(segmentStart + window, index - half);
                        var high = Math.Min(points.Count - window - 1, index + half);
                        for (var k = low; k <= high; k++)
                        {
                            var left = points[k].Sample - points[k - half].Sample;
                            var right = points[k + half].Sample - points[k].Sample;
                            if (left > 0 && right > 0)
                            {
                                var candidate = Math.Max(left / (double)right, right / (double)left);
                                if (candidate > bestRatio)
                                {
                                    bestRatio = candidate;
                                    bestSplit = k;
                                }
                            }
                        }

                        output.Add((segmentStart == 0 ? seekOffset : null, points.GetRange(segmentStart, bestSplit - segmentStart)));
                        segmentStart = bestSplit;
                        index = segmentStart + window;
                        continue;
                    }
                }
            }

            index += window / 4;
        }

        output.Add((segmentStart == 0 ? seekOffset : null, points.GetRange(segmentStart, points.Count - segmentStart)));
    }

    private sealed record DacCandidate(
        int Address,
        int RateIndex,
        double RateHz,
        byte[] RawBytes,
        float[] Waveform,
        int StartSample,
        int EndSample);

    private sealed record DacBurst(SampleRef Ref, int StartSample, int StartTick, int EndTick);

    private enum EnvelopePhase
    {
        Off,
        Attack,
        Decay1,
        Decay2,
        Release,
    }

    private sealed class FmOperator
    {
        public int Mul = 1;
        public int TotalLevel = 127;
        public int RateScale;
        public int AttackRate;
        public int Decay1Rate;
        public int Decay2Rate;
        public int SustainLevel;
        public int ReleaseRate;
        public bool KeyOn;
        public EnvelopePhase Phase = EnvelopePhase.Off;
        public double EgLevel = MaxEgAttenuation;

        public void SetKey(bool on, int keyCode)
        {
            if (on && !KeyOn)
            {
                KeyOn = true;
                var ar = EffectiveRate(AttackRate, keyCode);
                if (ar >= 62)
                {
                    EgLevel = 0.0;
                    Phase = SustainAttenuation() <= 0.0 ? EnvelopePhase.Decay2 : EnvelopePhase.Decay1;
                }
                else if (ar > 0)
                {
                    Phase = EnvelopePhase.Attack;
                }
            }
            else if (!on && KeyOn)
            {
                KeyOn = false;
                if (Phase != EnvelopePhase.Off)
                {
                    Phase = EnvelopePhase.Release;
                }
            }
        }

        public void Advance(double deltaEgTicks, int keyCode)
        {
            var remaining = deltaEgTicks;
            while (remaining > 1e-6 && Phase != EnvelopePhase.Off)
            {
                switch (Phase)
                {
                    case EnvelopePhase.Attack:
                    {
                        var r = EffectiveRate(AttackRate, keyCode);
                        if (r >= 62)
                        {
                            EgLevel = 0.0;
                            Phase = SustainAttenuation() <= 0.0 ? EnvelopePhase.Decay2 : EnvelopePhase.Decay1;
                            continue;
                        }

                        var rate = EgRateStepsPerTick(r);
                        if (rate <= 0.0)
                        {
                            return;
                        }

                        // Exponential approach to 0: d(level)/dt = -(level + 1) * rate / 16.
                        var decayCoeff = rate / 16.0;
                        var ticksToZero = Math.Log(EgLevel + 1.0) / decayCoeff;
                        if (remaining >= ticksToZero)
                        {
                            EgLevel = 0.0;
                            remaining -= ticksToZero;
                            Phase = SustainAttenuation() <= 0.0 ? EnvelopePhase.Decay2 : EnvelopePhase.Decay1;
                        }
                        else
                        {
                            EgLevel = Math.Max(0.0, ((EgLevel + 1.0) * Math.Exp(-decayCoeff * remaining)) - 1.0);
                            return;
                        }

                        break;
                    }

                    case EnvelopePhase.Decay1:
                    {
                        var target = SustainAttenuation();
                        if (EgLevel >= target)
                        {
                            EgLevel = target;
                            Phase = EnvelopePhase.Decay2;
                            continue;
                        }

                        var rate = EgRateStepsPerTick(EffectiveRate(Decay1Rate, keyCode));
                        if (rate <= 0.0)
                        {
                            return;
                        }

                        var ticksNeeded = (target - EgLevel) / rate;
                        if (remaining >= ticksNeeded)
                        {
                            EgLevel = target;
                            remaining -= ticksNeeded;
                            Phase = EnvelopePhase.Decay2;
                        }
                        else
                        {
                            EgLevel += rate * remaining;
                            return;
                        }

                        break;
                    }

                    case EnvelopePhase.Decay2:
                    {
                        var rate = EgRateStepsPerTick(EffectiveRate(Decay2Rate, keyCode));
                        if (rate <= 0.0)
                        {
                            return;
                        }

                        EgLevel = Math.Min(MaxEgAttenuation, EgLevel + (rate * remaining));
                        if (EgLevel >= MaxEgAttenuation)
                        {
                            Phase = EnvelopePhase.Off;
                        }

                        return;
                    }

                    case EnvelopePhase.Release:
                    {
                        var rate = EgRateStepsPerTick(EffectiveReleaseRate(ReleaseRate, keyCode));
                        if (rate <= 0.0)
                        {
                            return;
                        }

                        EgLevel = Math.Min(MaxEgAttenuation, EgLevel + (rate * remaining));
                        if (EgLevel >= MaxEgAttenuation)
                        {
                            Phase = EnvelopePhase.Off;
                        }

                        return;
                    }
                }
            }
        }

        public double LinearOutput() =>
            Phase == EnvelopePhase.Off ? 0.0 : AttenuationToLinear(Math.Min(MaxEgAttenuation, EgLevel + (TotalLevel << 3)));

        private double SustainAttenuation() => SustainLevel == 15 ? 31 * 32.0 : SustainLevel * 32.0;

        private int EffectiveRate(int regRate, int keyCode) =>
            regRate == 0 ? 0 : Math.Min(63, (2 * regRate) + (keyCode >> (3 - RateScale)));

        private int EffectiveReleaseRate(int regRelease, int keyCode) =>
            Math.Min(63, (4 * regRelease) + 2 + (keyCode >> (3 - RateScale)));
    }

    private sealed class FmChannel
    {
        public FmOperator[] Operators { get; } = [new(), new(), new(), new()];

        public int FNum;
        public int Block;
        public int FreqLatch;
        public int[] OpFNum { get; } = new int[4];
        public int[] OpBlock { get; } = new int[4];
        public int[] OpFreqLatch { get; } = new int[4];
        public int Algorithm;
        public int Feedback;
        public bool PanLeft = true;
        public bool PanRight = true;
        public bool Addressed;
        public bool Retriggered;
        public bool[] OpRetriggered { get; } = new bool[4];

        public void ClearRetrigger()
        {
            Retriggered = false;
            Array.Clear(OpRetriggered);
        }

        public int KeyCode => (Block << 2) | ((FNum >> 10) != 0 ? ((FNum & 0x380) != 0 ? 3 : 2) : ((FNum & 0x380) == 0x380 ? 1 : 0));

        public void CommitFrequency(int lowByte)
        {
            FNum = ((FreqLatch & 0x07) << 8) | (lowByte & 0xFF);
            Block = (FreqLatch >> 3) & 0x07;
            Addressed = true;
        }

        public void CommitOpFrequency(int op, int lowByte)
        {
            OpFNum[op] = ((OpFreqLatch[op] & 0x07) << 8) | (lowByte & 0xFF);
            OpBlock[op] = (OpFreqLatch[op] >> 3) & 0x07;
            Addressed = true;
        }

        public void WriteOperator(int group, int opIndex, int value)
        {
            var op = Operators[opIndex];
            Addressed = true;
            switch (group)
            {
                case 0x30:
                    op.Mul = value & 0x0F;
                    break;
                case 0x40:
                    op.TotalLevel = value & 0x7F;
                    break;
                case 0x50:
                    op.RateScale = (value >> 6) & 0x03;
                    op.AttackRate = value & 0x1F;
                    break;
                case 0x60:
                    op.Decay1Rate = value & 0x1F;
                    break;
                case 0x70:
                    op.Decay2Rate = value & 0x1F;
                    break;
                case 0x80:
                    op.SustainLevel = (value >> 4) & 0x0F;
                    op.ReleaseRate = value & 0x0F;
                    break;
            }
        }

        public void SetKeyOnMask(int mask)
        {
            var kc = KeyCode;
            var carrierMask = AlgorithmCarrierMasks[Algorithm];
            for (var op = 0; op < OperatorsPerChannel; op++)
            {
                var on = (mask & (1 << op)) != 0;
                if (on && !Operators[op].KeyOn)
                {
                    OpRetriggered[op] = true;
                    if ((carrierMask & (1 << op)) != 0)
                    {
                        Retriggered = true;
                    }
                }

                Operators[op].SetKey(on, kc);
            }

            Addressed = true;
        }

        public void AdvanceEnvelopes(double deltaEgTicks)
        {
            var kc = KeyCode;
            for (var op = 0; op < OperatorsPerChannel; op++)
            {
                Operators[op].Advance(deltaEgTicks, kc);
            }
        }
    }
}
