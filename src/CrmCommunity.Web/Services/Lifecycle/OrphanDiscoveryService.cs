using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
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

/*  Bài toán: S3 đang lưu những object nào mà Database không còn quản lý?

    Tại sao không thể cứ thấy thiếu record trong DB là kết luận Orphan ngay?
    Worker có thể vừa PUT object lên S3 nhưng chưa cập nhật inventory hoặc gặp lỗi
    giữa quá trình publication. Hai lần quét giúp phát hiện object xuất hiện, biến mất
    hoặc thay đổi metadata giữa hai thời điểm quan sát.

    PSEUDOCODE TỔNG QUAN (strictly read-only — không xóa S3, không sửa DB):
    Pass 1: Liệt kê object trong phạm vi S3 cần kiểm tra (có trần maxObjects; lỗi -> trả Incomplete)
    Chờ OrphanReverifyDelay
    Pass 2: Liệt kê lại object (lỗi -> trả Incomplete)
    Đọc chỉ-đọc từ DB (AsNoTracking, chunk 500): ResourceObjects, Resources, Active Jobs

    Với mỗi object trong Pass 1 UNION Pass 2:
        Nếu chỉ xuất hiện ở 1 lần scan hoặc metadata thay đổi  -> ProtectedInFlightOrGrace
        Ngược lại nếu có ResourceObject tương ứng              -> ConfirmedTracked
        Ngược lại nếu thiếu LastModifiedUtc hoặc chưa đủ
        OrphanGracePeriod                                     -> ProtectedInFlightOrGrace
        Ngược lại nếu không parse được ResourceId chuẩn        -> UnparseableOrForeignKey
        Ngược lại nếu Resource Pending hoặc còn Active Job     -> ProtectedInFlightOrGrace
        Ngược lại nếu Resource vẫn tồn tại                     -> ExistingResourceMissingInventory
        Ngược lại                                              -> CandidateOrphan

    Tổng hợp số lượng theo Classification & tổng byte CandidateOrphans -> trả báo cáo Dry-Run.
    Lưu ý: OrphanGracePeriod là ngưỡng chờ đối soát orphan, khác với RecoveryPeriod của Attachment.*/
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
        // [BƯỚC 1] Validate cấu hình & chốt giới hạn số object tối đa.
        // IF options invalid OR maxObjectsOverride < 1 -> throw.
        // maxObjects = min(override, _options.OrphanScanMaxObjects).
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

        // [BƯỚC 2] Quét S3 lần 1 (Pass 1).
        // TRY list objects -> IF exception (không phải caller cancel) -> RETURN báo cáo Incomplete.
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

        // [BƯỚC 3] Chờ OrphanReverifyDelay rồi quét S3 lần 2 (Pass 2) để lọc object đang biến động.
        // IF delay > 0 -> await Delay(OrphanReverifyDelay).
        // TRY list objects -> IF exception (không phải caller cancel) -> RETURN báo cáo Incomplete.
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

        // [BƯỚC 4] Kiểm tra cờ bị cắt (IsTruncated) & gộp toàn bộ key từ Pass 1 + Pass 2.
        // isIncomplete = pass1.IsTruncated OR pass2.IsTruncated
        // allKeys = sorted(keys(pass1) UNION keys(pass2))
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

        // [BƯỚC 5] Đối chiếu chỉ-đọc với SQL (AsNoTracking, chia chunk 500 tránh trần 2100 tham số).
        // 5a. trackedKeys          = SELECT ObjectKey FROM ResourceObjects WHERE ObjectKey IN (allKeys)
        // 5b. parsedIdsByKey       = parse ResourceId chuẩn từ từng objectKey
        // 5c. resourceStatuses     = SELECT Id, Status FROM Resources WHERE Id IN (distinctResourceIds)
        // 5d. activeJobResourceIds = SELECT DISTINCT ResourceId FROM ResourceJobs WHERE Status IN (Queued, Running)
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

        // [BƯỚC 6] Phân loại từng object theo cây quyết định (Decision Tree).
        foreach (var key in allKeys)
        {
            var inPass1 = pass1Map.TryGetValue(key, out var obj1);
            var inPass2 = pass2Map.TryGetValue(key, out var obj2);
            var parsedId = parsedIdsByKey[key];

            // IF chỉ xuất hiện ở 1 trong 2 lần quét (mới upload hoặc vừa bị xóa) -> ProtectedInFlightOrGrace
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

            // IF metadata (SizeBytes, LastModifiedUtc, ETag) thay đổi giữa Pass 1 và Pass 2 -> ProtectedInFlightOrGrace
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

            // IF key tồn tại trong bảng ResourceObjects -> ConfirmedTracked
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

            // IF thiếu LastModifiedUtc (không xác minh được grace period) -> ProtectedInFlightOrGrace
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

            // IF tuổi object < OrphanGracePeriod (còn trong thời gian ân hạn) -> ProtectedInFlightOrGrace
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

            // IF key không đúng định dạng canonical (không parse được ResourceId) -> UnparseableOrForeignKey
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

            // IF ResourceId có job Queued/Running HOẶC Resource đang Pending -> ProtectedInFlightOrGrace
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

            // IF Resource tồn tại trong DB nhưng thiếu dòng ResourceObject -> ExistingResourceMissingInventory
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

            // ELSE: ổn định qua 2 lần quét, quá grace period, không có trong ResourceObjects/Resources/active jobs -> CandidateOrphan
            items.Add(new OrphanDiscoveredItem(
                key,
                stableObj.SizeBytes,
                stableObj.LastModifiedUtc,
                stableObj.ETag,
                parsedId,
                OrphanClassification.CandidateOrphan,
                "Absent from ResourceObjects/Resources/active jobs across two identical passes past OrphanGracePeriod (dry-run candidate only)."));
        }

        // [BƯỚC 7] Tổng hợp số liệu & trả báo cáo Dry-Run (không xóa S3).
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

    // Chuẩn hóa prefix quét: rỗng -> BasePrefix; nếu subPrefix bắt đầu bằng '/' -> throw; kiểm tra qua boundaryGuard.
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

    // So sánh 2 snapshot của cùng object giữa Pass 1 & Pass 2: khớp Key, SizeBytes, LastModifiedUtc (và ETag nếu có).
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

    // Parse ResourceId từ objectKey: check boundary -> tách >= 5 segments -> map resourceType & Guid("N") -> rebuild bằng keyBuilder phải khớp nguyên gốc, sai/lỗi thì trả null.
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
                "audios" => ResourceObjectType.Audios,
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

    // Load tập ObjectKey đang có trong ResourceObjects (chỉ-đọc, chia chunk SqlInChunkSize = 500).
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

    // Load map ResourceId -> ResourceStatus từ bảng Resources (chỉ-đọc, chia chunk SqlInChunkSize = 500).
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

    // Load tập ResourceId đang có job Queued hoặc Running trong ResourceJobs (chỉ-đọc, chia chunk SqlInChunkSize = 500).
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

    // Dựng báo cáo lỗi Incomplete (IsIncomplete = true, toàn bộ counter = 0, Items rỗng) khi Pass 1 hoặc Pass 2 thất bại.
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
