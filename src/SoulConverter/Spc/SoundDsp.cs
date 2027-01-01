namespace SoulConverter.Spc;

// Advance to the clock of each register access. Pitch modulation needs
// the previous voice's actual sample output at 32 kHz.
internal sealed partial class SoundDsp
{
    private static ReadOnlySpan<int> Periods =>
    [
        0, 2048, 1536, 1280, 1024, 768, 640, 512, 384, 320, 256, 192, 160, 128, 96, 80,
        64, 48, 40, 32, 24, 20, 16, 12, 10, 8, 6, 5, 4, 3, 2, 1,
    ];

    private enum Phase { Attack, Decay, Sustain, Release }

    private sealed class Voice
    {
        public Instrument? Sample;
        public int Envelope, Remainder;
        public Phase Phase;
        public long Position, PitchSum;
        public int PitchCount;
        public bool Trigger;
    }

    private readonly Voice[] voices = [.. Enumerable.Range(0, 8).Select(_ => new Voice())];
    private readonly Dictionary<(int Start, int Loop), Instrument> instruments = [];
    private readonly byte[] registers;
    private readonly byte[] ram;
    public int Writes { get; private set; }

    public SoundDsp(byte[] ram, byte[] registers, float[]? audio)
    {
        this.ram = ram;
        this.audio = audio;
        if (audio != null) echo = new Echo(ram, registers);
        this.registers = registers;
        for (var i = 0; i < 8; i++)
        {
            var envelope = registers[i * 16 + 8] & 127;
            if (envelope == 0 && (registers[0x4c] & 1 << i) == 0) continue;
            Start(i);
            if (envelope == 0) continue;
            voices[i].Envelope = envelope << 4;
            voices[i].Phase = Phase.Sustain;
        }
    }

    private int Word(int address) => ram[address & 65535] | ram[(address + 1) & 65535] << 8;
    private int Pitch(int offset) => registers[offset + 2] | (registers[offset + 3] & 63) << 8;

    private void Start(int i)
    {
        var entry = (registers[0x5d] << 8) + registers[i * 16 + 4] * 4;
        var key = (Start: Word(entry), Loop: Word(entry + 2));
        if (!instruments.TryGetValue(key, out var instrument))
        {
            if (instruments.Count >= 1024) throw new VgmFormatException("SPC changes sample addresses too often");
            instruments.Add(key, instrument = Instrument.Decode(ram, key.Start, key.Loop));
            decodedSamples += instrument.Length;
            if (decodedSamples > 8 * 1024 * 1024) throw new VgmFormatException("SPC sample cache exceeds 32 MiB");
        }
        voices[i] = new Voice { Sample = instrument, Trigger = true };
        registers[0x7c] &= (byte)~(1 << i);
    }

    public int Read(int reg, int clock)
    {
        Sync(clock / 32);
        return registers[reg];
    }

    public void Write(int reg, byte value, int clock)
    {
        Writes++;
        Sync(clock / 32);
        registers[reg] = reg == 0x7c ? (byte)0 : value;
        if (reg is not (0x4c or 0x5c or 0x6c)) return;
        for (var i = 0; i < 8; i++)
        {
            if (reg == 0x6c)
            {
                if ((value & 128) != 0) voices[i].Sample = null;
                continue;
            }
            if ((value & 1 << i) == 0) continue;
            if (reg == 0x4c) Start(i);
            else voices[i].Phase = Phase.Release;
        }
    }

    private void Advance(int i, Instrument sample, int pitch)
    {
        var v = voices[i];
        var offset = i * 16;
        v.Position += pitch;
        v.PitchSum += pitch;
        v.PitchCount++;
        if (v.Position >= (long)sample.Length * 4096)
        {
            registers[0x7c] |= (byte)(1 << i);
            if (!sample.Loops) v.Sample = null;
            else v.Position = sample.LoopStart * 4096L + (v.Position - sample.Length * 4096L) % (sample.LoopLength * 4096L);
        }
        var attack = registers[offset + 5];
        var sustain = registers[offset + 6];
        var gain = registers[offset + 7];
        if (v.Phase == Phase.Release) v.Envelope = Math.Max(0, v.Envelope - 8);
        else if (attack < 128 && gain < 128) v.Envelope = gain * 16;
        else
        {
            v.Remainder++;
            while (true)
            {
                var rate = attack < 128 ? gain & 31 : v.Phase switch
                {
                    Phase.Attack => (attack & 15) * 2 + 1,
                    Phase.Decay => 16 + (attack >> 4 & 7) * 2,
                    _ => sustain & 31,
                };
                if (rate == 0) { v.Remainder = 0; break; }
                if (v.Remainder < Periods[rate]) break;
                v.Remainder -= Periods[rate];
                var change = attack < 128 ? (gain >> 5) switch
                {
                    4 => -32, 5 => -(v.Envelope + 255 >> 8),
                    7 when v.Envelope >= 1536 => 8, _ => 32,
                } : v.Phase == Phase.Attack ? (rate == 31 ? 1024 : 32) : -(v.Envelope + 255 >> 8);
                v.Envelope = Math.Clamp(v.Envelope + change, 0, 2047);
                if (attack >= 128 && v.Phase == Phase.Attack && v.Envelope == 2047) v.Phase = Phase.Decay;
                if (attack >= 128 && v.Phase == Phase.Decay && (v.Envelope >> 8) <= (sustain >> 5)) v.Phase = Phase.Sustain;
                if (change == 0 || (v.Envelope == 2047 && attack < 128)) { v.Remainder %= Periods[rate]; break; }
            }
        }
        registers[offset + 8] = (byte)(v.Sample == null ? 0 : v.Envelope >> 4);
    }

    public void Finish(int clock) => Sync(clock / 32);

    public SpcVoice[] Frame(int clock)
    {
        Sync(clock / 32);
        var snapshot = new SpcVoice[8];
        for (var i = 0; i < voices.Length; i++)
        {
            var v = voices[i];
            if (v.Sample is not { } instrument || (registers[0x6c] & 192) != 0) continue;
            var offset = i * 16;
            var pitch = v.PitchCount > 0 && (registers[0x2d] & 1 << i) != 0
                ? (int)Math.Round((double)v.PitchSum / v.PitchCount) : Pitch(offset);
            v.PitchSum = v.PitchCount = 0;
            var left = Math.Abs((sbyte)registers[offset] * (sbyte)registers[0x0c]);
            var right = Math.Abs((sbyte)registers[offset + 1] * (sbyte)registers[0x1c]);
            var non = (registers[0x3d] & 1 << i) != 0;
            var level = v.Envelope / 2047.0 * Math.Max(left, right) / 8192 * (non ? 1 : instrument.Level);
            var volume = Math.Clamp((int)Math.Round(level * 15), 0, 15);
            if (volume == 0) continue;
            var trigger = v.Trigger;
            v.Trigger = false;
            var period = Periods[registers[0x6c] & 31];
            snapshot[i] = new SpcVoice(instrument, pitch, volume, trigger, left * 4 >= right,
                right * 4 >= left, v.Phase == Phase.Release, non ? 32000.0 / Math.Max(1, period) : 0);
        }
        return snapshot;
    }
}
