using System.Globalization;
using System.Text.Json.Nodes;
using SoulConverter.Analysis;
using SoulConverter.Model;
using SoulConverter.Vgm;
using SoulConverter.Spc;

namespace SoulConverter;

/// <summary>
/// Converts VGM/VGZ logs and Super NES SPC snapshots in either direction for NES,
/// Game Boy, Sega PSG and Mega Drive. Everything happens in memory: bytes in, bytes and warnings
/// out, nothing printed and no files touched.
/// </summary>
public static class VgmConverter
{
    private const double EnvelopeWarnCorrelation = 0.8;
    private const double ActivityWarnAgreement = 0.9;

    /// <summary>
    /// Converts <paramref name="source"/>, an SPC snapshot or a VGM/VGZ log of one of the supported chips
    /// (found from its header), into a standalone SPC snapshot for <see cref="SoundChip.SnesDsp"/>
    /// or an uncompressed VGM for any other <paramref name="target"/>.
    /// Same-chip conversion preserves the decompressed bytes and skips audio analysis.
    /// </summary>
    /// <exception cref="VgmFormatException">The source is not a readable VGM log or SPC snapshot.</exception>
    /// <exception cref="UnsupportedChipException">The source or target uses an unsupported chip.</exception>
    public static ConversionResult Convert(ReadOnlyMemory<byte> source, SoundChip target, ConversionOptions? options = null)
    {
        options ??= ConversionOptions.Default;
        if (!(options.TickHz >= ConversionOptions.MinTickHz && options.TickHz <= ConversionOptions.MaxTickHz))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.TickHz,
                string.Create(CultureInfo.InvariantCulture, $"The tick rate must be between {ConversionOptions.MinTickHz} and {ConversionOptions.MaxTickHz} Hz."));
        }

        var name = options.SourceName ?? "<memory>";
        var data = VgmLogReader.Decompress(source.Span);
        RenderedAudio? reference = null;
        MusicalTimeline timeline;
        if (SpcReader.Recognize(data, name))
        {
            var readOptions = target == SoundChip.SnesDsp ? options with { Analyze = false } : options;
            timeline = SpcReader.Read(data, name, readOptions, target, out reference);
        }
        else
        {
            var input = VgmLogReader.Read(data, name);
            options = ResolveTickRate(input, options);
            timeline = ChipFormats.For(input.Chip).Read(input, options);
        }
        var log = timeline.Log;

        if (log.Chip == target)
        {
            return SameChip(data, log, timeline, options, name);
        }

        var spc = target == SoundChip.SnesDsp;
        var written = spc ? SpcWriter.Write(timeline, options) : ChipFormats.For(target).Write(timeline, options);
        var warnings = new List<ConversionWarning>();
        if (written.Silent)
        {
            warnings.Add(new ConversionWarning(
                WarningCodes.Silent,
                $"the converted log never sounds: nothing the {log.Chip.DisplayName()} log plays can play on the {target.DisplayName()}"));
        }

        if (log.Chip == SoundChip.SnesDsp)
        {
            warnings.Add(new ConversionWarning(WarningCodes.Timbre,
                "SPC sample pitches and envelopes are estimated. The target arrangement approximates the original DSP mix."));
        }
        warnings.AddRange(written.Warnings);

        var settings = new JsonObject
        {
            ["tick_hz"] = options.TickHz,
            ["volume_mode"] = options.VolumeMode == VolumeMode.Envelope ? "envelope" : "retrigger",
            ["transpose_out_of_range"] = options.TransposeOutOfRange,
            ["dpcm"] = spc ? "BRR" : log.Chip == SoundChip.SnesDsp && target == SoundChip.Nes2A03 && written.Sections.ContainsKey("dmc")
                ? "native" : Dmg.Preset.For(options.Dpcm).Name,
        };
        if (target == SoundChip.MegaDriveYm2612)
        {
            settings["md_drums"] = options.MegaDriveDrums == MegaDriveDrums.Kit ? "kit" : "faithful";
        }

        var report = new JsonObject
        {
            ["source"] = SourceSection(log, name),
            ["output"] = OutputSection(written, target),
            ["settings"] = settings,
        };
        foreach (var (key, section) in written.Sections.ToList())
        {
            written.Sections.Remove(key);
            report[key] = section;
        }

        double[]? sourceAudio = null, targetAudio = null;
        var metrics = new JsonObject();
        if (options.Analyze)
        {
            if (reference != null || spc)
                settings["analysis_reference"] = "eight-voice S-DSP synthesis from BRR samples";
            var sourceRender = reference ?? ChipFormats.For(log.Chip).Render(log, timeline.OnGrid ? timeline : null, options.TickHz);
            RenderedAudio targetRender;
            if (spc)
            {
                SpcReader.Read(written.Vgm, "<converted>", options with { DurationSeconds = null }, target, out var rendered);
                targetRender = rendered!;
            }
            else
            {
                targetRender = ChipFormats.For(target).Render(VgmLogReader.Read(written.Vgm, "<converted>"), null, options.TickHz, directTones: true);
            }
            sourceAudio = sourceRender.Samples;
            targetAudio = targetRender.Samples;
            metrics = Metrics.Compare(sourceRender, targetRender, "source", "target", written.ToneMapping);
            var skipNoiseWarning = target == SoundChip.MegaDriveYm2612 && options.MegaDriveDrums == MegaDriveDrums.Kit;
            AddMetricWarnings(warnings, metrics, skipNoiseWarning);
        }

        report["metrics"] = metrics;
        var warningArray = new JsonArray();
        foreach (var warning in warnings)
        {
            warningArray.Add(warning.Message);
        }

        report["warnings"] = warningArray;
        return new ConversionResult(
            written.Vgm, log.Chip, target, warnings, written.Silent, report, ReportText.Render(report), sourceAudio, targetAudio, options.Dpcm);
    }

    /// <summary>Converts a log read from <paramref name="source"/> to the end.</summary>
    /// <exception cref="VgmFormatException">The source is not a readable VGM log or SPC snapshot, or is too large.</exception>
    public static ConversionResult Convert(Stream source, SoundChip target, ConversionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Convert(VgmLogReader.ReadAtMost(source), target, options);
    }

    /// <summary>The chip an SPC snapshot or a VGM/VGZ log drives, from its header.</summary>
    /// <exception cref="VgmFormatException">The source is not a readable VGM log or SPC snapshot.</exception>
    /// <exception cref="UnsupportedChipException">The source drives a chip that is not supported.</exception>
    public static SoundChip DetectChip(ReadOnlyMemory<byte> source, string? sourceName = null)
    {
        var data = VgmLogReader.Decompress(source.Span);
        var name = sourceName ?? "<memory>";
        return SpcReader.Recognize(data, name) ? SoundChip.SnesDsp : VgmLogReader.DetectChip(data, name);
    }

    /// <summary>
    /// Decodes distinct NES DPCM or Mega Drive DAC samples and classifies their musical roles.
    /// Returns an empty list for other supported sources.
    /// </summary>
    public static IReadOnlyList<DpcmSample> AnalyzeDpcm(ReadOnlyMemory<byte> source, ConversionOptions? options = null)
    {
        options ??= ConversionOptions.Default;
        var data = VgmLogReader.Decompress(source.Span);
        if (SpcReader.Recognize(data, options.SourceName ?? "<memory>")) return [];
        var log = VgmLogReader.Read(data, options.SourceName ?? "<memory>");
        if (log.Chip is not (SoundChip.Nes2A03 or SoundChip.MegaDriveYm2612))
        {
            return [];
        }

        options = ResolveTickRate(log, options);
        var timeline = ChipFormats.For(log.Chip).Read(log, options);
        var refs = timeline.Frames.Where(frame => frame.Dmc is { Started: true, Sample: not null }).Select(frame => frame.Dmc.Sample!);
        return
        [
            .. Dmg.Dpcm.AnalyzeAll(log.DpcmRom, refs, options.DpcmRoles, timeline.PcmSamples).Select(entry => new DpcmSample(
                entry.Key.Address,
                entry.Key.Length,
                entry.Key.RateIndex,
                entry.Value.Decoded.RateHz,
                entry.Value.Role,
                entry.Value.Confidence,
                [.. entry.Value.Decoded.Waveform.Select(value => (double)value)])),
        ];
    }

    private static ConversionOptions ResolveTickRate(VgmLog log, ConversionOptions options) =>
        !options.HasExplicitTickHz && log.RateHz > 0 && log.RateHz != options.TickHz
            ? options with { TickHz = log.RateHz }
            : options;

    private static ConversionResult SameChip(byte[] data, VgmLog log, MusicalTimeline timeline, ConversionOptions options, string name)
    {
        var silent = !timeline.Frames.Any(frame => frame.AnyVoicePlaying || frame.Dmc.Started);
        var warnings = new List<ConversionWarning>();
        if (silent)
        {
            warnings.Add(new ConversionWarning(WarningCodes.Silent, $"the {log.Chip.DisplayName()} log never sounds"));
        }

        var warningArray = new JsonArray();
        foreach (var warning in warnings)
        {
            warningArray.Add(warning.Message);
        }

        var report = new JsonObject
        {
            ["source"] = SourceSection(log, name),
            ["output"] = new JsonObject
            {
                ["system"] = log.Chip.DisplayName(),
                ["bytes"] = data.Length,
                ["duration_seconds"] = Math.Round(log.DurationSeconds, 3),
                ["register_writes"] = log.DspWriteCount ?? log.Writes.Count,
                ["commands"] = log.Chip == SoundChip.SnesDsp ? new JsonArray() : Commands(data),
                ["unchanged"] = true,
            },
            ["settings"] = new JsonObject { ["tick_hz"] = options.TickHz },
            ["metrics"] = new JsonObject(),
            ["warnings"] = warningArray,
        };
        return new ConversionResult(data, log.Chip, log.Chip, warnings, silent, report, ReportText.Render(report), null, null, options.Dpcm);
    }

    private static JsonObject SourceSection(VgmLog log, string name) => new()
    {
        ["name"] = name,
        ["system"] = log.Chip.DisplayName(),
        ["clock_hz"] = log.ClockHz,
        ["vgm_version"] = log.Chip == SoundChip.SnesDsp ? null : log.VersionText,
        ["total_samples"] = log.TotalSamples,
        ["duration_seconds"] = Math.Round(log.DurationSeconds, 3),
        ["loop_sample"] = log.LoopSample,
        ["register_writes"] = log.DspWriteCount ?? log.Writes.Count,
    };

    private static JsonObject OutputSection(ChipWriteResult written, SoundChip target)
    {
        var output = new JsonObject
        {
            ["system"] = target.DisplayName(),
            ["bytes"] = written.Vgm.Length,
            ["duration_seconds"] = target == SoundChip.SnesDsp ? null : Math.Round(BitConverter.ToUInt32(written.Vgm, 0x18) / (double)VgmLog.SampleRate, 3),
            ["register_writes"] = written.RegisterWrites,
            ["commands"] = target == SoundChip.SnesDsp ? new JsonArray() : Commands(written.Vgm),
        };
        foreach (var (key, value) in written.Output.ToList())
        {
            written.Output.Remove(key);
            output[key] = value;
        }

        return output;
    }

    // The VGM command bytes a log uses, e.g. to check it stays inside what an importer accepts.
    private static JsonArray Commands(byte[] vgm)
    {
        var offset = (int)BitConverter.ToUInt32(vgm, 0x34);
        offset = offset == 0 ? 0x40 : offset + 0x34;
        var commands = new SortedSet<int>();
        while (offset < vgm.Length)
        {
            var command = vgm[offset];
            commands.Add(command);
            if (command == 0x66)
            {
                break;
            }

            offset += command switch
            {
                0xB3 or 0xB4 or 0x52 or 0x53 or 0x61 => 3,
                0x50 or 0x4F or 0x94 => 2,
                0x67 => 7 + (int)BitConverter.ToUInt32(vgm, offset + 3),
                0xE0 or 0x90 or 0x91 or 0x95 => 5,
                0x92 => 6,
                0x93 => 11,
                _ => 1,
            };
        }

        var array = new JsonArray();
        foreach (var command in commands)
        {
            array.Add($"0x{command:X2}");
        }

        return array;
    }

    private static void AddMetricWarnings(List<ConversionWarning> warnings, JsonObject metrics, bool skipNoiseActivity = false)
    {
        var envelope = metrics["envelope_correlation"]!.GetValue<double>();
        if (envelope < EnvelopeWarnCorrelation)
        {
            warnings.Add(new ConversionWarning(
                WarningCodes.Metrics,
                string.Create(CultureInfo.InvariantCulture, $"envelope correlation is {envelope:0.00}; the loudness shape of the conversion differs noticeably from the source.")));
        }

        foreach (var (name, channel) in metrics["channels"]!.AsObject())
        {
            if (skipNoiseActivity && name == "noise")
            {
                continue;
            }

            var agreement = channel!["activity_agreement"]!.GetValue<double>();
            if (agreement < ActivityWarnAgreement)
            {
                warnings.Add(new ConversionWarning(
                    WarningCodes.Metrics,
                    string.Create(CultureInfo.InvariantCulture, $"{name}: channel on/off agreement is {agreement:0.00}; notes start or stop at different times.")));
            }
        }
    }
}

/// <summary>One decoded NES DPCM or Mega Drive DAC sample at a particular playback rate.</summary>
/// <param name="Address">NES DMC address, Mega Drive PCM bank offset or synthetic ID for direct DAC writes.</param>
/// <param name="Length">Its length in bytes.</param>
/// <param name="RateIndex">NES DMC rate index (0–15) or the rounded Mega Drive sample rate in Hz.</param>
/// <param name="RateHz">Sample rate of <paramref name="Waveform"/> in Hz.</param>
/// <param name="Role">Musical role assigned by the classifier or a manual override.</param>
/// <param name="Confidence">How sure the classifier is, 0-1; 1 for a role forced by hand.</param>
/// <param name="Waveform">The decoded samples, in -1..1.</param>
public sealed record DpcmSample(int Address, int Length, int RateIndex, double RateHz, DpcmRole Role, double Confidence, IReadOnlyList<double> Waveform);
