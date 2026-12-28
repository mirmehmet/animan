using AniMan.Core.Common;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;
using AniMan.Infrastructure;
using AniMan.Infrastructure.Data;
using AniMan.Infrastructure.Services;
using AniMan.Tests.Integration;
using AniMan.Tests.TestDoubles;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AniMan.Tests.Services;

public class ReplaceImportWorkflowTests : IDisposable
{
    private readonly TestStorage _storage = new();
    private readonly SqliteContextFactory<LibraryDbContext> _factory = new(o => new LibraryDbContext(o));
    private readonly StoragePaths _paths;
    private readonly string _backupFile;

    public ReplaceImportWorkflowTests()
    {
        _paths = _storage.Paths;
        _backupFile = _storage.File("backup.AniMan");
    }

    private (ExportService Export, TrackingService Tracking) CreateServices()
    {
        var coverStore = new CoverStore(
            new StubHttpHandler().Factory(),
            _paths, NullLogger<CoverStore>.Instance);
        return (
            new ExportService(_factory, coverStore, _paths, NullLogger<ExportService>.Instance),
            new TrackingService(_factory, NullLogger<TrackingService>.Instance, coverStore));
    }

    private string SeedRichLibrary()
    {
        using var db = _factory.CreateDbContext();
        var customStatus = new TrackingStatus
        {
            Name = "Rewatching",
            IsDefault = false,
            DisplayOrder = 99,
            Color = "#FF8800"
        };
        db.TrackingStatuses.Add(customStatus);

        db.LibraryItems.AddRange(
            new LibraryItem
            {
                MalId = 100,
                MediaType = MediaType.Anime,
                Status = customStatus,
                Score = 9,
                UserRating = 8.5m,
                IsFavorite = true,
                AddedAt = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc),
                UpdatedAt = new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc),
                Snapshot = new MediaSnapshot
                {
                    Title = "Local Anime",
                    Genres = """["Action"]""",
                    SnapshotAt = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc)
                },
                EpisodeProgress =
                {
                    new EpisodeProgress { EpisodeNumber = 1, IsWatched = true, WatchedAt = new DateTime(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc) }
                },
                Notes =
                {
                    new Note { Content = "Keep my series note", CreatedAt = new DateTime(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc), UpdatedAt = new DateTime(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc) },
                    new Note { EpisodeNumber = 1, Content = "Episode 1 note", CreatedAt = new DateTime(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc), UpdatedAt = new DateTime(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc) }
                },
                StreamingOverrides =
                {
                    new UserStreamingOverride { PlatformName = "Netflix", Url = "https://www.netflix.com/title/1", AddedAt = new DateTime(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc) }
                }
            },
            new LibraryItem
            {
                MalId = 200,
                MediaType = MediaType.Manga,
                StatusId = 2,
                AddedAt = new DateTime(2026, 1, 5, 10, 0, 0, DateTimeKind.Utc),
                UpdatedAt = new DateTime(2026, 1, 5, 10, 0, 0, DateTimeKind.Utc),
                Snapshot = new MediaSnapshot
                {
                    Title = "Local Manga",
                    Genres = """["Drama"]""",
                    SnapshotAt = new DateTime(2026, 1, 5, 10, 0, 0, DateTimeKind.Utc)
                },
                ChapterProgress =
                {
                    new ChapterProgress { ChapterNumber = 1, IsRead = true, ReadAt = new DateTime(2026, 1, 6, 12, 0, 0, DateTimeKind.Utc) }
                }
            },
            new LibraryItem
            {
                MalId = 300,
                MediaType = MediaType.Anime,
                StatusId = 1,
                AddedAt = new DateTime(2026, 1, 10, 10, 0, 0, DateTimeKind.Utc),
                UpdatedAt = new DateTime(2026, 1, 10, 10, 0, 0, DateTimeKind.Utc),
                DeletedAt = new DateTime(2026, 2, 10, 10, 0, 0, DateTimeKind.Utc),
                Snapshot = new MediaSnapshot
                {
                    Title = "Trashed Local Anime",
                    Genres = "[]",
                    SnapshotAt = new DateTime(2026, 1, 10, 10, 0, 0, DateTimeKind.Utc)
                }
            });
        db.SaveChanges();

        var coverPath = Path.Combine(_paths.CoversPath, "100_anime.jpg");
        File.WriteAllBytes(coverPath, [0xFF, 0xD8, 0xFF, 0xE0]);
        return coverPath;
    }

    private LibraryDataSnapshot CaptureSnapshot()
    {
        using var db = _factory.CreateDbContext();
        db.Database.OpenConnection();
        return LibraryDataSnapshot.Capture((SqliteConnection)db.Database.GetDbConnection());
    }

    private void AssertSnapshotPreserved(LibraryDataSnapshot before)
    {
        using var db = _factory.CreateDbContext();
        db.Database.OpenConnection();
        before.AssertPreserved((SqliteConnection)db.Database.GetDbConnection());
    }

    [Fact]
    public async Task MixedBackup_WhenUserDeclinesMerge_CancelsAndPreservesAllLocalDataAndCovers()
    {
        var coverPath = SeedRichLibrary();
        var before = CaptureSnapshot();
        await File.WriteAllTextAsync(_backupFile, """
            {
              "schemaVersion": 2,
              "exportedAt": "2026-10-28T12:00:00Z",
              "items": [
                { "malId": 500, "mediaType": "Anime", "statusName": "Watching", "snapshot": { "title": "Valid New", "genres": "[]" } },
                { "malId": 501, "mediaType": "InvalidType" },
                { "malId": 502, "mediaType": "Anime", "episodes": [{ "episodeNumber": 0 }] }
              ]
            }
            """);

        var (export, tracking) = CreateServices();
        var prompts = new RecordingPrompts(acceptMixedMerge: false, confirmReplace: true);
        var importCalls = 0;

        var result = await ReplaceImportWorkflow.ExecuteAsync(
            _backupFile, export, tracking, prompts,
            (review, mode, ct) =>
            {
                importCalls++;
                return export.ImportAsync(review, mode, ct: ct);
            });

        result.Outcome.Should().Be(ReplaceImportOutcome.Cancelled);
        prompts.MixedMergeCalls.Should().HaveCount(1);
        prompts.MixedMergeCalls[0].ValidCount.Should().Be(1);
        prompts.MixedMergeCalls[0].Errors.Should().Equal(
            new BackupRowError(2, "$.mediaType"),
            new BackupRowError(3, "$.episodes"));
        prompts.ReplaceConfirmCalls.Should().BeEmpty("mixed backup must never ask to replace");
        importCalls.Should().Be(0, "Merge must never run automatically without explicit user choice");
        AssertSnapshotPreserved(before);
        File.ReadAllBytes(coverPath).Should().Equal(0xFF, 0xD8, 0xFF, 0xE0);
        Directory.Exists(_paths.BackupsPath).Should().BeFalse();
    }

    [Fact]
    public async Task MixedBackup_WhenUserExplicitlyChoosesMerge_MergesOnlyValidatedItemsWithoutDeletingLocalData()
    {
        var coverPath = SeedRichLibrary();
        await File.WriteAllTextAsync(_backupFile, """
            {
              "schemaVersion": 2,
              "exportedAt": "2026-10-28T12:00:00Z",
              "items": [
                { "malId": 500, "mediaType": "Manga", "statusName": "Reading", "snapshot": { "title": "Valid From Mixed", "genres": "[]" } },
                { "malId": 501, "mediaType": "Unknown" }
              ]
            }
            """);

        var (export, tracking) = CreateServices();
        var appliedModes = new List<ImportMode>();
        var prompts = new RecordingPrompts(
            acceptMixedMerge: true,
            confirmReplace: false,
            onMixedPrompt: () => File.WriteAllText(_backupFile, "{}"));

        var result = await ReplaceImportWorkflow.ExecuteAsync(
            _backupFile, export, tracking, prompts,
            (review, mode, ct) =>
            {
                appliedModes.Add(mode);
                return export.ImportAsync(review, mode, ct: ct);
            });

        result.Outcome.Should().Be(ReplaceImportOutcome.Completed);
        result.AppliedMode.Should().Be(ImportMode.Merge);
        result.Summary.Should().Be(new ImportSummary(Imported: 1, Skipped: 1, CoversFailed: 0));
        appliedModes.Should().Equal(ImportMode.Merge);
        prompts.ReplaceConfirmCalls.Should().BeEmpty();
        Directory.Exists(_paths.BackupsPath).Should().BeFalse("Merge does not create pre-replace recovery copies");

        using var db = _factory.CreateDbContext();
        db.LibraryItems.Select(i => i.MalId).Should().BeEquivalentTo([100, 200, 300, 500]);
        var localAnime = db.LibraryItems
            .Include(i => i.Notes)
            .Include(i => i.EpisodeProgress)
            .Single(i => i.MalId == 100);
        localAnime.Notes.Should().HaveCount(2);
        localAnime.EpisodeProgress.Should().ContainSingle(e => e.EpisodeNumber == 1 && e.IsWatched);
        File.ReadAllBytes(coverPath).Should().Equal(0xFF, 0xD8, 0xFF, 0xE0);
    }

    [Fact]
    public async Task AllInvalidBackup_StopsWithoutOfferingMergeAndPreservesLibrary()
    {
        var coverPath = SeedRichLibrary();
        var before = CaptureSnapshot();
        await File.WriteAllTextAsync(_backupFile, """
            {
              "schemaVersion": 2,
              "exportedAt": "2026-10-28T12:00:00Z",
              "items": [
                { "malId": 0, "mediaType": "Anime" },
                { "malId": 501, "mediaType": "Invalid" }
              ]
            }
            """);

        var (export, tracking) = CreateServices();
        var prompts = new RecordingPrompts(acceptMixedMerge: true, confirmReplace: true);
        var importCalls = 0;

        var result = await ReplaceImportWorkflow.ExecuteAsync(
            _backupFile, export, tracking, prompts,
            (review, mode, ct) =>
            {
                importCalls++;
                return export.ImportAsync(review, mode, ct: ct);
            });

        result.Outcome.Should().Be(ReplaceImportOutcome.Failed);
        result.ErrorKind.Should().Be(ErrorKind.BackupInvalid);
        result.InvalidReview.Should().NotBeNull();
        result.InvalidReview!.ValidCount.Should().Be(0);
        result.InvalidReview.Errors.Should().HaveCount(2);
        prompts.MixedMergeCalls.Should().BeEmpty("cannot suggest Merge when there are no valid entries");
        prompts.ReplaceConfirmCalls.Should().BeEmpty();
        importCalls.Should().Be(0);
        AssertSnapshotPreserved(before);
        File.ReadAllBytes(coverPath).Should().Equal(0xFF, 0xD8, 0xFF, 0xE0);
    }

    [Fact]
    public async Task EmptyBackup_StopsWithEmptyOverwriteAndPreservesLibrary()
    {
        var coverPath = SeedRichLibrary();
        var before = CaptureSnapshot();
        await File.WriteAllTextAsync(_backupFile, """
            { "schemaVersion": 2, "exportedAt": "2026-10-28T12:00:00Z", "items": [] }
            """);

        var (export, tracking) = CreateServices();
        var prompts = new RecordingPrompts(acceptMixedMerge: true, confirmReplace: true);
        var importCalls = 0;

        var result = await ReplaceImportWorkflow.ExecuteAsync(
            _backupFile, export, tracking, prompts,
            (review, mode, ct) =>
            {
                importCalls++;
                return export.ImportAsync(review, mode, ct: ct);
            });

        result.Outcome.Should().Be(ReplaceImportOutcome.Failed);
        result.ErrorKind.Should().Be(ErrorKind.BackupEmptyOverwrite);
        prompts.MixedMergeCalls.Should().BeEmpty();
        prompts.ReplaceConfirmCalls.Should().BeEmpty();
        importCalls.Should().Be(0);
        AssertSnapshotPreserved(before);
        File.ReadAllBytes(coverPath).Should().Equal(0xFF, 0xD8, 0xFF, 0xE0);
    }

    [Theory]
    [InlineData("{ broken json", ErrorKind.BackupInvalid)]
    [InlineData("""{"schemaVersion":99,"exportedAt":"2026-10-28T12:00:00Z","items":[]}""", ErrorKind.BackupTooNew)]
    public async Task UnreadableOrTooNewBackup_StopsBeforeCountingOrConfirming(string json, ErrorKind expectedKind)
    {
        SeedRichLibrary();
        var before = CaptureSnapshot();
        await File.WriteAllTextAsync(_backupFile, json);

        var (export, _) = CreateServices();
        var tracking = new Mock<ITrackingService>(MockBehavior.Strict);
        var prompts = new RecordingPrompts(acceptMixedMerge: true, confirmReplace: true);
        var importCalls = 0;

        var result = await ReplaceImportWorkflow.ExecuteAsync(
            _backupFile, export, tracking.Object, prompts,
            (review, mode, ct) =>
            {
                importCalls++;
                return export.ImportAsync(review, mode, ct: ct);
            });

        result.Outcome.Should().Be(ReplaceImportOutcome.Failed);
        result.ErrorKind.Should().Be(expectedKind);
        prompts.MixedMergeCalls.Should().BeEmpty();
        prompts.ReplaceConfirmCalls.Should().BeEmpty();
        importCalls.Should().Be(0);
        AssertSnapshotPreserved(before);
    }

    [Fact]
    public async Task LocalCountFailure_NeverAssumesZero_StopsWithoutConfirmingOrImporting()
    {
        var coverPath = SeedRichLibrary();
        var before = CaptureSnapshot();
        await File.WriteAllTextAsync(_backupFile, """
            {
              "schemaVersion": 2,
              "exportedAt": "2026-10-28T12:00:00Z",
              "items": [
                { "malId": 500, "mediaType": "Anime", "statusName": "Watching", "snapshot": { "title": "Valid", "genres": "[]" } }
              ]
            }
            """);

        var (export, _) = CreateServices();
        var failingTracking = new Mock<ITrackingService>();
        failingTracking
            .Setup(t => t.CountAllItemsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<int>.Failure("Database locked", ErrorKind.LocalData));
        var prompts = new RecordingPrompts(acceptMixedMerge: true, confirmReplace: true);
        var importCalls = 0;

        var result = await ReplaceImportWorkflow.ExecuteAsync(
            _backupFile, export, failingTracking.Object, prompts,
            (review, mode, ct) =>
            {
                importCalls++;
                return export.ImportAsync(review, mode, ct: ct);
            });

        result.Outcome.Should().Be(ReplaceImportOutcome.Failed);
        result.ErrorKind.Should().Be(ErrorKind.LocalData);
        prompts.ReplaceConfirmCalls.Should().BeEmpty("a failed local item count must never fall back to 0");
        importCalls.Should().Be(0);
        AssertSnapshotPreserved(before);
        File.ReadAllBytes(coverPath).Should().Equal(0xFF, 0xD8, 0xFF, 0xE0);
    }

    [Fact]
    public async Task ValidBackup_ShowsDeleteAndAddCounts_WhenCancelledPreservesEverything()
    {
        var coverPath = SeedRichLibrary();
        var before = CaptureSnapshot();
        await File.WriteAllTextAsync(_backupFile, """
            {
              "schemaVersion": 2,
              "exportedAt": "2026-10-28T12:00:00Z",
              "items": [
                { "malId": 500, "mediaType": "Anime", "statusName": "Watching", "snapshot": { "title": "One", "genres": "[]" } },
                { "malId": 500, "mediaType": "Anime", "statusName": "Watching", "snapshot": { "title": "Duplicate", "genres": "[]" } },
                { "malId": 501, "mediaType": "Manga", "statusName": "Reading", "snapshot": { "title": "Two", "genres": "[]" } }
              ]
            }
            """);

        var (export, tracking) = CreateServices();
        var prompts = new RecordingPrompts(acceptMixedMerge: false, confirmReplace: false);
        var importCalls = 0;

        var result = await ReplaceImportWorkflow.ExecuteAsync(
            _backupFile, export, tracking, prompts,
            (review, mode, ct) =>
            {
                importCalls++;
                return export.ImportAsync(review, mode, ct: ct);
            });

        result.Outcome.Should().Be(ReplaceImportOutcome.Cancelled);
        prompts.ReplaceConfirmCalls.Should().ContainSingle();
        prompts.ReplaceConfirmCalls[0].LocalCount.Should().Be(3, "active items plus trashed items");
        prompts.ReplaceConfirmCalls[0].Review.ValidCount.Should().Be(2);
        prompts.ReplaceConfirmCalls[0].Review.DuplicateCount.Should().Be(1);
        importCalls.Should().Be(0);
        AssertSnapshotPreserved(before);
        File.ReadAllBytes(coverPath).Should().Equal(0xFF, 0xD8, 0xFF, 0xE0);
        Directory.Exists(_paths.BackupsPath).Should().BeFalse();
    }

    [Fact]
    public async Task ValidBackup_WhenConfirmed_ReplacesUsingValidatedReviewEvenIfFileChangesAndCreatesRecoveryCopy()
    {
        SeedRichLibrary();
        await File.WriteAllTextAsync(_backupFile, """
            {
              "schemaVersion": 2,
              "exportedAt": "2026-10-28T12:00:00Z",
              "items": [
                { "malId": 777, "mediaType": "Anime", "statusName": "Completed", "snapshot": { "title": "Validated Replacement", "genres": "[]" } }
              ]
            }
            """);

        var (export, tracking) = CreateServices();
        var prompts = new RecordingPrompts(
            acceptMixedMerge: false,
            confirmReplace: true,
            onReplacePrompt: () => File.WriteAllText(_backupFile, "corrupted after preview"));

        var result = await ReplaceImportWorkflow.ExecuteAsync(
            _backupFile, export, tracking, prompts,
            (review, mode, ct) => export.ImportAsync(review, mode, ct: ct));

        result.Outcome.Should().Be(ReplaceImportOutcome.Completed);
        result.AppliedMode.Should().Be(ImportMode.Overwrite);
        result.Summary.Should().Be(new ImportSummary(Imported: 1, Skipped: 0, CoversFailed: 0));
        prompts.ReplaceConfirmCalls.Should().ContainSingle()
            .Which.Should().Match<(int LocalCount, BackupReview Review)>(c => c.LocalCount == 3 && c.Review.ValidCount == 1);

        using var db = _factory.CreateDbContext();
        var item = db.LibraryItems.Include(i => i.Snapshot).Single();
        item.MalId.Should().Be(777);
        item.Snapshot!.Title.Should().Be("Validated Replacement");

        var recoveryFile = Directory.GetFiles(_paths.BackupsPath, "*-before-replace.db").Should().ContainSingle().Subject;
        await using var recoveryDb = new LibraryDbContext(new DbContextOptionsBuilder<LibraryDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder
            {
                DataSource = recoveryFile, Mode = SqliteOpenMode.ReadOnly, Pooling = false
            }.ToString()).Options);
        (await recoveryDb.LibraryItems.Select(i => i.MalId).ToListAsync()).Should().BeEquivalentTo([100, 200, 300]);
    }

    [Fact]
    public async Task ValidBackup_OnEmptyLocalLibrary_ConfirmsZeroDeleteAndAddCount()
    {
        await File.WriteAllTextAsync(_backupFile, """
            {
              "schemaVersion": 2,
              "exportedAt": "2026-10-28T12:00:00Z",
              "items": [
                { "malId": 500, "mediaType": "Anime", "statusName": "Watching", "snapshot": { "title": "One", "genres": "[]" } },
                { "malId": 501, "mediaType": "Manga", "statusName": "Reading", "snapshot": { "title": "Two", "genres": "[]" } }
              ]
            }
            """);

        var (export, tracking) = CreateServices();
        var cancelPrompts = new RecordingPrompts(acceptMixedMerge: false, confirmReplace: false);

        var cancelled = await ReplaceImportWorkflow.ExecuteAsync(
            _backupFile, export, tracking, cancelPrompts,
            (review, mode, ct) => export.ImportAsync(review, mode, ct: ct));

        cancelled.Outcome.Should().Be(ReplaceImportOutcome.Cancelled);
        cancelPrompts.ReplaceConfirmCalls.Should().ContainSingle()
            .Which.Should().Match<(int LocalCount, BackupReview Review)>(c => c.LocalCount == 0 && c.Review.ValidCount == 2);

        var confirmPrompts = new RecordingPrompts(acceptMixedMerge: false, confirmReplace: true);
        var completed = await ReplaceImportWorkflow.ExecuteAsync(
            _backupFile, export, tracking, confirmPrompts,
            (review, mode, ct) => export.ImportAsync(review, mode, ct: ct));

        completed.Outcome.Should().Be(ReplaceImportOutcome.Completed);
        completed.AppliedMode.Should().Be(ImportMode.Overwrite);
        using var db = _factory.CreateDbContext();
        db.LibraryItems.Select(i => i.MalId).Should().BeEquivalentTo([500, 501]);
    }

    [Theory]
    [InlineData("$.mediaType", "mediaType")]
    [InlineData("$.episodes[0].watchedAt", "episodes[0].watchedAt")]
    [InlineData("malId", "malId")]
    [InlineData("$", null)]
    [InlineData("  ", null)]
    [InlineData(null, null)]
    public void FormatErrorField_StripsJsonPathPrefixAndHandlesRootOrEmpty(string? input, string? expected) =>
        ReplaceImportWorkflow.FormatErrorField(input).Should().Be(expected);

    private sealed class RecordingPrompts(
        bool acceptMixedMerge,
        bool confirmReplace,
        Action? onMixedPrompt = null,
        Action? onReplacePrompt = null) : IReplaceImportPrompts
    {
        public List<BackupReview> MixedMergeCalls { get; } = [];
        public List<(int LocalCount, BackupReview Review)> ReplaceConfirmCalls { get; } = [];

        public Task<bool> OfferMergeForMixedBackupAsync(BackupReview review)
        {
            MixedMergeCalls.Add(review);
            onMixedPrompt?.Invoke();
            return Task.FromResult(acceptMixedMerge);
        }

        public Task<bool> ConfirmReplaceAsync(int localItemCount, BackupReview review)
        {
            ReplaceConfirmCalls.Add((localItemCount, review));
            onReplacePrompt?.Invoke();
            return Task.FromResult(confirmReplace);
        }
    }

    public void Dispose()
    {
        _factory.Dispose();
        _storage.Dispose();
    }
}
