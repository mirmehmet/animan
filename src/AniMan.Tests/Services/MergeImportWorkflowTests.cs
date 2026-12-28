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

public class MergeImportWorkflowTests : IDisposable
{
    private readonly TestStorage _storage = new();
    private readonly SqliteContextFactory<LibraryDbContext> _factory = new(o => new LibraryDbContext(o));
    private readonly StoragePaths _paths;
    private readonly string _backupFile;

    public MergeImportWorkflowTests()
    {
        _paths = _storage.Paths;
        _backupFile = _storage.File("merge-backup.AniMan");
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
    public async Task MergeDecisionTable_NonConflictingCombinations_MatchFinalizedSpec()
    {
        var localTrashDate = new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);
        using (var db = _factory.CreateDbContext())
        {
            // Local Active vs Backup Active (MalId 20)
            db.LibraryItems.Add(new LibraryItem
            {
                MalId = 20, MediaType = MediaType.Anime, StatusId = 1, Score = 9, UserRating = 9.0m,
                AddedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                UpdatedAt = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
                Snapshot = new MediaSnapshot { Title = "Local Active Anime", Genres = "[]", SnapshotAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
                EpisodeProgress =
                {
                    new EpisodeProgress { EpisodeNumber = 1, IsWatched = true },
                    new EpisodeProgress { EpisodeNumber = 2, IsWatched = true }
                },
                Notes = { new Note { Content = "Local active note", CreatedAt = localTrashDate, UpdatedAt = localTrashDate } }
            });

            // Local Active vs Backup Trashed (MalId 30)
            db.LibraryItems.Add(new LibraryItem
            {
                MalId = 30, MediaType = MediaType.Manga, StatusId = 2, Score = 8,
                AddedAt = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc),
                UpdatedAt = new DateTime(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc),
                Snapshot = new MediaSnapshot { Title = "Local Active Manga", Genres = "[]", SnapshotAt = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc) },
                ChapterProgress = { new ChapterProgress { ChapterNumber = 5, IsRead = true } },
                Notes = { new Note { Content = "Keep me active", CreatedAt = localTrashDate, UpdatedAt = localTrashDate } }
            });

            // Local Trashed vs Backup Trashed (MalId 40)
            db.LibraryItems.Add(new LibraryItem
            {
                MalId = 40, MediaType = MediaType.Anime, StatusId = 1, Score = 7,
                AddedAt = new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc),
                UpdatedAt = new DateTime(2026, 11, 15, 0, 0, 0, DateTimeKind.Utc),
                DeletedAt = localTrashDate,
                Snapshot = new MediaSnapshot { Title = "Local Trashed Anime", Genres = "[]", SnapshotAt = new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc) },
                EpisodeProgress = { new EpisodeProgress { EpisodeNumber = 3, IsWatched = true } },
                Notes = { new Note { Content = "Local trashed note", CreatedAt = localTrashDate, UpdatedAt = localTrashDate } }
            });

            db.SaveChanges();
        }

        await File.WriteAllTextAsync(_backupFile, """
            {
              "schemaVersion": 2,
              "exportedAt": "2026-10-28T12:00:00Z",
              "items": [
                {
                  "malId": 10, "mediaType": "Anime", "statusName": "Watching", "score": 6,
                  "snapshot": { "title": "New From Backup", "genres": "[]" },
                  "episodes": [{ "episodeNumber": 1, "isWatched": true }],
                  "notes": [{ "content": "Backup new note" }]
                },
                {
                  "malId": 20, "mediaType": "Anime", "statusName": "Dropped", "score": 2,
                  "snapshot": { "title": "Backup Active Anime", "genres": "[]" },
                  "episodes": [{ "episodeNumber": 1, "isWatched": true }],
                  "notes": [{ "content": "Older backup note" }]
                },
                {
                  "malId": 30, "mediaType": "Manga", "statusName": "Reading", "score": 3,
                  "deletedAt": "2026-10-20T12:00:00Z",
                  "snapshot": { "title": "Backup Trashed Manga", "genres": "[]" },
                  "notes": [{ "content": "Backup trashed note" }]
                },
                {
                  "malId": 40, "mediaType": "Anime", "statusName": "Watching", "score": 1,
                  "deletedAt": "2026-10-01T12:00:00Z",
                  "snapshot": { "title": "Backup Trashed Anime", "genres": "[]" },
                  "notes": [{ "content": "Backup older trashed note" }]
                }
              ]
            }
            """);

        var (export, _) = CreateServices();
        var prompts = new RecordingMergePrompts(_ => throw new InvalidOperationException("No conflicts should be prompted"));

        var result = await MergeImportWorkflow.ExecuteAsync(
            _backupFile, export, prompts,
            (review, resolutions, ct) => export.ImportAsync(review, ImportMode.Merge, conflictResolutions: resolutions, ct: ct));

        result.Outcome.Should().Be(MergeImportOutcome.Completed);
        result.Summary.Should().Be(new ImportSummary(Imported: 1, Skipped: 3, CoversFailed: 0, Restored: 0));
        prompts.SeenConflicts.Should().BeEmpty();

        using var verify = _factory.CreateDbContext();
        var items = verify.LibraryItems
            .Include(i => i.Notes)
            .Include(i => i.EpisodeProgress)
            .Include(i => i.ChapterProgress)
            .ToDictionary(i => i.MalId);

        items.Keys.Should().BeEquivalentTo([10, 20, 30, 40]);

        items[10].DeletedAt.Should().BeNull();
        items[10].Notes.Single().Content.Should().Be("Backup new note");

        items[20].DeletedAt.Should().BeNull();
        items[20].Score.Should().Be(9);
        items[20].EpisodeProgress.Should().HaveCount(2);
        items[20].Notes.Single().Content.Should().Be("Local active note");

        items[30].DeletedAt.Should().BeNull("active local item must not be trashed by backup");
        items[30].Score.Should().Be(8);
        items[30].Notes.Single().Content.Should().Be("Keep me active");

        items[40].DeletedAt.Should().Be(localTrashDate, "local trashed item must be kept unchanged");
        items[40].Score.Should().Be(7);
        items[40].Notes.Single().Content.Should().Be("Local trashed note");
    }

    [Fact]
    public async Task TrashedLocalVsActiveBackup_WhenUserCancels_PreservesAllLocalDataAndNotes()
    {
        var localUpdated = new DateTime(2026, 11, 25, 14, 0, 0, DateTimeKind.Utc);
        var localDeleted = new DateTime(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc);
        using (var db = _factory.CreateDbContext())
        {
            db.LibraryItems.Add(new LibraryItem
            {
                MalId = 100, MediaType = MediaType.Anime, StatusId = 1, UserRating = 9.5m,
                AddedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                UpdatedAt = localUpdated,
                DeletedAt = localDeleted,
                Snapshot = new MediaSnapshot { Title = "Steins;Gate", Genres = "[]", SnapshotAt = localUpdated },
                EpisodeProgress =
                {
                    new EpisodeProgress { EpisodeNumber = 1, IsWatched = true },
                    new EpisodeProgress { EpisodeNumber = 2, IsWatched = true },
                    new EpisodeProgress { EpisodeNumber = 3, IsWatched = true },
                    new EpisodeProgress { EpisodeNumber = 4, IsWatched = true },
                    new EpisodeProgress { EpisodeNumber = 5, IsWatched = true }
                },
                Notes =
                {
                    new Note { Content = "Local series note", CreatedAt = localUpdated, UpdatedAt = localUpdated },
                    new Note { EpisodeNumber = 5, Content = "Local ep 5 note", CreatedAt = localUpdated, UpdatedAt = localUpdated }
                }
            });
            db.SaveChanges();
        }
        var before = CaptureSnapshot();

        await File.WriteAllTextAsync(_backupFile, """
            {
              "schemaVersion": 2,
              "exportedAt": "2026-10-28T12:00:00Z",
              "items": [
                {
                  "malId": 100, "mediaType": "Anime", "statusName": "Watching", "userRating": 6.0,
                  "updatedAt": "2026-10-01T12:00:00Z",
                  "snapshot": { "title": "Steins;Gate", "genres": "[]" },
                  "episodes": [{ "episodeNumber": 1, "isWatched": true }],
                  "notes": [{ "content": "Older backup note" }]
                },
                {
                  "malId": 999, "mediaType": "Manga", "statusName": "Reading",
                  "snapshot": { "title": "Brand New Manga", "genres": "[]" }
                }
              ]
            }
            """);

        var (export, _) = CreateServices();
        var mergeCalls = 0;
        var prompts = new RecordingMergePrompts(_ => null); // user cancels

        var result = await MergeImportWorkflow.ExecuteAsync(
            _backupFile, export, prompts,
            (review, resolutions, ct) =>
            {
                mergeCalls++;
                return export.ImportAsync(review, ImportMode.Merge, conflictResolutions: resolutions, ct: ct);
            });

        result.Outcome.Should().Be(MergeImportOutcome.Cancelled);
        mergeCalls.Should().Be(0, "cancelling conflict resolution must not write anything");
        prompts.SeenConflicts.Should().ContainSingle();

        var conflict = prompts.SeenConflicts[0];
        conflict.Key.Should().Be(new MediaKey(100, MediaType.Anime));
        conflict.Title.Should().Be("Steins;Gate");
        conflict.Local.Should().Be(new MergeConflictCopy(5, 2, 9.5m, localUpdated, localDeleted));
        conflict.Backup.Should().Be(new MergeConflictCopy(1, 1, 6.0m, new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc)));

        AssertSnapshotPreserved(before);
    }

    [Fact]
    public async Task TrashedLocalVsActiveBackup_PerItemChoices_AppliesKeepRestoreAndUseBackupIndependently()
    {
        var deletedAt = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
        using (var db = _factory.CreateDbContext())
        {
            var custom = new TrackingStatus { Name = "Special", IsDefault = false, DisplayOrder = 50, Color = "#336699" };
            db.TrackingStatuses.Add(custom);

            // 101: Keep in trash
            db.LibraryItems.Add(new LibraryItem
            {
                MalId = 101, MediaType = MediaType.Anime, StatusId = 1, UserRating = 8.0m,
                AddedAt = deletedAt, UpdatedAt = deletedAt, DeletedAt = deletedAt,
                Snapshot = new MediaSnapshot { Title = "Alpha Keep", Genres = "[]", SnapshotAt = deletedAt },
                EpisodeProgress =
                {
                    new EpisodeProgress { EpisodeNumber = 1, IsWatched = true },
                    new EpisodeProgress { EpisodeNumber = 2, IsWatched = true },
                    new EpisodeProgress { EpisodeNumber = 3, IsWatched = true }
                },
                Notes = { new Note { Content = "Alpha local note", CreatedAt = deletedAt, UpdatedAt = deletedAt } }
            });

            // 102: Restore local (keeping local chapters, notes, custom status, rating)
            db.LibraryItems.Add(new LibraryItem
            {
                MalId = 102, MediaType = MediaType.Manga, Status = custom, UserRating = 9.5m,
                AddedAt = deletedAt, UpdatedAt = deletedAt, DeletedAt = deletedAt,
                Snapshot = new MediaSnapshot { Title = "Beta Restore", Genres = "[]", SnapshotAt = deletedAt },
                ChapterProgress =
                {
                    new ChapterProgress { ChapterNumber = 1, IsRead = true },
                    new ChapterProgress { ChapterNumber = 2, IsRead = true },
                    new ChapterProgress { ChapterNumber = 3, IsRead = true },
                    new ChapterProgress { ChapterNumber = 4, IsRead = true }
                },
                Notes =
                {
                    new Note { Content = "Beta local series note", CreatedAt = deletedAt, UpdatedAt = deletedAt },
                    new Note { ChapterNumber = 4, Content = "Beta local ch4 note", CreatedAt = deletedAt, UpdatedAt = deletedAt }
                }
            });

            // 103: Use backup copy (replaces local trashed data with backup copy)
            db.LibraryItems.Add(new LibraryItem
            {
                MalId = 103, MediaType = MediaType.Anime, StatusId = 1, UserRating = 4.0m,
                AddedAt = deletedAt, UpdatedAt = deletedAt, DeletedAt = deletedAt,
                Snapshot = new MediaSnapshot { Title = "Gamma Backup", Genres = "[]", SnapshotAt = deletedAt },
                EpisodeProgress = { new EpisodeProgress { EpisodeNumber = 1, IsWatched = true } },
                Notes = { new Note { Content = "Gamma local note to discard", CreatedAt = deletedAt, UpdatedAt = deletedAt } }
            });

            db.SaveChanges();
        }

        await File.WriteAllTextAsync(_backupFile, """
            {
              "schemaVersion": 2,
              "exportedAt": "2026-10-28T12:00:00Z",
              "items": [
                {
                  "malId": 101, "mediaType": "Anime", "statusName": "Completed", "userRating": 5.0,
                  "snapshot": { "title": "Alpha Keep", "genres": "[]" },
                  "episodes": [{ "episodeNumber": 1, "isWatched": true }],
                  "notes": [{ "content": "Alpha backup note" }]
                },
                {
                  "malId": 102, "mediaType": "Manga", "statusName": "Reading", "userRating": 6.0,
                  "snapshot": { "title": "Beta Restore", "genres": "[]" },
                  "chapters": [{ "chapterNumber": 1, "isRead": true }],
                  "notes": [{ "content": "Beta backup older note" }]
                },
                {
                  "malId": 103, "mediaType": "Anime", "statusName": "Completed", "userRating": 8.5,
                  "snapshot": { "title": "Gamma Backup", "genres": "[]" },
                  "episodes": [
                    { "episodeNumber": 1, "isWatched": true },
                    { "episodeNumber": 2, "isWatched": true },
                    { "episodeNumber": 3, "isWatched": true }
                  ],
                  "notes": [{ "content": "Gamma backup note" }]
                },
                {
                  "malId": 104, "mediaType": "Anime", "statusName": "Watching",
                  "snapshot": { "title": "Delta New", "genres": "[]" }
                }
              ]
            }
            """);

        var (export, _) = CreateServices();
        var prompts = new RecordingMergePrompts(
            _ => new Dictionary<MediaKey, MergeConflictAction>
            {
                [new(101, MediaType.Anime)] = MergeConflictAction.KeepLocalInTrash,
                [new(102, MediaType.Manga)] = MergeConflictAction.RestoreLocal,
                [new(103, MediaType.Anime)] = MergeConflictAction.UseBackup
            },
            onPrompt: () => File.WriteAllText(_backupFile, "corrupted during dialog"));

        var result = await MergeImportWorkflow.ExecuteAsync(
            _backupFile, export, prompts,
            (review, resolutions, ct) => export.ImportAsync(review, ImportMode.Merge, conflictResolutions: resolutions, ct: ct));

        result.Outcome.Should().Be(MergeImportOutcome.Completed);
        result.Summary.Should().Be(new ImportSummary(Imported: 2, Skipped: 1, CoversFailed: 0, Restored: 1));
        prompts.SeenConflicts.Select(c => c.Title).Should().Equal("Alpha Keep", "Beta Restore", "Gamma Backup");
        Directory.Exists(_paths.BackupsPath).Should().BeFalse("Merge never creates pre-replace recovery backups");

        using var verify = _factory.CreateDbContext();
        var items = verify.LibraryItems
            .Include(i => i.Status)
            .Include(i => i.EpisodeProgress)
            .Include(i => i.ChapterProgress)
            .Include(i => i.Notes)
            .ToDictionary(i => i.MalId);

        items.Keys.Should().BeEquivalentTo([101, 102, 103, 104]);

        // 101 kept in trash unchanged
        items[101].DeletedAt.Should().Be(deletedAt);
        items[101].UserRating.Should().Be(8.0m);
        items[101].EpisodeProgress.Should().HaveCount(3);
        items[101].Notes.Single().Content.Should().Be("Alpha local note");

        // 102 restored locally with all local data intact
        items[102].DeletedAt.Should().BeNull();
        items[102].UserRating.Should().Be(9.5m);
        items[102].Status!.Name.Should().Be("Special");
        items[102].ChapterProgress.Should().HaveCount(4);
        items[102].Notes.Select(n => n.Content).Should().BeEquivalentTo(["Beta local series note", "Beta local ch4 note"]);

        // 103 replaced with backup copy
        items[103].DeletedAt.Should().BeNull();
        items[103].UserRating.Should().Be(8.5m);
        items[103].EpisodeProgress.Should().HaveCount(3);
        items[103].Notes.Single().Content.Should().Be("Gamma backup note");

        // 104 added
        items[104].DeletedAt.Should().BeNull();
    }

    [Fact]
    public async Task RepeatingSameBackupTwice_DoesNotDuplicateItemsAndOnlyPromptsRemainingTrashConflicts()
    {
        var deletedAt = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
        using (var db = _factory.CreateDbContext())
        {
            db.LibraryItems.AddRange(
                new LibraryItem
                {
                    MalId = 101, MediaType = MediaType.Anime, StatusId = 1,
                    AddedAt = deletedAt, UpdatedAt = deletedAt, DeletedAt = deletedAt,
                    Snapshot = new MediaSnapshot { Title = "Still Trashed", Genres = "[]", SnapshotAt = deletedAt },
                    Notes = { new Note { Content = "Keep me", CreatedAt = deletedAt, UpdatedAt = deletedAt } }
                },
                new LibraryItem
                {
                    MalId = 102, MediaType = MediaType.Anime, StatusId = 1,
                    AddedAt = deletedAt, UpdatedAt = deletedAt, DeletedAt = deletedAt,
                    Snapshot = new MediaSnapshot { Title = "Restored Once", Genres = "[]", SnapshotAt = deletedAt },
                    Notes = { new Note { Content = "Local restored note", CreatedAt = deletedAt, UpdatedAt = deletedAt } }
                });
            db.SaveChanges();
        }

        await File.WriteAllTextAsync(_backupFile, """
            {
              "schemaVersion": 2,
              "exportedAt": "2026-10-28T12:00:00Z",
              "items": [
                { "malId": 101, "mediaType": "Anime", "statusName": "Watching", "snapshot": { "title": "Still Trashed", "genres": "[]" } },
                { "malId": 102, "mediaType": "Anime", "statusName": "Watching", "snapshot": { "title": "Restored Once", "genres": "[]" } },
                { "malId": 103, "mediaType": "Manga", "statusName": "Reading", "snapshot": { "title": "Added Once", "genres": "[]" } }
              ]
            }
            """);

        var (export, _) = CreateServices();

        var firstPrompts = new RecordingMergePrompts(_ => new Dictionary<MediaKey, MergeConflictAction>
        {
            [new(101, MediaType.Anime)] = MergeConflictAction.KeepLocalInTrash,
            [new(102, MediaType.Anime)] = MergeConflictAction.RestoreLocal
        });
        var first = await MergeImportWorkflow.ExecuteAsync(
            _backupFile, export, firstPrompts,
            (review, resolutions, ct) => export.ImportAsync(review, ImportMode.Merge, conflictResolutions: resolutions, ct: ct));

        first.Outcome.Should().Be(MergeImportOutcome.Completed);
        first.Summary.Should().Be(new ImportSummary(Imported: 1, Skipped: 1, CoversFailed: 0, Restored: 1));

        // Second merge of the exact same backup: only 101 is still in Trash.
        var secondPrompts = new RecordingMergePrompts(_ => new Dictionary<MediaKey, MergeConflictAction>
        {
            [new(101, MediaType.Anime)] = MergeConflictAction.KeepLocalInTrash
        });
        var second = await MergeImportWorkflow.ExecuteAsync(
            _backupFile, export, secondPrompts,
            (review, resolutions, ct) => export.ImportAsync(review, ImportMode.Merge, conflictResolutions: resolutions, ct: ct));

        second.Outcome.Should().Be(MergeImportOutcome.Completed);
        second.Summary.Should().Be(new ImportSummary(Imported: 0, Skipped: 3, CoversFailed: 0, Restored: 0));
        secondPrompts.SeenConflicts.Should().ContainSingle(c => c.Key == new MediaKey(101, MediaType.Anime));

        using var verify = _factory.CreateDbContext();
        verify.LibraryItems.Should().HaveCount(3, "re-importing the same backup must never create duplicates");
        verify.LibraryItems.Include(i => i.Notes).Single(i => i.MalId == 102).Notes.Single().Content
            .Should().Be("Local restored note");
    }

    [Fact]
    public async Task MixedBackup_WhenUserChoosesMerge_StillResolvesTrashConflictsBeforeWriting()
    {
        var deletedAt = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
        using (var db = _factory.CreateDbContext())
        {
            db.LibraryItems.Add(new LibraryItem
            {
                MalId = 100, MediaType = MediaType.Anime, StatusId = 1,
                AddedAt = deletedAt, UpdatedAt = deletedAt, DeletedAt = deletedAt,
                Snapshot = new MediaSnapshot { Title = "Trashed Local", Genres = "[]", SnapshotAt = deletedAt },
                Notes = { new Note { Content = "Preserve local note", CreatedAt = deletedAt, UpdatedAt = deletedAt } }
            });
            db.SaveChanges();
        }
        var before = CaptureSnapshot();

        await File.WriteAllTextAsync(_backupFile, """
            {
              "schemaVersion": 2,
              "exportedAt": "2026-10-28T12:00:00Z",
              "items": [
                { "malId": 100, "mediaType": "Anime", "statusName": "Watching", "snapshot": { "title": "Backup Copy", "genres": "[]" } },
                { "malId": 200, "mediaType": "BadType" }
              ]
            }
            """);

        var (export, tracking) = CreateServices();
        var replacePrompts = new Mock<IReplaceImportPrompts>();
        replacePrompts.Setup(p => p.OfferMergeForMixedBackupAsync(It.IsAny<BackupReview>())).ReturnsAsync(true);

        // First: user accepts mixed -> Merge, then cancels conflict dialog -> nothing changes.
        var cancelMergePrompts = new RecordingMergePrompts(_ => null);
        var cancelled = await ReplaceImportWorkflow.ExecuteAsync(
            _backupFile, export, tracking, replacePrompts.Object, cancelMergePrompts,
            (review, mode, resolutions, ct) => export.ImportAsync(review, mode, conflictResolutions: resolutions, ct: ct));

        cancelled.Outcome.Should().Be(ReplaceImportOutcome.Cancelled);
        cancelMergePrompts.SeenConflicts.Should().ContainSingle(c => c.Key == new MediaKey(100, MediaType.Anime));
        AssertSnapshotPreserved(before);

        // Second: user picks RestoreLocal -> local item restored with local note preserved.
        var restoreMergePrompts = new RecordingMergePrompts(_ => new Dictionary<MediaKey, MergeConflictAction>
        {
            [new(100, MediaType.Anime)] = MergeConflictAction.RestoreLocal
        });
        var completed = await ReplaceImportWorkflow.ExecuteAsync(
            _backupFile, export, tracking, replacePrompts.Object, restoreMergePrompts,
            (review, mode, resolutions, ct) => export.ImportAsync(review, mode, conflictResolutions: resolutions, ct: ct));

        completed.Outcome.Should().Be(ReplaceImportOutcome.Completed);
        completed.AppliedMode.Should().Be(ImportMode.Merge);
        completed.Summary.Should().Be(new ImportSummary(Imported: 0, Skipped: 1, CoversFailed: 0, Restored: 1));
        using var verify = _factory.CreateDbContext();
        var item = verify.LibraryItems.Include(i => i.Notes).Single(i => i.MalId == 100);
        item.DeletedAt.Should().BeNull();
        item.Notes.Single().Content.Should().Be("Preserve local note");
    }

    [Fact]
    public async Task ConflictDetectionFailure_StopsWithoutPromptingOrWriting()
    {
        var export = new Mock<IExportService>();
        var review = new BackupReview(validCount: 1, errors: []);
        export.Setup(e => e.InspectBackupAsync(
                _backupFile, It.IsAny<IProgress<ImportProgress>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<BackupReview>.Success(review));
        export.Setup(e => e.FindMergeConflictsAsync(review, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<IReadOnlyList<MergeConflict>>.Failure("db locked", ErrorKind.LocalData));

        var prompts = new RecordingMergePrompts(_ => throw new InvalidOperationException("Must not prompt on read failure"));
        var mergeCalls = 0;

        var result = await MergeImportWorkflow.ExecuteAsync(
            _backupFile, export.Object, prompts,
            (_, _, _) =>
            {
                mergeCalls++;
                return Task.FromResult(Result<ImportSummary>.Success(new ImportSummary(0, 0, 0)));
            });

        result.Outcome.Should().Be(MergeImportOutcome.Failed);
        result.ErrorKind.Should().Be(ErrorKind.LocalData);
        mergeCalls.Should().Be(0);
    }

    [Fact]
    public async Task AllInvalidBackup_InMergeWorkflow_StopsWithReviewErrors()
    {
        await File.WriteAllTextAsync(_backupFile, """
            {
              "schemaVersion": 2,
              "exportedAt": "2026-10-28T12:00:00Z",
              "items": [{ "malId": 0, "mediaType": "Anime" }]
            }
            """);

        var (export, _) = CreateServices();
        var prompts = new RecordingMergePrompts(_ => throw new InvalidOperationException("Must not prompt"));
        var mergeCalls = 0;

        var result = await MergeImportWorkflow.ExecuteAsync(
            _backupFile, export, prompts,
            (review, resolutions, ct) =>
            {
                mergeCalls++;
                return export.ImportAsync(review, ImportMode.Merge, conflictResolutions: resolutions, ct: ct);
            });

        result.Outcome.Should().Be(MergeImportOutcome.Failed);
        result.ErrorKind.Should().Be(ErrorKind.BackupInvalid);
        result.InvalidReview.Should().NotBeNull();
        result.InvalidReview!.Errors.Should().ContainSingle();
        mergeCalls.Should().Be(0);
    }

    [Fact]
    public async Task UseBackupConflictResolution_RollsBackLocalDeletionIfInsertFails()
    {
        var deletedAt = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
        using (var db = _factory.CreateDbContext())
        {
            db.LibraryItems.Add(new LibraryItem
            {
                MalId = 555, MediaType = MediaType.Anime, StatusId = 1, Score = 9,
                AddedAt = deletedAt, UpdatedAt = deletedAt, DeletedAt = deletedAt,
                Snapshot = new MediaSnapshot { Title = "Keep On Failure", Genres = "[]", SnapshotAt = deletedAt },
                EpisodeProgress = { new EpisodeProgress { EpisodeNumber = 1, IsWatched = true } },
                Notes = { new Note { Content = "Must survive rollback", CreatedAt = deletedAt, UpdatedAt = deletedAt } }
            });
            db.SaveChanges();
        }
        var before = CaptureSnapshot();

        await File.WriteAllTextAsync(_backupFile, """
            {
              "schemaVersion": 2,
              "exportedAt": "2026-10-28T12:00:00Z",
              "items": [
                { "malId": 555, "mediaType": "Anime", "statusName": "Watching", "snapshot": { "title": "Replacement", "genres": "[]" } }
              ]
            }
            """);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER test_refuse_merge_555 BEFORE INSERT ON LibraryItems WHEN NEW.MalId = 555 " +
                "BEGIN SELECT RAISE(ABORT, 'simulated merge write failure'); END;");
        }

        var (export, _) = CreateServices();
        var inspected = await export.InspectBackupAsync(_backupFile);
        var result = await export.ImportAsync(
            inspected.Value!, ImportMode.Merge,
            conflictResolutions: new Dictionary<MediaKey, MergeConflictAction>
            {
                [new(555, MediaType.Anime)] = MergeConflictAction.UseBackup
            });

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().Be(ErrorKind.LocalData);
        AssertSnapshotPreserved(before);
    }

    private sealed class RecordingMergePrompts(
        Func<IReadOnlyList<MergeConflict>, IReadOnlyDictionary<MediaKey, MergeConflictAction>?> resolve,
        Action? onPrompt = null) : IMergeImportPrompts
    {
        public List<MergeConflict> SeenConflicts { get; } = [];

        public Task<IReadOnlyDictionary<MediaKey, MergeConflictAction>?> ResolveConflictsAsync(
            IReadOnlyList<MergeConflict> conflicts)
        {
            SeenConflicts.AddRange(conflicts);
            onPrompt?.Invoke();
            return Task.FromResult(resolve(conflicts));
        }
    }

    public void Dispose()
    {
        _factory.Dispose();
        _storage.Dispose();
    }
}
