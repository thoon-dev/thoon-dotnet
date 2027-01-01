using Thoon.Sdk;

namespace Thoon.Desktop;

/// <summary>
/// Supported .NET desktop and game engine shells for crash signature grouping.
/// </summary>
public enum DesktopHostKind
{
    WinUI3,
    Wpf,
    Avalonia,
    Maui,
    Unity,
    Godot,
    Console,
}

/// <summary>
/// Startup telemetry, update check, and global exception reporting host for
/// WinUI 3, WPF, Avalonia, .NET MAUI, Unity, and Godot C# apps.
/// Zero external UI framework dependencies.
/// </summary>
public sealed class ThoonDesktopHost
{
    private readonly ThoonClient _client;
    private readonly string _tag;
    private int _started;
    private int _attached;

    public ThoonDesktopHost(ThoonClient client, DesktopHostKind hostKind = DesktopHostKind.Console)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _tag = hostKind switch
        {
            DesktopHostKind.WinUI3 => "winui3",
            DesktopHostKind.Wpf => "wpf",
            DesktopHostKind.Avalonia => "avalonia",
            DesktopHostKind.Maui => "maui",
            DesktopHostKind.Unity => "unity",
            DesktopHostKind.Godot => "godot",
            _ => "dotnet",
        };
    }

    public ThoonClient Client => _client;
    public string HostTag => _tag;

    /// <summary>
    /// Reports app startup (<c>boot-ok</c>) once per process lifetime.
    /// </summary>
    public async Task OnStartupAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        await _client.ReportStartAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks for updates using the underlying <see cref="ThoonClient"/>.
    /// </summary>
    public Task<ThoonUpdateResult> CheckForUpdatesAsync(CancellationToken ct = default) =>
        _client.CheckUpdateAsync(ct: ct);

    /// <summary>
    /// Hooks <see cref="AppDomain.UnhandledException"/> and optionally
    /// <see cref="TaskScheduler.UnobservedTaskException"/> for Crash Guard reporting.
    /// </summary>
    public void AttachGlobalExceptionHandlers(bool includeUnobservedTasks = false)
    {
        if (Interlocked.Exchange(ref _attached, 1) == 1) return;
        ThoonClient.AttachCrashGuard(_client, _tag, includeUnobservedTasks);
    }

    /// <summary>
    /// Forwards a UI-framework dispatcher exception to Crash Guard.
    /// </summary>
    public Task ReportExceptionAsync(Exception ex, string source = "ui", CancellationToken ct = default) =>
        ThoonClient.ReportExceptionAsync(_client, _tag, ex, source, ct);
}
