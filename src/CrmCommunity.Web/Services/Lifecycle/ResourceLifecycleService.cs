using System.Data;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Registry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Lifecycle;

public enum AttachmentMutationOutcome
{
    NotFound,
    SoftDeleted,
    AlreadySoftDeleted,
    Restored,
    AlreadyActive,
    Released,
    AlreadyReleased,
    ExpiredAndReleased,
    CannotRestoreReleased,
    EarlyReleaseForbidden,
    ResourceLockedForDeletion,
    ResourceNotRestorable,
    ResourceUnavailable
}

public sealed record AttachmentMutationResult(
    AttachmentMutationOutcome Outcome,
    Guid AttachmentId,
    Guid? ResourceId,
    ResourceAttachmentStatus? AttachmentStatus,
    ResourceStatus? ResourceStatus,
    DateTimeOffset? RetainUntilUtc = null,
    string? Detail = null);

public sealed record ResourceHoldResult(
    bool Found,
    bool Updated,
    Guid ResourceId,
    ResourceStatus? ResourceStatus,
    bool IsOnHold,
    DateTimeOffset? HoldUntilUtc,
    string? Detail = null);

public enum GcBlockReason
{
    None,
    NotFound,
    StatusNotEligible,
    HasActiveReferences,
    HasRetainedReferences,
    OnHold,
    HasConflictingJob,
    FailedGracePeriodNotElapsed
}

public sealed record GcEligibilityResult(
    bool IsEligible,
    GcBlockReason BlockReason,
    ResourceStatus? ResourceStatus,
    int ActiveAttachmentCount,
    int RetainedSoftDeletedCount,
    int ActiveJobCount,
    bool HasActiveHold,
    DateTimeOffset? EligibleAfterUtc = null);

public sealed record RetentionExpirySummary(
    int ResourcesScanned,
    int AttachmentsReleased,
    int ResourcesMovedToPendingDeletion);

public sealed class ResourceLifecycleService(
    ResourceLabDbContext db,
    ResourceRegistryService registry,
    IOptions<LifecycleOptions> options,
    TimeProvider timeProvider)
{
    private readonly LifecycleOptions _options = options.Value;

    public async Task<AttachmentMutationResult> SoftDeleteAttachmentAsync(
        Guid attachmentId,
        CancellationToken ct = default)
    {
        var resourceId = await FindResourceIdForAttachmentAsync(attachmentId, ct);
        if (!resourceId.HasValue)
        {
            return new AttachmentMutationResult(
                AttachmentMutationOutcome.NotFound,
                attachmentId,
                null,
                null,
                null,
                Detail: "Attachment not found.");
        }

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var resource = await registry.LockResourceByIdAsync(resourceId.Value, ct);
        if (resource is null)
        {
            await tx.RollbackAsync(ct);
            return new AttachmentMutationResult(AttachmentMutationOutcome.NotFound, attachmentId, null, null, null);
        }

        var now = timeProvider.GetUtcNow();
        var attachments = await LoadFreshAttachmentsLockedAsync(resource.Id, ct);
        var (expiredCount, _) = MaterializeExpiredSoftDeleted(resource, attachments, now);

        var target = attachments.FirstOrDefault(a => a.Id == attachmentId);
        if (target is null)
        {
            await CommitIfDirtyAsync(expiredCount > 0, tx, ct);
            return new AttachmentMutationResult(AttachmentMutationOutcome.NotFound, attachmentId, resource.Id, null, resource.Status);
        }

        if (resource.Status is ResourceStatus.Deleting or ResourceStatus.Deleted)
        {
            await CommitIfDirtyAsync(expiredCount > 0, tx, ct);
            return new AttachmentMutationResult(
                AttachmentMutationOutcome.ResourceLockedForDeletion,
                attachmentId,
                resource.Id,
                target.Status,
                resource.Status,
                target.RetainUntilUtc,
                $"Resource is '{resource.Status}' and cannot accept attachment mutations.");
        }

        if (resource.Status == ResourceStatus.Unavailable)
        {
            await CommitIfDirtyAsync(expiredCount > 0, tx, ct);
            return new AttachmentMutationResult(
                AttachmentMutationOutcome.ResourceUnavailable,
                attachmentId,
                resource.Id,
                target.Status,
                resource.Status,
                target.RetainUntilUtc,
                "Resource is Unavailable.");
        }

        if (target.Status == ResourceAttachmentStatus.Released)
        {
            await CommitIfDirtyAsync(expiredCount > 0, tx, ct);
            return new AttachmentMutationResult(
                AttachmentMutationOutcome.AlreadyReleased,
                attachmentId,
                resource.Id,
                target.Status,
                resource.Status,
                Detail: "Attachment is already Released.");
        }

        if (target.Status == ResourceAttachmentStatus.SoftDeleted)
        {
            await CommitIfDirtyAsync(expiredCount > 0, tx, ct);
            return new AttachmentMutationResult(
                AttachmentMutationOutcome.AlreadySoftDeleted,
                attachmentId,
                resource.Id,
                target.Status,
                resource.Status,
                target.RetainUntilUtc,
                "Attachment is already SoftDeleted.");
        }

        AttachmentMutationOutcome outcome;
        if (_options.RecoveryPeriod == TimeSpan.Zero)
        {
            target.Status = ResourceAttachmentStatus.Released;
            target.SoftDeletedAtUtc = now;
            target.RetainUntilUtc = null;
            target.ReleasedAtUtc = now;
            target.UpdatedAtUtc = now;
            outcome = AttachmentMutationOutcome.Released;
        }
        else
        {
            target.Status = ResourceAttachmentStatus.SoftDeleted;
            target.SoftDeletedAtUtc = now;
            target.RetainUntilUtc = now + _options.RecoveryPeriod;
            target.UpdatedAtUtc = now;
            outcome = AttachmentMutationOutcome.SoftDeleted;
        }

        if (resource.Status == ResourceStatus.Ready &&
            attachments.All(a => a.Status != ResourceAttachmentStatus.Active))
        {
            resource.Status = ResourceStatus.PendingDeletion;
            resource.PendingDeletionSinceUtc = now;
            resource.UpdatedAtUtc = now;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return new AttachmentMutationResult(
            outcome,
            attachmentId,
            resource.Id,
            target.Status,
            resource.Status,
            target.RetainUntilUtc);
    }

    public async Task<AttachmentMutationResult> RestoreAttachmentAsync(
        Guid attachmentId,
        CancellationToken ct = default)
    {
        var resourceId = await FindResourceIdForAttachmentAsync(attachmentId, ct);
        if (!resourceId.HasValue)
        {
            return new AttachmentMutationResult(
                AttachmentMutationOutcome.NotFound,
                attachmentId,
                null,
                null,
                null,
                Detail: "Attachment not found.");
        }

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var resource = await registry.LockResourceByIdAsync(resourceId.Value, ct);
        if (resource is null)
        {
            await tx.RollbackAsync(ct);
            return new AttachmentMutationResult(AttachmentMutationOutcome.NotFound, attachmentId, null, null, null);
        }

        var now = timeProvider.GetUtcNow();
        var attachments = await LoadFreshAttachmentsLockedAsync(resource.Id, ct);
        var (expiredCount, expiredIds) = MaterializeExpiredSoftDeleted(resource, attachments, now);

        var target = attachments.FirstOrDefault(a => a.Id == attachmentId);
        if (target is null)
        {
            await CommitIfDirtyAsync(expiredCount > 0, tx, ct);
            return new AttachmentMutationResult(AttachmentMutationOutcome.NotFound, attachmentId, resource.Id, null, resource.Status);
        }

        if (resource.Status is ResourceStatus.Deleting or ResourceStatus.Deleted or ResourceStatus.Unavailable)
        {
            await CommitIfDirtyAsync(expiredCount > 0, tx, ct);
            return new AttachmentMutationResult(
                AttachmentMutationOutcome.ResourceNotRestorable,
                attachmentId,
                resource.Id,
                target.Status,
                resource.Status,
                Detail: $"Resource is '{resource.Status}' and cannot be restored to Ready.");
        }

        if (target.Status == ResourceAttachmentStatus.Released)
        {
            await CommitIfDirtyAsync(expiredCount > 0, tx, ct);
            var outcome = expiredIds.Contains(target.Id)
                ? AttachmentMutationOutcome.ExpiredAndReleased
                : AttachmentMutationOutcome.CannotRestoreReleased;

            return new AttachmentMutationResult(
                outcome,
                attachmentId,
                resource.Id,
                target.Status,
                resource.Status,
                Detail: "Released attachments cannot be restored directly.");
        }

        if (target.Status == ResourceAttachmentStatus.Active)
        {
            await CommitIfDirtyAsync(expiredCount > 0, tx, ct);
            return new AttachmentMutationResult(
                AttachmentMutationOutcome.AlreadyActive,
                attachmentId,
                resource.Id,
                target.Status,
                resource.Status,
                Detail: "Attachment is already Active.");
        }

        target.Status = ResourceAttachmentStatus.Active;
        target.SoftDeletedAtUtc = null;
        target.RetainUntilUtc = null;
        target.UpdatedAtUtc = now;

        if (resource.Status == ResourceStatus.PendingDeletion)
        {
            resource.Status = ResourceStatus.Ready;
            resource.PendingDeletionSinceUtc = null;
            resource.UpdatedAtUtc = now;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return new AttachmentMutationResult(
            AttachmentMutationOutcome.Restored,
            attachmentId,
            resource.Id,
            target.Status,
            resource.Status);
    }

    public async Task<AttachmentMutationResult> ReleaseAttachmentAsync(
        Guid attachmentId,
        bool allowEarlyRelease,
        CancellationToken ct = default)
    {
        var resourceId = await FindResourceIdForAttachmentAsync(attachmentId, ct);
        if (!resourceId.HasValue)
        {
            return new AttachmentMutationResult(
                AttachmentMutationOutcome.NotFound,
                attachmentId,
                null,
                null,
                null,
                Detail: "Attachment not found.");
        }

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var resource = await registry.LockResourceByIdAsync(resourceId.Value, ct);
        if (resource is null)
        {
            await tx.RollbackAsync(ct);
            return new AttachmentMutationResult(AttachmentMutationOutcome.NotFound, attachmentId, null, null, null);
        }

        var now = timeProvider.GetUtcNow();
        var attachments = await LoadFreshAttachmentsLockedAsync(resource.Id, ct);
        var (expiredCount, expiredIds) = MaterializeExpiredSoftDeleted(resource, attachments, now);

        var target = attachments.FirstOrDefault(a => a.Id == attachmentId);
        if (target is null)
        {
            await CommitIfDirtyAsync(expiredCount > 0, tx, ct);
            return new AttachmentMutationResult(AttachmentMutationOutcome.NotFound, attachmentId, resource.Id, null, resource.Status);
        }

        if (resource.Status is ResourceStatus.Deleting or ResourceStatus.Deleted)
        {
            await CommitIfDirtyAsync(expiredCount > 0, tx, ct);
            return new AttachmentMutationResult(
                AttachmentMutationOutcome.ResourceLockedForDeletion,
                attachmentId,
                resource.Id,
                target.Status,
                resource.Status,
                Detail: $"Resource is '{resource.Status}' and cannot accept attachment release.");
        }

        if (resource.Status == ResourceStatus.Unavailable)
        {
            await CommitIfDirtyAsync(expiredCount > 0, tx, ct);
            return new AttachmentMutationResult(
                AttachmentMutationOutcome.ResourceUnavailable,
                attachmentId,
                resource.Id,
                target.Status,
                resource.Status,
                Detail: "Resource is Unavailable.");
        }

        if (target.Status == ResourceAttachmentStatus.Released)
        {
            var moved = TransitionReadyToPendingDeletionIfNoActive(resource, attachments, now);
            await CommitIfDirtyAsync(expiredCount > 0 || moved, tx, ct);
            return new AttachmentMutationResult(
                expiredIds.Contains(target.Id) ? AttachmentMutationOutcome.Released : AttachmentMutationOutcome.AlreadyReleased,
                attachmentId,
                resource.Id,
                target.Status,
                resource.Status);
        }

        if (!allowEarlyRelease)
        {
            await CommitIfDirtyAsync(expiredCount > 0, tx, ct);
            return new AttachmentMutationResult(
                AttachmentMutationOutcome.EarlyReleaseForbidden,
                attachmentId,
                resource.Id,
                target.Status,
                resource.Status,
                target.RetainUntilUtc,
                "Early release bypassing retention requires owner privileges.");
        }

        target.Status = ResourceAttachmentStatus.Released;
        target.RetainUntilUtc = null;
        target.ReleasedAtUtc = now;
        target.UpdatedAtUtc = now;

        TransitionReadyToPendingDeletionIfNoActive(resource, attachments, now);

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return new AttachmentMutationResult(
            AttachmentMutationOutcome.Released,
            attachmentId,
            resource.Id,
            target.Status,
            resource.Status);
    }

    public async Task<ResourceHoldResult> SetResourceHoldAsync(
        Guid resourceId,
        bool isOnHold,
        DateTimeOffset? holdUntilUtc = null,
        string? reason = null,
        CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var resource = await registry.LockResourceByIdAsync(resourceId, ct);
        if (resource is null)
        {
            await tx.RollbackAsync(ct);
            return new ResourceHoldResult(false, false, resourceId, null, false, null, "Resource not found.");
        }

        if (resource.Status is ResourceStatus.Deleting or ResourceStatus.Deleted)
        {
            await tx.RollbackAsync(ct);
            return new ResourceHoldResult(
                true,
                false,
                resourceId,
                resource.Status,
                resource.IsOnHold,
                resource.HoldUntilUtc,
                $"Cannot modify hold while Resource is '{resource.Status}'.");
        }

        var now = timeProvider.GetUtcNow();
        resource.IsOnHold = isOnHold;
        resource.HoldUntilUtc = isOnHold ? holdUntilUtc : null;
        resource.HoldReason = isOnHold && !string.IsNullOrWhiteSpace(reason) ? reason.Trim() : null;
        resource.UpdatedAtUtc = now;

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return new ResourceHoldResult(
            true,
            true,
            resourceId,
            resource.Status,
            resource.IsOnHold,
            resource.HoldUntilUtc);
    }

    public async Task<RetentionExpirySummary> ExpireRetainedAttachmentsAsync(CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow();
        var candidateResourceIds = await db.Attachments
            .AsNoTracking()
            .Where(a => a.Status == ResourceAttachmentStatus.SoftDeleted &&
                        a.RetainUntilUtc != null &&
                        a.RetainUntilUtc <= now)
            .Select(a => a.ResourceId)
            .Distinct()
            .ToListAsync(ct);

        var resourcesScanned = 0;
        var attachmentsReleased = 0;
        var movedToPendingDeletion = 0;

        foreach (var resourceId in candidateResourceIds)
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var resource = await registry.LockResourceByIdAsync(resourceId, ct);
            if (resource is null)
            {
                await tx.RollbackAsync(ct);
                continue;
            }

            resourcesScanned++;
            var attachments = await LoadFreshAttachmentsLockedAsync(resourceId, ct);
            var (expiredCount, _) = MaterializeExpiredSoftDeleted(resource, attachments, now);
            var moved = TransitionReadyToPendingDeletionIfNoActive(resource, attachments, now);

            if (expiredCount > 0 || moved)
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                attachmentsReleased += expiredCount;
                if (moved)
                {
                    movedToPendingDeletion++;
                }
            }
            else
            {
                await tx.RollbackAsync(ct);
            }
        }

        return new RetentionExpirySummary(resourcesScanned, attachmentsReleased, movedToPendingDeletion);
    }

    public async Task<GcEligibilityResult> EvaluateGcEligibilityAsync(
        Guid resourceId,
        CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var resource = await registry.LockResourceByIdAsync(resourceId, ct);
        if (resource is null)
        {
            await tx.RollbackAsync(ct);
            return new GcEligibilityResult(false, GcBlockReason.NotFound, null, 0, 0, 0, false);
        }

        var now = timeProvider.GetUtcNow();
        var attachments = await LoadFreshAttachmentsLockedAsync(resource.Id, ct);
        var (expiredCount, _) = MaterializeExpiredSoftDeleted(resource, attachments, now);
        var moved = TransitionReadyToPendingDeletionIfNoActive(resource, attachments, now);
        await CommitIfDirtyAsync(expiredCount > 0 || moved, tx, ct);

        var activeCount = attachments.Count(a => a.Status == ResourceAttachmentStatus.Active);
        var retainedSoftDeleted = attachments
            .Where(a => a.Status == ResourceAttachmentStatus.SoftDeleted &&
                        (!a.RetainUntilUtc.HasValue || a.RetainUntilUtc.Value > now))
            .ToList();

        var activeJobCount = await db.ResourceJobs
            .AsNoTracking()
            .CountAsync(j => j.ResourceId == resource.Id &&
                             (j.Status == ResourceJobStatus.Queued || j.Status == ResourceJobStatus.Running), ct);

        var hasActiveHold = resource.IsOnHold &&
                            (!resource.HoldUntilUtc.HasValue || resource.HoldUntilUtc.Value > now);

        if (resource.Status is not (ResourceStatus.PendingDeletion or ResourceStatus.Failed))
        {
            return new GcEligibilityResult(
                false,
                GcBlockReason.StatusNotEligible,
                resource.Status,
                activeCount,
                retainedSoftDeleted.Count,
                activeJobCount,
                hasActiveHold);
        }

        if (activeCount > 0)
        {
            return new GcEligibilityResult(
                false,
                GcBlockReason.HasActiveReferences,
                resource.Status,
                activeCount,
                retainedSoftDeleted.Count,
                activeJobCount,
                hasActiveHold);
        }

        if (retainedSoftDeleted.Count > 0)
        {
            var maxRetainUntil = retainedSoftDeleted.Max(a => a.RetainUntilUtc);
            return new GcEligibilityResult(
                false,
                GcBlockReason.HasRetainedReferences,
                resource.Status,
                activeCount,
                retainedSoftDeleted.Count,
                activeJobCount,
                hasActiveHold,
                maxRetainUntil);
        }

        if (hasActiveHold)
        {
            return new GcEligibilityResult(
                false,
                GcBlockReason.OnHold,
                resource.Status,
                activeCount,
                retainedSoftDeleted.Count,
                activeJobCount,
                hasActiveHold,
                resource.HoldUntilUtc);
        }

        if (activeJobCount > 0)
        {
            return new GcEligibilityResult(
                false,
                GcBlockReason.HasConflictingJob,
                resource.Status,
                activeCount,
                retainedSoftDeleted.Count,
                activeJobCount,
                hasActiveHold);
        }

        if (resource.Status == ResourceStatus.Failed)
        {
            var eligibleAfter = resource.UpdatedAtUtc + _options.FailedGracePeriod;
            if (now < eligibleAfter)
            {
                return new GcEligibilityResult(
                    false,
                    GcBlockReason.FailedGracePeriodNotElapsed,
                    resource.Status,
                    activeCount,
                    retainedSoftDeleted.Count,
                    activeJobCount,
                    hasActiveHold,
                    eligibleAfter);
            }
        }

        return new GcEligibilityResult(
            true,
            GcBlockReason.None,
            resource.Status,
            activeCount,
            retainedSoftDeleted.Count,
            activeJobCount,
            hasActiveHold);
    }

    private Task<Guid?> FindResourceIdForAttachmentAsync(Guid attachmentId, CancellationToken ct) =>
        db.Attachments
            .AsNoTracking()
            .Where(a => a.Id == attachmentId)
            .Select(a => (Guid?)a.ResourceId)
            .FirstOrDefaultAsync(ct);

    private async Task<List<ResourceAttachment>> LoadFreshAttachmentsLockedAsync(
        Guid resourceId,
        CancellationToken ct)
    {
        // REV-5A-01: Detach any pre-tracked attachments for this resource so locked reads never serve stale state.
        foreach (var entry in db.ChangeTracker.Entries<ResourceAttachment>()
            .Where(e => e.Entity.ResourceId == resourceId)
            .ToList())
        {
            entry.State = EntityState.Detached;
        }

        return await db.Attachments
            .Where(a => a.ResourceId == resourceId)
            .ToListAsync(ct);
    }

    private static (int ReleasedCount, HashSet<Guid> ReleasedIds) MaterializeExpiredSoftDeleted(
        Resource resource,
        List<ResourceAttachment> attachments,
        DateTimeOffset now)
    {
        var releasedIds = new HashSet<Guid>();
        foreach (var attachment in attachments)
        {
            if (attachment.Status == ResourceAttachmentStatus.SoftDeleted &&
                attachment.RetainUntilUtc.HasValue &&
                attachment.RetainUntilUtc.Value <= now)
            {
                attachment.Status = ResourceAttachmentStatus.Released;
                attachment.RetainUntilUtc = null;
                attachment.ReleasedAtUtc = now;
                attachment.UpdatedAtUtc = now;
                releasedIds.Add(attachment.Id);
            }
        }

        return (releasedIds.Count, releasedIds);
    }

    private static bool TransitionReadyToPendingDeletionIfNoActive(
        Resource resource,
        List<ResourceAttachment> attachments,
        DateTimeOffset now)
    {
        if (resource.Status == ResourceStatus.Ready &&
            attachments.All(a => a.Status != ResourceAttachmentStatus.Active))
        {
            resource.Status = ResourceStatus.PendingDeletion;
            resource.PendingDeletionSinceUtc = now;
            resource.UpdatedAtUtc = now;
            return true;
        }

        return false;
    }

    private async Task CommitIfDirtyAsync(
        bool isDirty,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx,
        CancellationToken ct)
    {
        if (isDirty)
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        else
        {
            await tx.RollbackAsync(ct);
        }
    }
}
