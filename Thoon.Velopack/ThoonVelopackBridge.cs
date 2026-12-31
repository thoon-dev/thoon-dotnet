using Thoon.Sdk;

namespace Thoon.Velopack;

/// <summary>
/// Velopack companion bridge providing Thoon feed URLs and Crash Guard lifecycle reporting.
/// Has zero Velopack package dependency so it works with any Velopack version.
/// </summary>
public sealed class ThoonVelopackBridge
{
    private readonly ThoonClient _client;
    private bool _started;

    public ThoonVelopackBridge(ThoonClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    /// <summary>
    /// Returns the base channel feed URL to pass to Velopack's <c>new UpdateManager(feedUrl)</c>.
    /// </summary>
    public string FeedUrl(string? channel = null) =>
        BuildFeedUrl(_client.Options, channel);

    /// <summary>
    /// Returns the platform-specific Velopack manifest URL (<c>releases.win.json</c>,
    /// <c>releases.osx.json</c>, or <c>releases.linux.json</c>).
    /// </summary>
    public string ManifestUrl(string? platform = null, string? channel = null) =>
        BuildManifestUrl(_client.Options, platform, channel);

    /// <summary>
    /// Builds the base Velopack feed URL for a Thoon project and channel.
    /// </summary>
    public static string BuildFeedUrl(ThoonOptions options, string? channel = null)
    {
        var ch = string.IsNullOrWhiteSpace(channel) ? options.Channel : channel;
        if (!string.IsNullOrWhiteSpace(options.FeedBaseUrl))
            return $"{options.FeedBaseUrl.TrimEnd('/')}/ch/{Uri.EscapeDataString(ch)}";
        return $"{options.BaseUrl.TrimEnd('/')}/u/{Uri.EscapeDataString(options.Org)}/{Uri.EscapeDataString(options.Project)}/ch/{Uri.EscapeDataString(ch)}";
    }

    /// <summary>
    /// Builds the platform-specific Velopack JSON manifest URL.
    /// </summary>
    public static string BuildManifestUrl(ThoonOptions options, string? platform = null, string? channel = null)
    {
        var target = (platform ?? options.Platform ?? "windows").Trim().ToLowerInvariant();
        var file = target switch
        {
            "darwin" or "osx" or "mac" or "macos" => "releases.osx.json",
            "linux" => "releases.linux.json",
            _ => "releases.win.json",
        };
        return $"{BuildFeedUrl(options, channel)}/{file}";
    }

    /// <summary>
    /// Reports a successful launch once after <c>VelopackApp.Build().Run()</c> completes.
    /// </summary>
    public async Task OnAppStartedAsync(CancellationToken ct = default)
    {
        if (_started) return;
        await _client.ReportStartAsync(ct);
        _started = true;
    }

    /// <summary>
    /// Attaches an unhandled exception handler that tags crashes for Velopack-distributed apps.
    /// </summary>
    public void AttachCrashGuard()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is not Exception ex) return;
            ReportExceptionAsync(ex, "unhandled").GetAwaiter().GetResult();
        };
    }

    /// <summary>
    /// Reports a Velopack update or runtime exception without masking the caller's error path.
    /// </summary>
    public async Task ReportExceptionAsync(Exception ex, string stage = "runtime", CancellationToken ct = default)
    {
        try
        {
            var topFrame = ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim() ?? "unknown";
            await _client.ReportCrashAsync(
                new ThoonCrashReport(ex.GetType().Name, ex.Message, $"velopack:{stage}:{topFrame}"),
                ct);
        }
        catch
        {
            // Never mask the original exception.
        }
    }
}
