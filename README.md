# AniMan

[![CI](https://github.com/mirmehmet/animan/actions/workflows/ci.yml/badge.svg)](https://github.com/mirmehmet/animan/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-violet.svg)](LICENSE)

A modern WPF desktop app for tracking anime and manga, powered by the [Tenrai](https://tenrai.org/) (MyAnimeList) API with [AniList](https://anilist.co/) as an automatic fallback.

---

## Screenshots

| Dashboard | Library |
| :---: | :---: |
| ![Dashboard](images/1.png) | ![Anime Library](images/2.png) |
| **Media Details & Streaming Links** | **Add & Search** |
| ![Detail Page](images/3.png) | ![Add & Search](images/4.png) |

---

## Features

- Search the MyAnimeList catalogue and add anime & manga to your library, with a separate search per tab and paged popular lists
- Keeps working when the primary API is down — requests fall back to AniList and return on their own; offline, your library and episode lists open straight from local data
- Personal library with status tracking (Watching, Completed, On-hold, Dropped, Plan to watch), favorites and your own ratings
- Library filters: format, year range, genres and themes (match *all* or *any*), demographic, release status, source, age rating and your rating — plus a sort that works on every tab
- Adjustable cover size, from a compact cover-only grid to detailed cards, in a grid that spans the full width
- Episode and chapter progress tracking, with 100-episode ranges for long series and a confirmation before "mark up to here" clears later progress
- Ongoing series without a known total can be tracked too — aired episodes for anime, a "read up to chapter" box for manga
- Detail pages with English titles, themes, demographic, episode length, source, age rating and manga authors
- Streaming platform availability with direct links to providers (Crunchyroll, Netflix, Disney+, Prime Video, etc.)
- Cover art downloaded and cached locally
- Stats dashboard for anime and manga: watch time, activity calendar, score distribution, top genres, your taste vs MAL and release years — click a status, genre or year to open your library filtered
- Export and import your library as a portable `.AniMan` backup using Merge or Replace. AniMan reads v1 and v2 backups.
- AniMan creates verified recovery copies before upgrading an existing library database and before replacing a library that contains titles or custom statuses. Settings shows when you last exported a portable backup.
- Clear, localized error messages with a Retry button when something cannot load or save
- Light / Dark / System theme with violet accent
- Turkish and English localization

---

## Built With

- **WPF + WPF UI 4** — UI framework and Fluent controls
- **CommunityToolkit.Mvvm** — MVVM source generators
- **Tenrai + AniList** — MyAnimeList metadata over REST, with AniList's GraphQL API standing in when the primary cannot answer
- **EF Core 10 + SQLite** — `catalog.db` stores API metadata and `library.db` stores your library and settings
- **Polly** — Retry and resilience for API calls
- **Serilog** — Structured daily rolling logs
- **xUnit** — Unit and integration tests

---

## Data

AniMan stores its local profile under `%APPDATA%\AniMan\`. You choose where to save exported `.AniMan` files.

```
AniMan/
├── catalog.db    — rebuildable API metadata cache
├── library.db    — your library, progress, notes, ratings and settings
├── covers/       — downloaded cover images
├── backups/      — verified SQLite copies (3 recent copies retained per operation)
└── logs/         — daily log files
```

[Backups and recovery](docs/backup-and-recovery.md) covers what each backup contains, how to restore it, and what to do if an update fails. Portable backups are readable, unencrypted JSON and may contain private notes.

---

## Download

On 64-bit Windows, download `AniMan-vX.Y.Z.exe` and its `.sha256` file from [GitHub Releases](https://github.com/mirmehmet/animan/releases). The self-contained executable runs directly and includes the .NET runtime. To update, close AniMan and run the new executable. It opens the same Windows profile data.

Compare the executable's SHA-256 with the value in the `.sha256` file from the same release before running it. Windows may show a SmartScreen warning because the executable is unsigned.

```powershell
Get-FileHash .\AniMan-vX.Y.Z.exe -Algorithm SHA256
```

---

## Build & Run

Build on 64-bit Windows with the [.NET SDK](https://dotnet.microsoft.com/download) version pinned in [`global.json`](global.json).

```powershell
git clone https://github.com/mirmehmet/animan.git
cd animan
dotnet restore AniMan.slnx --locked-mode
dotnet build AniMan.slnx -c Release --no-restore
```

The [development guide](docs/development.md) includes isolated app runs, tests and the publish command for `publish/AniMan.exe`.

## Documentation

- [Architecture](docs/architecture.md)
- [Data compatibility](docs/data-compatibility.md)
- [Backups and recovery](docs/backup-and-recovery.md)
- [Development](docs/development.md)

---

*Made with curiosity by [Mir](https://github.com/mirmehmet)*
