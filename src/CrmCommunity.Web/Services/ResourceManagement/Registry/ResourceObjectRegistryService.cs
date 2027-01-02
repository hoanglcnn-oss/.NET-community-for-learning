using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Services.Processing.AudioVideo.Audio;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Services.ResourceManagement.Registry;

public sealed record ExpectedResourceObject(
    string ObjectKey,
    string Role,
    string ContentType,
    bool IsRequired = true,
    ImageRoleFlags? ImageRoles = null,
    int? Width = null,
    int? Height = null);

/// <summary>
/// Owns ResourceObjects inventory rows and object status transitions. All methods use the scoped
/// ResourceLabDbContext so callers can compose them with reservation/readiness in one unit of work.
/// </summary>
public sealed class ResourceObjectRegistryService(ResourceLabDbContext db, TimeProvider timeProvider)
{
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
}