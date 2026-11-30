using Microsoft.AspNetCore.Identity;

namespace CrmCommunity.Web.Data.Entities;

public sealed class CommunityUser : IdentityUser<Guid>
{
    public string DisplayName { get; set; } = string.Empty;
    public string? Department { get; set; }

    /// <summary>
    /// Future CRM integration seam (filtered unique index where not null).
    /// </summary>
    public string? ExternalIdentityId { get; set; }

    /// <summary>
    /// Soft account deactivation without hiding historical authored content.
    /// </summary>
    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAtUtc { get; set; }
}
