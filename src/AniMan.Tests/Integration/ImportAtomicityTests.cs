using System.Text.Json.Nodes;
using AniMan.Core.Common;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;
using AniMan.Infrastructure;
using AniMan.Infrastructure.Data;
using AniMan.Infrastructure.Services;
using AniMan.Tests.TestDoubles;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AniMan.Tests.Integration;

/// <summary>
/// Import failure paths over real SQLite (the InMemory provider can't represent
/// them): the Overwrite wipe must roll back when the insert phase fails, and a
/// malformed item must block replacement before the wipe starts.
/// </summary>
public class ImportAtomicityTests : IDisposable
{
    private readonly TestStorage _storage = new();
    private readonly string _tempFile;
    private readonly SqliteContextFactory<LibraryDbContext> _factory = new(o => new LibraryDbContext(o));
    private readonly StoragePaths _paths;

    public ImportAtomicityTests()
    {
        _paths = _storage.Paths;
        _tempFile = _storage.File("backup.json");
    }

    private ExportService Create()
    {
        // No real HTTP in tests — downloads fail gracefully, leaving covers null.
        var coverStore = new CoverStore(
            new StubHttpHandler().Factory(),
            _paths, NullLogger<CoverStore>.Instance);

        return new ExportService(_factory, coverStore, _paths, NullLogger<ExportService>.Instance);
    }

    private void SeedItem(int malId, MediaType type, int statusId)
    {
        using var db = _factory.CreateDbContext();
        db.LibraryItems.Add(new LibraryItem
        {
            MalId = malId, MediaType = type, StatusId = statusId,
            AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            Snapshot = new MediaSnapshot { Title = $"Title {malId}", Genres = "[]", SnapshotAt = DateTime.UtcNow }
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task Overwrite_BacksUpThePreviousLibraryAndKeepsThreeSeparateCopies()
    {
        SeedItem(100, MediaType.Anime, 1);
        var service = Create();
        (await service.ExportAsync(_tempFile)).IsSuccess.Should().BeTrue();
        SeedItem(200, MediaType.Manga, 2);

        (await service.ImportAsync(_tempFile, ImportMode.Merge)).IsSuccess.Should().BeTrue();
        Directory.Exists(_paths.BackupsPath).Should().BeFalse();
        (await service.ImportAsync(_tempFile, ImportMode.Overwrite)).IsSuccess.Should().BeTrue();

        var path = Directory.GetFiles(_paths.BackupsPath, "*-before-replace.db").Single();
        await using var previous = new LibraryDbContext(new DbContextOptionsBuilder<LibraryDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
            }.ToString()).Options);
        (await previous.LibraryItems.Select(i => i.MalId).ToListAsync()).Should().BeEquivalentTo([100, 200]);
        using var current = _factory.CreateDbContext();
        current.LibraryItems.Single().MalId.Should().Be(100);

        var update = Path.Combine(_paths.BackupsPath, "library-20260101-000000-before-update.db");
        File.Copy(path, update);
        for (var i = 0; i < 3; i++)
            (await service.ImportAsync(_tempFile, ImportMode.Overwrite)).IsSuccess.Should().BeTrue();
        Directory.GetFiles(_paths.BackupsPath, "*-before-replace.db").Should().HaveCount(3);
        File.Exists(update).Should().BeTrue();
    }

    [Fact]
    public async Task Overwrite_WhenRecoveryDirectoryIsBlocked_LeavesLibraryUntouched()
    {
        SeedItem(100, MediaType.Anime, 1);
        var service = Create();
        (await service.ExportAsync(_tempFile)).IsSuccess.Should().BeTrue();
        SeedItem(200, MediaType.Manga, 2);
        await File.WriteAllTextAsync(_paths.BackupsPath, "not a directory");

        var result = await service.ImportAsync(_tempFile, ImportMode.Overwrite);

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().Be(ErrorKind.RecoveryBackupFailed);
        using var db = _factory.CreateDbContext();
        db.LibraryItems.Select(i => i.MalId).Should().BeEquivalentTo([100, 200]);
    }

    [Fact]
    public async Task Import_Overwrite_FailingInsert_PreservesExistingLibrary()
    {
        SeedItem(100, MediaType.Anime, statusId: 1);
        var svc = Create();
        (await svc.ExportAsync(_tempFile)).IsSuccess.Should().BeTrue();

        // Add a second item and make the database refuse it, so the import fails after the
        // Overwrite wipe has already run inside the transaction.
        var root = JsonNode.Parse(await File.ReadAllTextAsync(_tempFile))!;
        var items = root["items"]!.AsArray();
        var poisoned = items[0]!.DeepClone();
        poisoned["malId"] = 999;
        items.Add(poisoned);
        await File.WriteAllTextAsync(_tempFile, root.ToJsonString());

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER test_refuse_999 BEFORE INSERT ON LibraryItems WHEN NEW.MalId = 999 " +
                "BEGIN SELECT RAISE(ABORT, 'simulated insert failure'); END;");
        }

        var result = await svc.ImportAsync(_tempFile, ImportMode.Overwrite);

        result.IsSuccess.Should().BeFalse();
        using var verify = _factory.CreateDbContext();
        verify.LibraryItems.Single().MalId.Should().Be(100, "the Overwrite wipe must roll back with the failed insert");
    }

    [Fact]
    public async Task Import_Overwrite_RepeatedItemInFile_KeepsTheFirst_AndSucceeds()
    {
        SeedItem(100, MediaType.Anime, statusId: 1);
        var svc = Create();
        (await svc.ExportAsync(_tempFile)).IsSuccess.Should().BeTrue();

        var root = JsonNode.Parse(await File.ReadAllTextAsync(_tempFile))!;
        var items = root["items"]!.AsArray();
        var repeat = items[0]!.DeepClone();
        repeat["snapshot"]!["title"] = "Second copy";
        items.Add(repeat);
        await File.WriteAllTextAsync(_tempFile, root.ToJsonString());

        var result = await svc.ImportAsync(_tempFile, ImportMode.Overwrite);

        result.IsSuccess.Should().BeTrue("a repeated entry used to hit the unique index and abort the whole import");
        result.Value!.Skipped.Should().Be(1);
        using var verify = _factory.CreateDbContext();
        verify.LibraryItems.Include(i => i.Snapshot).Single().Snapshot!.Title.Should().Be("Title 100");
    }

    [Fact]
    public async Task Import_UnknownMediaType_BlocksMixedOverwrite()
    {
        SeedItem(100, MediaType.Anime, statusId: 1);
        SeedItem(200, MediaType.Manga, statusId: 2);
        var svc = Create();
        (await svc.ExportAsync(_tempFile)).IsSuccess.Should().BeTrue();

        var root = JsonNode.Parse(await File.ReadAllTextAsync(_tempFile))!;
        var badItem = root["items"]!.AsArray().First(i => (int)i!["malId"]! == 200)!;
        badItem["mediaType"] = "NotAMediaType";
        await File.WriteAllTextAsync(_tempFile, root.ToJsonString());

        var result = await svc.ImportAsync(_tempFile, ImportMode.Overwrite);

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().Be(ErrorKind.BackupInvalid);
        using var verify = _factory.CreateDbContext();
        verify.LibraryItems.Select(i => i.MalId).Should().BeEquivalentTo([100, 200]);
    }

    [Theory]
    [InlineData(ImportMode.Merge)]
    [InlineData(ImportMode.Overwrite)]
    public async Task Import_NoValidItems_DoesNotTouchLibraryStatusesOrCovers(ImportMode mode)
    {
        SeedItem(100, MediaType.Anime, statusId: 1);
        var cover = Path.Combine(_paths.CoversPath, "100_anime.jpg");
        await File.WriteAllBytesAsync(cover, [1, 2, 3]);
        await File.WriteAllTextAsync(_tempFile, """
            {"schemaVersion":2,"exportedAt":"2026-10-28T12:00:00Z",
             "statuses":[{"name":"Do not add"}],
             "items":[{"malId":0,"mediaType":"Anime"},{"malId":1,"mediaType":"7"}]}
            """);

        var result = await Create().ImportAsync(_tempFile, mode);

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().Be(ErrorKind.BackupInvalid);
        using var verify = _factory.CreateDbContext();
        verify.LibraryItems.Include(i => i.Snapshot).Single().Snapshot!.Title.Should().Be("Title 100");
        verify.TrackingStatuses.Any(s => s.Name == "Do not add").Should().BeFalse();
        File.ReadAllBytes(cover).Should().Equal(1, 2, 3);
        if (Directory.Exists(_paths.BackupsPath))
            Directory.GetFiles(_paths.BackupsPath).Should().BeEmpty();
    }

    private string SeedRichLibraryWithLinkedData()
    {
        using var db = _factory.CreateDbContext();
        var custom = new TrackingStatus { Name = "Comfort", IsDefault = false, DisplayOrder = 50, Color = "#123456" };
        db.TrackingStatuses.Add(custom);
        db.LibraryItems.AddRange(
            new LibraryItem
            {
                MalId = 100, MediaType = MediaType.Anime, Status = custom, Score = 9, UserRating = 9.0m,
                IsFavorite = true, RewatchCount = 1,
                AddedAt = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc),
                UpdatedAt = new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc),
                Snapshot = new MediaSnapshot { Title = "Anime 100", Genres = """["Action"]""", SnapshotAt = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc) },
                EpisodeProgress = { new EpisodeProgress { EpisodeNumber = 1, IsWatched = true, WatchedAt = new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc) } },
                Notes =
                {
                    new Note { Content = "Series note", CreatedAt = new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc), UpdatedAt = new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc) },
                    new Note { EpisodeNumber = 1, Content = "Ep 1 note", CreatedAt = new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc), UpdatedAt = new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc) }
                },
                StreamingOverrides = { new UserStreamingOverride { PlatformName = "Netflix", Url = "https://www.netflix.com/title/100", AddedAt = new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc) } }
            },
            new LibraryItem
            {
                MalId = 200, MediaType = MediaType.Manga, StatusId = 2,
                AddedAt = new DateTime(2026, 1, 3, 10, 0, 0, DateTimeKind.Utc),
                UpdatedAt = new DateTime(2026, 1, 4, 10, 0, 0, DateTimeKind.Utc),
                DeletedAt = new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc),
                Snapshot = new MediaSnapshot { Title = "Trashed Manga 200", Genres = "[]", SnapshotAt = new DateTime(2026, 1, 3, 10, 0, 0, DateTimeKind.Utc) },
                ChapterProgress = { new ChapterProgress { ChapterNumber = 1, IsRead = true, ReadAt = new DateTime(2026, 1, 4, 10, 0, 0, DateTimeKind.Utc) } }
            });
        db.SaveChanges();

        var cover = Path.Combine(_paths.CoversPath, "100_anime.jpg");
        File.WriteAllBytes(cover, [1, 2, 3, 4]);
        return cover;
    }

    [Fact]
    public async Task Import_Overwrite_FailingInsert_PreservesAllLinkedDataAndCovers()
    {
        var cover = SeedRichLibraryWithLinkedData();
        using var beforeDb = _factory.CreateDbContext();
        beforeDb.Database.OpenConnection();
        var before = LibraryDataSnapshot.Capture((SqliteConnection)beforeDb.Database.GetDbConnection());

        await File.WriteAllTextAsync(_tempFile, """
            {
              "schemaVersion": 2,
              "exportedAt": "2026-10-28T12:00:00Z",
              "items": [
                { "malId": 888, "mediaType": "Anime", "statusName": "Watching", "snapshot": { "title": "First", "genres": "[]" } },
                { "malId": 999, "mediaType": "Anime", "statusName": "Watching", "snapshot": { "title": "Trigger Fail", "genres": "[]" } }
              ]
            }
            """);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER test_refuse_linked_999 BEFORE INSERT ON LibraryItems WHEN NEW.MalId = 999 " +
                "BEGIN SELECT RAISE(ABORT, 'simulated write failure'); END;");
        }

        var result = await Create().ImportAsync(_tempFile, ImportMode.Overwrite);

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().Be(ErrorKind.LocalData);
        using var afterDb = _factory.CreateDbContext();
        afterDb.Database.OpenConnection();
        before.AssertPreserved((SqliteConnection)afterDb.Database.GetDbConnection());
        File.ReadAllBytes(cover).Should().Equal(1, 2, 3, 4);
    }

    [Fact]
    public async Task Import_Overwrite_CancelledDuringSave_RollsBackAndPreservesAllLinkedDataAndCovers()
    {
        var cover = SeedRichLibraryWithLinkedData();
        using var beforeDb = _factory.CreateDbContext();
        beforeDb.Database.OpenConnection();
        var before = LibraryDataSnapshot.Capture((SqliteConnection)beforeDb.Database.GetDbConnection());

        await File.WriteAllTextAsync(_tempFile, """
            {
              "schemaVersion": 2,
              "exportedAt": "2026-10-28T12:00:00Z",
              "items": [
                { "malId": 801, "mediaType": "Anime", "statusName": "Watching", "snapshot": { "title": "One", "genres": "[]" } },
                { "malId": 802, "mediaType": "Anime", "statusName": "Watching", "snapshot": { "title": "Two", "genres": "[]" } }
              ]
            }
            """);

        using var cts = new CancellationTokenSource();
        var progress = new Mock<IProgress<ImportProgress>>();
        progress
            .Setup(p => p.Report(It.Is<ImportProgress>(v => v.Stage == ImportStage.Saving && v.Done >= 1)))
            .Callback(() => cts.Cancel());

        var act = () => Create().ImportAsync(_tempFile, ImportMode.Overwrite, progress.Object, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        using var afterDb = _factory.CreateDbContext();
        afterDb.Database.OpenConnection();
        before.AssertPreserved((SqliteConnection)afterDb.Database.GetDbConnection());
        File.ReadAllBytes(cover).Should().Equal(1, 2, 3, 4);
    }

    [Theory]
    [InlineData(ImportMode.Merge, true)]
    [InlineData(ImportMode.Overwrite, true)]
    [InlineData(ImportMode.Merge, false)]
    [InlineData(ImportMode.Overwrite, false)]
    public async Task Import_AfterFirstProgressBatch_CancellationOrRefusedMarkRollsBackEverything(
        ImportMode mode, bool cancel)
    {
        var cover = SeedRichLibraryWithLinkedData();
        using var db = _factory.CreateDbContext();
        db.Database.OpenConnection();
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        var before = LibraryDataSnapshot.Capture(connection);
        var items = Enumerable.Range(1, 201).Select(n => new
        {
            malId = 1000 + n, mediaType = "Manga", statusName = "Reading",
            chapters = new[] { new { chapterNumber = n, isRead = true } }
        });
        await File.WriteAllTextAsync(_tempFile, System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 2, exportedAt = DateTime.UtcNow, items
        }));

        using var cts = new CancellationTokenSource();
        var progress = new Mock<IProgress<ImportProgress>>();
        if (cancel)
        {
            progress.Setup(p => p.Report(It.Is<ImportProgress>(v => v.Stage == ImportStage.Saving && v.Done == 201)))
                .Callback(() => cts.Cancel());
            var import = () => Create().ImportAsync(_tempFile, mode, progress.Object, cts.Token);
            await import.Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER refuse_progress BEFORE INSERT ON ChapterProgress WHEN NEW.ChapterNumber = 201
                BEGIN SELECT RAISE(ABORT, 'refused chapter'); END;
                """);
            var result = await Create().ImportAsync(_tempFile, mode);
            result.IsSuccess.Should().BeFalse();
            result.Kind.Should().Be(ErrorKind.LocalData);
        }
        before.AssertPreserved(connection);
        File.ReadAllBytes(cover).Should().Equal(1, 2, 3, 4);
    }

    [Fact]
    public async Task Merge_MarksKeepFirstDuplicateFlagTimestampAndNewParentId()
    {
        SeedItem(77, MediaType.Manga, statusId: 2);
        await File.WriteAllTextAsync(_tempFile, """
            {"schemaVersion":2,"exportedAt":"2026-10-28T12:00:00Z","items":[
              {"malId":88,"mediaType":"Anime","statusName":"Watching","episodes":[
                {"episodeNumber":4,"isWatched":false},{"episodeNumber":4,"isWatched":true},
                {"episodeNumber":8,"isWatched":true,"watchedAt":"2026-01-01T02:00:00.1234567+03:00"}]},
              {"malId":88,"mediaType":"Manga","statusName":"Reading","chapters":[
                {"chapterNumber":1,"isRead":true,"readAt":"2026-01-02T10:00:00"},
                {"chapterNumber":1,"isRead":false},{"chapterNumber":2,"isRead":false}]}
            ]}
            """);
        var result = await Create().ImportAsync(_tempFile, ImportMode.Merge);
        result.Value!.Imported.Should().Be(2);

        using var db = _factory.CreateDbContext();
        var episodes = db.EpisodeProgress.Include(e => e.LibraryItem).OrderBy(e => e.EpisodeNumber).ToList();
        episodes.Should().HaveCount(2).And.OnlyContain(e => e.LibraryItem!.MalId == 88 && e.LibraryItem.MediaType == MediaType.Anime);
        episodes[0].IsWatched.Should().BeFalse();
        episodes[0].WatchedAt.Should().BeNull();
        episodes[1].IsWatched.Should().BeTrue();
        episodes[1].WatchedAt.Should().Be(new DateTime(2025, 12, 31, 23, 0, 0, DateTimeKind.Utc).AddTicks(1234567));
        var chapters = db.ChapterProgress.Include(c => c.LibraryItem).OrderBy(c => c.ChapterNumber).ToList();
        chapters.Should().HaveCount(2).And.OnlyContain(c => c.LibraryItem!.MalId == 88 && c.LibraryItem.MediaType == MediaType.Manga);
        chapters[0].IsRead.Should().BeTrue();
        chapters[0].ReadAt.Should().Be(new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc));
        chapters[1].IsRead.Should().BeFalse();
        chapters[1].ReadAt.Should().BeNull();
    }

    [Fact]
    public async Task Import_Overwrite_DownloadsCoversOutsideTransaction()
    {
        SeedItem(100, MediaType.Anime, statusId: 1);
        await File.WriteAllTextAsync(_tempFile, """
            {
              "schemaVersion": 2,
              "exportedAt": "2026-10-28T12:00:00Z",
              "items": [
                {
                  "malId": 200,
                  "mediaType": "Anime",
                  "statusName": "Watching",
                  "snapshot": {
                    "title": "Committed Before Cover Download",
                    "genres": "[]",
                    "coverOriginalUrl": "https://cdn.myanimelist.net/images/anime/1/200.jpg"
                  }
                }
              ]
            }
            """);

        var sawCommittedDuringDownload = false;
        var couldWriteDuringDownload = false;
        var handler = new CallbackHttpHandler(async () =>
        {
            await using var concurrentDb = await _factory.CreateDbContextAsync();
            var ids = await concurrentDb.LibraryItems.Select(i => i.MalId).ToListAsync();
            sawCommittedDuringDownload = ids.SequenceEqual([200]);

            // Proves no SQLite write transaction is open while network I/O runs.
            concurrentDb.Settings.Add(new AppSetting { Key = "ConcurrentWriteCheck", Value = "ok" });
            await concurrentDb.SaveChangesAsync();
            couldWriteDuringDownload = true;

            return new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError);
        });

        var coverStore = new CoverStore(
            Mock.Of<IHttpClientFactory>(f => f.CreateClient("covers") == new HttpClient(handler)),
            _paths, NullLogger<CoverStore>.Instance);
        var svc = new ExportService(_factory, coverStore, _paths, NullLogger<ExportService>.Instance);

        var result = await svc.ImportAsync(_tempFile, ImportMode.Overwrite);

        result.IsSuccess.Should().BeTrue("a cover download failure after commit must not fail the import");
        result.Value.Should().Be(new ImportSummary(Imported: 1, Skipped: 0, CoversFailed: 1));
        sawCommittedDuringDownload.Should().BeTrue("the replace transaction must commit before cover downloads start");
        couldWriteDuringDownload.Should().BeTrue("cover downloads must run outside any SQLite write lock");

        using var verify = _factory.CreateDbContext();
        verify.LibraryItems.Single().MalId.Should().Be(200);
    }

    private sealed class CallbackHttpHandler(Func<Task<HttpResponseMessage>> onSend) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            onSend();
    }

    public void Dispose()
    {
        _factory.Dispose();
        _storage.Dispose();
    }
}
