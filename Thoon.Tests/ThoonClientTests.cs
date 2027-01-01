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

    [Fact]
    public async Task Redirect_HopLimit_EdgeLocations_AndPostMethods()
    {
        // 5 redirects succeed
        using (var http5 = new HttpClient(new StubHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/hop/5", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            var next = path.Contains("/hop/", StringComparison.Ordinal)
                ? $"/hop/{int.Parse(path.Split('/').Last()) + 1}"
                : "/hop/1";
            var res = new HttpResponseMessage(HttpStatusCode.Found);
            res.Headers.Location = new Uri(next, UriKind.Relative);
            return Task.FromResult(res);
        })))
        {
            using var client5 = new ThoonClient(BaseOptions(), http5);
            var r = await client5.CheckUpdateAsync();
            Assert.Equal(ThoonUpdateStatus.Current, r.Status);
        }

        // 6th redirect throws
        using (var http6 = new HttpClient(new StubHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var next = path.Contains("/hop/", StringComparison.Ordinal)
                ? $"/hop/{int.Parse(path.Split('/').Last()) + 1}"
                : "/hop/1";
            var res = new HttpResponseMessage(HttpStatusCode.Found);
            res.Headers.Location = new Uri(next, UriKind.Relative);
            return Task.FromResult(res);
        })))
        {
            using var client6 = new ThoonClient(BaseOptions(), http6);
            await Assert.ThrowsAsync<HttpRequestException>(() => client6.CheckUpdateAsync());
        }

        // Missing Location, non-HTTP(S) scheme, userinfo, and loopback -> remote HTTP
        var badLocations = new Uri?[]
        {
            null,
            new Uri("file:///etc/passwd"),
            new Uri("https://user:pass@cdn.example.com/a"),
            new Uri("http://evil.example/a"),
        };
        foreach (var loc in badLocations)
        {
            using var badHttp = new HttpClient(new StubHandler((_, _) =>
            {
                var res = new HttpResponseMessage(HttpStatusCode.Found);
                if (loc is not null) res.Headers.Location = loc;
                return Task.FromResult(res);
            }));
            using var badClient = new ThoonClient(BaseOptions(baseUrl: "http://127.0.0.1:8080"), badHttp);
            await Assert.ThrowsAsync<HttpRequestException>(() => badClient.CheckUpdateAsync());
        }

        // POST 301/302/303 -> GET without body; 307/308 preserve POST and body
        foreach (var status in new[] { HttpStatusCode.MovedPermanently, HttpStatusCode.Found, HttpStatusCode.SeeOther })
        {
            var seen = new List<(HttpMethod Method, bool HasBody)>();
            using var postHttp = new HttpClient(new StubHandler((req, _) =>
            {
                seen.Add((req.Method, req.Content is not null));
                if (seen.Count == 1)
                {
                    var res = new HttpResponseMessage(status);
                    res.Headers.Location = new Uri("https://api.thoon.dev/final");
                    return Task.FromResult(res);
                }
                return Task.FromResult(JsonResponse(HttpStatusCode.Accepted, """{"accepted":true}"""));
            }));
            using var postClient = new ThoonClient(BaseOptions(), postHttp);
            await postClient.ReportStartAsync();
            Assert.Equal(2, seen.Count);
            Assert.Equal(HttpMethod.Post, seen[0].Method);
            Assert.True(seen[0].HasBody);
            Assert.Equal(HttpMethod.Get, seen[1].Method);
            Assert.False(seen[1].HasBody);
        }

        foreach (var status in new[] { HttpStatusCode.TemporaryRedirect, HttpStatusCode.PermanentRedirect })
        {
            var seen = new List<(HttpMethod Method, bool HasBody)>();
            using var postHttp = new HttpClient(new StubHandler((req, _) =>
            {
                seen.Add((req.Method, req.Content is not null));
                if (seen.Count == 1)
                {
                    var res = new HttpResponseMessage(status);
                    res.Headers.Location = new Uri("https://api.thoon.dev/final");
                    return Task.FromResult(res);
                }
                return Task.FromResult(JsonResponse(HttpStatusCode.Accepted, """{"accepted":true}"""));
            }));
            using var postClient = new ThoonClient(BaseOptions(), postHttp);
            await postClient.ReportStartAsync();
            Assert.Equal(2, seen.Count);
            Assert.Equal(HttpMethod.Post, seen[0].Method);
            Assert.Equal(HttpMethod.Post, seen[1].Method);
            Assert.True(seen[1].HasBody);
        }
    }

    [Fact]
    public async Task Errors_429RetryAfter_5xx_MalformedJson_AndOversized()
    {
        // 429 with delta-seconds
        using (var http429 = new HttpClient(new StubHandler((_, _) =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("slow down", Encoding.UTF8, "text/plain"),
            };
            res.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
            return Task.FromResult(res);
        })))
        {
            using var client = new ThoonClient(BaseOptions(), http429);
            var ex = await Assert.ThrowsAsync<ThoonHttpException>(() => client.CheckUpdateAsync());
            Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(45), ex.RetryAfter);
            Assert.Equal("slow down", ex.ResponseBody);
        }

        // 429 with HTTP-date
        using (var http429Date = new HttpClient(new StubHandler((_, _) =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            res.Headers.RetryAfter = new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(120));
            return Task.FromResult(res);
        })))
        {
            using var client = new ThoonClient(BaseOptions(), http429Date);
            var ex = await Assert.ThrowsAsync<ThoonHttpException>(() => client.CheckUpdateAsync());
            Assert.NotNull(ex.RetryAfter);
            Assert.True(ex.RetryAfter!.Value.TotalSeconds > 100);
        }

        // 503
        using (var http503 = new HttpClient(new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)))))
        {
            using var client = new ThoonClient(BaseOptions(), http503);
            var ex = await Assert.ThrowsAsync<ThoonHttpException>(() => client.CheckUpdateAsync());
            Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.StatusCode);
        }

        // Malformed JSON
        using (var httpBad = new HttpClient(new StubHandler((_, _) =>
            Task.FromResult(JsonResponse(HttpStatusCode.OK, "{not-json")))))
        {
            using var client = new ThoonClient(BaseOptions(), httpBad);
            await Assert.ThrowsAsync<InvalidDataException>(() => client.CheckUpdateAsync());
        }

        // Oversized > 1 MiB
        var bigBytes = new byte[(1024 * 1024) + 64];
        using (var httpBig = new HttpClient(new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bigBytes),
            }))))
        {
            using var client = new ThoonClient(BaseOptions(), httpBig);
            await Assert.ThrowsAsync<InvalidDataException>(() => client.CheckUpdateAsync());
        }
    }

    [Fact]
    public async Task ZeroTelemetry_Symmetric202And204_AndChangelog304_AndFoldedSkew()
    {
        // 202 zero_telemetry on crash disables start too
        var calls202 = 0;
        using (var http202 = new HttpClient(new StubHandler((_, _) =>
        {
            calls202++;
            return Task.FromResult(JsonResponse(HttpStatusCode.Accepted, """{"accepted":false,"reason":"zero_telemetry"}"""));
        })))
        {
            using var client = new ThoonClient(BaseOptions(), http202);
            await client.ReportCrashAsync(new ThoonCrashReport("Err", "boom"));
            await client.ReportStartAsync();
            Assert.Equal(1, calls202);
        }

        // 204 on start disables crash too
        var calls204 = 0;
        using (var http204 = new HttpClient(new StubHandler((_, _) =>
        {
            calls204++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        })))
        {
            using var client = new ThoonClient(BaseOptions(), http204);
            await client.ReportStartAsync();
            await client.ReportCrashAsync(new ThoonCrashReport("Err", "boom"));
            Assert.Equal(1, calls204);
        }

        // Changelog 304 + folded skew headers
        var clCalls = 0;
        using (var httpCl = new HttpClient(new StubHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/changelog.json", StringComparison.Ordinal))
            {
                clCalls++;
                if (clCalls == 2)
                {
                    Assert.True(req.Headers.TryGetValues("If-None-Match", out var vals) && vals.First() == "\"cl-1\"");
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
                }
                var res = JsonResponse(HttpStatusCode.OK, """{"channel":"stable","releases":[],"nextCursor":null}""");
                res.Headers.ETag = new EntityTagHeaderValue("\"cl-1\"");
                return Task.FromResult(res);
            }
            var skewRes = new HttpResponseMessage(HttpStatusCode.NoContent);
            skewRes.Headers.TryAddWithoutValidation("X-Thoon-Min-Version", "1.4.0, 1.4.0");
            skewRes.Headers.TryAddWithoutValidation("X-Thoon-Skew-Status", "behind, behind");
            skewRes.Headers.TryAddWithoutValidation("X-Thoon-Offered", "1, 1");
            return Task.FromResult(skewRes);
        })))
        {
            using var client = new ThoonClient(BaseOptions(), httpCl);
            var p1 = await client.GetChangelogAsync();
            Assert.False(p1.NotModified);
            var p2 = await client.GetChangelogAsync();
            Assert.True(p2.NotModified);
            Assert.Equal("\"cl-1\"", p2.ETag);

            var check = await client.CheckUpdateAsync();
            Assert.Equal("1.4.0", check.Skew?.MinVersion);
            Assert.Equal("behind", check.Skew?.Status);
            Assert.Equal(true, check.Skew?.Offered);
        }
    }

    [Fact]
    public async Task SelectAsset_NullSafe_PiiScrubbing_AndDisposeIdempotent()
    {
        Assert.Equal("any", ThoonClient.NormalizePlatform(null));
        Assert.Equal("windows", ThoonClient.NormalizePlatform("win64"));
        Assert.Equal("universal", ThoonClient.NormalizeArch(null));

        var nullAsset = new ThoonAsset(null, null, "full", "main", "any.bin", null, "https://api.thoon.dev/r/any");
        var picked = ThoonClient.SelectAsset([nullAsset], "linux", "x86_64");
        Assert.Equal("any.bin", picked?.FileName);

        string? crashBody = null;
        using var http = new HttpClient(new StubHandler(async (req, ct) =>
        {
            crashBody = await req.Content!.ReadAsStringAsync(ct);
            return JsonResponse(HttpStatusCode.Accepted, """{"accepted":true}""");
        }));

        var client = new ThoonClient(BaseOptions(), http);
        await client.ReportCrashAsync(new ThoonCrashReport(
            "InvalidOperationException",
            @"Failed for alice@example.com with Bearer tok_secret at C:\Users\alice\app.cs",
            "sig:/Users/bob/src/main.cs",
            "at /home/carol/app/Program.cs:42"));

        Assert.NotNull(crashBody);
        Assert.DoesNotContain("alice@example.com", crashBody!);
        Assert.DoesNotContain("tok_secret", crashBody!);
        Assert.DoesNotContain("alice", crashBody!);
        Assert.DoesNotContain("/Users/bob/", crashBody!);
        Assert.DoesNotContain("/home/carol/", crashBody!);
        Assert.Contains("[REDACTED_EMAIL]", crashBody!);
        Assert.Contains("Bearer [REDACTED]", crashBody!);

        // Dispose is idempotent
        client.Dispose();
        client.Dispose();
    }
}
