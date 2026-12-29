using System.Text.Json.Nodes;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;
using AniMan.Infrastructure;
using AniMan.Infrastructure.Data;
using AniMan.Infrastructure.Services;
using AniMan.Tests.Integration;
using AniMan.Tests.TestDoubles;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using AniMan.Core.Common;

namespace AniMan.Tests.Services;

public class ExportServiceTests : IDisposable
{
    [Fact]
    public void ConflictPreviewAndImport_UseFirstProgressAndLastNonblankNote()
    {
        var dto = new LibraryItemDto
        {
            StatusName = "Watching",
            Episodes = [new(1, false, null), new(1, true, null), new(2, true, null)],
            Notes = [new(1, null, "old", default, default), new(1, null, "new", default, default),
                new(1, null, " ", default, default)],
            StreamingOverrides = [new("Unsafe", "file:///local", default), new("Label", null, default)]
        };

        var preview = BackupItemMapper.Describe(dto, MediaType.Anime);
        var item = BackupItemMapper.ToEntity(dto, MediaType.Anime, new() { ["Watching"] = 1 });

        preview.ProgressCount.Should().Be(1);
        preview.NoteCount.Should().Be(1);
        item.EpisodeProgress.Single(e => e.IsWatched).EpisodeNumber.Should().Be(2);
        item.Notes.Should().ContainSingle().Which.Content.Should().Be("new");
        item.StreamingOverrides.Should().ContainSingle().Which.PlatformName.Should().Be("Label");
    }

    private readonly TestStorage _storage = new();
    private readonly string _tempFile;
    private readonly SqliteContextFactory<LibraryDbContext> _factory;
    private readonly StoragePaths _paths;

    public ExportServiceTests()
    {
        _factory = new SqliteContextFactory<LibraryDbContext>(opts => new LibraryDbContext(opts));

        _paths = _storage.Paths;

        _tempFile = _storage.File("backup.json");
    }

    private ExportService Create()
    {
        var coverStore = new CoverStore(
            new StubHttpHandler().Factory(),
            _paths, NullLogger<CoverStore>.Instance);

        return new ExportService(_factory, coverStore, _paths, NullLogger<ExportService>.Instance);
    }

    private LibraryDbContext CreateDb() => _factory.CreateDbContext();

    private void SeedItem(int malId, MediaType type, int statusId, int? score, string title)
    {
        using var db = CreateDb();
        var item = new LibraryItem
        {
            MalId = malId, MediaType = type, StatusId = statusId, Score = score,
            IsFavorite = true, RewatchCount = 2,
            AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            Snapshot = new MediaSnapshot { Title = title, TotalEpisodes = 12, Genres = """["Action"]""", SnapshotAt = DateTime.UtcNow },
            EpisodeProgress = { new EpisodeProgress { EpisodeNumber = 1, IsWatched = true, WatchedAt = DateTime.UtcNow } },
            Notes = { new Note { Content = "note", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow } }
        };
        db.LibraryItems.Add(item);
        db.SaveChanges();
    }

    [Fact]
    public async Task Export_WritesTimestampsAsUtc()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Original");

        (await Create().ExportAsync(_tempFile)).IsSuccess.Should().BeTrue();

        var root = JsonNode.Parse(await File.ReadAllTextAsync(_tempFile))!;
        ((string)root["items"]![0]!["addedAt"]!).Should().EndWith("Z", "the file states that its times are UTC");
    }

    [Fact]
    public async Task Import_TimestampWithOffset_IsStoredAsTheSameInstantInUtc()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Original");
        var svc = Create();
        (await svc.ExportAsync(_tempFile)).IsSuccess.Should().BeTrue();

        var root = JsonNode.Parse(await File.ReadAllTextAsync(_tempFile))!;
        root["items"]![0]!["episodes"]![0]!["watchedAt"] = "2026-03-01T15:00:00+03:00"; // 12:00 UTC
        root["items"]![0]!["addedAt"] = "2026-03-01T12:00:00"; // no marker: older backups were UTC
        await File.WriteAllTextAsync(_tempFile, root.ToJsonString());

        (await svc.ImportAsync(_tempFile, ImportMode.Overwrite)).IsSuccess.Should().BeTrue();

        using var verify = CreateDb();
        var item = verify.LibraryItems.Include(i => i.EpisodeProgress).Single();
        item.EpisodeProgress.Single().WatchedAt.Should().Be(new DateTime(2026, 3, 1, 12, 0, 0));
        item.AddedAt.Should().Be(new DateTime(2026, 3, 1, 12, 0, 0));
    }

    [Fact]
    public async Task Import_NameListsWithNullEntries_AreCleaned()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Original");
        var svc = Create();
        (await svc.ExportAsync(_tempFile)).IsSuccess.Should().BeTrue();

        var root = JsonNode.Parse(await File.ReadAllTextAsync(_tempFile))!;
        root["items"]![0]!["snapshot"]!["genres"] = """["Action", null, " "]""";
        root["items"]![0]!["snapshot"]!["themes"] = """["Gore", null]""";
        await File.WriteAllTextAsync(_tempFile, root.ToJsonString());

        (await svc.ImportAsync(_tempFile, ImportMode.Overwrite)).IsSuccess.Should().BeTrue();

        using var verify = CreateDb();
        var snap = verify.Snapshots.Single();
        snap.Genres.Should().Be("""["Action"]""");
        snap.Themes.Should().Be("""["Gore"]""");
    }

    [Fact]
    public async Task Export_ThenImport_Overwrite_RestoresData()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Original");
        var svc = Create();

        (await svc.ExportAsync(_tempFile)).IsSuccess.Should().BeTrue();
        File.Exists(_tempFile).Should().BeTrue();

        // Wipe the library, then import.
        using (var db = CreateDb())
        {
            db.LibraryItems.RemoveRange(db.LibraryItems);
            db.SaveChanges();
        }

        var result = await svc.ImportAsync(_tempFile, ImportMode.Overwrite);

        result.IsSuccess.Should().BeTrue();
        using var verify = CreateDb();
        var item = verify.LibraryItems
            .Include(i => i.Snapshot).Include(i => i.EpisodeProgress).Include(i => i.Notes).Include(i => i.Status)
            .Single();
        item.MalId.Should().Be(100);
        item.Score.Should().Be(8);
        item.IsFavorite.Should().BeTrue();
        item.Status!.Name.Should().Be("Watching");
        item.Snapshot!.Title.Should().Be("Original");
        item.EpisodeProgress.Should().ContainSingle().Which.IsWatched.Should().BeTrue();
        item.Notes.Should().ContainSingle().Which.Content.Should().Be("note");
    }

    [Fact]
    public async Task Export_OmitsCoverLocalPathFromBackupJson()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Privacy Check");
        using (var db = CreateDb())
        {
            var snap = db.Snapshots.Single();
            snap.CoverLocalPath = @"C:\Users\SecretUsername\AppData\Roaming\AniMan\covers\100_anime.jpg";
            snap.CoverOriginalUrl = "https://cdn.myanimelist.net/images/anime/1/100.jpg";
            db.SaveChanges();
        }

        var result = await Create().ExportAsync(_tempFile);

        result.IsSuccess.Should().BeTrue();
        var rawJson = await File.ReadAllTextAsync(_tempFile);
        rawJson.Should().NotContain("SecretUsername");
        var root = JsonNode.Parse(rawJson)!;
        root["items"]![0]!["snapshot"]!["coverLocalPath"].Should().BeNull();
    }

    [Fact]
    public async Task Import_FiltersUnsafeStreamingOverrideUrls()
    {
        await File.WriteAllTextAsync(_tempFile, """
        {
          "schemaVersion": 1,
          "exportedAt": "2026-10-28T12:00:00Z",
          "statuses": [],
          "items": [
            {
              "malId": 100,
              "mediaType": "Anime",
              "statusName": "Watching",
              "snapshot": {
                "title": "URL Sanitization",
                "coverOriginalUrl": "file:///C:/Windows/win.ini",
                "genres": "[]",
                "snapshotAt": "2026-10-28T12:00:00Z"
              },
              "streamingOverrides": [
                { "platformName": "MaliciousJs", "url": "javascript:alert(1)" },
                { "platformName": "MaliciousFile", "url": "file:///C:/Windows/System32/calc.exe" },
                { "platformName": "Netflix", "url": null },
                { "platformName": "Crunchyroll", "url": "https://www.crunchyroll.com/watch/123" }
              ]
            }
          ]
        }
        """);

        var result = await Create().ImportAsync(_tempFile, ImportMode.Overwrite);

        result.IsSuccess.Should().BeTrue();
        using var verify = CreateDb();
        var item = verify.LibraryItems
            .Include(i => i.Snapshot)
            .Include(i => i.StreamingOverrides)
            .Single();

        item.Snapshot!.CoverOriginalUrl.Should().BeNull();
        item.StreamingOverrides.Should().NotContain(o => o.PlatformName == "MaliciousJs");
        item.StreamingOverrides.Should().NotContain(o => o.PlatformName == "MaliciousFile");
        item.StreamingOverrides.Should().Contain(o => o.PlatformName == "Netflix" && o.Url == null);
        item.StreamingOverrides.Should().Contain(o =>
            o.PlatformName == "Crunchyroll" && o.Url == "https://www.crunchyroll.com/watch/123");
    }

    [Fact]
    public async Task Import_RandomJsonInOverwriteMode_RejectsAndPreservesExistingLibrary()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Do Not Wipe Me");
        await File.WriteAllTextAsync(_tempFile, """{"hello":"world"}""");

        var result = await Create().ImportAsync(_tempFile, ImportMode.Overwrite);

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().Be(ErrorKind.BackupInvalid);
        using var verify = CreateDb();
        verify.LibraryItems.Should().ContainSingle(i => i.MalId == 100);
    }

    [Fact]
    public async Task ReadBackup_CountsRowsSeparately_AndKeepsLegacyItemsWithWarnings()
    {
        await File.WriteAllTextAsync(_tempFile, """
            {"schemaVersion":1,"exportedAt":"2026-10-28T12:00:00","items":[
              {"malId":1,"mediaType":"Anime","startedAt":"2025-01-01","completedAt":"2024-12-31"},
              {"malId":1,"mediaType":" anime "},
              {"malId":1,"mediaType":"Manga","snapshot":{"title":"Book"}},
              {"malId":2,"mediaType":"Anime","episodes":[{"episodeNumber":0}]},
              {"malId":3,"mediaType":"Manga","chapters":[{"chapterNumber":-1}]},
              {"malId":4,"mediaType":"Manga","completedAt":"2025-02-30"},
              {"malId":5,"mediaType":"Anime","addedAt":"bad"},
              null
            ]}
            """);

        var result = await ExportService.ReadBackupAsync(_tempFile, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        var review = result.Value!;
        review.Items.Select(i => i.Type).Should().Equal(MediaType.Anime, MediaType.Manga);
        review.Errors.Select(e => e.Row).Should().Equal(4, 5, 6, 7, 8);
        review.DuplicateRows.Should().Equal(2);
        review.MissingMetadataRows.Should().Equal(1);
        review.DateOrderWarnings.Should().Equal(1);
        using var verify = CreateDb();
        verify.LibraryItems.Should().BeEmpty();
    }

    [Fact]
    public async Task Import_Merge_UsesOnlyValidatedRows_EvenIfFileChangesBeforeSaving()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Keep me");
        await File.WriteAllTextAsync(_tempFile, """
            {"schemaVersion":2,"exportedAt":"2026-10-28T12:00:00Z","items":[
              {"malId":2,"mediaType":"Anime","episodes":[{"episodeNumber":1,"watchedAt":"bad"}]},
              {"malId":2,"mediaType":"Anime"},
              {"malId":2,"mediaType":"Anime"},
              {"malId":3,"mediaType":"Unknown"}
            ]}
            """);
        var progress = new Mock<IProgress<ImportProgress>>();
        progress.Setup(p => p.Report(It.Is<ImportProgress>(v => v.Stage == ImportStage.Saving)))
            .Callback(() => File.WriteAllText(_tempFile, "{}"));

        var result = await Create().ImportAsync(_tempFile, ImportMode.Merge, progress.Object);

        File.ReadAllText(_tempFile).Should().Be("{}");
        result.IsSuccess.Should().BeTrue();
        result.Value!.Imported.Should().Be(1);
        result.Value.Skipped.Should().Be(3);
        using var verify = CreateDb();
        verify.LibraryItems.Select(i => i.MalId).Should().BeEquivalentTo([100, 2]);
        verify.LibraryItems.Include(i => i.Notes).Single(i => i.MalId == 100).Notes.Single().Content.Should().Be("note");
    }

    [Fact]
    public async Task Import_EmptyItemsInOverwriteMode_RefusesToWipeNonEmptyLibrary()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Protected");
        await File.WriteAllTextAsync(
            _tempFile,
            """{"schemaVersion":1,"exportedAt":"2026-10-28T12:00:00Z","statuses":[],"items":[]}""");

        var result = await Create().ImportAsync(_tempFile, ImportMode.Overwrite);

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().Be(ErrorKind.BackupEmptyOverwrite);
        using var verify = CreateDb();
        verify.LibraryItems.Should().ContainSingle(i => i.MalId == 100);
    }

    [Fact]
    public async Task Import_BackupFromNewerVersion_IsRejectedAsTooNew_AndLibraryIsUntouched()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Keep Me");
        await File.WriteAllTextAsync(
            _tempFile,
            """{"schemaVersion":999,"exportedAt":"2026-10-28T12:00:00Z","statuses":[],"items":[]}""");

        var result = await Create().ImportAsync(_tempFile, ImportMode.Overwrite);

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().Be(ErrorKind.BackupTooNew, "the file is fine — the app is just older than it");
        using var verify = CreateDb();
        verify.LibraryItems.Should().ContainSingle(i => i.MalId == 100);
    }

    [Fact]
    public async Task Import_Merge_DeduplicatesRepeatedBackupItems()
    {
        await File.WriteAllTextAsync(_tempFile, """
        {
          "schemaVersion": 1,
          "exportedAt": "2026-10-28T12:00:00Z",
          "statuses": [],
          "items": [
            { "malId": 100, "mediaType": "Anime", "statusName": "Watching", "snapshot": { "title": "First", "genres": "[]", "snapshotAt": "2026-10-28T12:00:00Z" } },
            { "malId": 100, "mediaType": "Anime", "statusName": "Completed", "snapshot": { "title": "Duplicate", "genres": "[]", "snapshotAt": "2026-10-28T12:00:00Z" } }
          ]
        }
        """);

        var result = await Create().ImportAsync(_tempFile, ImportMode.Merge);

        result.IsSuccess.Should().BeTrue();
        using var verify = CreateDb();
        verify.LibraryItems.Should().ContainSingle(i => i.MalId == 100);
    }

    [Fact]
    public async Task Import_Overwrite_SweepsUnreferencedOrphanCovers()
    {
        var keptCover = Path.Combine(_paths.CoversPath, "100_anime.jpg");
        var orphanCover = Path.Combine(_paths.CoversPath, "999_anime.jpg");
        await File.WriteAllBytesAsync(keptCover, [1, 2, 3]);
        await File.WriteAllBytesAsync(orphanCover, [4, 5, 6]);

        await File.WriteAllTextAsync(_tempFile, """
        {
          "schemaVersion": 1,
          "exportedAt": "2026-10-28T12:00:00Z",
          "statuses": [],
          "items": [
            { "malId": 100, "mediaType": "Anime", "statusName": "Watching", "snapshot": { "title": "First", "genres": "[]", "snapshotAt": "2026-10-28T12:00:00Z" } }
          ]
        }
        """);

        var result = await Create().ImportAsync(_tempFile, ImportMode.Overwrite);

        result.IsSuccess.Should().BeTrue();
        File.Exists(keptCover).Should().BeTrue();
        File.Exists(orphanCover).Should().BeFalse("unreferenced cover files are swept after Overwrite");
    }

    [Fact]
    public async Task Import_Merge_KeepsExistingItemUnchanged()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Original");
        var svc = Create();
        await svc.ExportAsync(_tempFile);

        // Mutate the existing item; merge must NOT overwrite it.
        using (var db = CreateDb())
        {
            var item = db.LibraryItems.Single();
            item.Score = 3;
            db.SaveChanges();
        }

        var result = await svc.ImportAsync(_tempFile, ImportMode.Merge);

        result.IsSuccess.Should().BeTrue();
        using var verify = CreateDb();
        verify.LibraryItems.Should().ContainSingle()
            .Which.Score.Should().Be(3); // unchanged, not reverted to 8
    }

    [Fact]
    public async Task Import_Merge_AddsMissingItem()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Original");
        var svc = Create();
        await svc.ExportAsync(_tempFile);

        // Add a second, different item; merge should leave it and add back the backed-up one if absent.
        using (var db = CreateDb())
        {
            db.LibraryItems.RemoveRange(db.LibraryItems); // remove malId 100
            db.LibraryItems.Add(new LibraryItem
            {
                MalId = 200, MediaType = MediaType.Manga, StatusId = 2,
                AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.SaveChanges();
        }

        var result = await svc.ImportAsync(_tempFile, ImportMode.Merge);

        result.IsSuccess.Should().BeTrue();
        using var verify = CreateDb();
        verify.LibraryItems.Select(i => i.MalId).Should().BeEquivalentTo([100, 200]);
    }

    [Fact]
    public async Task Import_Merge_WithoutExplicitChoice_PreservesLocallyTrashedItemAndItsNotes()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Original");
        var svc = Create();
        await svc.ExportAsync(_tempFile);

        // Update local item with newer data and move it to Trash.
        var deletedAt = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
        using (var db = CreateDb())
        {
            var item = db.LibraryItems
                .Include(i => i.Notes)
                .Include(i => i.EpisodeProgress)
                .Single(i => i.MalId == 100);
            item.Score = 10;
            item.DeletedAt = deletedAt;
            item.Notes.Single().Content = "Newer local note in trash";
            item.EpisodeProgress.Add(new EpisodeProgress { EpisodeNumber = 2, IsWatched = true, WatchedAt = deletedAt });
            db.SaveChanges();
        }

        var result = await svc.ImportAsync(_tempFile, ImportMode.Merge);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(new ImportSummary(Imported: 0, Skipped: 1, CoversFailed: 0, Restored: 0));
        using var verify = CreateDb();
        var preserved = verify.LibraryItems
            .Include(i => i.Notes)
            .Include(i => i.EpisodeProgress)
            .Single(i => i.MalId == 100);
        preserved.DeletedAt.Should().Be(deletedAt);
        preserved.Score.Should().Be(10);
        preserved.Notes.Single().Content.Should().Be("Newer local note in trash");
        preserved.EpisodeProgress.Should().HaveCount(2);
    }

    [Fact]
    public async Task Import_Overwrite_ReplacesAllItems()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Original");
        var svc = Create();
        await svc.ExportAsync(_tempFile);

        using (var db = CreateDb())
        {
            db.LibraryItems.RemoveRange(db.LibraryItems);
            db.LibraryItems.Add(new LibraryItem
            {
                MalId = 999, MediaType = MediaType.Anime, StatusId = 1,
                AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.SaveChanges();
        }

        var result = await svc.ImportAsync(_tempFile, ImportMode.Overwrite);

        result.IsSuccess.Should().BeTrue();
        using var verify = CreateDb();
        verify.LibraryItems.Select(i => i.MalId).Should().BeEquivalentTo([100]); // 999 gone
    }

    [Fact]
    public async Task Export_ThenImport_PreservesSnapshotStatusAndStudio()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Original");
        using (var db = CreateDb())
        {
            var snap = db.Snapshots.Single();
            snap.Status = "Finished Airing";
            snap.Studio = "MAPPA";
            db.SaveChanges();
        }

        var svc = Create();
        await svc.ExportAsync(_tempFile);

        var result = await svc.ImportAsync(_tempFile, ImportMode.Overwrite);

        result.IsSuccess.Should().BeTrue();
        using var verify = CreateDb();
        var imported = verify.LibraryItems.Include(i => i.Snapshot).Single().Snapshot!;
        imported.Status.Should().Be("Finished Airing");
        imported.Studio.Should().Be("MAPPA");
    }

    [Fact]
    public async Task Export_ThenImport_PreservesUserRatingAndTrashState()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Rated");
        SeedItem(200, MediaType.Anime, 1, null, "Trashed");
        using (var db = CreateDb())
        {
            var rated = db.LibraryItems.Single(i => i.MalId == 100);
            rated.UserRating = 7.5m;

            var trashed = db.LibraryItems.Single(i => i.MalId == 200);
            trashed.DeletedAt = DateTime.UtcNow;

            db.SaveChanges();
        }

        var svc = Create();
        await svc.ExportAsync(_tempFile);

        var result = await svc.ImportAsync(_tempFile, ImportMode.Overwrite);

        result.IsSuccess.Should().BeTrue();
        using var verify = CreateDb();
        verify.LibraryItems.Single(i => i.MalId == 100).UserRating.Should().Be(7.5m);
        verify.LibraryItems.Single(i => i.MalId == 200).DeletedAt.Should().NotBeNull(
            "trashed items must stay trashed after a backup round-trip");
    }

    [Fact]
    public async Task Export_WritesLastBackupAtSetting()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Original");
        var svc = Create();

        await svc.ExportAsync(_tempFile);

        using var verify = CreateDb();
        verify.Settings.Find("LastBackupAt").Should().NotBeNull();
    }

    // ── AM-129: validation and export failure paths ──────────────────────────

    [Fact]
    public async Task Import_FileOverTheSizeLimit_IsRejectedBeforeReading_AndLibraryIsUntouched()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Keep me");
        await using (var big = File.Create(_tempFile))
            big.SetLength(ExportService.DefaultMaxBackupSizeBytes + 1); // just over 256 MB, contents never read

        var result = await Create().ImportAsync(_tempFile, ImportMode.Overwrite);

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().Be(ErrorKind.BackupTooLarge);
        using var verify = CreateDb();
        verify.LibraryItems.Single().MalId.Should().Be(100);
    }

    [Theory]
    [InlineData("{ \"schemaVersion\": 2, \"items\": [ ")]                // cut off mid-file
    [InlineData("""{ "schemaVersion": 2, "items": [] }""")]                    // no exportedAt
    [InlineData("""{ "schemaVersion": 0, "exportedAt": "2026-11-28T00:00:00Z", "items": [] }""")]
    [InlineData("null")]
    public async Task Import_MalformedOrIncompleteFile_IsInvalid_AndLibraryIsUntouched(string json)
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Keep me");
        await File.WriteAllTextAsync(_tempFile, json);

        var result = await Create().ImportAsync(_tempFile, ImportMode.Overwrite);

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().Be(ErrorKind.BackupInvalid);
        using var verify = CreateDb();
        var kept = verify.LibraryItems.Include(i => i.Snapshot).Single();
        (kept.MalId, kept.Snapshot!.Title).Should().Be((100, "Keep me"), "nothing was replaced");
    }

    [Fact]
    public async Task Export_ToAnUnwritablePath_FailsCleanly_WithoutTouchingLastBackup()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Original");
        var target = _storage.File("taken");
        Directory.CreateDirectory(target); // a folder where the file should go: the final move fails

        var result = await Create().ExportAsync(target);

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().Be(ErrorKind.ExportFailed);
        Directory.GetFiles(_storage.Root, "*.tmp").Should().BeEmpty("the half-written file is cleaned up");
        using var verify = CreateDb();
        verify.Settings.Find("LastBackupAt").Should().BeNull("no backup was made");
    }

    [Fact]
    public async Task Export_Cancelled_Throws_AndLeavesNoFiles()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Original");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => Create().ExportAsync(_tempFile, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        File.Exists(_tempFile).Should().BeFalse();
        Directory.GetFiles(_storage.Root, "*.tmp").Should().BeEmpty();
    }

    [Fact]
    public async Task Import_MissingFile_ReturnsFailure()
    {
        var result = await Create().ImportAsync("does_not_exist.json", ImportMode.Merge);

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Contain("not found");
    }

    [Fact]
    public async Task Import_CoverFileOnDisk_RepointsCoverLocalPathToThisMachine()
    {
        // The backup carries a stale absolute path from another machine; the cover
        // file itself still exists locally under the canonical name.
        var localCover = Path.Combine(_paths.CoversPath, "100_anime.jpg");
        await File.WriteAllBytesAsync(localCover, [1, 2, 3]);

        SeedItem(100, MediaType.Anime, 1, 8, "Original");
        using (var db = CreateDb())
        {
            var snap = db.Snapshots.Single();
            snap.CoverLocalPath = @"C:\Users\someone-else\AppData\Roaming\AniMan\covers\100_anime.jpg";
            db.SaveChanges();
        }

        var svc = Create();
        await svc.ExportAsync(_tempFile);

        var result = await svc.ImportAsync(_tempFile, ImportMode.Overwrite);

        result.IsSuccess.Should().BeTrue();
        using var verify = CreateDb();
        verify.LibraryItems.Include(i => i.Snapshot).Single()
            .Snapshot!.CoverLocalPath.Should().Be(localCover);
    }

    [Fact]
    public async Task Import_CoverMissingAndDownloadFails_LeavesCoverNull()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Original");
        using (var db = CreateDb())
        {
            var snap = db.Snapshots.Single();
            snap.CoverLocalPath = @"C:\stale\path\100_anime.jpg";
            snap.CoverOriginalUrl = "http://localhost:1/unreachable.jpg";
            db.SaveChanges();
        }

        var svc = Create();
        await svc.ExportAsync(_tempFile);

        var result = await svc.ImportAsync(_tempFile, ImportMode.Overwrite);

        result.IsSuccess.Should().BeTrue("a failed cover download must never fail the import");
        using var verify = CreateDb();
        verify.LibraryItems.Include(i => i.Snapshot).Single()
            .Snapshot!.CoverLocalPath.Should().BeNull();
    }

    [Fact]
    public async Task Import_CoverUrlOutsideTheKnownCdns_IsKeptButNeverDownloaded()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Trusted");
        SeedItem(200, MediaType.Anime, 1, 8, "Untrusted");
        using (var db = CreateDb())
        {
            var snaps = db.Snapshots.Include(s => s.LibraryItem).ToList();
            snaps.Single(s => s.LibraryItem!.MalId == 100).CoverOriginalUrl = "https://cdn.myanimelist.net/images/anime/1/100.jpg";
            snaps.Single(s => s.LibraryItem!.MalId == 200).CoverOriginalUrl = "https://tracker.example/cover.jpg";
            db.SaveChanges();
        }
        await Create().ExportAsync(_tempFile);

        var handler = new RecordingJpegHandler();
        var coverStore = new CoverStore(
            Mock.Of<IHttpClientFactory>(f => f.CreateClient("covers") == new HttpClient(handler)),
            _paths, NullLogger<CoverStore>.Instance);
        var svc = new ExportService(_factory, coverStore, _paths, NullLogger<ExportService>.Instance);

        var result = await svc.ImportAsync(_tempFile, ImportMode.Overwrite);

        result.Value!.CoversFailed.Should().Be(1, "the skipped cover is reported like a failed one");
        handler.Hosts.Should().Equal("cdn.myanimelist.net");
        using var verify = CreateDb();
        var untrusted = verify.LibraryItems.Include(i => i.Snapshot).Single(i => i.MalId == 200).Snapshot!;
        untrusted.CoverLocalPath.Should().BeNull();
        untrusted.CoverOriginalUrl.Should().Be("https://tracker.example/cover.jpg",
            "the backup's data is kept as it was, only the download is refused");
        verify.LibraryItems.Include(i => i.Snapshot).Single(i => i.MalId == 100)
            .Snapshot!.CoverLocalPath.Should().NotBeNull();
    }

    private sealed class RecordingJpegHandler : HttpMessageHandler
    {
        public List<string> Hosts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Hosts) Hosts.Add(request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xE0])
            });
        }
    }

    // ── Backward compatibility: backups from earlier releases ─────────────────

    /// <summary>Offline cover store: imports try to download covers, tests must not hit the network.</summary>
    private ExportService CreateOffline()
    {
        var offline = new HttpClient(new OfflineHandler());
        var coverStore = new CoverStore(
            Mock.Of<IHttpClientFactory>(f => f.CreateClient("covers") == offline),
            _paths, NullLogger<CoverStore>.Instance);
        return new ExportService(_factory, coverStore, _paths, NullLogger<ExportService>.Instance);
    }

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("offline test");
    }

    private static string FixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    [Fact]
    public async Task Import_FrozenV1Backup_RestoresEveryUserFieldAndMarksSnapshotsLegacy()
    {
        var result = await CreateOffline().ImportAsync(FixturePath("library-backup-v1.json"), ImportMode.Overwrite);

        result.IsSuccess.Should().BeTrue(result.Error);
        using var db = CreateDb();
        var items = db.LibraryItems
            .Include(i => i.Snapshot).Include(i => i.Status)
            .Include(i => i.EpisodeProgress).Include(i => i.ChapterProgress)
            .Include(i => i.Notes).Include(i => i.StreamingOverrides)
            .OrderBy(i => i.MalId)
            .ToList();
        items.Should().HaveCount(2);

        var manga = items[0];
        manga.MalId.Should().Be(2);
        manga.MediaType.Should().Be(MediaType.Manga);
        manga.Status!.Name.Should().Be("Reading");
        manga.DeletedAt.Should().Be(new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc), "trash state survives");
        manga.ChapterProgress.Should().HaveCount(2).And.OnlyContain(c => c.IsRead);
        manga.Snapshot!.Title.Should().Be("Berserk");

        var anime = items[1];
        anime.MalId.Should().Be(16498);
        anime.Status!.Name.Should().Be("Completed");
        anime.Score.Should().Be(9);
        anime.UserRating.Should().Be(8.5m);
        anime.IsFavorite.Should().BeTrue();
        anime.RewatchCount.Should().Be(1);
        anime.LastRewatchDate.Should().Be(new DateOnly(2026, 6, 1));
        anime.StartedAt.Should().Be(new DateOnly(2026, 1, 3));
        anime.CompletedAt.Should().Be(new DateOnly(2026, 2, 14));
        anime.EpisodeProgress.Should().HaveCount(3);
        anime.EpisodeProgress.Count(e => e.IsWatched).Should().Be(2);
        anime.Notes.Should().HaveCount(2);
        anime.Notes.Single(n => n.EpisodeNumber is null).Content.Should().Be("Rewatch before the final season.");
        anime.StreamingOverrides.Single().PlatformName.Should().Be("Netflix");
        anime.Snapshot!.Title.Should().Be("Shingeki no Kyojin");
        anime.Snapshot.TitleJapanese.Should().Be("進撃の巨人");
        anime.Snapshot.Genres.Should().Contain("Award Winning");
        anime.Snapshot.StreamingPlatforms.Should().Contain("Crunchyroll");

        // v1 has no extended metadata: it must arrive empty and marked for the backfill.
        items.Should().AllSatisfy(i =>
        {
            i.Snapshot!.DataVersion.Should().Be(Core.Domain.MediaDataVersion.Legacy);
            i.Snapshot.TitleEnglish.Should().BeNull();
            i.Snapshot.Themes.Should().BeNull();
            i.Snapshot.DurationMinutes.Should().BeNull();
        });
    }

    /// <summary>
    /// AM-123: a frozen file written by v0.4.x's exporter (schema v2): a custom status, a
    /// trashed item, episode/chapter notes, an override, extended metadata, an AniList
    /// partial date and all three data versions. Every later version must still import it.
    /// </summary>
    [Fact]
    public async Task Import_FrozenV2Backup_RestoresEveryField()
    {
        var result = await CreateOffline().ImportAsync(FixturePath("library-backup-v2.json"), ImportMode.Overwrite);

        result.IsSuccess.Should().BeTrue(result.Error);
        using var db = CreateDb();
        var items = db.LibraryItems
            .Include(i => i.Snapshot).Include(i => i.Status)
            .Include(i => i.EpisodeProgress).Include(i => i.ChapterProgress)
            .Include(i => i.Notes).Include(i => i.StreamingOverrides)
            .OrderBy(i => i.MalId)
            .ToList();
        items.Select(i => i.MalId).Should().Equal(2, 5114, 16498);

        var aot = items[2];
        aot.Status!.Name.Should().Be("Completed");
        (aot.Score, aot.UserRating, aot.IsFavorite, aot.RewatchCount).Should().Be((9, 8.5m, true, 1));
        aot.LastRewatchDate.Should().Be(new DateOnly(2026, 6, 1));
        aot.StartedAt.Should().Be(new DateOnly(2026, 1, 3));
        aot.CompletedAt.Should().Be(new DateOnly(2026, 2, 14));
        aot.AddedAt.Should().Be(new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc));
        aot.UpdatedAt.Should().Be(new DateTime(2026, 6, 1, 21, 15, 0, DateTimeKind.Utc));
        aot.DeletedAt.Should().BeNull();
        aot.EpisodeProgress.OrderBy(e => e.EpisodeNumber).Select(e => (e.EpisodeNumber, e.IsWatched))
            .Should().Equal((1, true), (2, true), (3, false));
        aot.EpisodeProgress.Single(e => e.EpisodeNumber == 2).WatchedAt
            .Should().Be(new DateTime(2026, 1, 3, 20, 30, 0, DateTimeKind.Utc));
        aot.Notes.Single(n => n.EpisodeNumber is null).Content.Should().Be("Rewatch before the final season.");
        aot.Notes.Single(n => n.EpisodeNumber == 1).Content.Should().Be("That opening.");
        var netflix = aot.StreamingOverrides.Single();
        (netflix.PlatformName, netflix.Url).Should().Be(("Netflix", "https://www.netflix.com/title/70299043"));

        var snap = aot.Snapshot!;
        snap.Title.Should().Be("Shingeki no Kyojin");
        snap.TitleJapanese.Should().Be("進撃の巨人");
        snap.TitleEnglish.Should().Be("Attack on Titan");
        (snap.Type, snap.Status, snap.Studio, snap.TotalEpisodes).Should().Be(("TV", "Finished Airing", "Wit Studio", 25));
        (snap.AiringStart, snap.AiringEnd, snap.Season, snap.Year).Should().Be(("2013-04-07", "2013-09-29", "spring", 2013));
        snap.MalScore.Should().Be(8.55);
        snap.Genres.Should().Be("""["Action","Award Winning","Drama","Suspense"]""");
        snap.Themes.Should().Be("""["Gore","Military","Survival"]""");
        snap.Demographics.Should().Be("""["Shounen"]""");
        (snap.DurationMinutes, snap.AgeRating, snap.Source).Should().Be((24, "R - 17+ (violence & profanity)", "Manga"));
        snap.CoverOriginalUrl.Should().Be("https://cdn.myanimelist.net/images/anime/10/47347l.jpg");
        snap.StreamingPlatforms.Should().Contain("GR751KNZY");
        snap.DataVersion.Should().Be(Core.Domain.MediaDataVersion.Current);

        var berserk = items[0];
        berserk.MediaType.Should().Be(MediaType.Manga);
        berserk.Status!.Name.Should().Be("Reading");
        berserk.ChapterProgress.Select(c => c.ChapterNumber).Should().BeEquivalentTo([1, 2]);
        berserk.Notes.Single().ChapterNumber.Should().Be(2);
        berserk.Snapshot!.AiringStart.Should().Be("1989-08", "an AniList month-only date stays partial");
        berserk.Snapshot.Authors.Should().Be("""["Miura, Kentarou","Studio Gaga"]""");
        berserk.Snapshot.DataVersion.Should().Be(Core.Domain.MediaDataVersion.Partial, "fallback data is completed later");

        var fma = items[1];
        fma.Status!.Name.Should().Be("Rewatching");
        fma.Status.IsDefault.Should().BeFalse();
        fma.Status.Color.Should().Be("#8B5CF6");
        fma.DeletedAt.Should().Be(new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc), "trash state survives");
        fma.Snapshot!.DataVersion.Should().Be(Core.Domain.MediaDataVersion.Legacy);
    }

    [Fact]
    public async Task Export_ThenImport_V2_PreservesExtendedMetadata()
    {
        using (var db = CreateDb())
        {
            db.LibraryItems.Add(new LibraryItem
            {
                MalId = 16498, MediaType = MediaType.Anime, StatusId = 3,
                AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                Snapshot = new MediaSnapshot
                {
                    Title = "Shingeki no Kyojin", Genres = """["Action"]""", SnapshotAt = DateTime.UtcNow,
                    TitleEnglish = "Attack on Titan",
                    Themes = """["Gore","Military","Survival"]""",
                    Demographics = """["Shounen"]""",
                    DurationMinutes = 24,
                    AgeRating = "R - 17+ (violence & profanity)",
                    Source = "Manga",
                    DataVersion = Core.Domain.MediaDataVersion.Current
                }
            });
            db.SaveChanges();
        }

        var svc = CreateOffline();
        (await svc.ExportAsync(_tempFile)).IsSuccess.Should().BeTrue();
        JsonNode.Parse(File.ReadAllText(_tempFile))!["schemaVersion"]!.GetValue<int>().Should().Be(2);

        (await svc.ImportAsync(_tempFile, ImportMode.Overwrite)).IsSuccess.Should().BeTrue();

        using var verify = CreateDb();
        var snap = verify.Snapshots.Single();
        snap.TitleEnglish.Should().Be("Attack on Titan");
        snap.Themes.Should().Be("""["Gore","Military","Survival"]""");
        snap.Demographics.Should().Be("""["Shounen"]""");
        snap.DurationMinutes.Should().Be(24);
        snap.AgeRating.Should().Be("R - 17+ (violence & profanity)");
        snap.Source.Should().Be("Manga");
        snap.DataVersion.Should().Be(Core.Domain.MediaDataVersion.Current);
    }

    [Fact]
    public async Task Import_DamagedExtendedField_DropsOnlyThatFieldAndKeepsTheItem()
    {
        var json = File.ReadAllText(FixturePath("library-backup-v1.json"));
        var root = JsonNode.Parse(json)!;
        root["schemaVersion"] = 2;
        var snapshot = root["items"]![0]!["snapshot"]!;
        snapshot["themes"] = "not a json array";
        snapshot["titleEnglish"] = "Attack on Titan";
        snapshot["dataVersion"] = 99; // unknown future generation
        File.WriteAllText(_tempFile, root.ToJsonString());

        (await CreateOffline().ImportAsync(_tempFile, ImportMode.Overwrite)).IsSuccess.Should().BeTrue();

        using var verify = CreateDb();
        var snap = verify.Snapshots.Single(s => s.Title == "Shingeki no Kyojin");
        snap.Themes.Should().BeNull("an unparseable list is dropped rather than stored");
        snap.TitleEnglish.Should().Be("Attack on Titan");
        snap.DataVersion.Should().Be(Core.Domain.MediaDataVersion.Legacy, "unknown versions are re-filled, not trusted");
    }

    // ── Progress and summary ──────────────────────────────────────────────────

    /// <summary>Synchronous recorder; Progress&lt;T&gt; would post reports asynchronously.</summary>
    private sealed class RecordingProgress : IProgress<ImportProgress>
    {
        private readonly object _gate = new();
        public List<ImportProgress> Reports { get; } = [];
        public void Report(ImportProgress value) { lock (_gate) Reports.Add(value); }
    }

    [Fact]
    public async Task Import_ReportsProgressInStageOrder_NeverBackwards_EndingAtComplete()
    {
        var progress = new RecordingProgress();

        var result = await CreateOffline().ImportAsync(
            FixturePath("library-backup-v1.json"), ImportMode.Overwrite, progress);

        result.IsSuccess.Should().BeTrue();
        var reports = progress.Reports;
        reports.Should().NotBeEmpty();
        reports.First().Stage.Should().Be(ImportStage.Reading);
        reports.Select(r => r.Stage).Should().BeInAscendingOrder();
        reports.Select(r => r.Fraction).Should().BeInAscendingOrder("the bar must never step back");
        reports.Last().Fraction.Should().Be(1);

        // Both fixture items have a remote cover and none is on disk, so both are attempted.
        var lastCover = reports.Last(r => r.Stage == ImportStage.DownloadingCovers);
        lastCover.Done.Should().Be(2);
        lastCover.Total.Should().Be(2);
    }

    [Fact]
    public async Task Import_Summary_CountsImportedItemsAndFailedCovers()
    {
        var result = await CreateOffline().ImportAsync(FixturePath("library-backup-v1.json"), ImportMode.Overwrite);

        result.Value.Should().Be(new ImportSummary(Imported: 2, Skipped: 0, CoversFailed: 2));
    }

    [Fact]
    public async Task Import_MergeSameBackupTwice_SecondRunSkipsEverything()
    {
        var svc = CreateOffline();
        await svc.ImportAsync(FixturePath("library-backup-v1.json"), ImportMode.Merge);

        var second = await svc.ImportAsync(FixturePath("library-backup-v1.json"), ImportMode.Merge);

        // The anime is already active; the manga is already in the local Trash.
        second.Value.Should().Be(new ImportSummary(Imported: 0, Skipped: 2, CoversFailed: 0));
        using var db = CreateDb();
        db.LibraryItems.Should().HaveCount(2);
    }

    [Fact]
    public async Task InspectBackup_DoesNotTouchLibrary_AndImportReviewReusesValidatedRows()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Before Replace");
        await File.WriteAllTextAsync(_tempFile, """
            {
              "schemaVersion": 2,
              "exportedAt": "2026-10-28T12:00:00Z",
              "items": [
                { "malId": 200, "mediaType": "Manga", "statusName": "Reading", "snapshot": { "title": "Validated Manga", "genres": "[]" } }
              ]
            }
            """);

        var svc = Create();
        var inspected = await svc.InspectBackupAsync(_tempFile);

        inspected.IsSuccess.Should().BeTrue();
        var review = inspected.Value!;
        review.ValidCount.Should().Be(1);
        review.Errors.Should().BeEmpty();
        review.CanReplace.Should().BeTrue();

        using (var midDb = CreateDb())
            midDb.LibraryItems.Single().MalId.Should().Be(100, "InspectBackupAsync must never change the library");

        // Replace file on disk with garbage after inspection; importing the review must still use validated rows.
        await File.WriteAllTextAsync(_tempFile, "not json anymore");
        var imported = await svc.ImportAsync(review, ImportMode.Overwrite);

        imported.IsSuccess.Should().BeTrue();
        imported.Value.Should().Be(new ImportSummary(Imported: 1, Skipped: 0, CoversFailed: 0));
        using var afterDb = CreateDb();
        afterDb.LibraryItems.Include(i => i.Snapshot).Single().Snapshot!.Title.Should().Be("Validated Manga");
    }

    [Fact]
    public async Task Import_ForeignBackupReview_IsRejectedWithoutTouchingLibrary()
    {
        SeedItem(100, MediaType.Anime, 1, 8, "Keep Me");
        var foreignReview = new BackupReview(validCount: 1, errors: []);

        var result = await Create().ImportAsync(foreignReview, ImportMode.Overwrite);

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().Be(ErrorKind.BackupInvalid);
        using var verify = CreateDb();
        verify.LibraryItems.Single().MalId.Should().Be(100);
    }

    [Fact]
    public async Task InspectBackup_UnusableFiles_ReturnExpectedErrorKinds()
    {
        var svc = Create();

        (await svc.InspectBackupAsync(_storage.File("missing.AniMan"))).Kind.Should().Be(ErrorKind.BackupInvalid);

        await File.WriteAllTextAsync(_tempFile, "{ truncated");
        (await svc.InspectBackupAsync(_tempFile)).Kind.Should().Be(ErrorKind.BackupInvalid);

        await File.WriteAllTextAsync(_tempFile, """{"schemaVersion":99,"exportedAt":"2026-10-28T12:00:00Z","items":[]}""");
        (await svc.InspectBackupAsync(_tempFile)).Kind.Should().Be(ErrorKind.BackupTooNew);

        await using (var big = File.Create(_tempFile))
            big.SetLength(ExportService.DefaultMaxBackupSizeBytes + 1);
        (await svc.InspectBackupAsync(_tempFile)).Kind.Should().Be(ErrorKind.BackupTooLarge);
    }

    public void Dispose()
    {
        _factory.Dispose();
        _storage.Dispose();
    }
}

public class ImportMediaTypeParsingTests
{
    [Theory]
    [InlineData("Anime", MediaType.Anime)]
    [InlineData("manga", MediaType.Manga)]
    [InlineData(" ANIME ", MediaType.Anime)]
    public void TryParseMediaType_AcceptsTheNamesBackupsAreWrittenWith(string value, MediaType expected)
    {
        ExportService.TryParseMediaType(value, out var parsed).Should().BeTrue();
        parsed.Should().Be(expected);
    }

    [Theory]
    [InlineData("7")]
    [InlineData("-1")]
    [InlineData("0")]
    [InlineData("Novel")]
    [InlineData("")]
    [InlineData(null)]
    public void TryParseMediaType_RejectsNumbersAndUnknownNames(string? value) =>
        ExportService.TryParseMediaType(value, out _).Should().BeFalse();
}
