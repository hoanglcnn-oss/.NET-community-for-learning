using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Services.ResourceManagement.Registry;

public sealed record StaleRecoveryItem(Guid JobId, string? WorkspacePath);

public sealed record StaleRecoverySummary(int RequeuedCount, IReadOnlyList<StaleRecoveryItem> TerminalFailedJobs);

/// <summary>
/// Owns background video job queue transitions and attempt ownership. Methods that also update Resource rows
/// keep the job/resource writes in one transaction on the shared scoped ResourceLabDbContext.
/// </summary>
public sealed class VideoJobRegistryService(ResourceLabDbContext db, TimeProvider timeProvider)
{
    public Task<bool> JobExistsAsync(Guid jobId, CancellationToken ct = default) =>
        db.ResourceJobs.AsNoTracking().AnyAsync(j => j.Id == jobId, ct);

    public Task<ResourceJob?> GetJobWithResourceAsync(Guid jobId, CancellationToken ct = default) =>
        db.ResourceJobs
            .AsNoTracking()
            .Include(j => j.Resource)
            .FirstOrDefaultAsync(j => j.Id == jobId, ct);

    public async Task<ResourceJob?> ClaimNextVideoJobAsync(
        string jobType,
        int maxJobAttempts,
        CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow();
        var rows = await db.ResourceJobs
            .FromSqlRaw(
                """
                WITH NextJob AS (
                    SELECT TOP (1) *
                    FROM [resourcelab].[ResourceJobs] WITH (UPDLOCK, READPAST, ROWLOCK)
                    WHERE [Status] = 'Queued'
                      AND [JobType] = {0}
                      AND [AttemptCount] < {1}
                    ORDER BY [CreatedAtUtc] ASC
                )
                UPDATE NextJob
                SET [Status] = 'Running',
                    [AttemptCount] = [AttemptCount] + 1,
                    [UpdatedAtUtc] = {2}
                OUTPUT INSERTED.*;
                """,
                jobType,
                maxJobAttempts,
                now)
            .AsNoTracking()
            .ToListAsync(ct);

        return rows.FirstOrDefault();
    }

    public Task<bool> VerifyAttemptOwnershipAsync(
        Guid jobId,
        int attemptNumber,
        CancellationToken ct = default) =>
        db.ResourceJobs.AsNoTracking().AnyAsync(
            j => j.Id == jobId &&
                 j.Status == ResourceJobStatus.Running &&
                 j.AttemptCount == attemptNumber,
            ct);

    public async Task<bool> TryHeartbeatVideoJobAsync(
        Guid jobId,
        int attemptNumber,
        CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow();
        var affected = await db.ResourceJobs
            .Where(j => j.Id == jobId &&
                        j.Status == ResourceJobStatus.Running &&
                        j.AttemptCount == attemptNumber)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.UpdatedAtUtc, now), ct);

        return affected == 1;
    }

    // Stale recovery updates job rows; terminal failures also mark the Pending Resource Failed in the same transaction.
    public async Task<StaleRecoverySummary> RecoverStaleVideoJobsAsync(
        string jobType,
        TimeSpan staleThreshold,
        int maxJobAttempts,
        IReadOnlyCollection<Guid> activeLocalJobIds,
        CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow();
        var cutoff = now - staleThreshold;

        var staleCandidates = await db.ResourceJobs
            .AsNoTracking()
            .Where(j => j.JobType == jobType &&
                        j.Status == ResourceJobStatus.Running &&
                        j.UpdatedAtUtc < cutoff)
            .Select(j => new { j.Id, j.ResourceId, j.AttemptCount, j.WorkspacePath })
            .ToListAsync(ct);

        var requeued = 0;
        var terminalFailed = new List<StaleRecoveryItem>();

        foreach (var item in staleCandidates)
        {
            if (activeLocalJobIds.Contains(item.Id))
            {
                continue;
            }

            if (item.AttemptCount < maxJobAttempts)
            {
                var updated = await db.ResourceJobs
                    .Where(j => j.Id == item.Id &&
                                j.Status == ResourceJobStatus.Running &&
                                j.AttemptCount == item.AttemptCount &&
                                j.UpdatedAtUtc < cutoff)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(j => j.Status, ResourceJobStatus.Queued)
                        .SetProperty(j => j.LastError, "StaleLeaseRecovered")
                        .SetProperty(j => j.UpdatedAtUtc, now), ct);

                if (updated == 1)
                {
                    requeued++;
                }
            }
            else
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var updated = await db.ResourceJobs
                    .Where(j => j.Id == item.Id &&
                                j.Status == ResourceJobStatus.Running &&
                                j.AttemptCount == item.AttemptCount)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(j => j.Status, ResourceJobStatus.Failed)
                        .SetProperty(j => j.LastError, "MaxAttemptsExceeded")
                        .SetProperty(j => j.UpdatedAtUtc, now), ct);

                if (updated == 1)
                {
                    if (item.ResourceId.HasValue)
                    {
                        await db.Resources
                            .Where(r => r.Id == item.ResourceId.Value && r.Status == ResourceStatus.Pending)
                            .ExecuteUpdateAsync(s => s
                                .SetProperty(r => r.Status, ResourceStatus.Failed)
                                .SetProperty(r => r.UpdatedAtUtc, now), ct);
                    }

                    await tx.CommitAsync(ct);
                    terminalFailed.Add(new StaleRecoveryItem(item.Id, item.WorkspacePath));
                }
                else
                {
                    await tx.RollbackAsync(ct);
                }
            }
        }

        return new StaleRecoverySummary(requeued, terminalFailed);
    }

    // Atomic completion boundary: Resource Pending -> Ready, Attachment Active, and Job Succeeded
    // must commit in one transaction on the shared scoped DbContext.
    public async Task<Guid> CompleteVideoJobReadyAsync(
        Guid jobId,
        int attemptNumber,
        int expectedRequiredCount,
        CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var jobInfo = await db.ResourceJobs
            .AsNoTracking()
            .Where(j => j.Id == jobId)
            .Select(j => new { j.ResourceId, j.ContextId, j.ContextUnit, j.FileName })
            .FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException($"ResourceJob '{jobId}' not found.");

        if (!jobInfo.ResourceId.HasValue)
        {
            throw new InvalidOperationException($"ResourceJob '{jobId}' has no ResourceId.");
        }

        var resourceId = jobInfo.ResourceId.Value;
        var resourceScope = await db.Resources
            .AsNoTracking()
            .Where(r => r.Id == resourceId)
            .Select(r => r.OwnerScope)
            .FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException($"Resource '{resourceId}' not found.");

        var allObjects = await db.ResourceObjects
            .AsNoTracking()
            .Where(o => o.ResourceId == resourceId)
            .Select(o => new { o.IsRequired, o.Status })
            .ToListAsync(ct);

        if (allObjects.Count != expectedRequiredCount ||
            allObjects.Any(o => !o.IsRequired || o.Status != ResourceObjectStatus.Verified))
        {
            throw new InvalidOperationException(
                $"Cannot complete job '{jobId}': expected {expectedRequiredCount} Verified required objects, found {allObjects.Count} ({allObjects.Count(o => o.Status == ResourceObjectStatus.Verified)} Verified).");
        }

        var now = timeProvider.GetUtcNow();

        // Fenced conditional transition on Resource (Pending -> Ready)
        var resAffected = await db.Resources
            .Where(r => r.Id == resourceId && r.Status == ResourceStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, ResourceStatus.Ready)
                .SetProperty(r => r.UpdatedAtUtc, now), ct);

        if (resAffected != 1)
        {
            await tx.RollbackAsync(ct);
            throw new InvalidOperationException($"Resource '{resourceId}' is not Pending (conditional transition failed).");
        }

        var attachment = new ResourceAttachment
        {
            Id = Guid.NewGuid(),
            ContextId = string.IsNullOrWhiteSpace(jobInfo.ContextId) ? "video-job" : jobInfo.ContextId,
            ContextUnit = string.IsNullOrWhiteSpace(jobInfo.ContextUnit) ? resourceScope : jobInfo.ContextUnit,
            ResourceId = resourceId,
            FileName = string.IsNullOrWhiteSpace(jobInfo.FileName) ? "video.mp4" : jobInfo.FileName,
            Status = ResourceAttachmentStatus.Active,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        // Fenced conditional transition on ResourceJob (Running + AttemptCount -> Succeeded)
        var jobAffected = await db.ResourceJobs
            .Where(j => j.Id == jobId &&
                        j.Status == ResourceJobStatus.Running &&
                        j.AttemptCount == attemptNumber)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, ResourceJobStatus.Succeeded)
                .SetProperty(j => j.AttachmentId, attachment.Id)
                .SetProperty(j => j.LastError, (string?)null)
                .SetProperty(j => j.UpdatedAtUtc, now), ct);

        if (jobAffected != 1)
        {
            await tx.RollbackAsync(ct);
            throw new InvalidOperationException($"Attempt ownership lost for job '{jobId}' attempt {attemptNumber}.");
        }

        db.Attachments.Add(attachment);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return attachment.Id;
    }

    public async Task<bool> RequeueVideoJobAsync(
        Guid jobId,
        int attemptNumber,
        string errorCode,
        CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow();
        var affected = await db.ResourceJobs
            .Where(j => j.Id == jobId &&
                        j.Status == ResourceJobStatus.Running &&
                        j.AttemptCount == attemptNumber)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, ResourceJobStatus.Queued)
                .SetProperty(j => j.LastError, errorCode)
                .SetProperty(j => j.UpdatedAtUtc, now), ct);

        return affected == 1;
    }

    // Job terminal transition and Pending Resource -> Failed commit atomically in one transaction.
    public async Task<bool> FailVideoJobTerminalAsync(
        Guid jobId,
        int attemptNumber,
        string errorCode,
        CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var resourceId = await db.ResourceJobs
            .AsNoTracking()
            .Where(j => j.Id == jobId)
            .Select(j => j.ResourceId)
            .FirstOrDefaultAsync(ct);

        // Fenced conditional transition on ResourceJob first; never touch Resource if ownership lost.
        var jobAffected = await db.ResourceJobs
            .Where(j => j.Id == jobId &&
                        j.Status == ResourceJobStatus.Running &&
                        j.AttemptCount == attemptNumber)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, ResourceJobStatus.Failed)
                .SetProperty(j => j.LastError, errorCode)
                .SetProperty(j => j.UpdatedAtUtc, now), ct);

        if (jobAffected != 1)
        {
            await tx.RollbackAsync(ct);
            return false;
        }

        if (resourceId.HasValue)
        {
            await db.Resources
                .Where(r => r.Id == resourceId.Value && r.Status == ResourceStatus.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, ResourceStatus.Failed)
                    .SetProperty(r => r.UpdatedAtUtc, now), ct);
        }

        await tx.CommitAsync(ct);
        return true;
    }
}