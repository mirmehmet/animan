using AniMan.Core.Domain.Enums;
using AniMan.Core.Domain.Models;
using AniMan.Infrastructure.Data;
using AniMan.Tests.TestDoubles;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AniMan.Tests.Integration;

/// <summary>An app update must never migrate the user's library without a copy of it.</summary>
public sealed class LibraryMigrationBackupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"animan_backup_{Guid.NewGuid():N}");
    private readonly string _dbPath;
    private readonly string _backups;

    public LibraryMigrationBackupTests()
    {
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "library.db");
        _backups = Path.Combine(_dir, "backups");
    }

    private LibraryDbContext Open() => new(new DbContextOptionsBuilder<LibraryDbContext>()
        .UseSqlite(new SqliteConnectionStringBuilder { DataSource = _dbPath, Pooling = false }.ToString())
        .Options);

    /// <summary>A library at the first schema version, with one item: an "older app" database.</summary>
    private async Task CreateOlderLibraryAsync()
    {
        await using var db = Open();
        var first = db.Database.GetMigrations().First();
        await db.GetService<IMigrator>().MigrateAsync(first);
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO LibraryItems (MalId, MediaType, StatusId, IsFavorite, RewatchCount, AddedAt, UpdatedAt) " +
            "VALUES (5114, 'Anime', 1, 0, 0, '2026-01-01', '2026-01-01')");
    }

    [Fact]
    public async Task PendingMigration_CopiesTheLibraryFirst()
    {
        await CreateOlderLibraryAsync();

        await using var db = Open();
        var backup = await LibraryMigrationBackup.BackupIfMigrationsPendingAsync(db, _backups);

        backup.Should().NotBeNull();
        await using var copy = new LibraryDbContextReader(backup!);
        copy.CountItems().Should().Be(1, "the copy holds the user's data as it was before the update");
    }

    [Fact]
    public async Task NoPendingMigration_MakesNoCopy()
    {
        await using (var db = Open())
            await db.Database.MigrateAsync();

        await using var current = Open();
        (await LibraryMigrationBackup.MigrateWithBackupAsync(current, _backups)).Should().BeNull();
        Directory.Exists(_backups).Should().BeFalse();
    }

    [Fact]
    public async Task MissingHistory_WithExistingLibrary_StillMakesACopy()
    {
        await CreateOlderLibraryAsync();
        await using var db = Open();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE __EFMigrationsHistory");

        var backup = await LibraryMigrationBackup.BackupIfMigrationsPendingAsync(db, _backups);

        backup.Should().NotBeNull();
        await using var copy = new LibraryDbContextReader(backup!);
        copy.CountItems().Should().Be(1);
    }

    [Fact]
    public async Task FreshInstall_MakesNoCopy()
    {
        await using var db = Open();
        (await LibraryMigrationBackup.MigrateWithBackupAsync(db, _backups)).Should().BeNull();
        (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        Directory.Exists(_backups).Should().BeFalse();
    }

    [Fact]
    public async Task BlockedBackupDirectory_StopsBeforeMigration()
    {
        await CreateOlderLibraryAsync();
        await File.WriteAllTextAsync(_backups, "blocked");
        await using var db = Open();
        var pending = (await db.Database.GetPendingMigrationsAsync()).ToArray();
        pending.Should().NotBeEmpty();
        var error = await Assert.ThrowsAsync<LibraryUpdateException>(
            () => LibraryMigrationBackup.MigrateWithBackupAsync(db, _backups));
        error.BackupPath.Should().BeNull();
        (await db.Database.GetPendingMigrationsAsync()).Should().Equal(pending);
        db.LibraryItems.Single().MalId.Should().Be(5114);
    }

    [Theory]
    [InlineData("access")]
    [InlineData("corrupt")]
    [InlineData("cancel")]
    public async Task FailedWrite_DiscardsTemporaryCopyAndKeepsVerifiedBackup(string failure)
    {
        await CreateOlderLibraryAsync();
        await using var db = Open();
        var previous = await LibraryMigrationBackup.BackupIfMigrationsPendingAsync(db, _backups);
        var path = Path.Combine(_backups, "new.db");
        using var cancellation = new CancellationTokenSource();

        Task Write(string temporary, CancellationToken token)
        {
            if (failure == "access")
                throw new UnauthorizedAccessException();
            if (failure == "cancel")
            {
                File.Copy(previous!, temporary);
                cancellation.Cancel();
            }
            else
                File.WriteAllText(temporary, "damaged SQLite file");
            return Task.CompletedTask;
        }

        var attempt = () => LibraryMigrationBackup.WriteVerifiedCopyAsync(path, Write, cancellation.Token);
        if (failure == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(attempt);
        else if (failure == "access")
            await Assert.ThrowsAsync<UnauthorizedAccessException>(attempt);
        else
            await Assert.ThrowsAsync<SqliteException>(attempt);

        Directory.GetFiles(_backups).Should().Equal(previous!);
        await using var copy = new LibraryDbContextReader(previous!);
        copy.CountItems().Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedMigration_RestoresEveryFieldInSeparateDatabase(bool diskFull)
    {
        await using var db = Open();
        await db.Database.OpenConnectionAsync();
        var source = (SqliteConnection)db.Database.GetDbConnection();
        await using var command = source.CreateCommand();
        command.CommandText = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "library-v0.5.1.sql"));
        await command.ExecuteNonQueryAsync();
        // Rewind the index-only migration in the private database, keeping all user rows.
        command.CommandText = """
            DROP INDEX IX_LibraryItems_MediaType_DeletedAt;
            DELETE FROM __EFMigrationsHistory WHERE MigrationId = '20261128092318_AlignModelWithDatabase';
            """;
        await command.ExecuteNonQueryAsync();
        var before = LibraryDataSnapshot.Capture(source);

        // TEMP triggers stay out of the backup. Limit SQLite pages rather than filling the disk.
        command.CommandText = diskFull ? """
            PRAGMA max_page_count=1;
            CREATE TEMP TRIGGER fail_update BEFORE INSERT ON main.__EFMigrationsHistory
            BEGIN INSERT INTO Settings (Key, Value) VALUES ('TestFill', zeroblob(1048576)); END;
            """ : """
            CREATE TEMP TRIGGER fail_update BEFORE INSERT ON main.__EFMigrationsHistory
            BEGIN SELECT RAISE(ABORT, 'simulated migration failure'); END;
            """;
        await command.ExecuteNonQueryAsync();

        var error = await Assert.ThrowsAsync<LibraryUpdateException>(
            () => LibraryMigrationBackup.MigrateWithBackupAsync(db, _backups));
        var sqlite = Assert.IsType<SqliteException>(error.InnerException);
        sqlite.SqliteErrorCode.Should().Be(diskFull ? 13 : 19);
        error.BackupPath.Should().NotBeNull();
        before.AssertPreserved(source);

        var recovered = Path.Combine(_dir, "recovered.db");
        File.Copy(error.BackupPath!, recovered);
        await using var restored = new LibraryDbContext(new DbContextOptionsBuilder<LibraryDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder
            {
                DataSource = recovered, Mode = SqliteOpenMode.ReadWrite, Pooling = false
            }.ToString()).Options);
        await restored.Database.OpenConnectionAsync();
        var restoredConnection = (SqliteConnection)restored.Database.GetDbConnection();
        before.AssertPreserved(restoredConnection);
        (await restored.Database.GetPendingMigrationsAsync()).Should().NotBeEmpty();
        await restored.Database.MigrateAsync();
        (await restored.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        before.AssertPreserved(restoredConnection);
    }

    [Fact]
    public async Task SameTimestamp_DoesNotOverwriteTheFirstCopy_AndIncludesWalRows()
    {
        await CreateOlderLibraryAsync();
        await using var db = Open();
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
        var clock = new FakeTimeProvider();
        var first = await LibraryMigrationBackup.BackupIfMigrationsPendingAsync(db, _backups, clock);
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO LibraryItems (MalId, MediaType, StatusId, IsFavorite, RewatchCount, AddedAt, UpdatedAt) " +
            "VALUES (42, 'Manga', 2, 0, 0, '2026-01-01', '2026-01-01')");
        new FileInfo(_dbPath + "-wal").Length.Should().BePositive();
        var second = await LibraryMigrationBackup.BackupIfMigrationsPendingAsync(db, _backups, clock);

        second.Should().NotBe(first);
        Directory.GetFiles(_backups).Should().BeEquivalentTo([first, second]);
        await using var original = new LibraryDbContextReader(first!);
        await using var latest = new LibraryDbContextReader(second!);
        original.CountItems().Should().Be(1);
        latest.CountItems().Should().Be(2);
    }

    [Fact]
    public async Task InvalidCopy_DoesNotReplaceAnyOfTheThreeVerifiedBackups()
    {
        await CreateOlderLibraryAsync();
        await using var db = Open();
        for (var i = 0; i < LibraryMigrationBackup.KeepCount; i++)
            await LibraryMigrationBackup.BackupIfMigrationsPendingAsync(db, _backups);
        var verified = Directory.GetFiles(_backups);
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF; UPDATE LibraryItems SET StatusId=999;");

        var backup = () => LibraryMigrationBackup.BackupIfMigrationsPendingAsync(db, _backups);
        await backup.Should().ThrowAsync<InvalidDataException>();

        Directory.GetFiles(_backups).Should().BeEquivalentTo(verified);
    }

    [Fact]
    public async Task OnlyTheNewestCopiesAreKept()
    {
        await CreateOlderLibraryAsync();
        var time = new FakeTimeProvider();
        var created = new List<string>();

        for (var i = 0; i < LibraryMigrationBackup.KeepCount + 2; i++)
        {
            await using var db = Open();
            var path = await LibraryMigrationBackup.BackupIfMigrationsPendingAsync(db, _backups, time);
            created.Add(path!);
            time.Advance(TimeSpan.FromMinutes(1));
        }

        Directory.GetFiles(_backups).Should().BeEquivalentTo(created.TakeLast(3));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>Reads a backup file without EF, so the check does not depend on its schema version.</summary>
    private sealed class LibraryDbContextReader(string path) : IAsyncDisposable
    {
        private readonly SqliteConnection _connection = Open(path);

        private static SqliteConnection Open(string path)
        {
            var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            c.Open();
            return c;
        }

        public long CountItems()
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM LibraryItems";
            return (long)cmd.ExecuteScalar()!;
        }

        public ValueTask DisposeAsync() => _connection.DisposeAsync();
    }
}
