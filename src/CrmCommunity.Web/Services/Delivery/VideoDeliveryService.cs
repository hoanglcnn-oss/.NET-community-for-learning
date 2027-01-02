using System.Security.Claims;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Services.Delivery;

public sealed record VideoRenditionMetaDto(
    string Name,
    int? Width,
    int? Height,
    int SegmentCount,
    long TotalBytes);

public sealed record VideoMetaDto(
    Guid AttachmentId,
    string FileName,
    string ContextId,
    string ContextUnit,
    Guid ResourceId,
    string ProfileId,
    string ProfileVersion,
    long SourceSizeBytes,
    long TotalStoredBytes,
    string PosterUrl,
    string MasterPlaylistUrl,
    IReadOnlyList<VideoRenditionMetaDto> Renditions,
    DateTimeOffset CreatedAtUtc);

public sealed record AuthorizedVideoObject(
    string ObjectKey,
    long SizeBytes,
    string ContentType,
    string? ETag);

// Dịch vụ phân phối video HLS (chỉ-đọc) theo mô hình Backend Proxy:
// mọi request playlist (.m3u8) và segment (.ts) đều đi qua Backend -> Private Object Storage
// (kiểm soát quyền & vòng đời tập trung; trade-off: tốn request và băng thông qua Backend).
//
// PSEUDOCODE TRỌNG TÂM (ResolveAuthorizedHlsAssetAsync + OpenObjectAsync):
//   1. TryNormalizeHlsAssetPath(): chặn path traversal/ký tự lạ, chỉ cho 1–2 segment .m3u8 / .ts (không phải poster.webp).
//   2. LoadAuthorizedAttachmentAsync(): kiểm tra Active + Ready (Videos) + accessPolicy.CanAccessUnit.
//   3. Build expectedKey bằng keyBuilder -> lookup chính xác trong ResourceObjects (Verified, Role != "poster").
//   4. OpenObjectAsync(): đọc stream trực tiếp từ Private Object Storage (HLS không dùng presigned URL).
public sealed class VideoDeliveryService(
    ResourceLabDbContext db,
    IObjectStorageAdapter storage,
    IResourceAccessPolicy accessPolicy,
    ObjectKeyBuilder keyBuilder)
{
    // Liệt kê tối đa 20 video (Active + Ready, có đủ hls-master & poster Verified) trong các đơn vị user được truy cập.
    public async Task<IReadOnlyList<VideoMetaDto>> ListAccessibleVideosAsync(
        ClaimsPrincipal user,
        CancellationToken ct = default)
    {
        var allowedUnits = accessPolicy.GetAllowedUnits(user);
        if (allowedUnits.Count == 0)
        {
            return [];
        }

        var attachments = await db.Attachments
            .AsNoTracking()
            .Where(a => a.Status == ResourceAttachmentStatus.Active &&
                        a.Resource.Status == ResourceStatus.Ready &&
                        a.Resource.ResourceType == ResourceObjectType.Videos &&
                        allowedUnits.Contains(a.ContextUnit))
            .OrderByDescending(a => a.CreatedAtUtc)
            .Take(20)
            .Select(a => new
            {
                a.Id,
                a.FileName,
                a.ContextId,
                a.ContextUnit,
                a.ResourceId,
                a.Resource.ProfileId,
                a.Resource.ProfileVersion,
                a.Resource.SourceSizeBytes,
                a.CreatedAtUtc
            })
            .ToListAsync(ct);

        if (attachments.Count == 0)
        {
            return [];
        }

        var resourceIds = attachments.Select(a => a.ResourceId).Distinct().ToList();

        // REV-4D-01: Aggregate segment counts and sizes in SQL instead of materializing all segment rows.
        var roleStats = await db.ResourceObjects
            .AsNoTracking()
            .Where(o => resourceIds.Contains(o.ResourceId) && o.Status == ResourceObjectStatus.Verified)
            .GroupBy(o => new { o.ResourceId, o.Role })
            .Select(g => new
            {
                g.Key.ResourceId,
                g.Key.Role,
                Count = g.Count(),
                TotalBytes = g.Sum(o => o.SizeBytes),
                Width = g.Max(o => o.Width),
                Height = g.Max(o => o.Height)
            })
            .ToListAsync(ct);

        var statsByResource = roleStats
            .GroupBy(s => s.ResourceId)
            .ToDictionary(
                g => g.Key,
                g => g.Select(x => (x.Role, x.Count, x.TotalBytes, x.Width, x.Height)).ToList());

        var result = new List<VideoMetaDto>(attachments.Count);
        foreach (var row in attachments)
        {
            if (!statsByResource.TryGetValue(row.ResourceId, out var roles))
            {
                continue;
            }

            var hasMaster = roles.Any(r => string.Equals(r.Role, "hls-master", StringComparison.Ordinal) && r.Count > 0);
            var hasPoster = roles.Any(r => string.Equals(r.Role, "poster", StringComparison.Ordinal) && r.Count > 0);
            if (!hasMaster || !hasPoster)
            {
                continue;
            }

            var renditions = BuildRenditionSummary(roles);
            var totalStored = roles.Sum(r => r.TotalBytes);

            result.Add(new VideoMetaDto(
                AttachmentId: row.Id,
                FileName: row.FileName,
                ContextId: row.ContextId,
                ContextUnit: row.ContextUnit,
                ResourceId: row.ResourceId,
                ProfileId: row.ProfileId,
                ProfileVersion: row.ProfileVersion,
                SourceSizeBytes: row.SourceSizeBytes,
                TotalStoredBytes: totalStored,
                PosterUrl: $"/resourcelab/videos/{row.Id}/poster",
                MasterPlaylistUrl: $"/resourcelab/videos/{row.Id}/hls/master.m3u8",
                Renditions: renditions,
                CreatedAtUtc: row.CreatedAtUtc));
        }

        return result;
    }

    // Lấy metadata của 1 video (Active + Ready) kèm tổng hợp rendition sau khi kiểm tra quyền ContextUnit.
    public async Task<DeliveryResult<VideoMetaDto>> GetVideoMetadataAsync(
        Guid attachmentId,
        ClaimsPrincipal user,
        CancellationToken ct = default)
    {
        var row = await db.Attachments
            .AsNoTracking()
            .Where(a => a.Id == attachmentId && a.Status == ResourceAttachmentStatus.Active)
            .Select(a => new
            {
                a.Id,
                a.FileName,
                a.ContextId,
                a.ContextUnit,
                a.ResourceId,
                a.Resource.Status,
                a.Resource.ResourceType,
                a.Resource.ProfileId,
                a.Resource.ProfileVersion,
                a.Resource.SourceSizeBytes,
                a.CreatedAtUtc
            })
            .FirstOrDefaultAsync(ct);

        if (row is null || row.Status != ResourceStatus.Ready || row.ResourceType != ResourceObjectType.Videos)
        {
            return new DeliveryResult<VideoMetaDto>(DeliveryStatus.NotFound);
        }

        if (!accessPolicy.CanAccessUnit(user, row.ContextUnit))
        {
            return new DeliveryResult<VideoMetaDto>(DeliveryStatus.Forbidden);
        }

        var roles = await db.ResourceObjects
            .AsNoTracking()
            .Where(o => o.ResourceId == row.ResourceId && o.Status == ResourceObjectStatus.Verified)
            .GroupBy(o => o.Role)
            .Select(g => new
            {
                Role = g.Key,
                Count = g.Count(),
                TotalBytes = g.Sum(o => o.SizeBytes),
                Width = g.Max(o => o.Width),
                Height = g.Max(o => o.Height)
            })
            .ToListAsync(ct);

        var roleTuples = roles.Select(x => (x.Role, x.Count, x.TotalBytes, x.Width, x.Height)).ToList();
        var renditions = BuildRenditionSummary(roleTuples);
        var totalStored = roleTuples.Sum(r => r.TotalBytes);

        var dto = new VideoMetaDto(
            AttachmentId: row.Id,
            FileName: row.FileName,
            ContextId: row.ContextId,
            ContextUnit: row.ContextUnit,
            ResourceId: row.ResourceId,
            ProfileId: row.ProfileId,
            ProfileVersion: row.ProfileVersion,
            SourceSizeBytes: row.SourceSizeBytes,
            TotalStoredBytes: totalStored,
            PosterUrl: $"/resourcelab/videos/{row.Id}/poster",
            MasterPlaylistUrl: $"/resourcelab/videos/{row.Id}/hls/master.m3u8",
            Renditions: renditions,
            CreatedAtUtc: row.CreatedAtUtc);

        return new DeliveryResult<VideoMetaDto>(DeliveryStatus.Ok, dto);
    }

    // Xác thực quyền và trả thông tin object poster.webp đã Verified của video.
    public async Task<DeliveryResult<AuthorizedVideoObject>> ResolveAuthorizedPosterAsync(
        Guid attachmentId,
        ClaimsPrincipal user,
        CancellationToken ct = default)
    {
        var auth = await LoadAuthorizedAttachmentAsync(attachmentId, user, ct);
        if (auth.Status != DeliveryStatus.Ok || auth.Attachment is null)
        {
            return new DeliveryResult<AuthorizedVideoObject>(auth.Status);
        }

        var poster = await db.ResourceObjects
            .AsNoTracking()
            .Where(o => o.ResourceId == auth.Attachment.ResourceId &&
                        o.Status == ResourceObjectStatus.Verified &&
                        o.Role == "poster")
            .Select(o => new { o.ObjectKey, o.SizeBytes, o.ContentType, o.OutputHash })
            .FirstOrDefaultAsync(ct);

        if (poster is null)
        {
            return new DeliveryResult<AuthorizedVideoObject>(DeliveryStatus.NotFound);
        }

        var contentType = string.IsNullOrWhiteSpace(poster.ContentType) ? "image/webp" : poster.ContentType;
        var etag = !string.IsNullOrWhiteSpace(poster.OutputHash) ? $"\"{poster.OutputHash}\"" : null;
        return new DeliveryResult<AuthorizedVideoObject>(
            DeliveryStatus.Ok,
            new AuthorizedVideoObject(poster.ObjectKey, poster.SizeBytes, contentType, etag));
    }

    // Xác thực MỌI request HLS (.m3u8 / .ts): chuẩn hóa path -> check quyền & status -> lookup chính xác Object Inventory.
    public async Task<DeliveryResult<AuthorizedVideoObject>> ResolveAuthorizedHlsAssetAsync(
        Guid attachmentId,
        string? assetPath,
        ClaimsPrincipal user,
        CancellationToken ct = default)
    {
        if (!TryNormalizeHlsAssetPath(assetPath, out var normalizedPath))
        {
            return new DeliveryResult<AuthorizedVideoObject>(DeliveryStatus.NotFound);
        }

        var auth = await LoadAuthorizedAttachmentAsync(attachmentId, user, ct);
        if (auth.Status != DeliveryStatus.Ok || auth.Attachment is null)
        {
            return new DeliveryResult<AuthorizedVideoObject>(auth.Status);
        }

        string expectedKey;
        try
        {
            expectedKey = keyBuilder.BuildKey(
                auth.Attachment.OwnerModule,
                auth.Attachment.OwnerScope,
                ResourceObjectType.Videos,
                auth.Attachment.ResourceId.ToString("N"),
                normalizedPath);
        }
        catch (ArgumentException)
        {
            return new DeliveryResult<AuthorizedVideoObject>(DeliveryStatus.NotFound);
        }

        // Exact inventory lookup for EVERY HLS request (playlists & segments).
        var obj = await db.ResourceObjects
            .AsNoTracking()
            .Where(o => o.ResourceId == auth.Attachment.ResourceId &&
                        o.ObjectKey == expectedKey &&
                        o.Status == ResourceObjectStatus.Verified &&
                        o.Role != "poster")
            .Select(o => new { o.ObjectKey, o.SizeBytes, o.ContentType, o.OutputHash })
            .FirstOrDefaultAsync(ct);

        if (obj is null)
        {
            return new DeliveryResult<AuthorizedVideoObject>(DeliveryStatus.NotFound);
        }

        var contentType = normalizedPath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
            ? "application/vnd.apple.mpegurl"
            : normalizedPath.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)
                ? "video/mp2t"
                : obj.ContentType;

        var etag = !string.IsNullOrWhiteSpace(obj.OutputHash) ? $"\"{obj.OutputHash}\"" : null;
        return new DeliveryResult<AuthorizedVideoObject>(
            DeliveryStatus.Ok,
            new AuthorizedVideoObject(obj.ObjectKey, obj.SizeBytes, contentType, etag));
    }

    // Proxy mở stream đọc object (playlist/segment/poster) trực tiếp từ Private Object Storage.
    public Task<ObjectReadResult?> OpenObjectAsync(string objectKey, CancellationToken ct = default) =>
        storage.OpenReadAsync(objectKey, range: null, ct: ct);

    // Chặn path traversal/tuyệt đối; chỉ chấp nhận đường dẫn tương đối 1–2 cấp có đuôi .m3u8 hoặc .ts (trừ poster.webp).
    internal static bool TryNormalizeHlsAssetPath(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (Path.IsPathRooted(trimmed) ||
            trimmed.StartsWith('/') ||
            trimmed.EndsWith('/') ||
            trimmed.Contains('\\') ||
            trimmed.Contains("//", StringComparison.Ordinal) ||
            trimmed.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        var parts = trimmed.Split('/');
        if (parts.Length is < 1 or > 2 || parts.Any(p => p.Length == 0 || p == "." || p == ".."))
        {
            return false;
        }

        if (string.Equals(trimmed, "poster.webp", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!trimmed.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        normalized = trimmed;
        return true;
    }

    private sealed record AttachmentAuthProjection(
        Guid ResourceId,
        string OwnerModule,
        string OwnerScope);

    // Kiểm tra Resource Status (Attachment Active + Resource Ready Videos) và Access Permission (CanAccessUnit).
    private async Task<(DeliveryStatus Status, AttachmentAuthProjection? Attachment)> LoadAuthorizedAttachmentAsync(
        Guid attachmentId,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        var row = await db.Attachments
            .AsNoTracking()
            .Where(a => a.Id == attachmentId && a.Status == ResourceAttachmentStatus.Active)
            .Select(a => new
            {
                a.ContextUnit,
                a.ResourceId,
                a.Resource.Status,
                a.Resource.ResourceType,
                a.Resource.OwnerModule,
                a.Resource.OwnerScope
            })
            .FirstOrDefaultAsync(ct);

        if (row is null || row.Status != ResourceStatus.Ready || row.ResourceType != ResourceObjectType.Videos)
        {
            return (DeliveryStatus.NotFound, null);
        }

        if (!accessPolicy.CanAccessUnit(user, row.ContextUnit))
        {
            return (DeliveryStatus.Forbidden, null);
        }

        return (DeliveryStatus.Ok, new AttachmentAuthProjection(row.ResourceId, row.OwnerModule, row.OwnerScope));
    }

    // Gom thống kê số segment, kích thước và độ phân giải theo từng rendition (prefix hls-playlist:/hls-segment:).
    private static List<VideoRenditionMetaDto> BuildRenditionSummary(
        IEnumerable<(string Role, int Count, long TotalBytes, int? Width, int? Height)> roleAggregates)
    {
        var byRung = new Dictionary<string, (int? Width, int? Height, int SegCount, long TotalBytes)>(StringComparer.Ordinal);

        foreach (var (role, count, totalBytes, width, height) in roleAggregates)
        {
            string? rungName = null;
            var isSeg = false;

            if (role.StartsWith("hls-playlist:", StringComparison.Ordinal))
            {
                rungName = role["hls-playlist:".Length..];
            }
            else if (role.StartsWith("hls-segment:", StringComparison.Ordinal))
            {
                rungName = role["hls-segment:".Length..];
                isSeg = true;
            }

            if (string.IsNullOrEmpty(rungName))
            {
                continue;
            }

            byRung.TryGetValue(rungName, out var acc);
            byRung[rungName] = (
                Width: acc.Width ?? width,
                Height: acc.Height ?? height,
                SegCount: acc.SegCount + (isSeg ? count : 0),
                TotalBytes: acc.TotalBytes + totalBytes);
        }

        return byRung
            .Select(kv => new VideoRenditionMetaDto(kv.Key, kv.Value.Width, kv.Value.Height, kv.Value.SegCount, kv.Value.TotalBytes))
            .OrderByDescending(r => Math.Min(r.Width ?? 0, r.Height ?? 0))
            .ToList();
    }
}
