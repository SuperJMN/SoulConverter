using SoulConverter.Model;

namespace SoulConverter.Spc;

internal static class SpcLevels
{
    // A mix for eight voices often leaves most of the PSG range unused. Measure
    // the surviving parts, including noise, once for the intro and loop together.
    // Leave solo dynamics alone and limit the lift to four 2 dB PSG steps.
    public const int MaxSteps = 4;

    public static double LinearGain(PolyphonyReduction reduction) =>
        Math.Min(Math.Pow(10, MaxSteps / 10.0), 15.0 / Peak(reduction));

    public static int Peak(PolyphonyReduction reduction)
    {
        if (reduction.Timeline.Source != SoundChip.SnesDsp || reduction.Stats is not { MaxSimultaneousVoices: >= 2 })
            return 15;

        return reduction.Timeline.Frames.Max(f =>
            Math.Max(Math.Max(f.Tone1.Volume, f.Tone2.Volume), Math.Max(f.Tone3.Volume, f.Noise.Volume)));
    }
}
