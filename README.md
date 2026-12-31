# Thoon SDK for .NET

Update checks, verified downloads and Crash Guard reports for .NET 8 apps that are published with [Thoon](https://thoon-docs.thoon.workers.dev). No NuGet dependencies.

> [!WARNING]
> Experimental, before v1. The API can still change. The packages are not on NuGet yet, so reference the projects from a clone of this repository.

| Project | For |
| --- | --- |
| [`Thoon.Core`](Thoon.Core) | The client, SHA-256 checks and Crash Guard |
| [`Thoon.Velopack`](Thoon.Velopack) | Velopack feed address and Crash Guard |
| [`Thoon.AutoUpdaterNet`](Thoon.AutoUpdaterNet) | AutoUpdater.NET feed address and Crash Guard |
| [`Thoon.Desktop`](Thoon.Desktop) | Start and exception reports for WinUI 3, WPF, Avalonia, MAUI, Unity and Godot |

```bash
git clone https://github.com/thoon-dev/thoon-dotnet
dotnet add reference thoon-dotnet/Thoon.Core/Thoon.Core.csproj
```

```csharp
using Thoon.Sdk;

var client = new ThoonClient(new ThoonOptions
{
    Org = "acme",
    Project = "desktop",
    CurrentVersion = "1.2.0",
    BaseUrl = "https://thoon-api.thoon.workers.dev",
});

var update = await client.CheckUpdateAsync();
if (update is { Status: "available", Asset: { } asset })
{
    // Throws if the SHA-256 differs
    byte[] file = await client.DownloadVerifiedAsync(asset);
}
await client.ReportStartAsync();
```

`BaseUrl` defaults to `https://api.thoon.dev`, which is not live yet. Until it is, set it to `https://thoon-api.thoon.workers.dev`.

## Build

```bash
dotnet build Thoon.Sdk.sln
```

## Other languages

[TypeScript](https://github.com/thoon-dev/thoon-ts) · [Go](https://github.com/thoon-dev/thoon-go) · [Rust](https://github.com/thoon-dev/thoon-rs) · [Swift](https://github.com/thoon-dev/thoon-swift) · [Python](https://github.com/thoon-dev/thoon-python) · [Dart and Flutter](https://github.com/thoon-dev/thoon-dart) · [Java and Kotlin](https://github.com/thoon-dev/thoon-java) · [C++](https://github.com/thoon-dev/thoon-cpp)

[Docs](https://thoon-docs.thoon.workers.dev) · [CLI and GitHub Actions](https://github.com/thoon-dev/thoon) · [Examples](https://github.com/thoon-dev/examples)

## License

[MIT](LICENSE)
