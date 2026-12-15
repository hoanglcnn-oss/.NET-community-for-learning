using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Delivery;
using CrmCommunity.Web.Services.Processing;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Features.ResourceLab;

[Authorize]
public sealed class ResourceLabController(
    ImageUploadPipelineService uploadPipeline,
    DocumentUploadPipelineService documentUploadPipeline,
    ImageDeliveryService deliveryService,
    IResourceAccessPolicy accessPolicy,
    IOptions<ObjectStorageOptions> storageOptions) : Controller
{
    [HttpGet("/ResourceLab")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewData["AllowedUnits"] = accessPolicy.GetAllowedUnits(User);
        var attachments = await deliveryService.ListAccessibleAttachmentsAsync(User, ct);
        return View(attachments);
    }

    [HttpPost("/resourcelab/images/upload")]
    public async Task<IActionResult> UploadImage(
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
        var result = await uploadPipeline.UploadAsync(new ImageUploadRequest(
            Content: stream,
            FileName: Path.GetFileName(file.FileName),
            OwnerModule: "mxh",
            OwnerScope: ownerScope.Trim(),
            ContextId: string.IsNullOrWhiteSpace(contextId) ? "post-poc" : contextId.Trim(),
            ContextUnit: ownerScope.Trim(),
            ProfileIdOverride: string.IsNullOrWhiteSpace(profileId) ? null : profileId.Trim()), ct);

        var statusCode = result.Outcome switch
        {
            ImageUploadOutcome.PublishedNew or
            ImageUploadOutcome.ReusedReady or
            ImageUploadOutcome.RestoredFromPendingDeletion => StatusCodes.Status200OK,
            ImageUploadOutcome.AlreadyPending => StatusCodes.Status202Accepted,
            ImageUploadOutcome.FailedStorageOrPublish => StatusCodes.Status500InternalServerError,
            _ => StatusCodes.Status400BadRequest
        };

        return StatusCode(statusCode, new
        {
            outcome = result.Outcome.ToString(),
            resourceId = result.ResourceId,
            attachmentId = result.AttachmentId,
            sourceSha256 = result.SourceSha256,
            sourceSizeBytes = result.SourceSizeBytes,
            detail = result.Detail,
            variants = result.Variants
        });
    }

    [HttpPost("/resourcelab/documents/upload")]
    [RequestSizeLimit(53_477_376)]
    [RequestFormLimits(MultipartBodyLengthLimit = 53_477_376)]
    public async Task<IActionResult> UploadDocument(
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
        var result = await documentUploadPipeline.UploadAsync(new DocumentUploadRequest(
            Content: stream,
            FileName: Path.GetFileName(file.FileName),
            OwnerModule: "mxh",
            OwnerScope: ownerScope.Trim(),
            ContextId: string.IsNullOrWhiteSpace(contextId) ? "post-poc" : contextId.Trim(),
            ContextUnit: ownerScope.Trim(),
            ProfileIdOverride: string.IsNullOrWhiteSpace(profileId) ? null : profileId.Trim()), ct);

        var statusCode = result.Outcome switch
        {
            DocumentUploadOutcome.PublishedNew or
            DocumentUploadOutcome.ReusedReady or
            DocumentUploadOutcome.RestoredFromPendingDeletion => StatusCodes.Status200OK,
            DocumentUploadOutcome.AlreadyPending => StatusCodes.Status202Accepted,
            DocumentUploadOutcome.FailedStorageOrPublish => StatusCodes.Status500InternalServerError,
            _ => StatusCodes.Status400BadRequest
        };

        return StatusCode(statusCode, new
        {
            outcome = result.Outcome.ToString(),
            resourceId = result.ResourceId,
            attachmentId = result.AttachmentId,
            sourceSha256 = result.SourceSha256,
            sourceSizeBytes = result.SourceSizeBytes,
            detail = result.Detail,
            canonicalObject = result.CanonicalObject,
            inspection = result.Inspection
        });
    }

    [HttpGet("/resourcelab/attachments/{attachmentId:guid}/meta")]
    public async Task<IActionResult> GetAttachmentMetadata(Guid attachmentId, CancellationToken ct)
    {
        var result = await deliveryService.GetAttachmentMetadataAsync(attachmentId, User, ct);
        return result.Status switch
        {
            DeliveryStatus.Ok => Ok(result.Value),
            DeliveryStatus.Forbidden => StatusCode(StatusCodes.Status403Forbidden),
            _ => NotFound()
        };
    }

    [HttpGet("/resourcelab/attachments/{attachmentId:guid}/variants/{role}")]
    public async Task<IActionResult> GetVariant(
        Guid attachmentId,
        string role,
        [FromQuery] string? mode = null,
        CancellationToken ct = default)
    {
        if (string.Equals(mode, "presigned", StringComparison.OrdinalIgnoreCase))
        {
            var ttlSeconds = storageOptions.Value.DefaultPresignedExpirySeconds;
            var presigned = await deliveryService.GetPresignedVariantUrlAsync(
                attachmentId,
                role,
                User,
                TimeSpan.FromSeconds(ttlSeconds),
                ct);

            return presigned.Status switch
            {
                DeliveryStatus.Ok => Ok(new { url = presigned.Value, expiresInSeconds = ttlSeconds }),
                DeliveryStatus.Forbidden => StatusCode(StatusCodes.Status403Forbidden),
                _ => NotFound()
            };
        }

        var opened = await deliveryService.OpenVariantAsync(attachmentId, role, User, ct);
        if (opened.Status == DeliveryStatus.Forbidden)
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (opened.Status != DeliveryStatus.Ok || opened.Value is null)
        {
            return NotFound();
        }

        HttpContext.Response.RegisterForDisposeAsync(opened.Value);
        Response.Headers.CacheControl = "private, max-age=300";
        if (!string.IsNullOrWhiteSpace(opened.Value.ETag))
        {
            Response.Headers.ETag = opened.Value.ETag;
        }

        var contentType = string.IsNullOrWhiteSpace(opened.Value.ContentType)
            ? "image/webp"
            : opened.Value.ContentType;

        return File(opened.Value.Content, contentType);
    }
}
