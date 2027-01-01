namespace SoulConverter.Spc;

internal sealed partial class SoundDsp
{
    private readonly float[]? audio;
    private readonly Echo? echo;
    private int time, noise = 0x4000, noiseCounter, decodedSamples;

    public static int NoiseClock(double hz)
    {
        var best = 1;
        double distance = double.MaxValue;
        for (var i = 1; i < Periods.Length; i++)
        {
            var diff = Math.Abs(Math.Log(32000.0 / Periods[i] / hz));
            if (diff >= distance) continue;
            best = i;
            distance = diff;
        }
        return best;
    }

    private void Sync(int until)
    {
        if (time >= until) return;
        // Even a driver that only requests transcription may read OUTX or
        // enable PMON mid-song. Keep the oscillator state identical.
        while (time < until)
        {
            var sample = Mix();
            if (audio != null && time < audio.Length) audio[time] = sample;
            time++;
        }
    }

    private double Gain(int register) => (sbyte)registers[register] / 128.0;

    private float Mix()
    {
        var period = Periods[registers[0x6c] & 31];
        if (period != 0 && ++noiseCounter >= period)
        {
            noiseCounter = 0;
            noise = (noise >> 1) | (((noise ^ (noise >> 1)) & 1) << 14);
        }
        double left = 0, right = 0, sendL = 0, sendR = 0, previous = 0;
        for (var i = 0; i < voices.Length; i++)
        {
            var offset = i * 16;
            var voice = voices[i];
            var pitch = Pitch(offset);
            if (i > 0 && (registers[0x2d] & 1 << i) != 0)
                pitch = Math.Clamp((int)(pitch * (1 + previous)), 0, 16383);
            previous = 0;
            if (voice.Sample is not { } sample)
            {
                registers[offset + 9] = 0;
                continue;
            }
            var position = voice.Position;
            Advance(i, sample, pitch);
            if ((registers[0x3d] & 1 << i) != 0)
                previous = (short)(noise << 1) / 32768.0;
            else
            {
                var j = (int)(position >> 12);
                var a = sample.Pcm[j];
                var b = j + 1 < sample.Length ? sample.Pcm[j + 1] : sample.Loops ? sample.Pcm[sample.LoopStart] : 0;
                previous = a + (b - a) * ((position & 4095) / 4096.0);
            }
            previous *= voice.Envelope / 2048.0;
            registers[offset + 9] = (byte)(sbyte)(previous * 128);
            var l = previous * Gain(offset);
            var r = previous * Gain(offset + 1);
            left += l;
            right += r;
            if ((registers[0x4d] & 1 << i) != 0) { sendL += l; sendR += r; }
        }
        if (audio == null) return 0;
        var (echoL, echoR) = echo!.Process(sendL, sendR);
        if ((registers[0x6c] & 192) != 0) return 0;
        left = left * Gain(0x0c) + echoL * Gain(0x2c);
        right = right * Gain(0x1c) + echoR * Gain(0x3c);
        return (float)((Math.Clamp(left, -1, 1) + Math.Clamp(right, -1, 1)) * 0.5);
    }

    // Stereo echo has its own FIR history. Keep its writes separate from
    // CPU memory so analysis cannot change the transcribed driver state.
    private sealed class Echo(byte[] ram, byte[] dsp)
    {
        private readonly (double L, double R)[] history = new (double, double)[8];
        private (double L, double R)[]? buffer;
        private int index, head, address = -1;

        public (double, double) Process(double left, double right)
        {
            var size = Math.Max(1, (dsp[0x7d] & 15) * 512);
            if (buffer == null && dsp[0x4d] == 0 && dsp[0x2c] == 0 && dsp[0x3c] == 0) return default;
            if (buffer == null || buffer.Length != size || address != dsp[0x6d])
            {
                address = dsp[0x6d];
                index = 0;
                buffer = new (double, double)[size];
                double Load(int p) => (short)(ram[p & 65535] | ram[(p + 1) & 65535] << 8) / 32768.0;
                for (var i = 0; i < size; i++)
                {
                    var p = address * 256 + i * 4;
                    buffer[i] = (Load(p), Load(p + 2));
                }
            }
            history[head] = buffer[index];
            head = (head + 1) & 7;
            double l = 0, r = 0;
            for (var i = 0; i < 8; i++)
            {
                var gain = (sbyte)dsp[15 + i * 16] / 128.0;
                var tap = history[(head + i) & 7];
                l += gain * tap.L;
                r += gain * tap.R;
            }
            var feedback = (sbyte)dsp[0x0d] / 128.0;
            if ((dsp[0x6c] & 32) == 0)
                buffer[index] = (Math.Clamp(left + feedback * l, -1, 1), Math.Clamp(right + feedback * r, -1, 1));
            if (++index == size) index = 0;
            return (l, r);
        }
    }
}
