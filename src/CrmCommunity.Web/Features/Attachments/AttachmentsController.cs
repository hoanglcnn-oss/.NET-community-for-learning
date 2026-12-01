using CrmCommunity.Web.Common.Abstractions;
using CrmCommunity.Web.Data;
using CrmCommunity.Web.Data.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Features.Attachments;

[Authorize]
public sealed class AttachmentsController(
    AppDbContext db,
    ICurrentUser currentUser,
    IGroupAuthorizationService groupAuth,
    IFileStorage fileStorage,
    ILogger<AttachmentsController> logger) : Controller
{
    [HttpGet("/Attachments/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, bool inline = false, CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        var attachment = await db.Attachments
            .AsNoTracking()
            .Where(a => a.Id == id && a.Status == AttachmentStatus.Ready && a.Post.DeletedAtUtc == null)
            .Select(a => new
            {
                a.Id,
                a.OriginalFileName,
                a.ContentType,
                a.StorageKey
            })
            .FirstOrDefaultAsync(ct);

        if (attachment is null)
        {
            return NotFound();
        }

        if (!await groupAuth.CanDownloadAttachmentAsync(userId, id, ct))
        {
            logger.LogWarning(
                "Authorization denied for user {UserId} accessing attachment {AttachmentId}.",
                userId,
                id);
            return Forbid();
        }

        var stream = await fileStorage.OpenReadAsync(attachment.StorageKey, ct);
        if (stream is null)
        {
            logger.LogError(
                "Attachment metadata {AttachmentId} references missing storage object {StorageKey}.",
                id,
                attachment.StorageKey);
            return NotFound();
        }

        Response.Headers["Cache-Control"] = "private, no-store";
        Response.Headers["Pragma"] = "no-cache";
        Response.Headers["X-Content-Type-Options"] = "nosniff";

        if (inline && AttachmentPolicy.IsInlineImageContentType(attachment.ContentType))
        {
            return File(stream, attachment.ContentType);
        }

        return File(stream, attachment.ContentType, fileDownloadName: attachment.OriginalFileName);
    }
}
