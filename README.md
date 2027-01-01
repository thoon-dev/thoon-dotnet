# Thoon SDK for .NET

Update checks, verified downloads, changelogs, and Crash Guard reports for .NET 8 desktop apps, CLIs, and games distributed with [Thoon](https://thoon.dev). Zero external runtime NuGet dependencies.

> [!WARNING]
> Experimental, before v1. The API can still change. There is no tagged version yet.

| Project | For |
| --- | --- |
| [`Thoon.Core`](Thoon.Core) | The client (`IDisposable`), manual redirect safety, streaming SHA-256 downloads, changelogs, and Crash Guard |
| [`Thoon.Velopack`](Thoon.Velopack) | Velopack feed address and Crash Guard bridge |
| [`Thoon.AutoUpdaterNet`](Thoon.AutoUpdaterNet) | AutoUpdater.NET feed address and Crash Guard bridge |
| [`Thoon.Desktop`](Thoon.Desktop) | Start and exception reports for WinUI 3, WPF, Avalonia, MAUI, Unity, and Godot |
| [`Thoon.Tests`](Thoon.Tests) | xUnit test suite |

```bash
git clone https://github.com/thoon-dev/thoon-dotnet
dotnet add reference thoon-dotnet/Thoon.Core/Thoon.Core.csproj
```

```csharp
using Thoon.Sdk;

using var client = new ThoonClient(new ThoonOptions
{
    Org = "acme",
    Project = "desktop",
    CurrentVersion = "1.2.0",
});

var update = await client.CheckUpdateAsync();
if (update is { Status: ThoonUpdateStatus.Available, Asset: { } asset })
{
    // Streams to a temp file, verifies SHA-256, and atomically moves into place.
    await client.DownloadVerifiedToFileAsync(asset, "update.zip");
}
else if (update.Status == ThoonUpdateStatus.ManualUpdateRequired)
{
    Console.WriteLine($"Upgrade to {update.ManualUpdate?.MinimumVersion}: {update.ManualUpdate?.Notes}");
}

var changelog = await client.GetChangelogAsync(limit: 10);
await client.ReportStartAsync();
```

When passing a custom `HttpClient`, disable automatic redirects (`AllowAutoRedirect = false`) on its handler so `ThoonClient` can strip auth headers across origins and refuse HTTPS-to-HTTP downgrades.

## Test

```bash
dotnet test Thoon.Sdk.sln -c Release
```

## Other languages

[TypeScript](https://github.com/thoon-dev/thoon-ts) · [Go](https://github.com/thoon-dev/thoon-go) · [Rust](https://github.com/thoon-dev/thoon-rs) · [Swift](https://github.com/thoon-dev/thoon-swift) · [Python](https://github.com/thoon-dev/thoon-python) · [Dart and Flutter](https://github.com/thoon-dev/thoon-dart) · [Java and Kotlin](https://github.com/thoon-dev/thoon-java) · [C++](https://github.com/thoon-dev/thoon-cpp)

[Thoon](https://thoon.dev) · [Docs](https://docs.thoon.dev) · [CLI and GitHub Actions](https://github.com/thoon-dev/thoon) · [Examples](https://github.com/thoon-dev/examples)

## License

[MIT](LICENSE)
