using System.Text.Json.Nodes;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Interfaces;
using AniMan.Infrastructure.Data;
using AniMan.Infrastructure.Services;
using AniMan.Tests.TestDoubles;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AniMan.Tests.Integration;

/// <summary>
/// Frozen at 8b21e78. The SQL contains the migrated SQLite schema and synthetic rows.
/// The JSON is ExportService's v2 export of that library. Never regenerate either
/// fixture from the current model or exporter when adding a new release.
/// </summary>
public class LibraryV051Tests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    [Fact]
    public async Task Migrate_OpensV051LibraryWithPreferences()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True;Pooling=False");
        await connection.OpenAsync();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = await File.ReadAllTextAsync(Fixture("library-v0.5.1.sql"));
            await command.ExecuteNonQueryAsync();
        }

        await using var db = new LibraryDbContext(
            new DbContextOptionsBuilder<LibraryDbContext>().UseSqlite(connection).Options);
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().Be("20261128092318_AlignModelWithDatabase");
        var before = LibraryDataSnapshot.Capture(connection);
        await db.Database.MigrateAsync();
        before.AssertPreserved(connection);

        (await db.Settings.SingleAsync(s => s.Key == "Language")).Value.Should().Be("tr");
        await AssertLibraryAsync(db);
    }

    [Fact]
    public async Task Import_ReadsV051PortableBackupOffline()
    {
        using var factory = new SqliteContextFactory<LibraryDbContext>(o => new LibraryDbContext(o));
        using var storage = new TestStorage();
        var covers = new CoverStore(new StubHttpHandler().Factory(), storage.Paths, NullLogger<CoverStore>.Instance);
        var service = new ExportService(factory, covers, storage.Paths, NullLogger<ExportService>.Instance);

        var result = await service.ImportAsync(Fixture("library-backup-v0.5.1.json"), ImportMode.Overwrite);

        result.IsSuccess.Should().BeTrue(result.Error);
        result.Value.Should().Be(new ImportSummary(Imported: 7, Skipped: 0, CoversFailed: 0));
        await using var db = factory.CreateDbContext();
        await AssertLibraryAsync(db);
    }

    private static async Task AssertLibraryAsync(LibraryDbContext db)
    {
        var items = await db.LibraryItems.AsNoTracking().AsSplitQuery()
            .Include(i => i.Snapshot).Include(i => i.Notes).Include(i => i.StreamingOverrides)
            .Include(i => i.EpisodeProgress).Include(i => i.ChapterProgress).ToListAsync();
        items.Select(i => i.StatusId).Should().BeEquivalentTo(Enumerable.Range(1, 7));

        // Anime and manga can share a MAL id. Local database ids may change on import.
        var anime = items.Single(i => i.MalId == 501 && i.MediaType == MediaType.Anime);
        anime.Snapshot!.Title.Should().Be("Işık Yolu");
        anime.IsFavorite.Should().BeTrue();
        anime.UserRating.Should().Be(8.5m);
        anime.EpisodeProgress.Single(e => e.IsWatched).EpisodeNumber.Should().Be(1);
        anime.Notes.Single(n => n.EpisodeNumber == null).Content.Should().Be("Işık ve gölge");
        anime.Notes.Single(n => n.EpisodeNumber == 1).Content.Should().Be("İlk bölüm · 光");
        anime.StreamingOverrides.Single().Url.Should().Be("https://example.org/series/501");

        var manga = items.Single(i => i.MalId == 501 && i.MediaType == MediaType.Manga);
        manga.Snapshot!.TitleJapanese.Should().Be("冬のノート");
        manga.Snapshot.TotalChapters.Should().BeNull();
        manga.ChapterProgress.Where(c => c.IsRead).Select(c => c.ChapterNumber).Should().BeEquivalentTo([1, 3]);
        manga.Notes.Single(n => n.ChapterNumber == 3).Content.Should().Be("Kar yağdı · 雪");

        var legacy = items.Single(i => i.MalId == 503);
        legacy.Score.Should().Be(9);
        legacy.UserRating.Should().BeNull();
        items.Single(i => i.DeletedAt != null).Notes.Single().Content.Should().Be("Çöp kutusundaki not");
    }

    [Theory]
    [InlineData(ImportMode.Merge)]
    [InlineData(ImportMode.Overwrite)]
    public async Task RepeatedImports_PreserveEveryPortableField(ImportMode mode)
    {
        using var storage = new TestStorage();
        using var factory = new SqliteContextFactory<LibraryDbContext>(o => new LibraryDbContext(o));
        var covers = new CoverStore(new StubHttpHandler().Factory(), storage.Paths, NullLogger<CoverStore>.Instance);
        var service = new ExportService(factory, covers, storage.Paths, NullLogger<ExportService>.Instance);
        var reference = Fixture("library-backup-v0.5.1.json");
        var first = storage.File("first.json");
        var next = storage.File("next.json");

        var seed = await service.ImportAsync(reference, ImportMode.Overwrite);
        seed.IsSuccess.Should().BeTrue(seed.Error);
        (await service.ExportAsync(first)).IsSuccess.Should().BeTrue();
        AssertPortableData(reference, first);

        for (var pass = 0; pass < 2; pass++)
        {
            var result = await service.ImportAsync(first, mode);
            result.IsSuccess.Should().BeTrue(result.Error);
            result.Value.Should().Be(mode == ImportMode.Merge
                ? new ImportSummary(0, 7, 0)
                : new ImportSummary(7, 0, 0));

            await using var db = factory.CreateDbContext();
            await db.Database.OpenConnectionAsync();
            LibraryDataSnapshot.AssertForeignKeys((SqliteConnection)db.Database.GetDbConnection());
            (await service.ExportAsync(next)).IsSuccess.Should().BeTrue();
            AssertPortableData(reference, next);
        }
    }

    // Compare against frozen JSON, not the current DTOs: removing a property must not
    // silently remove it from both sides. Only export time and collection order may vary.
    private static void AssertPortableData(string reference, string exported)
    {
        var expected = ReadPortableData(reference);
        var actual = ReadPortableData(exported);
        actual.Keys.Should().BeEquivalentTo(expected.Keys);
        foreach (var (key, value) in expected)
            Assert.True(JsonNode.DeepEquals(value, actual[key]), $"Changed backup field: {key}");
    }

    private static Dictionary<string, JsonNode?> ReadPortableData(string path)
    {
        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        root.Remove("exportedAt").Should().BeTrue();
        var fields = new Dictionary<string, JsonNode?>();
        foreach (var status in root["statuses"]!.AsArray())
            fields.Add($"status/{status!["name"]}", status);
        foreach (var entry in root["items"]!.AsArray())
        {
            var item = entry!.AsObject();
            var key = $"{item["mediaType"]}/{item["malId"]}";
            fields.Add(key, null); // Duplicate series keys must fail even if both copies are identical.
            foreach (var (name, value) in item)
            {
                if (value is JsonArray children)
                {
                    fields.Add($"{key}/{name}", JsonValue.Create(children.Count));
                    foreach (var child in children)
                    {
                        var target = name switch
                        {
                            "episodes" => $"{child!["episodeNumber"]}",
                            "chapters" => $"{child!["chapterNumber"]}",
                            "notes" => $"{child!["episodeNumber"]}/{child["chapterNumber"]}",
                            "streamingOverrides" => $"{child!["platformName"]}",
                            _ => throw new InvalidDataException(name)
                        };
                        fields.Add($"{key}/{name}/{target}", child);
                    }
                }
                else
                    fields.Add($"{key}/{name}", value);
            }
        }
        fields.Add("schemaVersion", root["schemaVersion"]);
        return fields;
    }
}
