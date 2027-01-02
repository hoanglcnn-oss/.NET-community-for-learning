using System.Text.Json;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using Microsoft.EntityFrameworkCore;

namespace ResourceLab.VideoBenchmark;

public sealed record PhaseBManifest(
    string? RunId,
    string? OwnerScope,
    string? ContextId,
    IReadOnlyList<PhaseBUploadedEntry>? UploadedResources);

public sealed record PhaseBUploadedEntry(
    string? File,
    string? Outcome,
    bool? CreatedByBenchmark,
    string? OwnerScope,
    string? ContextId,
    Guid ResourceId,
    Guid? AttachmentId,
    Guid? JobId,
    string? Status);

public sealed class PhaseBCleanupResult
{
    public int DeletedS3ObjectCount { get; set; }
    public List<Guid> DeletedResourceIds { get; } = [];
    public List<Guid> DeletedBenchmarkAttachmentIds { get; } = [];
    public List<Guid> SkippedReusedResourceIds { get; } = [];
    public List<Guid> SkippedOwnershipMismatchResourceIds { get; } = [];
    public List<Guid> SkippedUnrelatedAttachmentsResourceIds { get; } = [];
    public List<string> Errors { get; } = [];
}

public static class PhaseBCleanupService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static PhaseBManifest ParseManifest(string json)
    {
        var manifest = JsonSerializer.Deserialize<PhaseBManifest>(json, JsonOptions);
        return manifest ?? new PhaseBManifest(null, null, null, []);
    }

    public static bool IsCandidateCreatedByBenchmark(PhaseBUploadedEntry entry)
    {
        return entry.CreatedByBenchmark == true
            && string.Equals(entry.Outcome, "QueuedNew", StringComparison.Ordinal);
    }

    public static async Task<PhaseBCleanupResult> CleanupAsync(
        ResourceLabDbContext db,
        IObjectStorageAdapter storage,
        PhaseBManifest manifest,
        CancellationToken ct = default)
    {
        var result = new PhaseBCleanupResult();
        var entries = manifest.UploadedResources ?? [];
        if (entries.Count == 0)
        {
            return result;
        }

        var manifestContextId = !string.IsNullOrWhiteSpace(manifest.ContextId)
            ? manifest.ContextId.Trim()
            : !string.IsNullOrWhiteSpace(manifest.RunId)
                ? $"bench-4e-{manifest.RunId.Trim()}"
                : null;
        var manifestOwnerScope = string.IsNullOrWhiteSpace(manifest.OwnerScope)
            ? null
            : manifest.OwnerScope.Trim();

        // Deduplicate by ResourceId, preferring QueuedNew if multiple entries exist.
        var deduped = entries
            .Where(e => e.ResourceId != Guid.Empty)
            .GroupBy(e => e.ResourceId)
            .Select(g => g.OrderByDescending(IsCandidateCreatedByBenchmark).First())
            .ToList();

        foreach (var entry in deduped)
        {
            var expectedContextId = !string.IsNullOrWhiteSpace(entry.ContextId)
                ? entry.ContextId.Trim()
                : manifestContextId;
            var expectedOwnerScope = !string.IsNullOrWhiteSpace(entry.OwnerScope)
                ? entry.OwnerScope.Trim()
                : manifestOwnerScope;

            // Fail-closed: require explicit bench-4e-* contextId before touching anything.
            if (string.IsNullOrWhiteSpace(expectedContextId)
                || !expectedContextId.StartsWith("bench-4e-", StringComparison.Ordinal))
            {
                result.SkippedOwnershipMismatchResourceIds.Add(entry.ResourceId);
                continue;
            }

            if (!IsCandidateCreatedByBenchmark(entry))
            {
                result.SkippedReusedResourceIds.Add(entry.ResourceId);

                if (entry.AttachmentId.HasValue)
                {
                    var deletedAtt = await DeleteSpecificBenchmarkAttachmentAsync(
                        db,
                        entry.ResourceId,
                        entry.AttachmentId.Value,
                        expectedContextId,
                        expectedOwnerScope,
                        ct);
                    if (deletedAtt > 0)
                    {
                        result.DeletedBenchmarkAttachmentIds.Add(entry.AttachmentId.Value);
                    }
                }

                continue;
            }

            var resource = await db.Resources
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == entry.ResourceId, ct);

            if (resource is null)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(expectedOwnerScope)
                && !string.Equals(resource.OwnerScope, expectedOwnerScope, StringComparison.OrdinalIgnoreCase))
            {
                result.SkippedOwnershipMismatchResourceIds.Add(entry.ResourceId);
                continue;
            }

            var jobs = await db.ResourceJobs
                .AsNoTracking()
                .Where(j => j.ResourceId == entry.ResourceId)
                .ToListAsync(ct);

            var hasExpectedJob = jobs.Count > 0
                && jobs.Any(j => string.Equals(j.ContextId, expectedContextId, StringComparison.Ordinal))
                && (!entry.JobId.HasValue || jobs.Any(j =>
                    j.Id == entry.JobId.Value
                    && string.Equals(j.ContextId, expectedContextId, StringComparison.Ordinal)))
                && jobs.All(j => string.Equals(j.ContextId, expectedContextId, StringComparison.Ordinal));

            if (!hasExpectedJob)
            {
                result.SkippedOwnershipMismatchResourceIds.Add(entry.ResourceId);
                continue;
            }

            var attachments = await db.Attachments
                .AsNoTracking()
                .Where(a => a.ResourceId == entry.ResourceId)
                .ToListAsync(ct);

            var hasUnrelatedAttachment = attachments.Any(a =>
                !string.Equals(a.ContextId, expectedContextId, StringComparison.Ordinal)
                || (!string.IsNullOrWhiteSpace(expectedOwnerScope)
                    && !string.Equals(a.ContextUnit, expectedOwnerScope, StringComparison.OrdinalIgnoreCase)));

            if (hasUnrelatedAttachment)
            {
                result.SkippedUnrelatedAttachmentsResourceIds.Add(entry.ResourceId);

                var ownedAttachmentIds = attachments
                    .Where(a =>
                        string.Equals(a.ContextId, expectedContextId, StringComparison.Ordinal)
                        && (string.IsNullOrWhiteSpace(expectedOwnerScope)
                            || string.Equals(a.ContextUnit, expectedOwnerScope, StringComparison.OrdinalIgnoreCase)))
                    .Select(a => a.Id)
                    .ToList();

                if (ownedAttachmentIds.Count > 0)
                {
                    await db.Attachments
                        .Where(a => ownedAttachmentIds.Contains(a.Id))
                        .ExecuteDeleteAsync(ct);
                    result.DeletedBenchmarkAttachmentIds.AddRange(ownedAttachmentIds);
                }

                continue;
            }

            // Validated exclusive benchmark resource: delete S3 objects first, verify HEAD==null, then delete SQL rows.
            var keys = await db.ResourceObjects
                .AsNoTracking()
                .Where(o => o.ResourceId == entry.ResourceId)
                .Select(o => o.ObjectKey)
                .ToListAsync(ct);

            var resourceErrors = new List<string>();
            var resourceDeletedS3 = 0;

            foreach (var key in keys)
            {
                try
                {
                    await storage.DeleteObjectAsync(key, ct);
                    var head = await storage.HeadObjectAsync(key, ct);
                    if (head is not null)
                    {
                        resourceErrors.Add($"HEAD not null after DELETE: {key}");
                    }
                    else
                    {
                        resourceDeletedS3++;
                    }
                }
                catch (Exception ex)
                {
                    resourceErrors.Add($"Delete/HEAD failed for {key}: {ex.Message}");
                }
            }

            result.DeletedS3ObjectCount += resourceDeletedS3;

            if (resourceErrors.Count > 0)
            {
                result.Errors.AddRange(resourceErrors);
                continue;
            }

            await db.Attachments.Where(a => a.ResourceId == entry.ResourceId).ExecuteDeleteAsync(ct);
            await db.ResourceJobs.Where(j => j.ResourceId == entry.ResourceId).ExecuteDeleteAsync(ct);
            await db.ResourceObjects.Where(o => o.ResourceId == entry.ResourceId).ExecuteDeleteAsync(ct);
            await db.Resources.Where(r => r.Id == entry.ResourceId).ExecuteDeleteAsync(ct);

            result.DeletedResourceIds.Add(entry.ResourceId);
        }

        return result;
    }

    private static async Task<int> DeleteSpecificBenchmarkAttachmentAsync(
        ResourceLabDbContext db,
        Guid resourceId,
        Guid attachmentId,
        string expectedContextId,
        string? expectedOwnerScope,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expectedOwnerScope))
        {
            return await db.Attachments
                .Where(a => a.Id == attachmentId
                    && a.ResourceId == resourceId
                    && a.ContextId == expectedContextId)
                .ExecuteDeleteAsync(ct);
        }

        return await db.Attachments
            .Where(a => a.Id == attachmentId
                && a.ResourceId == resourceId
                && a.ContextId == expectedContextId
                && a.ContextUnit == expectedOwnerScope)
            .ExecuteDeleteAsync(ct);
    }
}
