using System.Diagnostics;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Processing.AudioVideo.Video;

// BackgroundService xử lý bất đồng bộ các job video ngoài vòng đời HTTP request.
// Lưu ý: worker vẫn chạy TRONG CÙNG tiến trình Web App (chưa tách biệt CPU/RAM).
//
// PSEUDOCODE TỔNG QUAN (ExecuteAsync):
//    - Nếu !WorkerEnabled -> thoát ngay.
//    - Kiểm tra điều kiện tiên quyết CheckReadinessAsync (quyền ghi ObjectStorage, DB, FFmpeg) -> chưa sẵn sàng thì chờ 10s thử lại.
//    - Vòng lặp:
//        Định kỳ chạy SweepStaleJobsAsync dọn job treo quá hạn
//        ClaimNextVideoJobAsync -> không có job thì nghỉ WorkerPollIntervalSeconds
//        Có job -> bàn giao cho VideoJobExecutionService.ExecuteClaimedJobAsync (process -> validate -> publish -> Ready).
public sealed class VideoProcessingWorker(
    IServiceScopeFactory scopeFactory,
    ActiveVideoJobTracker tracker,
    LocalWorkspaceManager workspace,
    IOptions<VideoProcessingOptions> videoOptions,
    IOptions<ObjectStorageOptions> storageOptions,
    ILogger<VideoProcessingWorker> logger) : BackgroundService
{
    private readonly VideoProcessingOptions _videoOptions = videoOptions.Value;
    private readonly ObjectStorageOptions _storageOptions = storageOptions.Value;

    // Vòng lặp chính của worker: kiểm tra readiness -> định kỳ quét stale job -> claim job -> gọi VideoJobExecutionService.
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_videoOptions.WorkerEnabled)
        {
            logger.LogInformation("VideoProcessingWorker is disabled (VideoProcessing:WorkerEnabled=false).");
            return;
        }

        var pollDelay = TimeSpan.FromSeconds(Math.Clamp(_videoOptions.WorkerPollIntervalSeconds, 1, 60));
        var sweepInterval = TimeSpan.FromSeconds(Math.Clamp(_videoOptions.StaleSweepIntervalSeconds, 10, 600));
        var lastSweepUtc = DateTimeOffset.MinValue;
        var readyVerified = false;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!readyVerified)
                {
                    var (isReady, reason) = await CheckReadinessAsync(stoppingToken);
                    if (!isReady)
                    {
                        logger.LogWarning("VideoProcessingWorker readiness preflight not satisfied: {Reason}", reason);
                        await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
                        continue;
                    }

                    readyVerified = true;
                    logger.LogInformation("VideoProcessingWorker readiness preflight passed; starting job loop.");
                }

                var now = DateTimeOffset.UtcNow;
                if (now - lastSweepUtc >= sweepInterval)
                {
                    await SweepStaleJobsAsync(stoppingToken);
                    lastSweepUtc = now;
                }

                using var scope = scopeFactory.CreateScope();
                var registry = scope.ServiceProvider.GetRequiredService<VideoJobRegistryService>();
                var claimed = await registry.ClaimNextVideoJobAsync(
                    VideoUploadPipelineService.VideoJobType,
                    Math.Max(1, _videoOptions.MaxJobAttempts),
                    stoppingToken);

                if (claimed is null)
                {
                    await Task.Delay(pollDelay, stoppingToken);
                    continue;
                }

                var executor = scope.ServiceProvider.GetRequiredService<VideoJobExecutionService>();
                await executor.ExecuteClaimedJobAsync(claimed, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unhandled error in VideoProcessingWorker loop.");
                await Task.Delay(pollDelay, stoppingToken);
            }
        }
    }

    // Kiểm tra điều kiện tiên quyết trước khi nhận job (cấu hình ghi ObjectStorage, kết nối DB, công cụ xử lý).
    internal async Task<(bool IsReady, string? Reason)> CheckReadinessAsync(CancellationToken ct)
    {
        if (!_storageOptions.WriteEnabled ||
            string.IsNullOrWhiteSpace(_storageOptions.AccessKey) ||
            string.IsNullOrWhiteSpace(_storageOptions.SecretKey))
        {
            return (false, "ObjectStorage WriteEnabled must be true and credentials configured.");
        }

        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ResourceLabDbContext>();
            var pending = await db.Database.GetPendingMigrationsAsync(ct);
            if (pending.Any())
            {
                return (false, $"Pending ResourceLabDbContext migrations: {string.Join(", ", pending)}");
            }
        }
        catch (Exception ex)
        {
            return (false, $"SQL readiness check failed: {ex.Message}");
        }

        if (!await CanRunToolAsync(_videoOptions.FfprobeExecutablePath, "-version", ct))
        {
            return (false, $"ffprobe executable '{_videoOptions.FfprobeExecutablePath}' failed readiness check.");
        }

        if (!await CanRunToolAsync(_videoOptions.FfmpegExecutablePath, "-version", ct))
        {
            return (false, $"ffmpeg executable '{_videoOptions.FfmpegExecutablePath}' failed readiness check.");
        }

        return (true, null);
    }

    private async Task SweepStaleJobsAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<VideoJobRegistryService>();
        var summary = await registry.RecoverStaleVideoJobsAsync(
            VideoUploadPipelineService.VideoJobType,
            TimeSpan.FromSeconds(Math.Max(30, _videoOptions.StaleLeaseSeconds)),
            Math.Max(1, _videoOptions.MaxJobAttempts),
            tracker.GetActiveJobIds(),
            ct);

        foreach (var failed in summary.TerminalFailedJobs)
        {
            try
            {
                workspace.CleanupProcessing(failed.JobId.ToString("N"));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to clean up workspace for stale terminal job {JobId}.", failed.JobId);
            }
        }

        if (summary.RequeuedCount > 0 || summary.TerminalFailedJobs.Count > 0)
        {
            logger.LogInformation(
                "Stale video job sweep: requeued={Requeued}, terminalFailed={TerminalFailed}.",
                summary.RequeuedCount,
                summary.TerminalFailedJobs.Count);
        }
    }

    private static async Task<bool> CanRunToolAsync(string executable, string args, CancellationToken ct)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = executable,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });

            if (proc is null)
            {
                return false;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            await proc.WaitForExitAsync(cts.Token);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
