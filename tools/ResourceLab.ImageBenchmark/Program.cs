using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Processing.Image;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using CrmCommunity.Web.Services.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace ResourceLab.ImageBenchmark;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly (string Id, string FileName, string RoleDescription)[] BaseDatasetSpecs =
    [
        ("IMG-01", "img01.jpg", "High-resolution natural photograph"),
        ("IMG-02", "img02.jpg", "Portrait dimensions (no EXIF orientation tag)"),
        ("IMG-03", "img03.jpg", "Screenshot/text sample (actual format: JPEG, not PNG)"),
        ("IMG-04", "img04.png", "Transparent PNG (alpha preservation)"),
        ("IMG-05", "img05.png", "Small PNG (no-upscale & variant overhead)"),
        ("IMG-06", "img06.webp", "Already optimized WebP source")
    ];

    public static async Task<int> Main(string[] args)
    {
        var opts = ParseArgs(args);
        var repoRoot = ResolveRepoRoot();
        var datasetDir = opts.DatasetDir ?? Path.GetFullPath(Path.Combine(repoRoot, "..", "test-assets", "slice02"));
        var outputDir = opts.OutputDir ?? Path.Combine(repoRoot, "benchmark-output");
        Directory.CreateDirectory(outputDir);

        Console.WriteLine($"[ResourceLab.ImageBenchmark] Phase={opts.Phase} | DatasetDir={datasetDir} | OutputDir={outputDir}");

        switch (opts.Phase.ToLowerInvariant())
        {
            case "a":
                await RunPhaseAAsync(datasetDir, outputDir, opts);
                return 0;

            case "2fb":
                await RunPhase2FbAsync(datasetDir, outputDir, opts);
                return 0;

            case "b":
                if (!opts.AllowS3WriteDelete)
                {
                    Console.Error.WriteLine("ERROR: Phase B requires --allow-s3-write-delete explicit opt-in.");
                    return 2;
                }
                await RunPhaseBAsync(repoRoot, datasetDir, outputDir, opts);
                return 0;

            case "cleanup":
                if (!opts.AllowS3WriteDelete || string.IsNullOrWhiteSpace(opts.Scope))
                {
                    Console.Error.WriteLine("ERROR: Cleanup requires --allow-s3-write-delete and --scope BENCH-...");
                    return 2;
                }
                await RunCleanupOnlyAsync(repoRoot, outputDir, opts);
                return 0;

            default:
                Console.Error.WriteLine($"Unknown --phase '{opts.Phase}'. Use a | b | cleanup.");
                return 2;
        }
    }

    private static async Task RunPhaseAAsync(string datasetDir, string outputDir, CliOptions opts)
    {
        var strategy = ImageProcessingOptions.ResolveStrategy(
            string.Equals(opts.Profile, "adaptive", StringComparison.OrdinalIgnoreCase)
                ? ImageProcessingOptions.AdaptiveProfileId
                : ImageProcessingOptions.FixedProfileId);
        var imageOptions = new ImageProcessingOptions
        {
            ProfileId = strategy == ImageProcessingStrategy.Adaptive
                ? ImageProcessingOptions.AdaptiveProfileId
                : ImageProcessingOptions.FixedProfileId
        };
        var processor = new SkiaImageProcessor(Microsoft.Extensions.Options.Options.Create(imageOptions));
        var inspector = new FileSignatureInspector();

        var derivedDir = Path.Combine(outputDir, "derived-inputs");
        var beforeAfterDir = Path.Combine(outputDir, "before-after");
        var workspaceDir = Path.Combine(outputDir, "phase-a-workspace");
        Directory.CreateDirectory(derivedDir);
        Directory.CreateDirectory(beforeAfterDir);
        if (Directory.Exists(workspaceDir)) Directory.Delete(workspaceDir, recursive: true);
        Directory.CreateDirectory(workspaceDir);

        var datasetEntries = new List<DatasetEntry>();
        foreach (var spec in BaseDatasetSpecs)
        {
            var path = Path.Combine(datasetDir, spec.FileName);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"Required dataset file missing: {path}");
            }

            datasetEntries.Add(InspectImageFile(spec.Id, spec.RoleDescription, path, inspector, isDerived: false, notes: null));
        }

        // Generate IMG-07 (byte-identical copy of IMG-01) and IMG-08 (truncated corrupt copy of IMG-01)
        var img01Path = Path.Combine(datasetDir, "img01.jpg");
        var img07Path = Path.Combine(derivedDir, "img07-duplicate-of-img01.jpg");
        File.Copy(img01Path, img07Path, overwrite: true);
        datasetEntries.Add(InspectImageFile("IMG-07", "Byte-identical copy of IMG-01 (renamed)", img07Path, inspector, isDerived: true, notes: "Derived from IMG-01"));

        var img01Bytes = await File.ReadAllBytesAsync(img01Path);
        var img08Bytes = img01Bytes[..(img01Bytes.Length / 3)];
        var img08Path = Path.Combine(derivedDir, "img08-truncated-corrupt.jpg");
        await File.WriteAllBytesAsync(img08Path, img08Bytes);
        datasetEntries.Add(InspectImageFile("IMG-08", "Truncated/corrupt copy of IMG-01 (1/3 bytes)", img08Path, inspector, isDerived: true, notes: "Truncated at 1/3 length"));

        // Warm-up run (excluded from measured runs)
        var warmupOut = Path.Combine(workspaceDir, "warmup");
        var warmupRes = await processor.ProcessAsync(img01Path, warmupOut, strategy);
        if (!warmupRes.IsSuccess)
        {
            throw new InvalidOperationException($"Warm-up failed on IMG-01: {warmupRes.FailureReason}");
        }
        Directory.Delete(warmupOut, recursive: true);

        var storageResults = new List<ImageStorageResult>();
        var runMeasurements = new List<ProcessingRunMeasurement>();
        var summaries = new List<ProcessingSummary>();
        var specsById = BaseDatasetSpecs.ToDictionary(x => x.Id, StringComparer.Ordinal);
        var proc = Process.GetCurrentProcess();

        foreach (var entry in datasetEntries.Where(d => !d.IsDerived))
        {
            var perImageRuns = new List<ProcessingRunMeasurement>();
            ImageStorageResult? capturedStorage = null;

            for (var runIdx = 1; runIdx <= opts.Runs; runIdx++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                var runOutDir = Path.Combine(workspaceDir, $"{entry.Id}-run{runIdx}");
                if (Directory.Exists(runOutDir)) Directory.Delete(runOutDir, recursive: true);

                proc.Refresh();
                var cpuBefore = proc.TotalProcessorTime;
                var gcBefore = GC.GetTotalAllocatedBytes(precise: true);
                using var sampler = new ProcessResourceSampler(opts.SamplingMs);
                var sw = Stopwatch.StartNew();

                var result = await processor.ProcessAsync(entry.FilePath, runOutDir, strategy);

                sw.Stop();
                var (peakWs, sampleCount) = sampler.StopAndRead();
                proc.Refresh();
                var cpuAfter = proc.TotalProcessorTime;
                var gcAfter = GC.GetTotalAllocatedBytes(precise: true);

                if (!result.IsSuccess)
                {
                    throw new InvalidOperationException($"Processing failed for {entry.Id} on run {runIdx}: {result.FailureReason}");
                }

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
                    var specMap = imageOptions.GetVariants().ToDictionary(v => v.Role, StringComparer.Ordinal);
                    var variantMetrics = result.Variants.Select(v => new VariantStorageMetric(
                        Role: v.Role,
                        ObjectPath: v.ObjectPath,
                        OutputFormat: v.ContentType == "image/png" ? "Png" : "WebP",
                        Quality: specMap.TryGetValue(v.Role, out var sp) ? sp.Quality : 90,
                        Width: v.Width,
                        Height: v.Height,
                        SizeBytes: v.SizeBytes,
                        OutputSha256: v.OutputHashSha256)).ToList();

                    var totalStored = variantMetrics.Sum(v => v.SizeBytes);
                    var delta = totalStored - entry.SourceBytes;
                    var savingPct = (1.0 - (double)totalStored / entry.SourceBytes) * 100.0;

                    capturedStorage = new ImageStorageResult(
                        Id: entry.Id,
                        FileName: entry.FileName,
                        ActualSourceFormat: entry.SkiaEncodedFormat ?? entry.SignatureDetectedMediaType ?? "unknown",
                        OrientedWidth: entry.OrientedWidth,
                        OrientedHeight: entry.OrientedHeight,
                        HasAlpha: entry.HasAlpha,
                        EncodedOrigin: entry.EncodedOrigin,
                        SourceSha256: entry.Sha256,
                        SourceBytes: entry.SourceBytes,
                        Variants: variantMetrics,
                        TotalStoredBytes: totalStored,
                        StorageDeltaBytes: delta,
                        StorageSavingPercent: Math.Round(savingPct, 2));

                    // Export before-after artifacts
                    var imgBeforeAfterDir = Path.Combine(beforeAfterDir, entry.Id);
                    Directory.CreateDirectory(imgBeforeAfterDir);
                    File.Copy(entry.FilePath, Path.Combine(imgBeforeAfterDir, "source" + Path.GetExtension(entry.FileName)), overwrite: true);
                    foreach (var v in result.Variants)
                    {
                        File.Copy(v.LocalFilePath, Path.Combine(imgBeforeAfterDir, v.ObjectPath), overwrite: true);
                    }
                }

                Directory.Delete(runOutDir, recursive: true);
            }

            runMeasurements.AddRange(perImageRuns);
            storageResults.Add(capturedStorage!);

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
        }

        // Verify IMG-08 corrupt gate in processor
        var corruptOut = Path.Combine(workspaceDir, "corrupt-check");
        var corruptEntry = datasetEntries.Single(d => d.Id == "IMG-08");
        var corruptProcResult = await processor.ProcessAsync(corruptEntry.FilePath, corruptOut, strategy);
        var corruptFiles = Directory.Exists(corruptOut) ? Directory.GetFiles(corruptOut).Length : 0;
        if (Directory.Exists(corruptOut)) Directory.Delete(corruptOut, recursive: true);
        if (Directory.Exists(workspaceDir)) Directory.Delete(workspaceDir, recursive: true);

        var corruptGate = new CorruptGateResult(
            Id: "IMG-08",
            FileName: corruptEntry.FileName,
            SourceBytes: corruptEntry.SourceBytes,
            SignatureDetectedMediaType: corruptEntry.SignatureDetectedMediaType,
            ProcessorSucceeded: corruptProcResult.IsSuccess,
            ProcessorFailureReason: corruptProcResult.FailureReason,
            OutputFileCount: corruptFiles);

        var envInfo = new EnvironmentInfo(
            CapturedAtUtc: DateTimeOffset.UtcNow,
            OsDescription: RuntimeInformation.OSDescription,
            ProcessArchitecture: RuntimeInformation.ProcessArchitecture.ToString(),
            DotNetVersion: Environment.Version.ToString(),
            CpuName: Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "unknown",
            LogicalProcessorCount: Environment.ProcessorCount,
            TotalPhysicalMemoryGb: Math.Round(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024.0 * 1024.0 * 1024.0), 2),
            SkiaSharpVersion: typeof(SKBitmap).Assembly.GetName().Version?.ToString() ?? "unknown",
            ProfileId: imageOptions.ProfileId,
            ProfileVersion: imageOptions.ProfileVersion,
            SamplingIntervalMs: opts.SamplingMs,
            MeasuredRunsPerImage: opts.Runs);

        var report = new PhaseAReport(envInfo, datasetEntries, storageResults, runMeasurements, summaries, corruptGate);

        await File.WriteAllTextAsync(Path.Combine(outputDir, "dataset-metadata.json"), JsonSerializer.Serialize(datasetEntries, JsonOpts));
        await File.WriteAllTextAsync(Path.Combine(outputDir, "storage-metrics.json"), JsonSerializer.Serialize(storageResults, JsonOpts));
        await File.WriteAllTextAsync(Path.Combine(outputDir, "processing-runs.json"), JsonSerializer.Serialize(report, JsonOpts));
        await File.WriteAllTextAsync(Path.Combine(outputDir, "storage-metrics.csv"), BuildStorageCsv(storageResults));
        await File.WriteAllTextAsync(Path.Combine(outputDir, "processing-runs.csv"), BuildProcessingRunsCsv(runMeasurements));
        await File.WriteAllTextAsync(Path.Combine(beforeAfterDir, "compare.html"), CompareHtmlGenerator.Generate(storageResults));

        Console.WriteLine($"Phase A complete. Artifacts written to {outputDir}");
    }

    private static async Task RunPhase2FbAsync(string datasetDir, string outputDir, CliOptions opts)
    {
        var inspector = new FileSignatureInspector();
        var baseEntries = new List<DatasetEntry>();
        foreach (var spec in BaseDatasetSpecs)
        {
            var path = Path.Combine(datasetDir, spec.FileName);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"Required dataset file missing: {path}");
            }
            baseEntries.Add(InspectImageFile(spec.Id, spec.RoleDescription, path, inspector, isDerived: false, notes: null));
        }

        var report = await AdaptiveExperimentRunner.RunAsync(baseEntries, outputDir, opts.Runs, opts.SamplingMs, JsonOpts);
        Console.WriteLine($"Phase 2FB complete. PhysicalOutputs={report.TotalPhysicalOutputs} | TotalBytes={report.TotalActualBytes} ({report.OverallSavingPercent}% saving) | Artifacts={outputDir}");
    }

    private static async Task RunPhaseBAsync(string repoRoot, string datasetDir, string outputDir, CliOptions opts)
    {
        var scope = string.IsNullOrWhiteSpace(opts.Scope)
            ? $"BENCH-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..4]}"
            : opts.Scope.Trim();

        if (!scope.StartsWith("BENCH-", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Benchmark scope '{scope}' must start with 'BENCH-'.");
        }

        var contextUnit = string.IsNullOrWhiteSpace(opts.ContextUnit) ? scope : opts.ContextUnit.Trim();
        var s3Options = LoadS3Options(repoRoot, writeEnabled: true, deleteEnabled: true);
        var s3OptionsWrapper = Microsoft.Extensions.Options.Options.Create(s3Options);
        var guard = new ObjectStorageBoundaryGuard(s3OptionsWrapper);
        var realAdapter = new S3ObjectStorageAdapter(s3OptionsWrapper, guard);
        var countingStorage = new CountingObjectStorageAdapter(realAdapter);

        var dbOptions = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(opts.SqlConnectionString)
            .Options;
        await using var db = new ResourceLabDbContext(dbOptions);
        await db.Database.MigrateAsync();

        var benchWorkspaceRoot = Path.Combine(outputDir, "phase-b-workspace");
        if (Directory.Exists(benchWorkspaceRoot)) Directory.Delete(benchWorkspaceRoot, recursive: true);
        var workspace = new LocalWorkspaceManager(benchWorkspaceRoot);
        var workspaceOpts = Microsoft.Extensions.Options.Options.Create(new WorkspaceOptions { RootPath = benchWorkspaceRoot });
        var scannerOpts = Microsoft.Extensions.Options.Options.Create(new MalwareScannerOptions
        {
            Host = opts.ClamAvHost,
            Port = opts.ClamAvPort,
            TimeoutSeconds = 30,
            FailClosed = true
        });
        var scanner = new ClamAvMalwareScanner(scannerOpts);
        var ingest = new UploadIngestService(workspace, new FileSignatureInspector(), scanner, workspaceOpts);
        var registry = new ResourceRegistryService(db, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
        var isAdaptive = string.Equals(opts.Profile, "adaptive", StringComparison.OrdinalIgnoreCase);
        var activeProfileId = isAdaptive ? ImageProcessingOptions.AdaptiveProfileId : ImageProcessingOptions.FixedProfileId;
        var imageOpts = Microsoft.Extensions.Options.Options.Create(new ImageProcessingOptions { ProfileId = activeProfileId });
        var countingProcessor = new CountingImageProcessor(new SkiaImageProcessor(imageOpts));
        var keyBuilder = new ObjectKeyBuilder(guard);

        var pipeline = new ImageUploadPipelineService(
            ingest,
            workspace,
            registry,
            registryObjectRegistry,
            countingProcessor,
            keyBuilder,
            countingStorage,
            imageOpts,
            NullLogger<ImageUploadPipelineService>.Instance);

        var e2eRuns = new List<E2EImageRunResult>();
        var allUploadedKeys = new List<string>();
        E2EImageRunResult? img01Result = null;

        try
        {
            foreach (var spec in BaseDatasetSpecs)
            {
                var filePath = Path.Combine(datasetDir, spec.FileName);
                var fileBytes = new FileInfo(filePath).Length;
                var procBefore = countingProcessor.InvocationCount;
                var putBefore = countingStorage.PutCount;
                var headBefore = countingStorage.HeadCount;

                await using var fs = File.OpenRead(filePath);
                var sw = Stopwatch.StartNew();
                var uploadRes = await pipeline.UploadAsync(new ImageUploadRequest(
                    Content: fs,
                    FileName: $"{spec.Id}-{spec.FileName}",
                    OwnerModule: "mxh",
                    OwnerScope: scope,
                    ContextId: $"bench-e2e-{scope}",
                    ContextUnit: contextUnit));
                sw.Stop();

                var keys = uploadRes.Variants.Select(v => v.ObjectKey).ToList();
                foreach (var k in keys)
                {
                    if (!k.StartsWith($"poc_lab/mxh/{scope}/images/", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException($"Boundary violation: key '{k}' outside 'poc_lab/mxh/{scope}/images/'.");
                    }
                }
                allUploadedKeys.AddRange(keys);

                var row = new E2EImageRunResult(
                    Id: spec.Id,
                    FileName: spec.FileName,
                    Outcome: uploadRes.Outcome.ToString(),
                    ResourceId: uploadRes.ResourceId,
                    AttachmentId: uploadRes.AttachmentId,
                    SourceBytes: fileBytes,
                    TotalVariantBytes: uploadRes.Variants.Sum(v => v.SizeBytes),
                    EndToEndElapsedMs: Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                    ProcessorInvocationsDelta: countingProcessor.InvocationCount - procBefore,
                    S3PutDelta: countingStorage.PutCount - putBefore,
                    S3HeadDelta: countingStorage.HeadCount - headBefore,
                    UploadedObjectKeys: keys,
                    Detail: uploadRes.Detail);

                e2eRuns.Add(row);
                if (spec.Id == "IMG-01") img01Result = row;
            }

            // Dedup test with IMG-07
            var derivedDir = Path.Combine(outputDir, "derived-inputs");
            Directory.CreateDirectory(derivedDir);
            var img07Path = Path.Combine(derivedDir, "img07-duplicate-of-img01.jpg");
            if (!File.Exists(img07Path))
            {
                File.Copy(Path.Combine(datasetDir, "img01.jpg"), img07Path, overwrite: true);
            }

            var dedupProcBefore = countingProcessor.InvocationCount;
            var dedupPutBefore = countingStorage.PutCount;
            await using var img07Stream = File.OpenRead(img07Path);
            var dedupSw = Stopwatch.StartNew();
            var dedupRes = await pipeline.UploadAsync(new ImageUploadRequest(
                Content: img07Stream,
                FileName: "IMG-07-duplicate-copy.jpg",
                OwnerModule: "mxh",
                OwnerScope: scope,
                ContextId: $"bench-dedup-{scope}",
                ContextUnit: contextUnit));
            dedupSw.Stop();

            var sqlResourceCount = await db.Resources.CountAsync(r => r.OwnerScope == scope && r.Id == img01Result!.ResourceId);
            var sqlAttachmentCount = await db.Attachments.CountAsync(a => a.ResourceId == img01Result!.ResourceId);
            var sqlObjectCount = await db.ResourceObjects.CountAsync(o => o.ResourceId == img01Result!.ResourceId);

            var dedupComparison = new DedupComparisonResult(
                OriginalId: "IMG-01",
                DuplicateId: "IMG-07",
                Scope: scope,
                ContextUnit: contextUnit,
                Outcome: dedupRes.Outcome.ToString(),
                OriginalResourceId: img01Result?.ResourceId,
                DuplicateResourceId: dedupRes.ResourceId,
                OriginalAttachmentId: img01Result?.AttachmentId,
                DuplicateAttachmentId: dedupRes.AttachmentId,
                SqlResourceCountForIdentity: sqlResourceCount,
                SqlAttachmentCountForIdentity: sqlAttachmentCount,
                SqlObjectCountForIdentity: sqlObjectCount,
                AdditionalStoredBytes: dedupRes.Variants.Sum(v => v.SizeBytes),
                AdditionalProcessorInvocations: countingProcessor.InvocationCount - dedupProcBefore,
                AdditionalS3PutOperations: countingStorage.PutCount - dedupPutBefore,
                DedupSavedBytes: img01Result?.TotalVariantBytes ?? 0,
                EndToEndElapsedMs: Math.Round(dedupSw.Elapsed.TotalMilliseconds, 3));

            // Corrupt gate test with IMG-08
            var img08Path = Path.Combine(outputDir, "derived-inputs", "img08-truncated-corrupt.jpg");
            if (!File.Exists(img08Path))
            {
                var raw = await File.ReadAllBytesAsync(Path.Combine(datasetDir, "img01.jpg"));
                await File.WriteAllBytesAsync(img08Path, raw[..(raw.Length / 3)]);
            }

            var corrPutBefore = countingStorage.PutCount;
            await using var img08Stream = File.OpenRead(img08Path);
            var corrRes = await pipeline.UploadAsync(new ImageUploadRequest(
                Content: img08Stream,
                FileName: "IMG-08-corrupt.jpg",
                OwnerModule: "mxh",
                OwnerScope: scope,
                ContextId: $"bench-corrupt-{scope}",
                ContextUnit: contextUnit));

            var corrSqlStatus = corrRes.ResourceId.HasValue
                ? (await db.Resources.AsNoTracking().FirstOrDefaultAsync(r => r.Id == corrRes.ResourceId.Value))?.Status.ToString()
                : null;
            var corrAttCount = corrRes.ResourceId.HasValue
                ? await db.Attachments.CountAsync(a => a.ResourceId == corrRes.ResourceId.Value)
                : 0;

            var corruptGate = new E2ECorruptGateResult(
                Id: "IMG-08",
                Outcome: corrRes.Outcome.ToString(),
                ResourceId: corrRes.ResourceId,
                AttachmentId: corrRes.AttachmentId,
                SqlResourceStatus: corrSqlStatus,
                SqlAttachmentCount: corrAttCount,
                AdditionalS3PutOperations: countingStorage.PutCount - corrPutBefore,
                WorkspaceUploadsClean: Directory.GetDirectories(Path.Combine(benchWorkspaceRoot, "uploads")).Length == 0,
                WorkspaceProcessingClean: Directory.GetDirectories(Path.Combine(benchWorkspaceRoot, "processing")).Length == 0,
                Detail: corrRes.Detail);

            CleanupVerificationResult? cleanup = null;
            if (!opts.KeepForDelivery)
            {
                cleanup = await ExecuteExactCleanupAsync(db, realAdapter, scope, allUploadedKeys.Union(countingStorage.PutKeys, StringComparer.Ordinal));
            }

            var phaseBReport = new PhaseBReport(
                ExecutedAtUtc: DateTimeOffset.UtcNow,
                Scope: scope,
                ContextUnit: contextUnit,
                StorageEndpoint: s3Options.ServiceUrl,
                BucketName: s3Options.BucketName,
                BasePrefix: s3Options.BasePrefix,
                ClamAvHost: opts.ClamAvHost,
                ClamAvPort: opts.ClamAvPort,
                E2ERuns: e2eRuns,
                DedupResult: dedupComparison,
                CorruptGate: corruptGate,
                Cleanup: cleanup);

            await File.WriteAllTextAsync(Path.Combine(outputDir, "dedup-and-e2e.json"), JsonSerializer.Serialize(phaseBReport, JsonOpts));
            if (cleanup is not null)
            {
                await File.WriteAllTextAsync(Path.Combine(outputDir, "cleanup-verification.json"), JsonSerializer.Serialize(cleanup, JsonOpts));
            }

            Console.WriteLine($"Phase B complete. Scope={scope} | KeepForDelivery={opts.KeepForDelivery}");
        }
        finally
        {
            if (Directory.Exists(benchWorkspaceRoot))
            {
                Directory.Delete(benchWorkspaceRoot, recursive: true);
            }
        }
    }

    private static async Task RunCleanupOnlyAsync(string repoRoot, string outputDir, CliOptions opts)
    {
        var scope = opts.Scope!.Trim();
        if (!scope.StartsWith("BENCH-", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Cleanup scope '{scope}' must start with 'BENCH-'.");
        }

        var s3Options = LoadS3Options(repoRoot, writeEnabled: true, deleteEnabled: true);
        var s3OptionsWrapper = Microsoft.Extensions.Options.Options.Create(s3Options);
        var guard = new ObjectStorageBoundaryGuard(s3OptionsWrapper);
        var realAdapter = new S3ObjectStorageAdapter(s3OptionsWrapper, guard);

        var dbOptions = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(opts.SqlConnectionString)
            .Options;
        await using var db = new ResourceLabDbContext(dbOptions);

        var extraKeys = new List<string>();
        var phaseBPath = Path.Combine(outputDir, "dedup-and-e2e.json");
        if (File.Exists(phaseBPath))
        {
            var prev = JsonSerializer.Deserialize<PhaseBReport>(await File.ReadAllTextAsync(phaseBPath), JsonOpts);
            if (prev is not null && string.Equals(prev.Scope, scope, StringComparison.Ordinal))
            {
                extraKeys.AddRange(prev.E2ERuns.SelectMany(r => r.UploadedObjectKeys));
            }
        }

        var cleanup = await ExecuteExactCleanupAsync(db, realAdapter, scope, extraKeys);
        await File.WriteAllTextAsync(Path.Combine(outputDir, "cleanup-verification.json"), JsonSerializer.Serialize(cleanup, JsonOpts));
        Console.WriteLine($"Cleanup complete for scope={scope}. AllVerified={cleanup.AllVerified}");
    }

    private static async Task<CleanupVerificationResult> ExecuteExactCleanupAsync(
        ResourceLabDbContext db,
        S3ObjectStorageAdapter adapter,
        string scope,
        IEnumerable<string> trackedKeys)
    {
        var sqlKeys = await db.ResourceObjects
            .Where(o => o.Resource.OwnerScope == scope)
            .Select(o => o.ObjectKey)
            .ToListAsync();

        var exactInventory = sqlKeys.Union(trackedKeys, StringComparer.Ordinal).ToList();
        var requiredPrefix = $"poc_lab/mxh/{scope}/";

        var deletedCount = 0;
        var headNotFoundCount = 0;

        foreach (var key in exactInventory)
        {
            if (!key.StartsWith(requiredPrefix, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Refusing to delete key '{key}' outside '{requiredPrefix}'.");
            }

            await adapter.DeleteObjectAsync(key);
            deletedCount++;

            var head = await adapter.HeadObjectAsync(key);
            if (head is null)
            {
                headNotFoundCount++;
            }
        }

        var resourceIds = await db.Resources
            .Where(r => r.OwnerScope == scope)
            .Select(r => r.Id)
            .ToListAsync();

        if (resourceIds.Count > 0)
        {
            await db.Attachments.Where(a => resourceIds.Contains(a.ResourceId)).ExecuteDeleteAsync();
            await db.ResourceObjects.Where(o => resourceIds.Contains(o.ResourceId)).ExecuteDeleteAsync();
            await db.ResourceJobs.Where(j => j.ResourceId != null && resourceIds.Contains(j.ResourceId.Value)).ExecuteDeleteAsync();
            await db.Resources.Where(r => resourceIds.Contains(r.Id)).ExecuteDeleteAsync();
        }

        var remRes = await db.Resources.CountAsync(r => r.OwnerScope == scope);
        var remAtt = await db.Attachments.CountAsync(a => a.Resource.OwnerScope == scope);
        var remObj = await db.ResourceObjects.CountAsync(o => o.Resource.OwnerScope == scope);
        var remJobs = await db.ResourceJobs.CountAsync(j => j.ResourceId != null && j.Resource!.OwnerScope == scope);

        var allVerified = deletedCount == exactInventory.Count &&
                          headNotFoundCount == exactInventory.Count &&
                          remRes == 0 && remAtt == 0 && remObj == 0 && remJobs == 0;

        return new CleanupVerificationResult(
            Scope: scope,
            ExecutedAtUtc: DateTimeOffset.UtcNow,
            TrackedKeysCount: exactInventory.Count,
            DeletedKeysCount: deletedCount,
            HeadNotFoundVerifiedCount: headNotFoundCount,
            RemainingSqlResources: remRes,
            RemainingSqlAttachments: remAtt,
            RemainingSqlObjects: remObj,
            RemainingSqlJobs: remJobs,
            AllVerified: allVerified);
    }

    private static DatasetEntry InspectImageFile(
        string id,
        string roleDescription,
        string filePath,
        FileSignatureInspector inspector,
        bool isDerived,
        string? notes)
    {
        var bytes = File.ReadAllBytes(filePath);
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var magicHex = string.Join(" ", bytes.Take(16).Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
        var sig = inspector.InspectFile(filePath);

        string? skiaFormat = null;
        int rawW = 0, rawH = 0, orientedW = 0, orientedH = 0;
        string? originStr = null;
        bool hasAlpha = false;

        using (var fs = File.OpenRead(filePath))
        using (var codec = SKCodec.Create(fs))
        {
            if (codec is not null)
            {
                skiaFormat = codec.EncodedFormat.ToString();
                rawW = codec.Info.Width;
                rawH = codec.Info.Height;
                var origin = codec.EncodedOrigin;
                originStr = origin.ToString();
                var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
                orientedW = swap ? rawH : rawW;
                orientedH = swap ? rawW : rawH;
                hasAlpha = codec.Info.AlphaType != SKAlphaType.Opaque;
            }
        }

        return new DatasetEntry(
            Id: id,
            RoleDescription: roleDescription,
            FileName: Path.GetFileName(filePath),
            FilePath: filePath,
            SourceBytes: bytes.LongLength,
            Sha256: sha,
            MagicHex: magicHex,
            SignatureDetectedMediaType: sig?.MediaType,
            SignatureDetectedResourceType: sig?.ResourceType.ToString(),
            SkiaEncodedFormat: skiaFormat,
            RawWidth: rawW,
            RawHeight: rawH,
            EncodedOrigin: originStr,
            OrientedWidth: orientedW,
            OrientedHeight: orientedH,
            HasAlpha: hasAlpha,
            IsDerived: isDerived,
            Notes: notes);
    }

    private static ObjectStorageOptions LoadS3Options(string repoRoot, bool writeEnabled, bool deleteEnabled)
    {
        var webDir = Path.Combine(repoRoot, "src", "CrmCommunity.Web");
        var config = new ConfigurationBuilder()
            .SetBasePath(webDir)
            .AddJsonFile("appsettings.json", optional: false)
            .AddUserSecrets("resourcelab-web-poc", reloadOnChange: false)
            .AddUserSecrets("resourcelab-storage-smoke-1a", reloadOnChange: false)
            .AddEnvironmentVariables()
            .Build();

        var s3Options = config.GetSection(ObjectStorageOptions.SectionName).Get<ObjectStorageOptions>()
            ?? new ObjectStorageOptions();
        s3Options.BasePrefix = "poc_lab/";
        s3Options.WriteEnabled = writeEnabled;
        s3Options.DeleteEnabled = deleteEnabled;
        s3Options.ValidateConfig();
        s3Options.ValidateCredentials();
        return s3Options;
    }

    private static string ResolveRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CrmCommunity.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }

    private static double Median(IEnumerable<double> values)
    {
        var arr = values.OrderBy(x => x).ToArray();
        if (arr.Length == 0) return 0;
        var mid = arr.Length / 2;
        return arr.Length % 2 == 1 ? arr[mid] : Math.Round((arr[mid - 1] + arr[mid]) / 2.0, 3);
    }

    private static long MedianLong(IEnumerable<long> values)
    {
        var arr = values.OrderBy(x => x).ToArray();
        if (arr.Length == 0) return 0;
        var mid = arr.Length / 2;
        return arr.Length % 2 == 1 ? arr[mid] : (arr[mid - 1] + arr[mid]) / 2;
    }

    private static string BuildStorageCsv(IReadOnlyList<ImageStorageResult> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Id,FileName,ActualFormat,OrientedWidth,OrientedHeight,HasAlpha,SourceBytes,ThumbBytes,FeedBytes,FullBytes,TotalStoredBytes,StorageDeltaBytes,StorageSavingPercent");
        foreach (var r in rows)
        {
            var thumb = r.Variants.FirstOrDefault(v => v.Role == "thumbnail")?.SizeBytes ?? 0;
            var feed = r.Variants.FirstOrDefault(v => v.Role == "feed")?.SizeBytes ?? 0;
            var full = r.Variants.FirstOrDefault(v => v.Role == "full")?.SizeBytes ?? 0;
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.Id},{r.FileName},{r.ActualSourceFormat},{r.OrientedWidth},{r.OrientedHeight},{r.HasAlpha},{r.SourceBytes},{thumb},{feed},{full},{r.TotalStoredBytes},{r.StorageDeltaBytes},{r.StorageSavingPercent:F2}"));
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

    private static CliOptions ParseArgs(string[] args)
    {
        var opts = new CliOptions();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--phase" when i + 1 < args.Length: opts.Phase = args[++i]; break;
                case "--profile" when i + 1 < args.Length: opts.Profile = args[++i]; break;
                case "--dataset-dir" when i + 1 < args.Length: opts.DatasetDir = args[++i]; break;
                case "--output-dir" when i + 1 < args.Length: opts.OutputDir = args[++i]; break;
                case "--runs" when i + 1 < args.Length: opts.Runs = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--sampling-ms" when i + 1 < args.Length: opts.SamplingMs = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--scope" when i + 1 < args.Length: opts.Scope = args[++i]; break;
                case "--context-unit" when i + 1 < args.Length: opts.ContextUnit = args[++i]; break;
                case "--sql-connection" when i + 1 < args.Length: opts.SqlConnectionString = args[++i]; break;
                case "--clamav-host" when i + 1 < args.Length: opts.ClamAvHost = args[++i]; break;
                case "--clamav-port" when i + 1 < args.Length: opts.ClamAvPort = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--allow-s3-write-delete": opts.AllowS3WriteDelete = true; break;
                case "--keep-for-delivery": opts.KeepForDelivery = true; break;
            }
        }
        return opts;
    }

    private sealed class CliOptions
    {
        public string Phase { get; set; } = "a";
        public string Profile { get; set; } = "fixed";
        public string? DatasetDir { get; set; }
        public string? OutputDir { get; set; }
        public int Runs { get; set; } = 3;
        public int SamplingMs { get; set; } = 10;
        public bool AllowS3WriteDelete { get; set; }
        public bool KeepForDelivery { get; set; }
        public string? Scope { get; set; }
        public string? ContextUnit { get; set; }
        public string SqlConnectionString { get; set; } =
            Environment.GetEnvironmentVariable("RESOURCELAB_SQL_CONNECTION")
            ?? "Server=localhost,14333;Database=ResourceLabDb;User Id=sa;Password=DevOnly_StrongPass123!;TrustServerCertificate=True;";
        public string ClamAvHost { get; set; } = "127.0.0.1";
        public int ClamAvPort { get; set; } = 3310;
    }
}
