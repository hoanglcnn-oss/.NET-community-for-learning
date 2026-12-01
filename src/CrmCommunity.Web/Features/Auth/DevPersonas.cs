namespace CrmCommunity.Web.Features.Auth;

public sealed record DevPersonaOption(string Key, string Label, string Email, string BadgeClass);

public static class DevPersonas
{
    public static readonly IReadOnlyList<DevPersonaOption> All =
    [
        new("owner", "Owner", "owner@demo.local", "btn-outline-primary"),
        new("member", "Member", "member@demo.local", "btn-outline-success"),
        new("outsider", "Outsider", "outsider@demo.local", "btn-outline-secondary")
    ];

    public static DevPersonaOption? FindByKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        return All.FirstOrDefault(p => string.Equals(p.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}
