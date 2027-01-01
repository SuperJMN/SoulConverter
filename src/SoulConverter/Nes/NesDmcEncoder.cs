using SoulConverter.Analysis;
using SoulConverter.Dmg;
using SoulConverter.Model;

namespace SoulConverter.Nes;

internal sealed record NesDmcBlock(int Address, byte[] Payload);

internal sealed record NesDmcEntry(int Address, int AddressByte, int LengthByte, int RateIndex, int DurationSamples);

internal sealed class NesDmcPlan
{
    public static NesDmcPlan Empty { get; } = new();

    public List<NesDmcBlock> Blocks { get; } = [];

    public Dictionary<SampleRef, NesDmcEntry> Entries { get; } = [];

    public int TotalTriggers { get; set; }

    public int PlayableHits { get; set; }

    public int PlacedHits { get; set; }

    public int SkippedArtifacts { get; set; }

    public int DroppedOverflow { get; set; }

    public bool HasSampleData { get; set; }

    public int TotalRomBytes => Blocks.Sum(block => block.Payload.Length);
}

/// <summary>
/// Transcodes decoded PCM sample triggers (such as Mega Drive YM2612 channel 6 DAC drums) into
/// native 1-bit NES 2A03 DPCM blocks packed on 64-byte boundaries within <c>$C000-$FFFF</c>.
/// </summary>
internal static class NesDmcEncoder
{
    private const int DmcBaseAddress = 0xC000;
    private const int DmcEndAddress = 0x10000;
    private const int DmcAlignment = 64;
    private const int InitialLevel = 64;
    private const int DeltaStep = 2;
    private const int LevelMax = 127;
    private const int MaxLengthByte = 255;

    // 1-bit DPCM's maximum undistorted amplitude scales with its bit rate (slope = ±2 steps/bit),
    // so encoding drums at the top DMC rate (index 15, 33.1 kHz) when ROM space permits avoids
    // slope overload on bright snare cracks and gives full-swing punch, falling back to lower rates
    // only if the 16 KB DMC bank runs tight.
    private const int PreferredMinRateIndex = 15;
    private const int FallbackMinRateIndex = 13;
    private const double TargetNormalizedRms = 0.42;
    private const double MaxCompressionDrive = 2.4;

    public static NesDmcPlan Plan(MusicalTimeline timeline, IReadOnlyDictionary<int, DpcmRole>? roleOverrides)
    {
        var triggers = new List<SampleRef>();
        foreach (var frame in timeline.Frames)
        {
            if (frame.Dmc is { Started: true, Sample: { } sample })
            {
                triggers.Add(sample);
            }
        }

        if (triggers.Count == 0)
        {
            return NesDmcPlan.Empty;
        }

        var hasSampleData = timeline.PcmSamples is { Count: > 0 } || timeline.Log.DpcmRom.Count > 0;
        var plan = new NesDmcPlan
        {
            TotalTriggers = triggers.Count,
            HasSampleData = hasSampleData,
        };
        if (!hasSampleData)
        {
            return plan;
        }

        // SPC has already separated the BRR percussion from the melodic instruments.
        var analyses = timeline.Source == SoundChip.SnesDsp ? null : Dpcm.AnalyzeAll(timeline.Log.DpcmRom, triggers, roleOverrides, timeline.PcmSamples);
        var payloadLookup = new Dictionary<PayloadKey, (int Address, int AddressByte, int LengthByte)>();
        var nextAddress = DmcBaseAddress;
        var resolved = new Dictionary<SampleRef, NesDmcEntry?>();

        foreach (var sample in triggers)
        {
            var analysis = analyses?[sample];
            var decoded = analysis?.Decoded ?? timeline.PcmSamples![sample];
            if (analysis?.Role == DpcmRole.Artifact || decoded.Waveform.Length == 0)
            {
                plan.SkippedArtifacts++;
                continue;
            }

            plan.PlayableHits++;
            if (!resolved.TryGetValue(sample, out var entry))
            {
                entry = AllocateSample(decoded, payloadLookup, plan.Blocks, ref nextAddress);
                resolved[sample] = entry;
                if (entry is not null)
                {
                    plan.Entries[sample] = entry;
                }
            }

            if (entry is not null)
            {
                plan.PlacedHits++;
            }
            else
            {
                plan.DroppedOverflow++;
            }
        }

        return plan;
    }

    /// <summary>Returns the NTSC DMC rate table index (0..15) closest to <paramref name="rateHz"/> on a log scale.</summary>
    public static int NearestRateIndex(double rateHz)
    {
        if (rateHz <= 0.0)
        {
            return 0;
        }

        var bestIndex = 0;
        var bestError = double.PositiveInfinity;
        for (var index = 0; index < SampleRef.RateTable.Length; index++)
        {
            var dmcRate = SampleRef.NtscCpuHz / SampleRef.RateTable[index];
            var error = Math.Abs(Math.Log2(dmcRate / rateHz));
            if (error < bestError)
            {
                bestError = error;
                bestIndex = index;
            }
        }

        return bestIndex;
    }

    /// <summary>
    /// Resamples <paramref name="decoded"/> to the chosen DMC bit rate and 1-bit delta-encodes it
    /// starting from centered level 64 (±2 steps clamped to 0..127, LSB-first per byte), padded to
    /// <c>(lengthByte * 16) + 1</c> bytes.
    /// </summary>
    public static (byte[] Payload, int LengthByte, int RateIndex) Encode(DecodedSample decoded, int? rateIndexOverride = null)
    {
        var waveform = decoded.Waveform;
        var rateIndex = rateIndexOverride ?? Math.Max(NearestRateIndex(decoded.RateHz), PreferredMinRateIndex);
        var dmcRateHz = SampleRef.NtscCpuHz / SampleRef.RateTable[rateIndex];
        var rawBits = Math.Max(8, (int)Math.Round(decoded.DurationSeconds * dmcRateHz));
        var rawBytes = (rawBits + 7) / 8;
        var lengthByte = Math.Clamp((rawBytes + 14) / 16, 0, MaxLengthByte);
        var byteCount = (lengthByte * 16) + 1;

        var payload = new byte[byteCount];
        var level = InitialLevel;
        var step = decoded.RateHz / dmcRateHz;
        var maxIndex = waveform.Length - 1;
        var peak = 0.0;
        for (var i = 0; i < waveform.Length; i++)
        {
            peak = Math.Max(peak, Math.Abs(waveform[i]));
        }

        var invPeak = peak > 1e-6 ? 1.0 / peak : 1.0;
        var sumSq = 0.0;
        for (var i = 0; i < waveform.Length; i++)
        {
            var normalized = waveform[i] * invPeak;
            sumSq += normalized * normalized;
        }

        var normalizedRms = waveform.Length > 0 ? Math.Sqrt(sumSq / waveform.Length) : 0.0;
        var drive = normalizedRms > 1e-6 ? Math.Clamp(TargetNormalizedRms / normalizedRms, 1.0, MaxCompressionDrive) : 1.0;
        var normFactor = drive > 1.01 ? 1.0 / Math.Tanh(drive) : 1.0;

        for (var byteIndex = 0; byteIndex < byteCount; byteIndex++)
        {
            byte packed = 0;
            for (var bit = 0; bit < 8; bit++)
            {
                var bitIndex = (byteIndex * 8) + bit;
                double target;
                if (bitIndex < rawBits && waveform.Length > 0)
                {
                    var sampleValue = SampleAt(waveform, bitIndex * step, step, maxIndex) * invPeak;
                    var shaped = drive > 1.01 ? Math.Tanh(sampleValue * drive) * normFactor : sampleValue;
                    target = InitialLevel + (shaped * 63.0 * decoded.PeakGain);
                }
                else
                {
                    target = InitialLevel;
                }

                var upLevel = level <= LevelMax - DeltaStep ? level + DeltaStep : level;
                var downLevel = level >= DeltaStep ? level - DeltaStep : level;
                if (Math.Abs(target - upLevel) <= Math.Abs(target - downLevel))
                {
                    packed |= (byte)(1 << bit);
                    level = upLevel;
                }
                else
                {
                    level = downLevel;
                }
            }

            payload[byteIndex] = packed;
        }

        return (payload, lengthByte, rateIndex);
    }

    private static double SampleAt(float[] waveform, double position, double step, int maxIndex)
    {
        if (maxIndex <= 0)
        {
            return waveform[0];
        }

        // Light box filter when downsampling significantly to suppress aliasing before delta encoding.
        if (step > 1.25)
        {
            var half = step * 0.5;
            var first = Math.Clamp((int)Math.Ceiling(position - half), 0, maxIndex);
            var last = Math.Clamp((int)Math.Floor(position + half), 0, maxIndex);
            if (last >= first)
            {
                var sum = 0.0;
                for (var index = first; index <= last; index++)
                {
                    sum += waveform[index];
                }

                return sum / (last - first + 1);
            }
        }

        return Dsp.Interpolate(waveform, Math.Clamp(position, 0.0, maxIndex));
    }

    private static NesDmcEntry? AllocateSample(
        DecodedSample decoded,
        Dictionary<PayloadKey, (int Address, int AddressByte, int LengthByte)> payloadLookup,
        List<NesDmcBlock> blocks,
        ref int nextAddress)
    {
        if (decoded.Waveform.Length == 0)
        {
            return null;
        }

        var (payload, lengthByte, rateIndex) = Encode(decoded);
        if (nextAddress + payload.Length > DmcEndAddress)
        {
            var nativeRate = NearestRateIndex(decoded.RateHz);
            var fallbackRate = Math.Max(nativeRate, FallbackMinRateIndex);
            if (fallbackRate < rateIndex)
            {
                (payload, lengthByte, rateIndex) = Encode(decoded, fallbackRate);
            }

            if (nextAddress + payload.Length > DmcEndAddress && nativeRate < rateIndex)
            {
                (payload, lengthByte, rateIndex) = Encode(decoded, nativeRate);
            }
        }

        var dmcRateHz = SampleRef.NtscCpuHz / SampleRef.RateTable[rateIndex];
        var durationSamples = (int)Math.Ceiling(payload.Length * 8.0 * Vgm.VgmLog.SampleRate / dmcRateHz);
        var key = new PayloadKey(payload);
        if (payloadLookup.TryGetValue(key, out var existing))
        {
            return new NesDmcEntry(existing.Address, existing.AddressByte, existing.LengthByte, rateIndex, durationSamples);
        }

        if (nextAddress + payload.Length > DmcEndAddress)
        {
            return null;
        }

        var address = nextAddress;
        var addressByte = (address - DmcBaseAddress) / DmcAlignment;
        nextAddress += ((payload.Length + DmcAlignment - 1) / DmcAlignment) * DmcAlignment;
        blocks.Add(new NesDmcBlock(address, payload));
        payloadLookup[key] = (address, addressByte, lengthByte);
        return new NesDmcEntry(address, addressByte, lengthByte, rateIndex, durationSamples);
    }

    private readonly struct PayloadKey(byte[] data) : IEquatable<PayloadKey>
    {
        private readonly byte[] data = data;
        private readonly int hash = ComputeHash(data);

        public bool Equals(PayloadKey other) => data.AsSpan().SequenceEqual(other.data);

        public override bool Equals(object? obj) => obj is PayloadKey other && Equals(other);

        public override int GetHashCode() => hash;

        private static int ComputeHash(byte[] bytes)
        {
            var hc = new HashCode();
            hc.AddBytes(bytes);
            return hc.ToHashCode();
        }
    }
}
