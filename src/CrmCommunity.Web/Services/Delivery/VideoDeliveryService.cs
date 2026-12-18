using System.Security.Claims;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Services.Storage;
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

public sealed class VideoDeliveryService(
    ResourceLabDbContext db,
    IObjectStorageAdapter storage,
    IResourceAccessPolicy accessPolicy,
    ObjectKeyBuilder keyBuilder)
{
    public async Task<IReadOnlyList<VideoMetaDto>> ListAccessibleVideosAsync(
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
                a.CreatedAtUtc,
                Objects = a.Resource.Objects
                    .Where(o => o.Status == ResourceObjectStatus.Verified)
                    .Select(o => new { o.Role, o.SizeBytes, o.Width, o.Height })
                    .ToList()
            })
            .ToListAsync(ct);

        var result = new List<VideoMetaDto>(rows.Count);
        foreach (var row in rows)
        {
            var hasMaster = row.Objects.Any(o => string.Equals(o.Role, "hls-master", StringComparison.Ordinal));
            var hasPoster = row.Objects.Any(o => string.Equals(o.Role, "poster", StringComparison.Ordinal));
            if (!hasMaster || !hasPoster)
            {
                continue;
            }

            var renditions = BuildRenditionSummary(row.Objects.Select(o => (o.Role, o.SizeBytes, o.Width, o.Height)));
            var totalStored = row.Objects.Sum(o => o.SizeBytes);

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
                a.CreatedAtUtc,
                Objects = a.Resource.Objects
                    .Where(o => o.Status == ResourceObjectStatus.Verified)
                    .Select(o => new { o.Role, o.SizeBytes, o.Width, o.Height })
                    .ToList()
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

        var renditions = BuildRenditionSummary(row.Objects.Select(o => (o.Role, o.SizeBytes, o.Width, o.Height)));
        var totalStored = row.Objects.Sum(o => o.SizeBytes);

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

    public Task<ObjectReadResult?> OpenObjectAsync(string objectKey, CancellationToken ct = default) =>
        storage.OpenReadAsync(objectKey, range: null, ct: ct);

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

    private static List<VideoRenditionMetaDto> BuildRenditionSummary(
        IEnumerable<(string Role, long SizeBytes, int? Width, int? Height)> objects)
    {
        var byRung = new Dictionary<string, (int? Width, int? Height, int SegCount, long TotalBytes)>(StringComparer.Ordinal);

        foreach (var (role, sizeBytes, width, height) in objects)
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
                SegCount: acc.SegCount + (isSeg ? 1 : 0),
                TotalBytes: acc.TotalBytes + sizeBytes);
        }

        return byRung
            .Select(kv => new VideoRenditionMetaDto(kv.Key, kv.Value.Width, kv.Value.Height, kv.Value.SegCount, kv.Value.TotalBytes))
            .OrderByDescending(r => r.Height ?? 0)
            .ToList();
    }
}
