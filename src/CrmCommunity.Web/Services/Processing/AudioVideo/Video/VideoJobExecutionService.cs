using System.Collections.Concurrent;
using System.Security.Cryptography;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using CrmCommunity.Web.Services.Security;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Processing.AudioVideo.Video;

public sealed record VideoPublishItem(
    string LocalFilePath,
    string ObjectKey,
    string Role,
    string ContentType,
    long SizeBytes,
    int? Width,
    int? Height);

public enum VideoJobExecutionOutcome
{
    Succeeded,
    Requeued,
    FailedPermanent,
    FailedRetryExhausted,
    OwnershipLost,
    UnknownCommitRetained
}

public sealed record VideoJobExecutionResult(
    VideoJobExecutionOutcome Outcome,
    Guid JobId,
    int AttemptNumber,
    Guid? ResourceId,
    Guid? AttachmentId,
    string? ErrorCode,
    string? Detail);

public sealed class VideoJobExecutionService
{
    private static readonly HashSet<string> PermanentFailureCodes = new(StringComparer.Ordinal)
    {
        "InvalidSource",
        "FileNotFound",
        "EmptyFile",
        "FileTooLarge",
        "InvalidOrCorrupt",
        "NoVideoStream",
        "InvalidDimensions",
        "ResolutionTooLarge",
        "InvalidDuration",
        "DurationTooLong",
        "TranscodeFailed",
        "WorkspaceLimitExceeded",
        "InvalidOutput",
        "MisalignedSegments",
        "InventoryKeySetMismatch"
    };

    private readonly ResourceRegistryService _registry;
    private readonly ResourceObjectRegistryService _objectRegistry;
    private readonly VideoJobRegistryService _videoJobs;
    private readonly LocalWorkspaceManager _workspace;
    private readonly IVideoInspector _inspector;
    private readonly IVideoProcessor _processor;
    private readonly ObjectKeyBuilder _keyBuilder;
    private readonly IObjectStorageAdapter _storage;
    private readonly ActiveVideoJobTracker _tracker;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly VideoProcessingOptions _options;
    private readonly ILogger<VideoJobExecutionService> _logger;
    private readonly Func<Guid, int, int, CancellationToken, Task<Guid>>? _completeJobOverride;

    public VideoJobExecutionService(
        ResourceRegistryService registry,
        ResourceObjectRegistryService objectRegistry,
        VideoJobRegistryService videoJobs,
        LocalWorkspaceManager workspace,
        IVideoInspector inspector,
        IVideoProcessor processor,
        ObjectKeyBuilder keyBuilder,
        IObjectStorageAdapter storage,
        ActiveVideoJobTracker tracker,
        IServiceScopeFactory scopeFactory,
        IOptions<VideoProcessingOptions> options,
        ILogger<VideoJobExecutionService> logger)
        : this(registry, objectRegistry, videoJobs, workspace, inspector, processor, keyBuilder, storage, tracker, scopeFactory, options, logger, null)
    {
    }

    internal VideoJobExecutionService(
        ResourceRegistryService registry,
        ResourceObjectRegistryService objectRegistry,
        VideoJobRegistryService videoJobs,
        LocalWorkspaceManager workspace,
        IVideoInspector inspector,
        IVideoProcessor processor,
        ObjectKeyBuilder keyBuilder,
        IObjectStorageAdapter storage,
        ActiveVideoJobTracker tracker,
        IServiceScopeFactory scopeFactory,
        IOptions<VideoProcessingOptions> options,
        ILogger<VideoJobExecutionService> logger,
        Func<Guid, int, int, CancellationToken, Task<Guid>>? completeJobOverride)
    {
        _registry = registry;
        _objectRegistry = objectRegistry;
        _videoJobs = videoJobs;
        _workspace = workspace;
        _inspector = inspector;
        _processor = processor;
        _keyBuilder = keyBuilder;
        _storage = storage;
        _tracker = tracker;
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
        _completeJobOverride = completeJobOverride;
    }

    public static bool IsPermanentFailureCode(string? code) =>
        !string.IsNullOrWhiteSpace(code) && PermanentFailureCodes.Contains(code);

    internal static IReadOnlyList<VideoPublishItem> BuildPublishPlan(
        Resource resource,
        VideoProcessingResult processed,
        string attemptOutputDir,
        ObjectKeyBuilder keyBuilder)
    {
        var resourceIdStr = resource.Id.ToString("N");
        var items = new List<VideoPublishItem>();

        var posterLocal = Path.Combine(attemptOutputDir, processed.PosterRelativePath!);
        items.Add(new VideoPublishItem(
            LocalFilePath: posterLocal,
            ObjectKey: keyBuilder.BuildKey(resource.OwnerModule, resource.OwnerScope, ResourceObjectType.Videos, resourceIdStr, "poster.webp"),
            Role: "poster",
            ContentType: "image/webp",
            SizeBytes: processed.PosterSizeBytes,
            Width: null,
            Height: null));

        var masterLocal = Path.Combine(attemptOutputDir, processed.MasterPlaylistRelativePath!);
        items.Add(new VideoPublishItem(
            LocalFilePath: masterLocal,
            ObjectKey: keyBuilder.BuildKey(resource.OwnerModule, resource.OwnerScope, ResourceObjectType.Videos, resourceIdStr, "master.m3u8"),
            Role: "hls-master",
            ContentType: "application/vnd.apple.mpegurl",
            SizeBytes: processed.MasterPlaylistSizeBytes,
            Width: null,
            Height: null));

        foreach (var rung in processed.Renditions)
        {
            var mediaLocal = Path.Combine(attemptOutputDir, rung.PlaylistRelativePath.Replace('/', Path.DirectorySeparatorChar));
            items.Add(new VideoPublishItem(
                LocalFilePath: mediaLocal,
                ObjectKey: keyBuilder.BuildKey(resource.OwnerModule, resource.OwnerScope, ResourceObjectType.Videos, resourceIdStr, rung.PlaylistRelativePath),
                Role: $"hls-playlist:{rung.Name}",
                ContentType: "application/vnd.apple.mpegurl",
                SizeBytes: rung.PlaylistSizeBytes,
                Width: rung.Width,
                Height: rung.Height));

            foreach (var seg in rung.Segments)
            {
                var segLocal = Path.Combine(attemptOutputDir, seg.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                items.Add(new VideoPublishItem(
                    LocalFilePath: segLocal,
                    ObjectKey: keyBuilder.BuildKey(resource.OwnerModule, resource.OwnerScope, ResourceObjectType.Videos, resourceIdStr, seg.RelativePath),
                    Role: $"hls-segment:{rung.Name}",
                    ContentType: "video/mp2t",
                    SizeBytes: seg.SizeBytes,
                    Width: rung.Width,
                    Height: rung.Height));
            }
        }

        return items;
    }

    public async Task<VideoJobExecutionResult> ExecuteClaimedJobAsync(
        ResourceJob claimedJob,
        CancellationToken stoppingToken = default)
    {
        var jobKey = claimedJob.Id.ToString("N");
        var attempt = claimedJob.AttemptCount;
        var maxAttempts = Math.Max(1, _options.MaxJobAttempts);

        _tracker.Register(claimedJob.Id, attempt);
        using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using var heartbeatStopCts = CancellationTokenSource.CreateLinkedTokenSource(jobCts.Token);
        var heartbeatTask = RunHeartbeatLoopAsync(claimedJob.Id, attempt, heartbeatStopCts.Token, jobCts);

        try
        {
            if (!claimedJob.ResourceId.HasValue || string.IsNullOrWhiteSpace(claimedJob.WorkspacePath))
            {
                return await HandlePermanentFailureAsync(
                    _videoJobs, claimedJob, attempt, "InvalidSource", "Job is missing ResourceId or WorkspacePath.", jobKey);
            }

            var resource = await _registry.GetResourceByIdAsync(claimedJob.ResourceId.Value, jobCts.Token);
            if (resource is null)
            {
                return await HandlePermanentFailureAsync(
                    _videoJobs, claimedJob, attempt, "InvalidSource", $"Resource '{claimedJob.ResourceId}' not found.", jobKey);
            }

            string sourcePath;
            try
            {
                sourcePath = _workspace.ResolveWorkspacePath(claimedJob.WorkspacePath);
            }
            catch (Exception ex)
            {
                return await HandlePermanentFailureAsync(
                    _videoJobs, claimedJob, attempt, "InvalidSource", ex.Message, jobKey);
            }

            if (!File.Exists(sourcePath))
            {
                return await HandlePermanentFailureAsync(
                    _videoJobs, claimedJob, attempt, "InvalidSource", "Staged source.bin is missing.", jobKey);
            }

            var fileInfo = new FileInfo(sourcePath);
            if (fileInfo.Length != resource.SourceSizeBytes)
            {
                return await HandlePermanentFailureAsync(
                    _videoJobs, claimedJob, attempt, "InvalidSource",
                    $"Staged source size {fileInfo.Length} does not match expected {resource.SourceSizeBytes}.", jobKey);
            }

            var actualSha = await ComputeFileSha256Async(sourcePath, jobCts.Token);
            if (!string.Equals(actualSha, resource.SourceHash, StringComparison.OrdinalIgnoreCase))
            {
                return await HandlePermanentFailureAsync(
                    _videoJobs, claimedJob, attempt, "InvalidSource", "Staged source SHA-256 mismatch.", jobKey);
            }

            var inspection = await _inspector.InspectAsync(sourcePath, jobCts.Token);
            if (!inspection.IsValid)
            {
                return await HandlePermanentFailureAsync(
                    _videoJobs, claimedJob, attempt, inspection.FailureReason.ToString(),
                    inspection.Detail ?? "Video inspection failed.", jobKey);
            }

            var attemptOutDir = _workspace.GetProcessingAttemptOutputDirectory(jobKey, attempt);
            var processed = await _processor.ProcessAsync(sourcePath, attemptOutDir, inspection, jobCts.Token);
            if (!processed.IsSuccess)
            {
                var code = processed.FailureCode ?? "TranscodeFailed";
                if (IsPermanentFailureCode(code))
                {
                    return await HandlePermanentFailureAsync(
                        _videoJobs, claimedJob, attempt, code, processed.FailureReason ?? "Video processing failed.", jobKey);
                }

                return await HandleRetryableFailureAsync(
                    _videoJobs, claimedJob, attempt, maxAttempts, code, processed.FailureReason ?? "Retryable processing failure.", jobKey);
            }

            if (!await _videoJobs.VerifyAttemptOwnershipAsync(claimedJob.Id, attempt, jobCts.Token))
            {
                TryCleanupAttemptWorkspace(jobKey, attempt);
                return new VideoJobExecutionResult(
                    VideoJobExecutionOutcome.OwnershipLost, claimedJob.Id, attempt, resource.Id, null,
                    "AttemptOwnershipLost", "Attempt lost ownership before preparing expected inventory.");
            }

            var publishPlan = BuildPublishPlan(resource, processed, attemptOutDir, _keyBuilder);
            var expectedObjects = publishPlan
                .Select(p => new ExpectedResourceObject(
                    ObjectKey: p.ObjectKey,
                    Role: p.Role,
                    ContentType: p.ContentType,
                    IsRequired: true,
                    ImageRoles: null,
                    Width: p.Width,
                    Height: p.Height))
                .ToList();

            var (isConsistent, mismatchDetail) = await _objectRegistry.PrepareVideoExpectedObjectsAsync(
                resource.Id, expectedObjects, jobCts.Token);

            if (!isConsistent)
            {
                return await HandlePermanentFailureAsync(
                    _videoJobs, claimedJob, attempt, "InventoryKeySetMismatch", mismatchDetail ?? "Inventory key set mismatch.", jobKey);
            }

            var (uploadSuccess, uploadErrorCode, uploadErrorDetail, objectUpdates) =
                await UploadAndVerifyBatchAsync(publishPlan, jobCts.Token);

            if (objectUpdates.Count > 0)
            {
                if (!await _videoJobs.VerifyAttemptOwnershipAsync(claimedJob.Id, attempt, CancellationToken.None))
                {
                    TryCleanupAttemptWorkspace(jobKey, attempt);
                    return new VideoJobExecutionResult(
                        VideoJobExecutionOutcome.OwnershipLost, claimedJob.Id, attempt, resource.Id, null,
                        "AttemptOwnershipLost", "Attempt lost ownership during S3 publication; staged source preserved.");
                }

                try
                {
                    await _objectRegistry.BatchUpdateObjectStatusesAsync(resource.Id, objectUpdates, CancellationToken.None);
                }
                catch (Exception batchEx)
                {
                    _logger.LogWarning(batchEx, "Failed to flush batch object statuses for resource {ResourceId}.", resource.Id);
                }
            }

            if (!uploadSuccess)
            {
                return await HandleRetryableFailureAsync(
                    _videoJobs, claimedJob, attempt, maxAttempts, uploadErrorCode!, uploadErrorDetail!, jobKey);
            }

            // Stop heartbeat cleanly before final atomic commit so heartbeat cannot race with completion.
            heartbeatStopCts.Cancel();
            await SafeAwaitAsync(heartbeatTask);

            try
            {
                var attachmentId = _completeJobOverride is not null
                    ? await _completeJobOverride(claimedJob.Id, attempt, publishPlan.Count, stoppingToken)
                    : await _videoJobs.CompleteVideoJobReadyAsync(claimedJob.Id, attempt, publishPlan.Count, stoppingToken);

                TryCleanupWholeJobWorkspace(jobKey, claimedJob.Id);
                return new VideoJobExecutionResult(
                    VideoJobExecutionOutcome.Succeeded, claimedJob.Id, attempt, resource.Id, attachmentId, null, "Completed");
            }
            catch (Exception commitEx)
            {
                return await HandleCompletionCommitUncertaintyAsync(claimedJob, attempt, maxAttempts, resource.Id, jobKey, commitEx);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            heartbeatStopCts.Cancel();
            await SafeAwaitAsync(heartbeatTask);

            TryCleanupAttemptWorkspace(jobKey, attempt);

            if (attempt < maxAttempts)
            {
                var requeued = await _videoJobs.RequeueVideoJobAsync(claimedJob.Id, attempt, "WorkerShutdown", CancellationToken.None);
                return new VideoJobExecutionResult(
                    requeued ? VideoJobExecutionOutcome.Requeued : VideoJobExecutionOutcome.OwnershipLost,
                    claimedJob.Id, attempt, claimedJob.ResourceId, null,
                    requeued ? "WorkerShutdown" : "AttemptOwnershipLost",
                    requeued ? "Worker shutting down; job requeued." : "Attempt ownership lost during shutdown.");
            }

            var failed = await _videoJobs.FailVideoJobTerminalAsync(claimedJob.Id, attempt, "MaxAttemptsExceeded", CancellationToken.None);
            if (failed)
            {
                TryCleanupWholeJobWorkspace(jobKey, claimedJob.Id);
            }

            return new VideoJobExecutionResult(
                failed ? VideoJobExecutionOutcome.FailedRetryExhausted : VideoJobExecutionOutcome.OwnershipLost,
                claimedJob.Id, attempt, claimedJob.ResourceId, null,
                failed ? "MaxAttemptsExceeded" : "AttemptOwnershipLost",
                failed ? "Worker shutting down at max attempts." : "Attempt ownership lost at max attempts; staged source preserved.");
        }
        catch (OperationCanceledException)
        {
            heartbeatStopCts.Cancel();
            await SafeAwaitAsync(heartbeatTask);
            return await HandleRetryableFailureAsync(
                _videoJobs, claimedJob, attempt, maxAttempts, "AttemptLeaseLost", "Job execution canceled due to lost heartbeat/lease.", jobKey);
        }
        catch (Exception ex)
        {
            heartbeatStopCts.Cancel();
            await SafeAwaitAsync(heartbeatTask);
            _logger.LogError(ex, "Unexpected failure executing video job {JobId} (attempt {Attempt}).", claimedJob.Id, attempt);
            return await HandleRetryableFailureAsync(
                _videoJobs, claimedJob, attempt, maxAttempts, "ExecutionFailed", ex.Message, jobKey);
        }
        finally
        {
            heartbeatStopCts.Cancel();
            await SafeAwaitAsync(heartbeatTask);
            _tracker.Unregister(claimedJob.Id, attempt);
        }
    }

    private async Task<(bool Success, string? ErrorCode, string? Detail, List<(string ObjectKey, long SizeBytes, string OutputHash, ResourceObjectStatus Status)> Updates)>
        UploadAndVerifyBatchAsync(IReadOnlyList<VideoPublishItem> items, CancellationToken ct)
    {
        var maxConcurrency = Math.Max(1, _options.MaxS3UploadConcurrency);
        using var sem = new SemaphoreSlim(maxConcurrency);
        var updates = new ConcurrentBag<(string ObjectKey, long SizeBytes, string OutputHash, ResourceObjectStatus Status)>();
        var errors = new ConcurrentBag<(string Code, string Detail)>();

        // Ensure all S3 tasks finish before returning (REV-4C-01: stop all S3 tasks before retry/cleanup).
        var tasks = items.Select(async item =>
        {
            await sem.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                var hash = await ComputeFileSha256Async(item.LocalFilePath, ct);

                await using (var fs = new FileStream(item.LocalFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
                {
                    await _storage.PutObjectAsync(item.ObjectKey, fs, item.ContentType, ct);
                }

                updates.Add((item.ObjectKey, item.SizeBytes, hash, ResourceObjectStatus.Stored));

                var head = await _storage.HeadObjectAsync(item.ObjectKey, ct);
                if (head is null || head.ContentLength != item.SizeBytes)
                {
                    errors.Add(("S3VerifyFailed", $"HEAD verification failed for '{item.ObjectKey}' (expected {item.SizeBytes}, got {head?.ContentLength})."));
                    return;
                }

                updates.Add((item.ObjectKey, item.SizeBytes, hash, ResourceObjectStatus.Verified));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                errors.Add(("S3UploadFailed", $"S3 publish failed for '{item.ObjectKey}': {ex.Message}"));
            }
            finally
            {
                sem.Release();
            }
        }).ToList();

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }

        // Collapse multiple updates per ObjectKey keeping the latest status (Verified > Stored).
        var deduped = updates
            .GroupBy(u => u.ObjectKey, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(x => (int)x.Status).First())
            .ToList();

        if (!errors.IsEmpty)
        {
            var first = errors.First();
            return (false, first.Code, first.Detail, deduped);
        }

        return (true, null, null, deduped);
    }

    private async Task<VideoJobExecutionResult> HandleCompletionCommitUncertaintyAsync(
        ResourceJob claimedJob,
        int attempt,
        int maxAttempts,
        Guid resourceId,
        string jobKey,
        Exception commitEx)
    {
        _logger.LogWarning(commitEx, "Completion commit outcome uncertain for job {JobId}; re-querying with fresh DbContext.", claimedJob.Id);

        try
        {
            using var freshScope = _scopeFactory.CreateScope();
            var freshRegistry = freshScope.ServiceProvider.GetRequiredService<VideoJobRegistryService>();
            var freshJob = await freshRegistry.GetJobWithResourceAsync(claimedJob.Id, CancellationToken.None);

            if (freshJob?.Status == ResourceJobStatus.Succeeded &&
                freshJob.Resource?.Status == ResourceStatus.Ready)
            {
                TryCleanupWholeJobWorkspace(jobKey, claimedJob.Id);
                return new VideoJobExecutionResult(
                    VideoJobExecutionOutcome.Succeeded, claimedJob.Id, attempt, resourceId, freshJob.AttachmentId, null,
                    "Completed (verified after uncertain commit).");
            }

            if (freshJob?.Status == ResourceJobStatus.Running)
            {
                if (freshJob.AttemptCount != attempt)
                {
                    TryCleanupAttemptWorkspace(jobKey, attempt);
                    return new VideoJobExecutionResult(
                        VideoJobExecutionOutcome.OwnershipLost, claimedJob.Id, attempt, resourceId, null,
                        "AttemptOwnershipLost", "Another attempt claimed ownership; staged source preserved.");
                }

                return await HandleRetryableFailureAsync(
                    freshRegistry, claimedJob, attempt, maxAttempts, "CommitFailed", commitEx.Message, jobKey);
            }
        }
        catch (Exception requeryEx)
        {
            _logger.LogError(
                requeryEx,
                "Fresh DbContext re-query failed for job {JobId}; retaining staged source and SQL state for reconciliation.",
                claimedJob.Id);
        }

        return new VideoJobExecutionResult(
            VideoJobExecutionOutcome.UnknownCommitRetained, claimedJob.Id, attempt, resourceId, null,
            "CommitUncertain", "Completion commit outcome could not be verified; staged source retained.");
    }

    private async Task<VideoJobExecutionResult> HandlePermanentFailureAsync(
        VideoJobRegistryService registry,
        ResourceJob job,
        int attempt,
        string errorCode,
        string detail,
        string jobKey)
    {
        _logger.LogWarning("Video job {JobId} attempt {Attempt} failed permanently ({ErrorCode}): {Detail}", job.Id, attempt, errorCode, detail);
        var transitioned = await registry.FailVideoJobTerminalAsync(job.Id, attempt, errorCode, CancellationToken.None);
        if (!transitioned)
        {
            TryCleanupAttemptWorkspace(jobKey, attempt);
            return new VideoJobExecutionResult(
                VideoJobExecutionOutcome.OwnershipLost, job.Id, attempt, job.ResourceId, null,
                "AttemptOwnershipLost", "Attempt lost ownership before terminal fail; staged source preserved.");
        }

        TryCleanupWholeJobWorkspace(jobKey, job.Id);
        return new VideoJobExecutionResult(
            VideoJobExecutionOutcome.FailedPermanent, job.Id, attempt, job.ResourceId, null, errorCode, detail);
    }

    private async Task<VideoJobExecutionResult> HandleRetryableFailureAsync(
        VideoJobRegistryService registry,
        ResourceJob job,
        int attempt,
        int maxAttempts,
        string errorCode,
        string detail,
        string jobKey)
    {
        _logger.LogWarning("Video job {JobId} attempt {Attempt}/{MaxAttempts} failed ({ErrorCode}): {Detail}",
            job.Id, attempt, maxAttempts, errorCode, detail);

        TryCleanupAttemptWorkspace(jobKey, attempt);

        if (attempt < maxAttempts)
        {
            var requeued = await registry.RequeueVideoJobAsync(job.Id, attempt, errorCode, CancellationToken.None);
            return new VideoJobExecutionResult(
                requeued ? VideoJobExecutionOutcome.Requeued : VideoJobExecutionOutcome.OwnershipLost,
                job.Id, attempt, job.ResourceId, null,
                requeued ? errorCode : "AttemptOwnershipLost",
                requeued ? detail : "Attempt lost ownership before requeue; staged source preserved.");
        }

        var failed = await registry.FailVideoJobTerminalAsync(job.Id, attempt, errorCode, CancellationToken.None);
        if (!failed)
        {
            return new VideoJobExecutionResult(
                VideoJobExecutionOutcome.OwnershipLost, job.Id, attempt, job.ResourceId, null,
                "AttemptOwnershipLost", "Attempt lost ownership before terminal fail; staged source preserved.");
        }

        TryCleanupWholeJobWorkspace(jobKey, job.Id);
        return new VideoJobExecutionResult(
            VideoJobExecutionOutcome.FailedRetryExhausted, job.Id, attempt, job.ResourceId, null, errorCode, detail);
    }

    private async Task RunHeartbeatLoopAsync(
        Guid jobId,
        int attemptNumber,
        CancellationToken heartbeatCt,
        CancellationTokenSource jobCts)
    {
        var interval = TimeSpan.FromSeconds(Math.Clamp(_options.HeartbeatIntervalSeconds, 1, 300));
        while (!heartbeatCt.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, heartbeatCt);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                // REV-4C-01: Heartbeat uses its own isolated scope/DbContext and fenced attempt check.
                using var scope = _scopeFactory.CreateScope();
                var scopedRegistry = scope.ServiceProvider.GetRequiredService<VideoJobRegistryService>();
                var alive = await scopedRegistry.TryHeartbeatVideoJobAsync(jobId, attemptNumber, heartbeatCt);
                if (!alive)
                {
                    _logger.LogWarning("Heartbeat lost ownership for job {JobId} attempt {Attempt}; canceling local execution.", jobId, attemptNumber);
                    jobCts.Cancel();
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Transient heartbeat error for job {JobId} attempt {Attempt}.", jobId, attemptNumber);
            }
        }
    }

    private void TryCleanupAttemptWorkspace(string jobKey, int attempt)
    {
        try
        {
            _workspace.CleanupProcessingAttempt(jobKey, attempt);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to clean up attempt {Attempt} workspace for job {JobKey}.", attempt, jobKey);
        }
    }

    private void TryCleanupWholeJobWorkspace(string jobKey, Guid jobId)
    {
        try
        {
            _workspace.CleanupProcessing(jobKey);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Non-fatal: failed to clean up processing workspace for job {JobId}.", jobId);
        }
    }

    private static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexStringLower(hash);
    }

    private static async Task SafeAwaitAsync(Task task)
    {
        try
        {
            await task;
        }
        catch
        {
            // Ignore cancellation/cleanup exceptions
        }
    }
}
