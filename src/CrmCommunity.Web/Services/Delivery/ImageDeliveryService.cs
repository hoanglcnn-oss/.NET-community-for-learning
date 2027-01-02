using System.Security.Claims;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Services.Delivery;

public enum DeliveryStatus
{
    Ok,
    NotFound,
    Forbidden
}

public sealed record DeliveryResult<T>(DeliveryStatus Status, T? Value = default);

public sealed record DeliveryVariantDto(
    string Role,
    string ObjectKey,
    long SizeBytes,
    string ContentType,
    string? ETag,
    ImageRoleFlags? ImageRoles = null,
    int? Width = null,
    int? Height = null);

public sealed record AttachmentMetaDto(
    Guid AttachmentId,
    string FileName,
    string ContextId,
    string ContextUnit,
    Guid ResourceId,
    long SourceSizeBytes,
    IReadOnlyList<DeliveryVariantDto> Variants);

// Dịch vụ phân phối ảnh (chỉ-đọc): kiểm tra quyền theo đơn vị (IResourceAccessPolicy) và resolve đúng
// object vật lý theo logical role client yêu cầu (thumbnail / feed / full).
//
// PSEUDOCODE TRỌNG TÂM (ResolveAuthorizedObjectAsync):
//   1. role phải thuộc AllowedRoles; load Attachment (Active) có Resource (Ready) -> thiếu thì NotFound.
//   2. Kiểm tra accessPolicy.CanAccessUnit(user, ContextUnit) -> không đủ quyền thì Forbidden.
//   3. Lọc các object đã Verified -> khớp theo bitmask (ImageRoles & requestedFlag) != 0
//      (tuyệt đối không tự fallback lên Full nếu thiếu; chỉ fallback theo tên Role vật lý cho profile Fixed cũ).
public sealed class ImageDeliveryService(
    ResourceLabDbContext db,
    IObjectStorageAdapter storage,
    IResourceAccessPolicy accessPolicy)
{
    private static readonly HashSet<string> AllowedRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "thumbnail",
        "feed",
        "full"
    };

    // Liệt kê tối đa 20 attachment ảnh (Active + Ready) thuộc các đơn vị user được phép truy cập.
    public async Task<IReadOnlyList<AttachmentMetaDto>> ListAccessibleAttachmentsAsync(
        ClaimsPrincipal user,
        CancellationToken ct = default)
    {
        var allowedUnits = accessPolicy.GetAllowedUnits(user);
        if (allowedUnits.Count == 0)
        {
            return [];
        }

        var rows = await db.Attachments
            .AsNoTracking()
            .Include(a => a.Resource)
            .ThenInclude(r => r.Objects)
            .Where(a => a.Status == ResourceAttachmentStatus.Active &&
                        a.Resource.Status == ResourceStatus.Ready &&
                        a.Resource.ResourceType == ResourceObjectType.Images &&
                        allowedUnits.Contains(a.ContextUnit))
            .OrderByDescending(a => a.CreatedAtUtc)
            .Take(20)
            .ToListAsync(ct);

        return rows.Select(MapToDto).ToList();
    }

    // Lấy metadata của 1 attachment ảnh (Active + Ready) sau khi kiểm tra quyền truy cập theo ContextUnit.
    public async Task<DeliveryResult<AttachmentMetaDto>> GetAttachmentMetadataAsync(
        Guid attachmentId,
        ClaimsPrincipal user,
        CancellationToken ct = default)
    {
        var attachment = await db.Attachments
            .AsNoTracking()
            .Include(a => a.Resource)
            .ThenInclude(r => r.Objects)
            .FirstOrDefaultAsync(a => a.Id == attachmentId && a.Status == ResourceAttachmentStatus.Active, ct);

        if (attachment is null || attachment.Resource.Status != ResourceStatus.Ready)
        {
            return new DeliveryResult<AttachmentMetaDto>(DeliveryStatus.NotFound);
        }

        if (!accessPolicy.CanAccessUnit(user, attachment.ContextUnit))
        {
            return new DeliveryResult<AttachmentMetaDto>(DeliveryStatus.Forbidden);
        }

        return new DeliveryResult<AttachmentMetaDto>(DeliveryStatus.Ok, MapToDto(attachment));
    }

    // Mở stream đọc trực tiếp object biến thể ảnh từ Object Storage sau khi xác thực quyền & role.
    public async Task<DeliveryResult<ObjectReadResult>> OpenVariantAsync(
        Guid attachmentId,
        string role,
        ClaimsPrincipal user,
        CancellationToken ct = default)
    {
        var lookup = await ResolveAuthorizedObjectAsync(attachmentId, role, user, ct);
        if (lookup.Status != DeliveryStatus.Ok || lookup.Value is null)
        {
            return new DeliveryResult<ObjectReadResult>(lookup.Status);
        }

        var read = await storage.OpenReadAsync(lookup.Value.ObjectKey, range: null, ct);
        if (read is null)
        {
            return new DeliveryResult<ObjectReadResult>(DeliveryStatus.NotFound);
        }

        return new DeliveryResult<ObjectReadResult>(DeliveryStatus.Ok, read);
    }

    // Sinh presigned URL đọc trực tiếp từ Object Storage sau khi xác thực quyền & role.
    public async Task<DeliveryResult<string>> GetPresignedVariantUrlAsync(
        Guid attachmentId,
        string role,
        ClaimsPrincipal user,
        TimeSpan? ttl = null,
        CancellationToken ct = default)
    {
        var lookup = await ResolveAuthorizedObjectAsync(attachmentId, role, user, ct);
        if (lookup.Status != DeliveryStatus.Ok || lookup.Value is null)
        {
            return new DeliveryResult<string>(lookup.Status);
        }

        var url = storage.GetPresignedReadUrl(lookup.Value.ObjectKey, ttl);
        return new DeliveryResult<string>(DeliveryStatus.Ok, url);
    }

    // Validate role, trạng thái Active/Ready, quyền đơn vị và khớp đúng ResourceObject Verified theo bitmask ImageRoles.
    private async Task<DeliveryResult<ResourceObject>> ResolveAuthorizedObjectAsync(
        Guid attachmentId,
        string role,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(role) || !AllowedRoles.Contains(role.Trim()))
        {
            return new DeliveryResult<ResourceObject>(DeliveryStatus.NotFound);
        }

        var attachment = await db.Attachments
            .AsNoTracking()
            .Include(a => a.Resource)
            .ThenInclude(r => r.Objects)
            .FirstOrDefaultAsync(a => a.Id == attachmentId && a.Status == ResourceAttachmentStatus.Active, ct);

        if (attachment is null || attachment.Resource.Status != ResourceStatus.Ready)
        {
            return new DeliveryResult<ResourceObject>(DeliveryStatus.NotFound);
        }

        if (!accessPolicy.CanAccessUnit(user, attachment.ContextUnit))
        {
            return new DeliveryResult<ResourceObject>(DeliveryStatus.Forbidden);
        }

        var normalizedRole = role.Trim();
        if (!ImageRoleFlagsExtensions.TryParseLogicalRole(normalizedRole, out var requestedFlag))
        {
            return new DeliveryResult<ResourceObject>(DeliveryStatus.NotFound);
        }

        var verifiedObjects = attachment.Resource.Objects
            .Where(o => o.Status == ResourceObjectStatus.Verified)
            .ToList();

        ResourceObject? obj;
        if (verifiedObjects.Any(o => o.ImageRoles.HasValue))
        {
            // Explicit role-coverage resolution (strictly no fallback to Full if missing)
            obj = verifiedObjects.FirstOrDefault(o =>
                o.ImageRoles.HasValue && (o.ImageRoles.Value & requestedFlag) != 0);
        }
        else if (string.Equals(attachment.Resource.ProfileId, ImageProcessingOptions.FixedProfileId, StringComparison.Ordinal) ||
                 string.Equals(attachment.Resource.ProfileId, ImageProcessingOptions.LegacyFixedProfileId, StringComparison.Ordinal))
        {
            // Legacy Fixed compatibility fallback by physical Role (current and pre-normalization IDs)
            obj = verifiedObjects.FirstOrDefault(o =>
                string.Equals(o.Role, normalizedRole, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            obj = null;
        }

        if (obj is null)
        {
            return new DeliveryResult<ResourceObject>(DeliveryStatus.NotFound);
        }

        return new DeliveryResult<ResourceObject>(DeliveryStatus.Ok, obj);
    }

    // Chuyển entity ResourceAttachment sang AttachmentMetaDto (chỉ gồm các variant có Status == Verified).
    private static AttachmentMetaDto MapToDto(ResourceAttachment attachment)
    {
        var variants = attachment.Resource.Objects
            .Where(o => o.Status == ResourceObjectStatus.Verified)
            .OrderBy(o => o.Role)
            .Select(o => new DeliveryVariantDto(o.Role, o.ObjectKey, o.SizeBytes, o.ContentType, o.OutputHash, o.ImageRoles, o.Width, o.Height))
            .ToList();

        return new AttachmentMetaDto(
            attachment.Id,
            attachment.FileName,
            attachment.ContextId,
            attachment.ContextUnit,
            attachment.ResourceId,
            attachment.Resource.SourceSizeBytes,
            variants);
    }
}
