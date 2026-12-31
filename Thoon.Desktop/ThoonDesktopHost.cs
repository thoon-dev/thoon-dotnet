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
    /// Safe to call from OnLaunched (WinUI 3), OnStartup (WPF), AppBuilder (Avalonia), or Awake (Unity).
    /// </summary>
    public async Task OnStartupAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        await _client.ReportStartAsync(ct);
    }

    /// <summary>
    /// Checks for updates using the underlying <see cref="ThoonClient"/>.
    /// </summary>
    public Task<ThoonUpdateResult> CheckForUpdatesAsync(CancellationToken ct = default) =>
        _client.CheckUpdateAsync(ct);

    /// <summary>
    /// Hooks both <see cref="AppDomain.UnhandledException"/> and
    /// <see cref="TaskScheduler.UnobservedTaskException"/> for Crash Guard reporting.
    /// </summary>
    public void AttachGlobalExceptionHandlers(bool includeUnobservedTasks = false)
    {
        if (Interlocked.Exchange(ref _attached, 1) == 1) return;

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                ReportExceptionSync(ex, "unhandled");
        };

        if (includeUnobservedTasks)
        {
            TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                ReportExceptionSync(args.Exception, "unobserved_task");
            };
        }
    }

    /// <summary>
    /// Forwards a UI-framework dispatcher exception (for example WPF <c>DispatcherUnhandledException</c>
    /// or WinUI 3 <c>Application.UnhandledException</c>) to Crash Guard.
    /// </summary>
    public async Task ReportExceptionAsync(Exception ex, string source = "ui", CancellationToken ct = default)
    {
        try
        {
            var topFrame = ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim() ?? "unknown";
            await _client.ReportCrashAsync(
                new ThoonCrashReport(ex.GetType().Name, ex.Message, $"{_tag}:{source}:{topFrame}"),
                ct);
        }
        catch
        {
            // Never mask the original exception.
        }
    }

    private void ReportExceptionSync(Exception ex, string source)
    {
        ReportExceptionAsync(ex, source).GetAwaiter().GetResult();
    }
}
