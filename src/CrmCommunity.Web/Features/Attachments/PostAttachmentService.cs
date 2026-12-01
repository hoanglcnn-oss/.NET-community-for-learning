using System.Diagnostics;
using CrmCommunity.Web.Common.Abstractions;
using CrmCommunity.Web.Data;
using CrmCommunity.Web.Data.Entities;

namespace CrmCommunity.Web.Features.Attachments;

public sealed record AttachmentUploadInput(string FileName, long Length, Stream Content);

public sealed record CreatePostResult(bool Succeeded, Guid? PostId = null, string? ErrorMessage = null);

public interface IPostAttachmentService
{
    Task<CreatePostResult> CreatePostAsync(
        Guid userId,
        Guid groupId,
        string content,
        AttachmentUploadInput? attachment,
        CancellationToken ct = default);
}

public sealed class PostAttachmentService(
    AppDbContext db,
    IFileStorage fileStorage,
    IAttachmentValidator validator,
    TimeProvider timeProvider,
    ILogger<PostAttachmentService> logger) : IPostAttachmentService
{
    public async Task<CreatePostResult> CreatePostAsync(
        Guid userId,
        Guid groupId,
        string content,
        AttachmentUploadInput? attachment,
        CancellationToken ct = default)
    {
        AttachmentValidationResult? validation = null;
        if (attachment is not null)
        {
            validation = validator.Validate(attachment.FileName, attachment.Length, attachment.Content);
            if (!validation.IsValid)
            {
                return new CreatePostResult(false, ErrorMessage: validation.ErrorMessage);
            }
        }

        var now = timeProvider.GetUtcNow();
        var postId = Guid.NewGuid();
        StoredFileResult? stored = null;

        if (attachment is not null)
        {
            if (attachment.Content.CanSeek)
            {
                attachment.Content.Position = 0;
            }

            stored = await fileStorage.SaveAsync(attachment.Content, now, ct);
        }

        try
        {
            var post = new Post
            {
                Id = postId,
                GroupId = groupId,
                AuthorUserId = userId,
                Content = content.Trim(),
                CreatedAtUtc = now
            };

            db.Posts.Add(post);

            if (stored is not null && validation is not null)
            {
                db.Attachments.Add(new Attachment
                {
                    Id = Guid.NewGuid(),
                    PostId = postId,
                    UploadedByUserId = userId,
                    OriginalFileName = validation.SafeOriginalFileName!,
                    ContentType = validation.CanonicalContentType!,
                    SizeBytes = stored.SizeBytes,
                    Sha256Hash = stored.Sha256Hash,
                    StorageProvider = fileStorage.ProviderName,
                    StorageKey = stored.StorageKey,
                    Status = AttachmentStatus.Ready,
                    CreatedAtUtc = now
                });
            }

            await db.SaveChangesAsync(ct);
            return new CreatePostResult(true, PostId: postId);
        }
        catch (Exception ex)
        {
            if (stored is not null)
            {
                logger.LogError(
                    ex,
                    "DB commit failed after storing attachment {StorageKey} for post {PostId} by user {UserId} (TraceId={TraceId}). Running compensating delete.",
                    stored.StorageKey,
                    postId,
                    userId,
                    Activity.Current?.Id);

                try
                {
                    await fileStorage.DeleteAsync(stored.StorageKey, CancellationToken.None);
                    logger.LogInformation(
                        "Compensating delete removed orphaned file {StorageKey} for failed post {PostId}.",
                        stored.StorageKey,
                        postId);
                }
                catch (Exception cleanupEx)
                {
                    logger.LogError(
                        cleanupEx,
                        "Failed compensating delete for orphaned file {StorageKey} (PostId={PostId}).",
                        stored.StorageKey,
                        postId);
                }
            }

            throw;
        }
    }
}
