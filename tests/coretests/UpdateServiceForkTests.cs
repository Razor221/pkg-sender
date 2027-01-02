using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;

namespace LoopDPI.Core.Tests;

[Collection("UpdateServiceEnv")]
public class UpdateServiceForkTests : IDisposable
{
    private const string DefaultLatestUrl = "https://github.com/Razor221/pkg-sender-enhanced/releases/latest";

    private readonly string? _oldApi;
    private readonly string? _oldRepo;

    public UpdateServiceForkTests()
    {
        _oldApi = Environment.GetEnvironmentVariable("PKGSENDER_UPDATE_API");
        _oldRepo = Environment.GetEnvironmentVariable("PKGSENDER_UPDATE_REPO");
        Environment.SetEnvironmentVariable("PKGSENDER_UPDATE_API", null);
        Environment.SetEnvironmentVariable("PKGSENDER_UPDATE_REPO", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("PKGSENDER_UPDATE_API", _oldApi);
        Environment.SetEnvironmentVariable("PKGSENDER_UPDATE_REPO", _oldRepo);
    }

    private static UpdateService.Release MakeRelease(string? htmlUrl) =>
        new("v1.0.1", "PKG Sender Enhanced v1.0.1", "Release notes", new List<UpdateService.Asset>(), htmlUrl);

    [Fact]
    public void ForkConstants_MatchExpectedVersionAndRepo()
    {
        Assert.Equal("v1.0.0", UpdateService.AppVersion);
        Assert.Equal("Razor221/pkg-sender-enhanced", UpdateService.UpdateRepo);
    }

    [Theory]
    [InlineData("v1.0.1", "v1.0.0", true)]
    [InlineData("v1.0.0", "v1.0.1", false)]
    [InlineData("v1.0.1", "v1.0.1", false)]
    public void IsNewer_ForkUpgradePath(string latest, string current, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsNewer(latest, current));
    }

    [Theory]
    [InlineData(
        "https://github.com/Razor221/pkg-sender-enhanced/releases/tag/v1.0.1",
        "https://github.com/Razor221/pkg-sender-enhanced/releases/tag/v1.0.1")]
    [InlineData(
        "https://www.github.com/Razor221/pkg-sender-enhanced/releases/tag/v1.0.1",
        "https://www.github.com/Razor221/pkg-sender-enhanced/releases/tag/v1.0.1")]
    [InlineData(
        "HTTPS://WWW.GITHUB.COM/Razor221/pkg-sender-enhanced/releases/tag/v1.0.1",
        "https://www.github.com/Razor221/pkg-sender-enhanced/releases/tag/v1.0.1")]
    public void GetReleasePageUrl_AcceptsValidGitHubHttpsUrls(string htmlUrl, string expected)
    {
        Assert.Equal(expected, UpdateService.GetReleasePageUrl(MakeRelease(htmlUrl)));
    }

    [Theory]
    [InlineData("http://github.com/Razor221/pkg-sender-enhanced/releases/tag/v1.0.1")]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://evil.example/releases")]
    [InlineData("https://github.com.evil.example/Razor221/pkg-sender-enhanced")]
    [InlineData("https://evil@github.com/Razor221/pkg-sender-enhanced")]
    [InlineData("https://github.com/Razor221/pkg-sender-enhanced with space")]
    public void GetReleasePageUrl_RejectsUnsafeOrNonGitHubUrls(string htmlUrl)
    {
        Assert.Equal(DefaultLatestUrl, UpdateService.GetReleasePageUrl(MakeRelease(htmlUrl)));
    }

    [Fact]
    public void GetReleasePageUrl_HandlesNullReleaseAndBlankHtmlUrl()
    {
        Assert.Equal(DefaultLatestUrl, UpdateService.GetReleasePageUrl(null));
        Assert.Equal(DefaultLatestUrl, UpdateService.GetReleasePageUrl(MakeRelease("")));
        Assert.Equal(DefaultLatestUrl, UpdateService.GetReleasePageUrl(MakeRelease("   ")));
    }

    [Fact]
    public void GetReleasePageUrl_SupportsValidCustomRepoAndEnvOverride()
    {
        Assert.Equal(
            "https://github.com/CustomOwner/my.repo_1-test/releases/latest",
            UpdateService.GetReleasePageUrl(null, repo: "CustomOwner/my.repo_1-test"));

        string? prev = Environment.GetEnvironmentVariable("PKGSENDER_UPDATE_REPO");
        try
        {
            Environment.SetEnvironmentVariable("PKGSENDER_UPDATE_REPO", "EnvOwner/env-repo");
            Assert.Equal(
                "https://github.com/EnvOwner/env-repo/releases/latest",
                UpdateService.GetReleasePageUrl(MakeRelease("")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PKGSENDER_UPDATE_REPO", prev);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("noslash")]
    [InlineData("/missing-owner")]
    [InlineData("missing-name/")]
    [InlineData("a/b/c")]
    [InlineData("../evil")]
    [InlineData("owner/..")]
    [InlineData("owner/.")]
    [InlineData("./repo")]
    [InlineData("owner/repo?q=1")]
    [InlineData("owner/repo#frag")]
    [InlineData("owner/re po")]
    [InlineData("https://evil.example/a/b")]
    public void GetReleasePageUrl_RejectsInvalidRepoOverrideAndFallsBackToUpdateRepo(string badRepo)
    {
        Assert.Equal(DefaultLatestUrl, UpdateService.GetReleasePageUrl(null, repo: badRepo));
    }

    [Fact]
    public void GetReleasePageUrl_RejectsInvalidEnvRepoAndFallsBackToUpdateRepo()
    {
        string? prev = Environment.GetEnvironmentVariable("PKGSENDER_UPDATE_REPO");
        try
        {
            Environment.SetEnvironmentVariable("PKGSENDER_UPDATE_REPO", "../evil/repo");
            Assert.Equal(DefaultLatestUrl, UpdateService.GetReleasePageUrl(null));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PKGSENDER_UPDATE_REPO", prev);
        }
    }

    [Fact]
    public async Task FetchLatestAsync_LoopbackForkRelease_VerifiesUserAgentTagAndReleaseUrl()
    {
        const string expectedHtmlUrl = "https://github.com/Razor221/pkg-sender-enhanced/releases/tag/v1.0.1";
        const string releaseJson = """
            {
              "tag_name": "v1.0.1",
              "name": "PKG Sender Enhanced v1.0.1",
              "html_url": "https://github.com/Razor221/pkg-sender-enhanced/releases/tag/v1.0.1",
              "body": "Fork release notes.",
              "assets": [
                {"name": "PkgSender-1.0.1-portable-win-x64.zip", "browser_download_url": "https://github.com/Razor221/pkg-sender-enhanced/releases/download/v1.0.1/PkgSender-1.0.1-portable-win-x64.zip", "size": 100},
                {"name": "PkgSender-1.0.1-linux-amd64.deb", "browser_download_url": "https://github.com/Razor221/pkg-sender-enhanced/releases/download/v1.0.1/PkgSender-1.0.1-linux-amd64.deb", "size": 200}
              ]
            }
            """;

        using var server = new TestHttpServer(path => path == "/releases/latest"
            ? TestHttpServer.Json(releaseJson)
            : (404, "{}"));

        string? prevApi = Environment.GetEnvironmentVariable("PKGSENDER_UPDATE_API");
        string? prevRepo = Environment.GetEnvironmentVariable("PKGSENDER_UPDATE_REPO");
        try
        {
            Environment.SetEnvironmentVariable("PKGSENDER_UPDATE_REPO", null);
            Environment.SetEnvironmentVariable("PKGSENDER_UPDATE_API", server.BaseUrl + "/releases/latest");

            var rel = await UpdateService.FetchLatestAsync();
            Assert.NotNull(rel);
            Assert.True(server.LastHeaders.TryGetValue("User-Agent", out string? userAgent));
            Assert.Equal("Razor221/pkg-sender-enhanced updater", userAgent);
            Assert.Equal("v1.0.1", rel!.Tag);
            Assert.True(UpdateService.IsNewer(rel.Tag, UpdateService.AppVersion));
            Assert.Equal(expectedHtmlUrl, UpdateService.GetReleasePageUrl(rel));
            Assert.Equal(2, rel.Assets.Count);
            Assert.Contains(rel.Assets, a => a.Name == "PkgSender-1.0.1-portable-win-x64.zip");
            Assert.Contains(rel.Assets, a => a.Name == "PkgSender-1.0.1-linux-amd64.deb");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PKGSENDER_UPDATE_API", prevApi);
            Environment.SetEnvironmentVariable("PKGSENDER_UPDATE_REPO", prevRepo);
        }
    }
}
