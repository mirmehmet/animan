# Architecture

AniMan is a Windows x64 WPF application with an MVVM presentation layer, a .NET core library and a SQLite-backed infrastructure layer. [`AniMan.slnx`](../AniMan.slnx) contains three production projects and two test projects.

| Project | Responsibility |
| --- | --- |
| [`AniMan`](../src/AniMan/AniMan.csproj) | WPF views, ViewModels, navigation, dialogs, themes, localization and dependency injection at startup. |
| [`AniMan.Core`](../src/AniMan.Core/AniMan.Core.csproj) | Domain models, service interfaces and rules for tracking, ratings, trash, statistics and import decisions. |
| [`AniMan.Infrastructure`](../src/AniMan.Infrastructure/AniMan.Infrastructure.csproj) | EF Core contexts, migrations, SQLite backup and import, cover storage, and Tenrai and AniList clients. Implements the Core service interfaces. |

```mermaid
flowchart LR
    App["AniMan · WPF and ViewModels"] --> Core["AniMan.Core · interfaces and rules"]
    App --> Infra["AniMan.Infrastructure · service implementations"]
    Infra --> Core
    Infra --> Library[(library.db)]
    Infra --> Catalog[(catalog.db)]
    Infra --> API["Tenrai and AniList"]
```

## Startup and application lifetime

[`App.xaml.cs`](../src/AniMan/App.xaml.cs) builds the service provider and invokes [`DatabaseLifecycle`](../src/AniMan.Infrastructure/Data/DatabaseLifecycle.cs). The catalog migrates first, followed by the library and its pre-update backup check. The app then applies the saved theme, font and language, purges expired trash and opens the main window. Snapshot enrichment runs in the background. Shutdown requests background cancellation, disposes the service provider and clears SQLite connection pools.

Page and ViewModel instances for Dashboard, Library, Discover, Stats and Settings are shared for the app lifetime. Detail is created per navigation. ViewModels call injected Core interfaces and use localized error messages for failed operations. English and Turkish strings are in [`Strings.resx`](../src/AniMan/Resources/Strings.resx) and [`Strings.tr.resx`](../src/AniMan/Resources/Strings.tr.resx). The selected language takes effect after restart.

## Storage and network

[`AddInfrastructure`](../src/AniMan.Infrastructure/ServiceCollectionExtensions.cs) wires up independent `IDbContextFactory` instances for `LibraryDbContext` and `CatalogDbContext`. SQLite connections enforce foreign keys and use WAL mode. The library owns tracking data, settings and saved metadata snapshots. The catalog owns fetched metadata, episode lists and streaming availability. [`StoragePaths`](../src/AniMan.Infrastructure/StoragePaths.cs) defines the profile layout.

`TrackingService` reads and writes library data. `SnapshotService` and the background backfill update saved metadata. `CatalogService` serves cached metadata and calls an `IMediaSourceClient` for refreshes. [`FallbackMediaClient`](../src/AniMan.Infrastructure/MediaSource/FallbackMediaClient.cs) tries Tenrai on each request and uses AniList if the request fails. Streaming availability also tries AniList when Tenrai returns no platforms. Saved snapshots and cached episodes let existing titles open offline when that data is present. Fresh search and uncached metadata need a working provider.

`MergeImportWorkflow` and `ReplaceImportWorkflow` coordinate review and confirmation in Core. [`ExportService`](../src/AniMan.Infrastructure/Services/ExportService.cs) validates the portable file and writes library changes in a SQLite transaction. Cover downloads follow the database commit so a cover failure can be reported independently of the saved entries.

See [Data compatibility](data-compatibility.md) for the persistence rules and [Development](development.md) for the test layout.
