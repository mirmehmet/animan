using AniMan.Core.Common;
using AniMan.Core.Domain;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;
using AniMan.Infrastructure;
using AniMan.Infrastructure.Data;
using AniMan.Infrastructure.Services;
using AniMan.Tests.Integration;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using AniMan.Tests.TestDoubles;

namespace AniMan.Tests.Services;

[Collection(CatalogStateCollection.Name)]
public class DataManagementServiceTests : IDisposable
{
    private readonly SqliteContextFactory<LibraryDbContext> _libraryFactory;
    private readonly SqliteContextFactory<CatalogDbContext> _catalogFactory;
    private readonly TestStorage _storage = new();
    private readonly StoragePaths _paths;
    private readonly DataManagementService _service;
    private readonly Moq.Mock<Core.Interfaces.ISettingsService> _settings = new();

    public DataManagementServiceTests()
    {
        _libraryFactory = new SqliteContextFactory<LibraryDbContext>(opts => new LibraryDbContext(opts));
        _catalogFactory = new SqliteContextFactory<CatalogDbContext>(opts => new CatalogDbContext(opts));

        _paths = _storage.Paths;

        _service = new DataManagementService(
            _libraryFactory, _catalogFactory, _paths,
            NullLogger<DataManagementService>.Instance, _settings.Object);
    }

    [Fact]
    public async Task ResetAllData_PurgesLibraryAndCatalog_WhilePreservingUserSettingsAndDefaultStatuses()
    {
        // 1. Seed Library DB
        await using (var lib = await _libraryFactory.CreateDbContextAsync())
        {
            var item = new LibraryItem
            {
                Id = 1,
                MalId = 100,
                MediaType = MediaType.Anime,
                StatusId = TrackingStatusIds.Watching,
                Score = 9,
                Snapshot = new MediaSnapshot
                {
                    Title = "Test Anime",
                    TotalEpisodes = 12,
                    Genres = "[\"Action\"]",
                    SnapshotAt = DateTime.UtcNow
                }
            };
            lib.LibraryItems.Add(item);

            lib.EpisodeProgress.Add(new EpisodeProgress
            {
                LibraryItemId = 1,
                EpisodeNumber = 1,
                IsWatched = true
            });

            lib.Notes.Add(new Note
            {
                LibraryItemId = 1,
                Content = "Series Note",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });

            // Add custom non-default status
            lib.TrackingStatuses.Add(new TrackingStatus
            {
                Id = 99,
                Name = "Custom Status",
                Color = "#FFFFFF",
                DisplayOrder = 99,
                IsDefault = false
            });

            // Add user settings (preserved) and transient settings (purged)
            lib.Settings.AddRange(
                new AppSetting { Key = "Theme", Value = "Dark" },
                new AppSetting { Key = "Language", Value = "tr" },
                new AppSetting { Key = "StartupPage", Value = "Anime" },
                new AppSetting { Key = "FontFamily", Value = "Consolas" },
                new AppSetting { Key = "CacheRefreshDays", Value = "14" },
                new AppSetting { Key = "LibraryCardSize", Value = "3" },
                new AppSetting { Key = "LibrarySort.Anime", Value = "TitleAsc" },
                new AppSetting { Key = "LibrarySort.Manga", Value = "Recent" },
                new AppSetting { Key = "LastBackupAt", Value = "2026-10-28T12:00:00Z" },
                new AppSetting { Key = "Repair.FallbackStampedCurrent.v1", Value = "2026-11-27T00:00:00Z" },
                new AppSetting { Key = "SomeTempKey", Value = "Ephemeral" }
            );

            await lib.SaveChangesAsync();
        }

        // 2. Seed Catalog DB
        await using (var cat = await _catalogFactory.CreateDbContextAsync())
        {
            cat.Anime.Add(new CachedAnime { Id = 100, Title = "Test Anime", FetchedAt = DateTime.UtcNow });
            cat.Episodes.Add(new CachedEpisode { AnimeId = 100, EpisodeNumber = 1, Title = "Ep 1", FetchedAt = DateTime.UtcNow });
            cat.AnimeStreaming.Add(new CachedAnimeStreaming { AnimeId = 100, PlatformName = "Crunchyroll" });
            cat.Manga.Add(new CachedManga { Id = 200, Title = "Test Manga", FetchedAt = DateTime.UtcNow });
            cat.Genres.Add(new CachedGenre { Id = 1, Name = "Action", MediaType = "anime" });
            cat.MediaGenres.Add(new CachedMediaGenre { MediaId = 100, MediaType = "anime", GenreId = 1 });

            await cat.SaveChangesAsync();
        }

        // 3. Act: Reset all data
        var result = await _service.ResetAllDataAsync();
        result.IsSuccess.Should().BeTrue();

        // 4. Assert: Library data purged, settings & default statuses preserved
        await using (var lib = await _libraryFactory.CreateDbContextAsync())
        {
            (await lib.LibraryItems.CountAsync()).Should().Be(0);
            (await lib.Snapshots.CountAsync()).Should().Be(0);
            (await lib.EpisodeProgress.CountAsync()).Should().Be(0);
            (await lib.Notes.CountAsync()).Should().Be(0);

            // Custom status 99 removed, default statuses 1..7 preserved
            (await lib.TrackingStatuses.AnyAsync(s => s.Id == 99)).Should().BeFalse();
            (await lib.TrackingStatuses.CountAsync()).Should().Be(7);

            // Preserved settings remain. Each must exist: a `?.Value.Should()` chain would
            // silently skip the assertion when the reset wrongly deleted the row.
            (await SettingValueAsync(lib, "Theme")).Should().Be("Dark");
            (await SettingValueAsync(lib, "Language")).Should().Be("tr");
            (await SettingValueAsync(lib, "StartupPage")).Should().Be("Anime");
            (await SettingValueAsync(lib, "FontFamily")).Should().Be("Consolas");
            (await SettingValueAsync(lib, "CacheRefreshDays")).Should().Be("14");
            // Card size and sort order are preferences too (AM-102).
            (await SettingValueAsync(lib, "LibraryCardSize")).Should().Be("3");
            (await SettingValueAsync(lib, "LibrarySort.Anime")).Should().Be("TitleAsc");
            (await SettingValueAsync(lib, "LibrarySort.Manga")).Should().Be("Recent");

            // Ephemeral settings purged
            (await lib.Settings.FindAsync(["LastBackupAt"])).Should().BeNull();
            (await lib.Settings.FindAsync(["SomeTempKey"])).Should().BeNull();
            (await lib.Settings.FindAsync(["Repair.FallbackStampedCurrent.v1"])).Should().BeNull(
                "the repair simply runs again on the empty library");
            _settings.Verify(x => x.InvalidateCache(), Moq.Times.Once(), "cached settings are re-read after the reset");
        }

        // 5. Assert: Catalog data completely purged
        await using (var cat = await _catalogFactory.CreateDbContextAsync())
        {
            (await cat.Anime.CountAsync()).Should().Be(0);
            (await cat.Episodes.CountAsync()).Should().Be(0);
            (await cat.AnimeStreaming.CountAsync()).Should().Be(0);
            (await cat.Manga.CountAsync()).Should().Be(0);
            (await cat.Genres.CountAsync()).Should().Be(0);
            (await cat.MediaGenres.CountAsync()).Should().Be(0);
        }
    }

    [Fact]
    public async Task ResetAllData_DeletesEveryCachedCoverFile()
    {
        await File.WriteAllBytesAsync(Path.Combine(_paths.CoversPath, "100_anime.jpg"), [1, 2, 3]);
        await File.WriteAllBytesAsync(Path.Combine(_paths.CoversPath, "200_manga.jpg"), [4, 5, 6]);

        var result = await _service.ResetAllDataAsync();

        result.IsSuccess.Should().BeTrue();
        Directory.GetFiles(_paths.CoversPath).Should().BeEmpty("a full reset leaves no cached covers behind");
    }

    [Fact]
    public async Task ResetAllData_WhenCatalogStepFails_ReportsFailure()
    {
        var service = new DataManagementService(
            _libraryFactory, new ThrowingFactory<CatalogDbContext>(), _paths,
            NullLogger<DataManagementService>.Instance, _settings.Object);

        var result = await service.ResetAllDataAsync();

        // The Settings page must be able to tell the user the reset did not complete.
        result.IsSuccess.Should().BeFalse();
        result.Error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task ResetAllData_ByDefault_PreservesAutomaticRecoveryBackupsAndExternalExports()
    {
        Directory.CreateDirectory(_paths.BackupsPath);
        var updateBackup = Path.Combine(_paths.BackupsPath, "library-20261228-100000-aaaaaaaa-before-update.db");
        var replaceBackup = Path.Combine(_paths.BackupsPath, "library-20261228-110000-bbbbbbbb-before-replace.db");
        var exportedInsideBackups = Path.Combine(_paths.BackupsPath, "user-export.AniMan");
        var externalExport = _storage.File("my-backup.AniMan");
        var cover = Path.Combine(_paths.CoversPath, "100_anime.jpg");

        await File.WriteAllBytesAsync(updateBackup, [1, 2, 3]);
        await File.WriteAllBytesAsync(replaceBackup, [4, 5, 6]);
        await File.WriteAllTextAsync(exportedInsideBackups, "{}");
        await File.WriteAllTextAsync(externalExport, "{}");
        await File.WriteAllBytesAsync(cover, [7, 8, 9]);

        await using (var lib = await _libraryFactory.CreateDbContextAsync())
        {
            lib.Settings.Add(new AppSetting { Key = SettingKeys.TrashImportProtectedUntil, Value = "2027-01-27T00:00:00Z" });
            await lib.SaveChangesAsync();
        }

        (await _service.CountRecoveryBackupsAsync()).Value.Should().Be(2);

        var result = await _service.ResetAllDataAsync();

        result.IsSuccess.Should().BeTrue();
        var report = result.Value!;
        report.Should().Be(new ResetReport(
            LibraryCleared: true,
            CatalogCleared: true,
            CoversDeleted: 1,
            CoversFailed: 0,
            RecoveryBackupsRequested: false,
            RecoveryBackupsDeleted: 0,
            RecoveryBackupsFailed: 0,
            RecoveryBackupsKept: 2));
        report.HasPartialFailures.Should().BeFalse();

        File.Exists(cover).Should().BeFalse();
        File.Exists(updateBackup).Should().BeTrue("automatic recovery backups are preserved by default");
        File.Exists(replaceBackup).Should().BeTrue("automatic recovery backups are preserved by default");
        File.Exists(exportedInsideBackups).Should().BeTrue("user exports are never deleted");
        File.Exists(externalExport).Should().BeTrue("external exports are never deleted");

        await using (var lib = await _libraryFactory.CreateDbContextAsync())
            (await lib.Settings.FindAsync([SettingKeys.TrashImportProtectedUntil])).Should().BeNull();
    }

    [Fact]
    public async Task ResetAllData_WhenRecoveryBackupsSelected_DeletesOnlyAutomaticRecoveryCopiesAndKeepsExternalExports()
    {
        Directory.CreateDirectory(_paths.BackupsPath);
        var updateBackup = Path.Combine(_paths.BackupsPath, "library-20261228-100000-aaaaaaaa-before-update.db");
        var replaceBackup = Path.Combine(_paths.BackupsPath, "library-20261228-110000-bbbbbbbb-before-replace.db");
        var exportedInsideBackups = Path.Combine(_paths.BackupsPath, "user-export.AniMan");
        var externalExport = _storage.File("my-backup.AniMan");

        await File.WriteAllBytesAsync(updateBackup, [1, 2, 3]);
        await File.WriteAllBytesAsync(replaceBackup, [4, 5, 6]);
        await File.WriteAllTextAsync(exportedInsideBackups, "{}");
        await File.WriteAllTextAsync(externalExport, "{}");

        var result = await _service.ResetAllDataAsync(new ResetOptions(DeleteRecoveryBackups: true));

        result.IsSuccess.Should().BeTrue();
        var report = result.Value!;
        report.RecoveryBackupsRequested.Should().BeTrue();
        report.RecoveryBackupsDeleted.Should().Be(2);
        report.RecoveryBackupsFailed.Should().Be(0);
        report.RecoveryBackupsKept.Should().Be(0);
        report.HasPartialFailures.Should().BeFalse();

        File.Exists(updateBackup).Should().BeFalse();
        File.Exists(replaceBackup).Should().BeFalse();
        File.Exists(exportedInsideBackups).Should().BeTrue("only automatic recovery copies match deletion");
        File.Exists(externalExport).Should().BeTrue("external exports are never touched");
        (await _service.CountRecoveryBackupsAsync()).Value.Should().Be(0);
    }

    [Fact]
    public async Task ResetAllData_WhenSomeFilesAreLocked_ReportsExactPartialOutcomeMatchingDisk()
    {
        Directory.CreateDirectory(_paths.BackupsPath);
        var freeCover = Path.Combine(_paths.CoversPath, "100_anime.jpg");
        var lockedCover = Path.Combine(_paths.CoversPath, "200_anime.jpg");
        var freeBackup = Path.Combine(_paths.BackupsPath, "library-20261228-100000-aaaaaaaa-before-update.db");
        var lockedBackup = Path.Combine(_paths.BackupsPath, "library-20261228-110000-bbbbbbbb-before-replace.db");

        await File.WriteAllBytesAsync(freeCover, [1]);
        await File.WriteAllBytesAsync(lockedCover, [2]);
        await File.WriteAllBytesAsync(freeBackup, [3]);
        await File.WriteAllBytesAsync(lockedBackup, [4]);

        Result<ResetReport> result;
        await using (var coverLock = new FileStream(lockedCover, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        await using (var backupLock = new FileStream(lockedBackup, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            result = await _service.ResetAllDataAsync(new ResetOptions(DeleteRecoveryBackups: true));
        }

        result.IsSuccess.Should().BeTrue();
        var report = result.Value!;
        report.HasPartialFailures.Should().BeTrue();
        report.CoversDeleted.Should().Be(1);
        report.CoversFailed.Should().Be(1);
        report.RecoveryBackupsRequested.Should().BeTrue();
        report.RecoveryBackupsDeleted.Should().Be(1);
        report.RecoveryBackupsFailed.Should().Be(1);
        report.RecoveryBackupsKept.Should().Be(1);

        // Disk state must match the report exactly.
        Directory.GetFiles(_paths.CoversPath).Should().ContainSingle(lockedCover);
        (await _service.CountRecoveryBackupsAsync()).Value.Should().Be(1);
        File.Exists(freeCover).Should().BeFalse();
        File.Exists(freeBackup).Should().BeFalse();
        File.Exists(lockedBackup).Should().BeTrue();
    }

    private sealed class ThrowingFactory<TContext> : IDbContextFactory<TContext>
        where TContext : DbContext
    {
        public TContext CreateDbContext() =>
            throw new InvalidOperationException("Simulated database failure");
    }

    /// <summary>Reads a setting and fails the test when the row is missing.</summary>
    private static async Task<string> SettingValueAsync(LibraryDbContext db, string key)
    {
        var setting = await db.Settings.FindAsync([key]);
        setting.Should().NotBeNull($"setting '{key}' must survive the reset");
        return setting!.Value;
    }

    public void Dispose()
    {
        _libraryFactory.Dispose();
        _catalogFactory.Dispose();
        _storage.Dispose();
    }
}

