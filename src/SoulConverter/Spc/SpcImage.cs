using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace SoulConverter.Spc;

// Page 0 holds the stream pointers, page 1 is the stack, page 2 is code.
// The directory occupies pages 3-6. Sequence and BRR grow towards each other.
internal static class SpcImage
{
    public const int Directory = 0x300, Sequence = 0x700, BankEnd = 0xffc0;
    public const int TimerHz = 2000;
    private const int Entry = 0x200;

    // Commands $00-$7f write the following byte to the DSP. $81-$ff wait
    // 1-127 timer counts. $80 restores the loop pointer. Timer 0 runs freely
    // so the time spent sending register writes counts towards the next wait.
    private static ReadOnlySpan<byte> Player =>
    [
        0x8f, 4, 0xfa,         // mov $fa,#4
        0x8f, 1, 0xf1,         // mov $f1,#1
        0x8d, 0,               // reset: mov y,#0
        0xf7, 0,               // next: mov a,[$00]+y
        0x30, 0x0c,            // bmi control
        0xc4, 0xf2,            // mov $f2,a
        0x3a, 0,               // incw $00
        0xf7, 0,               // mov a,[$00]+y
        0xc4, 0xf3,            // mov $f3,a
        0x3a, 0,               // incw $00
        0x2f, 0xf0,            // bra next
        // control
        0x28, 0x7f,            // and a,#$7f
        0xd0, 6,               // bne delay
        0xba, 2,               // movw ya,$02
        0xda, 0,               // movw $00,ya
        0x2f, 0xe4,            // bra reset
        0xc4, 5,               // delay: mov $05,a
        0x3a, 0,               // incw $00
        0xe4, 0xfd,            // poll: mov a,$fd
        0x60,                  // clrc
        0x84, 4,               // adc a,$04
        0xc4, 4,               // mov $04,a
        0x64, 5,               // cmp a,$05
        0x90, 0xf5,            // bcc poll
        0xa4, 5,               // sbc a,$05
        0xc4, 4,               // mov $04,a
        0x2f, 0xd1,            // bra next
    ];

    public static void Word(Span<byte> data, int offset, int value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(data[offset..], checked((ushort)value));

    public static byte[] Build(byte[] ram, int repeat, int duration, int? intro, byte[]? gd3, string? name)
    {
        var file = new byte[0x10218];
        "SNES-SPC700 Sound File Data v0.30\x1a\x1a\x1a\x1e"u8.CopyTo(file);
        Word(file, 0x25, Entry);
        file[0x2b] = 0xef;
        var tags = Encoding.Unicode.GetString(gd3 ?? []).Split('\0');
        void Field(int offset, string text) =>
            Encoding.Latin1.GetBytes(text.AsSpan(0, Math.Min(32, text.Length)), file.AsSpan(offset));
        Field(0x2e, tags[0].Length > 0 ? tags[0] : Path.GetFileNameWithoutExtension(name) ?? "");
        Field(0x4e, tags.ElementAtOrDefault(2) ?? "");
        Field(0xb1, tags.ElementAtOrDefault(6) ?? "");
        Field(0xa9, ((duration + TimerHz - 1) / TimerHz).ToString("D3", CultureInfo.InvariantCulture));
        Field(0xac, "00000");

        Word(ram, 0, Sequence);
        Word(ram, 2, repeat);
        Player.CopyTo(ram.AsSpan(Entry));
        ram.CopyTo(file, 0x100);
        var dsp = file.AsSpan(0x10100, 128);
        dsp[0x5d] = Directory >> 8;
        dsp[0x0c] = dsp[0x1c] = 110;
        dsp[0x6c] = 0x20; // Disable echo writes so they cannot overwrite the player.
        for (var i = 0; i < 8; i++) dsp[i * 16 + 7] = 127; // direct GAIN

        // xid6 keeps fractional seconds and the exact loop even for short effects.
        "xid6"u8.CopyTo(file.AsSpan(0x10200));
        file[0x10204] = 16;
        void Time(int offset, byte id, int ticks)
        {
            file[offset] = id;
            file[offset + 1] = file[offset + 2] = 4;
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(offset + 4), ticks * (64000 / TimerHz));
        }
        Time(0x10208, 0x30, intro ?? 0);
        Time(0x10210, intro.HasValue ? (byte)0x31 : (byte)0x32, duration - (intro ?? 0));
        return file;
    }
}
