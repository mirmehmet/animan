# Development

Use 64-bit Windows, PowerShell 7.2+ and the .NET SDK pinned in [`global.json`](../global.json). Run the commands from the repository root. The checked-in `packages.lock.json` files pin direct and transitive dependencies.

## Build and run

```powershell
dotnet --version
dotnet restore AniMan.slnx --locked-mode
dotnet build AniMan.slnx -c Release --no-restore
```

For interactive development, create an isolated profile and populate it with a small synthetic library. Include anime, manga, progress, notes, a rating and a title in trash.

```powershell
$testProfile = Join-Path ([System.IO.Path]::GetTempPath()) ("AniMan-profile-" + [guid]::NewGuid())
dotnet run --project src/AniMan/AniMan.csproj -c Release --no-build -- --profile-dir $testProfile
```

`--profile-dir` takes a fully qualified directory path and is retained when AniMan restarts. Without it, Debug and Release use `%APPDATA%\AniMan\` for the current Windows account regardless of the working directory. Use a fresh test directory or a separate Windows account for migration, Replace, Empty Trash, Delete All Data and executable startup tests.

## Tests and data checks

- [`AniMan.Tests`](../src/AniMan.Tests/AniMan.Tests.csproj) covers Core rules, service behavior, API fallback, SQLite migrations, backup compatibility and recovery. Disk-based tests create unique temporary profiles with [`TestStorage`](../src/AniMan.Tests/TestDoubles/TestStorage.cs). Old database and backup fixtures are versioned in [`Fixtures`](../src/AniMan.Tests/Fixtures/).
- [`AniMan.ViewModelTests`](../src/AniMan.ViewModelTests/AniMan.ViewModelTests.csproj) uses injected test doubles and a WPF STA dispatcher. It runs without starting the app or opening a real profile.
- [`Check-TestResults.ps1`](../.github/scripts/Check-TestResults.ps1) requires reports from both projects and passing cases for old migrations, portable backups, large libraries, recovery, failed writes and cancellation. Use a fresh report directory for each run.

```powershell
$results = Join-Path ([System.IO.Path]::GetTempPath()) ("AniMan-test-results-" + [guid]::NewGuid())
dotnet test AniMan.slnx -c Release --no-build --report-xunit-trx --results-directory $results
./.github/scripts/Check-TestResults.ps1 -ResultsDirectory $results
```

If the .NET test launcher cannot connect to its named pipe, run the built xUnit test executables directly. Use their exit codes and pass the new TRX reports to the same checker.

```powershell
$results = Join-Path ([System.IO.Path]::GetTempPath()) ("AniMan-test-results-" + [guid]::NewGuid())
New-Item -ItemType Directory -Path $results | Out-Null
dotnet src/AniMan.Tests/bin/Release/net10.0/AniMan.Tests.dll -result-trx (Join-Path $results 'Core.trx')
if ($LASTEXITCODE -ne 0) { throw 'AniMan.Tests failed.' }
& ./src/AniMan.ViewModelTests/bin/Release/net10.0-windows/win-x64/AniMan.ViewModelTests.exe -result-trx (Join-Path $results 'ViewModels.trx')
if ($LASTEXITCODE -ne 0) { throw 'AniMan.ViewModelTests failed.' }
./.github/scripts/Check-TestResults.ps1 -ResultsDirectory $results
```

For repeatable performance measurements, follow the [performance harness guide](../tools/Performance/README.md). Its `Performance` configuration uses a generated profile and fixed HTTP responses. For localized UI changes, update both resource files and check the affected control in English and Turkish after restarting the isolated app.

## Publish locally

```powershell
dotnet publish src/AniMan/AniMan.csproj -c Release -p:RestoreLockedMode=true -o publish
```

The project configures `win-x64`, single-file publishing and a self-contained runtime. Run `& ./publish/AniMan.exe --profile-dir $testProfile` with the isolated profile above for a startup check. [CI](../.github/workflows/ci.yml) and the [release workflow](../.github/workflows/release.yml) run locked restore, Release build, tests, the data checks and a NuGet advisory check. Releases use a `v*.*.*` tag on a commit reachable from `main` and ship the executable with a SHA-256 checksum. See [Release notes](release-notes/README.md) for the format used by the workflow.

See [Architecture](architecture.md) for project boundaries, [Data compatibility](data-compatibility.md) for migration checks and [Backups and recovery](backup-and-recovery.md) for manual recovery validation.
