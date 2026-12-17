using System.Security.Claims;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Services.Registry;
using CrmCommunity.Web.Services.Storage;

namespace CrmCommunity.Web.Services.Delivery;

public sealed record VideoJobStatusDto(
    Guid JobId,
    string JobType,
    string Status,
    Guid? ResourceId,
    string? ResourceStatus,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    int? AttemptCount,
    Guid? AttachmentId,
    string? ContextId,
    string? ContextUnit,
    string? FileName,
    string? ErrorSummary);

public sealed class VideoJobStatusService(
    ResourceRegistryService registry,
    IResourceAccessPolicy accessPolicy)
{
    public async Task<DeliveryResult<VideoJobStatusDto>> GetJobStatusAsync(
        Guid jobId,
        ClaimsPrincipal user,
        CancellationToken ct = default)
    {
        var job = await registry.GetJobWithResourceAsync(jobId, ct);
        if (job is null)
        {
            return new DeliveryResult<VideoJobStatusDto>(DeliveryStatus.NotFound, null);
        }

        if (job.Resource is not null && job.Resource.ResourceType != ResourceObjectType.Videos)
        {
            return new DeliveryResult<VideoJobStatusDto>(DeliveryStatus.NotFound, null);
        }

        var unit = job.ContextUnit ?? job.Resource?.OwnerScope;
        if (!accessPolicy.CanAccessUnit(user, unit))
        {
            return new DeliveryResult<VideoJobStatusDto>(DeliveryStatus.Forbidden, null);
        }

        var currentUserId = ResolveUserIdentity(user);
        var isRequester = !string.IsNullOrWhiteSpace(job.CreatedByUserId) &&
                          !string.IsNullOrWhiteSpace(currentUserId) &&
                          string.Equals(job.CreatedByUserId, currentUserId, StringComparison.OrdinalIgnoreCase);

        // Review Condition #1: Same-unit non-requesters only receive minimal processing status;
        // never expose another request's ContextId, FileName, AttachmentId, WorkspacePath, or raw errors.
        var dto = isRequester
            ? new VideoJobStatusDto(
                JobId: job.Id,
                JobType: job.JobType,
                Status: job.Status.ToString(),
                ResourceId: job.ResourceId,
                ResourceStatus: job.Resource?.Status.ToString(),
                CreatedAtUtc: job.CreatedAtUtc,
                UpdatedAtUtc: job.UpdatedAtUtc,
                AttemptCount: job.AttemptCount,
                AttachmentId: job.AttachmentId,
                ContextId: job.ContextId,
                ContextUnit: job.ContextUnit,
                FileName: job.FileName,
                ErrorSummary: SanitizeErrorSummary(job.Status, job.LastError))
            : new VideoJobStatusDto(
                JobId: job.Id,
                JobType: job.JobType,
                Status: job.Status.ToString(),
                ResourceId: job.ResourceId,
                ResourceStatus: job.Resource?.Status.ToString(),
                CreatedAtUtc: job.CreatedAtUtc,
                UpdatedAtUtc: job.UpdatedAtUtc,
                AttemptCount: null,
                AttachmentId: null,
                ContextId: null,
                ContextUnit: null,
                FileName: null,
                ErrorSummary: null);

        return new DeliveryResult<VideoJobStatusDto>(DeliveryStatus.Ok, dto);
    }

    internal static string? ResolveUserIdentity(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? user.Identity?.Name
        ?? user.FindFirstValue(ClaimTypes.Email);

    private static string? SanitizeErrorSummary(ResourceJobStatus status, string? lastError)
    {
        if (status != ResourceJobStatus.Failed || string.IsNullOrWhiteSpace(lastError))
        {
            return null;
        }

        // Return a safe, bounded summary without host paths or stack traces.
        var firstLine = lastError.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        if (string.IsNullOrWhiteSpace(firstLine))
        {
            return "Video processing failed.";
        }

        if (firstLine.Contains(":\\", StringComparison.Ordinal) ||
            firstLine.Contains("/workspace-data", StringComparison.OrdinalIgnoreCase) ||
            firstLine.Contains("Exception", StringComparison.OrdinalIgnoreCase))
        {
            return "Video processing failed.";
        }

        return firstLine.Length <= 200 ? firstLine : firstLine[..200];
    }
}
