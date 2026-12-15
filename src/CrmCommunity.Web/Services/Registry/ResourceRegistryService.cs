using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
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

    public async Task<ReserveResourceResult> ReserveOrReuseAsync(
        ReserveResourceRequest request,
        CancellationToken ct = default)
    {
        ValidateRequest(request);

        var normalizedHash = request.SourceHash.Trim().ToLowerInvariant();
        var existing = await FindActiveResourceAsync(request, normalizedHash, ct);
        if (existing is not null)
        {
            return await HandleExistingActiveResourceAsync(existing, request, ct);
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
            return new ReserveResourceResult(
                ReservationOutcome.ReservedNew,
                newResource.Id,
                null,
                ResourceStatus.Pending);
        }
        catch (DbUpdateException ex) when (IsSqlUniqueViolation(ex))
        {
            db.Entry(newResource).State = EntityState.Detached;

            var winner = await FindActiveResourceAsync(request, normalizedHash, ct)
                ?? throw new InvalidOperationException("Concurrent reservation conflict detected, but winning active resource was not found.", ex);

            return await HandleExistingActiveResourceAsync(winner, request, ct);
        }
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

        var resource = await db.Resources
            .FirstOrDefaultAsync(r => r.Id == resourceId, ct)
            ?? throw new InvalidOperationException($"Resource '{resourceId}' not found.");

        if (resource.Status != ResourceStatus.Pending)
        {
            throw new InvalidOperationException(
                $"Cannot mark Resource '{resourceId}' Ready from status '{resource.Status}'.");
        }

        var requiredObjects = await db.ResourceObjects
            .Where(o => o.ResourceId == resourceId && o.IsRequired)
            .Select(o => new { o.ObjectKey, o.Status, o.ImageRoles, o.Width, o.Height })
            .ToListAsync(ct);

        if (requiredObjects.Count != expectedRequiredCount ||
            requiredObjects.Any(s => s.Status != ResourceObjectStatus.Verified))
        {
            throw new InvalidOperationException(
                $"Cannot mark Resource '{resourceId}' Ready: expected {expectedRequiredCount} Verified required object(s), found {requiredObjects.Count} required ({requiredObjects.Count(s => s.Status == ResourceObjectStatus.Verified)} Verified).");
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
        await db.SaveChangesAsync(ct);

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
        var actualStatus = await db.Resources
            .AsNoTracking()
            .Where(r => r.Id == resourceId)
            .Select(r => (ResourceStatus?)r.Status)
            .FirstOrDefaultAsync(ct);

        if (actualStatus != ResourceStatus.Pending)
        {
            return false;
        }

        var resource = await db.Resources.FirstOrDefaultAsync(r => r.Id == resourceId, ct);
        if (resource is null || resource.Status != ResourceStatus.Pending)
        {
            return false;
        }

        resource.Status = ResourceStatus.Failed;
        resource.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return true;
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
