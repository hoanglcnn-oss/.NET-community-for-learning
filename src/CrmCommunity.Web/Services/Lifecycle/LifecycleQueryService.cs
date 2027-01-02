using System.Security.Claims;
using System.Text.Json.Serialization;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Delivery;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Lifecycle;

public sealed record LifecycleAttachmentRowDto(
    Guid AttachmentId,
    Guid ResourceId,
    string FileName,
    string ContextId,
    string ContextUnit,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ResourceAttachmentStatus AttachmentStatus,
    DateTimeOffset? SoftDeletedAtUtc,
    DateTimeOffset? RetainUntilUtc,
    DateTimeOffset? ReleasedAtUtc,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ResourceObjectType ResourceType,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ResourceStatus ResourceStatus,
    DateTimeOffset CreatedAtUtc);

public sealed record LifecycleResourceAdminRowDto(
    Guid ResourceId,
    string OwnerModule,
    string OwnerScope,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ResourceObjectType ResourceType,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ResourceStatus Status,
    bool IsOnHold,
    DateTimeOffset? HoldUntilUtc,
    string? HoldReason,
    int ActiveAttachmentCount,
    int RetainedSoftDeletedCount,
    int TotalObjectCount,
    int DeletePendingObjectCount,
    int DeletedObjectCount,
    int DeleteAttemptCount,
    string? LastDeleteError,
    string? UnavailableReason,
    DateTimeOffset UpdatedAtUtc);

public sealed record LifecycleOverviewDto(
    bool IsLifecycleAdmin,
    bool PhysicalDeleteEnabled,
    bool StorageDeleteEnabled,
    IReadOnlyList<string> AllowedUnits,
    IReadOnlyList<LifecycleAttachmentRowDto> Attachments,
    IReadOnlyList<LifecycleResourceAdminRowDto> Resources);

public sealed class LifecycleQueryService(
    ResourceLabDbContext db,
    IResourceAccessPolicy accessPolicy,
    IOptions<LifecycleOptions> lifecycleOptions,
    IOptions<ObjectStorageOptions> storageOptions,
    TimeProvider timeProvider)
{
    public async Task<string?> GetAttachmentContextUnitAsync(Guid attachmentId, CancellationToken ct = default) =>
        await db.Attachments
            .AsNoTracking()
            .Where(a => a.Id == attachmentId)
            .Select(a => a.ContextUnit)
            .FirstOrDefaultAsync(ct);

    public async Task<LifecycleOverviewDto> GetOverviewAsync(
        ClaimsPrincipal user,
        CancellationToken ct = default)
    {
        var isAdmin = accessPolicy.IsLifecycleAdmin(user);
        var allowedUnits = accessPolicy.GetAllowedUnits(user);

        var attachments = allowedUnits.Count == 0
            ? []
            : await db.Attachments
                .AsNoTracking()
                .Where(a => allowedUnits.Contains(a.ContextUnit))
                .OrderByDescending(a => a.CreatedAtUtc)
                .Take(50)
                .Select(a => new LifecycleAttachmentRowDto(
                    a.Id,
                    a.ResourceId,
                    a.FileName,
                    a.ContextId,
                    a.ContextUnit,
                    a.Status,
                    a.SoftDeletedAtUtc,
                    a.RetainUntilUtc,
                    a.ReleasedAtUtc,
                    a.Resource.ResourceType,
                    a.Resource.Status,
                    a.CreatedAtUtc))
                .ToListAsync(ct);

        if (!isAdmin)
        {
            // Never expose global Resource rows or cross-unit reference counts to non-admin users.
            return new LifecycleOverviewDto(
                IsLifecycleAdmin: false,
                PhysicalDeleteEnabled: false,
                StorageDeleteEnabled: false,
                AllowedUnits: allowedUnits,
                Attachments: attachments,
                Resources: []);
        }

        var now = timeProvider.GetUtcNow();
        var rawResources = await db.Resources
            .AsNoTracking()
            .OrderByDescending(r => r.UpdatedAtUtc)
            .Take(50)
            .ToListAsync(ct);

        var resourceIds = rawResources.Select(r => r.Id).ToList();

        var attachmentStats = resourceIds.Count == 0
            ? new Dictionary<Guid, (int Active, int Retained)>()
            : (await db.Attachments
                .AsNoTracking()
                .Where(a => resourceIds.Contains(a.ResourceId))
                .GroupBy(a => a.ResourceId)
                .Select(g => new
                {
                    ResourceId = g.Key,
                    Active = g.Count(a => a.Status == ResourceAttachmentStatus.Active),
                    Retained = g.Count(a => a.Status == ResourceAttachmentStatus.SoftDeleted &&
                                            (a.RetainUntilUtc == null || a.RetainUntilUtc > now))
                })
                .ToListAsync(ct))
                .ToDictionary(x => x.ResourceId, x => (x.Active, x.Retained));

        var objectStats = resourceIds.Count == 0
            ? new Dictionary<Guid, (int Total, int DeletePending, int Deleted)>()
            : (await db.ResourceObjects
                .AsNoTracking()
                .Where(o => resourceIds.Contains(o.ResourceId))
                .GroupBy(o => o.ResourceId)
                .Select(g => new
                {
                    ResourceId = g.Key,
                    Total = g.Count(),
                    DeletePending = g.Count(o => o.Status == ResourceObjectStatus.DeletePending),
                    Deleted = g.Count(o => o.Status == ResourceObjectStatus.Deleted)
                })
                .ToListAsync(ct))
                .ToDictionary(x => x.ResourceId, x => (x.Total, x.DeletePending, x.Deleted));

        var adminResources = rawResources.Select(r =>
        {
            var att = attachmentStats.GetValueOrDefault(r.Id);
            var obj = objectStats.GetValueOrDefault(r.Id);
            return new LifecycleResourceAdminRowDto(
                r.Id,
                r.OwnerModule,
                r.OwnerScope,
                r.ResourceType,
                r.Status,
                r.IsOnHold,
                r.HoldUntilUtc,
                r.HoldReason,
                att.Active,
                att.Retained,
                obj.Total,
                obj.DeletePending,
                obj.Deleted,
                r.DeleteAttemptCount,
                r.LastDeleteError,
                r.UnavailableReason,
                r.UpdatedAtUtc);
        }).ToList();

        return new LifecycleOverviewDto(
            IsLifecycleAdmin: true,
            PhysicalDeleteEnabled: lifecycleOptions.Value.PhysicalDeleteEnabled,
            StorageDeleteEnabled: storageOptions.Value.DeleteEnabled,
            AllowedUnits: allowedUnits,
            Attachments: attachments,
            Resources: adminResources);
    }
}
