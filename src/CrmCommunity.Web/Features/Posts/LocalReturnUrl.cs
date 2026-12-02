namespace CrmCommunity.Web.Features.Posts;

/// <summary>
/// Open-redirect guard that does not depend on IUrlHelper (unit-testable).
/// Accepts only site-relative paths such as "/" or "/Groups/{id}".
/// </summary>
public static class LocalReturnUrl
{
    public static bool IsValid(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url[0] != '/')
        {
            return false;
        }

        return url.Length == 1 || (url[1] != '/' && url[1] != '\\');
    }

    public static bool IsGroupUrl(string? url) =>
        IsValid(url) && url!.StartsWith("/Groups/", StringComparison.OrdinalIgnoreCase);
}
