using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Delivery;
using CrmCommunity.Web.Services.Processing.Document;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using CrmCommunity.Web.Services.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

var phase = "all";
var outputDir = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "benchmark-output", "3d"));

for (var i = 0; i < args.Length; i++)
{
    if (string.Equals(args[i], "--phase", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
    {
        phase = args[++i];
    }
    else if (string.Equals(args[i], "--output", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
    {
        outputDir = Path.GetFullPath(args[++i]);
    }
}

Directory.CreateDirectory(outputDir);
var datasetDir = ResolveSlice03DatasetDir();
var qpdfPath = ResolveToolPath("QPDF_PATH", @"C:\Program Files\qpdf\bin\qpdf.exe", "qpdf");
var gsPath = ResolveToolPath("GS_PATH", @"C:\Program Files\gs\gs10.08.1\bin\gswin64c.exe", "gswin64c");

var jsonOptions = new JsonSerializerOptions
{
    WriteIndented = true,
    Converters = { new JsonStringEnumConverter() }
};

Console.WriteLine($"ResourceLab.DocumentBenchmark | Phase={phase} | Dataset={datasetDir} | Output={outputDir}");
Console.WriteLine($"Tools: qpdf={qpdfPath} | gs={gsPath}");

var docOptions = new DocumentProcessingOptions
{
    QpdfExecutablePath = qpdfPath,
    GhostscriptExecutablePath = gsPath
};

if (phase.Equals("A", StringComparison.OrdinalIgnoreCase) || phase.Equals("all", StringComparison.OrdinalIgnoreCase))
{
    await RunPhaseAAsync(datasetDir, outputDir, docOptions, jsonOptions);
}

if (phase.Equals("B", StringComparison.OrdinalIgnoreCase) || phase.Equals("all", StringComparison.OrdinalIgnoreCase))
{
    await RunPhaseBAsync(datasetDir, outputDir, docOptions, jsonOptions);
}

static async Task RunPhaseAAsync(
    string datasetDir,
    string outputDir,
    DocumentProcessingOptions docOptions,
    JsonSerializerOptions jsonOptions)
{
    var dataset = new (string FileName, string Category)[]
    {
        ("doc01.pdf", "Ordinary"),
        ("doc02.pdf", "Scanned"),
        ("doc03-valid.pdf", "Mixed"),
        ("doc04.pdf", "Ordinary"),
        ("doc05.pdf", "Signed"),
        ("ex-01.pdf", "UnsignedInteractiveForm")
    };

    var policies = new[]
    {
        DocumentProcessingPolicy.Preserve,
        DocumentProcessingPolicy.Lossless,
        DocumentProcessingPolicy.Balanced
    };

    using var processor = new PdfDocumentProcessor(Options.Create(docOptions));
    var runs = new List<PhaseARunRow>();
    var artifactsRoot = Path.Combine(outputDir, "artifacts");
    var tempRoot = Path.Combine(outputDir, "_temp_phase_a");
    if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
    Directory.CreateDirectory(tempRoot);

    try
    {
        foreach (var policy in policies)
        {
            var policyArtifactDir = Path.Combine(artifactsRoot, policy.ToString().ToLowerInvariant());
            Directory.CreateDirectory(policyArtifactDir);

            foreach (var (fileName, category) in dataset)
            {
                var sourcePath = Path.Combine(datasetDir, fileName);
                var sourceBytes = new FileInfo(sourcePath).Length;
                var sourceSha = await ComputeSha256Async(sourcePath);

                // 1 warm-up run (not recorded)
                var warmDir = Path.Combine(tempRoot, $"warmup-{policy}-{fileName}");
                Directory.CreateDirectory(warmDir);
                _ = await processor.InspectAsync(sourcePath);
                _ = await processor.ProcessAsync(sourcePath, warmDir, policy);
                Directory.Delete(warmDir, true);

                // 3 measured runs
                for (var runIndex = 1; runIndex <= 3; runIndex++)
                {
                    var runDir = Path.Combine(tempRoot, $"run-{policy}-{fileName}-{runIndex}");
                    Directory.CreateDirectory(runDir);

                    var hostProc = Process.GetCurrentProcess();
                    var cpuStart = hostProc.TotalProcessorTime;

                    using var monitorCts = new CancellationTokenSource();
                    long peakTempBytes = 0;
                    long peakChildWsBytes = 0;
                    var monitorTask = Task.Run(async () =>
                    {
                        while (!monitorCts.IsCancellationRequested)
                        {
                            var dirBytes = GetDirectorySizeSafe(runDir);
                            if (dirBytes > peakTempBytes) peakTempBytes = dirBytes;

                            var childWs = SampleChildWorkingSetBytes();
                            if (childWs > peakChildWsBytes) peakChildWsBytes = childWs;

                            try { await Task.Delay(25, monitorCts.Token); }
                            catch (OperationCanceledException) { break; }
                        }
                    });

                    var inspectSw = Stopwatch.StartNew();
                    var inspection = await processor.InspectAsync(sourcePath);
                    inspectSw.Stop();

                    var processSw = Stopwatch.StartNew();
                    var result = await processor.ProcessAsync(sourcePath, runDir, policy);
                    processSw.Stop();

                    monitorCts.Cancel();
                    await monitorTask;
                    var cpuEnd = hostProc.TotalProcessorTime;

                    var finalTempBytes = GetDirectorySizeSafe(runDir);
                    if (finalTempBytes > peakTempBytes) peakTempBytes = finalTempBytes;

                    var actualOutcome = ClassifyOutcome(policy, result);
                    var savingPct = result.IsSuccess && sourceBytes > 0
                        ? Math.Round((1.0 - (double)result.OutputSizeBytes / sourceBytes) * 100.0, 2)
                        : 0.0;

                    runs.Add(new PhaseARunRow(
                        FileName: fileName,
                        Category: category,
                        RequestedPolicy: policy.ToString(),
                        RunIndex: runIndex,
                        IsSuccess: result.IsSuccess,
                        ActualOutcome: actualOutcome,
                        Classification: result.Classification.ToString(),
                        PageCount: result.PageCount,
                        SourceSizeBytes: sourceBytes,
                        CanonicalSizeBytes: result.OutputSizeBytes,
                        StorageDeltaBytes: result.OutputSizeBytes - sourceBytes,
                        StorageSavingPercent: savingPct,
                        IsPreserved: result.IsPreserved,
                        OptimizationSubprocessExecuted: result.OptimizationSubprocessExecuted,
                        InspectElapsedMs: Math.Round(inspectSw.Elapsed.TotalMilliseconds, 2),
                        ProcessElapsedMs: Math.Round(processSw.Elapsed.TotalMilliseconds, 2),
                        HostCpuDeltaMs: Math.Round((cpuEnd - cpuStart).TotalMilliseconds, 2),
                        SampledChildPeakWorkingSetMiB: Math.Round(peakChildWsBytes / (1024.0 * 1024.0), 2),
                        SampledPeakTempBytes: peakTempBytes,
                        SourceSha256: sourceSha,
                        CanonicalSha256: result.OutputHashSha256 ?? string.Empty,
                        DecisionReason: result.DecisionReason ?? result.FailureReason ?? string.Empty));

                    if (runIndex == 1 && result.IsSuccess && !string.IsNullOrWhiteSpace(result.OutputFilePath))
                    {
                        File.Copy(result.OutputFilePath, Path.Combine(policyArtifactDir, fileName), overwrite: true);
                    }

                    Directory.Delete(runDir, true);
                }

                var last = runs[^1];
                Console.WriteLine($"[Phase A] {policy,-8} | {fileName,-15} | {last.ActualOutcome,-17} | {last.SourceSizeBytes,10:N0} -> {last.CanonicalSizeBytes,10:N0} B ({last.StorageSavingPercent,6:F2}%) | Inspect={last.InspectElapsedMs,7:F1} ms | Process={last.ProcessElapsedMs,8:F1} ms");
            }
        }

        // Expected rejection fixtures
        var rejections = await RunRejectionFixturesAsync(datasetDir, tempRoot, processor, docOptions.QpdfExecutablePath);
        await File.WriteAllTextAsync(
            Path.Combine(outputDir, "phase_a_rejections.json"),
            JsonSerializer.Serialize(rejections, jsonOptions));
    }
    finally
    {
        if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
    }

    var summaries = runs
        .GroupBy(r => (r.FileName, r.Category, r.RequestedPolicy))
        .Select(g =>
        {
            var list = g.ToList();
            var inspectVals = list.Select(x => x.InspectElapsedMs).OrderBy(x => x).ToArray();
            var procVals = list.Select(x => x.ProcessElapsedMs).OrderBy(x => x).ToArray();
            var cpuVals = list.Select(x => x.HostCpuDeltaMs).OrderBy(x => x).ToArray();
            var rep = list[0];
            return new PhaseASummaryRow(
                FileName: rep.FileName,
                Category: rep.Category,
                RequestedPolicy: rep.RequestedPolicy,
                ActualOutcome: rep.ActualOutcome,
                Classification: rep.Classification,
                PageCount: rep.PageCount,
                SourceSizeBytes: rep.SourceSizeBytes,
                CanonicalSizeBytes: rep.CanonicalSizeBytes,
                StorageDeltaBytes: rep.StorageDeltaBytes,
                StorageSavingPercent: rep.StorageSavingPercent,
                IsPreserved: rep.IsPreserved,
                OptimizationSubprocessExecuted: rep.OptimizationSubprocessExecuted,
                MinInspectMs: inspectVals[0],
                MedianInspectMs: inspectVals[inspectVals.Length / 2],
                MaxInspectMs: inspectVals[^1],
                MinProcessMs: procVals[0],
                MedianProcessMs: procVals[procVals.Length / 2],
                MaxProcessMs: procVals[^1],
                MedianHostCpuMs: cpuVals[cpuVals.Length / 2],
                MaxSampledChildWorkingSetMiB: list.Max(x => x.SampledChildPeakWorkingSetMiB),
                MaxSampledPeakTempBytes: list.Max(x => x.SampledPeakTempBytes),
                SourceSha256: rep.SourceSha256,
                CanonicalSha256: rep.CanonicalSha256,
                DecisionReason: rep.DecisionReason);
        })
        .ToList();

    await File.WriteAllTextAsync(Path.Combine(outputDir, "phase_a_runs.json"), JsonSerializer.Serialize(runs, jsonOptions));
    await File.WriteAllTextAsync(Path.Combine(outputDir, "phase_a_summary.json"), JsonSerializer.Serialize(summaries, jsonOptions));
    await WritePhaseARunsCsvAsync(Path.Combine(outputDir, "phase_a_runs.csv"), runs);
    await WritePhaseASummaryCsvAsync(Path.Combine(outputDir, "phase_a_summary.csv"), summaries);
}

static async Task<List<RejectionRow>> RunRejectionFixturesAsync(
    string datasetDir,
    string tempRoot,
    PdfDocumentProcessor processor,
    string qpdfPath)
{
    var results = new List<RejectionRow>();
    var fixDir = Path.Combine(tempRoot, "rejections");
    Directory.CreateDirectory(fixDir);

    var doc01Path = Path.Combine(datasetDir, "doc01.pdf");
    var doc03Path = Path.Combine(datasetDir, "doc03.pdf");

    var corruptPath = Path.Combine(fixDir, "corrupt.pdf");
    await File.WriteAllBytesAsync(corruptPath, "%PDF-1.7\n%corrupt-truncated\n"u8.ToArray());

    var encryptedPath = Path.Combine(fixDir, "encrypted.pdf");
    var psi = new ProcessStartInfo
    {
        FileName = qpdfPath,
        UseShellExecute = false,
        RedirectStandardError = true,
        CreateNoWindow = true
    };
    psi.ArgumentList.Add("--encrypt");
    psi.ArgumentList.Add("user");
    psi.ArgumentList.Add("owner");
    psi.ArgumentList.Add("256");
    psi.ArgumentList.Add("--");
    psi.ArgumentList.Add(doc01Path);
    psi.ArgumentList.Add(encryptedPath);
    using (var p = Process.Start(psi)!) { await p.WaitForExitAsync(); }

    var unsafePath = Path.Combine(fixDir, "unsafe-action.pdf");
    WriteMinimalPdf(unsafePath, "/OpenAction << /Type /Action /S /GoTo /D [3 0 R /Fit] /Next << /Type /Action /S /Launch /F (calc.exe) >> >>");

    var embeddedPath = Path.Combine(fixDir, "embedded-file.pdf");
    WriteMinimalPdfWithEmbeddedStream(embeddedPath);

    var cases = new (string Name, string Path)[]
    {
        ("doc03.pdf (exit code 3)", doc03Path),
        ("corrupt.pdf", corruptPath),
        ("encrypted.pdf", encryptedPath),
        ("unsafe-action.pdf", unsafePath),
        ("embedded-file.pdf", embeddedPath)
    };

    foreach (var (name, path) in cases)
    {
        var insp = await processor.InspectAsync(path);
        results.Add(new RejectionRow(name, insp.IsValid, insp.Classification.ToString(), insp.QpdfExitCode, insp.Detail ?? string.Empty));
        Console.WriteLine($"[Rejection] {name,-24} | IsValid={insp.IsValid} | Class={insp.Classification} | Exit={insp.QpdfExitCode}");
    }

    return results;
}

static async Task RunPhaseBAsync(
    string datasetDir,
    string outputDir,
    DocumentProcessingOptions docOptions,
    JsonSerializerOptions jsonOptions)
{
    var webDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "CrmCommunity.Web"));
    var config = new ConfigurationBuilder()
        .SetBasePath(webDir)
        .AddJsonFile("appsettings.json", optional: false)
        .AddUserSecrets("resourcelab-web-poc", reloadOnChange: false)
        .AddUserSecrets("resourcelab-storage-smoke-1a", reloadOnChange: false)
        .AddEnvironmentVariables()
        .Build();

    var conn = Environment.GetEnvironmentVariable("RESOURCELAB_SQL_CONNECTION");
    if (string.IsNullOrWhiteSpace(conn))
    {
        conn = config.GetConnectionString("ResourceLabConnection");
    }
    if (string.IsNullOrWhiteSpace(conn))
    {
        conn = "Server=localhost,14333;Database=ResourceLabDb;User Id=sa;Password=DevOnly_StrongPass123!;TrustServerCertificate=True;";
    }

    var s3Options = config.GetSection(ObjectStorageOptions.SectionName).Get<ObjectStorageOptions>()
        ?? new ObjectStorageOptions();
    s3Options.BasePrefix = "poc_lab/";
    s3Options.WriteEnabled = true;
    s3Options.DeleteEnabled = true;

    if (string.IsNullOrWhiteSpace(s3Options.AccessKey) || string.IsNullOrWhiteSpace(s3Options.SecretKey))
    {
        throw new InvalidOperationException("VNPT S3 AccessKey/SecretKey missing for Phase B.");
    }

    var optsWrapper = Options.Create(s3Options);
    var guard = new ObjectStorageBoundaryGuard(optsWrapper);
    var adapter = new S3ObjectStorageAdapter(optsWrapper, guard);

    var clamAv = new ClamAvMalwareScanner(Options.Create(new MalwareScannerOptions
    {
        Host = "127.0.0.1",
        Port = 3310,
        TimeoutSeconds = 30,
        ChunkSizeBytes = 65536,
        FailClosed = true
    }));

    var workspaceRoot = Path.Combine(outputDir, "_temp_phase_b");
    if (Directory.Exists(workspaceRoot)) Directory.Delete(workspaceRoot, true);
    Directory.CreateDirectory(workspaceRoot);

    var scope = "DOC-3D-" + Guid.NewGuid().ToString("N")[..8];
    var uploadedKeys = new List<string>();
    var uploadEntries = new List<PhaseBUploadRow>();
    PhaseBRangeSmokeRow? rangeSmoke = null;
    int resourceCount = 0;
    int attachmentCount = 0;
    bool allDeletedVerified = false;
    bool sqlCleanVerified = false;

    try
    {
        var dbOpts = new DbContextOptionsBuilder<ResourceLabDbContext>().UseSqlServer(conn).Options;
        await using var db = new ResourceLabDbContext(dbOpts);
        await db.Database.MigrateAsync();

        var workspace = new LocalWorkspaceManager(workspaceRoot);
        var ingestService = new UploadIngestService(
            workspace,
            new FileSignatureInspector(),
            clamAv,
            Options.Create(new WorkspaceOptions { RootPath = workspaceRoot }));

        using var processor = new PdfDocumentProcessor(Options.Create(docOptions));
        var pipeline = new DocumentUploadPipelineService(
            ingestService,
            workspace,
            new ResourceRegistryService(db, TimeProvider.System),
            new ResourceObjectRegistryService(db, TimeProvider.System),
            processor,
            new ObjectKeyBuilder(guard),
            adapter,
            Options.Create(docOptions),
            NullLogger<DocumentUploadPipelineService>.Instance);

        var targets = new (string Label, string FileName)[]
        {
            ("doc01", "doc01.pdf"),
            ("doc02", "doc02.pdf"),
            ("doc05", "doc05.pdf"),
            ("doc01-dup", "doc01.pdf")
        };

        Guid? doc02ResourceId = null;
        string? doc02Key = null;
        long doc02CanonicalBytes = 0;

        foreach (var (label, fileName) in targets)
        {
            var bytes = await File.ReadAllBytesAsync(Path.Combine(datasetDir, fileName));
            await using var ms = new MemoryStream(bytes);
            var sw = Stopwatch.StartNew();
            var res = await pipeline.UploadAsync(new DocumentUploadRequest(
                Content: ms,
                FileName: label == "doc01-dup" ? "doc01-dup.pdf" : fileName,
                OwnerModule: "mxh",
                OwnerScope: scope,
                ContextId: "bench-3d",
                ContextUnit: scope));
            sw.Stop();

            if (res.CanonicalObject is not null)
            {
                uploadedKeys.Add(res.CanonicalObject.ObjectKey);
                if (label == "doc02")
                {
                    doc02ResourceId = res.ResourceId;
                    doc02Key = res.CanonicalObject.ObjectKey;
                    doc02CanonicalBytes = res.CanonicalObject.SizeBytes;
                }
            }

            uploadEntries.Add(new PhaseBUploadRow(
                Label: label,
                FileName: fileName,
                Outcome: res.Outcome.ToString(),
                ResourceId: res.ResourceId,
                AttachmentId: res.AttachmentId,
                SourceSizeBytes: res.SourceSizeBytes,
                CanonicalSizeBytes: res.CanonicalObject?.SizeBytes ?? 0,
                E2eElapsedMs: Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                ObjectKey: res.CanonicalObject?.ObjectKey ?? string.Empty));

            Console.WriteLine($"[Phase B] {label,-10} | Outcome={res.Outcome,-12} | E2E={sw.Elapsed.TotalMilliseconds,8:F1} ms | Resource={res.ResourceId}");
        }

        await using var verifyDb = new ResourceLabDbContext(dbOpts);
        resourceCount = await verifyDb.Resources.CountAsync(r => r.OwnerScope == scope);
        attachmentCount = await verifyDb.Attachments.CountAsync(a => a.ContextUnit == scope);

        // Single Range smoke test on DOC-02 canonical object in VNPT S3
        if (doc02Key is not null && doc02CanonicalBytes > 4096)
        {
            byte[] fullBytes;
            await using (var full = await adapter.OpenReadAsync(doc02Key))
            {
                using var copy = new MemoryStream();
                await full!.Content.CopyToAsync(copy);
                fullBytes = copy.ToArray();
            }

            var bParsed = HttpByteRangeParser.Parse("bytes=0-4095", null, doc02CanonicalBytes);
            byte[] bSlice;
            await using (var r1 = await adapter.OpenReadAsync(doc02Key, new ObjectByteRange(bParsed.Start, bParsed.End)))
            {
                using var copy = new MemoryStream();
                await r1!.Content.CopyToAsync(copy);
                bSlice = copy.ToArray();
            }

            var sParsed = HttpByteRangeParser.Parse("bytes=-1024", null, doc02CanonicalBytes);
            byte[] sSlice;
            await using (var r2 = await adapter.OpenReadAsync(doc02Key, new ObjectByteRange(sParsed.Start, sParsed.End)))
            {
                using var copy = new MemoryStream();
                await r2!.Content.CopyToAsync(copy);
                sSlice = copy.ToArray();
            }

            rangeSmoke = new PhaseBRangeSmokeRow(
                ObjectKey: doc02Key,
                CanonicalSizeBytes: doc02CanonicalBytes,
                BoundedRangeMatched: bSlice.AsSpan().SequenceEqual(fullBytes.AsSpan(0, 4096)),
                SuffixRangeMatched: sSlice.AsSpan().SequenceEqual(fullBytes.AsSpan(fullBytes.Length - 1024, 1024)));
            Console.WriteLine($"[Phase B Range] Key={doc02Key} | BoundedMatch={rangeSmoke.BoundedRangeMatched} | SuffixMatch={rangeSmoke.SuffixRangeMatched}");
        }
    }
    finally
    {
        var dbOpts = new DbContextOptionsBuilder<ResourceLabDbContext>().UseSqlServer(conn).Options;
        await using var cleanupDb = new ResourceLabDbContext(dbOpts);
        var dbKeys = await cleanupDb.ResourceObjects
            .Where(o => o.Resource.OwnerScope == scope)
            .Select(o => o.ObjectKey)
            .ToListAsync();

        var allKeys = dbKeys.Union(uploadedKeys, StringComparer.Ordinal).ToList();
        allDeletedVerified = true;
        foreach (var key in allKeys)
        {
            await adapter.DeleteObjectAsync(key);
            var head = await adapter.HeadObjectAsync(key);
            if (head is not null) allDeletedVerified = false;
        }

        var rIds = await cleanupDb.Resources.Where(r => r.OwnerScope == scope).Select(r => r.Id).ToListAsync();
        if (rIds.Count > 0)
        {
            await cleanupDb.Attachments.Where(a => rIds.Contains(a.ResourceId)).ExecuteDeleteAsync();
            await cleanupDb.ResourceObjects.Where(o => rIds.Contains(o.ResourceId)).ExecuteDeleteAsync();
            await cleanupDb.Resources.Where(r => rIds.Contains(r.Id)).ExecuteDeleteAsync();
        }

        sqlCleanVerified = await cleanupDb.Resources.CountAsync(r => r.OwnerScope == scope) == 0 &&
                           await cleanupDb.Attachments.CountAsync(a => a.ContextUnit == scope) == 0;

        if (Directory.Exists(workspaceRoot)) Directory.Delete(workspaceRoot, true);
    }

    var doc01Canonical = uploadEntries.FirstOrDefault(x => x.Label == "doc01")?.CanonicalSizeBytes ?? 0;
    var report = new PhaseBReport(
        Scope: scope,
        ProfileId: DocumentProcessingOptions.LosslessProfileId,
        Uploads: uploadEntries,
        ResourceCount: resourceCount,
        AttachmentCount: attachmentCount,
        PutCount: uploadedKeys.Count,
        DedupSavedBytes: doc01Canonical,
        RangeSmoke: rangeSmoke,
        ExactS3CleanupVerified: allDeletedVerified,
        SqlCleanupVerified: sqlCleanVerified);

    await File.WriteAllTextAsync(Path.Combine(outputDir, "phase_b_e2e.json"), JsonSerializer.Serialize(report, jsonOptions));
}

static string ClassifyOutcome(DocumentProcessingPolicy policy, DocumentProcessingResult r)
{
    if (!r.IsSuccess) return "Failed";
    if (policy == DocumentProcessingPolicy.Preserve && r.IsPreserved) return "ExplicitPreserve";
    if (r.IsPreserved && !r.OptimizationSubprocessExecuted &&
        r.Classification is PdfClassification.Signed or PdfClassification.UnsignedInteractiveForm or PdfClassification.EmptySignatureField)
        return "MandatoryPreserve";
    if (r.IsPreserved) return "FallbackToPreserve";
    return "Optimized";
}

static long SampleChildWorkingSetBytes()
{
    long total = 0;
    foreach (var name in new[] { "qpdf", "gswin64c" })
    {
        foreach (var proc in Process.GetProcessesByName(name))
        {
            try { total += proc.WorkingSet64; }
            catch { }
            finally { proc.Dispose(); }
        }
    }
    return total;
}

static long GetDirectorySizeSafe(string dir)
{
    if (!Directory.Exists(dir)) return 0;
    long sum = 0;
    try
    {
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            try { sum += new FileInfo(file).Length; } catch { }
        }
    }
    catch { }
    return sum;
}

static async Task<string> ComputeSha256Async(string path)
{
    await using var fs = File.OpenRead(path);
    var hash = await SHA256.HashDataAsync(fs);
    return Convert.ToHexStringLower(hash);
}

static string ResolveSlice03DatasetDir()
{
    var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
    while (dir is not null)
    {
        var candidate = Path.Combine(dir.FullName, "test-assets", "slice03");
        if (Directory.Exists(candidate)) return candidate;
        dir = dir.Parent;
    }
    throw new DirectoryNotFoundException("Could not locate test-assets/slice03.");
}

static string ResolveToolPath(string envVar, string winDefault, string fallback)
{
    var env = Environment.GetEnvironmentVariable(envVar);
    if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
    return File.Exists(winDefault) ? winDefault : fallback;
}

static void WriteMinimalPdf(string path, string extraCatalogEntries = "")
{
    var objects = new[]
    {
        "1 0 obj\n<< /Type /Catalog /Pages 2 0 R " + extraCatalogEntries + " >>\nendobj\n",
        "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n",
        "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Resources << >> >>\nendobj\n"
    };
    WritePdfFromObjects(path, objects);
}

static void WriteMinimalPdfWithEmbeddedStream(string path)
{
    var objects = new[]
    {
        "1 0 obj\n<< /Type /Catalog /Pages 2 0 R /Names << /Dests 4 0 R >> >>\nendobj\n",
        "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n",
        "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Resources << >> >>\nendobj\n",
        "4 0 obj\n<< /Type /EmbeddedFile /Length 5 >>\nstream\nhello\nendstream\nendobj\n"
    };
    WritePdfFromObjects(path, objects);
}

static void WritePdfFromObjects(string path, string[] objects)
{
    var sb = new StringBuilder("%PDF-1.4\n");
    var offsets = new List<int>();
    foreach (var obj in objects)
    {
        offsets.Add(Encoding.ASCII.GetByteCount(sb.ToString()));
        sb.Append(obj);
    }
    var xrefOffset = Encoding.ASCII.GetByteCount(sb.ToString());
    sb.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
    foreach (var off in offsets) sb.Append($"{off:D10} 00000 n \n");
    sb.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
    File.WriteAllBytes(path, Encoding.ASCII.GetBytes(sb.ToString()));
}

static async Task WritePhaseARunsCsvAsync(string path, List<PhaseARunRow> rows)
{
    var sb = new StringBuilder("FileName,Category,RequestedPolicy,RunIndex,IsSuccess,ActualOutcome,Classification,PageCount,SourceSizeBytes,CanonicalSizeBytes,StorageDeltaBytes,StorageSavingPercent,IsPreserved,OptimizationSubprocessExecuted,InspectElapsedMs,ProcessElapsedMs,HostCpuDeltaMs,SampledChildPeakWorkingSetMiB,SampledPeakTempBytes\n");
    foreach (var r in rows)
    {
        sb.AppendLine(string.Join(',',
            r.FileName, r.Category, r.RequestedPolicy, r.RunIndex, r.IsSuccess, r.ActualOutcome, r.Classification, r.PageCount,
            r.SourceSizeBytes, r.CanonicalSizeBytes, r.StorageDeltaBytes, r.StorageSavingPercent.ToString(CultureInfo.InvariantCulture),
            r.IsPreserved, r.OptimizationSubprocessExecuted,
            r.InspectElapsedMs.ToString(CultureInfo.InvariantCulture),
            r.ProcessElapsedMs.ToString(CultureInfo.InvariantCulture),
            r.HostCpuDeltaMs.ToString(CultureInfo.InvariantCulture),
            r.SampledChildPeakWorkingSetMiB.ToString(CultureInfo.InvariantCulture),
            r.SampledPeakTempBytes));
    }
    await File.WriteAllTextAsync(path, sb.ToString());
}

static async Task WritePhaseASummaryCsvAsync(string path, List<PhaseASummaryRow> rows)
{
    var sb = new StringBuilder("FileName,Category,RequestedPolicy,ActualOutcome,PageCount,SourceSizeBytes,CanonicalSizeBytes,StorageDeltaBytes,StorageSavingPercent,MinInspectMs,MedianInspectMs,MaxInspectMs,MinProcessMs,MedianProcessMs,MaxProcessMs,MedianHostCpuMs,MaxSampledChildWorkingSetMiB,MaxSampledPeakTempBytes\n");
    foreach (var r in rows)
    {
        sb.AppendLine(string.Join(',',
            r.FileName, r.Category, r.RequestedPolicy, r.ActualOutcome, r.PageCount,
            r.SourceSizeBytes, r.CanonicalSizeBytes, r.StorageDeltaBytes, r.StorageSavingPercent.ToString(CultureInfo.InvariantCulture),
            r.MinInspectMs.ToString(CultureInfo.InvariantCulture), r.MedianInspectMs.ToString(CultureInfo.InvariantCulture), r.MaxInspectMs.ToString(CultureInfo.InvariantCulture),
            r.MinProcessMs.ToString(CultureInfo.InvariantCulture), r.MedianProcessMs.ToString(CultureInfo.InvariantCulture), r.MaxProcessMs.ToString(CultureInfo.InvariantCulture),
            r.MedianHostCpuMs.ToString(CultureInfo.InvariantCulture),
            r.MaxSampledChildWorkingSetMiB.ToString(CultureInfo.InvariantCulture),
            r.MaxSampledPeakTempBytes));
    }
    await File.WriteAllTextAsync(path, sb.ToString());
}

internal sealed record PhaseARunRow(
    string FileName, string Category, string RequestedPolicy, int RunIndex, bool IsSuccess, string ActualOutcome,
    string Classification, int PageCount, long SourceSizeBytes, long CanonicalSizeBytes, long StorageDeltaBytes,
    double StorageSavingPercent, bool IsPreserved, bool OptimizationSubprocessExecuted,
    double InspectElapsedMs, double ProcessElapsedMs, double HostCpuDeltaMs,
    double SampledChildPeakWorkingSetMiB, long SampledPeakTempBytes,
    string SourceSha256, string CanonicalSha256, string DecisionReason);

internal sealed record PhaseASummaryRow(
    string FileName, string Category, string RequestedPolicy, string ActualOutcome, string Classification, int PageCount,
    long SourceSizeBytes, long CanonicalSizeBytes, long StorageDeltaBytes, double StorageSavingPercent,
    bool IsPreserved, bool OptimizationSubprocessExecuted,
    double MinInspectMs, double MedianInspectMs, double MaxInspectMs,
    double MinProcessMs, double MedianProcessMs, double MaxProcessMs,
    double MedianHostCpuMs, double MaxSampledChildWorkingSetMiB, long MaxSampledPeakTempBytes,
    string SourceSha256, string CanonicalSha256, string DecisionReason);

internal sealed record RejectionRow(string CaseName, bool IsValid, string Classification, int QpdfExitCode, string Detail);

internal sealed record PhaseBUploadRow(
    string Label, string FileName, string Outcome, Guid? ResourceId, Guid? AttachmentId,
    long SourceSizeBytes, long CanonicalSizeBytes, double E2eElapsedMs, string ObjectKey);

internal sealed record PhaseBRangeSmokeRow(string ObjectKey, long CanonicalSizeBytes, bool BoundedRangeMatched, bool SuffixRangeMatched);

internal sealed record PhaseBReport(
    string Scope, string ProfileId, List<PhaseBUploadRow> Uploads, int ResourceCount, int AttachmentCount,
    int PutCount, long DedupSavedBytes, PhaseBRangeSmokeRow? RangeSmoke,
    bool ExactS3CleanupVerified, bool SqlCleanupVerified);
