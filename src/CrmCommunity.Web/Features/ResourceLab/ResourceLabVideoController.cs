using CrmCommunity.Web.Services.Delivery;
using CrmCommunity.Web.Services.Processing.AudioVideo.Video;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CrmCommunity.Web.Features.ResourceLab;

[Authorize]
public sealed class ResourceLabVideoController(
    VideoUploadPipelineService videoUploadPipeline,
    VideoDeliveryService videoDeliveryService,
    VideoJobStatusService videoJobStatusService,
    IResourceAccessPolicy accessPolicy,
    ILogger<ResourceLabVideoController> logger) : Controller
{
    [HttpPost("/resourcelab/videos/upload")]
    [RequestSizeLimit(105_906_176)]
    [RequestFormLimits(MultipartBodyLengthLimit = 105_906_176)]
    public async Task<IActionResult> UploadVideo(
        [FromForm] IFormFile? file,
        [FromForm] string ownerScope = "LAB00001",
        [FromForm] string contextId = "post-poc",
        [FromForm] string? profileId = null,
        CancellationToken ct = default)
    {
        if (!accessPolicy.CanAccessUnit(User, ownerScope))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (file is null || file.Length == 0)
        {
            return BadRequest(new { error = "File is required." });
        }

        await using var stream = file.OpenReadStream();
        var result = await videoUploadPipeline.UploadAsync(new VideoUploadRequest(
            Content: stream,
            FileName: Path.GetFileName(file.FileName),
            OwnerModule: "mxh",
            OwnerScope: ownerScope.Trim(),
            ContextId: string.IsNullOrWhiteSpace(contextId) ? "post-poc" : contextId.Trim(),
            ContextUnit: ownerScope.Trim(),
            CreatedByUserId: VideoJobStatusService.ResolveUserIdentity(User),
            ProfileIdOverride: string.IsNullOrWhiteSpace(profileId) ? null : profileId.Trim()), ct);

        var statusCode = result.Outcome switch
        {
            VideoUploadOutcome.ReusedReady or
            VideoUploadOutcome.RestoredFromPendingDeletion => StatusCodes.Status200OK,
            VideoUploadOutcome.QueuedNew or
            VideoUploadOutcome.AlreadyPending => StatusCodes.Status202Accepted,
            VideoUploadOutcome.FailedReservation => StatusCodes.Status500InternalServerError,
            _ => StatusCodes.Status400BadRequest
        };

        return StatusCode(statusCode, new
        {
            outcome = result.Outcome.ToString(),
            resourceId = result.ResourceId,
            attachmentId = result.AttachmentId,
            jobId = result.JobId,
            sourceSha256 = result.SourceSha256,
            sourceSizeBytes = result.SourceSizeBytes,
            detail = result.Detail
        });
    }

    [HttpGet("/resourcelab/videos/jobs/{jobId:guid}")]
    public async Task<IActionResult> GetVideoJobStatus(Guid jobId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        var result = await videoJobStatusService.GetJobStatusAsync(jobId, User, ct);
        return result.Status switch
        {
            DeliveryStatus.Ok => Ok(result.Value),
            DeliveryStatus.Forbidden => StatusCode(StatusCodes.Status403Forbidden),
            _ => NotFound()
        };
    }

    [HttpGet("/resourcelab/videos/{attachmentId:guid}/meta")]
    public async Task<IActionResult> GetVideoMetadata(Guid attachmentId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        var result = await videoDeliveryService.GetVideoMetadataAsync(attachmentId, User, ct);
        return result.Status switch
        {
            DeliveryStatus.Ok => Ok(result.Value),
            DeliveryStatus.Forbidden => StatusCode(StatusCodes.Status403Forbidden),
            _ => NotFound()
        };
    }

    [HttpGet("/resourcelab/videos/{attachmentId:guid}/poster")]
    public async Task<IActionResult> GetVideoPoster(Guid attachmentId, CancellationToken ct)
    {
        var resolved = await videoDeliveryService.ResolveAuthorizedPosterAsync(attachmentId, User, ct);
        return await StreamAuthorizedVideoObjectAsync(resolved, attachmentId, ct);
    }

    [HttpGet("/resourcelab/videos/{attachmentId:guid}/hls/{*assetPath}")]
    public async Task<IActionResult> GetVideoHlsAsset(Guid attachmentId, string assetPath, CancellationToken ct)
    {
        var resolved = await videoDeliveryService.ResolveAuthorizedHlsAssetAsync(attachmentId, assetPath, User, ct);
        return await StreamAuthorizedVideoObjectAsync(resolved, attachmentId, ct);
    }

    private async Task<IActionResult> StreamAuthorizedVideoObjectAsync(
        DeliveryResult<AuthorizedVideoObject> resolved,
        Guid attachmentId,
        CancellationToken ct)
    {
        if (resolved.Status == DeliveryStatus.Forbidden)
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (resolved.Status != DeliveryStatus.Ok || resolved.Value is null)
        {
            return NotFound();
        }

        var obj = resolved.Value;
        ObjectReadResult? opened;
        try
        {
            opened = await videoDeliveryService.OpenObjectAsync(obj.ObjectKey, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to read video object for attachment {AttachmentId} ({ObjectKey}).", attachmentId, obj.ObjectKey);
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "Failed to read video content from storage." });
        }

        if (opened is null)
        {
            return NotFound();
        }

        if (opened.ContentLength != obj.SizeBytes)
        {
            logger.LogWarning(
                "Storage length mismatch for video attachment {AttachmentId} ({ObjectKey}): expected {Expected}, got {Actual}.",
                attachmentId,
                obj.ObjectKey,
                obj.SizeBytes,
                opened.ContentLength);
            await opened.DisposeAsync();
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "Storage response length mismatch." });
        }

        HttpContext.Response.RegisterForDisposeAsync(opened);
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.CacheControl = "private, no-store";
        if (!string.IsNullOrWhiteSpace(obj.ETag))
        {
            Response.Headers.ETag = obj.ETag;
        }

        Response.ContentLength = obj.SizeBytes;
        return File(opened.Content, obj.ContentType);
    }
}
