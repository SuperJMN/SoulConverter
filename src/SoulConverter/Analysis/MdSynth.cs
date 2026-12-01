using SoulConverter.Md;
using SoulConverter.Model;
using SoulConverter.Sn;
using SoulConverter.Vgm;

namespace SoulConverter.Analysis;

/// <summary>
/// Reference renderer for Sega Mega Drive (YM2612 + companion SN76489) VGM logs: replays the
/// written register stream through 4-operator FM synthesis (all 8 algorithms, ADSR envelopes, CH3
/// special mode), channel 6 8-bit DAC output, and the onboard SN76489 PSG.
/// </summary>
internal static class MdSynth
{
    private const int SineSize = 4096;
    private const int SineMask = SineSize - 1;
    private const double ModScaleCycles = 2.0; // full-scale YM2612 modulator shifts carrier phase by +/-2 cycles
    private const double FmChannelGain = 0.14;
    private const double DacGain = 0.42;
    private const double PsgChannelGain = 0.14;
    private const int EgBlockSize = 32; // update envelopes every 32 audio samples (~0.7 ms)

    private static readonly double[] SineTable = BuildSineTable();
    private static readonly double[] NoiseLong = Oscillators.LfsrSequence(bits: 15, tap: 1);
    private static readonly double[] NoiseShort = Oscillators.LfsrSequence(bits: 15, tap: 6);

    public static RenderedAudio Render(VgmLog log, MusicalTimeline? timeline, double tickHz, bool directTones = false)
    {
        var totalSamples = log.TotalSamples;
        var psgClock = log.SecondaryClockHz > 0 ? log.SecondaryClockHz : VgmWriter.SnClockHz;
        var synth = new SynthCore(log.ClockHz, psgClock);
        var output = new double[totalSamples];
        var writes = log.Writes;
        var writeIndex = 0;
        var position = 0;

        while (position < totalSamples)
        {
            while (writeIndex < writes.Count && writes[writeIndex].Sample <= position)
            {
                var write = writes[writeIndex++];
                synth.Write(write.Register, write.Value);
            }

            var nextWrite = writeIndex < writes.Count ? writes[writeIndex].Sample : totalSamples;
            var end = Math.Min(totalSamples, Math.Min(nextWrite, position + EgBlockSize));
            if (end <= position)
            {
                end = Math.Min(totalSamples, position + 1);
            }

            synth.RenderBlock(output.AsSpan(position, end - position));
            position = end;
        }

        var tl = timeline ?? Ym2612.Replay(log, tickHz);
        var frequencies = ExtractFrequencies(tl, directTones);
        return new RenderedAudio(output, frequencies);
    }

    private static Dictionary<string, double[]> ExtractFrequencies(MusicalTimeline timeline, bool directTones)
    {
        var grid = timeline.ToGrid();
        var useDirect = directTones || grid.Frames.All(frame =>
        {
            for (var ch = 3; ch < frame.ToneCount; ch++)
            {
                if (frame.Tone(ch).Playing)
                {
                    return false;
                }
            }

            return true;
        });

        var source = useDirect ? grid : PolyphonyReducer.Reduce(grid).Timeline;
        var frames = source.Frames;
        return new Dictionary<string, double[]>
        {
            ["pulse1"] = [.. frames.Select(frame => frame.Tone1.Playing ? frame.Tone1.FrequencyHz : 0.0)],
            ["pulse2"] = [.. frames.Select(frame => frame.Tone2.Playing ? frame.Tone2.FrequencyHz : 0.0)],
            ["triangle"] = [.. frames.Select(frame => frame.Tone3.Playing ? frame.Tone3.FrequencyHz : 0.0)],
            ["noise"] = [.. frames.Select(frame => frame.Noise.Playing ? frame.Noise.ClockRateHz : 0.0)],
        };
    }

    private static double[] BuildSineTable()
    {
        var table = new double[SineSize];
        for (var i = 0; i < SineSize; i++)
        {
            table[i] = Math.Sin(2.0 * Math.PI * i / SineSize);
        }

        return table;
    }

    private static double FastSin(double cycles) => SineTable[(int)Math.Floor(cycles * SineSize) & SineMask];

    private sealed class SynthCore
    {
        private readonly double fmClockHz;
        private readonly double egTicksPerAudioSample;
        private readonly double psgClockHz;
        private readonly FmSynthChannel[] fm = [.. Enumerable.Range(0, Ym2612.ChannelCount).Select(_ => new FmSynthChannel())];

        private bool ch3Special;
        private bool dacEnabled;
        private byte dacByte = 0x80;

        // Companion SN76489 state.
        private readonly int[] psgPeriods = new int[3];
        private readonly int[] psgAtten = [15, 15, 15, 15];
        private readonly double[] psgPhases = new double[3];
        private double psgNoisePos;
        private int psgNoiseControl;
        private int psgLatched;
        private int psgStereo = 0xFF;

        public SynthCore(double fmClockHz, double psgClockHz)
        {
            this.fmClockHz = fmClockHz;
            egTicksPerAudioSample = (fmClockHz / 432.0) / Oscillators.SampleRate;
            this.psgClockHz = psgClockHz;
        }

        public void Write(int register, int value)
        {
            if (register == VgmLogReader.MdPsgDataRegister)
            {
                WritePsg(value);
                return;
            }

            if (register == VgmLogReader.MdPsgStereoRegister)
            {
                psgStereo = value;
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
                        ch3Special = (value & 0xC0) != 0;
                        return;
                    case 0x28:
                        ApplyKeyOn(value);
                        return;
                    case 0x2A:
                        dacByte = (byte)value;
                        return;
                    case 0x2B:
                        dacEnabled = (value & 0x80) != 0;
                        return;
                    case 0xAD:
                        fm[2].OpFreqLatch[0] = value;
                        return;
                    case 0xA9:
                        fm[2].CommitOpFrequency(0, value);
                        return;
                    case 0xAE:
                        fm[2].OpFreqLatch[1] = value;
                        return;
                    case 0xAA:
                        fm[2].CommitOpFrequency(1, value);
                        return;
                    case 0xAC:
                        fm[2].OpFreqLatch[2] = value;
                        return;
                    case 0xA8:
                        fm[2].CommitOpFrequency(2, value);
                        return;
                }
            }

            var chOffset = reg & 0x03;
            if (chOffset == 3)
            {
                return;
            }

            var chIndex = (port * 3) + chOffset;
            var ch = fm[chIndex];

            if (reg is >= 0x30 and <= 0x9F)
            {
                var opIndex = Ym2612.RegisterSlotToOp[(reg >> 2) & 0x03];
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
                    break;
                case 0xB4:
                    ch.PanLeft = (value & 0x80) != 0;
                    ch.PanRight = (value & 0x40) != 0;
                    break;
            }
        }

        public void RenderBlock(Span<double> output)
        {
            var count = output.Length;
            var egDelta = count * egTicksPerAudioSample;
            var dacLevel = dacEnabled && (fm[5].PanLeft || fm[5].PanRight)
                ? ((dacByte - 128) / 128.0) * DacGain
                : 0.0;

            Span<double> opIncs = stackalloc double[4];
            Span<double> opAmps = stackalloc double[4];

            // Precompute per-channel operator increments and envelope levels for this short block.
            for (var chIdx = 0; chIdx < Ym2612.ChannelCount; chIdx++)
            {
                var ch = fm[chIdx];
                if (chIdx == 5 && dacEnabled)
                {
                    ch.AdvanceEnvelopes(egDelta);
                    continue;
                }

                if (!ch.PanLeft && !ch.PanRight)
                {
                    ch.AdvanceEnvelopes(egDelta);
                    continue;
                }

                var anyAudible = false;
                for (var op = 0; op < 4; op++)
                {
                    var amp = ch.Ops[op].LinearOutput();
                    opAmps[op] = amp;
                    if (amp > 1e-4)
                    {
                        anyAudible = true;
                    }

                    var fnum = chIdx == 2 && ch3Special ? ch.OpFNum[op] : ch.FNum;
                    var block = chIdx == 2 && ch3Special ? ch.OpBlock[op] : ch.Block;
                    var freq = Ym2612.BaseFrequency(fnum, block, fmClockHz) * Ym2612.MultiplierFactor(ch.Ops[op].Mul);
                    opIncs[op] = freq / Oscillators.SampleRate;
                }

                if (anyAudible)
                {
                    ch.Render(output, opIncs, opAmps);
                }

                ch.AdvanceEnvelopes(egDelta);
            }

            if (dacLevel != 0.0)
            {
                for (var i = 0; i < count; i++)
                {
                    output[i] += dacLevel;
                }
            }

            RenderPsg(output);
        }

        private void ApplyKeyOn(int value)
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

            fm[chIndex].SetKeyOnMask((value >> 4) & 0x0F);
        }

        private void WritePsg(int value)
        {
            if ((value & 0x80) != 0)
            {
                psgLatched = (value >> 4) & 7;
            }

            var channel = psgLatched >> 1;
            var isVol = (psgLatched & 1) != 0;
            if (isVol)
            {
                psgAtten[channel] = value & 0x0F;
            }
            else if (channel == 3)
            {
                psgNoiseControl = value & 0x07;
                psgNoisePos = 0.0;
            }
            else if ((value & 0x80) != 0)
            {
                psgPeriods[channel] = (psgPeriods[channel] & 0x3F0) | (value & 0x0F);
            }
            else
            {
                psgPeriods[channel] = (psgPeriods[channel] & 0x00F) | ((value & 0x3F) << 4);
            }
        }

        private void RenderPsg(Span<double> output)
        {
            var count = output.Length;
            for (var ch = 0; ch < 3; ch++)
            {
                var routed = (psgStereo & (0x11 << ch)) != 0;
                var amp = routed ? SnPsg.Amplitude(psgAtten[ch]) : 0.0;
                if (amp <= 0.0 || psgPeriods[ch] <= 1)
                {
                    continue;
                }

                var inc = (psgClockHz / (32.0 * psgPeriods[ch])) / Oscillators.SampleRate;
                var phase = psgPhases[ch];
                var scale = amp * PsgChannelGain;
                for (var i = 0; i < count; i++)
                {
                    var pos = phase + (inc * i);
                    output[i] += (pos - Math.Floor(pos) < 0.5 ? 1.0 : -1.0) * scale;
                }

                var next = phase + (inc * count);
                psgPhases[ch] = next - Math.Floor(next);
            }

            var noiseRouted = (psgStereo & 0x88) != 0;
            var noiseAmp = noiseRouted ? SnPsg.Amplitude(psgAtten[3]) : 0.0;
            if (noiseAmp > 0.0)
            {
                var rateCode = psgNoiseControl & 3;
                var rateHz = rateCode == 3
                    ? (psgPeriods[2] > 0 ? psgClockHz / (32.0 * psgPeriods[2]) : 0.0)
                    : psgClockHz / (512 << rateCode);
                if (rateHz > 0.0)
                {
                    var seq = (psgNoiseControl & 0x04) == 0 ? NoiseShort : NoiseLong;
                    var step = rateHz / Oscillators.SampleRate;
                    var scale = noiseAmp * PsgChannelGain;
                    for (var i = 0; i < count; i++)
                    {
                        var bit = seq[(int)((long)Math.Floor(psgNoisePos + (step * i)) % seq.Length)];
                        output[i] += ((bit * 2.0) - 1.0) * scale;
                    }

                    psgNoisePos = (psgNoisePos + (step * count)) % seq.Length;
                }
            }
        }
    }

    private sealed class FmSynthOp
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
        public int PhaseState; // 0=Off, 1=Attack, 2=Decay1, 3=Decay2, 4=Release
        public double EgLevel = 1023.0;
        public double Phase;

        public void SetKey(bool on, int keyCode)
        {
            if (on && !KeyOn)
            {
                KeyOn = true;
                Phase = 0.0;
                var ar = EffectiveRate(AttackRate, keyCode);
                if (ar >= 62)
                {
                    EgLevel = 0.0;
                    PhaseState = SustainAttenuation() <= 0.0 ? 3 : 2;
                }
                else if (ar > 0)
                {
                    PhaseState = 1;
                }
            }
            else if (!on && KeyOn)
            {
                KeyOn = false;
                if (PhaseState != 0)
                {
                    PhaseState = 4;
                }
            }
        }

        public void Advance(double deltaEgTicks, int keyCode)
        {
            var remaining = deltaEgTicks;
            while (remaining > 1e-6 && PhaseState != 0)
            {
                switch (PhaseState)
                {
                    case 1: // Attack
                        var r = EffectiveRate(AttackRate, keyCode);
                        if (r >= 62)
                        {
                            EgLevel = 0.0;
                            PhaseState = SustainAttenuation() <= 0.0 ? 3 : 2;
                            continue;
                        }

                        var arRate = Ym2612.EgRateStepsPerTick(r);
                        if (arRate <= 0.0)
                        {
                            return;
                        }

                        var k = arRate / 16.0;
                        var t0 = Math.Log(EgLevel + 1.0) / k;
                        if (remaining >= t0)
                        {
                            EgLevel = 0.0;
                            remaining -= t0;
                            PhaseState = SustainAttenuation() <= 0.0 ? 3 : 2;
                        }
                        else
                        {
                            EgLevel = Math.Max(0.0, ((EgLevel + 1.0) * Math.Exp(-k * remaining)) - 1.0);
                            return;
                        }

                        break;
                    case 2: // Decay1
                        var target = SustainAttenuation();
                        if (EgLevel >= target)
                        {
                            EgLevel = target;
                            PhaseState = 3;
                            continue;
                        }

                        var d1Rate = Ym2612.EgRateStepsPerTick(EffectiveRate(Decay1Rate, keyCode));
                        if (d1Rate <= 0.0)
                        {
                            return;
                        }

                        var needed = (target - EgLevel) / d1Rate;
                        if (remaining >= needed)
                        {
                            EgLevel = target;
                            remaining -= needed;
                            PhaseState = 3;
                        }
                        else
                        {
                            EgLevel += d1Rate * remaining;
                            return;
                        }

                        break;
                    case 3: // Decay2
                        var d2Rate = Ym2612.EgRateStepsPerTick(EffectiveRate(Decay2Rate, keyCode));
                        if (d2Rate <= 0.0)
                        {
                            return;
                        }

                        EgLevel = Math.Min(1023.0, EgLevel + (d2Rate * remaining));
                        if (EgLevel >= 1023.0)
                        {
                            PhaseState = 0;
                        }

                        return;
                    case 4: // Release
                        var rrRate = Ym2612.EgRateStepsPerTick(Math.Min(63, (4 * ReleaseRate) + 2 + (keyCode >> (3 - RateScale))));
                        if (rrRate <= 0.0)
                        {
                            return;
                        }

                        EgLevel = Math.Min(1023.0, EgLevel + (rrRate * remaining));
                        if (EgLevel >= 1023.0)
                        {
                            PhaseState = 0;
                        }

                        return;
                }
            }
        }

        public double LinearOutput() =>
            PhaseState == 0 ? 0.0 : Ym2612.AttenuationToLinear(Math.Min(1023.0, EgLevel + (TotalLevel << 3)));

        private double SustainAttenuation() => SustainLevel == 15 ? 31 * 32.0 : SustainLevel * 32.0;

        private int EffectiveRate(int regRate, int keyCode) =>
            regRate == 0 ? 0 : Math.Min(63, (2 * regRate) + (keyCode >> (3 - RateScale)));
    }

    private sealed class FmSynthChannel
    {
        public FmSynthOp[] Ops { get; } = [new(), new(), new(), new()];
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
        private double fbPrev1;
        private double fbPrev2;

        private int KeyCode => (Block << 2) | ((FNum >> 10) != 0 ? ((FNum & 0x380) != 0 ? 3 : 2) : ((FNum & 0x380) == 0x380 ? 1 : 0));

        public void CommitFrequency(int low)
        {
            FNum = ((FreqLatch & 0x07) << 8) | (low & 0xFF);
            Block = (FreqLatch >> 3) & 0x07;
        }

        public void CommitOpFrequency(int op, int low)
        {
            OpFNum[op] = ((OpFreqLatch[op] & 0x07) << 8) | (low & 0xFF);
            OpBlock[op] = (OpFreqLatch[op] >> 3) & 0x07;
        }

        public void WriteOperator(int group, int opIndex, int value)
        {
            var op = Ops[opIndex];
            switch (group)
            {
                case 0x30: op.Mul = value & 0x0F; break;
                case 0x40: op.TotalLevel = value & 0x7F; break;
                case 0x50: op.RateScale = (value >> 6) & 0x03; op.AttackRate = value & 0x1F; break;
                case 0x60: op.Decay1Rate = value & 0x1F; break;
                case 0x70: op.Decay2Rate = value & 0x1F; break;
                case 0x80: op.SustainLevel = (value >> 4) & 0x0F; op.ReleaseRate = value & 0x0F; break;
            }
        }

        public void SetKeyOnMask(int mask)
        {
            var kc = KeyCode;
            for (var op = 0; op < 4; op++)
            {
                Ops[op].SetKey((mask & (1 << op)) != 0, kc);
            }
        }

        public void AdvanceEnvelopes(double deltaEgTicks)
        {
            var kc = KeyCode;
            for (var op = 0; op < 4; op++)
            {
                Ops[op].Advance(deltaEgTicks, kc);
            }
        }

        public void Render(Span<double> output, ReadOnlySpan<double> incs, ReadOnlySpan<double> amps)
        {
            var fbScale = Feedback == 0 ? 0.0 : (1 << (Feedback - 1)) / 64.0;
            var alg = Algorithm;
            var p0 = Ops[0].Phase;
            var p1 = Ops[1].Phase;
            var p2 = Ops[2].Phase;
            var p3 = Ops[3].Phase;
            var i0 = incs[0];
            var i1 = incs[1];
            var i2 = incs[2];
            var i3 = incs[3];
            var a0 = amps[0];
            var a1 = amps[1];
            var a2 = amps[2];
            var a3 = amps[3];

            for (var i = 0; i < output.Length; i++)
            {
                var fbMod = fbScale != 0.0 ? (fbPrev1 + fbPrev2) * fbScale : 0.0;
                var o1 = FastSin(p0 + fbMod) * a0;
                fbPrev2 = fbPrev1;
                fbPrev1 = o1;

                double o2, o3, o4, sample;
                switch (alg)
                {
                    case 0: // S1 -> S2 -> S3 -> S4
                        o2 = FastSin(p1 + (o1 * ModScaleCycles)) * a1;
                        o3 = FastSin(p2 + (o2 * ModScaleCycles)) * a2;
                        o4 = FastSin(p3 + (o3 * ModScaleCycles)) * a3;
                        sample = o4;
                        break;
                    case 1: // (S1 + S2) -> S3 -> S4
                        o2 = FastSin(p1) * a1;
                        o3 = FastSin(p2 + ((o1 + o2) * ModScaleCycles)) * a2;
                        o4 = FastSin(p3 + (o3 * ModScaleCycles)) * a3;
                        sample = o4;
                        break;
                    case 2: // (S1 + (S2 -> S3)) -> S4
                        o2 = FastSin(p1) * a1;
                        o3 = FastSin(p2 + (o2 * ModScaleCycles)) * a2;
                        o4 = FastSin(p3 + ((o1 + o3) * ModScaleCycles)) * a3;
                        sample = o4;
                        break;
                    case 3: // ((S1 -> S2) + S3) -> S4
                        o2 = FastSin(p1 + (o1 * ModScaleCycles)) * a1;
                        o3 = FastSin(p2) * a2;
                        o4 = FastSin(p3 + ((o2 + o3) * ModScaleCycles)) * a3;
                        sample = o4;
                        break;
                    case 4: // (S1 -> S2) + (S3 -> S4)
                        o2 = FastSin(p1 + (o1 * ModScaleCycles)) * a1;
                        o3 = FastSin(p2) * a2;
                        o4 = FastSin(p3 + (o3 * ModScaleCycles)) * a3;
                        sample = Math.Clamp(o2 + o4, -1.5, 1.5);
                        break;
                    case 5: // S1 -> (S2 + S3 + S4)
                        var m1 = o1 * ModScaleCycles;
                        o2 = FastSin(p1 + m1) * a1;
                        o3 = FastSin(p2 + m1) * a2;
                        o4 = FastSin(p3 + m1) * a3;
                        sample = Math.Clamp(o2 + o3 + o4, -1.5, 1.5);
                        break;
                    case 6: // (S1 -> S2) + S3 + S4
                        o2 = FastSin(p1 + (o1 * ModScaleCycles)) * a1;
                        o3 = FastSin(p2) * a2;
                        o4 = FastSin(p3) * a3;
                        sample = Math.Clamp(o2 + o3 + o4, -1.5, 1.5);
                        break;
                    default: // 7: S1 + S2 + S3 + S4
                        o2 = FastSin(p1) * a1;
                        o3 = FastSin(p2) * a2;
                        o4 = FastSin(p3) * a3;
                        sample = Math.Clamp(o1 + o2 + o3 + o4, -1.5, 1.5);
                        break;
                }

                output[i] += sample * FmChannelGain;

                p0 += i0;
                p1 += i1;
                p2 += i2;
                p3 += i3;
            }

            Ops[0].Phase = p0 - Math.Floor(p0);
            Ops[1].Phase = p1 - Math.Floor(p1);
            Ops[2].Phase = p2 - Math.Floor(p2);
            Ops[3].Phase = p3 - Math.Floor(p3);
        }
    }
}
