using System.Data;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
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

/*  Bài toán: Database ghi nhận Resource đang Ready, nhưng toàn bộ object bắt buộc (IsRequired)
    trên S3 có thực sự còn đầy đủ không? (Chiều ngược với OrphanDiscoveryService; CÓ ghi DB nếu mất file.)

    Tại sao không thể cứ HEAD lỗi là đánh Unavailable ngay?
    - Lỗi mạng / 403 / 5xx / timeout không phải 404 -> phải trả InconclusiveTransientError, giữ nguyên Ready.
    - Khi xác nhận thiếu file (HEAD == null), phải mở transaction + row-lock và kiểm tra lại Status == Ready
        để tránh ghi đè nếu trạng thái Resource vừa thay đổi đồng thời.

    PSEUDOCODE TỔNG QUAN:
    1. Đọc snapshot Resource (AsNoTracking):
        Không tồn tại -> NotFound
        Status != Ready -> NotReady
    2. Lấy danh sách ObjectKey bắt buộc (IsRequired == true):
        Danh sách rỗng -> InconclusiveTransientError (inventory bất thường, không đánh Unavailable mù)
    3. HEAD từng ObjectKey trên S3:
        Exception (không phải caller cancel) -> InconclusiveTransientError
        HEAD == null -> ghi nhận missingObjectKey và dừng vòng lặp
        Đủ tất cả object -> Available
    4. Có missingObjectKey -> mở transaction ReadCommitted + row-lock để recheck Ready:
        Biến mất trước khi update -> Rollback & NotFound
        Status đã đổi khác Ready  -> Rollback & StatusChangedConcurrently
        Vẫn là Ready              -> cập nhật Status = Unavailable, UnavailableReason, UpdatedAtUtc
                                        -> Commit & MarkedUnavailable*/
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
        // [BƯỚC 1] Đọc snapshot Resource (AsNoTracking).
        var snapshot = await db.Resources
            .AsNoTracking()
            .Where(r => r.Id == resourceId)
            .Select(r => new { r.Id, r.Status })
            .FirstOrDefaultAsync(ct);

        // IF không tìm thấy Resource -> NotFound
        if (snapshot is null)
        {
            return new AvailabilityVerificationResult(
                AvailabilityVerificationOutcome.NotFound,
                resourceId,
                null,
                Detail: "Resource not found.");
        }

        // IF Status != Ready -> NotReady (không kiểm tra S3 cho Resource chưa sẵn sàng / đã rời Ready)
        if (snapshot.Status != ResourceStatus.Ready)
        {
            return new AvailabilityVerificationResult(
                AvailabilityVerificationOutcome.NotReady,
                resourceId,
                snapshot.Status,
                Detail: $"Resource is '{snapshot.Status}', not Ready.");
        }

        // [BƯỚC 2] Lấy danh sách ObjectKey bắt buộc (IsRequired == true) từ inventory.
        var requiredKeys = await db.ResourceObjects
            .AsNoTracking()
            .Where(o => o.ResourceId == resourceId && o.IsRequired)
            .OrderBy(o => o.ObjectKey)
            .Select(o => o.ObjectKey)
            .ToListAsync(ct);

        // IF danh sách rỗng (dữ liệu inventory bất thường) -> InconclusiveTransientError (không đánh Unavailable mù)
        if (requiredKeys.Count == 0)
        {
            return new AvailabilityVerificationResult(
                AvailabilityVerificationOutcome.InconclusiveTransientError,
                resourceId,
                ResourceStatus.Ready,
                Detail: "No required objects found in inventory for Ready resource.");
        }

        // [BƯỚC 3] Kiểm tra từng key trên S3 bằng HeadObjectAsync.
        string? missingObjectKey = null;
        foreach (var key in requiredKeys)
        {
            try
            {
                var head = await storage.HeadObjectAsync(key, ct);
                // IF head == null (404 / không tồn tại) -> ghi nhận missingObjectKey và dừng vòng lặp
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
                // IF exception (không phải caller cancel) -> InconclusiveTransientError
                // 403 / 5xx / timeout must NEVER be treated as 404 object absence.
                logger.LogWarning(ex, "Inconclusive HEAD check for Resource {ResourceId} key '{ObjectKey}'.", resourceId, key);
                return new AvailabilityVerificationResult(
                    AvailabilityVerificationOutcome.InconclusiveTransientError,
                    resourceId,
                    ResourceStatus.Ready,
                    Detail: $"HEAD check inconclusive for '{key}': {ex.Message}");
            }
        }

        // IF không thiếu key nào -> Available
        if (missingObjectKey is null)
        {
            return new AvailabilityVerificationResult(
                AvailabilityVerificationOutcome.Available,
                resourceId,
                ResourceStatus.Ready);
        }

        // [BƯỚC 4] Xác nhận thiếu file -> mở transaction ReadCommitted + row-lock để recheck Ready trước khi đánh Unavailable.
        // Recheck Ready under row-lock before marking Unavailable.
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var locked = await registry.LockResourceByIdAsync(resourceId, ct);

        // IF locked == null (Resource biến mất trước khi update) -> Rollback & NotFound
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

        // IF locked.Status != Ready (trạng thái vừa đổi đồng thời) -> Rollback & StatusChangedConcurrently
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

        // ELSE: vẫn là Ready -> cập nhật Status = Unavailable, UnavailableReason (<= 500 ký tự), UpdatedAtUtc -> Commit & MarkedUnavailable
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

    // Cắt chuỗi tối đa maxLength ký tự (dùng giới hạn UnavailableReason 500 ký tự).
    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
