using System.Text;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Delivery;
using CrmCommunity.Web.Services.Lifecycle;
using CrmCommunity.Web.Services.Processing;
using CrmCommunity.Web.Services.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace CrmCommunity.Web.Features.ResourceLab;

[Authorize]
public sealed class ResourceLabController(
    ImageUploadPipelineService uploadPipeline,
    DocumentUploadPipelineService documentUploadPipeline,
    VideoUploadPipelineService videoUploadPipeline,
    AudioUploadPipelineService audioUploadPipeline,
    ImageDeliveryService deliveryService,
    DocumentDeliveryService documentDeliveryService,
    VideoDeliveryService videoDeliveryService,
    AudioDeliveryService audioDeliveryService,
    VideoJobStatusService videoJobStatusService,
    LifecycleQueryService lifecycleQueryService,
    ResourceLifecycleService lifecycleService,
    ResourceGarbageCollectionService gcService,
    ResourceAvailabilityVerificationService availabilityService,
    OrphanDiscoveryService orphanDiscoveryService,
    IResourceAccessPolicy accessPolicy,
    IOptions<ObjectStorageOptions> storageOptions,
    IOptions<LifecycleOptions> lifecycleOptions,
    ILogger<ResourceLabController> logger) : Controller
{
    [HttpGet("/ResourceLab")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewData["AllowedUnits"] = accessPolicy.GetAllowedUnits(User);
        ViewData["IsLifecycleAdmin"] = accessPolicy.IsLifecycleAdmin(User);
        ViewData["DefaultGcBatchLimit"] = lifecycleOptions.Value.DeleteBatchSize;
        ViewData["LifecycleOverview"] = await lifecycleQueryService.GetOverviewAsync(User, ct);
        var attachments = await deliveryService.ListAccessibleAttachmentsAsync(User, ct);
        ViewData["Documents"] = await documentDeliveryService.ListAccessibleDocumentsAsync(User, ct);
        ViewData["Videos"] = await videoDeliveryService.ListAccessibleVideosAsync(User, ct);
        ViewData["Audios"] = await audioDeliveryService.ListAccessibleAudiosAsync(User, ct);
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

    [HttpPost("/resourcelab/audios/upload")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(105_906_176)]
    [RequestFormLimits(MultipartBodyLengthLimit = 105_906_176)]
    public async Task<IActionResult> UploadAudio(
        [FromForm] IFormFile? file,
        [FromForm] string? ownerScope = "LAB00001",
        [FromForm] string contextId = "audio-poc-01",
        [FromForm] string? profileId = null,
        [FromForm] string? inputMode = null,
        CancellationToken ct = default)
    {
        var mode = string.Equals(inputMode, nameof(AudioInputMode.VideoExtraction), StringComparison.OrdinalIgnoreCase)
            ? AudioInputMode.VideoExtraction
            : AudioInputMode.Audio;
        if (!string.IsNullOrWhiteSpace(inputMode) &&
            !string.Equals(inputMode, nameof(AudioInputMode.Audio), StringComparison.OrdinalIgnoreCase) &&
            mode != AudioInputMode.VideoExtraction)
            return BadRequest(new { error = "Unsupported audio input mode." });

        ownerScope = ownerScope?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(ownerScope) || !accessPolicy.CanAccessUnit(User, ownerScope))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (file is null || file.Length <= 0)
        {
            return BadRequest(new { error = "File is required." });
        }

        var maxRequestBytes = mode == AudioInputMode.VideoExtraction
            ? 100L * 1024 * 1024 + 1024 * 1024
            : 25L * 1024 * 1024 + 1024 * 1024;
        if (file.Length > maxRequestBytes)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new { error = "Upload exceeds the request size limit for the selected mode." });
        }

        var safeFileName = Path.GetFileName(file.FileName);
        if (string.IsNullOrWhiteSpace(safeFileName))
        {
            safeFileName = "audio.webm";
        }

        await using var stream = file.OpenReadStream();
        AudioUploadResult result;
        try
        {
            result = await audioUploadPipeline.UploadAsync(new AudioUploadRequest(
                Content: stream,
                FileName: safeFileName,
                OwnerModule: "mxh",
                OwnerScope: ownerScope,
                ContextId: string.IsNullOrWhiteSpace(contextId) ? "audio-poc-01" : contextId.Trim(),
                ContextUnit: ownerScope,
                ProfileIdOverride: string.IsNullOrWhiteSpace(profileId) ? null : profileId.Trim(),
                InputMode: mode), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Audio upload failed before a publication result was produced.");
            return StatusCode(StatusCodes.Status500InternalServerError,
                new { error = "Audio upload could not be completed. Try again later." });
        }

        var statusCode = result.Outcome switch
        {
            AudioUploadOutcome.PublishedNew or
            AudioUploadOutcome.ReusedReady or
            AudioUploadOutcome.RestoredFromPendingDeletion => StatusCodes.Status200OK,
            AudioUploadOutcome.AlreadyPending => StatusCodes.Status202Accepted,
            AudioUploadOutcome.FailedStorageOrPublish => StatusCodes.Status500InternalServerError,
            _ => StatusCodes.Status400BadRequest
        };

        var publicDetail = result.Outcome switch
        {
            AudioUploadOutcome.RejectedIngest => "Upload could not be accepted. Check the file and try again.",
            AudioUploadOutcome.RejectedNotAudio or AudioUploadOutcome.RejectedInvalidAudio =>
                mode == AudioInputMode.VideoExtraction
                    ? "The video is invalid, unsupported, too long, or has no valid audio stream."
                    : "The file is not valid supported audio.",
            AudioUploadOutcome.AlreadyPending => "An upload for this audio is already in progress.",
            AudioUploadOutcome.FailedStorageOrPublish => "Audio upload could not be published. Try again later.",
            _ => null
        };

        return StatusCode(statusCode, new
        {
            outcome = result.Outcome.ToString(),
            resourceId = result.ResourceId,
            attachmentId = result.AttachmentId,
            detail = publicDetail
        });
    }

    [HttpGet("/resourcelab/audios/{attachmentId:guid}/meta")]
    public async Task<IActionResult> GetAudioMetadata(Guid attachmentId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        var result = await audioDeliveryService.GetAudioMetadataAsync(attachmentId, User, ct);
        return result.Status switch
        {
            DeliveryStatus.Ok => Ok(result.Value),
            DeliveryStatus.Forbidden => StatusCode(StatusCodes.Status403Forbidden),
            _ => NotFound()
        };
    }

    [HttpGet("/resourcelab/audios/{attachmentId:guid}/content")]
    [HttpHead("/resourcelab/audios/{attachmentId:guid}/content")]
    public async Task<IActionResult> GetAudioContent(
        Guid attachmentId,
        [FromQuery] string? disposition = null,
        [FromQuery] string? mode = null,
        CancellationToken ct = default)
    {
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers.XContentTypeOptions = "nosniff";

        var isHead = HttpMethods.IsHead(Request.Method);
        var resolved = await audioDeliveryService.ResolveAuthorizedAudioAsync(attachmentId, User, ct);
        if (resolved.Status == DeliveryStatus.Forbidden)
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (resolved.Status != DeliveryStatus.Ok || resolved.Value is null)
        {
            return NotFound();
        }

        var audio = resolved.Value;
        var totalLength = audio.Meta.CanonicalSizeBytes;
        var isAttachment = string.Equals(disposition, "attachment", StringComparison.OrdinalIgnoreCase);
        var contentType = string.IsNullOrWhiteSpace(audio.Meta.ContentType) ? "audio/webm" : audio.Meta.ContentType;
        if (string.Equals(mode, "presigned", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { error = "Audio delivery is proxy-only; presigned URLs are not supported." });
        }

        Response.Headers.AcceptRanges = "bytes";
        Response.Headers.ContentDisposition = BuildSafeContentDisposition(audio.Meta.FileName, isAttachment, "audio.webm");
        if (!string.IsNullOrWhiteSpace(audio.Meta.ETag))
        {
            Response.Headers.ETag = audio.Meta.ETag;
        }

        if (isHead)
        {
            Response.ContentType = contentType;
            Response.ContentLength = totalLength;
            return new EmptyResult();
        }

        var parsedRange = HttpByteRangeParser.Parse(
            Request.Headers.Range.ToString(),
            Request.Headers.IfRange.ToString(),
            totalLength);

        if (parsedRange.Kind == ByteRangeResolution.Unsatisfiable)
        {
            Response.Headers.ContentRange = $"bytes */{totalLength}";
            return StatusCode(StatusCodes.Status416RangeNotSatisfiable);
        }

        var s3Range = parsedRange.Kind == ByteRangeResolution.Partial
            ? new ObjectByteRange(parsedRange.Start, parsedRange.End)
            : null;

        ObjectReadResult? opened;
        try
        {
            opened = await audioDeliveryService.OpenContentAsync(audio, s3Range, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to read audio content for attachment {AttachmentId} ({ObjectKey}).", attachmentId, audio.ObjectKey);
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "Failed to read audio content from storage." });
        }

        if (opened is null)
        {
            return NotFound();
        }

        var expectedLength = parsedRange.ContentLength;
        var expectedStatus = parsedRange.Kind == ByteRangeResolution.Partial
            ? StatusCodes.Status206PartialContent
            : StatusCodes.Status200OK;
        var expectedContentRange = parsedRange.Kind == ByteRangeResolution.Partial
            ? $"bytes {parsedRange.Start}-{parsedRange.End}/{totalLength}"
            : null;
        if (opened.StatusCode != expectedStatus ||
            opened.ContentLength != expectedLength ||
            !string.Equals(opened.ContentRange, expectedContentRange, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning(
                "Storage response mismatch for audio attachment {AttachmentId} ({ObjectKey}): expected status {ExpectedStatus}, length {ExpectedLength}, range {ExpectedRange}; got status {ActualStatus}, length {ActualLength}, range {ActualRange}.",
                attachmentId,
                audio.ObjectKey,
                expectedStatus,
                expectedLength,
                expectedContentRange,
                opened.StatusCode,
                opened.ContentLength,
                opened.ContentRange);
            await opened.DisposeAsync();
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "Storage returned an inconsistent audio response." });
        }

        HttpContext.Response.RegisterForDisposeAsync(opened);
        if (parsedRange.Kind == ByteRangeResolution.Partial)
        {
            Response.StatusCode = StatusCodes.Status206PartialContent;
            Response.Headers.ContentRange = $"bytes {parsedRange.Start}-{parsedRange.End}/{totalLength}";
        }

        Response.ContentLength = expectedLength;
        return File(opened.Content, contentType, enableRangeProcessing: false);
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

    [HttpGet("/resourcelab/documents/{attachmentId:guid}/meta")]
    public async Task<IActionResult> GetDocumentMetadata(Guid attachmentId, CancellationToken ct)
    {
        var result = await documentDeliveryService.GetDocumentMetadataAsync(attachmentId, User, ct);
        return result.Status switch
        {
            DeliveryStatus.Ok => Ok(result.Value),
            DeliveryStatus.Forbidden => StatusCode(StatusCodes.Status403Forbidden),
            _ => NotFound()
        };
    }

    [HttpGet("/resourcelab/documents/{attachmentId:guid}/content")]
    [HttpHead("/resourcelab/documents/{attachmentId:guid}/content")]
    public async Task<IActionResult> GetDocumentContent(
        Guid attachmentId,
        [FromQuery] string? disposition = null,
        [FromQuery] string? mode = null,
        CancellationToken ct = default)
    {
        var isHead = HttpMethods.IsHead(Request.Method);

        if (!isHead && string.Equals(mode, "presigned", StringComparison.OrdinalIgnoreCase))
        {
            var ttlSeconds = storageOptions.Value.DefaultPresignedExpirySeconds;
            var presigned = await documentDeliveryService.GetPresignedReadUrlAsync(
                attachmentId,
                User,
                TimeSpan.FromSeconds(ttlSeconds),
                ct);

            Response.Headers.CacheControl = "no-store";
            return presigned.Status switch
            {
                DeliveryStatus.Ok => Ok(new { url = presigned.Value, expiresInSeconds = ttlSeconds }),
                DeliveryStatus.Forbidden => StatusCode(StatusCodes.Status403Forbidden),
                _ => NotFound()
            };
        }

        var resolved = await documentDeliveryService.ResolveAuthorizedDocumentAsync(attachmentId, User, ct);
        if (resolved.Status == DeliveryStatus.Forbidden)
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (resolved.Status != DeliveryStatus.Ok || resolved.Value is null)
        {
            return NotFound();
        }

        var doc = resolved.Value;
        var totalLength = doc.Meta.CanonicalSizeBytes;
        var isAttachment = string.Equals(disposition, "attachment", StringComparison.OrdinalIgnoreCase);

        if (isHead)
        {
            Response.Headers.XContentTypeOptions = "nosniff";
            Response.Headers.AcceptRanges = "bytes";
            Response.Headers.ContentDisposition = BuildSafeContentDisposition(doc.Meta.FileName, isAttachment);
            Response.Headers.CacheControl = "private, max-age=300";
            if (!string.IsNullOrWhiteSpace(doc.Meta.ETag))
            {
                Response.Headers.ETag = doc.Meta.ETag;
            }

            Response.ContentType = "application/pdf";
            Response.ContentLength = totalLength;
            return new EmptyResult();
        }

        var parsedRange = HttpByteRangeParser.Parse(
            Request.Headers.Range.ToString(),
            Request.Headers.IfRange.ToString(),
            totalLength);

        if (parsedRange.Kind == ByteRangeResolution.Unsatisfiable)
        {
            Response.Headers.XContentTypeOptions = "nosniff";
            Response.Headers.AcceptRanges = "bytes";
            Response.Headers.ContentRange = $"bytes */{totalLength}";
            return StatusCode(StatusCodes.Status416RangeNotSatisfiable);
        }

        var s3Range = parsedRange.Kind == ByteRangeResolution.Partial
            ? new ObjectByteRange(parsedRange.Start, parsedRange.End)
            : null;

        ObjectReadResult? opened;
        try
        {
            opened = await documentDeliveryService.OpenContentAsync(doc, s3Range, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to read document content for attachment {AttachmentId} ({ObjectKey}).", attachmentId, doc.ObjectKey);
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "Failed to read document content from storage." });
        }

        if (opened is null)
        {
            return NotFound();
        }

        var expectedLength = parsedRange.ContentLength;
        if (opened.ContentLength != expectedLength)
        {
            logger.LogWarning(
                "Storage response length mismatch for attachment {AttachmentId} ({ObjectKey}): expected {ExpectedLength}, got {ActualLength}.",
                attachmentId,
                doc.ObjectKey,
                expectedLength,
                opened.ContentLength);
            await opened.DisposeAsync();
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "Storage response length mismatch." });
        }

        HttpContext.Response.RegisterForDisposeAsync(opened);
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.AcceptRanges = "bytes";
        Response.Headers.ContentDisposition = BuildSafeContentDisposition(doc.Meta.FileName, isAttachment);
        Response.Headers.CacheControl = "private, max-age=300";
        if (!string.IsNullOrWhiteSpace(doc.Meta.ETag))
        {
            Response.Headers.ETag = doc.Meta.ETag;
        }

        if (parsedRange.Kind == ByteRangeResolution.Partial)
        {
            Response.StatusCode = StatusCodes.Status206PartialContent;
            Response.Headers.ContentRange = $"bytes {parsedRange.Start}-{parsedRange.End}/{totalLength}";
        }

        Response.ContentLength = expectedLength;
        return File(opened.Content, "application/pdf", enableRangeProcessing: false);
    }

    private static string BuildSafeContentDisposition(string? rawFileName, bool isAttachment, string defaultFileName = "document.pdf")
    {
        var baseName = Path.GetFileName(rawFileName ?? string.Empty);
        var cleaned = new StringBuilder(baseName.Length);
        foreach (var ch in baseName)
        {
            if (!char.IsControl(ch) && ch is not ('/' or '\\' or '"' or ';'))
            {
                cleaned.Append(ch);
            }
        }

        var safeName = cleaned.ToString().Trim();
        if (string.IsNullOrWhiteSpace(safeName))
        {
            safeName = defaultFileName;
        }

        var asciiBuilder = new StringBuilder(safeName.Length);
        foreach (var ch in safeName)
        {
            asciiBuilder.Append(ch is >= ' ' and <= '~' ? ch : '_');
        }

        var header = new ContentDispositionHeaderValue(isAttachment ? "attachment" : "inline")
        {
            FileName = asciiBuilder.ToString(),
            FileNameStar = safeName
        };
        return header.ToString();
    }

    [HttpGet("/resourcelab/lifecycle/overview")]
    public async Task<IActionResult> GetLifecycleOverview(CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        var overview = await lifecycleQueryService.GetOverviewAsync(User, ct);
        return Ok(overview);
    }

    [HttpPost("/resourcelab/lifecycle/attachments/{attachmentId:guid}/soft-delete")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SoftDeleteAttachment(Guid attachmentId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        var contextUnit = await lifecycleQueryService.GetAttachmentContextUnitAsync(attachmentId, ct);
        if (contextUnit is null)
        {
            return NotFound();
        }

        if (!accessPolicy.CanAccessUnit(User, contextUnit))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var result = await lifecycleService.SoftDeleteAttachmentAsync(attachmentId, ct);
        return result.Outcome switch
        {
            AttachmentMutationOutcome.NotFound => NotFound(),
            AttachmentMutationOutcome.SoftDeleted or
            AttachmentMutationOutcome.AlreadySoftDeleted or
            AttachmentMutationOutcome.Released => Ok(result),
            _ => Conflict(result)
        };
    }

    [HttpPost("/resourcelab/lifecycle/attachments/{attachmentId:guid}/restore")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RestoreAttachment(Guid attachmentId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        var contextUnit = await lifecycleQueryService.GetAttachmentContextUnitAsync(attachmentId, ct);
        if (contextUnit is null)
        {
            return NotFound();
        }

        if (!accessPolicy.CanAccessUnit(User, contextUnit))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var result = await lifecycleService.RestoreAttachmentAsync(attachmentId, ct);
        return result.Outcome switch
        {
            AttachmentMutationOutcome.NotFound => NotFound(),
            AttachmentMutationOutcome.Restored or
            AttachmentMutationOutcome.AlreadyActive => Ok(result),
            _ => Conflict(result)
        };
    }

    [HttpPost("/resourcelab/lifecycle/attachments/{attachmentId:guid}/release")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ReleaseAttachmentEarly(
        Guid attachmentId,
        [FromForm] bool confirmEarlyRelease = false,
        CancellationToken ct = default)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!accessPolicy.IsLifecycleAdmin(User))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!confirmEarlyRelease)
        {
            return BadRequest(new { error = "Explicit confirmation (confirmEarlyRelease=true) is required to bypass retention." });
        }

        var result = await lifecycleService.ReleaseAttachmentAsync(attachmentId, allowEarlyRelease: true, ct);
        return result.Outcome switch
        {
            AttachmentMutationOutcome.NotFound => NotFound(),
            AttachmentMutationOutcome.Released or
            AttachmentMutationOutcome.AlreadyReleased => Ok(result),
            _ => Conflict(result)
        };
    }

    [HttpPost("/resourcelab/lifecycle/resources/{resourceId:guid}/hold")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetResourceHold(
        Guid resourceId,
        [FromForm] bool? isOnHold,
        [FromForm] DateTimeOffset? holdUntilUtc = null,
        [FromForm] string? reason = null,
        CancellationToken ct = default)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!accessPolicy.IsLifecycleAdmin(User))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!ModelState.IsValid || !isOnHold.HasValue)
        {
            return BadRequest(new { error = "Valid boolean 'isOnHold' is required." });
        }

        var result = await lifecycleService.SetResourceHoldAsync(resourceId, isOnHold.Value, holdUntilUtc, reason, ct);
        if (!result.Found)
        {
            return NotFound();
        }

        return result.Updated ? Ok(result) : Conflict(result);
    }

    [HttpPost("/resourcelab/lifecycle/resources/{resourceId:guid}/verify-availability")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> VerifyResourceAvailability(Guid resourceId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!accessPolicy.IsLifecycleAdmin(User))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var result = await availabilityService.VerifyResourceAvailabilityAsync(resourceId, ct);
        return result.Outcome == AvailabilityVerificationOutcome.NotFound ? NotFound() : Ok(result);
    }

    [HttpPost("/resourcelab/lifecycle/gc/dry-run")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> PreviewGarbageCollection(
        [FromForm] int? maxCount = null,
        CancellationToken ct = default)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!accessPolicy.IsLifecycleAdmin(User))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var report = await gcService.PreviewEligibleForGcAsync(maxCount, ct);
        return Ok(report);
    }

    [HttpPost("/resourcelab/lifecycle/gc/execute")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ExecuteGarbageCollection(
        [FromForm] bool confirmPhysicalDelete = false,
        [FromForm] int? maxBatchSize = null,
        CancellationToken ct = default)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!accessPolicy.IsLifecycleAdmin(User))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!confirmPhysicalDelete)
        {
            return BadRequest(new { error = "Explicit confirmation (confirmPhysicalDelete=true) is required before executing system-wide GC batch." });
        }

        if (!lifecycleOptions.Value.PhysicalDeleteEnabled || !storageOptions.Value.DeleteEnabled)
        {
            return Conflict(new
            {
                error = "Physical deletion is disabled by server configuration (Lifecycle:PhysicalDeleteEnabled and ObjectStorage:DeleteEnabled must both be true).",
                physicalDeleteEnabled = lifecycleOptions.Value.PhysicalDeleteEnabled,
                storageDeleteEnabled = storageOptions.Value.DeleteEnabled
            });
        }

        var report = await gcService.RunGarbageCollectionAsync(maxBatchSize, ct);
        return Ok(report);
    }

    [HttpPost("/resourcelab/lifecycle/gc/retry-deleting")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RetryDeletingResources(
        [FromForm] bool confirmPhysicalDelete = false,
        [FromForm] bool forceRetryMaxed = false,
        [FromForm] bool confirmForceRetryMaxed = false,
        [FromForm] int? maxBatchSize = null,
        CancellationToken ct = default)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!accessPolicy.IsLifecycleAdmin(User))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!confirmPhysicalDelete)
        {
            return BadRequest(new { error = "Explicit confirmation (confirmPhysicalDelete=true) is required before retrying physical deletion." });
        }

        if (forceRetryMaxed && !confirmForceRetryMaxed)
        {
            return BadRequest(new { error = "Explicit confirmation (confirmForceRetryMaxed=true) is required when forceRetryMaxed=true." });
        }

        if (!lifecycleOptions.Value.PhysicalDeleteEnabled || !storageOptions.Value.DeleteEnabled)
        {
            return Conflict(new
            {
                error = "Physical deletion is disabled by server configuration (Lifecycle:PhysicalDeleteEnabled and ObjectStorage:DeleteEnabled must both be true).",
                physicalDeleteEnabled = lifecycleOptions.Value.PhysicalDeleteEnabled,
                storageDeleteEnabled = storageOptions.Value.DeleteEnabled
            });
        }

        var report = await gcService.RetryDeletingResourcesAsync(forceRetryMaxed, maxBatchSize, ct);
        return Ok(report);
    }

    [HttpPost("/resourcelab/lifecycle/orphan/dry-run")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RunOrphanDiscoveryDryRun(
        [FromForm] string? subPrefix = null,
        [FromForm] int? maxObjects = null,
        CancellationToken ct = default)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!accessPolicy.IsLifecycleAdmin(User))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        try
        {
            var report = await orphanDiscoveryService.DiscoverOrphansDryRunAsync(
                string.IsNullOrWhiteSpace(subPrefix) ? null : subPrefix.Trim(),
                maxObjects,
                ct);
            return Ok(report);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { error = ex.Message });
        }
    }
}
