using System.Data;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Processing;
using CrmCommunity.Web.Services.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Services.Registry;

public sealed record ReserveResourceRequest(
    string OwnerModule,
    string OwnerScope,
    ResourceObjectType ResourceType,
    string SourceHash,
    long SourceSizeBytes,
    string ProfileId,
    string ProfileVersion,
    string ContextId,
    string ContextUnit,
    string FileName);

public enum ReservationOutcome
{
    ReservedNew,
    ReusedReady,
    RestoredFromPendingDeletion,
    AlreadyPending
}

public sealed record ReserveResourceResult(
    ReservationOutcome Outcome,
    Guid ResourceId,
    Guid? AttachmentId,
    ResourceStatus ResourceStatus);

public sealed record ReserveAsyncJobResult(
    ReservationOutcome Outcome,
    Guid ResourceId,
    Guid? AttachmentId,
    Guid? JobId,
    ResourceStatus ResourceStatus);

public sealed record StaleRecoveryItem(Guid JobId, string? WorkspacePath);

public sealed record StaleRecoverySummary(int RequeuedCount, IReadOnlyList<StaleRecoveryItem> TerminalFailedJobs);

public sealed record ExpectedResourceObject(
    string ObjectKey,
    string Role,
    string ContentType,
    bool IsRequired = true,
    ImageRoleFlags? ImageRoles = null,
    int? Width = null,
    int? Height = null);

public sealed class ResourceRegistryService(ResourceLabDbContext db, TimeProvider timeProvider)
{
    private static readonly ResourceStatus[] ActiveIdentityStatuses =
    [
        ResourceStatus.Pending,
        ResourceStatus.Ready,
        ResourceStatus.PendingDeletion
    ];

    internal async Task<Resource?> LockResourceByIdAsync(Guid resourceId, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("LockResourceByIdAsync must be called within an active database transaction.");
        }

        // REV-5A-01: Detach any pre-tracked Resource so EF identity resolution materializes live DB state.
        foreach (var entry in db.ChangeTracker.Entries<Resource>().Where(e => e.Entity.Id == resourceId).ToList())
        {
            entry.State = EntityState.Detached;
        }

        return await db.Resources
            .FromSqlRaw(
                "SELECT * FROM [resourcelab].[Resources] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {0}",
                resourceId)
            .FirstOrDefaultAsync(ct);
    }

    internal async Task<Resource?> LockActiveResourceByIdentityAsync(
        ReserveResourceRequest request,
        string normalizedHash,
        CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("LockActiveResourceByIdentityAsync must be called within an active database transaction.");
        }

        // REV-5A-01: Detach any pre-tracked Resource matching this identity so live locked DB state is observed.
        foreach (var entry in db.ChangeTracker.Entries<Resource>()
            .Where(e => e.Entity.OwnerModule == request.OwnerModule &&
                        e.Entity.OwnerScope == request.OwnerScope &&
                        e.Entity.SourceHash == normalizedHash &&
                        e.Entity.ProfileId == request.ProfileId &&
                        e.Entity.ProfileVersion == request.ProfileVersion)
            .ToList())
        {
            entry.State = EntityState.Detached;
        }

        return await db.Resources
            .FromSqlRaw(
                """
                SELECT TOP (1) *
                FROM [resourcelab].[Resources] WITH (UPDLOCK, ROWLOCK)
                WHERE [OwnerModule] = {0}
                  AND [OwnerScope] = {1}
                  AND [SourceHash] = {2}
                  AND [ProfileId] = {3}
                  AND [ProfileVersion] = {4}
                  AND [Status] IN ('Pending', 'Ready', 'PendingDeletion')
                """,
                request.OwnerModule,
                request.OwnerScope,
                normalizedHash,
                request.ProfileId,
                request.ProfileVersion)
            .FirstOrDefaultAsync(ct);
    }

    public async Task<ReserveResourceResult> ReserveOrReuseAsync(
        ReserveResourceRequest request,
        CancellationToken ct = default)
    {
        ValidateRequest(request);

        var normalizedHash = request.SourceHash.Trim().ToLowerInvariant();

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var existing = await LockActiveResourceByIdentityAsync(request, normalizedHash, ct);
            if (existing is not null)
            {
                if (!ActiveIdentityStatuses.Contains(existing.Status))
                {
                    await tx.RollbackAsync(ct);
                    db.ChangeTracker.Clear();
                    continue;
                }

                var handled = await HandleExistingActiveResourceAsync(existing, request, ct);
                await tx.CommitAsync(ct);
                return handled;
            }

            var now = timeProvider.GetUtcNow();
            var newResource = new Resource
            {
                Id = Guid.NewGuid(),
                OwnerModule = request.OwnerModule,
                OwnerScope = request.OwnerScope,
                ResourceType = request.ResourceType,
                SourceHash = normalizedHash,
                SourceSizeBytes = request.SourceSizeBytes,
                ProfileId = request.ProfileId,
                ProfileVersion = request.ProfileVersion,
                Status = ResourceStatus.Pending,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };

            db.Resources.Add(newResource);

            try
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return new ReserveResourceResult(
                    ReservationOutcome.ReservedNew,
                    newResource.Id,
                    null,
                    ResourceStatus.Pending);
            }
            catch (DbUpdateException ex) when (IsSqlUniqueViolation(ex))
            {
                await tx.RollbackAsync(ct);
                db.ChangeTracker.Clear();

                // Unique-conflict recovery: re-acquire row lock in a fresh short transaction.
                await using var recoveryTx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                var winner = await LockActiveResourceByIdentityAsync(request, normalizedHash, ct);
                if (winner is not null && ActiveIdentityStatuses.Contains(winner.Status))
                {
                    var handled = await HandleExistingActiveResourceAsync(winner, request, ct);
                    await recoveryTx.CommitAsync(ct);
                    return handled;
                }

                await recoveryTx.RollbackAsync(ct);
                db.ChangeTracker.Clear();
            }
        }

        throw new InvalidOperationException("Unable to reserve or reuse resource after concurrent state transition.");
    }

    // 4C Contract (Review Condition #2): When completing a video job in 4C, transitioning Resource to Ready,
    // creating the Active ResourceAttachment from job durable context, and updating ResourceJob to Succeeded
    // with AttachmentId MUST commit atomically inside a single SQL transaction.
    public async Task<ReserveAsyncJobResult> ReserveVideoOrReuseAsync(
        ReserveResourceRequest request,
        Guid candidateJobId,
        string jobType,
        string relativeWorkspacePath,
        string? createdByUserId,
        CancellationToken ct = default)
    {
        ValidateRequest(request);
        if (candidateJobId == Guid.Empty)
        {
            throw new ArgumentException("candidateJobId must not be empty.", nameof(candidateJobId));
        }

        if (string.IsNullOrWhiteSpace(jobType))
        {
            throw new ArgumentException("jobType is required.", nameof(jobType));
        }

        if (string.IsNullOrWhiteSpace(relativeWorkspacePath))
        {
            throw new ArgumentException("relativeWorkspacePath is required.", nameof(relativeWorkspacePath));
        }

        var normalizedHash = request.SourceHash.Trim().ToLowerInvariant();

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var existing = await LockActiveResourceByIdentityAsync(request, normalizedHash, ct);
            if (existing is not null)
            {
                if (!ActiveIdentityStatuses.Contains(existing.Status))
                {
                    await tx.RollbackAsync(ct);
                    db.ChangeTracker.Clear();
                    continue;
                }

                var handled = await HandleExistingActiveAsyncJobResourceAsync(existing, request, ct);
                if (handled is not null)
                {
                    await tx.CommitAsync(ct);
                    return handled;
                }

                // Existing Pending resource transitioned to Failed/Deleting between reads; retry reservation.
                await tx.RollbackAsync(ct);
                db.ChangeTracker.Clear();
                continue;
            }

            var now = timeProvider.GetUtcNow();
            var newResource = new Resource
            {
                Id = Guid.NewGuid(),
                OwnerModule = request.OwnerModule,
                OwnerScope = request.OwnerScope,
                ResourceType = request.ResourceType,
                SourceHash = normalizedHash,
                SourceSizeBytes = request.SourceSizeBytes,
                ProfileId = request.ProfileId,
                ProfileVersion = request.ProfileVersion,
                Status = ResourceStatus.Pending,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };

            var newJob = new ResourceJob
            {
                Id = candidateJobId,
                ResourceId = newResource.Id,
                JobType = jobType.Trim(),
                Status = ResourceJobStatus.Queued,
                WorkspacePath = relativeWorkspacePath.Trim(),
                AttemptCount = 0,
                ContextId = request.ContextId,
                ContextUnit = request.ContextUnit,
                FileName = request.FileName,
                CreatedByUserId = string.IsNullOrWhiteSpace(createdByUserId) ? null : createdByUserId.Trim(),
                AttachmentId = null,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };

            db.Resources.Add(newResource);
            db.ResourceJobs.Add(newJob);

            try
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return new ReserveAsyncJobResult(
                    ReservationOutcome.ReservedNew,
                    newResource.Id,
                    AttachmentId: null,
                    JobId: newJob.Id,
                    ResourceStatus.Pending);
            }
            catch (DbUpdateException ex) when (IsSqlUniqueViolation(ex))
            {
                await tx.RollbackAsync(ct);
                db.ChangeTracker.Clear();

                await using var recoveryTx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                var winner = await LockActiveResourceByIdentityAsync(request, normalizedHash, ct);
                if (winner is not null && ActiveIdentityStatuses.Contains(winner.Status))
                {
                    var handled = await HandleExistingActiveAsyncJobResourceAsync(winner, request, ct);
                    if (handled is not null)
                    {
                        await recoveryTx.CommitAsync(ct);
                        return handled;
                    }
                }

                await recoveryTx.RollbackAsync(ct);
                db.ChangeTracker.Clear();
            }
        }

        throw new InvalidOperationException("Unable to reserve or reuse video resource after concurrent state transition.");
    }

    public Task<bool> JobExistsAsync(Guid jobId, CancellationToken ct = default) =>
        db.ResourceJobs.AsNoTracking().AnyAsync(j => j.Id == jobId, ct);

    public Task<ResourceJob?> GetJobWithResourceAsync(Guid jobId, CancellationToken ct = default) =>
        db.ResourceJobs
            .AsNoTracking()
            .Include(j => j.Resource)
            .FirstOrDefaultAsync(j => j.Id == jobId, ct);

    public Task<Resource?> GetResourceByIdAsync(Guid resourceId, CancellationToken ct = default) =>
        db.Resources.AsNoTracking().FirstOrDefaultAsync(r => r.Id == resourceId, ct);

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

    public async Task<(bool IsConsistent, string? MismatchDetail)> PrepareVideoExpectedObjectsAsync(
        Guid resourceId,
        IReadOnlyList<ExpectedResourceObject> expectedObjects,
        CancellationToken ct = default)
    {
        var existing = await db.ResourceObjects
            .Where(o => o.ResourceId == resourceId)
            .ToListAsync(ct);

        var expectedByKey = expectedObjects.ToDictionary(x => x.ObjectKey, StringComparer.Ordinal);
        var unexpectedKeys = existing
            .Where(e => !expectedByKey.ContainsKey(e.ObjectKey))
            .Select(e => e.ObjectKey)
            .ToList();

        if (unexpectedKeys.Count > 0)
        {
            return (false, $"InventoryKeySetMismatch: existing inventory contains {unexpectedKeys.Count} key(s) absent from current attempt (e.g. '{unexpectedKeys[0]}').");
        }

        var existingByKey = existing.ToDictionary(x => x.ObjectKey, StringComparer.Ordinal);
        var now = timeProvider.GetUtcNow();

        foreach (var item in expectedObjects)
        {
            if (existingByKey.TryGetValue(item.ObjectKey, out var row))
            {
                // REV-4C-02: Never inherit Verified status from a failed/previous attempt.
                row.Role = item.Role;
                row.ContentType = item.ContentType;
                row.IsRequired = item.IsRequired;
                row.Width = item.Width;
                row.Height = item.Height;
                row.SizeBytes = 0;
                row.OutputHash = null;
                row.Status = ResourceObjectStatus.Expected;
            }
            else
            {
                db.ResourceObjects.Add(new ResourceObject
                {
                    Id = Guid.NewGuid(),
                    ResourceId = resourceId,
                    ObjectKey = item.ObjectKey,
                    Role = item.Role,
                    ContentType = item.ContentType,
                    IsRequired = item.IsRequired,
                    ImageRoles = item.ImageRoles,
                    Width = item.Width,
                    Height = item.Height,
                    Status = ResourceObjectStatus.Expected,
                    CreatedAtUtc = now
                });
            }
        }

        await db.SaveChangesAsync(ct);
        return (true, null);
    }

    public async Task BatchUpdateObjectStatusesAsync(
        Guid resourceId,
        IReadOnlyList<(string ObjectKey, long SizeBytes, string OutputHash, ResourceObjectStatus Status)> updates,
        CancellationToken ct = default)
    {
        if (updates.Count == 0)
        {
            return;
        }

        var updateMap = updates.ToDictionary(u => u.ObjectKey, StringComparer.Ordinal);
        var rows = await db.ResourceObjects
            .Where(o => o.ResourceId == resourceId && updateMap.Keys.Contains(o.ObjectKey))
            .ToListAsync(ct);

        foreach (var row in rows)
        {
            if (updateMap.TryGetValue(row.ObjectKey, out var u))
            {
                row.SizeBytes = u.SizeBytes;
                row.OutputHash = u.OutputHash;
                row.Status = u.Status;
            }
        }

        await db.SaveChangesAsync(ct);
    }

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

    public async Task RecordExpectedObjectsAsync(
        Guid resourceId,
        IEnumerable<ExpectedResourceObject> expectedObjects,
        CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow();
        foreach (var item in expectedObjects)
        {
            db.ResourceObjects.Add(new ResourceObject
            {
                Id = Guid.NewGuid(),
                ResourceId = resourceId,
                ObjectKey = item.ObjectKey,
                Role = item.Role,
                ContentType = item.ContentType,
                IsRequired = item.IsRequired,
                ImageRoles = item.ImageRoles,
                Width = item.Width,
                Height = item.Height,
                Status = ResourceObjectStatus.Expected,
                CreatedAtUtc = now
            });
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task MarkObjectStoredAsync(
        Guid resourceId,
        string objectKey,
        long sizeBytes,
        string outputHash,
        CancellationToken ct = default)
    {
        var obj = await db.ResourceObjects
            .FirstOrDefaultAsync(o => o.ResourceId == resourceId && o.ObjectKey == objectKey, ct)
            ?? throw new InvalidOperationException(
                $"ResourceObject '{objectKey}' for Resource '{resourceId}' not found.");

        obj.SizeBytes = sizeBytes;
        obj.OutputHash = outputHash;
        obj.Status = ResourceObjectStatus.Stored;
        await db.SaveChangesAsync(ct);
    }

    public async Task MarkObjectVerifiedAsync(
        Guid resourceId,
        string objectKey,
        CancellationToken ct = default)
    {
        var obj = await db.ResourceObjects
            .FirstOrDefaultAsync(o => o.ResourceId == resourceId && o.ObjectKey == objectKey, ct)
            ?? throw new InvalidOperationException(
                $"ResourceObject '{objectKey}' for Resource '{resourceId}' not found.");

        obj.Status = ResourceObjectStatus.Verified;
        await db.SaveChangesAsync(ct);
    }

    public async Task MarkAudioObjectVerifiedAsync(
        Guid resourceId,
        string objectKey,
        double durationSeconds,
        AudioObjectMetadata metadata,
        CancellationToken ct = default)
    {
        if (!double.IsFinite(durationSeconds) || durationSeconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(durationSeconds), "DurationSeconds must be finite and positive.");
        }

        if (!AudioObjectMetadata.TryValidate(metadata, out var validationError))
        {
            throw new ArgumentException(validationError, nameof(metadata));
        }

        var json = AudioObjectMetadata.Serialize(metadata);

        var obj = await db.ResourceObjects
            .FirstOrDefaultAsync(o => o.ResourceId == resourceId && o.ObjectKey == objectKey, ct)
            ?? throw new InvalidOperationException(
                $"ResourceObject '{objectKey}' for Resource '{resourceId}' not found.");

        obj.DurationSeconds = durationSeconds;
        obj.AudioMetadataJson = json;
        obj.Status = ResourceObjectStatus.Verified;
        await db.SaveChangesAsync(ct);
    }

    public async Task<Guid> MarkReadyAsync(
        Guid resourceId,
        string contextId,
        string contextUnit,
        string fileName,
        int expectedRequiredCount = 1,
        CancellationToken ct = default)
    {
        if (expectedRequiredCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedRequiredCount), "expectedRequiredCount must be at least 1.");
        }

        var ownsTransaction = db.Database.CurrentTransaction is null;
        await using var tx = ownsTransaction
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)
            : null;

        var resource = await LockResourceByIdAsync(resourceId, ct)
            ?? throw new InvalidOperationException($"Resource '{resourceId}' not found.");

        if (resource.Status != ResourceStatus.Pending)
        {
            throw new InvalidOperationException(
                $"Cannot mark Resource '{resourceId}' Ready from status '{resource.Status}'.");
        }

        var requiredObjects = await db.ResourceObjects
            .Where(o => o.ResourceId == resourceId && o.IsRequired)
            .Select(o => new
            {
                o.ObjectKey,
                o.Status,
                o.ImageRoles,
                o.Width,
                o.Height,
                o.DurationSeconds,
                o.AudioMetadataJson
            })
            .ToListAsync(ct);

        if (requiredObjects.Count != expectedRequiredCount ||
            requiredObjects.Any(s => s.Status != ResourceObjectStatus.Verified))
        {
            throw new InvalidOperationException(
                $"Cannot mark Resource '{resourceId}' Ready: expected {expectedRequiredCount} Verified required object(s), found {requiredObjects.Count} required ({requiredObjects.Count(s => s.Status == ResourceObjectStatus.Verified)} Verified).");
        }

        if (resource.ResourceType == ResourceObjectType.Audios)
        {
            foreach (var obj in requiredObjects)
            {
                if (!obj.DurationSeconds.HasValue ||
                    !double.IsFinite(obj.DurationSeconds.Value) ||
                    obj.DurationSeconds.Value <= 0)
                {
                    throw new InvalidOperationException(
                        $"Cannot mark audio Resource '{resourceId}' Ready: object '{obj.ObjectKey}' is missing a valid DurationSeconds.");
                }

                if (!AudioObjectMetadata.TryParse(obj.AudioMetadataJson, out _, out var audioError))
                {
                    throw new InvalidOperationException(
                        $"Cannot mark audio Resource '{resourceId}' Ready: object '{obj.ObjectKey}' has invalid AudioMetadataJson ({audioError}).");
                }
            }
        }

        if (resource.ResourceType == ResourceObjectType.Images)
        {
            var requiresExplicitCoverage =
                string.Equals(resource.ProfileId, ImageProcessingOptions.AdaptiveProfileId, StringComparison.Ordinal) ||
                requiredObjects.Any(o => o.ImageRoles.HasValue);

            if (requiresExplicitCoverage)
            {
                var covered = ImageRoleFlags.None;
                foreach (var obj in requiredObjects)
                {
                    if (!ImageRoleFlagsExtensions.IsValidNonEmpty(obj.ImageRoles))
                    {
                        throw new InvalidOperationException(
                            $"Cannot mark Resource '{resourceId}' Ready: object '{obj.ObjectKey}' has invalid ImageRoles '{obj.ImageRoles}'.");
                    }

                    if (!obj.Width.HasValue || obj.Width.Value <= 0 || !obj.Height.HasValue || obj.Height.Value <= 0)
                    {
                        throw new InvalidOperationException(
                            $"Cannot mark Resource '{resourceId}' Ready: object '{obj.ObjectKey}' must have positive Width/Height.");
                    }

                    var flags = obj.ImageRoles!.Value;
                    if ((covered & flags) != 0)
                    {
                        throw new InvalidOperationException(
                            $"Cannot mark Resource '{resourceId}' Ready: duplicate/overlapping ImageRoles '{flags}' on '{obj.ObjectKey}'.");
                    }

                    covered |= flags;
                }

                if (covered != ImageRoleFlagsExtensions.All)
                {
                    throw new InvalidOperationException(
                        $"Cannot mark Resource '{resourceId}' Ready: incomplete ImageRoles coverage '{covered}' (expected '{ImageRoleFlagsExtensions.All}').");
                }
            }
        }

        var now = timeProvider.GetUtcNow();
        resource.Status = ResourceStatus.Ready;
        resource.UpdatedAtUtc = now;

        var attachment = new ResourceAttachment
        {
            Id = Guid.NewGuid(),
            ContextId = contextId,
            ContextUnit = contextUnit,
            ResourceId = resource.Id,
            FileName = fileName,
            Status = ResourceAttachmentStatus.Active,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        db.Attachments.Add(attachment);
        try
        {
            await db.SaveChangesAsync(ct);
            if (ownsTransaction)
            {
                await tx!.CommitAsync(ct);
            }
        }
        catch
        {
            // A failed SaveChanges/commit can leave Ready + Added attachment tracked even though
            // the transaction rolled back. Detach the attachment and refresh the resource from
            // the database so later compensation/retry cannot replay those failed changes.
            db.Entry(attachment).State = EntityState.Detached;
            if (ownsTransaction && tx is not null)
            {
                try { await tx.RollbackAsync(CancellationToken.None); }
                catch { /* Commit may have succeeded despite a transport-level exception. */ }
            }
            try { await db.Entry(resource).ReloadAsync(CancellationToken.None); }
            catch { db.Entry(resource).State = EntityState.Detached; }
            throw;
        }

        return attachment.Id;
    }

    public async Task MarkFailedAsync(Guid resourceId, CancellationToken ct = default)
    {
        var resource = await db.Resources.FirstOrDefaultAsync(r => r.Id == resourceId, ct)
            ?? throw new InvalidOperationException($"Resource '{resourceId}' not found.");

        resource.Status = ResourceStatus.Failed;
        resource.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> MarkFailedIfStillPendingAsync(Guid resourceId, CancellationToken ct = default)
    {
        // ExecuteUpdate reads and predicates against authoritative database state, bypassing
        // any stale Ready entity/Added attachment left tracked after a failed transaction.
        var now = timeProvider.GetUtcNow();
        var changed = await db.Resources
            .Where(r => r.Id == resourceId && r.Status == ResourceStatus.Pending)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(r => r.Status, ResourceStatus.Failed)
                .SetProperty(r => r.UpdatedAtUtc, now), ct);

        // ExecuteUpdate does not synchronize tracked entities. Detach any stale instance so a
        // later SaveChanges in the same scope cannot overwrite the authoritative transition.
        var tracked = db.ChangeTracker.Entries<Resource>()
            .FirstOrDefault(entry => entry.Entity.Id == resourceId);
        if (tracked is not null)
        {
            tracked.State = EntityState.Detached;
        }

        return changed == 1;
    }

    private async Task<Resource?> FindActiveResourceAsync(
        ReserveResourceRequest request,
        string normalizedHash,
        CancellationToken ct)
    {
        return await db.Resources.FirstOrDefaultAsync(r =>
            r.OwnerModule == request.OwnerModule &&
            r.OwnerScope == request.OwnerScope &&
            r.SourceHash == normalizedHash &&
            r.ProfileId == request.ProfileId &&
            r.ProfileVersion == request.ProfileVersion &&
            ActiveIdentityStatuses.Contains(r.Status), ct);
    }

    private async Task<ReserveResourceResult> HandleExistingActiveResourceAsync(
        Resource existing,
        ReserveResourceRequest request,
        CancellationToken ct)
    {
        if (existing.Status == ResourceStatus.Pending)
        {
            return new ReserveResourceResult(
                ReservationOutcome.AlreadyPending,
                existing.Id,
                null,
                ResourceStatus.Pending);
        }

        var now = timeProvider.GetUtcNow();
        var outcome = ReservationOutcome.ReusedReady;

        if (existing.Status == ResourceStatus.PendingDeletion)
        {
            existing.Status = ResourceStatus.Ready;
            existing.PendingDeletionSinceUtc = null;
            existing.UpdatedAtUtc = now;
            outcome = ReservationOutcome.RestoredFromPendingDeletion;
        }

        var attachment = new ResourceAttachment
        {
            Id = Guid.NewGuid(),
            ContextId = request.ContextId,
            ContextUnit = request.ContextUnit,
            ResourceId = existing.Id,
            FileName = request.FileName,
            Status = ResourceAttachmentStatus.Active,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        db.Attachments.Add(attachment);
        await db.SaveChangesAsync(ct);

        return new ReserveResourceResult(outcome, existing.Id, attachment.Id, ResourceStatus.Ready);
    }

    // 4C Carry-over: Handle race where duplicate reservation reads Resource.Status == Pending right as the
    // background worker commits Job -> Succeeded & Resource -> Ready (or Failed), so AlreadyPending is never
    // returned with JobId == null (re-read Resource / attach if Ready, or return null so caller retries reservation).
    private async Task<ReserveAsyncJobResult?> HandleExistingActiveAsyncJobResourceAsync(
        Resource existing,
        ReserveResourceRequest request,
        CancellationToken ct)
    {
        if (existing.Status == ResourceStatus.Pending)
        {
            var activeJobId = await db.ResourceJobs
                .AsNoTracking()
                .Where(j => j.ResourceId == existing.Id &&
                            (j.Status == ResourceJobStatus.Queued || j.Status == ResourceJobStatus.Running))
                .OrderByDescending(j => j.CreatedAtUtc)
                .Select(j => (Guid?)j.Id)
                .FirstOrDefaultAsync(ct);

            if (activeJobId.HasValue)
            {
                return new ReserveAsyncJobResult(
                    ReservationOutcome.AlreadyPending,
                    existing.Id,
                    AttachmentId: null,
                    JobId: activeJobId,
                    ResourceStatus.Pending);
            }

            // Worker completed or failed between reads -> reload fresh Resource state.
            // Never return a terminal historical job (Succeeded/Failed) as an active AlreadyPending job.
            await db.Entry(existing).ReloadAsync(ct);
            if (existing.Status == ResourceStatus.Pending)
            {
                var recheckedActiveJobId = await db.ResourceJobs
                    .AsNoTracking()
                    .Where(j => j.ResourceId == existing.Id &&
                                (j.Status == ResourceJobStatus.Queued || j.Status == ResourceJobStatus.Running))
                    .OrderByDescending(j => j.CreatedAtUtc)
                    .Select(j => (Guid?)j.Id)
                    .FirstOrDefaultAsync(ct);

                if (recheckedActiveJobId.HasValue)
                {
                    return new ReserveAsyncJobResult(
                        ReservationOutcome.AlreadyPending,
                        existing.Id,
                        AttachmentId: null,
                        JobId: recheckedActiveJobId,
                        ResourceStatus.Pending);
                }

                throw new InvalidOperationException(
                    $"Resource '{existing.Id}' is Pending with no active Queued/Running job.");
            }

            if (existing.Status is ResourceStatus.Failed or ResourceStatus.Deleted or ResourceStatus.Deleting or ResourceStatus.Unavailable)
            {
                return null;
            }
        }

        var reused = await HandleExistingActiveResourceAsync(existing, request, ct);
        return new ReserveAsyncJobResult(
            reused.Outcome,
            reused.ResourceId,
            reused.AttachmentId,
            JobId: null,
            reused.ResourceStatus);
    }

    private static void ValidateRequest(ReserveResourceRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.OwnerModule))
            throw new ArgumentException("OwnerModule is required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.OwnerScope))
            throw new ArgumentException("OwnerScope is required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.SourceHash) || request.SourceHash.Trim().Length != 64)
            throw new ArgumentException("SourceHash must be a 64-character SHA-256 hex string.", nameof(request));
        if (request.SourceSizeBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(request), "SourceSizeBytes must be positive.");
        if (string.IsNullOrWhiteSpace(request.ProfileId) || string.IsNullOrWhiteSpace(request.ProfileVersion))
            throw new ArgumentException("ProfileId and ProfileVersion are required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.ContextId) || string.IsNullOrWhiteSpace(request.ContextUnit))
            throw new ArgumentException("ContextId and ContextUnit are required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.FileName))
            throw new ArgumentException("FileName is required.", nameof(request));
    }

    private static bool IsSqlUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is SqlException sqlEx && (sqlEx.Number == 2601 || sqlEx.Number == 2627);
}
