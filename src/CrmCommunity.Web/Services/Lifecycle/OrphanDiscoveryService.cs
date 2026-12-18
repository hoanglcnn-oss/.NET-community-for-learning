using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Lifecycle;

public enum OrphanClassification
{
    ConfirmedTracked,
    ProtectedInFlightOrGrace,
    ExistingResourceMissingInventory,
    UnparseableOrForeignKey,
    CandidateOrphan
}

public sealed record OrphanDiscoveredItem(
    string ObjectKey,
    long SizeBytes,
    DateTimeOffset LastModifiedUtc,
    string? ETag,
    Guid? ParsedResourceId,
    OrphanClassification Classification,
    string Reason);

public sealed record OrphanDiscoveryReport(
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    string EffectivePrefix,
    bool DryRunOnly,
    bool AutoDeletePerformed,
    bool IsIncomplete,
    bool IsFullPrefixScan,
    string? IncompleteReason,
    int Pass1Count,
    int Pass2Count,
    int ConfirmedTrackedCount,
    int ProtectedCount,
    int ExistingResourceMissingInventoryCount,
    int UnparseableKeyCount,
    int CandidateOrphanCount,
    long CandidateOrphanTotalBytes,
    IReadOnlyList<OrphanDiscoveredItem> Items);

public sealed class OrphanDiscoveryService(
    ResourceLabDbContext db,
    IObjectStorageAdapter storage,
    ObjectStorageBoundaryGuard boundaryGuard,
    ObjectKeyBuilder keyBuilder,
    IOptions<LifecycleOptions> options,
    TimeProvider timeProvider,
    ILogger<OrphanDiscoveryService> logger)
{
    private const int SqlInChunkSize = 500;
    private readonly LifecycleOptions _options = options.Value;

    /// <summary>
    /// Strictly read-only two-pass orphan discovery. Never mutates SQL and never deletes S3 objects.
    /// </summary>
    public async Task<OrphanDiscoveryReport> DiscoverOrphansDryRunAsync(
        string? subPrefix = null,
        int? maxObjectsOverride = null,
        CancellationToken ct = default)
    {
        _options.Validate();

        if (maxObjectsOverride.HasValue && maxObjectsOverride.Value < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxObjectsOverride), "maxObjectsOverride must be at least 1.");
        }

        // REV-5C-02: Always enforce OrphanScanMaxObjects ceiling even when override is supplied.
        var maxObjects = maxObjectsOverride.HasValue
            ? Math.Min(maxObjectsOverride.Value, _options.OrphanScanMaxObjects)
            : _options.OrphanScanMaxObjects;

        var effectivePrefix = ResolveEffectivePrefix(subPrefix);
        var startedAt = timeProvider.GetUtcNow();

        StorageObjectListResult pass1;
        try
        {
            pass1 = await storage.ListAllObjectsAsync(subPrefix, _options.OrphanScanPageSize, maxObjects, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Orphan discovery Pass 1 failed for prefix '{Prefix}'.", effectivePrefix);
            return BuildIncompleteErrorReport(startedAt, timeProvider.GetUtcNow(), effectivePrefix, $"Pass 1 scan failed: {ex.Message}", 0, 0);
        }

        if (_options.OrphanReverifyDelay > TimeSpan.Zero)
        {
            await Task.Delay(_options.OrphanReverifyDelay, timeProvider, ct);
        }

        StorageObjectListResult pass2;
        try
        {
            pass2 = await storage.ListAllObjectsAsync(subPrefix, _options.OrphanScanPageSize, maxObjects, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Orphan discovery Pass 2 failed for prefix '{Prefix}'.", effectivePrefix);
            return BuildIncompleteErrorReport(startedAt, timeProvider.GetUtcNow(), effectivePrefix, $"Pass 2 scan failed: {ex.Message}", pass1.Objects.Count, 0);
        }

        var isIncomplete = pass1.IsTruncated || pass2.IsTruncated;
        var incompleteReason = isIncomplete
            ? $"Scan hit object limit ({maxObjects}) on {(pass1.IsTruncated && pass2.IsTruncated ? "Pass 1 & Pass 2" : pass1.IsTruncated ? "Pass 1" : "Pass 2")}; results are NOT a full-prefix scan."
            : null;

        var pass1Map = pass1.Objects
            .GroupBy(o => o.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var pass2Map = pass2.Objects
            .GroupBy(o => o.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var allKeys = pass1Map.Keys.Union(pass2Map.Keys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToList();

        // Read-only SQL recheck (AsNoTracking, chunked to stay well under SQL Server 2100-parameter cap).
        var trackedKeys = await LoadTrackedKeysAsync(allKeys, ct);

        var parsedIdsByKey = new Dictionary<string, Guid?>(allKeys.Count, StringComparer.Ordinal);
        var distinctResourceIds = new HashSet<Guid>();
        foreach (var key in allKeys)
        {
            var parsed = TryParseCanonicalResourceId(key);
            parsedIdsByKey[key] = parsed;
            if (parsed.HasValue)
            {
                distinctResourceIds.Add(parsed.Value);
            }
        }

        var resourceStatuses = await LoadResourceStatusesAsync(distinctResourceIds.ToList(), ct);
        var activeJobResourceIds = await LoadActiveJobResourceIdsAsync(distinctResourceIds.ToList(), ct);

        var now = timeProvider.GetUtcNow();
        var items = new List<OrphanDiscoveredItem>(allKeys.Count);

        foreach (var key in allKeys)
        {
            var inPass1 = pass1Map.TryGetValue(key, out var obj1);
            var inPass2 = pass2Map.TryGetValue(key, out var obj2);
            var parsedId = parsedIdsByKey[key];

            if (!inPass1 || !inPass2)
            {
                var presentObj = (inPass2 ? obj2 : obj1)!;
                items.Add(new OrphanDiscoveredItem(
                    key,
                    presentObj.SizeBytes,
                    presentObj.LastModifiedUtc,
                    presentObj.ETag,
                    parsedId,
                    OrphanClassification.ProtectedInFlightOrGrace,
                    inPass1 ? "Disappeared between Pass 1 and Pass 2." : "Appeared newly in Pass 2 (in-flight)."));
                continue;
            }

            if (!AreIdenticalAcrossPasses(obj1!, obj2!))
            {
                items.Add(new OrphanDiscoveredItem(
                    key,
                    obj2!.SizeBytes,
                    obj2.LastModifiedUtc,
                    obj2.ETag,
                    parsedId,
                    OrphanClassification.ProtectedInFlightOrGrace,
                    "Object metadata (SizeBytes, LastModifiedUtc, or ETag) changed between Pass 1 and Pass 2."));
                continue;
            }

            var stableObj = obj2!;

            if (trackedKeys.Contains(key))
            {
                items.Add(new OrphanDiscoveredItem(
                    key,
                    stableObj.SizeBytes,
                    stableObj.LastModifiedUtc,
                    stableObj.ETag,
                    parsedId,
                    OrphanClassification.ConfirmedTracked,
                    "Present in ResourceObjects inventory."));
                continue;
            }

            // REV-5C-01: Missing LastModifiedUtc cannot verify grace period -> protect, never CandidateOrphan.
            if (stableObj.LastModifiedUtc == DateTimeOffset.MinValue)
            {
                items.Add(new OrphanDiscoveredItem(
                    key,
                    stableObj.SizeBytes,
                    stableObj.LastModifiedUtc,
                    stableObj.ETag,
                    parsedId,
                    OrphanClassification.ProtectedInFlightOrGrace,
                    "Missing LastModifiedUtc; cannot verify OrphanGracePeriod."));
                continue;
            }

            var age = now - stableObj.LastModifiedUtc;
            if (age < _options.OrphanGracePeriod)
            {
                items.Add(new OrphanDiscoveredItem(
                    key,
                    stableObj.SizeBytes,
                    stableObj.LastModifiedUtc,
                    stableObj.ETag,
                    parsedId,
                    OrphanClassification.ProtectedInFlightOrGrace,
                    $"Within OrphanGracePeriod ({_options.OrphanGracePeriod})."));
                continue;
            }

            if (!parsedId.HasValue)
            {
                items.Add(new OrphanDiscoveredItem(
                    key,
                    stableObj.SizeBytes,
                    stableObj.LastModifiedUtc,
                    stableObj.ETag,
                    null,
                    OrphanClassification.UnparseableOrForeignKey,
                    "Key does not match canonical resource layout; cannot safely associate with a ResourceId."));
                continue;
            }

            var hasActiveJob = activeJobResourceIds.Contains(parsedId.Value);
            var hasResourceRow = resourceStatuses.TryGetValue(parsedId.Value, out var resStatus);

            if (hasActiveJob || (hasResourceRow && resStatus == ResourceStatus.Pending))
            {
                items.Add(new OrphanDiscoveredItem(
                    key,
                    stableObj.SizeBytes,
                    stableObj.LastModifiedUtc,
                    stableObj.ETag,
                    parsedId,
                    OrphanClassification.ProtectedInFlightOrGrace,
                    hasActiveJob
                        ? "Associated ResourceId has an active Queued/Running job."
                        : "Associated ResourceId is currently Pending."));
                continue;
            }

            if (hasResourceRow)
            {
                items.Add(new OrphanDiscoveredItem(
                    key,
                    stableObj.SizeBytes,
                    stableObj.LastModifiedUtc,
                    stableObj.ETag,
                    parsedId,
                    OrphanClassification.ExistingResourceMissingInventory,
                    $"Resource '{parsedId.Value:N}' exists in status '{resStatus}' without this ResourceObject row."));
                continue;
            }

            items.Add(new OrphanDiscoveredItem(
                key,
                stableObj.SizeBytes,
                stableObj.LastModifiedUtc,
                stableObj.ETag,
                parsedId,
                OrphanClassification.CandidateOrphan,
                "Absent from ResourceObjects/Resources/active jobs across two identical passes past OrphanGracePeriod (dry-run candidate only)."));
        }

        var completedAt = timeProvider.GetUtcNow();
        var candidateItems = items.Where(i => i.Classification == OrphanClassification.CandidateOrphan).ToList();

        return new OrphanDiscoveryReport(
            StartedAtUtc: startedAt,
            CompletedAtUtc: completedAt,
            EffectivePrefix: effectivePrefix,
            DryRunOnly: true,
            AutoDeletePerformed: false,
            IsIncomplete: isIncomplete,
            IsFullPrefixScan: !isIncomplete,
            IncompleteReason: incompleteReason,
            Pass1Count: pass1.Objects.Count,
            Pass2Count: pass2.Objects.Count,
            ConfirmedTrackedCount: items.Count(i => i.Classification == OrphanClassification.ConfirmedTracked),
            ProtectedCount: items.Count(i => i.Classification == OrphanClassification.ProtectedInFlightOrGrace),
            ExistingResourceMissingInventoryCount: items.Count(i => i.Classification == OrphanClassification.ExistingResourceMissingInventory),
            UnparseableKeyCount: items.Count(i => i.Classification == OrphanClassification.UnparseableOrForeignKey),
            CandidateOrphanCount: candidateItems.Count,
            CandidateOrphanTotalBytes: candidateItems.Sum(i => i.SizeBytes),
            Items: items);
    }

    private string ResolveEffectivePrefix(string? subPrefix)
    {
        if (string.IsNullOrEmpty(subPrefix))
        {
            return boundaryGuard.EnsureListPrefix(boundaryGuard.BasePrefix);
        }

        if (subPrefix.StartsWith('/'))
        {
            throw new ArgumentException("subPrefix must not start with '/'.", nameof(subPrefix));
        }

        return boundaryGuard.EnsureListPrefix(boundaryGuard.BasePrefix + subPrefix);
    }

    private static bool AreIdenticalAcrossPasses(StorageObjectSummary a, StorageObjectSummary b)
    {
        if (!string.Equals(a.Key, b.Key, StringComparison.Ordinal) ||
            a.SizeBytes != b.SizeBytes ||
            a.LastModifiedUtc != b.LastModifiedUtc)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(a.ETag) || !string.IsNullOrEmpty(b.ETag))
        {
            return string.Equals(a.ETag, b.ETag, StringComparison.Ordinal);
        }

        return true;
    }

    private Guid? TryParseCanonicalResourceId(string objectKey)
    {
        try
        {
            // REV-5C-01: Validate full boundary + canonical ObjectKeyBuilder layout before accepting as parseable.
            boundaryGuard.EnsureKeyInBoundary(objectKey);

            var relative = objectKey[boundaryGuard.BasePrefix.Length..];
            var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length < 5)
            {
                return null;
            }

            var resourceType = segments[2] switch
            {
                "images" => ResourceObjectType.Images,
                "documents" => ResourceObjectType.Documents,
                "videos" => ResourceObjectType.Videos,
                _ => (ResourceObjectType?)null
            };

            if (!resourceType.HasValue || !Guid.TryParseExact(segments[3], "N", out var resourceId))
            {
                return null;
            }

            var objectPath = string.Join('/', segments.Skip(4));
            var canonical = keyBuilder.BuildKey(
                segments[0],
                segments[1],
                resourceType.Value,
                resourceId.ToString("N"),
                objectPath);

            return string.Equals(canonical, objectKey, StringComparison.Ordinal) ? resourceId : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<HashSet<string>> LoadTrackedKeysAsync(List<string> allKeys, CancellationToken ct)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < allKeys.Count; i += SqlInChunkSize)
        {
            var chunk = allKeys.GetRange(i, Math.Min(SqlInChunkSize, allKeys.Count - i));
            var matches = await db.ResourceObjects
                .AsNoTracking()
                .Where(o => chunk.Contains(o.ObjectKey))
                .Select(o => o.ObjectKey)
                .ToListAsync(ct);

            foreach (var m in matches)
            {
                result.Add(m);
            }
        }

        return result;
    }

    private async Task<Dictionary<Guid, ResourceStatus>> LoadResourceStatusesAsync(List<Guid> ids, CancellationToken ct)
    {
        var result = new Dictionary<Guid, ResourceStatus>();
        for (var i = 0; i < ids.Count; i += SqlInChunkSize)
        {
            var chunk = ids.GetRange(i, Math.Min(SqlInChunkSize, ids.Count - i));
            var matches = await db.Resources
                .AsNoTracking()
                .Where(r => chunk.Contains(r.Id))
                .Select(r => new { r.Id, r.Status })
                .ToListAsync(ct);

            foreach (var m in matches)
            {
                result[m.Id] = m.Status;
            }
        }

        return result;
    }

    private async Task<HashSet<Guid>> LoadActiveJobResourceIdsAsync(List<Guid> ids, CancellationToken ct)
    {
        var result = new HashSet<Guid>();
        for (var i = 0; i < ids.Count; i += SqlInChunkSize)
        {
            var chunk = ids.GetRange(i, Math.Min(SqlInChunkSize, ids.Count - i));
            var matches = await db.ResourceJobs
                .AsNoTracking()
                .Where(j => j.ResourceId.HasValue &&
                            chunk.Contains(j.ResourceId.Value) &&
                            (j.Status == ResourceJobStatus.Queued || j.Status == ResourceJobStatus.Running))
                .Select(j => j.ResourceId!.Value)
                .Distinct()
                .ToListAsync(ct);

            foreach (var m in matches)
            {
                result.Add(m);
            }
        }

        return result;
    }

    private static OrphanDiscoveryReport BuildIncompleteErrorReport(
        DateTimeOffset startedAt,
        DateTimeOffset completedAt,
        string effectivePrefix,
        string reason,
        int pass1Count,
        int pass2Count) =>
        new(
            StartedAtUtc: startedAt,
            CompletedAtUtc: completedAt,
            EffectivePrefix: effectivePrefix,
            DryRunOnly: true,
            AutoDeletePerformed: false,
            IsIncomplete: true,
            IsFullPrefixScan: false,
            IncompleteReason: reason,
            Pass1Count: pass1Count,
            Pass2Count: pass2Count,
            ConfirmedTrackedCount: 0,
            ProtectedCount: 0,
            ExistingResourceMissingInventoryCount: 0,
            UnparseableKeyCount: 0,
            CandidateOrphanCount: 0,
            CandidateOrphanTotalBytes: 0,
            Items: []);
}
