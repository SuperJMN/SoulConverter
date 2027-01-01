namespace SoulConverter.Spc;

// The sound CPU runs independently of the SNES main CPU. Timer reads clear
// their counters, while writes to the four output ports never change input.
internal sealed class Spc700(byte[] ram, ReadOnlySpan<byte> header, SoundDsp dsp)
{
    private const int C = 1, Z = 2, I = 4, H = 8, B = 16, P = 32, V = 64, N = 128;
    private int pc = header[0x25] | header[0x26] << 8;
    private int a = header[0x27], x = header[0x28], y = header[0x29], flags = header[0x2a], sp = header[0x2b];
    private readonly int[] last = new int[3];
    private readonly int[] steps = new int[3];
    private int clock;
    private bool stopped;
    private int Page => (flags & P) << 3;
    private int Ya => y << 8 | a;

    // Base instruction costs. Conditional branches add two when taken.
    private static ReadOnlySpan<byte> Cycles =>
    [
        2, 8, 4, 5, 3, 4, 3, 6, 2, 6, 5, 4, 5, 4, 6, 8,
        2, 8, 4, 5, 4, 5, 5, 6, 5, 5, 6, 5, 2, 2, 4, 6,
        2, 8, 4, 5, 3, 4, 3, 6, 2, 6, 5, 4, 5, 4, 5, 4,
        2, 8, 4, 5, 4, 5, 5, 6, 5, 5, 6, 5, 2, 2, 3, 8,
        2, 8, 4, 5, 3, 4, 3, 6, 2, 6, 4, 4, 5, 4, 6, 6,
        2, 8, 4, 5, 4, 5, 5, 6, 5, 5, 4, 5, 2, 2, 4, 3,
        2, 8, 4, 5, 3, 4, 3, 6, 2, 6, 4, 4, 5, 4, 5, 5,
        2, 8, 4, 5, 4, 5, 5, 6, 5, 5, 5, 5, 2, 2, 3, 6,
        2, 8, 4, 5, 3, 4, 3, 6, 2, 6, 5, 4, 5, 2, 4, 5,
        2, 8, 4, 5, 4, 5, 5, 6, 5, 5, 5, 5, 2, 2, 12, 5,
        3, 8, 4, 5, 3, 4, 3, 6, 2, 6, 4, 4, 5, 2, 4, 4,
        2, 8, 4, 5, 4, 5, 5, 6, 5, 5, 5, 5, 2, 2, 3, 4,
        3, 8, 4, 5, 4, 5, 4, 7, 2, 5, 6, 4, 5, 2, 4, 9,
        2, 8, 4, 5, 5, 6, 6, 7, 4, 5, 5, 5, 2, 2, 6, 3,
        2, 8, 4, 5, 3, 4, 3, 6, 2, 4, 5, 3, 4, 3, 4, 3,
        2, 8, 4, 5, 4, 5, 5, 6, 3, 4, 5, 4, 2, 2, 4, 3,
    ];

    public void RunUntil(int until)
    {
        while (!stopped && clock < until)
        {
            var op = Fetch();
            clock += Cycles[op];
            Step(op);
        }
    }

    private void Timer(int i)
    {
        var shift = i == 2 ? 4 : 7;
        var now = clock >> shift;
        if ((ram[0xf1] & (1 << i)) != 0)
        {
            var interval = ram[0xfa + i] == 0 ? 256 : ram[0xfa + i];
            steps[i] += now - last[i];
            ram[0xfd + i] = (byte)((ram[0xfd + i] + steps[i] / interval) & 15);
            steps[i] %= interval;
        }
        last[i] = now;
    }

    private int Read(int address)
    {
        address &= 0xffff;
        if (address is < 0xf0 or > 0xff) return ram[address];
        if (address == 0xf3) return dsp.Read(ram[0xf2] & 127, clock);
        if (address < 0xfd) return address is 0xf0 or 0xf1 or >= 0xfa ? 0 : ram[address];
        Timer(address - 0xfd);
        var count = ram[address];
        ram[address] = 0;
        return count;
    }

    private void Write(int address, int value)
    {
        address &= 0xffff;
        switch (address)
        {
            case 0xf1:
                for (var i = 0; i < 3; i++)
                {
                    Timer(i);
                    if ((value & ~ram[address] & (1 << i)) == 0) continue;
                    steps[i] = ram[0xfd + i] = 0;
                }
                if ((value & 16) != 0) ram[0xf4] = ram[0xf5] = 0;
                if ((value & 32) != 0) ram[0xf6] = ram[0xf7] = 0;
                break;
            case 0xf3:
                if (ram[0xf2] < 128) dsp.Write(ram[0xf2], (byte)value, clock);
                return;
            case >= 0xf4 and <= 0xf7 or >= 0xfd and <= 0xff: return;
            case >= 0xfa and <= 0xfc: Timer(address - 0xfa); break;
        }
        ram[address] = (byte)value;
    }

    private int Fetch() => ram[pc++ & 65535];
    private int Absolute() => Fetch() | Fetch() << 8;
    private int Direct(int index = 0) => Page | ((Fetch() + index) & 255);
    private int Next(int d) => Page | ((d + 1) & 255);
    private int Word(int d) => Read(d) | Read(Next(d)) << 8;
    private void Push(int value) => ram[256 + (sp-- & 255)] = (byte)value;
    private int Pop() => ram[256 + (++sp & 255)];

    private void Call(int address)
    {
        Push(pc >> 8);
        Push(pc);
        pc = address;
    }

    private void Branch(bool take)
    {
        var delta = (sbyte)Fetch();
        if (!take) return;
        pc += delta;
        clock += 2;
    }

    private void Flag(int mask, bool on) => flags = on ? flags | mask : flags & ~mask;

    private int Nz(int value)
    {
        value &= 255;
        flags = (flags & ~(N | Z)) | (value & N) | (value == 0 ? Z : 0);
        return value;
    }

    private void Nz16(int value)
    {
        Flag(Z, (value & 65535) == 0);
        Flag(N, (value & 0x8000) != 0);
    }

    private int Add(int left, int right)
    {
        var result = left + right + (flags & C);
        Flag(H, ((left ^ right ^ result) & 16) != 0);
        Flag(V, ((left ^ result) & (right ^ result) & 128) != 0);
        Flag(C, result > 255);
        return Nz(result);
    }

    private int Compare(int left, int right)
    {
        Flag(C, left >= right);
        Nz(left - right);
        return left;
    }

    private int Alu(int group, int left, int right) => group switch
    {
        0 => Nz(left | right),
        1 => Nz(left & right),
        2 => Nz(left ^ right),
        3 => Compare(left, right),
        4 => Add(left, right),
        _ => Add(left, right ^ 255),
    };

    private int Modify(int group, int value)
    {
        var carry = flags & C;
        if (group < 4) Flag(C, (value & (group < 2 ? 128 : 1)) != 0);
        return Nz(group switch
        {
            0 => value << 1,
            1 => value << 1 | carry,
            2 => value >> 1,
            3 => value >> 1 | carry << 7,
            4 => value - 1,
            _ => value + 1,
        });
    }

    private int Address(int op) => (op & 31) switch
    {
        4 => Direct(),
        5 => Absolute(),
        6 => Page | x,
        7 => Word(Direct(x)),
        20 => Direct(x),
        21 => Absolute() + x,
        22 => Absolute() + y,
        _ => Word(Direct()) + y,
    };

    // The upper three bits select a family (OR, AND, EOR, CMP, ADC,
    // SBC, store or load). The low five select a shared operand form.
    private void Step(int op)
    {
        var lo = op & 15;
        var group = op >> 5;
        var odd = (op & 16) != 0;
        int d, value;
        if (lo is >= 4 and <= 7)
        {
            d = Address(op);
            if (group == 6) Write(d, a);
            else a = group == 7 ? Nz(Read(d)) : Alu(group, a, Read(d));
            return;
        }
        if (group < 6 && lo is 8 or 9)
        {
            if (lo == 8 && !odd) a = Alu(group, a, Fetch());
            else
            {
                value = lo == 8 ? Fetch() : Read(odd ? Page | y : Direct());
                d = odd && lo == 9 ? Page | x : Direct();
                var result = Alu(group, Read(d), value);
                if (group != 3) Write(d, result);
            }
            return;
        }
        if (group < 6 && lo is 11 or 12)
        {
            if (odd && lo == 12) a = Modify(group, a);
            else
            {
                d = lo == 12 ? Absolute() : Direct(odd ? x : 0);
                Write(d, Modify(group, Read(d)));
            }
            return;
        }
        if (lo == 1)
        {
            d = 0xffde - (op >> 4) * 2;
            Call(ram[d] | ram[d + 1] << 8);
            return;
        }
        if (lo is 2 or 3)
        {
            d = Direct();
            var mask = 1 << group;
            value = Read(d);
            if (lo == 3) Branch(((value & mask) != 0) != odd);
            else Write(d, odd ? value & ~mask : value | mask);
            return;
        }
        if (lo == 0 && odd)
        {
            var mask = (op >> 6) switch { 0 => N, 1 => V, 2 => C, _ => Z };
            Branch(((flags & mask) != 0) == ((op & 32) != 0));
            return;
        }
        if (lo == 10 && !odd)
        {
            var operand = Absolute();
            d = operand & 8191;
            var mask = 1 << (operand >> 13);
            value = Read(d);
            var bit = (value & mask) != 0;
            switch (group)
            {
                case 0: case 1: Flag(C, (flags & C) != 0 || bit != (group == 1)); break;
                case 2: case 3: Flag(C, (flags & C) != 0 && bit != (group == 3)); break;
                case 4: if (bit) flags ^= C; break;
                case 5: Flag(C, bit); break;
                case 6: Write(d, (flags & C) != 0 ? value | mask : value & ~mask); break;
                case 7: Write(d, value ^ mask); break;
            }
            return;
        }
        switch (op)
        {
            case 0x00: break;
            case 0x0d: Push(flags); break;
            case 0x0e: case 0x4e:
                d = Absolute();
                value = Read(d);
                Nz(a - value);
                Write(d, op == 0x0e ? value | a : value & ~a);
                break;
            case 0x0f:
                Call(ram[0xffde] | ram[0xffdf] << 8);
                Push(flags);
                flags = (flags | B) & ~I;
                break;
            case 0x1a: case 0x3a:
                d = Direct();
                value = Word(d) + (op == 0x1a ? -1 : 1);
                Write(d, value);
                Write(Next(d), value >> 8);
                Nz16(value);
                break;
            case 0x1d: x = Nz(x - 1); break;
            case 0x1e: Compare(x, Read(Absolute())); break;
            case 0x1f:
                d = Absolute() + x;
                pc = Read(d) | Read(d + 1) << 8;
                break;
            case 0x20: flags &= ~P; break;
            case 0x2d: Push(a); break;
            case 0x2e: case 0xde: Branch(a != Read(Direct(op == 0xde ? x : 0))); break;
            case 0x2f: value = (sbyte)Fetch(); pc += value; break;
            case 0x3d: x = Nz(x + 1); break;
            case 0x3e: Compare(x, Read(Direct())); break;
            case 0x3f: Call(Absolute()); break;
            case 0x40: flags |= P; break;
            case 0x4d: Push(x); break;
            case 0x4f: Call(0xff00 | Fetch()); break;
            case 0x5a:
                value = Word(Direct());
                Flag(C, Ya >= value);
                Nz16(Ya - value);
                break;
            case 0x5d: x = Nz(a); break;
            case 0x5e: Compare(y, Read(Absolute())); break;
            case 0x5f: pc = Absolute(); break;
            case 0x60: flags &= ~C; break;
            case 0x6d: Push(y); break;
            case 0x6e:
                d = Direct();
                value = (Read(d) - 1) & 255;
                Write(d, value);
                Branch(value != 0);
                break;
            case 0x6f: pc = Pop() | Pop() << 8; break;
            case 0x7a: case 0x9a:
                value = Word(Direct());
                if (op == 0x9a) value ^= 65535;
                var sum = Ya + value + (op == 0x9a ? 1 : 0);
                Flag(C, sum > 65535);
                Flag(H, ((Ya ^ value ^ sum) & 4096) != 0);
                Flag(V, ((Ya ^ sum) & (value ^ sum) & 32768) != 0);
                Nz16(sum);
                a = sum & 255;
                y = sum >> 8 & 255;
                break;
            case 0x7d: a = Nz(x); break;
            case 0x7e: Compare(y, Read(Direct())); break;
            case 0x7f: flags = Pop(); pc = Pop() | Pop() << 8; break;
            case 0x80: flags |= C; break;
            case 0x8d: y = Nz(Fetch()); break;
            case 0x8e: flags = Pop(); break;
            case 0x8f: value = Fetch(); Write(Direct(), value); break;
            case 0x9d: x = Nz(sp); break;
            case 0x9e:
                value = Ya;
                Flag(H, (y & 15) >= (x & 15));
                Flag(V, y >= x);
                if (y < 2 * x) { a = Nz(value / x); y = value % x; }
                else { a = Nz(255 - (value - x * 512) / (256 - x)); y = x + (value - x * 512) % (256 - x); }
                break;
            case 0x9f: a = Nz(a >> 4 | a << 4); break;
            case 0xa0: flags |= I; break;
            case 0xad: Compare(y, Fetch()); break;
            case 0xae: a = Pop(); break;
            case 0xaf: Write(Page | x, a); x = (x + 1) & 255; break;
            case 0xba: value = Word(Direct()); Nz16(value); a = value & 255; y = value >> 8; break;
            case 0xbd: sp = x; break;
            case 0xbe:
                if ((flags & C) == 0 || a > 0x99) { a = (a - 96) & 255; flags &= ~C; }
                if ((flags & H) == 0 || (a & 15) > 9) a -= 6;
                a = Nz(a);
                break;
            case 0xbf: a = Nz(Read(Page | x)); x = (x + 1) & 255; break;
            case 0xc0: flags &= ~I; break;
            case 0xc8: Compare(x, Fetch()); break;
            case 0xc9: Write(Absolute(), x); break;
            case 0xcb: Write(Direct(), y); break;
            case 0xcc: Write(Absolute(), y); break;
            case 0xcd: x = Nz(Fetch()); break;
            case 0xce: x = Pop(); break;
            case 0xcf: value = a * y; a = value & 255; y = Nz(value >> 8); break;
            case 0xd8: Write(Direct(), x); break;
            case 0xd9: Write(Direct(y), x); break;
            case 0xda: d = Direct(); Write(d, a); Write(Next(d), y); break;
            case 0xdb: Write(Direct(x), y); break;
            case 0xdc: y = Nz(y - 1); break;
            case 0xdd: a = Nz(y); break;
            case 0xdf:
                if ((flags & C) != 0 || a > 0x99) { a += 96; flags |= C; }
                if ((flags & H) != 0 || (a & 15) > 9) a += 6;
                a = Nz(a);
                break;
            case 0xe0: flags &= ~(V | H); break;
            case 0xe8: a = Nz(Fetch()); break;
            case 0xe9: x = Nz(Read(Absolute())); break;
            case 0xeb: y = Nz(Read(Direct())); break;
            case 0xec: y = Nz(Read(Absolute())); break;
            case 0xed: flags ^= C; break;
            case 0xee: y = Pop(); break;
            case 0xef: case 0xff: stopped = true; break;
            case 0xf8: x = Nz(Read(Direct())); break;
            case 0xf9: x = Nz(Read(Direct(y))); break;
            case 0xfa: value = Read(Direct()); Write(Direct(), value); break;
            case 0xfb: y = Nz(Read(Direct(x))); break;
            case 0xfc: y = Nz(y + 1); break;
            case 0xfd: y = Nz(a); break;
            case 0xfe: y = (y - 1) & 255; Branch(y != 0); break;
        }
    }
}
