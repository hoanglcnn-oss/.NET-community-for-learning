using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Delivery;
using CrmCommunity.Web.Services.Lifecycle;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Features.ResourceLab;

[Authorize]
public sealed class ResourceLabController(
    ImageDeliveryService deliveryService,
    DocumentDeliveryService documentDeliveryService,
    VideoDeliveryService videoDeliveryService,
    AudioDeliveryService audioDeliveryService,
    LifecycleQueryService lifecycleQueryService,
    IResourceAccessPolicy accessPolicy,
    IOptions<LifecycleOptions> lifecycleOptions) : Controller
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
}
