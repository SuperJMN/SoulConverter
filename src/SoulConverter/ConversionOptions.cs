namespace SoulConverter;

/// <summary>How a log is converted. The defaults suit a build that only needs the target log.</summary>
public sealed record ConversionOptions
{
    private readonly double? tickHz;

    /// <summary>The default options.</summary>
    public static ConversionOptions Default { get; } = new();

    /// <summary>The fallback <see cref="TickHz"/> when the VGM header declares no playback rate.</summary>
    public const double DefaultTickHz = 60.0;

    /// <summary>The lowest <see cref="TickHz"/> accepted.</summary>
    public const double MinTickHz = 1.0;

    /// <summary>The highest <see cref="TickHz"/> accepted.</summary>
    public const double MaxTickHz = 1000.0;

    /// <summary>
    /// The resolution of the conversion grid, in ticks per second. When left unset, follows the
    /// VGM header's playback rate (<c>0x24</c>, e.g. 50 Hz for PAL logs) and falls back to 60 Hz;
    /// raise it when the source updates a voice several times per frame (fast arpeggios), at the
    /// cost of size. Between <see cref="MinTickHz"/> and <see cref="MaxTickHz"/>.
    /// </summary>
    public double TickHz
    {
        get => tickHz ?? DefaultTickHz;
        init => tickHz = value;
    }

    internal bool HasExplicitTickHz => tickHz.HasValue;

    /// <summary>How a Game Boy target follows the source's volume. Defaults to <see cref="VolumeMode.Envelope"/>.</summary>
    public VolumeMode VolumeMode { get; init; } = VolumeMode.Envelope;

    /// <summary>
    /// Raise notes below the target's range by whole octaves (and report it). When false, a Game
    /// Boy target clamps them to its lowest note instead.
    /// </summary>
    public bool TransposeOutOfRange { get; init; } = true;

    /// <summary>What a Game Boy DMG or SN76489 target does with source DPCM or YM2612 DAC samples.</summary>
    public DpcmStrategy Dpcm { get; init; } = DpcmStrategy.Off;

    /// <summary>Roles forced by hand for DPCM samples, by sample address (e.g. <c>0xEA80</c>).</summary>
    public IReadOnlyDictionary<int, DpcmRole>? DpcmRoles { get; init; }

    /// <summary>
    /// How a Mega Drive target translates 8-bit noise and NES DPCM percussion. Defaults to
    /// <see cref="MegaDriveDrums.Faithful"/>.
    /// </summary>
    public MegaDriveDrums MegaDriveDrums { get; init; } = MegaDriveDrums.Faithful;

    /// <summary>Override SPC input playback time in seconds, bypassing tagged fades and loop detection. Range (0, 600].</summary>
    public double? DurationSeconds { get; init; }

    /// <summary>Use the YM2612 DAC for sampled SPC percussion. Disable for FM-only players.</summary>
    public bool SpcUseDac { get; init; } = true;

    /// <summary>
    /// Also render both logs and measure how alike they sound: fills <see cref="ConversionResult.SourceAudio"/>,
    /// <see cref="ConversionResult.TargetAudio"/> and the report's metrics. Off by default because
    /// a build does not need it and rendering takes far longer than converting.
    /// </summary>
    public bool Analyze { get; init; }

    /// <summary>A name for the log in error messages and in the report, e.g. its file name.</summary>
    public string? SourceName { get; init; }
}
