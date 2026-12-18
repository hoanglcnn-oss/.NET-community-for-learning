using System.Diagnostics;
using System.Text.Json;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Processing;
using CrmCommunity.Web.Services.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

var repoRoot = FindRepoRoot();
if (args.Length >= 2 && string.Equals(args[0], "--cleanup", StringComparison.Ordinal))
{
    return await CleanupPhaseBAsync(repoRoot, Path.GetFullPath(args[1]));
}

var datasetDir = Path.GetFullPath(Path.Combine(repoRoot, "..", "test-assets", "slice04"));
if (!Directory.Exists(datasetDir))
{
    Console.Error.WriteLine($"Dataset directory not found: {datasetDir}");
    return 1;
}

var outJsonPath = args.Length > 0
    ? Path.GetFullPath(args[0])
    : Path.Combine(repoRoot, "benchmark-output", "4e-phase-a.json");
Directory.CreateDirectory(Path.GetDirectoryName(outJsonPath)!);

var options = new VideoProcessingOptions
{
    FfmpegExecutablePath = ResolveTool("ffmpeg"),
    FfprobeExecutablePath = ResolveTool("ffprobe"),
    MaxConcurrentJobs = 1
};

var inspector = new FfprobeVideoInspector(Options.Create(options));
using var processor = new FfmpegHlsVideoProcessor(Options.Create(options), inspector);

var validFiles = new[] { "vid01.mp4", "vid02.mp4", "vid03.mp4", "vid04.mp4", "vid06.mp4" };
var results = new List<object>();

// Warmup JIT
_ = await inspector.InspectAsync(Path.Combine(datasetDir, "vid06.mp4"));

foreach (var fileName in validFiles)
{
    var sourcePath = Path.Combine(datasetDir, fileName);
    var workDir = Path.Combine(Path.GetTempPath(), $"resourcelab-bench4e-{Guid.NewGuid():N}");
    Directory.CreateDirectory(workDir);

    try
    {
        var inspection = await inspector.InspectAsync(sourcePath);
        if (!inspection.IsValid)
        {
            Console.Error.WriteLine($"Unexpected inspection failure for {fileName}: {inspection.FailureReason} - {inspection.Detail}");
            return 2;
        }

        var selfProc = Process.GetCurrentProcess();
        var hostCpuStart = selfProc.TotalProcessorTime;
        long hostPeakWs = selfProc.WorkingSet64;

        var baselineFfmpegPids = Process.GetProcessesByName("ffmpeg").Select(p => p.Id).ToHashSet();
        var childCpuByPid = new Dictionary<int, double>();
        long childPeakWsBytes = 0;

        using var monitorCts = new CancellationTokenSource();
        var monitorTask = Task.Run(async () =>
        {
            while (!monitorCts.IsCancellationRequested)
            {
                try
                {
                    selfProc.Refresh();
                    if (selfProc.WorkingSet64 > hostPeakWs) hostPeakWs = selfProc.WorkingSet64;

                    foreach (var p in Process.GetProcessesByName("ffmpeg"))
                    {
                        try
                        {
                            if (baselineFfmpegPids.Contains(p.Id)) continue;
                            if (p.WorkingSet64 > childPeakWsBytes) childPeakWsBytes = p.WorkingSet64;
                            var cpuSec = p.TotalProcessorTime.TotalSeconds;
                            if (!childCpuByPid.TryGetValue(p.Id, out var prev) || cpuSec > prev)
                            {
                                childCpuByPid[p.Id] = cpuSec;
                            }
                        }
                        catch { }
                        finally { p.Dispose(); }
                    }
                }
                catch { }

                try { await Task.Delay(100, monitorCts.Token); } catch { break; }
            }
        }, CancellationToken.None);

        var sw = Stopwatch.StartNew();
        var procResult = await processor.ProcessAsync(sourcePath, workDir, inspection);
        sw.Stop();

        monitorCts.Cancel();
        try { await monitorTask; } catch { }

        selfProc.Refresh();
        var hostCpuSec = (selfProc.TotalProcessorTime - hostCpuStart).TotalSeconds;
        var childCpuSec = childCpuByPid.Values.Sum();

        if (!procResult.IsSuccess)
        {
            Console.Error.WriteLine($"Processing failed for {fileName}: {procResult.FailureCode} - {procResult.FailureReason}");
            return 3;
        }

        var durationSec = inspection.DurationSeconds;
        var realtimeFactor = sw.Elapsed.TotalSeconds > 0 ? durationSec / sw.Elapsed.TotalSeconds : 0;
        var peakTempBytes = inspection.FileSizeBytes + procResult.TotalOutputBytes;

        var rungDetails = procResult.Renditions.Select(r =>
        {
            var rungBytes = r.PlaylistSizeBytes + r.Segments.Sum(s => s.SizeBytes);
            var measuredKbps = durationSec > 0 ? (rungBytes * 8.0 / durationSec / 1000.0) : 0;
            return new
            {
                r.Name,
                r.Width,
                r.Height,
                r.TargetFps,
                SegmentCount = r.Segments.Count,
                RungBytes = rungBytes,
                MeasuredAvgKbps = Math.Round(measuredKbps, 1),
                DeclaredBandwidthBps = r.BandwidthBps
            };
        }).ToList();

        var entry = new
        {
            File = fileName,
            SourceBytes = inspection.FileSizeBytes,
            SourceCodec = inspection.VideoCodec,
            HasAudio = inspection.HasAudio,
            SourceResolution = $"{inspection.EffectiveWidth}x{inspection.EffectiveHeight}",
            DurationSec = Math.Round(durationSec, 2),
            TargetFps = procResult.TargetFps,
            ElapsedMs = procResult.ElapsedMs,
            RealtimeFactor = Math.Round(realtimeFactor, 2),
            HostCpuSec = Math.Round(hostCpuSec, 3),
            HostPeakRamMB = Math.Round(hostPeakWs / 1048576.0, 2),
            ChildFfmpegCpuSec = Math.Round(childCpuSec, 3),
            ChildFfmpegPeakRamMB = Math.Round(childPeakWsBytes / 1048576.0, 2),
            PeakTempWorkspaceBytes = peakTempBytes,
            PosterBytes = procResult.PosterSizeBytes,
            MasterPlaylistBytes = procResult.MasterPlaylistSizeBytes,
            TotalHlsBytes = procResult.TotalOutputBytes,
            HlsToSourceRatio = Math.Round((double)procResult.TotalOutputBytes / inspection.FileSizeBytes, 2),
            Rungs = rungDetails
        };

        results.Add(entry);
        Console.WriteLine(
            $"{fileName}: src={inspection.FileSizeBytes / 1048576.0:F2}MiB | out={procResult.TotalOutputBytes / 1048576.0:F2}MiB ({entry.HlsToSourceRatio:F2}x) | elapsed={procResult.ElapsedMs}ms ({entry.RealtimeFactor:F2}x RT) | childCPU={entry.ChildFfmpegCpuSec:F2}s childRAM={entry.ChildFfmpegPeakRamMB:F1}MB | hostCPU={entry.HostCpuSec:F3}s hostRAM={entry.HostPeakRamMB:F1}MB");
    }
    finally
    {
        try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
    }
}

// Also verify vid05.mp4 oversized rejection without full transcode
var vid05Path = Path.Combine(datasetDir, "vid05.mp4");
var vid05Sw = Stopwatch.StartNew();
var vid05Insp = await inspector.InspectAsync(vid05Path);
vid05Sw.Stop();

var reportObj = new
{
    GeneratedUtc = DateTimeOffset.UtcNow,
    ProfileId = options.ProfileId,
    ProfileVersion = options.ProfileVersion,
    Machine = new
    {
        ProcessorCount = Environment.ProcessorCount,
        OS = Environment.OSVersion.ToString()
    },
    ValidFixtures = results,
    OversizedFixture = new
    {
        File = "vid05.mp4",
        SizeBytes = vid05Insp.FileSizeBytes,
        IsValid = vid05Insp.IsValid,
        FailureReason = vid05Insp.FailureReason.ToString(),
        ElapsedMs = vid05Sw.ElapsedMilliseconds
    }
};

await File.WriteAllTextAsync(outJsonPath, JsonSerializer.Serialize(reportObj, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"vid05.mp4 rejection: {vid05Insp.FailureReason} in {vid05Sw.ElapsedMilliseconds}ms");
Console.WriteLine($"Saved Phase A JSON: {outJsonPath}");
return 0;

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "CrmCommunity.sln")))
        {
            return dir.FullName;
        }
        dir = dir.Parent;
    }
    throw new DirectoryNotFoundException("Could not locate CrmCommunity.sln from current directory.");
}

static string ResolveTool(string name)
{
    var exeName = OperatingSystem.IsWindows() ? $"{name}.exe" : name;
    var candidates = new List<string>
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links", exeName)
    };
    var envPath = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
        + ";" + (Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? string.Empty)
        + ";" + (Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine) ?? string.Empty);
    foreach (var dir in envPath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        candidates.Add(Path.Combine(dir, exeName));
    }
    return candidates.FirstOrDefault(File.Exists) ?? name;
}

static async Task<int> CleanupPhaseBAsync(string repoRoot, string phaseBJsonPath)
{
    if (!File.Exists(phaseBJsonPath))
    {
        Console.Error.WriteLine($"Phase B JSON not found: {phaseBJsonPath}");
        return 1;
    }

    using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(phaseBJsonPath));
    var resourceIds = doc.RootElement
        .GetProperty("uploadedResources")
        .EnumerateArray()
        .Select(e => e.GetProperty("resourceId").GetGuid())
        .Distinct()
        .ToList();

    if (resourceIds.Count == 0)
    {
        Console.WriteLine("No resourceIds to clean up.");
        return 0;
    }

    var webDir = Path.Combine(repoRoot, "src", "CrmCommunity.Web");
    var config = new ConfigurationBuilder()
        .SetBasePath(webDir)
        .AddJsonFile("appsettings.json", optional: false)
        .AddUserSecrets("resourcelab-storage-smoke-1a", reloadOnChange: false)
        .AddJsonFile("appsettings.Local.json", optional: true)
        .AddEnvironmentVariables()
        .Build();

    var conn = Environment.GetEnvironmentVariable("RESOURCELAB_SQL_CONNECTION")
        ?? config.GetConnectionString("DefaultConnection");
    if (string.IsNullOrWhiteSpace(conn))
    {
        conn = "Server=localhost,14333;Database=ResourceLabDb;User Id=sa;Password=DevOnly_StrongPass123!;TrustServerCertificate=True;";
    }

    var s3Opts = config.GetSection(ObjectStorageOptions.SectionName).Get<ObjectStorageOptions>() ?? new ObjectStorageOptions();
    s3Opts.BasePrefix = "poc_lab/";
    s3Opts.WriteEnabled = true;
    s3Opts.DeleteEnabled = true;

    var optsWrapper = Options.Create(s3Opts);
    var guard = new ObjectStorageBoundaryGuard(optsWrapper);
    using var s3 = new S3ObjectStorageAdapter(optsWrapper, guard);

    var dbOpts = new DbContextOptionsBuilder<ResourceLabDbContext>()
        .UseSqlServer(conn, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
        .Options;
    await using var db = new ResourceLabDbContext(dbOpts);

    var keys = await db.ResourceObjects
        .AsNoTracking()
        .Where(o => resourceIds.Contains(o.ResourceId))
        .Select(o => o.ObjectKey)
        .ToListAsync();

    var errors = new List<string>();
    var deletedCount = 0;
    foreach (var key in keys)
    {
        try
        {
            await s3.DeleteObjectAsync(key);
            var head = await s3.HeadObjectAsync(key);
            if (head is not null)
            {
                errors.Add($"HEAD not null after DELETE: {key}");
            }
            else
            {
                deletedCount++;
            }
        }
        catch (Exception ex)
        {
            errors.Add($"Delete/HEAD failed for {key}: {ex.Message}");
        }
    }

    if (errors.Count > 0)
    {
        Console.Error.WriteLine($"S3 cleanup incomplete; SQL inventory retained. Errors: {string.Join(" | ", errors)}");
        return 2;
    }

    await db.Attachments.Where(a => resourceIds.Contains(a.ResourceId)).ExecuteDeleteAsync();
    await db.ResourceJobs.Where(j => j.ResourceId.HasValue && resourceIds.Contains(j.ResourceId.Value)).ExecuteDeleteAsync();
    await db.ResourceObjects.Where(o => resourceIds.Contains(o.ResourceId)).ExecuteDeleteAsync();
    await db.Resources.Where(r => resourceIds.Contains(r.Id)).ExecuteDeleteAsync();

    Console.WriteLine($"Cleanup OK: deleted {deletedCount} S3 objects (verified HEAD==null) and {resourceIds.Count} SQL resources.");
    return 0;
}
