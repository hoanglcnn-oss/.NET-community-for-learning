using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Security;
using SkiaSharp;

namespace ResourceLab.ImageBenchmark;

public sealed record MetadataInspectionResult(
    string ActualFormat,
    bool LocalMetadataClean,
    string MetadataStatus,
    IReadOnlyList<string> ObservedSegmentsOrChunks);

public sealed record PreserveEligibilityResult(
    bool LocalExperimentEligible,
    bool ProductionLikeEligible,
    string EligibilityStatus,
    string Reason,
    MetadataInspectionResult Metadata);

public sealed record PlannedPhysicalOutput(
    string OutputId,
    IReadOnlyList<string> CoveredLogicalRoles,
    string CanonicalRole,
    int TargetWidth,
    int TargetHeight,
    int TargetQuality,
    bool IsCanonicalSize,
    bool IsPortraitWidthOnlyLimited,
    string PlannedFileNameHint);

public sealed record ExecutedPhysicalOutput(
    string OutputId,
    IReadOnlyList<string> CoveredLogicalRoles,
    int Width,
    int Height,
    int Quality,
    string OutputFormat,
    string ContentType,
    string SelectionKind,
    string FileName,
    long ActualBytes,
    long? TransformedCandidateBytes,
    string OutputSha256,
    string DecisionReason);

public sealed record AdaptiveImagePlanReport(
    string Id,
    string FileName,
    string SourceFormat,
    int SourceWidth,
    int SourceHeight,
    string EncodedOrigin,
    bool HasAlpha,
    long SourceBytes,
    bool PortraitWidthOnlyPolicyLimited,
    PreserveEligibilityResult PreserveEligibility,
    IReadOnlyList<PlannedPhysicalOutput> PlannedOutputs,
    IReadOnlyList<ExecutedPhysicalOutput> ActualOutputs,
    int PlannedPhysicalCount,
    int ActualPhysicalCount,
    int EncoderInvocationsForRun,
    long TotalActualBytes,
    long StorageDeltaBytes,
    double StorageSavingPercent,
    int EstimatedS3PutCount,
    int EstimatedS3HeadCount,
    bool LogicalRoleCoverageVerified);

public sealed record AdaptiveExperimentReport(
    DateTimeOffset ExecutedAtUtc,
    string CandidateLabel,
    string NoteScopeBoundary,
    IReadOnlyList<AdaptiveImagePlanReport> Plans,
    IReadOnlyList<ProcessingRunMeasurement> ProcessingRuns,
    IReadOnlyList<ProcessingSummary> ProcessingSummaries,
    long TotalSourceBytes,
    long TotalActualBytes,
    double OverallSavingPercent,
    int TotalPhysicalOutputs,
    int TotalEstimatedS3PutCount);

public static class AdaptiveExperimentRunner
{
    private static readonly SKSamplingOptions DownscaleSampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    public static async Task<AdaptiveExperimentReport> RunAsync(
        IReadOnlyList<DatasetEntry> baseDataset,
        string outputDir,
        int runs,
        int samplingMs,
        JsonSerializerOptions jsonOpts)
    {
        Directory.CreateDirectory(outputDir);
        var workspaceDir = Path.Combine(outputDir, "phase-2fb-workspace");
        var beforeAfterDir = Path.Combine(outputDir, "before-after");
        if (Directory.Exists(workspaceDir)) Directory.Delete(workspaceDir, recursive: true);
        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(beforeAfterDir);

        var imageOptions = new ImageProcessingOptions();
        var inspector = new FileSignatureInspector();

        // Warm-up on first image (excluded from measured runs).
        var warmupPlan = BuildPlan(baseDataset[0], imageOptions, inspector);
        var warmupDir = Path.Combine(workspaceDir, "warmup");
        ExecutePlan(baseDataset[0], warmupPlan, warmupDir);
        Directory.Delete(warmupDir, recursive: true);

        var planReports = new List<AdaptiveImagePlanReport>();
        var allRuns = new List<ProcessingRunMeasurement>();
        var summaries = new List<ProcessingSummary>();
        var storageRows = new List<ImageStorageResult>();
        var proc = Process.GetCurrentProcess();

        foreach (var entry in baseDataset)
        {
            var plan = BuildPlan(entry, imageOptions, inspector);
            var perImageRuns = new List<ProcessingRunMeasurement>();
            IReadOnlyList<ExecutedPhysicalOutput>? firstOutputs = null;
            var firstEncoderInvocations = 0;

            for (var runIdx = 1; runIdx <= runs; runIdx++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                var runOutDir = Path.Combine(workspaceDir, $"{entry.Id}-run{runIdx}");
                if (Directory.Exists(runOutDir)) Directory.Delete(runOutDir, recursive: true);

                proc.Refresh();
                var cpuBefore = proc.TotalProcessorTime;
                var gcBefore = GC.GetTotalAllocatedBytes(precise: true);
                using var sampler = new ProcessResourceSampler(samplingMs);
                var sw = Stopwatch.StartNew();

                var (executedOutputs, encoderInvocations) = ExecutePlan(entry, plan, runOutDir);

                sw.Stop();
                var (peakWs, sampleCount) = sampler.StopAndRead();
                proc.Refresh();
                var cpuAfter = proc.TotalProcessorTime;
                var gcAfter = GC.GetTotalAllocatedBytes(precise: true);

                var outputDiskBytes = Directory.GetFiles(runOutDir).Sum(f => new FileInfo(f).Length);
                var workspaceDiskBytes = entry.SourceBytes + outputDiskBytes;

                perImageRuns.Add(new ProcessingRunMeasurement(
                    Id: entry.Id,
                    RunIndex: runIdx,
                    ProcessingElapsedMs: Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                    ProcessCpuDeltaMs: Math.Round((cpuAfter - cpuBefore).TotalMilliseconds, 3),
                    BaselineWorkingSetBytes: sampler.BaselineWorkingSetBytes,
                    ObservedPeakWorkingSetBytes: peakWs,
                    PeakWorkingSetDeltaBytes: Math.Max(0, peakWs - sampler.BaselineWorkingSetBytes),
                    WorkingSetSampleCount: sampleCount,
                    PeakOutputDiskBytes: outputDiskBytes,
                    PeakWorkspaceDiskBytes: workspaceDiskBytes,
                    GcAllocatedBytes: Math.Max(0, gcAfter - gcBefore)));

                if (runIdx == 1)
                {
                    firstOutputs = executedOutputs;
                    firstEncoderInvocations = encoderInvocations;

                    // Export before-after artifacts for comparative inspection
                    var imgDir = Path.Combine(beforeAfterDir, entry.Id);
                    Directory.CreateDirectory(imgDir);
                    File.Copy(entry.FilePath, Path.Combine(imgDir, "source" + Path.GetExtension(entry.FileName)), overwrite: true);
                    foreach (var o in executedOutputs)
                    {
                        File.Copy(Path.Combine(runOutDir, o.FileName), Path.Combine(imgDir, o.FileName), overwrite: true);
                    }
                }

                Directory.Delete(runOutDir, recursive: true);
            }

            allRuns.AddRange(perImageRuns);

            var outputs = firstOutputs!;
            var coveredRoles = outputs.SelectMany(o => o.CoveredLogicalRoles).ToList();
            var coverageOk = coveredRoles.Count == 3 &&
                             coveredRoles.Distinct(StringComparer.Ordinal).Count() == 3 &&
                             outputs.Count == plan.PlannedOutputs.Count;

            var totalActualBytes = outputs.Sum(o => o.ActualBytes);
            var deltaBytes = totalActualBytes - entry.SourceBytes;
            var savingPct = Math.Round((1.0 - (double)totalActualBytes / entry.SourceBytes) * 100.0, 2);

            planReports.Add(new AdaptiveImagePlanReport(
                Id: entry.Id,
                FileName: entry.FileName,
                SourceFormat: entry.SkiaEncodedFormat ?? "unknown",
                SourceWidth: entry.OrientedWidth,
                SourceHeight: entry.OrientedHeight,
                EncodedOrigin: entry.EncodedOrigin ?? "unknown",
                HasAlpha: entry.HasAlpha,
                SourceBytes: entry.SourceBytes,
                PortraitWidthOnlyPolicyLimited: plan.PortraitWidthOnlyLimited,
                PreserveEligibility: plan.PreserveEligibility,
                PlannedOutputs: plan.PlannedOutputs,
                ActualOutputs: outputs,
                PlannedPhysicalCount: plan.PlannedOutputs.Count,
                ActualPhysicalCount: outputs.Count,
                EncoderInvocationsForRun: firstEncoderInvocations,
                TotalActualBytes: totalActualBytes,
                StorageDeltaBytes: deltaBytes,
                StorageSavingPercent: savingPct,
                EstimatedS3PutCount: outputs.Count,
                EstimatedS3HeadCount: outputs.Count,
                LogicalRoleCoverageVerified: coverageOk));

            summaries.Add(new ProcessingSummary(
                Id: entry.Id,
                FileName: entry.FileName,
                SourceBytes: entry.SourceBytes,
                OrientedWidth: entry.OrientedWidth,
                OrientedHeight: entry.OrientedHeight,
                MeasuredRunCount: perImageRuns.Count,
                MedianProcessingElapsedMs: Median(perImageRuns.Select(r => r.ProcessingElapsedMs)),
                MinProcessingElapsedMs: perImageRuns.Min(r => r.ProcessingElapsedMs),
                MaxProcessingElapsedMs: perImageRuns.Max(r => r.ProcessingElapsedMs),
                MedianProcessCpuDeltaMs: Median(perImageRuns.Select(r => r.ProcessCpuDeltaMs)),
                MaxObservedPeakWorkingSetBytes: perImageRuns.Max(r => r.ObservedPeakWorkingSetBytes),
                MedianPeakWorkingSetDeltaBytes: MedianLong(perImageRuns.Select(r => r.PeakWorkingSetDeltaBytes)),
                PeakOutputDiskBytes: perImageRuns.Max(r => r.PeakOutputDiskBytes),
                PeakWorkspaceDiskBytes: perImageRuns.Max(r => r.PeakWorkspaceDiskBytes),
                MedianGcAllocatedBytes: MedianLong(perImageRuns.Select(r => r.GcAllocatedBytes))));

            // Also build ImageStorageResult per logical role mapping for easy CSV/compare.html
            var variantMetrics = new List<VariantStorageMetric>();
            foreach (var role in new[] { "thumbnail", "feed", "full" })
            {
                var physical = outputs.Single(o => o.CoveredLogicalRoles.Contains(role, StringComparer.Ordinal));
                variantMetrics.Add(new VariantStorageMetric(
                    Role: role,
                    ObjectPath: physical.FileName,
                    OutputFormat: physical.OutputFormat,
                    Quality: physical.Quality,
                    Width: physical.Width,
                    Height: physical.Height,
                    SizeBytes: physical.ActualBytes,
                    OutputSha256: physical.OutputSha256));
            }

            storageRows.Add(new ImageStorageResult(
                Id: entry.Id,
                FileName: entry.FileName,
                ActualSourceFormat: entry.SkiaEncodedFormat ?? "unknown",
                OrientedWidth: entry.OrientedWidth,
                OrientedHeight: entry.OrientedHeight,
                HasAlpha: entry.HasAlpha,
                EncodedOrigin: entry.EncodedOrigin,
                SourceSha256: entry.Sha256,
                SourceBytes: entry.SourceBytes,
                Variants: variantMetrics,
                TotalStoredBytes: totalActualBytes,
                StorageDeltaBytes: deltaBytes,
                StorageSavingPercent: savingPct));
        }

        if (Directory.Exists(workspaceDir)) Directory.Delete(workspaceDir, recursive: true);

        var totalSrc = planReports.Sum(p => p.SourceBytes);
        var totalAct = planReports.Sum(p => p.TotalActualBytes);
        var overallSaving = Math.Round((1.0 - (double)totalAct / totalSrc) * 100.0, 2);

        var report = new AdaptiveExperimentReport(
            ExecutedAtUtc: DateTimeOffset.UtcNow,
            CandidateLabel: "Candidate B (2F-B Adaptive Local Experiment)",
            NoteScopeBoundary: "Local processing-only experiment. ClamAV did not execute; ProductionLikeEligible=false; S3 PUT/HEAD counts are Estimated only.",
            Plans: planReports,
            ProcessingRuns: allRuns,
            ProcessingSummaries: summaries,
            TotalSourceBytes: totalSrc,
            TotalActualBytes: totalAct,
            OverallSavingPercent: overallSaving,
            TotalPhysicalOutputs: planReports.Sum(p => p.ActualPhysicalCount),
            TotalEstimatedS3PutCount: planReports.Sum(p => p.EstimatedS3PutCount));

        await File.WriteAllTextAsync(Path.Combine(outputDir, "adaptive-plan.json"), JsonSerializer.Serialize(report, jsonOpts));
        await File.WriteAllTextAsync(Path.Combine(outputDir, "storage-metrics.json"), JsonSerializer.Serialize(storageRows, jsonOpts));
        await File.WriteAllTextAsync(Path.Combine(outputDir, "processing-runs.json"), JsonSerializer.Serialize(summaries, jsonOpts));
        await File.WriteAllTextAsync(Path.Combine(outputDir, "storage-metrics.csv"), BuildAdaptiveStorageCsv(planReports));
        await File.WriteAllTextAsync(Path.Combine(outputDir, "processing-runs.csv"), BuildProcessingRunsCsv(allRuns));
        await File.WriteAllTextAsync(Path.Combine(beforeAfterDir, "compare.html"), CompareHtmlGenerator.Generate(storageRows));

        return report;
    }

    private sealed record InternalPlan(
        bool PortraitWidthOnlyLimited,
        PreserveEligibilityResult PreserveEligibility,
        IReadOnlyList<PlannedPhysicalOutput> PlannedOutputs);

    private static InternalPlan BuildPlan(
        DatasetEntry entry,
        ImageProcessingOptions options,
        FileSignatureInspector inspector)
    {
        var orientedW = entry.OrientedWidth;
        var orientedH = entry.OrientedHeight;
        var portraitLimited = orientedH > orientedW && orientedW <= options.FullMaxWidth;

        // B1: Dimension Planning with width-only no-upscale policy & grouping by exact (Width, Height)
        var roleTargets = options.GetVariants().Select(spec =>
        {
            var w = orientedW;
            var h = orientedH;
            if (orientedW > spec.MaxWidth)
            {
                w = spec.MaxWidth;
                h = Math.Max(1, (int)Math.Round(orientedH * ((double)spec.MaxWidth / orientedW)));
            }
            return new { spec.Role, spec.Quality, Width = w, Height = h };
        }).ToList();

        var groups = roleTargets
            .GroupBy(x => (x.Width, x.Height))
            .OrderBy(g => g.Key.Width)
            .ToList();

        var planned = new List<PlannedPhysicalOutput>(groups.Count);
        foreach (var g in groups)
        {
            var roles = g.Select(x => x.Role).ToList();
            var highestQuality = g.Max(x => x.Quality);
            var canonicalRole = g.OrderByDescending(x => x.Quality).First().Role;
            var isCanonicalSize = g.Key.Width == orientedW && g.Key.Height == orientedH;

            planned.Add(new PlannedPhysicalOutput(
                OutputId: string.Join("+", roles),
                CoveredLogicalRoles: roles,
                CanonicalRole: canonicalRole,
                TargetWidth: g.Key.Width,
                TargetHeight: g.Key.Height,
                TargetQuality: highestQuality,
                IsCanonicalSize: isCanonicalSize,
                IsPortraitWidthOnlyLimited: portraitLimited && isCanonicalSize,
                PlannedFileNameHint: roles.Count == 1 ? $"{canonicalRole}.webp" : $"{canonicalRole}-shared"));
        }

        // B2: Preserve Eligibility (local experiment vs production-like)
        var eligibility = EvaluatePreserveEligibility(entry, inspector, planned.Any(p => p.IsCanonicalSize));

        return new InternalPlan(portraitLimited, eligibility, planned);
    }

    private static PreserveEligibilityResult EvaluatePreserveEligibility(
        DatasetEntry entry,
        FileSignatureInspector inspector,
        bool hasCanonicalOutput)
    {
        var sig = inspector.InspectFile(entry.FilePath);
        var metadata = InspectMetadataConservative(entry.FilePath, entry.SkiaEncodedFormat);

        if (sig is null)
        {
            return new PreserveEligibilityResult(false, false, "NOT_ELIGIBLE", "Failed FileSignatureInspector.", metadata);
        }

        if (!string.Equals(entry.EncodedOrigin, "TopLeft", StringComparison.Ordinal))
        {
            return new PreserveEligibilityResult(false, false, "NOT_ELIGIBLE", $"Requires orientation transform ({entry.EncodedOrigin}).", metadata);
        }

        if (!hasCanonicalOutput)
        {
            return new PreserveEligibilityResult(false, false, "NOT_APPLICABLE", "All variants require downscaling.", metadata);
        }

        if (!metadata.LocalMetadataClean)
        {
            return new PreserveEligibilityResult(
                LocalExperimentEligible: false,
                ProductionLikeEligible: false,
                EligibilityStatus: "NOT_ESTABLISHED_CONSERVATIVE_TRANSFORM",
                Reason: $"Source contains metadata/non-minimal chunks ({metadata.MetadataStatus}); conservative transform required.",
                Metadata: metadata);
        }

        return new PreserveEligibilityResult(
            LocalExperimentEligible: true,
            ProductionLikeEligible: false,
            EligibilityStatus: "LOCAL_ELIGIBLE_ONLY",
            Reason: "Supported format, TopLeft origin, clean minimal image chunks/bitstream. ProductionLikeEligible=false because ClamAV did not run in Phase A.",
            Metadata: metadata);
    }

    private static MetadataInspectionResult InspectMetadataConservative(string path, string? skiaFormat)
    {
        var bytes = File.ReadAllBytes(path);
        var observed = new List<string>();

        if (string.Equals(skiaFormat, "Png", StringComparison.OrdinalIgnoreCase))
        {
            // PNG chunks start after 8-byte signature
            var pos = 8;
            var hasMetadataChunk = false;
            while (pos + 12 <= bytes.Length)
            {
                var len = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(pos, 4));
                var type = Encoding.ASCII.GetString(bytes, pos + 4, 4);
                observed.Add(type);
                if (type is "tEXt" or "iTXt" or "zTXt" or "eXIf" or "iCCP")
                {
                    hasMetadataChunk = true;
                }
                pos += 12 + (int)len;
                if (type == "IEND") break;
            }
            return new MetadataInspectionResult(
                "Png",
                !hasMetadataChunk,
                hasMetadataChunk ? "Contains PNG text/EXIF/ICC metadata chunk" : "Minimal safe PNG chunks only",
                observed.Distinct().ToList());
        }

        if (string.Equals(skiaFormat, "Webp", StringComparison.OrdinalIgnoreCase))
        {
            var pos = 12;
            var hasMetadataChunk = false;
            while (pos + 8 <= bytes.Length)
            {
                var fourcc = Encoding.ASCII.GetString(bytes, pos, 4);
                var len = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 4, 4));
                observed.Add(fourcc);
                if (fourcc is "EXIF" or "XMP " or "ICCP")
                {
                    hasMetadataChunk = true;
                }
                if (fourcc == "VP8X" && pos + 9 <= bytes.Length)
                {
                    var flags = bytes[pos + 8];
                    // Bit 5=ICC, Bit 3=EXIF, Bit 2=XMP
                    if ((flags & 0b0010_1100) != 0) hasMetadataChunk = true;
                }
                pos += 8 + (int)(len + (len % 2));
            }
            return new MetadataInspectionResult(
                "Webp",
                !hasMetadataChunk,
                hasMetadataChunk ? "Contains WebP EXIF/XMP/ICC chunk" : "Pure WebP image bitstream only",
                observed.Distinct().ToList());
        }

        if (string.Equals(skiaFormat, "Jpeg", StringComparison.OrdinalIgnoreCase))
        {
            // Scan JPEG markers before SOS (0xFFDA)
            var pos = 2;
            var hasMetadataSegment = false;
            while (pos + 4 <= bytes.Length && bytes[pos] == 0xFF)
            {
                var marker = bytes[pos + 1];
                if (marker == 0xDA || marker == 0xD9)
                {
                    observed.Add($"0xFF{marker:X2}");
                    break;
                }
                if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7))
                {
                    pos += 2;
                    continue;
                }
                var segLen = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(pos + 2, 2));
                observed.Add($"0xFF{marker:X2}");
                if (marker is 0xE1 or 0xE2 or 0xED or 0xEE or 0xFE) // APP1/APP2/APP13/APP14/COM
                {
                    hasMetadataSegment = true;
                }
                pos += 2 + segLen;
            }
            return new MetadataInspectionResult(
                "Jpeg",
                !hasMetadataSegment,
                hasMetadataSegment ? "Contains APP1/APP2/APP13/APP14/COM metadata segment" : "JFIF baseline segments only (conservative re-encode still preferred for canonical JPEG)",
                observed.Distinct().ToList());
        }

        return new MetadataInspectionResult(skiaFormat ?? "unknown", false, "Unknown format", observed);
    }

    private static (IReadOnlyList<ExecutedPhysicalOutput> Outputs, int EncoderInvocations) ExecutePlan(
        DatasetEntry entry,
        InternalPlan plan,
        string outputDir)
    {
        using var stream = File.OpenRead(entry.FilePath);
        using var codec = SKCodec.Create(stream)
            ?? throw new InvalidOperationException($"SKCodec failed on {entry.FileName}");

        var rawInfo = codec.Info;
        var hasAlpha = rawInfo.AlphaType != SKAlphaType.Opaque;
        var decodeAlpha = hasAlpha ? SKAlphaType.Premul : SKAlphaType.Opaque;
        var decodeInfo = new SKImageInfo(rawInfo.Width, rawInfo.Height, SKColorType.Rgba8888, decodeAlpha);

        using var rawBitmap = new SKBitmap(decodeInfo);
        if (codec.GetPixels(decodeInfo, rawBitmap.GetPixels()) != SKCodecResult.Success)
        {
            throw new InvalidOperationException($"Decode failed for {entry.FileName}");
        }

        Directory.CreateDirectory(outputDir);
        var outputs = new List<ExecutedPhysicalOutput>(plan.PlannedOutputs.Count);
        var encoderInvocations = 0;

        foreach (var p in plan.PlannedOutputs)
        {
            SKBitmap? resized = null;
            var sourceBmp = rawBitmap;
            if (rawBitmap.Width != p.TargetWidth || rawBitmap.Height != p.TargetHeight)
            {
                var targetInfo = new SKImageInfo(p.TargetWidth, p.TargetHeight, SKColorType.Rgba8888, decodeAlpha);
                resized = rawBitmap.Resize(targetInfo, DownscaleSampling)
                    ?? throw new InvalidOperationException($"Resize failed for {entry.FileName} to {p.TargetWidth}x{p.TargetHeight}");
                sourceBmp = resized;
            }

            try
            {
                using var img = SKImage.FromBitmap(sourceBmp);
                using var encoded = img.Encode(SKEncodedImageFormat.Webp, p.TargetQuality)
                    ?? throw new InvalidOperationException($"Encode failed for {entry.FileName}");
                encoderInvocations++;

                var encodedBytes = encoded.ToArray();
                var canPreserve = p.IsCanonicalSize && plan.PreserveEligibility.LocalExperimentEligible;

                if (canPreserve && encodedBytes.LongLength >= entry.SourceBytes)
                {
                    var ext = Path.GetExtension(entry.FileName).ToLowerInvariant();
                    var fileName = $"{p.CanonicalRole}-preserved{ext}";
                    var outPath = Path.Combine(outputDir, fileName);
                    File.Copy(entry.FilePath, outPath, overwrite: true);
                    var contentType = entry.SignatureDetectedMediaType ?? "application/octet-stream";

                    outputs.Add(new ExecutedPhysicalOutput(
                        OutputId: p.OutputId,
                        CoveredLogicalRoles: p.CoveredLogicalRoles,
                        Width: p.TargetWidth,
                        Height: p.TargetHeight,
                        Quality: p.TargetQuality,
                        OutputFormat: entry.SkiaEncodedFormat ?? "Source",
                        ContentType: contentType,
                        SelectionKind: "SourcePreserved",
                        FileName: fileName,
                        ActualBytes: entry.SourceBytes,
                        TransformedCandidateBytes: encodedBytes.LongLength,
                        OutputSha256: entry.Sha256,
                        DecisionReason: $"Local-eligible canonical source ({entry.SourceBytes} B) <= re-encoded WebP Q{p.TargetQuality} ({encodedBytes.LongLength} B); preserved source bytes."));
                }
                else
                {
                    var fileName = $"{p.CanonicalRole}.webp";
                    var outPath = Path.Combine(outputDir, fileName);
                    File.WriteAllBytes(outPath, encodedBytes);
                    var hash = Convert.ToHexStringLower(SHA256.HashData(encodedBytes));
                    var selectionKind = p.IsCanonicalSize ? "TransformedCanonical" : "ResizedVariant";
                    var reason = p.IsCanonicalSize
                        ? (canPreserve
                            ? $"Transformed WebP Q{p.TargetQuality} ({encodedBytes.LongLength} B) < source ({entry.SourceBytes} B); selected smaller canonical WebP."
                            : $"Canonical WebP Q{p.TargetQuality} ({encodedBytes.LongLength} B); preserve not eligible ({plan.PreserveEligibility.EligibilityStatus}).")
                        : $"Downscaled WebP Q{p.TargetQuality} ({p.TargetWidth}x{p.TargetHeight}, {encodedBytes.LongLength} B) covering [{string.Join(", ", p.CoveredLogicalRoles)}].";

                    outputs.Add(new ExecutedPhysicalOutput(
                        OutputId: p.OutputId,
                        CoveredLogicalRoles: p.CoveredLogicalRoles,
                        Width: p.TargetWidth,
                        Height: p.TargetHeight,
                        Quality: p.TargetQuality,
                        OutputFormat: "WebP",
                        ContentType: "image/webp",
                        SelectionKind: selectionKind,
                        FileName: fileName,
                        ActualBytes: encodedBytes.LongLength,
                        TransformedCandidateBytes: encodedBytes.LongLength,
                        OutputSha256: hash,
                        DecisionReason: reason));
                }
            }
            finally
            {
                resized?.Dispose();
            }
        }

        return (outputs, encoderInvocations);
    }

    private static double Median(IEnumerable<double> values)
    {
        var arr = values.OrderBy(x => x).ToArray();
        var mid = arr.Length / 2;
        return arr.Length % 2 == 1 ? arr[mid] : Math.Round((arr[mid - 1] + arr[mid]) / 2.0, 3);
    }

    private static long MedianLong(IEnumerable<long> values)
    {
        var arr = values.OrderBy(x => x).ToArray();
        var mid = arr.Length / 2;
        return arr.Length % 2 == 1 ? arr[mid] : (arr[mid - 1] + arr[mid]) / 2;
    }

    private static string BuildAdaptiveStorageCsv(IReadOnlyList<AdaptiveImagePlanReport> plans)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Id,FileName,SourceBytes,PlannedPhysicalCount,ActualPhysicalCount,EncoderInvocations,TotalActualBytes,StorageDeltaBytes,StorageSavingPercent,EstimatedS3PutCount,SelectionSummary");
        foreach (var p in plans)
        {
            var summary = string.Join(" | ", p.ActualOutputs.Select(o => $"{o.OutputId}:{o.SelectionKind}({o.ActualBytes}B)"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{p.Id},{p.FileName},{p.SourceBytes},{p.PlannedPhysicalCount},{p.ActualPhysicalCount},{p.EncoderInvocationsForRun},{p.TotalActualBytes},{p.StorageDeltaBytes},{p.StorageSavingPercent:F2},{p.EstimatedS3PutCount},\"{summary}\""));
        }
        return sb.ToString();
    }

    private static string BuildProcessingRunsCsv(IReadOnlyList<ProcessingRunMeasurement> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Id,RunIndex,ProcessingElapsedMs,ProcessCpuDeltaMs,BaselineWorkingSetBytes,ObservedPeakWorkingSetBytes,PeakWorkingSetDeltaBytes,WorkingSetSampleCount,PeakOutputDiskBytes,PeakWorkspaceDiskBytes,GcAllocatedBytes");
        foreach (var r in rows)
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.Id},{r.RunIndex},{r.ProcessingElapsedMs:F3},{r.ProcessCpuDeltaMs:F3},{r.BaselineWorkingSetBytes},{r.ObservedPeakWorkingSetBytes},{r.PeakWorkingSetDeltaBytes},{r.WorkingSetSampleCount},{r.PeakOutputDiskBytes},{r.PeakWorkspaceDiskBytes},{r.GcAllocatedBytes}"));
        }
        return sb.ToString();
    }
}
