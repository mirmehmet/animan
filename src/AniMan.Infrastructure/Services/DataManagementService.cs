using AniMan.Core.Common;
using AniMan.Core.Interfaces;
using AniMan.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AniMan.Infrastructure.Services;

public sealed class DataManagementService(
    IDbContextFactory<LibraryDbContext> libraryFactory,
    IDbContextFactory<CatalogDbContext> catalogFactory,
    StoragePaths storagePaths,
    ILogger<DataManagementService> logger,
    ISettingsService settingsService) : IDataManagementService
{
    // Preferences survive a reset; records about the deleted data (last backup, repair marker, trash hold) do not.
    private static readonly string[] PreservedSettingKeys = [.. SettingKeys.Preferences];

    /// <summary>Matches only AniMan's automatic SQLite recovery copies, never external user exports.</summary>
    private static readonly string[] RecoveryBackupPatterns =
    [
        "library-*-before-update.db",
        "library-*-before-replace.db"
    ];

    public Task<Result<int>> CountRecoveryBackupsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            return Task.FromResult(Result<int>.Success(GetRecoveryBackupFiles().Count));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not count automatic recovery backups in {Path}", storagePaths.BackupsPath);
            return Task.FromResult(Result<int>.Failure("Could not inspect recovery backups.", ErrorKind.LocalData));
        }
    }

    public Task<Result<ResetReport>> ResetAllDataAsync(CancellationToken ct = default) =>
        ResetAllDataAsync(new ResetOptions(), ct);

    public async Task<Result<ResetReport>> ResetAllDataAsync(ResetOptions options, CancellationToken ct = default)
    {
        try
        {
            await using var lib = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            if (lib.Database.IsRelational())
            {
                // All or nothing for the user's own data: a failure part-way must not leave
                // the library emptied but its custom statuses or settings still there.
                await using var tx = await lib.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                await lib.LibraryItems.ExecuteDeleteAsync(ct).ConfigureAwait(false);
                await lib.TrackingStatuses
                    .Where(s => !s.IsDefault)
                    .ExecuteDeleteAsync(ct).ConfigureAwait(false);
                await lib.Settings
                    .Where(s => !PreservedSettingKeys.Contains(s.Key) && !s.Key.StartsWith(SettingKeys.LibrarySortPrefix))
                    .ExecuteDeleteAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
            else
            {
                lib.LibraryItems.RemoveRange(lib.LibraryItems);
                lib.TrackingStatuses.RemoveRange(lib.TrackingStatuses.Where(s => !s.IsDefault));
                lib.Settings.RemoveRange(lib.Settings.Where(s =>
                    !PreservedSettingKeys.Contains(s.Key) && !s.Key.StartsWith(SettingKeys.LibrarySortPrefix)));
                await lib.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            // The catalog cache is cleared under the catalog's write gate, so a background
            // refresh cannot interleave its writes with the reset.
            await CatalogService.RunExclusiveAsync(async () =>
            {
                await using var cat = await catalogFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                if (cat.Database.IsRelational())
                {
                    await using var tx = await cat.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                    await cat.AnimeStreaming.ExecuteDeleteAsync(ct).ConfigureAwait(false);
                    await cat.Episodes.ExecuteDeleteAsync(ct).ConfigureAwait(false);
                    await cat.MediaGenres.ExecuteDeleteAsync(ct).ConfigureAwait(false);
                    await cat.Genres.ExecuteDeleteAsync(ct).ConfigureAwait(false);
                    await cat.Anime.ExecuteDeleteAsync(ct).ConfigureAwait(false);
                    await cat.Manga.ExecuteDeleteAsync(ct).ConfigureAwait(false);
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    cat.AnimeStreaming.RemoveRange(cat.AnimeStreaming);
                    cat.Episodes.RemoveRange(cat.Episodes);
                    cat.MediaGenres.RemoveRange(cat.MediaGenres);
                    cat.Genres.RemoveRange(cat.Genres);
                    cat.Anime.RemoveRange(cat.Anime);
                    cat.Manga.RemoveRange(cat.Manga);
                    await cat.SaveChangesAsync(ct).ConfigureAwait(false);
                }

                CatalogService.ClearCaches();
            }, ct).ConfigureAwait(false);
            settingsService.InvalidateCache();

            var (coversDeleted, coversFailed) = DeleteFilesInDirectory(storagePaths.CoversPath, "cover");
            var (backupsDeleted, backupsFailed, backupsKept) = HandleRecoveryBackups(options.DeleteRecoveryBackups);

            var report = new ResetReport(
                LibraryCleared: true,
                CatalogCleared: true,
                CoversDeleted: coversDeleted,
                CoversFailed: coversFailed,
                RecoveryBackupsRequested: options.DeleteRecoveryBackups,
                RecoveryBackupsDeleted: backupsDeleted,
                RecoveryBackupsFailed: backupsFailed,
                RecoveryBackupsKept: backupsKept);

            logger.LogInformation(
                "Data reset finished: covers {CoversDeleted} deleted / {CoversFailed} failed; recovery backups requested={Requested}, {BackupsDeleted} deleted / {BackupsFailed} failed / {BackupsKept} kept",
                coversDeleted, coversFailed, options.DeleteRecoveryBackups, backupsDeleted, backupsFailed, backupsKept);
            return Result<ResetReport>.Success(report);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Full data reset failed");
            return Result<ResetReport>.Failure("Failed to reset data. Check the log file for details.", ErrorKind.LocalData);
        }
    }

    private (int Deleted, int Failed) DeleteFilesInDirectory(string directory, string label)
    {
        if (!Directory.Exists(directory))
            return (0, 0);

        string[] files;
        try
        {
            files = Directory.GetFiles(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not enumerate {Label} files in {Path} during reset", label, directory);
            return (0, 1);
        }

        var deleted = 0;
        var failed = 0;
        foreach (var file in files)
        {
            try
            {
                File.Delete(file);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed++;
                logger.LogWarning(ex, "Could not delete {Label} file {Path} during reset", label, file);
            }
        }
        return (deleted, failed);
    }

    private (int Deleted, int Failed, int Kept) HandleRecoveryBackups(bool deleteRecoveryBackups)
    {
        List<string> files;
        try
        {
            files = GetRecoveryBackupFiles();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not enumerate automatic recovery backups in {Path} during reset", storagePaths.BackupsPath);
            return deleteRecoveryBackups ? (0, 1, 0) : (0, 0, 0);
        }

        if (!deleteRecoveryBackups)
            return (0, 0, files.Count);

        var deleted = 0;
        var failed = 0;
        foreach (var file in files)
        {
            try
            {
                File.Delete(file);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed++;
                logger.LogWarning(ex, "Could not delete automatic recovery backup {Path} during reset", file);
            }
        }
        return (deleted, failed, failed);
    }

    private List<string> GetRecoveryBackupFiles()
    {
        if (!Directory.Exists(storagePaths.BackupsPath))
            return [];

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pattern in RecoveryBackupPatterns)
        {
            foreach (var file in Directory.GetFiles(storagePaths.BackupsPath, pattern))
                files.Add(file);
        }
        return [.. files];
    }
}
