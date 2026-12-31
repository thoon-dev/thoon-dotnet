using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Thoon.Sdk;

/// <summary>
/// Minimal zero-dependency .NET 8 SDK for Thoon (HttpClient + System.Text.Json + SHA256).
/// Works with WinUI 3, WPF, Avalonia, .NET MAUI, Unity, Godot C#, and Velopack companion telemetry.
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
}

public sealed record ThoonAsset(
    [property: JsonPropertyName("platform")] string Platform,
    [property: JsonPropertyName("arch")] string Arch,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("component")] string? Component,
    [property: JsonPropertyName("fileName")] string FileName,
    [property: JsonPropertyName("sha256")] string? Sha256,
    [property: JsonPropertyName("url")] string Url);

public sealed record ThoonRelease(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("notes")] string? Notes,
    [property: JsonPropertyName("assets")] List<ThoonAsset> Assets);

public sealed record ThoonSkew(string MinVersion, string? Status);

public sealed record ThoonUpdateResult(
    string Status, // "available" | "current" | "manual_update_required"
    ThoonRelease? Release,
    ThoonAsset? Asset,
    ThoonSkew? Skew);

public sealed record ThoonCrashReport(
    string ErrorType,
    string Message,
    string Signature);

public sealed record ThoonChangelogEntry(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("notes")] string? Notes,
    [property: JsonPropertyName("publishedAt")] string? PublishedAt,
    [property: JsonPropertyName("critical")] bool? Critical);

public sealed record ThoonChangelogPage(
    [property: JsonPropertyName("channel")] string Channel,
    [property: JsonPropertyName("releases")] List<ThoonChangelogEntry> Releases,
    [property: JsonPropertyName("nextCursor")] string? NextCursor);

public sealed class ThoonClient
{
    private readonly ThoonOptions _opts;
    private readonly HttpClient _http;
    private readonly string _channel;
    private readonly string _platform;
    private readonly string _arch;

    public ThoonOptions Options => _opts;

    public ThoonClient(ThoonOptions options, HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(options.Org) || string.IsNullOrWhiteSpace(options.Project))
            throw new ArgumentException("Org and Project are required.");
        _opts = options;
        _http = httpClient ?? new HttpClient();
        _channel = string.IsNullOrWhiteSpace(options.Channel) ? "stable" : options.Channel.Trim();
        _platform = options.Platform ?? DetectPlatform();
        _arch = options.Arch ?? DetectArch();
    }

    private string FeedBase()
    {
        if (!string.IsNullOrWhiteSpace(_opts.FeedBaseUrl))
            return $"{_opts.FeedBaseUrl.TrimEnd('/')}/ch/{Uri.EscapeDataString(_channel)}";
        return $"{_opts.BaseUrl.TrimEnd('/')}/u/{Uri.EscapeDataString(_opts.Org)}/{Uri.EscapeDataString(_opts.Project)}/ch/{Uri.EscapeDataString(_channel)}";
    }

    private void ApplyHeaders(HttpRequestMessage req, bool includeLicense)
    {
        if (!string.IsNullOrWhiteSpace(_opts.DeviceId))
            req.Headers.TryAddWithoutValidation("X-Device-Id", _opts.DeviceId);
        if (includeLicense && !string.IsNullOrWhiteSpace(_opts.LicenseKey))
            req.Headers.TryAddWithoutValidation("X-License-Key", _opts.LicenseKey);
    }

    private static ThoonSkew? ReadSkew(HttpResponseMessage res)
    {
        if (!res.Headers.TryGetValues("X-Thoon-Min-Version", out var minValues)) return null;
        var min = minValues.FirstOrDefault();
        if (string.IsNullOrEmpty(min)) return null;
        string? status = res.Headers.TryGetValues("X-Thoon-Skew-Status", out var statusValues)
            ? statusValues.FirstOrDefault()
            : null;
        return new ThoonSkew(min, status);
    }

    public async Task<ThoonUpdateResult> CheckUpdateAsync(CancellationToken ct = default)
    {
        var url = $"{FeedBase()}/generic.json?platform={Uri.EscapeDataString(_platform)}&arch={Uri.EscapeDataString(_arch)}&currentVersion={Uri.EscapeDataString(_opts.CurrentVersion)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyHeaders(req, includeLicense: true);
        using var res = await _http.SendAsync(req, ct);
        var skew = ReadSkew(res);

        if (res.StatusCode == HttpStatusCode.NoContent)
            return new ThoonUpdateResult("current", null, null, skew);
        if (res.StatusCode == HttpStatusCode.UpgradeRequired)
            return new ThoonUpdateResult("manual_update_required", null, null, skew);
        res.EnsureSuccessStatusCode();

        var release = await res.Content.ReadFromJsonAsync<ThoonRelease>(cancellationToken: ct)
            ?? throw new InvalidDataException("Invalid Thoon release payload.");
        var asset = SelectAsset(release.Assets, _platform, _arch);
        return new ThoonUpdateResult("available", release, asset, skew);
    }

    public async Task<byte[]> DownloadVerifiedAsync(ThoonAsset asset, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(asset.Sha256))
            throw new InvalidDataException("Asset SHA-256 digest is missing.");
        using var req = new HttpRequestMessage(HttpMethod.Get, asset.Url);
        using var res = await _http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        var bytes = await res.Content.ReadAsByteArrayAsync(ct);
        var actual = Convert.ToHexString(SHA256.HashData(bytes));
        if (!string.Equals(actual, asset.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"SHA-256 mismatch: expected {asset.Sha256}, got {actual}");
        return bytes;
    }

    public Task ReportStartAsync(CancellationToken ct = default) =>
        PostReportAsync("boot-ok", new
        {
            version = _opts.CurrentVersion,
            channel = _channel,
            platform = _platform,
            arch = _arch,
        }, ct);

    public Task ReportCrashAsync(ThoonCrashReport report, CancellationToken ct = default) =>
        PostReportAsync(null, new
        {
            version = _opts.CurrentVersion,
            channel = _channel,
            platform = _platform,
            arch = _arch,
            errorType = report.ErrorType,
            message = report.Message,
            signature = report.Signature,
        }, ct);

    public async Task<ThoonChangelogPage> GetChangelogAsync(string? since = null, int? limit = null, CancellationToken ct = default)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(since)) query.Add($"since={Uri.EscapeDataString(since)}");
        if (limit.HasValue) query.Add($"limit={limit.Value}");
        var url = $"{FeedBase()}/changelog.json{(query.Count > 0 ? "?" + string.Join("&", query) : "")}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyHeaders(req, includeLicense: true);
        using var res = await _http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<ThoonChangelogPage>(cancellationToken: ct)
            ?? throw new InvalidDataException("Invalid Thoon changelog payload.");
    }

    public void AttachUnhandledExceptionHandler()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is not Exception ex) return;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
                ReportCrashAsync(new ThoonCrashReport(
                    ex.GetType().Name,
                    ex.Message,
                    $"{ex.GetType().FullName}:{ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim()}"),
                    cts.Token)
                    .GetAwaiter().GetResult();
            }
            catch
            {
                // Never mask the original exception.
            }
        };
    }

    private async Task PostReportAsync(string? suffix, object payload, CancellationToken ct)
    {
        var baseUrl = _opts.BaseUrl.TrimEnd('/');
        var path = suffix is null
            ? $"{baseUrl}/c/{Uri.EscapeDataString(_opts.Project)}?org={Uri.EscapeDataString(_opts.Org)}"
            : $"{baseUrl}/c/{Uri.EscapeDataString(_opts.Project)}/{suffix}?org={Uri.EscapeDataString(_opts.Org)}";
        using var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(payload),
        };
        ApplyHeaders(req, includeLicense: false);
        using var res = await _http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
    }

    public static ThoonAsset? SelectAsset(IEnumerable<ThoonAsset> assets, string platform, string arch)
    {
        ThoonAsset? Pick(string component)
        {
            var matching = assets.Where(a =>
                a.Kind == "full" &&
                (a.Component ?? "main") == component &&
                (a.Platform == platform || a.Platform == "any")).ToList();
            return matching.FirstOrDefault(a => a.Arch == arch)
                ?? matching.FirstOrDefault(a => a.Arch == "universal");
        }
        return Pick("main") ?? Pick("cli");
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
