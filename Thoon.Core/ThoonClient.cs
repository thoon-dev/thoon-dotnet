using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Thoon.Sdk;

/// <summary>
/// Configuration options for <see cref="ThoonClient"/>.
/// </summary>
public sealed class ThoonOptions
{
    public required string Org { get; init; }
    public required string Project { get; init; }
    public string Channel { get; init; } = "stable";
    public required string CurrentVersion { get; init; }
    public string? Platform { get; init; }
    public string? Arch { get; init; }
    public string? DeviceId { get; init; }
    public string? LicenseKey { get; init; }
    public string BaseUrl { get; init; } = "https://api.thoon.dev";
    public string? FeedBaseUrl { get; init; }
    public TimeSpan DownloadTimeout { get; init; } = TimeSpan.FromMinutes(5);
}

public enum ThoonUpdateStatus
{
    Available,
    Current,
    NotModified,
    ManualUpdateRequired,
}

public sealed class ThoonHttpException : HttpRequestException
{
    public string? ResponseBody { get; }
    public TimeSpan? RetryAfter { get; }

    public ThoonHttpException(
        HttpStatusCode statusCode,
        string? responseBody = null,
        TimeSpan? retryAfter = null,
        string? message = null)
        : base(
            message ?? $"Response status code does not indicate success: {(int)statusCode} ({statusCode}).",
            null,
            statusCode)
    {
        ResponseBody = responseBody;
        RetryAfter = retryAfter;
    }
}

public sealed record ThoonAsset(
    [property: JsonPropertyName("platform")] string? Platform,
    [property: JsonPropertyName("arch")] string? Arch,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("component")] string? Component,
    [property: JsonPropertyName("fileName")] string FileName,
    [property: JsonPropertyName("sha256")] string? Sha256,
    [property: JsonPropertyName("url")] string Url);

public sealed record ThoonRelease(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("notes")] string? Notes,
    [property: JsonPropertyName("assets")] List<ThoonAsset> Assets);

public sealed record ThoonSkew(string? MinVersion, string? Status, bool? Offered = null);

public sealed record ThoonManualUpdateDetails(
    string? MinimumVersion,
    string? LatestVersion,
    string? Notes);

public sealed record ThoonUpdateResult(
    ThoonUpdateStatus Status,
    ThoonRelease? Release = null,
    ThoonAsset? Asset = null,
    ThoonSkew? Skew = null,
    ThoonManualUpdateDetails? ManualUpdate = null,
    string? ETag = null);

public sealed record ThoonCrashReport(
    string ErrorType,
    string Message,
    string? Signature = null,
    string? Stack = null);

public sealed record ReportStartOptions(
    string? Campaign = null,
    string? RollbackFromVersion = null,
    string? RebootReason = null);

public sealed record ThoonChangelogEntry(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("notes")] string? Notes,
    [property: JsonPropertyName("publishedAt")] string? PublishedAt,
    [property: JsonPropertyName("critical")] bool? Critical,
    [property: JsonPropertyName("url")] string? Url = null);

public sealed record ThoonChangelogPage(
    [property: JsonPropertyName("channel")] string Channel,
    [property: JsonPropertyName("releases")] List<ThoonChangelogEntry> Releases,
    [property: JsonPropertyName("nextCursor")] string? NextCursor,
    string? ETag = null,
    bool NotModified = false);

public sealed record ThoonFeedUrls(
    string FeedBase,
    string GenericJson,
    string ChangelogJson,
    string AppcastXml,
    string AppcastWindowsXml,
    string VelopackWin,
    string VelopackMac,
    string VelopackLinux,
    string AutoUpdaterXml,
    string Update4jXml);

/// <summary>
/// Minimal zero-dependency .NET 8 SDK for Thoon (HttpClient + System.Text.Json + SHA256).
/// Works with WinUI 3, WPF, Avalonia, .NET MAUI, Unity, Godot C#, and Velopack companion telemetry.
/// </summary>
/// <remarks>
/// When supplying a custom <see cref="HttpClient"/>, configure its handler with
/// <see cref="SocketsHttpHandler.AllowAutoRedirect"/> set to <see langword="false"/> so this client
/// can enforce cross-origin header stripping and HTTPS downgrade protection during redirects.
/// </remarks>
public sealed class ThoonClient : IDisposable
{
    private const int MaxRedirects = 5;
    private const int MaxJsonBytes = 1024 * 1024;
    private const int MaxErrorBodyBytes = 4096;
    private const int MaxCacheEntries = 64;
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TelemetryTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CrashHookTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultDownloadTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    private static readonly Regex PiiBearerRegex = new(@"Bearer\s+[A-Za-z0-9._~+/=-]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex PiiMacHomeRegex = new(@"/Users/[^/\s:]+/", RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex PiiLinuxHomeRegex = new(@"/home/[^/\s:]+/", RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex PiiWinHomeRegex = new(@"[A-Za-z]:\\Users\\[^\\\s:]+\\", RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex PiiEmailRegex = new(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", RegexOptions.Compiled, RegexTimeout);

    private readonly ThoonOptions _opts;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _org;
    private readonly string _project;
    private readonly string _channel;
    private readonly string _currentVersion;
    private readonly string _baseUrl;
    private readonly string? _feedBaseUrl;
    private readonly string _platform;
    private readonly string _arch;
    private readonly TimeSpan _downloadTimeout;
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, (string ETag, ThoonRelease? Release)> _updateCache = new();
    private readonly Queue<string> _updateCacheOrder = new();
    private readonly Dictionary<string, string> _changelogEtags = new();
    private readonly Queue<string> _changelogEtagOrder = new();
    private volatile bool _telemetryDisabled;
    private int _disposed;

    public ThoonOptions Options => _opts;

    public ThoonClient(ThoonOptions options, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var org = options.Org?.Trim();
        var project = options.Project?.Trim();
        var currentVersion = options.CurrentVersion?.Trim();
        if (string.IsNullOrEmpty(org))
            throw new ArgumentException("Org is required.", nameof(options));
        if (string.IsNullOrEmpty(project))
            throw new ArgumentException("Project is required.", nameof(options));
        if (string.IsNullOrEmpty(currentVersion))
            throw new ArgumentException("CurrentVersion is required.", nameof(options));

        var baseUrl = string.IsNullOrWhiteSpace(options.BaseUrl)
            ? "https://api.thoon.dev"
            : options.BaseUrl.Trim().TrimEnd('/');
        if (!IsTrustedUrl(baseUrl))
            throw new ArgumentException($"Untrusted BaseUrl: {options.BaseUrl}", nameof(options));

        string? feedBaseUrl = null;
        if (!string.IsNullOrWhiteSpace(options.FeedBaseUrl))
        {
            feedBaseUrl = options.FeedBaseUrl.Trim().TrimEnd('/');
            if (!IsTrustedUrl(feedBaseUrl))
                throw new ArgumentException($"Untrusted FeedBaseUrl: {options.FeedBaseUrl}", nameof(options));
        }

        _org = org;
        _project = project;
        _currentVersion = currentVersion;
        _channel = string.IsNullOrWhiteSpace(options.Channel) ? "stable" : options.Channel.Trim();
        _baseUrl = baseUrl;
        _feedBaseUrl = feedBaseUrl;
        _platform = string.IsNullOrWhiteSpace(options.Platform)
            ? DetectPlatform()
            : NormalizePlatform(options.Platform);
        _arch = string.IsNullOrWhiteSpace(options.Arch)
            ? DetectArch()
            : NormalizeArch(options.Arch);
        _downloadTimeout = options.DownloadTimeout > TimeSpan.Zero
            ? options.DownloadTimeout
            : DefaultDownloadTimeout;

        _opts = new ThoonOptions
        {
            Org = _org,
            Project = _project,
            Channel = _channel,
            CurrentVersion = _currentVersion,
            Platform = _platform,
            Arch = _arch,
            DeviceId = options.DeviceId,
            LicenseKey = options.LicenseKey,
            BaseUrl = _baseUrl,
            FeedBaseUrl = _feedBaseUrl,
            DownloadTimeout = _downloadTimeout,
        };

        if (httpClient is null)
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                ConnectTimeout = ConnectTimeout,
            };
            _http = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            _ownsHttp = true;
        }
        else
        {
            _http = httpClient;
            _ownsHttp = false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _ownsHttp)
            _http.Dispose();
    }

    public ThoonFeedUrls Urls(string? channel = null)
    {
        var feedBase = BuildFeedBaseUrl(_opts, channel);
        return new ThoonFeedUrls(
            FeedBase: feedBase,
            GenericJson: $"{feedBase}/generic.json",
            ChangelogJson: $"{feedBase}/changelog.json",
            AppcastXml: $"{feedBase}/appcast.xml",
            AppcastWindowsXml: $"{feedBase}/appcast-windows.xml",
            VelopackWin: $"{feedBase}/releases.win.json",
            VelopackMac: $"{feedBase}/releases.osx.json",
            VelopackLinux: $"{feedBase}/releases.linux.json",
            AutoUpdaterXml: $"{feedBase}/autoupdater.xml",
            Update4jXml: $"{feedBase}/update4j.xml");
    }

    public static string BuildFeedBaseUrl(ThoonOptions options, string? channel = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var ch = string.IsNullOrWhiteSpace(channel) ? options.Channel : channel;
        ch = string.IsNullOrWhiteSpace(ch) ? "stable" : ch.Trim();

        if (!string.IsNullOrWhiteSpace(options.FeedBaseUrl))
            return $"{options.FeedBaseUrl.Trim().TrimEnd('/')}/ch/{Uri.EscapeDataString(ch)}";

        var baseUrl = string.IsNullOrWhiteSpace(options.BaseUrl)
            ? "https://api.thoon.dev"
            : options.BaseUrl.Trim().TrimEnd('/');
        var org = options.Org.Trim();
        var project = options.Project.Trim();
        return $"{baseUrl}/u/{Uri.EscapeDataString(org)}/{Uri.EscapeDataString(project)}/ch/{Uri.EscapeDataString(ch)}";
    }

    public async Task<ThoonUpdateResult> CheckUpdateAsync(
        string? channel = null,
        string? ifNoneMatch = null,
        CancellationToken ct = default)
    {
        var feedBase = BuildFeedBaseUrl(_opts, channel);
        var url = $"{feedBase}/generic.json?platform={Uri.EscapeDataString(_platform)}&arch={Uri.EscapeDataString(_arch)}&currentVersion={Uri.EscapeDataString(_currentVersion)}";

        string? etagToSend = string.IsNullOrWhiteSpace(ifNoneMatch) ? null : ifNoneMatch.Trim();
        ThoonRelease? cachedRelease = null;
        lock (_cacheLock)
        {
            if (_updateCache.TryGetValue(url, out var cached))
            {
                if (etagToSend is null)
                {
                    etagToSend = cached.ETag;
                    cachedRelease = cached.Release;
                }
                else if (string.Equals(etagToSend, cached.ETag, StringComparison.Ordinal))
                {
                    cachedRelease = cached.Release;
                }
            }
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(MetadataTimeout);

        using var res = await SendFollowingRedirectsAsync(
            new Uri(url),
            HttpMethod.Get,
            bodyBytes: null,
            includeLicense: true,
            includeDeviceId: true,
            ifNoneMatch: etagToSend,
            cts.Token).ConfigureAwait(false);

        var skew = ReadSkew(res);
        var responseEtag = ReadETag(res);

        if (res.StatusCode == HttpStatusCode.NoContent)
            return new ThoonUpdateResult(ThoonUpdateStatus.Current, Skew: skew, ETag: responseEtag);

        if (res.StatusCode == HttpStatusCode.NotModified)
        {
            var matchedRelease = (responseEtag is null || string.Equals(responseEtag, etagToSend, StringComparison.Ordinal))
                ? cachedRelease
                : null;
            var cachedAsset = matchedRelease is null
                ? null
                : SelectAsset(matchedRelease.Assets, _platform, _arch);
            return new ThoonUpdateResult(
                ThoonUpdateStatus.NotModified,
                Release: matchedRelease,
                Asset: cachedAsset,
                Skew: skew,
                ETag: responseEtag ?? etagToSend);
        }

        if (res.StatusCode == HttpStatusCode.UpgradeRequired)
        {
            var details = await ReadManualUpdateDetailsAsync(res, cts.Token).ConfigureAwait(false);
            return new ThoonUpdateResult(
                ThoonUpdateStatus.ManualUpdateRequired,
                Skew: skew,
                ManualUpdate: details,
                ETag: responseEtag);
        }

        await EnsureSuccessOrThrowAsync(res, cts.Token).ConfigureAwait(false);

        var jsonBytes = await ReadBoundedBytesAsync(res.Content, MaxJsonBytes, cts.Token).ConfigureAwait(false);
        ThoonRelease? release;
        try
        {
            release = JsonSerializer.Deserialize<ThoonRelease>(jsonBytes);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Invalid Thoon release payload.", ex);
        }
        if (release is null || string.IsNullOrWhiteSpace(release.Version))
            throw new InvalidDataException("Invalid Thoon release payload.");

        var trustedAssets = (release.Assets ?? [])
            .Where(a => a is not null && IsTrustedUrl(a.Url))
            .ToList();
        var sanitizedRelease = release with { Assets = trustedAssets };
        var asset = SelectAsset(trustedAssets, _platform, _arch);

        if (!string.IsNullOrEmpty(responseEtag))
        {
            lock (_cacheLock)
            {
                if (!_updateCache.ContainsKey(url))
                {
                    while (_updateCache.Count >= MaxCacheEntries && _updateCacheOrder.TryDequeue(out var oldest))
                        _updateCache.Remove(oldest);
                    _updateCacheOrder.Enqueue(url);
                }
                _updateCache[url] = (responseEtag, sanitizedRelease);
            }
        }

        return new ThoonUpdateResult(
            ThoonUpdateStatus.Available,
            Release: sanitizedRelease,
            Asset: asset,
            Skew: skew,
            ETag: responseEtag);
    }

    public async Task<byte[]> DownloadVerifiedAsync(ThoonAsset asset, CancellationToken ct = default)
    {
        var expectedHex = ValidateAssetForDownload(asset);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_downloadTimeout);

        using var res = await SendFollowingRedirectsAsync(
            new Uri(asset.Url),
            HttpMethod.Get,
            bodyBytes: null,
            includeLicense: false,
            includeDeviceId: false,
            ifNoneMatch: null,
            cts.Token).ConfigureAwait(false);
        await EnsureSuccessOrThrowAsync(res, cts.Token).ConfigureAwait(false);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var stream = await res.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false)) > 0)
        {
            hasher.AppendData(buffer, 0, read);
            memory.Write(buffer, 0, read);
        }

        VerifyDigest(hasher.GetHashAndReset(), expectedHex);
        return memory.ToArray();
    }

    public async Task DownloadVerifiedToFileAsync(
        ThoonAsset asset,
        string destinationPath,
        CancellationToken ct = default)
    {
        var expectedHex = ValidateAssetForDownload(asset);
        if (string.IsNullOrWhiteSpace(destinationPath))
            throw new ArgumentException("Destination path is required.", nameof(destinationPath));

        var fullDest = Path.GetFullPath(destinationPath);
        var dir = Path.GetDirectoryName(fullDest)
            ?? throw new ArgumentException("Destination path must have a parent directory.", nameof(destinationPath));
        Directory.CreateDirectory(dir);
        var tmpPath = Path.Combine(dir, $".thoon-{Guid.NewGuid():N}.tmp");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_downloadTimeout);

        try
        {
            using var res = await SendFollowingRedirectsAsync(
                new Uri(asset.Url),
                HttpMethod.Get,
                bodyBytes: null,
                includeLicense: false,
                includeDeviceId: false,
                ifNoneMatch: null,
                cts.Token).ConfigureAwait(false);
            await EnsureSuccessOrThrowAsync(res, cts.Token).ConfigureAwait(false);

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var remoteStream = await res.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
            await using (var fileStream = new FileStream(
                tmpPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await remoteStream.ReadAsync(buffer, cts.Token).ConfigureAwait(false)) > 0)
                {
                    hasher.AppendData(buffer, 0, read);
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cts.Token).ConfigureAwait(false);
                }
                await fileStream.FlushAsync(cts.Token).ConfigureAwait(false);
            }

            VerifyDigest(hasher.GetHashAndReset(), expectedHex);
            File.Move(tmpPath, fullDest, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tmpPath);
            throw;
        }
    }

    public Task ReportStartAsync(CancellationToken ct = default) =>
        ReportStartAsync(new ReportStartOptions(), ct);

    public async Task ReportStartAsync(ReportStartOptions options, CancellationToken ct = default)
    {
        if (_telemetryDisabled) return;
        ArgumentNullException.ThrowIfNull(options);

        var payload = new Dictionary<string, object?>
        {
            ["version"] = _currentVersion,
            ["channel"] = _channel,
            ["platform"] = _platform,
            ["arch"] = _arch,
        };
        if (!string.IsNullOrWhiteSpace(_opts.DeviceId))
            payload["deviceId"] = _opts.DeviceId;
        if (!string.IsNullOrWhiteSpace(options.Campaign))
            payload["campaign"] = options.Campaign;
        if (!string.IsNullOrWhiteSpace(options.RollbackFromVersion))
            payload["rollbackFromVersion"] = options.RollbackFromVersion;
        if (!string.IsNullOrWhiteSpace(options.RebootReason))
            payload["rebootReason"] = options.RebootReason;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TelemetryTimeout);
        await PostReportAsync("boot-ok", payload, cts.Token).ConfigureAwait(false);
    }

    public async Task ReportCrashAsync(ThoonCrashReport report, CancellationToken ct = default)
    {
        if (_telemetryDisabled) return;
        ArgumentNullException.ThrowIfNull(report);

        var payload = new Dictionary<string, object?>
        {
            ["version"] = _currentVersion,
            ["channel"] = _channel,
            ["platform"] = _platform,
            ["arch"] = _arch,
            ["errorType"] = ScrubPii(report.ErrorType ?? "Error", 256),
            ["message"] = ScrubPii(report.Message ?? string.Empty, 2048),
        };
        if (!string.IsNullOrWhiteSpace(report.Signature))
            payload["signature"] = ScrubPii(report.Signature, 256);
        if (!string.IsNullOrWhiteSpace(report.Stack))
            payload["stack"] = ScrubPii(report.Stack, 16384);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TelemetryTimeout);
        await PostReportAsync(null, payload, cts.Token).ConfigureAwait(false);
    }

    public async Task<ThoonChangelogPage> GetChangelogAsync(
        string? since = null,
        int? limit = null,
        string? cursor = null,
        CancellationToken ct = default)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(since))
            query.Add($"since={Uri.EscapeDataString(since)}");
        if (limit.HasValue)
            query.Add($"limit={limit.Value}");
        if (!string.IsNullOrWhiteSpace(cursor))
            query.Add($"cursor={Uri.EscapeDataString(cursor)}");

        var url = $"{BuildFeedBaseUrl(_opts)}/changelog.json{(query.Count > 0 ? "?" + string.Join("&", query) : "")}";
        string? etagToSend;
        lock (_cacheLock)
        {
            _changelogEtags.TryGetValue(url, out etagToSend);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(MetadataTimeout);

        using var res = await SendFollowingRedirectsAsync(
            new Uri(url),
            HttpMethod.Get,
            bodyBytes: null,
            includeLicense: true,
            includeDeviceId: true,
            ifNoneMatch: etagToSend,
            cts.Token).ConfigureAwait(false);

        var responseEtag = ReadETag(res);
        if (res.StatusCode == HttpStatusCode.NotModified)
        {
            return new ThoonChangelogPage(
                Channel: _channel,
                Releases: [],
                NextCursor: null,
                ETag: responseEtag ?? etagToSend,
                NotModified: true);
        }

        await EnsureSuccessOrThrowAsync(res, cts.Token).ConfigureAwait(false);
        var jsonBytes = await ReadBoundedBytesAsync(res.Content, MaxJsonBytes, cts.Token).ConfigureAwait(false);
        ThoonChangelogPage? page;
        try
        {
            page = JsonSerializer.Deserialize<ThoonChangelogPage>(jsonBytes);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Invalid Thoon changelog payload.", ex);
        }
        if (page is null)
            throw new InvalidDataException("Invalid Thoon changelog payload.");

        var sanitizedEntries = (page.Releases ?? [])
            .Select(entry => entry.Url is not null && !IsTrustedUrl(entry.Url)
                ? entry with { Url = null }
                : entry)
            .ToList();

        if (!string.IsNullOrEmpty(responseEtag))
        {
            lock (_cacheLock)
            {
                if (!_changelogEtags.ContainsKey(url))
                {
                    while (_changelogEtags.Count >= MaxCacheEntries && _changelogEtagOrder.TryDequeue(out var oldest))
                        _changelogEtags.Remove(oldest);
                    _changelogEtagOrder.Enqueue(url);
                }
                _changelogEtags[url] = responseEtag;
            }
        }

        return page with { Releases = sanitizedEntries, ETag = responseEtag };
    }

    public void AttachUnhandledExceptionHandler() =>
        AttachCrashGuard(this, "dotnet", includeUnobservedTasks: false);

    /// <summary>
    /// Attaches a process-level crash guard that reports exceptions with a 1500ms timeout
    /// without deadlocking UI synchronization contexts.
    /// </summary>
    public static void AttachCrashGuard(
        ThoonClient client,
        string tag,
        bool includeUnobservedTasks = false)
    {
        ArgumentNullException.ThrowIfNull(client);
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                ReportExceptionBlocking(client, tag, ex, "unhandled");
        };

        if (includeUnobservedTasks)
        {
            TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                ReportExceptionBlocking(client, tag, args.Exception, "unobserved_task");
            };
        }
    }

    /// <summary>
    /// Reports an exception to Crash Guard with a formatted signature and swallows errors
    /// so telemetry never masks the original exception.
    /// </summary>
    public static async Task ReportExceptionAsync(
        ThoonClient client,
        string tag,
        Exception ex,
        string stage = "runtime",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(ex);
        try
        {
            var topFrame = ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim() ?? "unknown";
            await client.ReportCrashAsync(
                new ThoonCrashReport(
                    ex.GetType().Name,
                    ex.Message,
                    $"{tag}:{stage}:{topFrame}",
                    ex.StackTrace),
                ct).ConfigureAwait(false);
        }
        catch
        {
            // Never mask the original exception.
        }
    }

    private static void ReportExceptionBlocking(ThoonClient client, string tag, Exception ex, string source)
    {
        try
        {
            using var cts = new CancellationTokenSource(CrashHookTimeout);
            Task.Run(() => ReportExceptionAsync(client, tag, ex, source, cts.Token), cts.Token)
                .Wait(CrashHookTimeout);
        }
        catch
        {
            // Never mask the original exception.
        }
    }

    internal static string ScrubPii(string text, int maxBytes)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var cleaned = PiiBearerRegex.Replace(text, "Bearer [REDACTED]");
        cleaned = PiiMacHomeRegex.Replace(cleaned, "/Users/[REDACTED]/");
        cleaned = PiiLinuxHomeRegex.Replace(cleaned, "/home/[REDACTED]/");
        cleaned = PiiWinHomeRegex.Replace(cleaned, @"C:\Users\[REDACTED]\");
        cleaned = PiiEmailRegex.Replace(cleaned, "[REDACTED_EMAIL]");

        var utf8 = Encoding.UTF8.GetBytes(cleaned);
        if (utf8.Length <= maxBytes) return cleaned;

        var len = maxBytes;
        while (len > 0 && (utf8[len - 1] & 0xC0) == 0x80)
            len--;
        if (len > 0 && (utf8[len - 1] & 0x80) != 0)
        {
            // Avoid slicing a multi-byte lead byte at the boundary.
            var lead = utf8[len - 1];
            int seqLen = (lead & 0xE0) == 0xC0 ? 2 : (lead & 0xF0) == 0xE0 ? 3 : 4;
            if (len - 1 + seqLen > maxBytes)
                len--;
        }
        return Encoding.UTF8.GetString(utf8, 0, len);
    }

    private async Task PostReportAsync(
        string? suffix,
        Dictionary<string, object?> payload,
        CancellationToken ct)
    {
        var path = suffix is null
            ? $"{_baseUrl}/c/{Uri.EscapeDataString(_project)}?org={Uri.EscapeDataString(_org)}"
            : $"{_baseUrl}/c/{Uri.EscapeDataString(_project)}/{suffix}?org={Uri.EscapeDataString(_org)}";
        var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        var res = await SendFollowingRedirectsAsync(
            new Uri(path),
            HttpMethod.Post,
            bodyBytes,
            includeLicense: false,
            includeDeviceId: true,
            ifNoneMatch: null,
            ct).ConfigureAwait(false);
        try
        {
            if (res.StatusCode == HttpStatusCode.NoContent)
            {
                _telemetryDisabled = true;
                return;
            }

            await EnsureSuccessOrThrowAsync(res, ct).ConfigureAwait(false);

            if (res.StatusCode == HttpStatusCode.Accepted)
            {
                try
                {
                    var body = await ReadBoundedBytesAsync(res.Content, 16 * 1024, ct).ConfigureAwait(false);
                    if (body.Length > 0)
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                            doc.RootElement.TryGetProperty("accepted", out var accepted) &&
                            accepted.ValueKind == JsonValueKind.False &&
                            doc.RootElement.TryGetProperty("reason", out var reason) &&
                            string.Equals(reason.GetString(), "zero_telemetry", StringComparison.Ordinal))
                        {
                            _telemetryDisabled = true;
                        }
                    }
                }
                catch
                {
                    // Ignore malformed telemetry response bodies.
                }
            }
        }
        finally
        {
            res.Dispose();
        }
    }

    private async Task<HttpResponseMessage> SendFollowingRedirectsAsync(
        Uri initialUri,
        HttpMethod initialMethod,
        byte[]? bodyBytes,
        bool includeLicense,
        bool includeDeviceId,
        string? ifNoneMatch,
        CancellationToken ct)
    {
        var currentUri = initialUri;
        var method = initialMethod;
        var body = bodyBytes;
        var sameOrigin = true;

        for (var hops = 0; hops <= MaxRedirects; hops++)
        {
            if (currentUri.Scheme is not ("http" or "https"))
                throw new HttpRequestException($"Refused unsupported URL scheme: {currentUri.Scheme}");

            using var req = new HttpRequestMessage(method, currentUri);
            if (body is not null && method != HttpMethod.Get && method != HttpMethod.Head)
            {
                req.Content = new ByteArrayContent(body);
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json")
                {
                    CharSet = "utf-8",
                };
            }

            if (sameOrigin)
            {
                if (includeDeviceId && !string.IsNullOrWhiteSpace(_opts.DeviceId))
                    req.Headers.TryAddWithoutValidation("X-Device-Id", _opts.DeviceId);
                if (includeLicense && !string.IsNullOrWhiteSpace(_opts.LicenseKey))
                    req.Headers.TryAddWithoutValidation("X-License-Key", _opts.LicenseKey);
            }
            else
            {
                req.Headers.Remove("Authorization");
                req.Headers.Remove("Cookie");
                req.Headers.Remove("X-Device-Id");
                req.Headers.Remove("X-License-Key");
            }

            if (!string.IsNullOrWhiteSpace(ifNoneMatch) && method == HttpMethod.Get)
                req.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);

            var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var code = (int)res.StatusCode;
            if (code is not (301 or 302 or 303 or 307 or 308))
                return res;

            var location = res.Headers.Location;
            res.Dispose();
            if (location is null)
                throw new HttpRequestException($"Redirect ({code}) missing Location header.");
            if (hops == MaxRedirects)
                throw new HttpRequestException($"Exceeded maximum redirect limit ({MaxRedirects}).");

            var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            if (nextUri.Scheme is not ("http" or "https"))
                throw new HttpRequestException($"Refused redirect to unsupported scheme: {nextUri.Scheme}");
            if (string.Equals(currentUri.Scheme, "https", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(nextUri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            {
                throw new HttpRequestException("Refused insecure HTTPS to HTTP redirect.");
            }
            if (!IsTrustedUrl(nextUri.AbsoluteUri))
                throw new HttpRequestException($"Refused untrusted redirect URL: {nextUri.AbsoluteUri}");

            if (!IsSameOrigin(initialUri, nextUri))
                sameOrigin = false;

            if ((code == 303 && method != HttpMethod.Get && method != HttpMethod.Head) ||
                ((code == 301 || code == 302) && method == HttpMethod.Post))
            {
                method = HttpMethod.Get;
                body = null;
            }

            currentUri = nextUri;
        }

        throw new HttpRequestException($"Exceeded maximum redirect limit ({MaxRedirects}).");
    }

    private static async Task EnsureSuccessOrThrowAsync(HttpResponseMessage res, CancellationToken ct)
    {
        if (res.IsSuccessStatusCode) return;
        var body = await ReadErrorSnippetAsync(res.Content, MaxErrorBodyBytes, ct).ConfigureAwait(false);
        TimeSpan? retryAfter = res.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
            ? ParseRetryAfter(res)
            : null;
        throw new ThoonHttpException(res.StatusCode, body, retryAfter);
    }

    internal static TimeSpan? ParseRetryAfter(HttpResponseMessage res, DateTimeOffset? now = null)
    {
        var refTime = now ?? DateTimeOffset.UtcNow;
        var header = res.Headers.RetryAfter;
        if (header is not null)
        {
            if (header.Delta.HasValue)
                return header.Delta.Value < TimeSpan.Zero ? TimeSpan.Zero : header.Delta.Value;
            if (header.Date.HasValue)
            {
                var diff = header.Date.Value - refTime;
                return diff < TimeSpan.Zero ? TimeSpan.Zero : diff;
            }
        }

        var raw = FirstTokenHeader(res, "Retry-After");
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var secs) &&
            double.IsFinite(secs))
        {
            return secs <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(secs);
        }

        if (res.Headers.TryGetValues("Retry-After", out var allValues))
        {
            var fullRaw = allValues.FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(fullRaw) &&
                DateTimeOffset.TryParse(
                    fullRaw,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var dt))
            {
                var diff = dt - refTime;
                return diff < TimeSpan.Zero ? TimeSpan.Zero : diff;
            }
        }

        return null;
    }

    private static bool IsSameOrigin(Uri a, Uri b)
    {
        return string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
            && EffectivePort(a) == EffectivePort(b);
    }

    private static int EffectivePort(Uri uri)
    {
        if (!uri.IsDefaultPort) return uri.Port;
        return uri.Scheme.ToLowerInvariant() switch
        {
            "https" => 443,
            "http" => 80,
            _ => -1,
        };
    }

    public static bool IsTrustedUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return false;
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase))
        {
            var host = uri.Host.ToLowerInvariant();
            return host is "localhost" or "127.0.0.1" or "::1" or "[::1]";
        }
        return false;
    }

    private static string ValidateAssetForDownload(ThoonAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (!IsTrustedUrl(asset.Url))
            throw new InvalidDataException($"Untrusted asset URL: {asset.Url}");
        if (string.IsNullOrWhiteSpace(asset.Sha256))
            throw new InvalidDataException("Asset SHA-256 digest is missing.");

        var expected = asset.Sha256.Trim();
        if (expected.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            expected = expected["sha256:".Length..];
        if (expected.Length != 64 || !expected.All(Uri.IsHexDigit))
            throw new InvalidDataException("Asset SHA-256 digest must be 64 hexadecimal characters.");
        return expected;
    }

    private static void VerifyDigest(byte[] actualHash, string expectedHex)
    {
        var actualHex = Convert.ToHexString(actualHash);
        var actualBytes = Encoding.ASCII.GetBytes(actualHex.ToLowerInvariant());
        var expectedBytes = Encoding.ASCII.GetBytes(expectedHex.ToLowerInvariant());
        if (!CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes))
            throw new InvalidDataException($"SHA-256 mismatch: expected {expectedHex}, got {actualHex}");
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[16384];
        int total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException($"Response body exceeds {maxBytes} bytes.");
            memory.Write(buffer, 0, read);
        }
        return memory.ToArray();
    }

    private static async Task<string?> ReadErrorSnippetAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        try
        {
            await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = new byte[maxBytes];
            int total = 0;
            while (total < maxBytes)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total, maxBytes - total), ct).ConfigureAwait(false);
                if (read <= 0) break;
                total += read;
            }
            return total == 0 ? null : Encoding.UTF8.GetString(buffer, 0, total);
        }
        catch
        {
            return null;
        }
    }

    private static ThoonSkew? ReadSkew(HttpResponseMessage res)
    {
        var min = FirstTokenHeader(res, "X-Thoon-Min-Version");
        var status = FirstTokenHeader(res, "X-Thoon-Skew-Status");
        var offeredRaw = FirstTokenHeader(res, "X-Thoon-Offered");
        bool? offered = offeredRaw switch
        {
            "1" => true,
            "0" => false,
            _ => null,
        };
        if (min is null && status is null && offered is null) return null;
        return new ThoonSkew(min, status, offered);
    }

    private static string? ReadETag(HttpResponseMessage res)
    {
        var raw = res.Headers.ETag?.ToString() ?? FirstHeaderValue(res, "ETag");
        var trimmed = raw?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static string? FirstHeaderValue(HttpResponseMessage res, string name) =>
        res.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static string? FirstTokenHeader(HttpResponseMessage res, string name)
    {
        if (!res.Headers.TryGetValues(name, out var values)) return null;
        foreach (var raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            foreach (var part in raw.Split(','))
            {
                var trimmed = part.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                    return trimmed;
            }
        }
        return null;
    }

    private static async Task<ThoonManualUpdateDetails?> ReadManualUpdateDetailsAsync(
        HttpResponseMessage res,
        CancellationToken ct)
    {
        try
        {
            var bytes = await ReadBoundedBytesAsync(res.Content, 64 * 1024, ct).ConfigureAwait(false);
            if (bytes.Length == 0) return null;
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!doc.RootElement.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object)
                return null;
            if (!error.TryGetProperty("details", out var details) || details.ValueKind != JsonValueKind.Object)
                return null;

            string? minVersion = details.TryGetProperty("minimumVersion", out var mv) && mv.ValueKind == JsonValueKind.String
                ? mv.GetString()
                : null;
            string? latestVersion = details.TryGetProperty("latestVersion", out var lv) && lv.ValueKind == JsonValueKind.String
                ? lv.GetString()
                : null;
            string? notes = details.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.String
                ? n.GetString()
                : null;
            return new ThoonManualUpdateDetails(minVersion, latestVersion, notes);
        }
        catch
        {
            return null;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    public static ThoonAsset? SelectAsset(IEnumerable<ThoonAsset> assets, string? platform, string? arch)
    {
        var normPlatform = NormalizePlatform(platform);
        var normArch = NormalizeArch(arch);

        ThoonAsset? Pick(string component)
        {
            var matching = assets.Where(a =>
                a is not null &&
                a.Kind == "full" &&
                (a.Component ?? "main") == component &&
                (NormalizePlatform(a.Platform) == normPlatform || NormalizePlatform(a.Platform) == "any")).ToList();
            return matching.FirstOrDefault(a => NormalizeArch(a.Arch) == normArch)
                ?? matching.FirstOrDefault(a => NormalizeArch(a.Arch) == "universal");
        }
        return Pick("main") ?? Pick("cli");
    }

    public static string NormalizePlatform(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "any";
        return value.Trim().ToLowerInvariant() switch
        {
            "macos" or "osx" or "mac" or "darwin" => "darwin",
            "win32" or "win64" or "win" or "windows" => "windows",
            "linux" => "linux",
            "ios" => "ios",
            "android" => "android",
            var other => other,
        };
    }

    public static string NormalizeArch(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "universal";
        return value.Trim().ToLowerInvariant() switch
        {
            "arm64" or "arm64e" or "aarch64" => "aarch64",
            "amd64" or "x64" or "x86-64" or "x86_64" => "x86_64",
            "ia32" or "i386" or "i686" or "386" or "x86" => "x86",
            "arm" or "armv7l" or "armv7" => "armv7",
            "universal" => "universal",
            var other => other,
        };
    }

    private static string DetectPlatform()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return "darwin";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return "windows";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return "linux";
        return "any";
    }

    private static string DetectArch() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.Arm64 => "aarch64",
        Architecture.X64 => "x86_64",
        Architecture.X86 => "x86",
        Architecture.Arm => "armv7",
        _ => "universal",
    };
}
