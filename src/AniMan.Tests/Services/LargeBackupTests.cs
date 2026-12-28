using System.Text;
using System.Text.Json;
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

namespace AniMan.Tests.Services;

public class LargeBackupTests : IDisposable
{
    private readonly TestStorage _storage = new();
    private readonly SqliteContextFactory<LibraryDbContext> _factory = new(o => new LibraryDbContext(o));
    private readonly StoragePaths _paths;
    private readonly string _backupFile;

    public LargeBackupTests()
    {
        _paths = _storage.Paths;
        _backupFile = _storage.File("large-backup.AniMan");
    }

    private ExportService CreateService(
        IDbContextFactory<LibraryDbContext>? factory = null,
        long maxBackupSizeBytes = ExportService.DefaultMaxBackupSizeBytes,
        TimeProvider? time = null)
    {
        var coverStore = new CoverStore(
            new StubHttpHandler().Factory(),
            _paths, NullLogger<CoverStore>.Instance);
        return new ExportService(
            factory ?? _factory, coverStore, _paths, NullLogger<ExportService>.Instance, maxBackupSizeBytes, time);
    }

    private void SeedItems(int count, int episodesPerItem = 2, bool distinctProgress = false)
    {
        using var db = _factory.CreateDbContext();
        var now = new DateTime(2026, 10, 28, 12, 0, 0, DateTimeKind.Utc);
        for (var i = 1; i <= count; i++)
        {
            var item = new LibraryItem
            {
                MalId = i,
                MediaType = i % 2 == 0 ? MediaType.Manga : MediaType.Anime,
                StatusId = i % 2 == 0 ? 2 : 1,
                Score = (i % 10) + 1,
                UserRating = 8.5m,
                AddedAt = now,
                UpdatedAt = now,
                Snapshot = new MediaSnapshot
                {
                    Title = $"Series #{i} — Türkçe ğşçıöü · 日本語",
                    Synopsis = "Synthetic synopsis text for backup round-trip testing.",
                    Genres = """["Action","Drama"]""",
                    SnapshotAt = now
                },
                Notes =
                {
                    new Note { Content = $"Note for item {i}", CreatedAt = now, UpdatedAt = now }
                }
            };

            var offset = distinctProgress ? i : 0;
            if (item.MediaType == MediaType.Anime)
            {
                for (var ep = 1; ep <= episodesPerItem; ep++)
                    item.EpisodeProgress.Add(new EpisodeProgress { EpisodeNumber = offset + ep, IsWatched = true, WatchedAt = now });
            }
            else
            {
                for (var ch = 1; ch <= episodesPerItem; ch++)
                    item.ChapterProgress.Add(new ChapterProgress { ChapterNumber = offset + ch, IsRead = true, ReadAt = now });
            }

            db.LibraryItems.Add(item);
        }
        db.SaveChanges();
    }

    [Fact]
    public async Task ExportAndImport_UnderAtAndOverSizeLimit_EnforceSameLimitAndPreservePreviousGoodExport()
    {
        SeedItems(count: 15, episodesPerItem: 4);
        var clock = new FakeTimeProvider();

        // Measure the exact exported byte size first (fixed clock keeps exportedAt byte length identical).
        var measuredPath = _storage.File("measured.AniMan");
        (await CreateService(time: clock).ExportAsync(measuredPath)).IsSuccess.Should().BeTrue();
        var exactBytes = new FileInfo(measuredPath).Length;
        exactBytes.Should().BeGreaterThan(1024);

        // 1. Under limit (limit = exactBytes + 1): export & import both succeed.
        var underPath = _storage.File("under.AniMan");
        var underService = CreateService(maxBackupSizeBytes: exactBytes + 1, time: clock);
        (await underService.ExportAsync(underPath)).IsSuccess.Should().BeTrue();
        using (var targetFactory = new SqliteContextFactory<LibraryDbContext>(o => new LibraryDbContext(o)))
        {
            var imported = await CreateService(targetFactory, exactBytes + 1, clock).ImportAsync(underPath, ImportMode.Overwrite);
            imported.IsSuccess.Should().BeTrue();
            imported.Value!.Imported.Should().Be(15);
        }

        // 2. Exactly at limit (limit = exactBytes): export & import both succeed.
        var exactPath = _storage.File("exact.AniMan");
        var exactService = CreateService(maxBackupSizeBytes: exactBytes, time: clock);
        var exactExport = await exactService.ExportAsync(exactPath);
        exactExport.IsSuccess.Should().BeTrue("a backup whose size equals the exact limit must succeed");
        new FileInfo(exactPath).Length.Should().Be(exactBytes);
        using (var targetFactory = new SqliteContextFactory<LibraryDbContext>(o => new LibraryDbContext(o)))
        {
            var imported = await CreateService(targetFactory, exactBytes, clock).ImportAsync(exactPath, ImportMode.Overwrite);
            imported.IsSuccess.Should().BeTrue();
            imported.Value!.Imported.Should().Be(15);
        }

        // 3. Over limit (limit = exactBytes - 1): export fails, previous good file stays intact, import also rejects.
        var previousBytes = await File.ReadAllBytesAsync(exactPath);
        using (var db = _factory.CreateDbContext())
        {
            var lastBackup = db.Settings.Find(SettingKeys.LastBackupAt)!;
            lastBackup.Value = "2026-01-01T00:00:00.0000000Z";
            db.SaveChanges();
        }

        var overService = CreateService(maxBackupSizeBytes: exactBytes - 1, time: clock);
        var failedExport = await overService.ExportAsync(exactPath);

        failedExport.IsSuccess.Should().BeFalse();
        failedExport.Kind.Should().Be(ErrorKind.BackupTooLarge);
        (await File.ReadAllBytesAsync(exactPath)).Should().Equal(previousBytes, "a failed export must not overwrite the previous good backup");
        Directory.GetFiles(_storage.Root, "*.tmp").Should().BeEmpty("temp files must be cleaned up on failure");
        using (var db = _factory.CreateDbContext())
            db.Settings.Find(SettingKeys.LastBackupAt)!.Value.Should().Be("2026-01-01T00:00:00.0000000Z");

        (await overService.InspectBackupAsync(exactPath)).Kind.Should().Be(ErrorKind.BackupTooLarge);
        (await overService.ImportAsync(exactPath, ImportMode.Overwrite)).Kind.Should().Be(ErrorKind.BackupTooLarge);
    }

    [Fact]
    public async Task Import_RealFileOverOld50MbLimit_StreamsAndRestoresSuccessfully()
    {
        // Build a real, valid JSON backup larger than the old 50 MiB cap (~53 MB) using Utf8JsonWriter.
        const int itemCount = 530;
        var longNote = new string('A', 100_000); // ~100 KB per item -> ~52 MB total
        await using (var fs = new FileStream(_backupFile, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024))
        await using (var writer = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", 2);
            writer.WriteString("exportedAt", "2026-10-28T12:00:00Z");
            writer.WritePropertyName("statuses");
            writer.WriteStartArray();
            writer.WriteEndArray();
            writer.WritePropertyName("items");
            writer.WriteStartArray();
            for (var i = 1; i <= itemCount; i++)
            {
                writer.WriteStartObject();
                writer.WriteNumber("malId", i);
                writer.WriteString("mediaType", "Anime");
                writer.WriteString("statusName", "Watching");
                writer.WritePropertyName("snapshot");
                writer.WriteStartObject();
                writer.WriteString("title", $"Large Series {i}");
                writer.WriteString("genres", "[]");
                writer.WriteString("snapshotAt", "2026-10-28T12:00:00Z");
                writer.WriteEndObject();
                writer.WritePropertyName("notes");
                writer.WriteStartArray();
                writer.WriteStartObject();
                writer.WriteString("content", longNote);
                writer.WriteString("createdAt", "2026-10-28T12:00:00Z");
                writer.WriteString("updatedAt", "2026-10-28T12:00:00Z");
                writer.WriteEndObject();
                writer.WriteEndArray();
                writer.WriteEndObject();
                if (writer.BytesPending >= 64 * 1024)
                    await writer.FlushAsync();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            await writer.FlushAsync();
        }

        new FileInfo(_backupFile).Length.Should().BeGreaterThan(50L * 1024 * 1024, "must exceed the legacy 50 MB ceiling");

        var svc = CreateService();
        var inspectProgress = new RecordingProgress<ImportProgress>();
        var inspected = await svc.InspectBackupAsync(_backupFile, inspectProgress);

        inspected.IsSuccess.Should().BeTrue(inspected.Error);
        using var review = inspected.Value!;
        review.ValidCount.Should().Be(itemCount);
        review.Errors.Should().BeEmpty();
        inspectProgress.Reports.Should().NotBeEmpty();
        inspectProgress.Reports.Select(r => r.Fraction).Should().BeInAscendingOrder();
        inspectProgress.Reports.Last().Fraction.Should().Be(1.0);

        var importProgress = new RecordingProgress<ImportProgress>();
        var imported = await svc.ImportAsync(review, ImportMode.Overwrite, importProgress);

        imported.IsSuccess.Should().BeTrue(imported.Error);
        imported.Value.Should().Be(new ImportSummary(Imported: itemCount, Skipped: 0, CoversFailed: 0));
        importProgress.Reports.Select(r => r.Fraction).Should().BeInAscendingOrder();
        importProgress.Reports.Last().Fraction.Should().Be(1.0);

        using var verify = _factory.CreateDbContext();
        verify.LibraryItems.Count().Should().Be(itemCount);
        verify.Notes.Count().Should().Be(itemCount);
    }

    [Fact]
    public async Task Export_VerificationFailure_PreservesPreviousGoodExportAndCleansTempFiles()
    {
        SeedItems(count: 3, episodesPerItem: 1);
        var svc = CreateService();

        (await svc.ExportAsync(_backupFile)).IsSuccess.Should().BeTrue();
        var goodBytes = await File.ReadAllBytesAsync(_backupFile);
        string previousTimestamp;
        using (var db = _factory.CreateDbContext())
        {
            previousTimestamp = db.Settings.Find(SettingKeys.LastBackupAt)!.Value;
            // Insert an invalid episode number (0) directly via SQL so the backup verifier rejects the written temp file.
            var itemId = db.LibraryItems.OrderBy(i => i.Id).First().Id;
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO EpisodeProgress (LibraryItemId, EpisodeNumber, IsWatched) VALUES ({0}, 0, 1)", itemId);
        }

        var secondExport = await svc.ExportAsync(_backupFile);

        secondExport.IsSuccess.Should().BeFalse();
        secondExport.Kind.Should().Be(ErrorKind.ExportFailed);
        (await File.ReadAllBytesAsync(_backupFile)).Should().Equal(goodBytes, "previous verified export must not be replaced");
        Directory.GetFiles(_storage.Root, "*.tmp").Should().BeEmpty();
        using (var verify = _factory.CreateDbContext())
            verify.Settings.Find(SettingKeys.LastBackupAt)!.Value.Should().Be(previousTimestamp);
    }

    [Fact]
    public async Task Export_CancelledMidWrite_PreservesPreviousGoodExportAndCleansTempFiles()
    {
        SeedItems(count: 250, episodesPerItem: 1);
        var svc = CreateService();

        (await svc.ExportAsync(_backupFile)).IsSuccess.Should().BeTrue();
        var goodBytes = await File.ReadAllBytesAsync(_backupFile);

        using var cts = new CancellationTokenSource();
        var progress = new CallbackProgress<ExportProgress>(p =>
        {
            if (p.Stage == ExportStage.Writing && p.Done >= 1)
                cts.Cancel();
        });

        var act = () => svc.ExportAsync(_backupFile, progress, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await File.ReadAllBytesAsync(_backupFile)).Should().Equal(goodBytes);
        Directory.GetFiles(_storage.Root, "*.tmp").Should().BeEmpty();
    }

    [Fact]
    public async Task LargeLibrary_RoundTripRestoresEveryTitleWithItsNotesAndProgress()
    {
        // Cross both the export page and import batch boundaries, including a partial last batch.
        const int count = 1_001;
        SeedItems(count, distinctProgress: true);
        var exported = await CreateService().ExportAsync(_backupFile);
        exported.IsSuccess.Should().BeTrue(exported.Error);

        using var target = new SqliteContextFactory<LibraryDbContext>(o => new LibraryDbContext(o));
        var imported = await CreateService(target).ImportAsync(_backupFile, ImportMode.Overwrite);
        imported.IsSuccess.Should().BeTrue(imported.Error);
        imported.Value.Should().Be(new ImportSummary(count, 0, 0));

        await using var db = target.CreateDbContext();
        var items = await db.LibraryItems.AsNoTracking().AsSplitQuery()
            .Include(i => i.Snapshot).Include(i => i.Notes)
            .Include(i => i.EpisodeProgress).Include(i => i.ChapterProgress)
            .OrderBy(i => i.MalId).ToListAsync();
        items.Should().HaveCount(count);
        for (var id = 1; id <= count; id++)
        {
            var item = items[id - 1];
            item.MalId.Should().Be(id);
            item.Snapshot!.Title.Should().Be($"Series #{id} — Türkçe ğşçıöü · 日本語");
            item.Notes.Should().ContainSingle().Which.Content.Should().Be($"Note for item {id}");
            item.UserRating.Should().Be(8.5m);
            if (id % 2 == 0)
            {
                item.MediaType.Should().Be(MediaType.Manga);
                item.EpisodeProgress.Should().BeEmpty();
                item.ChapterProgress.Should().OnlyContain(p => p.IsRead);
                item.ChapterProgress.Select(p => p.ChapterNumber).Should().BeEquivalentTo(new[] { id + 1, id + 2 });
            }
            else
            {
                item.MediaType.Should().Be(MediaType.Anime);
                item.ChapterProgress.Should().BeEmpty();
                item.EpisodeProgress.Should().OnlyContain(p => p.IsWatched);
                item.EpisodeProgress.Select(p => p.EpisodeNumber).Should().BeEquivalentTo(new[] { id + 1, id + 2 });
            }
        }
    }

    [Fact]
    public async Task Export_ReportsWritingAndVerifyingProgressInOrder_AndResultImportsCleanly()
    {
        SeedItems(count: 260, episodesPerItem: 2);
        var svc = CreateService();
        var progress = new RecordingProgress<ExportProgress>();

        var result = await svc.ExportAsync(_backupFile, progress);

        result.IsSuccess.Should().BeTrue();
        progress.Reports.Should().NotBeEmpty();
        progress.Reports.First().Stage.Should().Be(ExportStage.Writing);
        progress.Reports.Last().Stage.Should().Be(ExportStage.Verifying);
        progress.Reports.Select(r => r.Stage).Should().BeInAscendingOrder();
        progress.Reports.Select(r => r.Fraction).Should().BeInAscendingOrder();
        progress.Reports.Last().Fraction.Should().Be(1.0);

        using var targetFactory = new SqliteContextFactory<LibraryDbContext>(o => new LibraryDbContext(o));
        var imported = await CreateService(targetFactory).ImportAsync(_backupFile, ImportMode.Overwrite);

        imported.IsSuccess.Should().BeTrue();
        imported.Value!.Imported.Should().Be(260);
        using var verify = targetFactory.CreateDbContext();
        verify.LibraryItems.Count().Should().Be(260);
        verify.Notes.Count().Should().Be(260);
        (verify.EpisodeProgress.Count() + verify.ChapterProgress.Count()).Should().Be(520);
    }

    [Fact]
    public async Task StreamingReader_TinyChunkBuffer_HandlesUtf8BomReversePropsAndTrailingGarbage()
    {
        // v0.5.1 fixture contains Turkish & Japanese characters that split across 64-byte boundaries.
        var v051Fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "library-backup-v0.5.1.json");
        var v051Result = await ExportService.ReadBackupAsync(
            v051Fixture, initialBufferSize: 64, ct: CancellationToken.None);

        v051Result.IsSuccess.Should().BeTrue(v051Result.Error);
        using (var validation = v051Result.Value!)
        {
            validation.ValidCount.Should().Be(7);
            validation.Errors.Should().BeEmpty();
            validation.Items.Should().Contain(i => i.Item.Snapshot!.Title == "Işık Yolu" && i.Item.Snapshot.TitleJapanese == "光の道");
        }

        // UTF-8 BOM + unknown nested property + items before schemaVersion/exportedAt.
        var reversedJson = """
            {
              "extraFutureSection": { "nested": [1, 2, { "text": "skip me without buffering all items" }] },
              "items": [
                { "malId": 42, "mediaType": "Anime", "statusName": "Watching", "snapshot": { "title": "Türkçe Başlık ğşçıöüİ", "genres": "[]" } }
              ],
              "exportedAt": "2026-10-28T12:00:00Z",
              "schemaVersion": 2
            }
            """;
        await File.WriteAllTextAsync(_backupFile, reversedJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var reversedResult = await ExportService.ReadBackupAsync(
            _backupFile, initialBufferSize: 64, ct: CancellationToken.None);
        reversedResult.IsSuccess.Should().BeTrue(reversedResult.Error);
        using (var validation = reversedResult.Value!)
        {
            validation.ValidCount.Should().Be(1);
            validation.Items.Single().Item.Snapshot!.Title.Should().Be("Türkçe Başlık ğşçıöüİ");
        }

        // Trailing garbage after root object must be rejected.
        await File.WriteAllTextAsync(_backupFile, reversedJson + " trailing");
        var trailingAct = () => ExportService.ReadBackupAsync(_backupFile, initialBufferSize: 64, ct: CancellationToken.None);
        await trailingAct.Should().ThrowAsync<JsonException>();
    }

    [Fact]
    public async Task StagedValidation_SpillsToDiskWhenThresholdExceeded_AndCleansUpOnDisposeOrFailure()
    {
        var stagingDir = _storage.File("staging");
        await File.WriteAllTextAsync(_backupFile, """
            {
              "schemaVersion": 2,
              "exportedAt": "2026-10-28T12:00:00Z",
              "items": [
                { "malId": 1, "mediaType": "Anime", "snapshot": { "title": "One", "genres": "[]" } },
                { "malId": 2, "mediaType": "Anime", "snapshot": { "title": "Two", "genres": "[]" } },
                { "malId": 3, "mediaType": "Anime", "snapshot": { "title": "Three", "genres": "[]" } },
                { "malId": 4, "mediaType": "Anime", "snapshot": { "title": "Four", "genres": "[]" } },
                { "malId": 5, "mediaType": "Anime", "snapshot": { "title": "Five", "genres": "[]" } }
              ]
            }
            """);

        var read = await ExportService.ReadBackupAsync(
            _backupFile,
            inMemoryItemLimit: 2, stagingDirectory: stagingDir, ct: CancellationToken.None);
        read.IsSuccess.Should().BeTrue();

        using (var validation = read.Value!)
        {
            validation.IsSpilledToDisk.Should().BeTrue();
            Directory.GetFiles(stagingDir, "*.tmp").Should().ContainSingle();
            validation.EnumerateItems().Select(x => x.Item.MalId).Should().Equal(1, 2, 3, 4, 5);
        }

        Directory.GetFiles(stagingDir).Should().BeEmpty("disposing BackupValidation must remove its staged temp file");

        // Truncated after spill threshold: temp file must be cleaned up immediately on error.
        await File.WriteAllTextAsync(_backupFile, """
            {
              "schemaVersion": 2,
              "exportedAt": "2026-10-28T12:00:00Z",
              "items": [
                { "malId": 1, "mediaType": "Anime" },
                { "malId": 2, "mediaType": "Anime" },
                { "malId": 3, "mediaType": "Anime" },
                { "malId": 4, "mediaType": "Ani
            """);

        var truncatedAct = () => ExportService.ReadBackupAsync(
            _backupFile,
            inMemoryItemLimit: 2, stagingDirectory: stagingDir, ct: CancellationToken.None);
        await truncatedAct.Should().ThrowAsync<JsonException>();
        Directory.GetFiles(stagingDir).Should().BeEmpty("failed reads must clean up any spilled temp file");
    }

    [Fact]
    public async Task BatchedImport_PreservesSingleTransactionAtomicityWhenLaterBatchFails()
    {
        SeedItems(count: 1, episodesPerItem: 2);
        using var beforeDb = _factory.CreateDbContext();
        beforeDb.Database.OpenConnection();
        var before = LibraryDataSnapshot.Capture((SqliteConnection)beforeDb.Database.GetDbConnection());

        // Write 240 items (> ImportBatchSize = 200) so batch 1 flushes before batch 2 hits the trigger.
        await using (var fs = File.Create(_backupFile))
        await using (var writer = new Utf8JsonWriter(fs))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", 2);
            writer.WriteString("exportedAt", "2026-10-28T12:00:00Z");
            writer.WritePropertyName("items");
            writer.WriteStartArray();
            for (var i = 1001; i <= 1240; i++)
            {
                writer.WriteStartObject();
                writer.WriteNumber("malId", i);
                writer.WriteString("mediaType", "Anime");
                writer.WriteString("statusName", "Watching");
                writer.WritePropertyName("snapshot");
                writer.WriteStartObject();
                writer.WriteString("title", $"Batch Item {i}");
                writer.WriteString("genres", "[]");
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER test_refuse_batch2 BEFORE INSERT ON LibraryItems WHEN NEW.MalId = 1230 " +
                "BEGIN SELECT RAISE(ABORT, 'simulated second-batch failure'); END;");
        }

        var result = await CreateService().ImportAsync(_backupFile, ImportMode.Overwrite);

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().Be(ErrorKind.LocalData);
        using var afterDb = _factory.CreateDbContext();
        afterDb.Database.OpenConnection();
        before.AssertPreserved((SqliteConnection)afterDb.Database.GetDbConnection());
    }

    private sealed class RecordingProgress<T> : IProgress<T>
    {
        private readonly object _gate = new();
        public List<T> Reports { get; } = [];
        public void Report(T value) { lock (_gate) Reports.Add(value); }
    }

    private sealed class CallbackProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    public void Dispose()
    {
        _factory.Dispose();
        _storage.Dispose();
    }
}
