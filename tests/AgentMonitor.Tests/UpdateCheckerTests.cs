using System.Net;
using System.Text;
using System.Text.Json;
using AgentMonitor.Tray;
using Xunit;

public class UpdateCheckerTests
{
    private const string ReleaseJson = """
        {
          "tag_name": "v1.2.0",
          "name": "v1.2.0",
          "html_url": "https://github.com/tridian-tn/agent-monitor/releases/tag/v1.2.0",
          "draft": false,
          "prerelease": false
        }
        """;

    [Theory]
    [InlineData("1.2.3", "1.2.3", false)]
    [InlineData("v1.2.3", "1.2.3", false)]
    [InlineData("V1.2", "1.2", false)]
    [InlineData("1.0.0+ab12cd34", "1.0.0", false)]
    [InlineData("v1.0.0+ab12cd34", "1.0.0", false)]
    [InlineData(" 1.0.0 ", "1.0.0", false)]
    [InlineData("1.1.0-beta.1", "1.1.0", true)]
    [InlineData("1.1.0-rc+ab12cd34", "1.1.0", true)]
    public void TryParseVersion_reads_tags_and_app_versions(string text, string expected, bool expectedPrerelease)
    {
        Assert.True(UpdateChecker.TryParseVersion(text, out var version, out bool isPrerelease));
        Assert.Equal(Version.Parse(expected), version);
        Assert.Equal(expectedPrerelease, isPrerelease);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v")]
    [InlineData("1")]
    [InlineData("latest")]
    [InlineData("1.x")]
    [InlineData("1. 2")]
    [InlineData("unknown")]
    public void TryParseVersion_rejects_anything_else(string? text)
    {
        Assert.False(UpdateChecker.TryParseVersion(text, out _, out _));
    }

    [Theory]
    [InlineData("v1.1.0", "1.0.0+ab12cd34", true)]
    [InlineData("v1.0.1", "1.0.0", true)]
    [InlineData("v2.0.0", "1.9.9", true)]
    [InlineData("v1.10.0", "1.9.0", true)]      // compared as numbers, not text
    [InlineData("v1.0.0", "1.0.0+ab12cd34", false)]
    [InlineData("v1.0.0", "1.1.0+ab12cd34", false)]
    [InlineData("v1.0", "1.0.0", false)]        // a missing part counts as zero
    [InlineData("v1.0.0.0", "1.0.0", false)]
    [InlineData("v1.0.0", "1.0.0-beta+ab12cd34", true)]  // a release comes after its betas
    [InlineData("v1.0.0", "unknown", false)]
    [InlineData("v1.0.0", null, false)]
    public void IsNewer_compares_with_the_running_version(string tag, string? current, bool expected)
    {
        Assert.True(UpdateChecker.TryParseVersion(tag, out var version, out _));
        var release = new Release(version, UpdateChecker.ReleasesPage);

        Assert.Equal(expected, UpdateChecker.IsNewer(release, current));
    }

    [Fact]
    public void ParseRelease_reads_the_version_and_page()
    {
        var release = UpdateChecker.ParseRelease(ReleaseJson);

        Assert.NotNull(release);
        Assert.Equal(new Version(1, 2, 0), release.Version);
        Assert.Equal("https://github.com/tridian-tn/agent-monitor/releases/tag/v1.2.0", release.Page.AbsoluteUri);
    }

    [Theory]
    [InlineData("""{ "tag_name": "v1.2.0", "draft": true }""")]
    [InlineData("""{ "tag_name": "v1.2.0", "prerelease": true }""")]
    [InlineData("""{ "tag_name": "v1.2.0-beta" }""")]
    [InlineData("""{ "tag_name": "nightly" }""")]
    [InlineData("""{ "tag_name": 12 }""")]
    [InlineData("""{ "name": "v1.2.0" }""")]
    [InlineData("""[]""")]
    public void ParseRelease_skips_anything_but_a_published_version(string json)
    {
        Assert.Null(UpdateChecker.ParseRelease(json));
    }

    [Theory]
    [InlineData("http://github.com/tridian-tn/agent-monitor/releases/tag/v1.2.0")]
    [InlineData("https://example.com/agent-monitor/v1.2.0")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("not a url")]
    public void ParseRelease_falls_back_to_the_releases_page_for_a_page_off_GitHub(string url)
    {
        var json = $$"""{ "tag_name": "v1.2.0", "html_url": {{JsonSerializer.Serialize(url)}} }""";

        Assert.Equal(UpdateChecker.ReleasesPage, UpdateChecker.ParseRelease(json)!.Page);
    }

    [Fact]
    public void ParseRelease_throws_for_a_page_that_isnt_JSON()
    {
        Assert.ThrowsAny<JsonException>(() => UpdateChecker.ParseRelease("<html>Sign in to the Wi-Fi</html>"));
    }

    [Fact]
    public async Task GetLatestAsync_sends_a_plain_GET_to_the_latest_release()
    {
        var handler = new FakeHandler(HttpStatusCode.OK, ReleaseJson);
        using var client = UpdateChecker.CreateClient(handler);

        var release = await new UpdateChecker(client).GetLatestAsync();

        Assert.Equal(new Version(1, 2, 0), release!.Version);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(UpdateChecker.LatestReleaseApi, request.RequestUri);
        Assert.Null(request.Content);
        Assert.Null(request.Headers.Authorization);
        Assert.Equal("AgentMonitor", request.Headers.UserAgent.ToString());
    }

    [Fact]
    public async Task GetLatestAsync_returns_null_before_anything_is_published()
    {
        using var client = UpdateChecker.CreateClient(new FakeHandler(HttpStatusCode.NotFound, """{"message":"Not Found"}"""));

        Assert.Null(await new UpdateChecker(client).GetLatestAsync());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]   // GitHub's rate limit
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task GetLatestAsync_throws_when_GitHub_gives_an_error(HttpStatusCode status)
    {
        using var client = UpdateChecker.CreateClient(new FakeHandler(status, """{"message":"no"}"""));

        await Assert.ThrowsAsync<HttpRequestException>(() => new UpdateChecker(client).GetLatestAsync());
    }

    [Fact]
    public async Task GetLatestAsync_throws_when_GitHub_cant_be_reached()
    {
        var handler = new FakeHandler(HttpStatusCode.OK, ReleaseJson) { Failure = new HttpRequestException("No such host is known.") };
        using var client = UpdateChecker.CreateClient(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() => new UpdateChecker(client).GetLatestAsync());
    }

    [Fact]
    public async Task GetLatestAsync_throws_for_a_page_that_isnt_JSON()
    {
        using var client = UpdateChecker.CreateClient(new FakeHandler(HttpStatusCode.OK, "<html>Sign in to the Wi-Fi</html>"));

        await Assert.ThrowsAnyAsync<JsonException>(() => new UpdateChecker(client).GetLatestAsync());
    }

    private sealed class FakeHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();

        /// <summary>Thrown instead of answering, as when the network's down.</summary>
        public Exception? Failure { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Failure is not null) throw Failure;

            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
