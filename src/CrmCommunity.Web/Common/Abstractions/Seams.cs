using CrmCommunity.Web.Data.Entities;

namespace CrmCommunity.Web.Common.Abstractions;

public interface ICurrentUser
{
    Guid? UserId { get; }
    bool IsAuthenticated { get; }
}

public sealed record StoredFileResult(string StorageKey, long SizeBytes, string Sha256Hash);

public interface IFileStorage
{
    string ProviderName { get; }
    Task<StoredFileResult> SaveAsync(Stream content, DateTimeOffset utcNow, CancellationToken ct = default);
    Task<Stream?> OpenReadAsync(string storageKey, CancellationToken ct = default);
    Task<bool> DeleteAsync(string storageKey, CancellationToken ct = default);
    Task<bool> ExistsAsync(string storageKey, CancellationToken ct = default);
}

public interface IGroupAuthorizationService
{
    Task<GroupRole?> GetActiveRoleAsync(Guid userId, Guid groupId, CancellationToken ct = default);
    Task<bool> IsActiveMemberAsync(Guid userId, Guid groupId, CancellationToken ct = default);
    Task<bool> CanModerateGroupAsync(Guid userId, Guid groupId, CancellationToken ct = default);
    Task<bool> CanViewPostAsync(Guid userId, Guid postId, CancellationToken ct = default);
    Task<bool> CanDeletePostAsync(Guid userId, Guid postId, CancellationToken ct = default);
    Task<bool> CanDeleteCommentAsync(Guid userId, Guid commentId, CancellationToken ct = default);
    Task<bool> CanReactToCommentAsync(Guid userId, Guid commentId, CancellationToken ct = default);
    Task<bool> CanDownloadAttachmentAsync(Guid userId, Guid attachmentId, CancellationToken ct = default);
}
