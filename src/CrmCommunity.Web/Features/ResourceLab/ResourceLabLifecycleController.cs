using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Delivery;
using CrmCommunity.Web.Services.Lifecycle;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Features.ResourceLab;

[Authorize]
public sealed class ResourceLabLifecycleController(
    LifecycleQueryService lifecycleQueryService,
    ResourceLifecycleService lifecycleService,
    ResourceGarbageCollectionService gcService,
    ResourceAvailabilityVerificationService availabilityService,
    OrphanDiscoveryService orphanDiscoveryService,
    IResourceAccessPolicy accessPolicy,
    IOptions<ObjectStorageOptions> storageOptions,
    IOptions<LifecycleOptions> lifecycleOptions) : Controller
{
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
