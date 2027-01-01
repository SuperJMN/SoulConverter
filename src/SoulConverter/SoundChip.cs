namespace SoulConverter;

/// <summary>A sound chip SoulConverter can read.</summary>
public enum SoundChip
{
    /// <summary>The NES / Famicom 2A03 APU: two pulses, a triangle, noise and a DPCM sample channel.</summary>
    Nes2A03,

    /// <summary>The Game Boy DMG APU: two squares, a wave channel and noise.</summary>
    GameBoyDmg,

    /// <summary>The SN76489 PSG of the Master System and the Game Gear: three square tones and noise.</summary>
    Sn76489,

    /// <summary>The Sega Mega Drive / Genesis sound hardware: YM2612 (6 FM channels + DAC) with companion SN76489 PSG.</summary>
    MegaDriveYm2612,

    /// <summary>The Super NES S-DSP, read from an SPC snapshot. Input only.</summary>
    SnesDsp,
}

/// <summary>Names for <see cref="SoundChip"/> values.</summary>
public static class SoundChipExtensions
{
    /// <summary>The chip's name as people write it, e.g. "NES 2A03".</summary>
    public static string DisplayName(this SoundChip chip) => chip switch
    {
        SoundChip.Nes2A03 => "NES 2A03",
        SoundChip.GameBoyDmg => "Game Boy DMG",
        SoundChip.Sn76489 => "SN76489",
        SoundChip.MegaDriveYm2612 => "Mega Drive YM2612",
        SoundChip.SnesDsp => "SNES S-DSP",
        _ => throw new ArgumentOutOfRangeException(nameof(chip), chip, null),
    };
}
