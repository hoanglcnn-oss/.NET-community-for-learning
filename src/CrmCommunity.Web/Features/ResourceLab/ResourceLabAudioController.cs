using CrmCommunity.Web.Services.Delivery;
using CrmCommunity.Web.Services.Processing.AudioVideo.Audio;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CrmCommunity.Web.Features.ResourceLab;

[Authorize]
public sealed class ResourceLabAudioController(
    AudioUploadPipelineService audioUploadPipeline,
    AudioDeliveryService audioDeliveryService,
    IResourceAccessPolicy accessPolicy,
    ILogger<ResourceLabAudioController> logger) : Controller
{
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
        Response.Headers.ContentDisposition = ResourceContentDisposition.BuildSafeContentDisposition(audio.Meta.FileName, isAttachment, "audio.webm");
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
}
