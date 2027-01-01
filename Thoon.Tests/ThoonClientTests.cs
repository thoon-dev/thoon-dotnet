using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Thoon.AutoUpdaterNet;
using Thoon.Desktop;
using Thoon.Sdk;
using Thoon.Velopack;
using Xunit;

namespace Thoon.Tests;

public sealed class ThoonClientTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private static ThoonOptions BaseOptions(
        string org = "acme",
        string project = "desktop",
        string currentVersion = "1.0.0",
        string channel = "stable",
        string? platform = "macos",
        string? arch = "arm64",
        string? deviceId = "dev-1",
        string? licenseKey = "lic-1",
        string baseUrl = "https://api.thoon.dev",
        string? feedBaseUrl = null) =>
        new()
        {
            Org = org,
            Project = project,
            CurrentVersion = currentVersion,
            Channel = channel,
            Platform = platform,
            Arch = arch,
            DeviceId = deviceId,
            LicenseKey = licenseKey,
            BaseUrl = baseUrl,
            FeedBaseUrl = feedBaseUrl,
        };

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    [Fact]
    public void Constructor_TrimsValidatesAndNormalizes()
    {
        Assert.Throws<ArgumentException>(() => new ThoonClient(BaseOptions(org: "  ")));
        Assert.Throws<ArgumentException>(() => new ThoonClient(BaseOptions(project: "")));
        Assert.Throws<ArgumentException>(() => new ThoonClient(BaseOptions(currentVersion: "   ")));
        Assert.Throws<ArgumentException>(() => new ThoonClient(BaseOptions(baseUrl: "http://evil.example")));
        Assert.Throws<ArgumentException>(() => new ThoonClient(BaseOptions(feedBaseUrl: "https://user:pass@example.com")));

        using var client = new ThoonClient(BaseOptions(
            org: "  acme ",
            project: " desktop ",
            currentVersion: " 1.2.3+build.7 ",
            channel: "  ",
            platform: "MacOS",
            arch: "ARM64"));

        Assert.Equal("acme", client.Options.Org);
        Assert.Equal("desktop", client.Options.Project);
        Assert.Equal("1.2.3+build.7", client.Options.CurrentVersion);
        Assert.Equal("stable", client.Options.Channel);
        Assert.Equal("darwin", client.Options.Platform);
        Assert.Equal("aarch64", client.Options.Arch);
        Assert.Equal("https://api.thoon.dev/u/acme/desktop/ch/stable/generic.json", client.Urls().GenericJson);
    }

    [Theory]
    [InlineData("macos", "darwin")]
    [InlineData("osx", "darwin")]
    [InlineData("mac", "darwin")]
    [InlineData("win32", "windows")]
    [InlineData("win", "windows")]
    [InlineData("Linux", "linux")]
    public void NormalizePlatform_MapsAliases(string input, string expected) =>
        Assert.Equal(expected, ThoonClient.NormalizePlatform(input));

    [Theory]
    [InlineData("arm64", "aarch64")]
    [InlineData("arm64e", "aarch64")]
    [InlineData("amd64", "x86_64")]
    [InlineData("x64", "x86_64")]
    [InlineData("x86-64", "x86_64")]
    [InlineData("i686", "x86")]
    [InlineData("armv7l", "armv7")]
    public void NormalizeArch_MapsAliases(string input, string expected) =>
        Assert.Equal(expected, ThoonClient.NormalizeArch(input));

    [Fact]
    public async Task CheckUpdate_Handles200_304_204_And426()
    {
        var step = 0;
        string? seenIfNoneMatch = null;
        string? seenQuery = null;

        using var http = new HttpClient(new StubHandler((req, _) =>
        {
            step++;
            if (step == 1)
            {
                seenQuery = req.RequestUri?.Query;
                var res = JsonResponse(HttpStatusCode.OK, """
                    {
                      "version": "1.1.0",
                      "notes": "Bug fixes",
                      "assets": [
                        {
                          "platform": "osx",
                          "arch": "arm64",
                          "kind": "full",
                          "component": "main",
                          "fileName": "app.zip",
                          "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                          "url": "https://api.thoon.dev/r/ast_1"
                        }
                      ]
                    }
                    """);
                res.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
                res.Headers.TryAddWithoutValidation("X-Thoon-Min-Version", "1.0.0");
                res.Headers.TryAddWithoutValidation("X-Thoon-Skew-Status", "behind");
                res.Headers.TryAddWithoutValidation("X-Thoon-Offered", "1");
                return Task.FromResult(res);
            }
            if (step == 2)
            {
                seenIfNoneMatch = req.Headers.TryGetValues("If-None-Match", out var vals) ? vals.FirstOrDefault() : null;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            }
            if (step == 3)
            {
                var res = new HttpResponseMessage(HttpStatusCode.NoContent);
                res.Headers.TryAddWithoutValidation("X-Thoon-Offered", "0");
                return Task.FromResult(res);
            }
            return Task.FromResult(JsonResponse(HttpStatusCode.UpgradeRequired, """
                {
                  "error": {
                    "code": "MANUAL_UPDATE_REQUIRED",
                    "message": "Please upgrade",
                    "details": {
                      "minimumVersion": "1.5.0",
                      "latestVersion": "2.0.0",
                      "notes": "Reinstall required"
                    }
                  }
                }
                """));
        }));

        using var client = new ThoonClient(BaseOptions(currentVersion: "1.0.0+build.7"), http);

        var r1 = await client.CheckUpdateAsync();
        Assert.Equal(ThoonUpdateStatus.Available, r1.Status);
        Assert.NotNull(r1.Asset);
        Assert.Equal("app.zip", r1.Asset.FileName);
        Assert.Equal("\"v1\"", r1.ETag);
        Assert.Equal(true, r1.Skew?.Offered);
        Assert.Equal("behind", r1.Skew?.Status);
        Assert.Contains("currentVersion=1.0.0%2Bbuild.7", seenQuery);

        var r2 = await client.CheckUpdateAsync();
        Assert.Equal(ThoonUpdateStatus.NotModified, r2.Status);
        Assert.Equal("\"v1\"", seenIfNoneMatch);
        Assert.Equal("1.1.0", r2.Release?.Version);

        var r3 = await client.CheckUpdateAsync(ifNoneMatch: "\"other\"");
        Assert.Equal(ThoonUpdateStatus.Current, r3.Status);
        Assert.Equal(false, r3.Skew?.Offered);

        var r4 = await client.CheckUpdateAsync(ifNoneMatch: "\"other\"");
        Assert.Equal(ThoonUpdateStatus.ManualUpdateRequired, r4.Status);
        Assert.Equal("1.5.0", r4.ManualUpdate?.MinimumVersion);
        Assert.Equal("2.0.0", r4.ManualUpdate?.LatestVersion);
        Assert.Equal("Reinstall required", r4.ManualUpdate?.Notes);
    }

    [Fact]
    public async Task Redirect_StripsHeadersCrossOrigin_AndBlocksHttpsDowngrade()
    {
        var secondHadLicense = false;
        var secondHadDevice = false;
        var call = 0;

        using var http = new HttpClient(new StubHandler((req, _) =>
        {
            call++;
            if (call == 1)
            {
                var res = new HttpResponseMessage(HttpStatusCode.Found);
                res.Headers.Location = new Uri("https://cdn.example.com/feed.json");
                return Task.FromResult(res);
            }
            secondHadLicense = req.Headers.Contains("X-License-Key");
            secondHadDevice = req.Headers.Contains("X-Device-Id");
            return Task.FromResult(JsonResponse(HttpStatusCode.NoContent, ""));
        }));

        using var client = new ThoonClient(BaseOptions(), http);
        var result = await client.CheckUpdateAsync();
        Assert.Equal(ThoonUpdateStatus.Current, result.Status);
        Assert.False(secondHadLicense);
        Assert.False(secondHadDevice);

        using var downgradeHttp = new HttpClient(new StubHandler((_, _) =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.Found);
            res.Headers.Location = new Uri("http://insecure.example.com/feed.json");
            return Task.FromResult(res);
        }));
        using var downgradeClient = new ThoonClient(BaseOptions(), downgradeHttp);
        await Assert.ThrowsAsync<HttpRequestException>(() => downgradeClient.CheckUpdateAsync());
    }

    [Fact]
    public async Task DownloadVerified_HandlesPrefixAndAtomicFileCleanup()
    {
        var payload = Encoding.UTF8.GetBytes("hello thoon verified installer");
        var hex = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var sawAuthHeader = false;

        using var http = new HttpClient(new StubHandler((req, _) =>
        {
            sawAuthHeader = req.Headers.Contains("X-License-Key") || req.Headers.Contains("X-Device-Id");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload),
            });
        }));

        using var client = new ThoonClient(BaseOptions(), http);

        var badAsset = new ThoonAsset("darwin", "aarch64", "full", "main", "a.bin", "short", "https://api.thoon.dev/r/1");
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadVerifiedAsync(badAsset));

        var untrustedAsset = new ThoonAsset("darwin", "aarch64", "full", "main", "a.bin", hex, "http://evil.example/a.bin");
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadVerifiedAsync(untrustedAsset));

        var goodAsset = new ThoonAsset("darwin", "aarch64", "full", "main", "a.bin", $"sha256:{hex}", "https://api.thoon.dev/r/1");
        var bytes = await client.DownloadVerifiedAsync(goodAsset);
        Assert.Equal(payload, bytes);
        Assert.False(sawAuthHeader);

        var tempDir = Path.Combine(Path.GetTempPath(), $"thoon-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var dest = Path.Combine(tempDir, "app.bin");
            await client.DownloadVerifiedToFileAsync(goodAsset, dest);
            Assert.Equal(payload, await File.ReadAllBytesAsync(dest));

            var mismatchAsset = goodAsset with { Sha256 = new string('0', 64) };
            var badDest = Path.Combine(tempDir, "bad.bin");
            await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadVerifiedToFileAsync(mismatchAsset, badDest));
            Assert.False(File.Exists(badDest));
            Assert.DoesNotContain(Directory.GetFiles(tempDir), f => Path.GetFileName(f).StartsWith(".thoon-", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task GetChangelog_SendsCursorAndFiltersUntrustedUrls()
    {
        string? seenQuery = null;
        using var http = new HttpClient(new StubHandler((req, _) =>
        {
            seenQuery = req.RequestUri?.Query;
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                {
                  "channel": "stable",
                  "releases": [
                    { "id": "r1", "version": "1.2.0", "notes": "Hi", "publishedAt": "2026-01-01T00:00:00Z", "critical": false, "url": "http://evil.example/x" },
                    { "id": "r2", "version": "1.1.0", "notes": "Ok", "publishedAt": "2025-12-01T00:00:00Z", "critical": true, "url": "https://thoon.dev/r/2" }
                  ],
                  "nextCursor": "cur_next"
                }
                """));
        }));

        using var client = new ThoonClient(BaseOptions(), http);
        var page = await client.GetChangelogAsync(since: "1.0.0", limit: 10, cursor: "cur_1");

        Assert.Contains("since=1.0.0", seenQuery);
        Assert.Contains("limit=10", seenQuery);
        Assert.Contains("cursor=cur_1", seenQuery);
        Assert.Equal("cur_next", page.NextCursor);
        Assert.Null(page.Releases[0].Url);
        Assert.Equal("https://thoon.dev/r/2", page.Releases[1].Url);
    }

    [Fact]
    public async Task Bridges_ShareFeedBuilderAndSingleShotStart()
    {
        var startCalls = 0;
        string? startBody = null;
        using var http = new HttpClient(new StubHandler(async (req, ct) =>
        {
            startCalls++;
            startBody = await req.Content!.ReadAsStringAsync(ct);
            return JsonResponse(HttpStatusCode.Accepted, """{"accepted":true}""");
        }));

        using var client = new ThoonClient(BaseOptions(channel: " "), http);
        var velopack = new ThoonVelopackBridge(client);
        var autoUpdater = new AutoUpdaterNetBridge(client);
        var desktop = new ThoonDesktopHost(client, DesktopHostKind.Wpf);

        Assert.Equal("https://api.thoon.dev/u/acme/desktop/ch/stable", velopack.FeedUrl());
        Assert.Equal("https://api.thoon.dev/u/acme/desktop/ch/stable/releases.osx.json", velopack.ManifestUrl("macos"));
        Assert.Equal("https://api.thoon.dev/u/acme/desktop/ch/beta/autoupdater.xml", autoUpdater.FeedUrl(" beta "));

        await Task.WhenAll(velopack.OnAppStartedAsync(), velopack.OnAppStartedAsync());
        Assert.Equal(1, startCalls);

        await desktop.OnStartupAsync();
        await desktop.OnStartupAsync();
        Assert.Equal(2, startCalls);

        await client.ReportStartAsync(new ReportStartOptions(RollbackFromVersion: "1.0.1", RebootReason: "ota_rollback"));
        Assert.NotNull(startBody);
        using var doc = JsonDocument.Parse(startBody!);
        Assert.Equal("1.0.1", doc.RootElement.GetProperty("rollbackFromVersion").GetString());
        Assert.Equal("ota_rollback", doc.RootElement.GetProperty("rebootReason").GetString());
    }
}
