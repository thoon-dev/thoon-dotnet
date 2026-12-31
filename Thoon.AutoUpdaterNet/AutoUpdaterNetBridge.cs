using Thoon.Sdk;

namespace Thoon.AutoUpdaterNet;

/// <summary>
/// AutoUpdater.NET companion bridge providing Thoon <c>autoupdater.xml</c> feed URLs
/// and Crash Guard lifecycle reporting. Zero AutoUpdater.NET package dependency.
/// </summary>
public sealed class AutoUpdaterNetBridge
{
    private readonly ThoonClient _client;
    private int _started;

    public AutoUpdaterNetBridge(ThoonClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    /// <summary>
    /// Returns the <c>autoupdater.xml</c> feed URL to pass to <c>AutoUpdater.Start(feedUrl)</c>.
    /// </summary>
    public string FeedUrl(string? channel = null) =>
        BuildFeedUrl(_client.Options, channel);

    /// <summary>
    /// Builds the <c>autoupdater.xml</c> feed URL for a Thoon project and channel.
    /// </summary>
    public static string BuildFeedUrl(ThoonOptions options, string? channel = null)
    {
        var ch = string.IsNullOrWhiteSpace(channel) ? options.Channel : channel;
        if (string.IsNullOrWhiteSpace(ch)) ch = "stable";
        ch = ch.Trim();
        if (!string.IsNullOrWhiteSpace(options.FeedBaseUrl))
            return $"{options.FeedBaseUrl.TrimEnd('/')}/ch/{Uri.EscapeDataString(ch)}/autoupdater.xml";
        return $"{options.BaseUrl.TrimEnd('/')}/u/{Uri.EscapeDataString(options.Org)}/{Uri.EscapeDataString(options.Project)}/ch/{Uri.EscapeDataString(ch)}/autoupdater.xml";
    }

    /// <summary>
    /// Reports a successful launch (<c>boot-ok</c>) once per process lifetime.
    /// </summary>
    public async Task OnAppStartedAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        await _client.ReportStartAsync(ct);
    }

    /// <summary>
    /// Attaches an unhandled exception handler that tags crashes for AutoUpdater.NET apps.
    /// </summary>
    public void AttachCrashGuard()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is not Exception ex) return;
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
            ReportExceptionAsync(ex, "unhandled", cts.Token).GetAwaiter().GetResult();
        };
    }

    /// <summary>
    /// Reports an AutoUpdater.NET update or runtime exception without masking the caller's error path.
    /// </summary>
    public async Task ReportExceptionAsync(Exception ex, string stage = "runtime", CancellationToken ct = default)
    {
        try
        {
            var topFrame = ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim() ?? "unknown";
            await _client.ReportCrashAsync(
                new ThoonCrashReport(ex.GetType().Name, ex.Message, $"autoupdater-net:{stage}:{topFrame}"),
                ct);
        }
        catch
        {
            // Never mask the original exception.
        }
    }
}
