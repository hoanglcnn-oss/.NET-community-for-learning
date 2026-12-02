using System.Net;
using System.Text.RegularExpressions;
using CrmCommunity.Web.Data;

namespace CrmCommunity.Tests.Integration;

public static partial class IntegrationHttpHelper
{
    public static string ExtractAntiforgeryToken(string html)
    {
        var match = TokenInputRegex().Match(html);
        if (match.Success)
        {
            return WebUtility.HtmlDecode(match.Groups["token"].Value);
        }

        var reverseMatch = ReverseTokenInputRegex().Match(html);
        if (reverseMatch.Success)
        {
            return WebUtility.HtmlDecode(reverseMatch.Groups["token"].Value);
        }

        throw new InvalidOperationException("Antiforgery token input was not found in HTML response.");
    }

    public static async Task<string> GetAntiforgeryTokenAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"Expected 200 OK for GET {path}, got {(int)response.StatusCode} ({response.StatusCode}).");

        return ExtractAntiforgeryToken(body);
    }

    public static async Task SignInAsync(
        HttpClient client,
        string email,
        string password = DevDataSeeder.DefaultDemoPassword)
    {
        var token = await GetAntiforgeryTokenAsync(client, "/Auth/Login");

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["Email"] = email,
            ["Password"] = password,
            ["RememberMe"] = "false"
        });

        var response = await client.PostAsync("/Auth/Login", form);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location?.ToString());
    }

    public static async Task AssertForbiddenAsync(HttpClient client, HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            return;
        }

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var locationUri = response.Headers.Location;
        Assert.NotNull(locationUri);
        var path = locationUri!.IsAbsoluteUri ? locationUri.AbsolutePath : locationUri.ToString();
        Assert.StartsWith("/Auth/AccessDenied", path, StringComparison.OrdinalIgnoreCase);

        var deniedResponse = await client.GetAsync(locationUri);
        Assert.Equal(HttpStatusCode.Forbidden, deniedResponse.StatusCode);
    }

    [GeneratedRegex(
        @"<input[^>]*name=""__RequestVerificationToken""[^>]*value=""(?<token>[^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TokenInputRegex();

    [GeneratedRegex(
        @"<input[^>]*value=""(?<token>[^""]+)""[^>]*name=""__RequestVerificationToken""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ReverseTokenInputRegex();
}
