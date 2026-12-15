using System.Net;
using System.Text.Json;

namespace AgentMonitor.Tray;

/// <summary>A published release of the app.</summary>
/// <param name="Version">Its version, read from the tag</param>
/// <param name="Page">The GitHub page to download it from</param>
internal sealed record Release(Version Version, Uri Page);

/// <summary>
/// Asks GitHub for the app's latest release. It's a plain GET with nothing about the user
/// in it, and the HTTP goes through the client it's given, so tests can fake GitHub.
/// </summary>
internal sealed class UpdateChecker(HttpClient http)
{
    private const string Repository = "tridian-tn/agent-monitor";

    public static readonly Uri LatestReleaseApi = new($"https://api.github.com/repos/{Repository}/releases/latest");

    /// <summary>Where to send the user if a release doesn't give its own page.</summary>
    public static readonly Uri ReleasesPage = new($"https://github.com/{Repository}/releases/latest");

    /// <summary>Makes a client that sends the headers GitHub's API asks for.</summary>
    /// <param name="handler">What sends the requests, or null for the network</param>
    /// <returns>The client, which the caller disposes</returns>
    public static HttpClient CreateClient(HttpMessageHandler? handler = null)
    {
        var client = handler is null ? new HttpClient() : new HttpClient(handler);
        client.Timeout = TimeSpan.FromSeconds(30);

        // GitHub turns away requests without a user agent. This one names the app and nothing else.
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AgentMonitor");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    /// <summary>Gets the latest published release.</summary>
    /// <param name="cancellationToken">Stops the request</param>
    /// <returns>The release, or null if nothing's been published or it isn't a normal release</returns>
    /// <exception cref="HttpRequestException">GitHub couldn't be reached or gave an error</exception>
    /// <exception cref="JsonException">The answer wasn't JSON, as from a hotel's sign-in page</exception>
    public async Task<Release?> GetLatestAsync(CancellationToken cancellationToken = default)
    {
        using var response = await http.GetAsync(LatestReleaseApi, cancellationToken).ConfigureAwait(false);

        // GitHub says 404 until the first release is published.
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();

        return ParseRelease(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Reads a release from GitHub's JSON for one.</summary>
    /// <param name="json">The body of a releases API response</param>
    /// <returns>The release, or null for a draft, a prerelease or a tag that isn't a version</returns>
    /// <exception cref="JsonException">It isn't JSON</exception>
    internal static Release? ParseRelease(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;

        // The latest release never should be either, but it's cheap to make sure.
        if (IsTrue(root, "draft") || IsTrue(root, "prerelease")) return null;

        var tag = ReadString(root, "tag_name");
        if (!TryParseVersion(tag, out var version, out bool isPrerelease) || isPrerelease) return null;

        return new Release(version, ReadPage(root) ?? ReleasesPage);
    }

    /// <summary>
    /// Reads a version such as a tag ("v1.2.0") or the app's own ("1.2.0+ab12cd34"). Anything
    /// after a "+" is ignored, and anything after a "-" makes it a prerelease.
    /// </summary>
    /// <param name="text">The version to read</param>
    /// <param name="version">The numbers in it</param>
    /// <param name="isPrerelease">Whether it has a label such as "-beta"</param>
    /// <returns>Whether it's a version</returns>
    internal static bool TryParseVersion(string? text, out Version version, out bool isPrerelease)
    {
        version = new Version();
        isPrerelease = false;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var value = text.Trim();
        if (value.StartsWith('v') || value.StartsWith('V')) value = value[1..];

        int plus = value.IndexOf('+');
        if (plus >= 0) value = value[..plus];

        int dash = value.IndexOf('-');
        if (dash >= 0)
        {
            isPrerelease = true;
            value = value[..dash];
        }

        // Version.TryParse would also take " 1.2" and "1.+2", so insist on digits and dots.
        if (value.Length == 0 || value.Any(c => c != '.' && !char.IsAsciiDigit(c))) return false;
        if (!Version.TryParse(value, out var parsed)) return false;

        version = parsed;
        return true;
    }

    /// <summary>Works out whether a release is newer than the version that's running.</summary>
    /// <param name="latest">The latest release</param>
    /// <param name="current">The running app's version, such as "1.0.0+ab12cd34"</param>
    /// <returns>True if it's newer, and false if it isn't or the running version can't be read</returns>
    internal static bool IsNewer(Release latest, string? current)
    {
        if (!TryParseVersion(current, out var running, out bool isPrerelease)) return false;

        int order = Normalise(latest.Version).CompareTo(Normalise(running));

        // A release comes after its own betas.
        return order > 0 || (order == 0 && isPrerelease);
    }

    /// <summary>Fills in missing parts with zero, since Version puts 1.0 before 1.0.0.</summary>
    private static Version Normalise(Version v)
        => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));

    private static bool IsTrue(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? ReadString(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The release's page, if it's on GitHub. It gets opened in the browser, so nothing else will do.</summary>
    private static Uri? ReadPage(JsonElement root)
        => Uri.TryCreate(ReadString(root, "html_url"), UriKind.Absolute, out var page)
            && page.Scheme == Uri.UriSchemeHttps
            && page.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            ? page
            : null;
}
