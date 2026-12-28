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

    public void Dispose()
    {
        _factory.Dispose();
        _storage.Dispose();
    }
}
