using System.Security.Claims;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Services.Processing.AudioVideo.Audio;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Services.Delivery;

public sealed record AudioMetaDto(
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
    double DurationSeconds,
    string Codec,
    int Channels,
    int SampleRate,
    IReadOnlyList<float>? WaveformPeaks,
    string? OutputHashSha256,
    string? ETag,
    DateTimeOffset CreatedAtUtc);

public sealed record AudioHeadInfo(
    AudioMetaDto Meta,
    string ObjectKey);

// Read-only proxy delivery for canonical audio objects. Audio is never exposed via presigned URLs;
// every GET/HEAD request is authorized against Active attachments + Ready audio resources +
// Verified canonical inventory before opening the object stream (with optional byte range).
public sealed class AudioDeliveryService(
    ResourceLabDbContext db,
    IObjectStorageAdapter storage,
    IResourceAccessPolicy accessPolicy)
{
    private const string CanonicalRole = "canonical";
    private const string DefaultAudioContentType = "audio/webm";

    public async Task<IReadOnlyList<AudioMetaDto>> ListAccessibleAudiosAsync(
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
                        a.Resource.ResourceType == ResourceObjectType.Audios &&
                        allowedUnits.Contains(a.ContextUnit))
            .OrderByDescending(a => a.CreatedAtUtc)
            .ToListAsync(ct);

        var list = new List<AudioMetaDto>(Math.Min(rows.Count, 20));
        foreach (var row in rows)
        {
            var canonical = SelectCanonicalObject(row.Resource);
            if (canonical is not null && TryMapToDto(row, canonical, out var dto))
            {
                list.Add(dto);
                if (list.Count == 20)
                {
                    break;
                }
            }
        }

        return list;
    }

    public async Task<DeliveryResult<AudioMetaDto>> GetAudioMetadataAsync(
        Guid attachmentId,
        ClaimsPrincipal user,
        CancellationToken ct = default)
    {
        var resolved = await ResolveAuthorizedAudioAsync(attachmentId, user, ct);
        return resolved.Status == DeliveryStatus.Ok && resolved.Value is not null
            ? new DeliveryResult<AudioMetaDto>(DeliveryStatus.Ok, resolved.Value.Meta)
            : new DeliveryResult<AudioMetaDto>(resolved.Status);
    }

    public async Task<DeliveryResult<AudioHeadInfo>> ResolveAuthorizedAudioAsync(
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
            attachment.Resource.ResourceType != ResourceObjectType.Audios)
        {
            return new DeliveryResult<AudioHeadInfo>(DeliveryStatus.NotFound);
        }

        if (!accessPolicy.CanAccessUnit(user, attachment.ContextUnit))
        {
            return new DeliveryResult<AudioHeadInfo>(DeliveryStatus.Forbidden);
        }

        var canonical = SelectCanonicalObject(attachment.Resource);
        if (canonical is null || !TryMapToDto(attachment, canonical, out var meta))
        {
            return new DeliveryResult<AudioHeadInfo>(DeliveryStatus.NotFound);
        }

        return new DeliveryResult<AudioHeadInfo>(
            DeliveryStatus.Ok,
            new AudioHeadInfo(meta, canonical.ObjectKey));
    }

    public Task<ObjectReadResult?> OpenContentAsync(
        AudioHeadInfo audio,
        ObjectByteRange? range = null,
        CancellationToken ct = default) =>
        storage.OpenReadAsync(audio.ObjectKey, range, ct);

    private static ResourceObject? SelectCanonicalObject(Resource resource) =>
        resource.Objects.FirstOrDefault(o =>
            o.Status == ResourceObjectStatus.Verified &&
            string.Equals(o.Role, CanonicalRole, StringComparison.OrdinalIgnoreCase) &&
            o.DurationSeconds.HasValue &&
            double.IsFinite(o.DurationSeconds.Value) &&
            o.DurationSeconds.Value > 0 &&
            AudioObjectMetadata.TryParse(o.AudioMetadataJson, out _, out _));

    private static bool TryMapToDto(
        ResourceAttachment attachment,
        ResourceObject canonical,
        out AudioMetaDto dto)
    {
        dto = null!;
        if (!canonical.DurationSeconds.HasValue ||
            !double.IsFinite(canonical.DurationSeconds.Value) ||
            canonical.DurationSeconds.Value <= 0)
        {
            return false;
        }

        if (!AudioObjectMetadata.TryParse(canonical.AudioMetadataJson, out var metadata, out _) || metadata is null)
        {
            return false;
        }

        dto = new AudioMetaDto(
            AttachmentId: attachment.Id,
            FileName: attachment.FileName,
            ContextId: attachment.ContextId,
            ContextUnit: attachment.ContextUnit,
            ResourceId: attachment.ResourceId,
            ProfileId: attachment.Resource.ProfileId,
            ProfileVersion: attachment.Resource.ProfileVersion,
            SourceSizeBytes: attachment.Resource.SourceSizeBytes,
            CanonicalSizeBytes: canonical.SizeBytes,
            ContentType: string.IsNullOrWhiteSpace(canonical.ContentType) ? DefaultAudioContentType : canonical.ContentType,
            DurationSeconds: canonical.DurationSeconds.Value,
            Codec: metadata.Codec,
            Channels: metadata.Channels,
            SampleRate: metadata.SampleRate,
            WaveformPeaks: metadata.WaveformPeaks,
            OutputHashSha256: canonical.OutputHash,
            ETag: !string.IsNullOrWhiteSpace(canonical.OutputHash) ? $"\"{canonical.OutputHash}\"" : null,
            CreatedAtUtc: attachment.CreatedAtUtc);
        return true;
    }
}
