using System.Security.Claims;

namespace CrmCommunity.Web.Services.Delivery;

public sealed class PoCResourceAccessPolicy : IResourceAccessPolicy
{
    private static readonly string[] FullLabUnits = ["LAB00001", "LAB00002"];
    private static readonly string[] RestrictedLabUnits = ["LAB00002"];

    public IReadOnlyList<string> GetAllowedUnits(ClaimsPrincipal user)
    {
        if (user.Identity?.IsAuthenticated != true)
        {
            return [];
        }

        var email = user.Identity.Name ?? user.FindFirstValue(ClaimTypes.Email) ?? string.Empty;
        if (string.Equals(email, "owner@demo.local", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(email, "member@demo.local", StringComparison.OrdinalIgnoreCase))
        {
            return FullLabUnits;
        }

        return RestrictedLabUnits;
    }

    public bool CanAccessUnit(ClaimsPrincipal user, string? contextUnit)
    {
        if (string.IsNullOrWhiteSpace(contextUnit))
        {
            return false;
        }

        return GetAllowedUnits(user)
            .Any(u => string.Equals(u, contextUnit.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public bool IsLifecycleAdmin(ClaimsPrincipal user)
    {
        if (user.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        var email = user.Identity.Name ?? user.FindFirstValue(ClaimTypes.Email) ?? string.Empty;
        return string.Equals(email, "owner@demo.local", StringComparison.OrdinalIgnoreCase);
    }
}
