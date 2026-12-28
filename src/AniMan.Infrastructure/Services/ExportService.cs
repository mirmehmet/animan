using System.Collections.Concurrent;
using System.Text.Json;
using AniMan.Core.Common;
using AniMan.Core.Domain;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;
using AniMan.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace AniMan.Infrastructure.Services;

public sealed class ExportService(
    IDbContextFactory<LibraryDbContext> libraryFactory,
    CoverStore coverStore,
    StoragePaths paths,
    ILogger<ExportService> logger) : IExportService
{
    // v2 (extended snapshot metadata) only adds optional fields: v1 files import unchanged.
    internal const int CurrentSchemaVersion = 2;
    private const long MaxBackupSizeBytes = 50L * 1024 * 1024; // 50 MB

    /// <summary>
    /// "Anime" or "Manga" (any case), as every AniMan version wrote it. <c>Enum.TryParse</c>
    /// alone also took "7" or "-1" and produced a media type that does not exist (AM-043).
    /// </summary>
    internal static bool TryParseMediaType(string? value, out MediaType mediaType)
    {
        foreach (var candidate in Enum.GetValues<MediaType>())
        {
            if (string.Equals(candidate.ToString(), value?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                mediaType = candidate;
                return true;
            }
        }

        mediaType = default;
        return false;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new UtcDateTimeConverter() }
    };

    public async Task<Result> ExportAsync(string filePath, CancellationToken ct = default)
    {
        var tmpPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

            var statuses = await db.TrackingStatuses.AsNoTracking()
                .OrderBy(s => s.Id)
                .Select(s => new StatusDto(s.Name, s.IsDefault, s.DisplayOrder, s.Color))
                .ToListAsync(ct).ConfigureAwait(false);

            // Split: six collections in one JOIN would repeat every row once per combination
            // of progress rows, notes and overrides.
            var items = await db.LibraryItems.AsNoTracking()
                .AsSplitQuery()
                .Include(i => i.Status)
                .Include(i => i.Snapshot)
                .Include(i => i.EpisodeProgress)
                .Include(i => i.ChapterProgress)
                .Include(i => i.Notes)
                .Include(i => i.StreamingOverrides)
                .ToListAsync(ct).ConfigureAwait(false);

            var backup = new LibraryBackup<LibraryItemDto>
            {
                SchemaVersion = CurrentSchemaVersion,
                ExportedAt = DateTime.UtcNow,
                Statuses = statuses,
                Items = items.Select(ToDto).ToList()
            };

            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            await using (var stream = File.Create(tmpPath))
                await JsonSerializer.SerializeAsync(stream, backup, JsonOptions, ct).ConfigureAwait(false);

            File.Move(tmpPath, filePath, overwrite: true);

            await UpsertSettingAsync(db, SettingKeys.LastBackupAt, backup.ExportedAt.ToString("O"), ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            logger.LogInformation("Exported {Count} library items to {Path}", backup.Items.Count, filePath);
            return Result.Success();
        }
        catch (OperationCanceledException)
        {
            TryDeleteTempFile(tmpPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteTempFile(tmpPath);
            logger.LogError(ex, "Export to {Path} failed", filePath);
            return Result.Failure("Export failed. Check the log file for details.", ErrorKind.ExportFailed);
        }
    }

    // Share of the progress bar each phase ends at. Saving is a single fast transaction;
    // cover downloads are network-bound and take the rest.
    private const double ReadEndsAt = 0.05;
    private const double SaveEndsAt = 0.25;

    /// <summary>What the saving phase did, and the covers left for after the commit.</summary>
    private sealed class ImportBatch
    {
        public HashSet<string> ReferencedCovers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<PendingCover> PendingCovers { get; } = [];
        public int UntrustedCovers { get; set; }
        public int Imported { get; set; }
        public int Skipped { get; set; }
        public int Restored { get; set; }
    }

    private readonly record struct PendingCover(LibraryItem Entity, int MalId, MediaType MediaType, string Url);

    private sealed class PreparedBackupReview(string filePath, BackupValidation validation)
        : BackupReview(
            validation.Items.Count,
            validation.Errors.Select(e => new BackupRowError(e.Row, e.Field)).ToList(),
            validation.DuplicateRows.Count,
            validation.MissingMetadataRows.Count,
            validation.DateOrderWarnings.Count)
    {
        public string FilePath { get; } = filePath;
        public BackupValidation Validation { get; } = validation;
    }

    private static void Report(
        IProgress<ImportProgress>? progress, ImportStage stage, double fraction, int done = 0, int total = 0) =>
        progress?.Report(new ImportProgress(stage, Math.Clamp(fraction, 0, 1), done, total));

    public async Task<Result<BackupReview>> InspectBackupAsync(string filePath, CancellationToken ct = default)
    {
        try
        {
            var read = await ReadBackupAsync(filePath, ct).ConfigureAwait(false);
            if (!read.IsSuccess)
                return Result<BackupReview>.Failure(read.Error!, read.Kind);

            return Result<BackupReview>.Success(new PreparedBackupReview(filePath, read.Value!));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Inspecting backup {Path} failed", filePath);
            return Result<BackupReview>.Failure("Backup file may be invalid or unreadable.", ErrorKind.BackupInvalid);
        }
    }

    public async Task<Result<IReadOnlyList<MergeConflict>>> FindMergeConflictsAsync(
        BackupReview review, CancellationToken ct = default)
    {
        if (review is not PreparedBackupReview prepared)
        {
            return Result<IReadOnlyList<MergeConflict>>.Failure(
                "Backup review was not created by ExportService.", ErrorKind.BackupInvalid);
        }

        var activeInBackup = prepared.Validation.Items
            .Where(x => x.Item.DeletedAt is null)
            .ToList();
        if (activeInBackup.Count == 0)
            return Result<IReadOnlyList<MergeConflict>>.Success([]);

        try
        {
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var trashedLocal = await db.LibraryItems.AsNoTracking()
                .AsSplitQuery()
                .Where(i => i.DeletedAt != null)
                .Include(i => i.Snapshot)
                .Include(i => i.EpisodeProgress)
                .Include(i => i.ChapterProgress)
                .Include(i => i.Notes)
                .ToListAsync(ct).ConfigureAwait(false);

            if (trashedLocal.Count == 0)
                return Result<IReadOnlyList<MergeConflict>>.Success([]);

            var trashedByKey = trashedLocal.ToDictionary(i => new MediaKey(i.MalId, i.MediaType));
            var conflicts = new List<MergeConflict>();

            foreach (var (dto, mediaType) in activeInBackup)
            {
                var key = new MediaKey(dto.MalId, mediaType);
                if (!trashedByKey.TryGetValue(key, out var local))
                    continue;

                var title = !string.IsNullOrWhiteSpace(local.Snapshot?.Title)
                    ? local.Snapshot!.Title
                    : !string.IsNullOrWhiteSpace(dto.Snapshot?.Title)
                        ? dto.Snapshot!.Title
                        : $"#{dto.MalId}";

                var localProgress = mediaType == MediaType.Manga
                    ? local.ChapterProgress.Count(c => c.IsRead)
                    : local.EpisodeProgress.Count(e => e.IsWatched);
                var localNotes = local.Notes.Count(n => !string.IsNullOrWhiteSpace(n.Content));
                var localRating = local.UserRating ?? (local.Score.HasValue ? (decimal)local.Score.Value : null);

                var backupProgress = mediaType == MediaType.Manga
                    ? (dto.Chapters ?? []).DistinctBy(c => c.ChapterNumber).Count(c => c.IsRead)
                    : (dto.Episodes ?? []).DistinctBy(e => e.EpisodeNumber).Count(e => e.IsWatched);
                var backupNotes = (dto.Notes ?? [])
                    .Where(n => !string.IsNullOrWhiteSpace(n.Content))
                    .GroupBy(n => (n.EpisodeNumber, n.ChapterNumber))
                    .Count();
                var backupRating = SanitizeUserRating(dto.UserRating)
                    ?? (SanitizeScore(dto.Score) is { } score ? (decimal)score : null);

                conflicts.Add(new MergeConflict(
                    key,
                    title,
                    new MergeConflictCopy(localProgress, localNotes, localRating, local.UpdatedAt, local.DeletedAt),
                    new MergeConflictCopy(backupProgress, backupNotes, backupRating, dto.UpdatedAt)));
            }

            conflicts.Sort((a, b) =>
            {
                var cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Title, b.Title);
                if (cmp != 0) return cmp;
                cmp = a.Key.MalId.CompareTo(b.Key.MalId);
                return cmp != 0 ? cmp : a.Key.MediaType.CompareTo(b.Key.MediaType);
            });

            return Result<IReadOnlyList<MergeConflict>>.Success(conflicts);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Checking merge conflicts for {Path} failed", prepared.FilePath);
            return Result<IReadOnlyList<MergeConflict>>.Failure(
                "Could not inspect the local library for merge conflicts.", ErrorKind.LocalData);
        }
    }

    public async Task<Result<ImportSummary>> ImportAsync(
        string filePath, ImportMode mode,
        IProgress<ImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        try
        {
            Report(progress, ImportStage.Reading, 0);

            var read = await ReadBackupAsync(filePath, ct).ConfigureAwait(false);
            if (!read.IsSuccess)
                return Result<ImportSummary>.Failure(read.Error!, read.Kind);

            return await ImportValidatedAsync(read.Value!, filePath, mode, progress, conflictResolutions: null, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Import from {Path} failed", filePath);
            return Result<ImportSummary>.Failure("Import failed. The backup file may be invalid or unreadable.", ErrorKind.BackupInvalid);
        }
    }

    public Task<Result<ImportSummary>> ImportAsync(
        BackupReview review, ImportMode mode,
        IProgress<ImportProgress>? progress = null,
        IReadOnlyDictionary<MediaKey, MergeConflictAction>? conflictResolutions = null,
        CancellationToken ct = default)
    {
        if (review is not PreparedBackupReview prepared)
        {
            return Task.FromResult(Result<ImportSummary>.Failure(
                "Backup review was not created by ExportService.", ErrorKind.BackupInvalid));
        }

        return ImportValidatedAsync(prepared.Validation, prepared.FilePath, mode, progress, conflictResolutions, ct);
    }

    private async Task<Result<ImportSummary>> ImportValidatedAsync(
        BackupValidation backup, string sourcePath, ImportMode mode,
        IProgress<ImportProgress>? progress,
        IReadOnlyDictionary<MediaKey, MergeConflictAction>? conflictResolutions,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (backup.Items.Count == 0 && backup.Errors.Count == 0 && mode == ImportMode.Overwrite)
            return Result<ImportSummary>.Failure("Backup contains no items.", ErrorKind.BackupEmptyOverwrite);
        if (backup.Items.Count == 0 || (mode == ImportMode.Overwrite && backup.Errors.Count > 0))
            return Result<ImportSummary>.Failure("Backup contains invalid items.", ErrorKind.BackupInvalid);

        var backupItems = backup.Items;
        Report(progress, ImportStage.Saving, ReadEndsAt, 0, backupItems.Count);

        Result<ImportBatch> saved;
        try
        {
            saved = await SaveItemsAsync(backup, mode, progress, conflictResolutions, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Saving imported items ({Mode}) from {Path} failed", mode, sourcePath);
            return Result<ImportSummary>.Failure("Could not save imported items to the library.", ErrorKind.LocalData);
        }

        if (!saved.IsSuccess)
            return Result<ImportSummary>.Failure(saved.Error!, saved.Kind);
        var batch = saved.Value!;

        // The library is committed from here on. A failure below (downloading covers, saving
        // their paths, sweeping old files) must not report the import as an invalid backup
        // (AM-044): the items are in; only their covers are missing, and the summary says so.
        var coversSaved = await FinishCoversAsync(batch, mode, sourcePath, progress, ct).ConfigureAwait(false);
        var coversFailed = batch.UntrustedCovers + batch.PendingCovers.Count - coversSaved;

        // With covers, the last cover report already reached 1.0 with its counts. Without
        // any, finish the saving phase here so the bar ends full and the count reads n / n.
        if (batch.PendingCovers.Count == 0)
            Report(progress, ImportStage.Saving, 1, backupItems.Count, backupItems.Count);
        logger.LogInformation(
            "Imported {Count} items ({Mode}) from {Path}; {Restored} restored, {Skipped} skipped, {CoversFailed} covers failed",
            batch.Imported, mode, sourcePath, batch.Restored, batch.Skipped, coversFailed);
        return Result<ImportSummary>.Success(new ImportSummary(batch.Imported, batch.Skipped, coversFailed, batch.Restored));
    }

    /// <summary>Reads the backup file and rejects missing, oversized, empty or too-new files.</summary>
    internal static async Task<Result<BackupValidation>> ReadBackupAsync(string filePath, CancellationToken ct)
    {
        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists)
            return Result<BackupValidation>.Failure($"Backup file not found: {filePath}", ErrorKind.BackupInvalid);

        if (fileInfo.Length > MaxBackupSizeBytes)
            return Result<BackupValidation>.Failure("Backup file is too large (maximum 50 MB).", ErrorKind.BackupTooLarge);

        LibraryBackup<JsonElement>? backup;
        await using (var stream = File.OpenRead(filePath))
            backup = await JsonSerializer.DeserializeAsync<LibraryBackup<JsonElement>>(stream, JsonOptions, ct).ConfigureAwait(false);

        if (backup is null || backup.SchemaVersion < 1 || backup.ExportedAt == default)
            return Result<BackupValidation>.Failure("Backup file is empty or invalid.", ErrorKind.BackupInvalid);
        if (backup.SchemaVersion > CurrentSchemaVersion)
            return Result<BackupValidation>.Failure(
                $"Backup schema version {backup.SchemaVersion} is newer than supported ({CurrentSchemaVersion}).",
                ErrorKind.BackupTooNew);

        if (backup.Statuses?.Any(s => s is null) == true)
            return Result<BackupValidation>.Failure("Invalid backup status.", ErrorKind.BackupInvalid);

        return Result<BackupValidation>.Success(BackupValidation.Inspect(backup, JsonOptions, ct));
    }

    /// <summary>
    /// Writes the backup's statuses and items in one transaction. Covers are not downloaded here:
    /// they are queued on the returned batch, so no SQLite write lock is held during network calls.
    /// </summary>
    private async Task<Result<ImportBatch>> SaveItemsAsync(
        BackupValidation backup, ImportMode mode, IProgress<ImportProgress>? progress,
        IReadOnlyDictionary<MediaKey, MergeConflictAction>? conflictResolutions,
        CancellationToken ct)
    {
        var backupItems = backup.Items;
        var batch = new ImportBatch { Skipped = backup.Errors.Count + backup.DuplicateRows.Count };

        await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        long version = 0;
        if (mode == ImportMode.Overwrite)
        {
            // SQLite cannot back up a writer. Keep this connection open so data_version
            // can detect any other connection committing before we acquire the write lock.
            await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
            version = ReadDataVersion(db);
            var hasItems = await db.LibraryItems.AnyAsync(ct).ConfigureAwait(false);
            if (hasItems || await db.TrackingStatuses.AnyAsync(s => !s.IsDefault, ct).ConfigureAwait(false))
            {
                try
                {
                    await LibraryMigrationBackup.BeforeReplaceAsync(db, paths.BackupsPath, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Could not create a verified recovery copy before replace");
                    return Result<ImportBatch>.Failure("Recovery backup failed.", ErrorKind.RecoveryBackupFailed);
                }
            }
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (mode == ImportMode.Overwrite)
        {
            if (ReadDataVersion(db) != version)
                return Result<ImportBatch>.Failure("Library changed during backup.", ErrorKind.LocalData);
            await ClearLibraryAsync(db, ct).ConfigureAwait(false);
        }

        var statusMap = await EnsureStatusesAsync(db, backup.Statuses, ct).ConfigureAwait(false);

        var (existingActiveKeys, existingTrashedByKey) = mode == ImportMode.Merge
            ? await LoadLocalKeysAsync(db, ct).ConfigureAwait(false)
            : ([], []);

        // About 50 updates over the loop is smooth without flooding the UI thread.
        var processed = 0;
        var reportEvery = Math.Max(1, backupItems.Count / 50);

        foreach (var (dto, mediaType) in backupItems)
        {
            ct.ThrowIfCancellationRequested();

            if (++processed % reportEvery == 0 || processed == backupItems.Count)
            {
                Report(progress, ImportStage.Saving,
                    ReadEndsAt + (SaveEndsAt - ReadEndsAt) * processed / backupItems.Count,
                    processed, backupItems.Count);
            }

            if (existingActiveKeys.Contains((dto.MalId, mediaType)))
            {
                batch.Skipped++;
                continue;
            }

            if (existingTrashedByKey.Remove((dto.MalId, mediaType), out var trashedLocal))
            {
                if (dto.DeletedAt is not null)
                {
                    batch.Skipped++; // both local and backup are in the trash; preserve local
                    continue;
                }

                // Local item is in the trash while the backup holds an active copy.
                // Never overwrite local notes or progress without an explicit user choice.
                var action = conflictResolutions is not null
                    && conflictResolutions.TryGetValue(new MediaKey(dto.MalId, mediaType), out var chosen)
                    ? chosen
                    : MergeConflictAction.KeepLocalInTrash;

                switch (action)
                {
                    case MergeConflictAction.KeepLocalInTrash:
                        batch.Skipped++;
                        continue;

                    case MergeConflictAction.RestoreLocal:
                        trashedLocal.DeletedAt = null;
                        trashedLocal.UpdatedAt = DateTime.UtcNow;
                        batch.Restored++;
                        continue;

                    case MergeConflictAction.UseBackup:
                        db.LibraryItems.Remove(trashedLocal);
                        await db.SaveChangesAsync(ct).ConfigureAwait(false);
                        break;

                    default:
                        batch.Skipped++;
                        continue;
                }
            }

            var entity = BuildEntity(dto, mediaType, statusMap);
            PlanCover(entity, mediaType, batch);
            db.LibraryItems.Add(entity);
            batch.Imported++;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return Result<ImportBatch>.Success(batch);
    }

    private static long ReadDataVersion(LibraryDbContext db)
    {
        using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = "PRAGMA data_version";
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>Overwrite: removes every item (with its snapshot, progress, notes and overrides) and the custom statuses.</summary>
    private static async Task ClearLibraryAsync(LibraryDbContext db, CancellationToken ct)
    {
        // Cascade delete removes snapshots/progress/notes/overrides with their item.
        db.LibraryItems.RemoveRange(await db.LibraryItems.ToListAsync(ct).ConfigureAwait(false));
        var customStatuses = await db.TrackingStatuses
            .Where(s => !s.IsDefault)
            .ToListAsync(ct).ConfigureAwait(false);
        if (customStatuses.Count > 0)
            db.TrackingStatuses.RemoveRange(customStatuses);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Merge: the titles already in the library, and the trashed ones a backup item may restore.</summary>
    private static async Task<(HashSet<(int MalId, MediaType MediaType)> Active,
            Dictionary<(int MalId, MediaType MediaType), LibraryItem> Trashed)>
        LoadLocalKeysAsync(LibraryDbContext db, CancellationToken ct)
    {
        var active = new HashSet<(int MalId, MediaType MediaType)>();
        var trashed = new Dictionary<(int MalId, MediaType MediaType), LibraryItem>();
        foreach (var local in await db.LibraryItems.ToListAsync(ct).ConfigureAwait(false))
        {
            if (local.DeletedAt is null)
                active.Add((local.MalId, local.MediaType));
            else
                trashed[(local.MalId, local.MediaType)] = local;
        }
        return (active, trashed);
    }

    /// <summary>
    /// Never trusts a CoverLocalPath from the backup file. Points directly to this machine's
    /// canonical cover file if already on disk; otherwise queues the remote download to run
    /// AFTER the SQLite transaction commits.
    /// </summary>
    private void PlanCover(LibraryItem entity, MediaType mediaType, ImportBatch batch)
    {
        if (entity.Snapshot is not { } snap) return;

        var existingLocal = coverStore.GetExistingLocalPath(entity.MalId, mediaType);
        if (existingLocal is not null)
        {
            snap.CoverLocalPath = existingLocal;
            batch.ReferencedCovers.Add(Path.GetFullPath(existingLocal));
        }
        else if (HttpUrlGuard.IsTrustedCoverUrl(snap.CoverOriginalUrl))
        {
            batch.PendingCovers.Add(new PendingCover(entity, entity.MalId, mediaType, snap.CoverOriginalUrl!));
        }
        else if (!string.IsNullOrWhiteSpace(snap.CoverOriginalUrl))
        {
            // Not a MyAnimeList/AniList CDN: the URL is kept with the item, but
            // nothing is fetched from it. A later refresh brings the real cover.
            batch.UntrustedCovers++;
        }
    }

    /// <summary>
    /// Downloads the queued covers, stores their paths and (Overwrite) sweeps covers no item uses.
    /// Returns how many covers were saved; a failure is logged, not thrown, as the items are already in.
    /// </summary>
    private async Task<int> FinishCoversAsync(
        ImportBatch batch, ImportMode mode, string filePath, IProgress<ImportProgress>? progress, CancellationToken ct)
    {
        var coversSaved = 0;
        try
        {
            if (batch.PendingCovers.Count > 0)
            {
                var downloaded = await DownloadCoversAsync(batch.PendingCovers, progress, ct).ConfigureAwait(false);
                if (downloaded.Count > 0)
                {
                    foreach (var path in downloaded.Values)
                        batch.ReferencedCovers.Add(Path.GetFullPath(path));
                    await SaveCoverPathsAsync(downloaded, ct).ConfigureAwait(false);
                    coversSaved = downloaded.Count;
                }
            }

            if (mode == ImportMode.Overwrite)
                coverStore.SweepUnreferenced(batch.ReferencedCovers);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Import from {Path} saved the library, but finishing its covers failed", filePath);
        }
        return coversSaved;
    }

    /// <summary>Downloads covers four at a time; returns library item id → saved cover path.</summary>
    private async Task<Dictionary<int, string>> DownloadCoversAsync(
        List<PendingCover> pending, IProgress<ImportProgress>? progress, CancellationToken ct)
    {
        var downloaded = new ConcurrentBag<(int LibraryItemId, string Path)>();
        var coverTotal = pending.Count;
        var coversDone = 0;
        var reportLock = new object();
        Report(progress, ImportStage.DownloadingCovers, SaveEndsAt, 0, coverTotal);

        await Parallel.ForEachAsync(
            pending,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (work, token) =>
            {
                var path = await coverStore.EnsureAsync(work.MalId, work.MediaType, work.Url, token)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(path))
                    downloaded.Add((work.Entity.Id, path));

                // Locked so reports go out in increasing order and the bar never steps back.
                lock (reportLock)
                {
                    coversDone++;
                    Report(progress, ImportStage.DownloadingCovers,
                        SaveEndsAt + (1 - SaveEndsAt) * coversDone / coverTotal,
                        coversDone, coverTotal);
                }
            }).ConfigureAwait(false);

        return downloaded.ToDictionary(d => d.LibraryItemId, d => d.Path);
    }

    private async Task SaveCoverPathsAsync(Dictionary<int, string> byItemId, CancellationToken ct)
    {
        await using var coverDb = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var itemIds = byItemId.Keys.ToList();
        var snapshots = await coverDb.Snapshots
            .Where(s => itemIds.Contains(s.LibraryItemId))
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var snap in snapshots)
        {
            if (byItemId.TryGetValue(snap.LibraryItemId, out var resolvedPath))
                snap.CoverLocalPath = resolvedPath;
        }
        await coverDb.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    // ── Status reconciliation ──────────────────────────────────────────────────

    /// <summary>
    /// Maps each backup status name to a tracked <see cref="TrackingStatus"/>, inserting
    /// any custom statuses that don't already exist. Returns a name → entity lookup.
    /// </summary>
    private static async Task<Dictionary<string, TrackingStatus>> EnsureStatusesAsync(
        LibraryDbContext db, IReadOnlyList<StatusDto> backupStatuses, CancellationToken ct)
    {
        var existing = await db.TrackingStatuses.ToListAsync(ct).ConfigureAwait(false);
        var map = existing.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var dto in backupStatuses)
        {
            var trimmedName = dto.Name?.Trim();
            if (string.IsNullOrWhiteSpace(trimmedName) || map.ContainsKey(trimmedName))
                continue;

            var status = new TrackingStatus
            {
                Name = trimmedName,
                // Seeded default statuses already exist in DB; custom statuses from backups are never system defaults.
                IsDefault = false,
                DisplayOrder = dto.DisplayOrder,
                Color = dto.Color
            };
            db.TrackingStatuses.Add(status);
            map[trimmedName] = status;
        }

        return map;
    }

    private static TrackingStatus ResolveStatus(
        Dictionary<string, TrackingStatus> map, string? statusName, MediaType mediaType)
    {
        if (!string.IsNullOrWhiteSpace(statusName) && map.TryGetValue(statusName.Trim(), out var status))
            return status;

        // Fall back to the media-appropriate "Plan to …" default, else any status.
        var fallback = mediaType == MediaType.Anime ? "Plan to watch" : "Plan to read";
        return map.TryGetValue(fallback, out var planned) ? planned : map.Values.First();
    }

    // ── Mapping ────────────────────────────────────────────────────────────────

    private static int? SanitizeScore(int? score) => score is >= 1 and <= 10 ? score : null;

    private static decimal? SanitizeUserRating(decimal? rating) => rating.HasValue
        ? Math.Round(Math.Clamp(rating.Value, 0m, 10m), 1, MidpointRounding.AwayFromZero)
        : null;

    private static LibraryItem BuildEntity(
        LibraryItemDto dto, MediaType mediaType, Dictionary<string, TrackingStatus> statusMap)
    {
        var sanitizedScore = SanitizeScore(dto.Score);
        var sanitizedRating = SanitizeUserRating(dto.UserRating);

        return new LibraryItem
        {
            MalId = dto.MalId,
            MediaType = mediaType,
            Status = ResolveStatus(statusMap, dto.StatusName, mediaType),
            Score = sanitizedScore,
            UserRating = sanitizedRating,
            IsFavorite = dto.IsFavorite,
            RewatchCount = Math.Max(0, dto.RewatchCount),
            LastRewatchDate = dto.LastRewatchDate,
            StartedAt = dto.StartedAt,
            CompletedAt = dto.CompletedAt,
            AddedAt = dto.AddedAt == default ? DateTime.UtcNow : dto.AddedAt,
            UpdatedAt = dto.UpdatedAt == default ? DateTime.UtcNow : dto.UpdatedAt,
            DeletedAt = dto.DeletedAt,
            EpisodeProgress = (dto.Episodes ?? [])
                .DistinctBy(e => e.EpisodeNumber)
                .Select(e => new EpisodeProgress
                {
                    EpisodeNumber = e.EpisodeNumber, IsWatched = e.IsWatched, WatchedAt = e.WatchedAt
                }).ToList(),
            ChapterProgress = (dto.Chapters ?? [])
                .DistinctBy(c => c.ChapterNumber)
                .Select(c => new ChapterProgress
                {
                    ChapterNumber = c.ChapterNumber, IsRead = c.IsRead, ReadAt = c.ReadAt
                }).ToList(),
            Notes = (dto.Notes ?? [])
                .Where(n => !string.IsNullOrWhiteSpace(n.Content))
                .GroupBy(n => (n.EpisodeNumber, n.ChapterNumber))
                .Select(g => g.Last())
                .Select(n => new Note
                {
                    EpisodeNumber = n.EpisodeNumber,
                    ChapterNumber = n.ChapterNumber,
                    Content = n.Content,
                    CreatedAt = n.CreatedAt == default ? DateTime.UtcNow : n.CreatedAt,
                    UpdatedAt = n.UpdatedAt == default ? DateTime.UtcNow : n.UpdatedAt
                }).ToList(),
            StreamingOverrides = (dto.StreamingOverrides ?? [])
                .Where(o => !string.IsNullOrWhiteSpace(o.PlatformName)
                            && (string.IsNullOrWhiteSpace(o.Url) || HttpUrlGuard.IsAllowedWebUrl(o.Url, out _)))
                .Select(o => new UserStreamingOverride
                {
                    PlatformName = o.PlatformName.Trim(),
                    Url = HttpUrlGuard.SanitizeWebUrl(o.Url),
                    AddedAt = o.AddedAt == default ? DateTime.UtcNow : o.AddedAt
                }).ToList(),
            Snapshot = dto.Snapshot is { } snapshot ? BuildSnapshot(snapshot, dto.MalId) : null
        };
    }

    private static MediaSnapshot BuildSnapshot(SnapshotDto s, int malId) =>
        new()
        {
            Title = string.IsNullOrWhiteSpace(s.Title) ? $"#{malId}" : s.Title,
            TitleJapanese = s.TitleJapanese,
            Synopsis = s.Synopsis,
            Type = s.Type,
            Status = s.Status,
            Studio = s.Studio,
            TotalEpisodes = s.TotalEpisodes is > 0 ? s.TotalEpisodes : null,
            TotalChapters = s.TotalChapters is > 0 ? s.TotalChapters : null,
            TotalVolumes = s.TotalVolumes is > 0 ? s.TotalVolumes : null,
            AiringStart = s.AiringStart,
            AiringEnd = s.AiringEnd,
            Season = s.Season,
            Year = s.Year,
            MalScore = s.MalScore,
            Genres = NameList.Clean(s.Genres) ?? "[]",
            CoverLocalPath = null,
            CoverOriginalUrl = HttpUrlGuard.SanitizeWebUrl(s.CoverOriginalUrl),
            StreamingPlatforms = s.StreamingPlatforms,
            SnapshotAt = s.SnapshotAt == default ? DateTime.UtcNow : s.SnapshotAt,
            TitleEnglish = s.TitleEnglish,
            Themes = NameList.Clean(s.Themes),
            Demographics = NameList.Clean(s.Demographics),
            DurationMinutes = s.DurationMinutes is > 0 ? s.DurationMinutes : null,
            AgeRating = s.AgeRating,
            Source = s.Source,
            Authors = NameList.Clean(s.Authors),
            // Older files carry no version: their snapshots are Legacy and get backfilled.
            // Partial (fallback-source data) is kept as such, so it is still completed later.
            DataVersion = s.DataVersion is MediaDataVersion.Partial
                          or (>= MediaDataVersion.Legacy and <= MediaDataVersion.Current)
                ? s.DataVersion.Value
                : MediaDataVersion.Legacy
        };

    private static LibraryItemDto ToDto(LibraryItem i) => new()
    {
        MalId = i.MalId,
        MediaType = i.MediaType.ToString(),
        StatusName = i.Status?.Name ?? string.Empty,
        Score = i.Score,
        UserRating = i.UserRating,
        IsFavorite = i.IsFavorite,
        RewatchCount = i.RewatchCount,
        LastRewatchDate = i.LastRewatchDate,
        StartedAt = i.StartedAt,
        CompletedAt = i.CompletedAt,
        AddedAt = i.AddedAt,
        UpdatedAt = i.UpdatedAt,
        DeletedAt = i.DeletedAt,
        Snapshot = i.Snapshot is null ? null : new SnapshotDto(
            i.Snapshot.Title, i.Snapshot.TitleJapanese, i.Snapshot.Synopsis, i.Snapshot.Type,
            i.Snapshot.Status, i.Snapshot.Studio,
            i.Snapshot.TotalEpisodes, i.Snapshot.TotalChapters, i.Snapshot.TotalVolumes,
            i.Snapshot.AiringStart, i.Snapshot.AiringEnd, i.Snapshot.Season, i.Snapshot.Year,
            i.Snapshot.MalScore, i.Snapshot.Genres, CoverLocalPath: null,
            i.Snapshot.CoverOriginalUrl, i.Snapshot.StreamingPlatforms, i.Snapshot.SnapshotAt,
            i.Snapshot.TitleEnglish, i.Snapshot.Themes, i.Snapshot.Demographics,
            i.Snapshot.DurationMinutes, i.Snapshot.AgeRating, i.Snapshot.Source,
            i.Snapshot.Authors, i.Snapshot.DataVersion),
        Episodes = i.EpisodeProgress
            .Select(e => new EpisodeDto(e.EpisodeNumber, e.IsWatched, e.WatchedAt)).ToList(),
        Chapters = i.ChapterProgress
            .Select(c => new ChapterDto(c.ChapterNumber, c.IsRead, c.ReadAt)).ToList(),
        Notes = i.Notes
            .Select(n => new NoteDto(n.EpisodeNumber, n.ChapterNumber, n.Content, n.CreatedAt, n.UpdatedAt)).ToList(),
        StreamingOverrides = i.StreamingOverrides
            .Select(o => new OverrideDto(o.PlatformName, o.Url, o.AddedAt)).ToList()
    };

    private static async Task UpsertSettingAsync(
        LibraryDbContext db, string key, string value, CancellationToken ct)
    {
        var existing = await db.Settings.FindAsync([key], ct).ConfigureAwait(false);
        if (existing is null)
            db.Settings.Add(new AppSetting { Key = key, Value = value });
        else
            existing.Value = value;
    }

    private static void TryDeleteTempFile(string tmpPath)
    {
        try
        {
            if (File.Exists(tmpPath))
                File.Delete(tmpPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of incomplete temporary export file.
        }
    }
}
