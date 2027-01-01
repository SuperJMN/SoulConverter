using System.Buffers.Binary;

namespace SoulConverter.Tests.Support;

// Execute only the SPC700 instructions used by the embedded player.
// No knowledge of its stream encoding, RAM layout or the library's DSP.
internal sealed class SpcProbe
{
    private readonly byte[] ram, dsp;
    private int pc, a, y, cycles, timer;
    private bool carry;
    public List<(double Seconds, int Address, int Value)> Writes { get; } = [];

    public SpcProbe(byte[] file)
    {
        Assert.True(file.AsSpan().StartsWith("SNES-SPC700 Sound File Data v0.30\x1a\x1a\x1a\x1e"u8));
        ram = file[256..0x10100];
        dsp = file[0x10100..0x10180];
        pc = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(0x25));
        a = file[0x27];
        y = file[0x29];
        Assert.Equal(0, file[0x2a] & 32);
    }

    public int this[int register] => dsp[register];
    public double Rate(int voice) => (dsp[voice * 16 + 2] + ((dsp[voice * 16 + 3] & 63) << 8)) * 32000.0 / 4096;

    // Filter 0 BRR from the live DSP sample directory.
    public (double[] Wave, int? Loop) Sample(int voice)
    {
        var entry = dsp[0x5d] * 256 + dsp[voice * 16 + 4] * 4;
        var start = Word(entry);
        var loop = Word(entry + 2);
        var samples = new List<double>();
        for (var address = start; address < 65528; address += 9)
        {
            var header = ram[address];
            Assert.Equal(0, header & 12);
            Assert.InRange(header >> 4, 0, 12);
            for (var i = 0; i < 16; i++)
            {
                var value = ram[address + 1 + i / 2];
                var nibble = i % 2 == 0 ? value >> 4 : value & 15;
                samples.Add(((nibble ^ 8) - 8) * (1 << (header >> 4)) / 32768.0);
            }
            if ((header & 1) != 0)
                return (samples.ToArray(), (header & 2) != 0 ? (loop - start) / 9 * 16 : null);
        }
        throw new InvalidDataException("BRR sample has no end");
    }

    private int Word(int i) => ram[i] + 256 * ram[i + 1];
    private int Next() => ram[pc++];

    private void Branch(bool take)
    {
        var delta = (sbyte)Next();
        cycles += take ? 4 : 2;
        if (take) pc += delta;
    }

    public void PlayTo(double seconds)
    {
        while (cycles < seconds * 1024000)
        {
            int address, value;
            switch (Next())
            {
                case 0x8f: value = Next(); ram[Next()] = (byte)value; cycles += 5; break;
                case 0x8d: y = Next(); cycles += 2; break;
                case 0xf7: a = ram[Word(Next()) + y]; cycles += 6; break;
                case 0x30: Branch(a >= 128); break;
                case 0xc4:
                    address = Next();
                    ram[address] = (byte)a;
                    cycles += 4;
                    if (address != 0xf3) break;
                    dsp[ram[0xf2]] = (byte)a;
                    Writes.Add((cycles / 1024000.0, ram[0xf2], a));
                    break;
                case 0x3a:
                    address = Next();
                    if (++ram[address] == 0) ram[address + 1]++;
                    cycles += 6;
                    break;
                case 0x2f: Branch(true); break;
                case 0x28: a &= Next(); cycles += 2; break;
                case 0xd0: Branch(a != 0); break;
                case 0xba: value = Word(Next()); y = value >> 8; a = value & 255; cycles += 5; break;
                case 0xda: address = Next(); ram[address] = (byte)a; ram[address + 1] = (byte)y; cycles += 5; break;
                case 0xe4:
                    Assert.Equal(0xfd, Next());
                    Assert.Equal(1, ram[0xf1] & 1);
                    cycles += 3;
                    var now = cycles / 128 / ram[0xfa];
                    a = (now - timer) & 15;
                    timer = now;
                    break;
                case 0x60: carry = false; cycles += 2; break;
                case 0x84: a = (a + ram[Next()] + (carry ? 1 : 0)) & 255; cycles += 3; break;
                case 0x64: carry = a >= ram[Next()]; cycles += 3; break;
                case 0x90: Branch(!carry); break;
                case 0xa4: a = (a - ram[Next()] - (carry ? 0 : 1)) & 255; cycles += 3; break;
                default: throw new InvalidDataException($"Unknown instruction at {pc - 1:X4}");
            }
        }
    }
}
