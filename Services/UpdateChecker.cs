using System;
using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpeedExplorer;

/// <summary>
/// Checks the GitHub Releases feed for a version newer than the running app.
/// Every failure is silent (returns <see cref="Result.Success"/> = false); this must never
/// crash the app or block the UI thread. Notify-only: it never downloads or installs anything.
/// </summary>
internal static class UpdateChecker
{
    private const string LatestReleaseApi = "https://api.github.com/repos/misn-bit/SpeedExplorer/releases/latest";
    private const string UserAgent = "SpeedExplorer-UpdateChecker";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    private static readonly HttpClient _http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = Timeout };
        // The GitHub API rejects requests that do not carry a User-Agent header.
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public readonly record struct Result(
        bool Success,
        string? LatestTag,
        string? LatestUrl,
        bool UpdateAvailable,
        string? Error);

    public static async Task<Result> CheckAsync()
    {
        try
        {
            string current = GetCurrentVersion();
            using HttpResponseMessage response = await _http.GetAsync(LatestReleaseApi).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return new Result(false, null, null, false, $"HTTP {(int)response.StatusCode}");

            string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            string? tag = doc.RootElement.TryGetProperty("tag_name", out JsonElement tagElement) ? tagElement.GetString() : null;
            string? url = doc.RootElement.TryGetProperty("html_url", out JsonElement urlElement) ? urlElement.GetString() : null;

            if (string.IsNullOrWhiteSpace(tag))
                return new Result(false, null, null, false, "Missing tag_name");

            return new Result(true, tag, url, IsNewer(tag, current), null);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"UpdateChecker failed: {ex.Message}");
            return new Result(false, null, null, false, ex.Message);
        }
    }

    /// <summary>
    /// The display version (from the csproj &lt;Version&gt; element), with any SourceLink
    /// "+commit" suffix stripped. Falls back to the product version, then "0.0.0".
    /// </summary>
    public static string GetCurrentVersion()
    {
        string? version = typeof(UpdateChecker).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(version))
            version = Application.ProductVersion;

        version ??= "0.0.0";
        int plus = version.IndexOf('+');
        return plus >= 0 ? version[..plus] : version;
    }

    /// <summary>True when <paramref name="latestTag"/> (e.g. "v1.2.3") is strictly newer than <paramref name="currentVersion"/>.</summary>
    public static bool IsNewer(string? latestTag, string? currentVersion)
    {
        if (!TryParseVersion(latestTag, out Version latest)) return false;
        if (!TryParseVersion(currentVersion, out Version current)) return false;
        return latest > current;
    }

    private static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;

        string cleaned = text.Trim();
        if (cleaned.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[1..];
        // Drop prerelease/build metadata so "1.2.3-beta" still compares as 1.2.3.
        int dash = cleaned.IndexOfAny(new[] { '-', '+' });
        if (dash >= 0) cleaned = cleaned[..dash];

        if (Version.TryParse(cleaned, out Version? parsed))
        {
            version = parsed;
            return true;
        }

        // Fall back to the leading numeric components (e.g. "1.2" or "1.2.3.4").
        Match match = Regex.Match(cleaned, @"^\d+(?:\.\d+)*");
        if (match.Success && Version.TryParse(match.Value, out Version? fallback))
        {
            version = fallback;
            return true;
        }

        return false;
    }
}