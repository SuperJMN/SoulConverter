namespace SoulConverter;

/// <summary>
/// How a Mega Drive target translates 8-bit percussion (noise bursts and NES DPCM drum samples).
/// </summary>
public enum MegaDriveDrums
{
    /// <summary>
    /// Faithful 1:1 translation: 8-bit noise stays on the onboard SN76489 and NES DPCM samples
    /// transcode verbatim to YM2612 channel 6 DAC.
    /// </summary>
    Faithful,

    /// <summary>
    /// Upgrades percussive 8-bit noise bursts and NES DPCM drums into a synthesised Mega Drive
    /// drum kit: punchy 8-bit PCM kicks and snares on YM2612 channel 6 DAC, metallic FM hi-hats
    /// and pitched FM toms on spare FM channels, while leaving sustained non-percussive noise on
    /// the SN76489 and melodic tonal DPCM bass verbatim on the DAC.
    /// </summary>
    Kit,
}
