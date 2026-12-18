using System.Data;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Services.Registry;
using CrmCommunity.Web.Services.Storage;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Services.Lifecycle;

public enum AvailabilityVerificationOutcome
{
    NotFound,
    NotReady,
    Available,
    MarkedUnavailable,
    InconclusiveTransientError,
    StatusChangedConcurrently
}

public sealed record AvailabilityVerificationResult(
    AvailabilityVerificationOutcome Outcome,
    Guid ResourceId,
    ResourceStatus? CurrentStatus,
    string? MissingObjectKey = null,
    string? Detail = null);

public sealed class ResourceAvailabilityVerificationService(
    ResourceLabDbContext db,
    ResourceRegistryService registry,
    IObjectStorageAdapter storage,
    TimeProvider timeProvider,
    ILogger<ResourceAvailabilityVerificationService> logger)
{
    public async Task<AvailabilityVerificationResult> VerifyResourceAvailabilityAsync(
        Guid resourceId,
        CancellationToken ct = default)
    {
        var snapshot = await db.Resources
            .AsNoTracking()
            .Where(r => r.Id == resourceId)
            .Select(r => new { r.Id, r.Status })
            .FirstOrDefaultAsync(ct);

        if (snapshot is null)
        {
            return new AvailabilityVerificationResult(
                AvailabilityVerificationOutcome.NotFound,
                resourceId,
                null,
                Detail: "Resource not found.");
        }

        if (snapshot.Status != ResourceStatus.Ready)
        {
            return new AvailabilityVerificationResult(
                AvailabilityVerificationOutcome.NotReady,
                resourceId,
                snapshot.Status,
                Detail: $"Resource is '{snapshot.Status}', not Ready.");
        }

        var requiredKeys = await db.ResourceObjects
            .AsNoTracking()
            .Where(o => o.ResourceId == resourceId && o.IsRequired)
            .OrderBy(o => o.ObjectKey)
            .Select(o => o.ObjectKey)
            .ToListAsync(ct);

        if (requiredKeys.Count == 0)
        {
            return new AvailabilityVerificationResult(
                AvailabilityVerificationOutcome.InconclusiveTransientError,
                resourceId,
                ResourceStatus.Ready,
                Detail: "No required objects found in inventory for Ready resource.");
        }

        string? missingObjectKey = null;
        foreach (var key in requiredKeys)
        {
            try
            {
                var head = await storage.HeadObjectAsync(key, ct);
                if (head is null)
                {
                    missingObjectKey = key;
                    break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 403 / 5xx / timeout must NEVER be treated as 404 object absence.
                logger.LogWarning(ex, "Inconclusive HEAD check for Resource {ResourceId} key '{ObjectKey}'.", resourceId, key);
                return new AvailabilityVerificationResult(
                    AvailabilityVerificationOutcome.InconclusiveTransientError,
                    resourceId,
                    ResourceStatus.Ready,
                    Detail: $"HEAD check inconclusive for '{key}': {ex.Message}");
            }
        }

        if (missingObjectKey is null)
        {
            return new AvailabilityVerificationResult(
                AvailabilityVerificationOutcome.Available,
                resourceId,
                ResourceStatus.Ready);
        }

        // Recheck Ready under row-lock before marking Unavailable.
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var locked = await registry.LockResourceByIdAsync(resourceId, ct);
        if (locked is null)
        {
            await tx.RollbackAsync(ct);
            return new AvailabilityVerificationResult(
                AvailabilityVerificationOutcome.NotFound,
                resourceId,
                null,
                missingObjectKey,
                "Resource disappeared before Unavailable update.");
        }

        if (locked.Status != ResourceStatus.Ready)
        {
            await tx.RollbackAsync(ct);
            return new AvailabilityVerificationResult(
                AvailabilityVerificationOutcome.StatusChangedConcurrently,
                resourceId,
                locked.Status,
                missingObjectKey,
                $"Resource status changed concurrently to '{locked.Status}'; not marked Unavailable.");
        }

        var now = timeProvider.GetUtcNow();
        locked.Status = ResourceStatus.Unavailable;
        locked.UnavailableReason = Truncate($"MissingRequiredObject: {missingObjectKey}", 500);
        locked.UpdatedAtUtc = now;

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return new AvailabilityVerificationResult(
            AvailabilityVerificationOutcome.MarkedUnavailable,
            resourceId,
            ResourceStatus.Unavailable,
            missingObjectKey,
            locked.UnavailableReason);
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
