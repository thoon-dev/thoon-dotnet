using Thoon.Sdk;

namespace Thoon.Velopack;

/// <summary>
/// Velopack companion bridge providing Thoon feed URLs and Crash Guard lifecycle reporting.
/// Has zero Velopack package dependency so it works with any Velopack version.
/// </summary>
public sealed class ThoonVelopackBridge
{
    private readonly ThoonClient _client;
    private int _started;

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
    public static string BuildFeedUrl(ThoonOptions options, string? channel = null) =>
        ThoonClient.BuildFeedBaseUrl(options, channel);

    /// <summary>
    /// Builds the platform-specific Velopack JSON manifest URL.
    /// </summary>
    public static string BuildManifestUrl(ThoonOptions options, string? platform = null, string? channel = null)
    {
        var target = ThoonClient.NormalizePlatform(platform ?? options.Platform ?? "windows");
        var file = target switch
        {
            "darwin" => "releases.osx.json",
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
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        await _client.ReportStartAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Attaches an unhandled exception handler that tags crashes for Velopack-distributed apps.
    /// </summary>
    public void AttachCrashGuard() =>
        ThoonClient.AttachCrashGuard(_client, "velopack", includeUnobservedTasks: false);

    /// <summary>
    /// Reports a Velopack update or runtime exception without masking the caller's error path.
    /// </summary>
    public Task ReportExceptionAsync(Exception ex, string stage = "runtime", CancellationToken ct = default) =>
        ThoonClient.ReportExceptionAsync(_client, "velopack", ex, stage, ct);
}
