using System.Security.Claims;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Services.Delivery;

public sealed record DocumentMetaDto(
    Guid AttachmentId,
    string FileName,
    string ContextId,
    string ContextUnit,
    Guid ResourceId,
    string ProfileId,
    string ProfileVersion,
    long SourceSizeBytes,
    long CanonicalSizeBytes,
    string ContentType,
    string? OutputHashSha256,
    string? ETag,
    DateTimeOffset CreatedAtUtc);

public sealed record DocumentHeadInfo(
    DocumentMetaDto Meta,
    string ObjectKey);

// Dịch vụ phân phối tài liệu PDF (chỉ-đọc): kiểm tra quyền theo đơn vị (IResourceAccessPolicy),
// chỉ lấy object canonical đã Verified và hỗ trợ đọc theo byte-range (HTTP 206 Partial Content).
//
// PSEUDOCODE LUỒNG GET /content (khớp sơ đồ PDF Viewer -> Backend -> Object Storage):
//   1. ResolveAuthorizedDocumentAsync: kiểm tra Active + Ready (Documents) -> CanAccessUnit -> chọn object canonical.
//   2. Endpoint parse header HTTP Range thành ObjectByteRange -> gọi OpenContentAsync(document, range).
//   3. storage.OpenReadAsync chỉ đọc đúng đoạn byte yêu cầu từ S3 để Endpoint trả 206 Partial Content.
public sealed class DocumentDeliveryService(
    ResourceLabDbContext db,
    IObjectStorageAdapter storage,
    IResourceAccessPolicy accessPolicy)
{
    private const string CanonicalRole = "canonical";
    private const string PdfContentType = "application/pdf";

    // Liệt kê tối đa 20 tài liệu PDF (Active + Ready + có canonical object Verified) trong các đơn vị user được truy cập.
    public async Task<IReadOnlyList<DocumentMetaDto>> ListAccessibleDocumentsAsync(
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
                        a.Resource.ResourceType == ResourceObjectType.Documents &&
                        allowedUnits.Contains(a.ContextUnit))
            .OrderByDescending(a => a.CreatedAtUtc)
            .Take(20)
            .ToListAsync(ct);

        var list = new List<DocumentMetaDto>(rows.Count);
        foreach (var row in rows)
        {
            var canonical = SelectCanonicalObject(row.Resource);
            if (canonical is not null)
            {
                list.Add(MapToDto(row, canonical));
            }
        }

        return list;
    }

    // Lấy metadata của 1 tài liệu PDF sau khi xác thực quyền và canonical object qua ResolveAuthorizedDocumentAsync.
    public async Task<DeliveryResult<DocumentMetaDto>> GetDocumentMetadataAsync(
        Guid attachmentId,
        ClaimsPrincipal user,
        CancellationToken ct = default)
    {
        var resolved = await ResolveAuthorizedDocumentAsync(attachmentId, user, ct);
        return resolved.Status == DeliveryStatus.Ok && resolved.Value is not null
            ? new DeliveryResult<DocumentMetaDto>(DeliveryStatus.Ok, resolved.Value.Meta)
            : new DeliveryResult<DocumentMetaDto>(resolved.Status);
    }

    // Hàm core xác thực request (Active + Ready Documents + CanAccessUnit) và trả về DocumentHeadInfo (Meta + ObjectKey canonical).
    public async Task<DeliveryResult<DocumentHeadInfo>> ResolveAuthorizedDocumentAsync(
        Guid attachmentId,
        ClaimsPrincipal user,
        CancellationToken ct = default)
    {
        var attachment = await db.Attachments
            .AsNoTracking()
            .Include(a => a.Resource)
            .ThenInclude(r => r.Objects)
            .FirstOrDefaultAsync(a => a.Id == attachmentId && a.Status == ResourceAttachmentStatus.Active, ct);

        if (attachment is null ||
            attachment.Resource.Status != ResourceStatus.Ready ||
            attachment.Resource.ResourceType != ResourceObjectType.Documents)
        {
            return new DeliveryResult<DocumentHeadInfo>(DeliveryStatus.NotFound);
        }

        if (!accessPolicy.CanAccessUnit(user, attachment.ContextUnit))
        {
            return new DeliveryResult<DocumentHeadInfo>(DeliveryStatus.Forbidden);
        }

        var canonical = SelectCanonicalObject(attachment.Resource);
        if (canonical is null)
        {
            return new DeliveryResult<DocumentHeadInfo>(DeliveryStatus.NotFound);
        }

        return new DeliveryResult<DocumentHeadInfo>(
            DeliveryStatus.Ok,
            new DocumentHeadInfo(MapToDto(attachment, canonical), canonical.ObjectKey));
    }

    // Hàm core mở stream đọc từ Object Storage (hỗ trợ truyền ObjectByteRange để chỉ tải đúng đoạn byte cho HTTP 206).
    public Task<ObjectReadResult?> OpenContentAsync(
        DocumentHeadInfo document,
        ObjectByteRange? range = null,
        CancellationToken ct = default) =>
        storage.OpenReadAsync(document.ObjectKey, range, ct);

    // Sinh presigned URL đọc trực tiếp file canonical trên Object Storage sau khi xác thực quyền.
    public async Task<DeliveryResult<string>> GetPresignedReadUrlAsync(
        Guid attachmentId,
        ClaimsPrincipal user,
        TimeSpan? ttl = null,
        CancellationToken ct = default)
    {
        var resolved = await ResolveAuthorizedDocumentAsync(attachmentId, user, ct);
        if (resolved.Status != DeliveryStatus.Ok || resolved.Value is null)
        {
            return new DeliveryResult<string>(resolved.Status);
        }

        var url = storage.GetPresignedReadUrl(resolved.Value.ObjectKey, ttl);
        return new DeliveryResult<string>(DeliveryStatus.Ok, url);
    }

    // Chọn object có Status == Verified và Role == "canonical".
    private static ResourceObject? SelectCanonicalObject(Resource resource) =>
        resource.Objects.FirstOrDefault(o =>
            o.Status == ResourceObjectStatus.Verified &&
            string.Equals(o.Role, CanonicalRole, StringComparison.OrdinalIgnoreCase));

    // Chuyển entity ResourceAttachment + canonical ResourceObject sang DocumentMetaDto (kèm ETag từ OutputHash).
    private static DocumentMetaDto MapToDto(ResourceAttachment attachment, ResourceObject canonical) =>
        new(
            AttachmentId: attachment.Id,
            FileName: attachment.FileName,
            ContextId: attachment.ContextId,
            ContextUnit: attachment.ContextUnit,
            ResourceId: attachment.ResourceId,
            ProfileId: attachment.Resource.ProfileId,
            ProfileVersion: attachment.Resource.ProfileVersion,
            SourceSizeBytes: attachment.Resource.SourceSizeBytes,
            CanonicalSizeBytes: canonical.SizeBytes,
            ContentType: string.IsNullOrWhiteSpace(canonical.ContentType) ? PdfContentType : canonical.ContentType,
            OutputHashSha256: canonical.OutputHash,
            ETag: !string.IsNullOrWhiteSpace(canonical.OutputHash) ? $"\"{canonical.OutputHash}\"" : null,
            CreatedAtUtc: attachment.CreatedAtUtc);
}
