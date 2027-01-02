using System.Data;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Lifecycle;

public sealed record GcDryRunCandidate(
    Guid ResourceId,
    string OwnerModule,
    string OwnerScope,
    ResourceObjectType ResourceType,
    ResourceStatus CurrentStatus,
    int StoredOrVerifiedObjectCount,
    int ExpectedObjectCount,
    long LogicalReclaimableBytes);

public sealed record GcDryRunBlockedItem(
    Guid ResourceId,
    ResourceStatus CurrentStatus,
    GcBlockReason BlockReason,
    DateTimeOffset? EligibleAfterUtc);

public sealed record GcDryRunReport(
    DateTimeOffset EvaluatedAtUtc,
    IReadOnlyList<GcDryRunCandidate> Eligible,
    IReadOnlyList<GcDryRunBlockedItem> Blocked,
    long TotalLogicalReclaimableBytes,
    bool PhysicalReclamationClaimed);

public sealed record GcResourceExecutionResult(
    Guid ResourceId,
    ResourceStatus FinalStatus,
    bool Completed,
    bool SkippedInProgress,
    bool ValidationFailed,
    int VerifiedObjectsDeletedCount,
    int ExpectedObjectsClearedCount,
    int FailedObjectsCount,
    long LogicalReclaimedBytes,
    long? PhysicalReclaimedBytes,
    bool PhysicalReclamationVerified,
    int DeleteMarkersObserved,
    string? ErrorDetail);

public sealed record GcExecutionReport(
    DateTimeOffset ExecutedAtUtc,
    int ClaimedCount,
    int CompletedCount,
    int PartialOrFailedCount,
    int SkippedInProgressCount,
    int SkippedNotEligibleCount,
    int ExhaustedRetrySkippedCount,
    long TotalLogicalReclaimedBytes,
    long? PhysicalReclaimedBytes,
    bool PhysicalReclamationVerified,
    int TotalDeleteMarkersObserved,
    IReadOnlyList<GcResourceExecutionResult> Items);

// Quản lý quá trình thu hồi vật lý: xóa object trên S3 cho các Resource đủ điều kiện GC
// và chuyển trạng thái trong Database sang Deleted.
//
// Các nguyên tắc an toàn bắt buộc (Safety Invariants):
//   1. Kill-switch kép: bắt buộc bật cả Lifecycle:PhysicalDeleteEnabled và ObjectStorage:DeleteEnabled.
//   2. Lease chống đụng độ: ActiveGcResourceTracker ngăn chạy GC và retry đồng thời trên cùng ResourceId.
//   3. Quy trình 3 pha (tuyệt đối KHÔNG giữ DB lock trong lúc gọi I/O sang S3):
//        Pha 1 - Claim           : lock Resource -> recheck điều kiện + validate boundary/prefix
//                                  -> chuyển Resource = Deleting, object = DeletePending -> Commit.
//        Pha 2 - External Delete : xóa từng object trên S3 (khi retry thì HEAD trước/sau)
//                                  -> conditional update DeletePending -> Deleted (mỗi object chỉ đếm 1 lần).
//        Pha 3 - Finalize        : lock Resource -> chỉ đánh Deleted khi 100% object đã Deleted & failedCount == 0;
//                                  ngược lại giữ Deleting để retry.
//   4. Chỉ báo cáo dung lượng logic (LogicalReclaimedBytes); PhysicalReclamationVerified luôn là false.
public sealed class ResourceGarbageCollectionService(
    ResourceLabDbContext db,
    ResourceRegistryService registry,
    IObjectStorageAdapter storage,
    ObjectStorageBoundaryGuard boundaryGuard,
    ObjectKeyBuilder keyBuilder,
    ActiveGcResourceTracker tracker,
    IOptions<LifecycleOptions> options,
    TimeProvider timeProvider,
    ILogger<ResourceGarbageCollectionService> logger)
{
    private readonly LifecycleOptions _options = options.Value;

    private sealed record DeleteObjectTarget(
        Guid ObjectId,
        string ObjectKey,
        long SizeBytes,
        string? OutputHash);

    private sealed record ClaimedResourceBatch(
        bool Claimed,
        bool SkippedNotEligible,
        bool ValidationFailed,
        bool ExhaustedRetrySkipped,
        ResourceStatus CurrentStatus,
        string ExpectedPrefix,
        IReadOnlyList<DeleteObjectTarget> ObjectsToDelete,
        string? ErrorDetail);

    // Xem trước (dry-run, chỉ-đọc) các Resource đủ điều kiện GC và các Resource đang bị chặn.
    // PSEUDOCODE:
    //   Validate cấu hình -> tính limit & failedCutoff = now - FailedGracePeriod
    //   Lọc eligible trực tiếp bằng SQL trước .Take(limit) (tránh resource cũ bị chặn làm đói resource mới)
    //   Lấy thêm các PendingDeletion/Failed còn lại làm danh sách blocked
    //   Load objects cho eligible -> tính LogicalReclaimableBytes
    //   Load attachments + active jobs cho blocked -> chấm lý do chặn thuần in-memory (không ghi SQL)
    //   Trả GcDryRunReport (PhysicalReclamationClaimed = false).
    public async Task<GcDryRunReport> PreviewEligibleForGcAsync(
        int? maxCount = null,
        CancellationToken ct = default)
    {
        _options.Validate();

        var limit = Math.Clamp(maxCount ?? _options.DeleteBatchSize, 1, 500);
        var now = timeProvider.GetUtcNow();
        var failedCutoff = now - _options.FailedGracePeriod;

        // REV-5B-02: Filter eligible candidates in SQL before .Take(limit) so older blocked resources cannot starve eligible ones.
        var eligibleResources = await BuildEligibleResourcesQuery(now, failedCutoff)
            .OrderBy(r => r.UpdatedAtUtc)
            .Take(limit)
            .ToListAsync(ct);

        var eligibleIds = eligibleResources.Select(r => r.Id).ToHashSet();

        var blockedResources = await db.Resources
            .AsNoTracking()
            .Where(r => (r.Status == ResourceStatus.PendingDeletion || r.Status == ResourceStatus.Failed) &&
                        !eligibleIds.Contains(r.Id))
            .OrderBy(r => r.UpdatedAtUtc)
            .Take(limit)
            .ToListAsync(ct);

        if (eligibleResources.Count == 0 && blockedResources.Count == 0)
        {
            return new GcDryRunReport(now, [], [], 0, PhysicalReclamationClaimed: false);
        }

        var eligibleObjectsByResource = eligibleIds.Count == 0
            ? new Dictionary<Guid, List<ResourceObject>>()
            : (await db.ResourceObjects
                .AsNoTracking()
                .Where(o => eligibleIds.Contains(o.ResourceId) && o.Status != ResourceObjectStatus.Deleted)
                .ToListAsync(ct))
                .GroupBy(o => o.ResourceId)
                .ToDictionary(g => g.Key, g => g.ToList());

        var blockedIds = blockedResources.Select(r => r.Id).ToList();
        var blockedAttachmentsByResource = blockedIds.Count == 0
            ? new Dictionary<Guid, List<ResourceAttachment>>()
            : (await db.Attachments
                .AsNoTracking()
                .Where(a => blockedIds.Contains(a.ResourceId))
                .ToListAsync(ct))
                .GroupBy(a => a.ResourceId)
                .ToDictionary(g => g.Key, g => g.ToList());

        var blockedJobsByResource = blockedIds.Count == 0
            ? new Dictionary<Guid, int>()
            : (await db.ResourceJobs
                .AsNoTracking()
                .Where(j => j.ResourceId.HasValue &&
                            blockedIds.Contains(j.ResourceId.Value) &&
                            (j.Status == ResourceJobStatus.Queued || j.Status == ResourceJobStatus.Running))
                .GroupBy(j => j.ResourceId!.Value)
                .Select(g => new { ResourceId = g.Key, Count = g.Count() })
                .ToListAsync(ct))
                .ToDictionary(x => x.ResourceId, x => x.Count);

        var eligible = new List<GcDryRunCandidate>(eligibleResources.Count);
        foreach (var resource in eligibleResources)
        {
            var objs = eligibleObjectsByResource.GetValueOrDefault(resource.Id) ?? [];
            var storedOrVerified = objs.Where(IsCountableStoredObject).ToList();
            var expectedOnlyCount = objs.Count - storedOrVerified.Count;
            var logicalBytes = storedOrVerified.Sum(o => o.SizeBytes);

            eligible.Add(new GcDryRunCandidate(
                resource.Id,
                resource.OwnerModule,
                resource.OwnerScope,
                resource.ResourceType,
                resource.Status,
                storedOrVerified.Count,
                expectedOnlyCount,
                logicalBytes));
        }

        var blocked = new List<GcDryRunBlockedItem>(blockedResources.Count);
        foreach (var resource in blockedResources)
        {
            var attachments = blockedAttachmentsByResource.GetValueOrDefault(resource.Id) ?? [];
            var activeJobs = blockedJobsByResource.GetValueOrDefault(resource.Id);

            // Evaluate retention expiry purely in-memory; never mutate SQL during dry-run.
            var (blockReason, eligibleAfter) = EvaluateEligibilityInMemory(resource, attachments, activeJobs, now);
            if (blockReason != GcBlockReason.None)
            {
                blocked.Add(new GcDryRunBlockedItem(resource.Id, resource.Status, blockReason, eligibleAfter));
            }
        }

        return new GcDryRunReport(
            now,
            eligible,
            blocked,
            eligible.Sum(c => c.LogicalReclaimableBytes),
            PhysicalReclamationClaimed: false);
    }

    // Chạy GC: xóa file vật lý trên S3 và cập nhật trạng thái Resource sang Deleted.
    // PSEUDOCODE:
    //   EnsurePhysicalDeleteAuthorized() -> lọc candidateIds đủ điều kiện trong SQL trước .Take(batchLimit)
    //   Với mỗi resourceId:
    //     TryAcquire lease -> bận thì bỏ qua (SkippedInProgress)
    //     TryClaimEligibleResourceAsync -> không đủ điều kiện (SkippedNotEligible) / sai boundary (ValidationFailed)
    //     ExecuteExternalDeleteAndFinalizeAsync(verifyWithHead: false) -> cộng dồn Completed / PartialOrFailed
    //     Finally: Release lease
    //   Trả GcExecutionReport.
    public async Task<GcExecutionReport> RunGarbageCollectionAsync(
        int? maxBatchSize = null,
        CancellationToken ct = default)
    {
        EnsurePhysicalDeleteAuthorized();

        var batchLimit = Math.Clamp(maxBatchSize ?? _options.DeleteBatchSize, 1, _options.DeleteBatchSize);
        var now = timeProvider.GetUtcNow();
        var failedCutoff = now - _options.FailedGracePeriod;

        // REV-5B-02: Filter eligible candidates in SQL before .Take(batchLimit) so blocked resources never starve eligible ones.
        var candidateIds = await BuildEligibleResourcesQuery(now, failedCutoff)
            .OrderBy(r => r.UpdatedAtUtc)
            .Take(batchLimit)
            .Select(r => r.Id)
            .ToListAsync(ct);

        var items = new List<GcResourceExecutionResult>();
        var claimedCount = 0;
        var completedCount = 0;
        var partialOrFailedCount = 0;
        var skippedInProgressCount = 0;
        var skippedNotEligibleCount = 0;

        foreach (var resourceId in candidateIds)
        {
            if (!tracker.TryAcquire(resourceId, out var leaseToken))
            {
                skippedInProgressCount++;
                items.Add(new GcResourceExecutionResult(
                    resourceId,
                    ResourceStatus.PendingDeletion,
                    Completed: false,
                    SkippedInProgress: true,
                    ValidationFailed: false,
                    0, 0, 0, 0,
                    PhysicalReclaimedBytes: null,
                    PhysicalReclamationVerified: false,
                    0,
                    "Skipped: concurrent GC or retry already owns this ResourceId."));
                continue;
            }

            try
            {
                var claim = await TryClaimEligibleResourceAsync(resourceId, ct);
                if (claim.SkippedNotEligible)
                {
                    skippedNotEligibleCount++;
                    continue;
                }

                if (claim.ValidationFailed)
                {
                    partialOrFailedCount++;
                    items.Add(new GcResourceExecutionResult(
                        resourceId,
                        claim.CurrentStatus,
                        Completed: false,
                        SkippedInProgress: false,
                        ValidationFailed: true,
                        0, 0, 0, 0,
                        PhysicalReclaimedBytes: null,
                        PhysicalReclamationVerified: false,
                        0,
                        claim.ErrorDetail));
                    continue;
                }

                if (!claim.Claimed)
                {
                    continue;
                }

                claimedCount++;
                var execResult = await ExecuteExternalDeleteAndFinalizeAsync(
                    resourceId,
                    claim.ExpectedPrefix,
                    claim.ObjectsToDelete,
                    verifyWithHead: false,
                    ct);
                items.Add(execResult);

                if (execResult.Completed)
                {
                    completedCount++;
                }
                else
                {
                    partialOrFailedCount++;
                }
            }
            finally
            {
                tracker.Release(resourceId, leaseToken);
            }
        }

        return new GcExecutionReport(
            now,
            claimedCount,
            completedCount,
            partialOrFailedCount,
            skippedInProgressCount,
            skippedNotEligibleCount,
            ExhaustedRetrySkippedCount: 0,
            items.Sum(i => i.LogicalReclaimedBytes),
            PhysicalReclaimedBytes: null,
            PhysicalReclamationVerified: false,
            items.Sum(i => i.DeleteMarkersObserved),
            items);
    }

    // Chạy lại (retry) các Resource đang kẹt ở trạng thái Deleting (do lỗi xóa/thiếu file ở lần chạy trước).
    // PSEUDOCODE:
    //   EnsurePhysicalDeleteAuthorized()
    //   Đếm số Resource đã chạm trần MaxDeleteRetries (trừ khi forceRetryMaxed == true)
    //   Lọc deletingIds còn lượt retry trong SQL trước .Take(batchLimit)
    //   Với mỗi resourceId:
    //     TryAcquire lease -> bận thì bỏ qua (SkippedInProgress)
    //     TryPrepareDeletingRetryAsync -> tăng DeleteAttemptCount, đặt lại DeletePending
    //     ExecuteExternalDeleteAndFinalizeAsync(verifyWithHead: true) -> HEAD trước/sau để tránh xóa thừa & xác nhận 404
    //     Finally: Release lease
    //   Trả GcExecutionReport.
    public async Task<GcExecutionReport> RetryDeletingResourcesAsync(
        bool forceRetryMaxed = false,
        int? maxBatchSize = null,
        CancellationToken ct = default)
    {
        EnsurePhysicalDeleteAuthorized();

        var batchLimit = Math.Clamp(maxBatchSize ?? _options.DeleteBatchSize, 1, _options.DeleteBatchSize);
        var now = timeProvider.GetUtcNow();

        // REV-5B-02: Filter retryable resources in SQL before .Take(batchLimit) so exhausted resources never starve retryable ones.
        var exhaustedRetrySkippedCount = forceRetryMaxed
            ? 0
            : await db.Resources
                .AsNoTracking()
                .CountAsync(r => r.Status == ResourceStatus.Deleting && r.DeleteAttemptCount >= _options.MaxDeleteRetries, ct);

        var deletingIds = await db.Resources
            .AsNoTracking()
            .Where(r => r.Status == ResourceStatus.Deleting &&
                        (forceRetryMaxed || r.DeleteAttemptCount < _options.MaxDeleteRetries))
            .OrderBy(r => r.UpdatedAtUtc)
            .Take(batchLimit)
            .Select(r => r.Id)
            .ToListAsync(ct);

        var items = new List<GcResourceExecutionResult>();
        var claimedCount = 0;
        var completedCount = 0;
        var partialOrFailedCount = 0;
        var skippedInProgressCount = 0;
        var skippedNotEligibleCount = 0;

        foreach (var resourceId in deletingIds)
        {
            if (!tracker.TryAcquire(resourceId, out var leaseToken))
            {
                skippedInProgressCount++;
                items.Add(new GcResourceExecutionResult(
                    resourceId,
                    ResourceStatus.Deleting,
                    Completed: false,
                    SkippedInProgress: true,
                    ValidationFailed: false,
                    0, 0, 0, 0,
                    PhysicalReclaimedBytes: null,
                    PhysicalReclamationVerified: false,
                    0,
                    "Skipped: concurrent GC or retry already owns this ResourceId."));
                continue;
            }

            try
            {
                var claim = await TryPrepareDeletingRetryAsync(resourceId, forceRetryMaxed, ct);
                if (claim.ExhaustedRetrySkipped)
                {
                    exhaustedRetrySkippedCount++;
                    continue;
                }

                if (claim.SkippedNotEligible)
                {
                    skippedNotEligibleCount++;
                    continue;
                }

                if (claim.ValidationFailed)
                {
                    partialOrFailedCount++;
                    items.Add(new GcResourceExecutionResult(
                        resourceId,
                        claim.CurrentStatus,
                        Completed: false,
                        SkippedInProgress: false,
                        ValidationFailed: true,
                        0, 0, 0, 0,
                        PhysicalReclaimedBytes: null,
                        PhysicalReclamationVerified: false,
                        0,
                        claim.ErrorDetail));
                    continue;
                }

                if (!claim.Claimed)
                {
                    continue;
                }

                claimedCount++;
                var execResult = await ExecuteExternalDeleteAndFinalizeAsync(
                    resourceId,
                    claim.ExpectedPrefix,
                    claim.ObjectsToDelete,
                    verifyWithHead: true,
                    ct);
                items.Add(execResult);

                if (execResult.Completed)
                {
                    completedCount++;
                }
                else
                {
                    partialOrFailedCount++;
                }
            }
            finally
            {
                tracker.Release(resourceId, leaseToken);
            }
        }

        return new GcExecutionReport(
            now,
            claimedCount,
            completedCount,
            partialOrFailedCount,
            skippedInProgressCount,
            skippedNotEligibleCount,
            exhaustedRetrySkippedCount,
            items.Sum(i => i.LogicalReclaimedBytes),
            PhysicalReclaimedBytes: null,
            PhysicalReclamationVerified: false,
            items.Sum(i => i.DeleteMarkersObserved),
            items);
    }

    // Validate cấu hình và kiểm tra kill-switch kép (Lifecycle:PhysicalDeleteEnabled + ObjectStorage:DeleteEnabled).
    private void EnsurePhysicalDeleteAuthorized()
    {
        _options.Validate();

        if (!_options.PhysicalDeleteEnabled)
        {
            throw new InvalidOperationException(
                "Physical deletion is disabled (Lifecycle:PhysicalDeleteEnabled is false).");
        }

        if (!boundaryGuard.DeleteEnabled)
        {
            throw new InvalidOperationException(
                "Physical deletion is disabled (ObjectStorage:DeleteEnabled is false).");
        }
    }

    // Pha 1 (GC lần đầu): lock Resource, recheck điều kiện & boundary/prefix rồi claim sang Deleting.
    // PSEUDOCODE:
    //   Mở tx ReadCommitted -> LockResourceByIdAsync (null -> SkippedNotEligible)
    //   Load fresh attachments -> materialize SoftDeleted hết hạn -> đếm activeJobs
    //   EvaluateEligibilityInMemory -> nếu còn bị chặn thì Commit phần hết hạn (nếu có) / Rollback -> SkippedNotEligible
    //   Load fresh objects -> ValidateInventoryAndBoundary (lỗi -> lưu LastDeleteError, trả ValidationFailed)
    //   Đặt Resource = Deleting, DeleteAttemptCount += 1, objects chưa xóa = DeletePending -> Commit & trả targets.
    private async Task<ClaimedResourceBatch> TryClaimEligibleResourceAsync(Guid resourceId, CancellationToken ct)
    {
        // 1. Lock Resource và đọc lại trạng thái tham chiếu, retention/job.
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var resource = await registry.LockResourceByIdAsync(resourceId, ct);
        if (resource is null)
        {
            await tx.RollbackAsync(ct);
            return new ClaimedResourceBatch(false, true, false, false, ResourceStatus.Deleted, string.Empty, [], null);
        }

        var now = timeProvider.GetUtcNow();
        var attachments = await LoadFreshAttachmentsLockedAsync(resource.Id, ct);
        var expiredReleased = MaterializeExpiredSoftDeleted(attachments, now);

        var activeJobs = await db.ResourceJobs
            .AsNoTracking()
            .CountAsync(j => j.ResourceId == resource.Id &&
                             (j.Status == ResourceJobStatus.Queued || j.Status == ResourceJobStatus.Running), ct);

        // 2. Recheck eligibility.
        var (blockReason, _) = EvaluateEligibilityInMemory(resource, attachments, activeJobs, now);
        if (blockReason != GcBlockReason.None)
        {
            if (expiredReleased > 0)
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
            else
            {
                await tx.RollbackAsync(ct);
            }

            return new ClaimedResourceBatch(false, true, false, false, resource.Status, string.Empty, [], null);
        }

        // 3. Xác thực inventory và storage boundary.
        var objects = await LoadFreshObjectsLockedAsync(resource.Id, ct);
        var nonDeleted = objects.Where(o => o.Status != ResourceObjectStatus.Deleted).ToList();

        var (isValid, expectedPrefix, validationError) = ValidateInventoryAndBoundary(resource, nonDeleted);
        if (!isValid)
        {
            resource.LastDeleteError = TruncateError(validationError);
            resource.UpdatedAtUtc = now;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new ClaimedResourceBatch(false, false, true, false, resource.Status, expectedPrefix, [], validationError);
        }

        // 4. Ghi Resource Deleting, object DeletePending, commit claim trước external DELETE.
        resource.Status = ResourceStatus.Deleting;
        resource.DeleteClaimedAtUtc = now;
        resource.DeleteAttemptCount += 1;
        resource.LastDeleteError = null;
        resource.UpdatedAtUtc = now;

        foreach (var obj in nonDeleted)
        {
            obj.Status = ResourceObjectStatus.DeletePending;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var targets = nonDeleted
            .Select(o => new DeleteObjectTarget(o.Id, o.ObjectKey, o.SizeBytes, o.OutputHash))
            .ToList();

        return new ClaimedResourceBatch(true, false, false, false, ResourceStatus.Deleting, expectedPrefix, targets, null);
    }

    // Pha 1 (Retry): lock Resource đang Deleting, kiểm tra MaxDeleteRetries & boundary/prefix rồi chuẩn bị retry.
    // PSEUDOCODE:
    //   Mở tx ReadCommitted -> LockResourceByIdAsync (null hoặc != Deleting -> SkippedNotEligible)
    //   IF !forceRetryMaxed && DeleteAttemptCount >= MaxDeleteRetries -> Rollback & ExhaustedRetrySkipped
    //   Load fresh objects -> ValidateInventoryAndBoundary (lỗi -> lưu LastDeleteError, trả ValidationFailed)
    //   Tăng DeleteAttemptCount, xóa LastDeleteError, đặt lại objects chưa xóa = DeletePending -> Commit & trả targets.
    private async Task<ClaimedResourceBatch> TryPrepareDeletingRetryAsync(
        Guid resourceId,
        bool forceRetryMaxed,
        CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var resource = await registry.LockResourceByIdAsync(resourceId, ct);
        if (resource is null || resource.Status != ResourceStatus.Deleting)
        {
            await tx.RollbackAsync(ct);
            return new ClaimedResourceBatch(false, true, false, false, resource?.Status ?? ResourceStatus.Deleted, string.Empty, [], null);
        }

        if (!forceRetryMaxed && resource.DeleteAttemptCount >= _options.MaxDeleteRetries)
        {
            await tx.RollbackAsync(ct);
            return new ClaimedResourceBatch(false, false, false, true, resource.Status, string.Empty, [], "MaxDeleteRetries reached.");
        }

        var now = timeProvider.GetUtcNow();
        var objects = await LoadFreshObjectsLockedAsync(resource.Id, ct);
        var nonDeleted = objects.Where(o => o.Status != ResourceObjectStatus.Deleted).ToList();

        var (isValid, expectedPrefix, validationError) = ValidateInventoryAndBoundary(resource, nonDeleted);
        if (!isValid)
        {
            resource.LastDeleteError = TruncateError(validationError);
            resource.UpdatedAtUtc = now;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new ClaimedResourceBatch(false, false, true, false, resource.Status, expectedPrefix, [], validationError);
        }

        resource.DeleteAttemptCount += 1;
        resource.LastDeleteError = null;
        resource.UpdatedAtUtc = now;

        foreach (var obj in nonDeleted)
        {
            obj.Status = ResourceObjectStatus.DeletePending;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var targets = nonDeleted
            .Select(o => new DeleteObjectTarget(o.Id, o.ObjectKey, o.SizeBytes, o.OutputHash))
            .ToList();

        return new ClaimedResourceBatch(true, false, false, false, ResourceStatus.Deleting, expectedPrefix, targets, null);
    }

    // Pha 2 & 3: xóa từng object trên S3 rồi lock Resource để chốt trạng thái Deleted (hoặc giữ Deleting để retry).
    // PSEUDOCODE:
    //   Với mỗi target:
    //     Kiểm tra prefix khớp expectedPrefix & boundaryGuard.EnsureDeleteAllowed
    //     IF verifyWithHead (chế độ retry):
    //       HEAD trước -> còn tồn tại thì DELETE (check 2xx) -> HEAD lại phải là null (404)
    //     ELSE:
    //       DELETE trực tiếp (check 2xx)
    //     Conditional Update (chỉ khi Status == DeletePending) -> Deleted; affected == 1 mới cộng metric (chống đếm trùng)
    //     Lỗi -> tăng failedCount, best-effort ghi LastDeleteError lên object
    //   Finalize dưới row-lock:
    //     IF remainingNonDeleted == 0 && failedCount == 0 -> Resource = Deleted, Commit (Completed = true)
    //     ELSE -> giữ Resource = Deleting, cập nhật LastDeleteError, Commit (Completed = false).
    private async Task<GcResourceExecutionResult> ExecuteExternalDeleteAndFinalizeAsync(
        Guid resourceId,
        string expectedPrefix,
        IReadOnlyList<DeleteObjectTarget> targets,
        bool verifyWithHead,
        CancellationToken ct)
    {
        var verifiedDeleted = 0;
        var expectedCleared = 0;
        var failedCount = 0;
        long logicalReclaimedBytes = 0;
        var deleteMarkersObserved = 0;
        string? lastError = null;

        foreach (var target in targets)
        {
            // 1. Kiểm tra boundary/prefix và thực hiện xóa từng object.
            //    Lần đầu (verifyWithHead = false): DELETE trực tiếp, thành công khi 2xx, không HEAD verify.
            //    Retry (verifyWithHead = true): HEAD trước; nếu còn tồn tại thì DELETE rồi HEAD lại.
            //    403/timeout không phải là xác nhận 404.
            try
            {
                if (!target.ObjectKey.StartsWith(expectedPrefix, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"ObjectKey '{target.ObjectKey}' does not match expected resource prefix '{expectedPrefix}'.");
                }

                boundaryGuard.EnsureDeleteAllowed(target.ObjectKey);

                string? observedDeleteMarker = null;

                if (verifyWithHead)
                {
                    // REV-5B-01: Pre-check via HEAD; 403/timeout throws and stays DeletePending. Only confirmed 404 reconciles without DELETE.
                    var preHead = await storage.HeadObjectAsync(target.ObjectKey, ct);
                    if (preHead is not null)
                    {
                        var delResult = await storage.DeleteObjectAsync(target.ObjectKey, ct);
                        if (delResult.StatusCode < 200 || delResult.StatusCode >= 300)
                        {
                            throw new InvalidOperationException(
                                $"Storage DELETE returned non-2xx status {delResult.StatusCode} for '{target.ObjectKey}'.");
                        }

                        observedDeleteMarker = delResult.DeleteMarker;

                        var postHead = await storage.HeadObjectAsync(target.ObjectKey, ct);
                        if (postHead is not null)
                        {
                            throw new InvalidOperationException(
                                $"Post-DELETE HEAD verification still sees '{target.ObjectKey}' on storage.");
                        }
                    }
                }
                else
                {
                    var delResult = await storage.DeleteObjectAsync(target.ObjectKey, ct);
                    if (delResult.StatusCode < 200 || delResult.StatusCode >= 300)
                    {
                        throw new InvalidOperationException(
                            $"Storage DELETE returned non-2xx status {delResult.StatusCode} for '{target.ObjectKey}'.");
                    }

                    observedDeleteMarker = delResult.DeleteMarker;
                }

                // 2. Ghi tiến độ từng object bằng conditional update; lỗi trong vòng lặp được catch bên dưới
                //    để tăng failedCount và best-effort ghi LastDeleteError lên object.
                var deleteNow = timeProvider.GetUtcNow();

                // Conditional update guarantees each object is counted at most once across retries.
                var affected = await db.ResourceObjects
                    .Where(o => o.Id == target.ObjectId &&
                                o.ResourceId == resourceId &&
                                o.Status == ResourceObjectStatus.DeletePending)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(o => o.Status, ResourceObjectStatus.Deleted)
                        .SetProperty(o => o.DeletedAtUtc, deleteNow)
                        .SetProperty(o => o.DeleteMarker, observedDeleteMarker)
                        .SetProperty(o => o.LastDeleteError, (string?)null), ct);

                if (affected == 1)
                {
                    if (!string.IsNullOrWhiteSpace(observedDeleteMarker))
                    {
                        deleteMarkersObserved++;
                    }

                    if (target.SizeBytes > 0 && !string.IsNullOrWhiteSpace(target.OutputHash))
                    {
                        verifiedDeleted++;
                        logicalReclaimedBytes += target.SizeBytes;
                    }
                    else
                    {
                        expectedCleared++;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failedCount++;
                lastError = ex.Message;
                logger.LogWarning(ex, "Failed to delete S3 object '{ObjectKey}' for Resource {ResourceId}.", target.ObjectKey, resourceId);

                try
                {
                    var err = TruncateError(ex.Message, 1000);
                    await db.ResourceObjects
                        .Where(o => o.Id == target.ObjectId &&
                                    o.ResourceId == resourceId &&
                                    o.Status != ResourceObjectStatus.Deleted)
                        .ExecuteUpdateAsync(s => s.SetProperty(o => o.LastDeleteError, err), CancellationToken.None);
                }
                catch
                {
                    // Best-effort per-object error recording; Resource remains Deleting for retry.
                }
            }
        }

        // 3. Finalize dưới lock: chỉ chuyển Resource sang Deleted khi toàn bộ inventory object đã Deleted
        //    và lần thực thi này không có lỗi; nếu chưa hoàn tất thì giữ Deleting để retry.
        // Finalize Resource under row-lock only when 100% of inventory objects are Deleted.
        await using var finalTx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var locked = await registry.LockResourceByIdAsync(resourceId, ct);
        if (locked is null)
        {
            await finalTx.RollbackAsync(ct);
            return new GcResourceExecutionResult(
                resourceId,
                ResourceStatus.Deleted,
                Completed: false,
                SkippedInProgress: false,
                ValidationFailed: false,
                verifiedDeleted,
                expectedCleared,
                failedCount,
                logicalReclaimedBytes,
                PhysicalReclaimedBytes: null,
                PhysicalReclamationVerified: false,
                deleteMarkersObserved,
                lastError ?? "Resource disappeared before finalization.");
        }

        if (locked.Status != ResourceStatus.Deleting)
        {
            await finalTx.RollbackAsync(ct);
            return new GcResourceExecutionResult(
                resourceId,
                locked.Status,
                Completed: false,
                SkippedInProgress: false,
                ValidationFailed: false,
                verifiedDeleted,
                expectedCleared,
                failedCount,
                logicalReclaimedBytes,
                PhysicalReclaimedBytes: null,
                PhysicalReclamationVerified: false,
                deleteMarkersObserved,
                $"Unexpected Resource status '{locked.Status}' during finalization.");
        }

        var remainingNonDeleted = await db.ResourceObjects
            .AsNoTracking()
            .CountAsync(o => o.ResourceId == resourceId && o.Status != ResourceObjectStatus.Deleted, ct);

        var finalNow = timeProvider.GetUtcNow();
        if (remainingNonDeleted == 0 && failedCount == 0)
        {
            // Terminal GC finalization clears audio metadata while keeping soft-deleted metadata intact.
            if (locked.ResourceType == ResourceObjectType.Audios)
            {
                await db.ResourceObjects
                    .Where(o => o.ResourceId == resourceId && o.Status == ResourceObjectStatus.Deleted)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(o => o.DurationSeconds, (double?)null)
                        .SetProperty(o => o.AudioMetadataJson, (string?)null), ct);
            }

            locked.Status = ResourceStatus.Deleted;
            locked.DeletedAtUtc = finalNow;
            locked.LastDeleteError = null;
            locked.UpdatedAtUtc = finalNow;
            await db.SaveChangesAsync(ct);
            await finalTx.CommitAsync(ct);

            return new GcResourceExecutionResult(
                resourceId,
                ResourceStatus.Deleted,
                Completed: true,
                SkippedInProgress: false,
                ValidationFailed: false,
                verifiedDeleted,
                expectedCleared,
                failedCount,
                logicalReclaimedBytes,
                PhysicalReclaimedBytes: null,
                PhysicalReclamationVerified: false,
                deleteMarkersObserved,
                null);
        }

        var pendingDetail = lastError ?? $"{remainingNonDeleted} inventory object(s) not yet Deleted.";
        locked.LastDeleteError = TruncateError(pendingDetail);
        locked.UpdatedAtUtc = finalNow;
        await db.SaveChangesAsync(ct);
        await finalTx.CommitAsync(ct);

        return new GcResourceExecutionResult(
            resourceId,
            ResourceStatus.Deleting,
            Completed: false,
            SkippedInProgress: false,
            ValidationFailed: false,
            verifiedDeleted,
            expectedCleared,
            failedCount,
            logicalReclaimedBytes,
            PhysicalReclaimedBytes: null,
            PhysicalReclamationVerified: false,
            deleteMarkersObserved,
            pendingDetail);
    }

    // Xây query SQL lọc Resource đủ điều kiện GC (PendingDeletion hoặc Failed quá FailedGracePeriod, không Hold, không Attachment Active/Retained, không Job Queued/Running).
    private IQueryable<Resource> BuildEligibleResourcesQuery(DateTimeOffset now, DateTimeOffset failedCutoff) =>
        db.Resources
            .AsNoTracking()
            .Where(r =>
                (r.Status == ResourceStatus.PendingDeletion ||
                 (r.Status == ResourceStatus.Failed && r.UpdatedAtUtc <= failedCutoff)) &&
                !(r.IsOnHold && (r.HoldUntilUtc == null || r.HoldUntilUtc > now)) &&
                !db.Attachments.Any(a => a.ResourceId == r.Id &&
                    (a.Status == ResourceAttachmentStatus.Active ||
                     (a.Status == ResourceAttachmentStatus.SoftDeleted &&
                      (a.RetainUntilUtc == null || a.RetainUntilUtc > now)))) &&
                !db.ResourceJobs.Any(j => j.ResourceId == r.Id &&
                    (j.Status == ResourceJobStatus.Queued || j.Status == ResourceJobStatus.Running)));

    // Xác thực prefix chuẩn và quyền xóa qua boundaryGuard cho toàn bộ object chưa bị Deleted của Resource.
    private (bool IsValid, string ExpectedPrefix, string? Error) ValidateInventoryAndBoundary(
        Resource resource,
        IReadOnlyList<ResourceObject> nonDeletedObjects)
    {
        string expectedPrefix;
        try
        {
            expectedPrefix = keyBuilder.BuildResourcePrefix(
                resource.OwnerModule,
                resource.OwnerScope,
                resource.ResourceType,
                resource.Id);
        }
        catch (Exception ex)
        {
            return (false, string.Empty, $"InventoryBoundaryValidationFailed: invalid resource identity prefix ({ex.Message}).");
        }

        foreach (var obj in nonDeletedObjects)
        {
            if (obj.ResourceId != resource.Id)
            {
                return (false, expectedPrefix,
                    $"InventoryBoundaryValidationFailed: ResourceObject '{obj.Id}' belongs to '{obj.ResourceId}', not '{resource.Id}'.");
            }

            try
            {
                boundaryGuard.EnsureDeleteAllowed(obj.ObjectKey);
            }
            catch (Exception ex)
            {
                return (false, expectedPrefix,
                    $"InventoryBoundaryValidationFailed: key '{obj.ObjectKey}' rejected by boundary guard ({ex.Message}).");
            }

            if (!obj.ObjectKey.StartsWith(expectedPrefix, StringComparison.Ordinal))
            {
                return (false, expectedPrefix,
                    $"InventoryBoundaryValidationFailed: key '{obj.ObjectKey}' does not match resource prefix '{expectedPrefix}'.");
            }
        }

        return (true, expectedPrefix, null);
    }

    // Đánh giá 6 guard điều kiện GC theo thứ tự ưu tiên thuần in-memory (không sửa SQL).
    private (GcBlockReason Reason, DateTimeOffset? EligibleAfter) EvaluateEligibilityInMemory(
        Resource resource,
        IReadOnlyList<ResourceAttachment> attachments,
        int activeJobCount,
        DateTimeOffset now)
    {
        if (resource.Status is not (ResourceStatus.PendingDeletion or ResourceStatus.Failed))
        {
            return (GcBlockReason.StatusNotEligible, null);
        }

        if (attachments.Any(a => a.Status == ResourceAttachmentStatus.Active))
        {
            return (GcBlockReason.HasActiveReferences, null);
        }

        var retainedSoftDeleted = attachments
            .Where(a => a.Status == ResourceAttachmentStatus.SoftDeleted &&
                        (!a.RetainUntilUtc.HasValue || a.RetainUntilUtc.Value > now))
            .ToList();

        if (retainedSoftDeleted.Count > 0)
        {
            return (GcBlockReason.HasRetainedReferences, retainedSoftDeleted.Max(a => a.RetainUntilUtc));
        }

        if (resource.IsOnHold && (!resource.HoldUntilUtc.HasValue || resource.HoldUntilUtc.Value > now))
        {
            return (GcBlockReason.OnHold, resource.HoldUntilUtc);
        }

        if (activeJobCount > 0)
        {
            return (GcBlockReason.HasConflictingJob, null);
        }

        if (resource.Status == ResourceStatus.Failed)
        {
            var eligibleAfter = resource.UpdatedAtUtc + _options.FailedGracePeriod;
            if (now < eligibleAfter)
            {
                return (GcBlockReason.FailedGracePeriodNotElapsed, eligibleAfter);
            }
        }

        return (GcBlockReason.None, null);
    }

    // Object được tính là dữ liệu đã lưu có dung lượng logic nếu chưa Deleted, SizeBytes > 0 và có OutputHash.
    private static bool IsCountableStoredObject(ResourceObject obj) =>
        obj.Status != ResourceObjectStatus.Deleted &&
        obj.SizeBytes > 0 &&
        !string.IsNullOrWhiteSpace(obj.OutputHash);

    // Chuyển tại chỗ mọi Attachment SoftDeleted đã quá RetainUntilUtc sang Released và trả về số lượng đã đổi.
    private static int MaterializeExpiredSoftDeleted(List<ResourceAttachment> attachments, DateTimeOffset now)
    {
        var count = 0;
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
                count++;
            }
        }

        return count;
    }

    // Detach các ResourceAttachment cũ trong ChangeTracker rồi load lại bản mới nhất dưới lock.
    private async Task<List<ResourceAttachment>> LoadFreshAttachmentsLockedAsync(Guid resourceId, CancellationToken ct)
    {
        foreach (var entry in db.ChangeTracker.Entries<ResourceAttachment>()
            .Where(e => e.Entity.ResourceId == resourceId)
            .ToList())
        {
            entry.State = EntityState.Detached;
        }

        return await db.Attachments.Where(a => a.ResourceId == resourceId).ToListAsync(ct);
    }

    // Detach các ResourceObject cũ trong ChangeTracker rồi load lại bản mới nhất dưới lock.
    private async Task<List<ResourceObject>> LoadFreshObjectsLockedAsync(Guid resourceId, CancellationToken ct)
    {
        foreach (var entry in db.ChangeTracker.Entries<ResourceObject>()
            .Where(e => e.Entity.ResourceId == resourceId)
            .ToList())
        {
            entry.State = EntityState.Detached;
        }

        return await db.ResourceObjects.Where(o => o.ResourceId == resourceId).ToListAsync(ct);
    }

    // Chuẩn hóa chuỗi lỗi (rỗng -> null) và cắt tối đa maxLength ký tự.
    private static string? TruncateError(string? message, int maxLength = 2000)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        return message.Length <= maxLength ? message : message[..maxLength];
    }
}
