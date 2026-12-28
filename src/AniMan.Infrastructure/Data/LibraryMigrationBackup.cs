using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AniMan.Infrastructure.Data;

/// <summary>A path is available only if the pre-update copy passed verification.</summary>
public sealed class LibraryUpdateException(string? backupPath, Exception cause)
    : IOException(backupPath is null ? "Library backup failed." : "Library migration failed.", cause)
{
    public string? BackupPath { get; } = backupPath;
}

/// <summary>
/// Verified SQLite recovery copies for schema updates and replace imports.
/// Ordinary launches and fresh installs do not need a pre-update copy.
/// </summary>
public static class LibraryMigrationBackup
{
    /// <summary>Keep separate sets for schema updates and replace imports.</summary>
    public const int KeepCount = 3;

    public static async Task<string?> MigrateWithBackupAsync(
        LibraryDbContext db, string directory, CancellationToken ct = default)
    {
        string? path;
        try
        {
            path = await BackupIfMigrationsPendingAsync(db, directory, ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new LibraryUpdateException(null, ex);
        }

        try
        {
            await db.Database.MigrateAsync(ct).ConfigureAwait(false);
            return path;
        }
        catch (Exception ex) when (path is not null && ex is not OperationCanceledException)
        {
            // Never overwrite the live database automatically after an upgrade failure.
            throw new LibraryUpdateException(path, ex);
        }
    }

    /// <returns>The backup's path, or null when no backup was needed.</returns>
    public static async Task<string?> BackupIfMigrationsPendingAsync(
        LibraryDbContext db, string backupsDirectory, TimeProvider? time = null, CancellationToken ct = default)
    {
        var pending = await db.Database.GetPendingMigrationsAsync(ct).ConfigureAwait(false);
        if (!pending.Any())
            return null;

        var applied = await db.Database.GetAppliedMigrationsAsync(ct).ConfigureAwait(false);
        if (!applied.Any())
        {
            // Missing migration history alone does not prove this is a fresh install.
            var existing = await db.Database.SqlQueryRaw<int>(
                "SELECT 1 AS Value FROM sqlite_schema WHERE type='table' AND name='LibraryItems'")
                .AnyAsync(ct).ConfigureAwait(false);
            if (!existing)
                return null;
        }

        return await CreateAsync(db, backupsDirectory, "update", time ?? TimeProvider.System, ct)
            .ConfigureAwait(false);
    }

    internal static Task<string> BeforeReplaceAsync(
        LibraryDbContext db, string directory, CancellationToken ct) =>
        CreateAsync(db, directory, "replace", TimeProvider.System, ct);

    private static async Task<string> CreateAsync(
        LibraryDbContext db, string directory, string reason, TimeProvider time, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        var stamp = time.GetUtcNow().ToString("yyyyMMdd-HHmmss.fffffff", CultureInfo.InvariantCulture);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var path = Path.Combine(directory, $"library-{stamp}-{suffix}-before-{reason}.db");
        await WriteVerifiedCopyAsync(path, (temporary, token) => CopyAsync(db, temporary, token), ct)
            .ConfigureAwait(false);
        DeleteOldBackups(directory, reason, path);
        return path;
    }

    internal static async Task WriteVerifiedCopyAsync(
        string path, Func<string, CancellationToken, Task> write, CancellationToken ct)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await write(temporary, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            Verify(temporary);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, path);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    private static async Task CopyAsync(LibraryDbContext db, string temporary, CancellationToken ct)
    {
        // SQLite's online backup copies a consistent image including changes still in the
        // WAL file, which a plain file copy of library.db would miss.
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            var source = (SqliteConnection)db.Database.GetDbConnection();
            await using var target = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = temporary, Pooling = false }.ToString());
            await target.OpenAsync(ct).ConfigureAwait(false);
            source.BackupDatabase(target);
            // A WAL source can leave the copy in WAL mode. Make the backup self-contained
            // before reopening it read-only so verification creates no -wal/-shm files.
            using var journal = target.CreateCommand();
            journal.CommandText = "PRAGMA journal_mode=DELETE";
            if (journal.ExecuteScalar() is not "delete")
                throw new InvalidDataException("Could not finalize the recovery copy.");
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    // Reopen the actual file without creating a missing database. An empty SQLite file
    // can pass integrity_check, so also require the library table and valid references.
    private static void Verify(string path)
    {
        using var copy = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        copy.Open();
        using var command = copy.CreateCommand();
        command.CommandText = "PRAGMA integrity_check";
        if (command.ExecuteScalar() is not "ok")
            throw new InvalidDataException("SQLite recovery copy failed integrity_check.");
        command.CommandText = "SELECT COUNT(*) FROM LibraryItems";
        command.ExecuteScalar();
        command.CommandText = "PRAGMA foreign_key_check";
        if (command.ExecuteScalar() is not null)
            throw new InvalidDataException("SQLite recovery copy contains broken references.");
    }

    private static void DeleteOldBackups(string directory, string reason, string current)
    {
        try
        {
            var old = Directory.GetFiles(directory, $"library-*-before-{reason}.db")
                .Where(file => !string.Equals(file, current, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ThenByDescending(Path.GetFileName, StringComparer.Ordinal)
                .Skip(KeepCount - 1);
            foreach (var file in old)
                TryDelete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* retry next backup */ }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort */ }
    }
}
