using System.Security.Claims;

namespace CrmCommunity.Web.Services.Delivery;

public interface IResourceAccessPolicy
{
    IReadOnlyList<string> GetAllowedUnits(ClaimsPrincipal user);
    bool CanAccessUnit(ClaimsPrincipal user, string? contextUnit);
    bool IsLifecycleAdmin(ClaimsPrincipal user);
}
