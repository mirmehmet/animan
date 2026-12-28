using System.Collections.Concurrent;
using System.Globalization;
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

public sealed class ExportService : IExportService
{
    private readonly IDbContextFactory<LibraryDbContext> _libraryFactory;
    private readonly CoverStore _coverStore;
    private readonly StoragePaths _paths;
    private readonly ILogger<ExportService> _logger;
    private readonly long _maxBackupSizeBytes;
    private readonly TimeProvider _time;

    // v2 (extended snapshot metadata) only adds optional fields: v1 files import unchanged.
    internal const int CurrentSchemaVersion = 2;
    public const long DefaultMaxBackupSizeBytes = 256L * 1024 * 1024; // 256 MB
    private const int ExportBatchSize = 100;
    private const int ImportBatchSize = 200;
    private const double ExportWriteEndsAt = 0.80;

    public ExportService(
        IDbContextFactory<LibraryDbContext> libraryFactory,
        CoverStore coverStore,
        StoragePaths paths,
        ILogger<ExportService> logger)
        : this(libraryFactory, coverStore, paths, logger, DefaultMaxBackupSizeBytes, TimeProvider.System)
    {
    }

    internal ExportService(
        IDbContextFactory<LibraryDbContext> libraryFactory,
        CoverStore coverStore,
        StoragePaths paths,
        ILogger<ExportService> logger,
        long maxBackupSizeBytes,
        TimeProvider? time = null)
    {
        _libraryFactory = libraryFactory;
        _coverStore = coverStore;
        _paths = paths;
        _logger = logger;
        _maxBackupSizeBytes = maxBackupSizeBytes;
        _time = time ?? TimeProvider.System;
    }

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

    public Task<Result> ExportAsync(string filePath, CancellationToken ct = default) =>
        ExportAsync(filePath, progress: null, ct);

    public async Task<Result> ExportAsync(
        string filePath, IProgress<ExportProgress>? progress, CancellationToken ct = default)
    {
        var tmpPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using var db = await _libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

            var statuses = await db.TrackingStatuses.AsNoTracking()
                .OrderBy(s => s.Id)
                .Select(s => new StatusDto(s.Name, s.IsDefault, s.DisplayOrder, s.Color))
                .ToListAsync(ct).ConfigureAwait(false);

            var totalItems = await db.LibraryItems.AsNoTracking().CountAsync(ct).ConfigureAwait(false);
            var exportedAt = _time.GetUtcNow().UtcDateTime;

            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            Report(progress, ExportStage.Writing, 0, 0, totalItems);

            var exportedCount = 0;
            var exceededLimit = false;

            await using (var stream = new FileStream(
                tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 64 * 1024, FileOptions.Asynchronous))
            await using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteNumber("schemaVersion", CurrentSchemaVersion);
                writer.WritePropertyName("exportedAt");
                JsonSerializer.Serialize(writer, exportedAt, JsonOptions);

                writer.WritePropertyName("statuses");
                writer.WriteStartArray();
                foreach (var status in statuses)
                {
                    ct.ThrowIfCancellationRequested();
                    JsonSerializer.Serialize(writer, status, JsonOptions);
                }
                writer.WriteEndArray();

                writer.WritePropertyName("items");
                writer.WriteStartArray();

                var lastId = 0;
                var reportEvery = Math.Max(1, totalItems / 50);
                while (!exceededLimit)
                {
                    ct.ThrowIfCancellationRequested();

                    // Keyset pagination keeps RAM bounded while avoiding cartesian explosion.
                    var page = await db.LibraryItems.AsNoTracking()
                        .AsSplitQuery()
                        .Where(i => i.Id > lastId)
                        .OrderBy(i => i.Id)
                        .Take(ExportBatchSize)
                        .Include(i => i.Status)
                        .Include(i => i.Snapshot)
                        .Include(i => i.EpisodeProgress)
                        .Include(i => i.ChapterProgress)
                        .Include(i => i.Notes)
                        .Include(i => i.StreamingOverrides)
                        .ToListAsync(ct).ConfigureAwait(false);

                    if (page.Count == 0)
                        break;

                    foreach (var item in page)
                    {
                        ct.ThrowIfCancellationRequested();
                        JsonSerializer.Serialize(writer, ToDto(item), JsonOptions);
                        exportedCount++;

                        if (writer.BytesPending >= 64 * 1024)
                            await writer.FlushAsync(ct).ConfigureAwait(false);

                        if (stream.Length + writer.BytesPending > _maxBackupSizeBytes)
                        {
                            exceededLimit = true;
                            break;
                        }

                        if (exportedCount % reportEvery == 0 || exportedCount == totalItems)
                        {
                            var fraction = totalItems > 0
                                ? ExportWriteEndsAt * Math.Min(1.0, (double)exportedCount / totalItems)
                                : ExportWriteEndsAt;
                            Report(progress, ExportStage.Writing, fraction, exportedCount, Math.Max(totalItems, exportedCount));
                        }
                    }

                    lastId = page[^1].Id;
                    await writer.FlushAsync(ct).ConfigureAwait(false);
                }

                if (!exceededLimit)
                {
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                    await writer.FlushAsync(ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    if (stream.Length > _maxBackupSizeBytes)
                        exceededLimit = true;
                }
            }

            if (exceededLimit || new FileInfo(tmpPath).Length > _maxBackupSizeBytes)
            {
                TryDeleteTempFile(tmpPath);
                _logger.LogWarning(
                    "Export to {Path} exceeded the maximum backup size of {Limit} bytes",
                    filePath, _maxBackupSizeBytes);
                return Result.Failure("Backup file is too large.", ErrorKind.BackupTooLarge);
            }

            Report(progress, ExportStage.Verifying, ExportWriteEndsAt, 0, exportedCount);

            var verified = await StreamingBackupReader.ReadAsync(
                tmpPath, JsonOptions, _maxBackupSizeBytes,
                verifyOnly: true,
                reportProgress: f => Report(
                    progress, ExportStage.Verifying,
                    ExportWriteEndsAt + (1 - ExportWriteEndsAt) * Math.Clamp(f, 0, 0.99),
                    exportedCount, exportedCount),
                ct: ct).ConfigureAwait(false);

            if (!verified.IsSuccess)
            {
                TryDeleteTempFile(tmpPath);
                _logger.LogError(
                    "Exported backup verification failed for {Path}: {Error}", filePath, verified.Error);
                var kind = verified.Kind == ErrorKind.BackupTooLarge ? ErrorKind.BackupTooLarge : ErrorKind.ExportFailed;
                return Result.Failure("Exported backup failed verification.", kind);
            }

            using (var check = verified.Value!)
            {
                if (check.Errors.Count > 0 || check.ValidCount != exportedCount)
                {
                    TryDeleteTempFile(tmpPath);
                    _logger.LogError(
                        "Exported backup verification mismatch for {Path}: expected {Expected} valid items, got {Actual} valid and {Errors} invalid",
                        filePath, exportedCount, check.ValidCount, check.Errors.Count);
                    return Result.Failure("Exported backup failed verification.", ErrorKind.ExportFailed);
                }
            }

            File.Move(tmpPath, filePath, overwrite: true);

            await UpsertSettingAsync(db, SettingKeys.LastBackupAt, exportedAt.ToString("O"), ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            Report(progress, ExportStage.Verifying, 1, exportedCount, exportedCount);
            _logger.LogInformation("Exported and verified {Count} library items to {Path}", exportedCount, filePath);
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
            _logger.LogError(ex, "Export to {Path} failed", filePath);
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

    private readonly record struct PendingCover(int LibraryItemId, int MalId, MediaType MediaType, string Url);

    private sealed class PreparedBackupReview(string filePath, BackupValidation validation)
        : BackupReview(
            validation.ValidCount,
            validation.Errors.Select(e => new BackupRowError(e.Row, e.Field)).ToList(),
            validation.DuplicateRows.Count,
            validation.MissingMetadataRows.Count,
            validation.DateOrderWarnings.Count)
    {
        public string FilePath { get; } = filePath;
        public BackupValidation Validation { get; } = validation;

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Validation.Dispose();
            base.Dispose(disposing);
        }
    }

    private static void Report(
        IProgress<ExportProgress>? progress, ExportStage stage, double fraction, int done = 0, int total = 0) =>
        progress?.Report(new ExportProgress(stage, Math.Clamp(fraction, 0, 1), done, total));

    private static void Report(
        IProgress<ImportProgress>? progress, ImportStage stage, double fraction, int done = 0, int total = 0) =>
        progress?.Report(new ImportProgress(stage, Math.Clamp(fraction, 0, 1), done, total));

    public async Task<Result<BackupReview>> InspectBackupAsync(
        string filePath, IProgress<ImportProgress>? progress = null, CancellationToken ct = default)
    {
        try
        {
            var read = await StreamingBackupReader.ReadAsync(
                filePath, JsonOptions, _maxBackupSizeBytes,
                verifyOnly: false,
                reportProgress: f => Report(progress, ImportStage.Reading, f),
                ct: ct).ConfigureAwait(false);
            if (!read.IsSuccess)
                return Result<BackupReview>.Failure(read.Error!, read.Kind);

            return Result<BackupReview>.Success(new PreparedBackupReview(filePath, read.Value!));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Inspecting backup {Path} failed", filePath);
            return Result<BackupReview>.Failure("Backup file may be invalid or unreadable.", ErrorKind.BackupInvalid);
        }
    }

    public async Task<Result<IReadOnlyList<MergeConflict>>> FindMergeConflictsAsync(
        BackupReview review, CancellationToken ct = default)
    {
        if (review is not PreparedBackupReview prepared || prepared.Validation.IsDisposed)
        {
            return Result<IReadOnlyList<MergeConflict>>.Failure(
                "Backup review was not created by ExportService.", ErrorKind.BackupInvalid);
        }

        if (prepared.Validation.ValidCount == 0)
            return Result<IReadOnlyList<MergeConflict>>.Success([]);

        try
        {
            await using var db = await _libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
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

            foreach (var (dto, mediaType) in prepared.Validation.EnumerateItems(ct))
            {
                if (dto.DeletedAt is not null)
                    continue;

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
            _logger.LogError(ex, "Checking merge conflicts for {Path} failed", prepared.FilePath);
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

            var read = await StreamingBackupReader.ReadAsync(
                filePath, JsonOptions, _maxBackupSizeBytes,
                verifyOnly: false,
                reportProgress: f => Report(progress, ImportStage.Reading, ReadEndsAt * f),
                ct: ct).ConfigureAwait(false);
            if (!read.IsSuccess)
                return Result<ImportSummary>.Failure(read.Error!, read.Kind);

            using var backup = read.Value!;
            return await ImportValidatedAsync(backup, filePath, mode, progress, conflictResolutions: null, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Import from {Path} failed", filePath);
            return Result<ImportSummary>.Failure("Import failed. The backup file may be invalid or unreadable.", ErrorKind.BackupInvalid);
        }
    }

    public Task<Result<ImportSummary>> ImportAsync(
        BackupReview review, ImportMode mode,
        IProgress<ImportProgress>? progress = null,
        IReadOnlyDictionary<MediaKey, MergeConflictAction>? conflictResolutions = null,
        CancellationToken ct = default)
    {
        if (review is not PreparedBackupReview prepared || prepared.Validation.IsDisposed)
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

        if (backup.ValidCount == 0 && backup.Errors.Count == 0 && mode == ImportMode.Overwrite)
            return Result<ImportSummary>.Failure("Backup contains no items.", ErrorKind.BackupEmptyOverwrite);
        if (backup.ValidCount == 0 || (mode == ImportMode.Overwrite && backup.Errors.Count > 0))
            return Result<ImportSummary>.Failure("Backup contains invalid items.", ErrorKind.BackupInvalid);

        var totalValid = backup.ValidCount;
        Report(progress, ImportStage.Saving, ReadEndsAt, 0, totalValid);

        Result<ImportBatch> saved;
        try
        {
            saved = await SaveItemsAsync(backup, mode, progress, conflictResolutions, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Saving imported items ({Mode}) from {Path} failed", mode, sourcePath);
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
            Report(progress, ImportStage.Saving, 1, totalValid, totalValid);
        _logger.LogInformation(
            "Imported {Count} items ({Mode}) from {Path}; {Restored} restored, {Skipped} skipped, {CoversFailed} covers failed",
            batch.Imported, mode, sourcePath, batch.Restored, batch.Skipped, coversFailed);
        return Result<ImportSummary>.Success(new ImportSummary(batch.Imported, batch.Skipped, coversFailed, batch.Restored));
    }

    /// <summary>Reads the backup file and rejects missing, oversized, empty or too-new files.</summary>
    internal static Task<Result<BackupValidation>> ReadBackupAsync(
        string filePath, CancellationToken ct) =>
        ReadBackupAsync(filePath, DefaultMaxBackupSizeBytes, StreamingBackupReader.DefaultBufferSize,
            StreamingBackupReader.DefaultInMemoryItemLimit, StreamingBackupReader.DefaultInMemoryByteLimit,
            stagingDirectory: null, ct);

    internal static Task<Result<BackupValidation>> ReadBackupAsync(
        string filePath,
        long maxBackupSizeBytes = DefaultMaxBackupSizeBytes,
        int initialBufferSize = StreamingBackupReader.DefaultBufferSize,
        int inMemoryItemLimit = StreamingBackupReader.DefaultInMemoryItemLimit,
        long inMemoryByteLimit = StreamingBackupReader.DefaultInMemoryByteLimit,
        string? stagingDirectory = null,
        CancellationToken ct = default) =>
        StreamingBackupReader.ReadAsync(
            filePath, JsonOptions, maxBackupSizeBytes,
            verifyOnly: false, reportProgress: null,
            initialBufferSize: initialBufferSize,
            inMemoryItemLimit: inMemoryItemLimit,
            inMemoryByteLimit: inMemoryByteLimit,
            stagingDirectory: stagingDirectory,
            ct: ct);

    /// <summary>
    /// Writes the backup's statuses and items in one transaction. Covers are not downloaded here:
    /// they are queued on the returned batch, so no SQLite write lock is held during network calls.
    /// </summary>
    private async Task<Result<ImportBatch>> SaveItemsAsync(
        BackupValidation backup, ImportMode mode, IProgress<ImportProgress>? progress,
        IReadOnlyDictionary<MediaKey, MergeConflictAction>? conflictResolutions,
        CancellationToken ct)
    {
        var totalValid = backup.ValidCount;
        var batch = new ImportBatch { Skipped = backup.Errors.Count + backup.DuplicateRows.Count };

        await using var db = await _libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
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
                    await LibraryMigrationBackup.BeforeReplaceAsync(db, _paths.BackupsPath, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Could not create a verified recovery copy before replace");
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

        var statusIds = await EnsureStatusesAsync(db, backup.Statuses, ct).ConfigureAwait(false);

        var (existingActiveKeys, existingTrashedIdsByKey) = mode == ImportMode.Merge
            ? await LoadLocalKeysAsync(db, ct).ConfigureAwait(false)
            : ([], []);

        // About 50 updates over the loop is smooth without flooding the UI thread.
        var processed = 0;
        var reportEvery = Math.Max(1, totalValid / 50);
        var pendingInBatch = 0;
        var importNowUtc = _time.GetUtcNow().UtcDateTime;
        var importedAgedTrash = false;
        var batchPendingCovers = new List<(LibraryItem Entity, MediaType MediaType, string Url)>();

        async Task FlushBatchAsync()
        {
            if (pendingInBatch == 0) return;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            foreach (var pending in batchPendingCovers)
                batch.PendingCovers.Add(new PendingCover(pending.Entity.Id, pending.Entity.MalId, pending.MediaType, pending.Url));
            batchPendingCovers.Clear();
            db.ChangeTracker.Clear();
            pendingInBatch = 0;
        }

        foreach (var (dto, mediaType) in backup.EnumerateItems(ct))
        {
            ct.ThrowIfCancellationRequested();

            if (++processed % reportEvery == 0 || processed == totalValid)
            {
                Report(progress, ImportStage.Saving,
                    ReadEndsAt + (SaveEndsAt - ReadEndsAt) * processed / totalValid,
                    processed, totalValid);
            }

            if (existingActiveKeys.Contains((dto.MalId, mediaType)))
            {
                batch.Skipped++;
                continue;
            }

            if (existingTrashedIdsByKey.Remove((dto.MalId, mediaType), out var trashedLocalId))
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
                    {
                        var trashedLocal = await db.LibraryItems.FindAsync([trashedLocalId], ct).ConfigureAwait(false);
                        if (trashedLocal is not null)
                        {
                            trashedLocal.DeletedAt = null;
                            trashedLocal.UpdatedAt = DateTime.UtcNow;
                            pendingInBatch++;
                            batch.Restored++;
                        }
                        continue;
                    }

                    case MergeConflictAction.UseBackup:
                    {
                        await FlushBatchAsync().ConfigureAwait(false);
                        var trashedLocal = await db.LibraryItems.FindAsync([trashedLocalId], ct).ConfigureAwait(false);
                        if (trashedLocal is not null)
                        {
                            db.LibraryItems.Remove(trashedLocal);
                            await db.SaveChangesAsync(ct).ConfigureAwait(false);
                            db.ChangeTracker.Clear();
                        }
                        break;
                    }

                    default:
                        batch.Skipped++;
                        continue;
                }
            }

            var entity = BuildEntity(dto, mediaType, statusIds);
            if (entity.DeletedAt is { } deletedAt && deletedAt < importNowUtc)
                importedAgedTrash = true;
            PlanCover(entity, mediaType, batch, batchPendingCovers);
            db.LibraryItems.Add(entity);
            batch.Imported++;
            pendingInBatch++;

            if (pendingInBatch >= ImportBatchSize)
                await FlushBatchAsync().ConfigureAwait(false);
        }

        await FlushBatchAsync().ConfigureAwait(false);
        if (importedAgedTrash)
        {
            await ExtendTrashImportProtectionAsync(db, importNowUtc, ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return Result<ImportBatch>.Success(batch);
    }

    private static async Task ExtendTrashImportProtectionAsync(
        LibraryDbContext db, DateTime importNowUtc, CancellationToken ct)
    {
        var newProtectedUntil = importNowUtc.AddDays(TrashPolicy.RetentionDays);
        var existing = await db.Settings.FindAsync([SettingKeys.TrashImportProtectedUntil], ct).ConfigureAwait(false);
        if (existing is not null
            && DateTime.TryParse(existing.Value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            var existingUtc = DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
            if (existingUtc > newProtectedUntil)
                newProtectedUntil = existingUtc;
        }

        await UpsertSettingAsync(
            db, SettingKeys.TrashImportProtectedUntil, newProtectedUntil.ToString("O"), ct).ConfigureAwait(false);
    }

    private static long ReadDataVersion(LibraryDbContext db)
    {
        using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = "PRAGMA data_version";
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>Overwrite: removes every item (cascading snapshots, progress, notes and overrides) and custom statuses.</summary>
    private static async Task ClearLibraryAsync(LibraryDbContext db, CancellationToken ct)
    {
        await db.LibraryItems.ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.TrackingStatuses.Where(s => !s.IsDefault).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.Settings.Where(s => s.Key == SettingKeys.TrashImportProtectedUntil).ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Merge: the titles already in the library, and the IDs of trashed ones a backup item may conflict with.</summary>
    private static async Task<(HashSet<(int MalId, MediaType MediaType)> Active,
            Dictionary<(int MalId, MediaType MediaType), int> TrashedIds)>
        LoadLocalKeysAsync(LibraryDbContext db, CancellationToken ct)
    {
        var active = new HashSet<(int MalId, MediaType MediaType)>();
        var trashed = new Dictionary<(int MalId, MediaType MediaType), int>();
        var rows = await db.LibraryItems.AsNoTracking()
            .Select(i => new { i.Id, i.MalId, i.MediaType, i.DeletedAt })
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var local in rows)
        {
            if (local.DeletedAt is null)
                active.Add((local.MalId, local.MediaType));
            else
                trashed[(local.MalId, local.MediaType)] = local.Id;
        }
        return (active, trashed);
    }

    /// <summary>
    /// Never trusts a CoverLocalPath from the backup file. Points directly to this machine's
    /// canonical cover file if already on disk; otherwise queues the remote download to run
    /// AFTER the SQLite transaction commits.
    /// </summary>
    private void PlanCover(
        LibraryItem entity, MediaType mediaType, ImportBatch batch,
        List<(LibraryItem Entity, MediaType MediaType, string Url)> batchPendingCovers)
    {
        if (entity.Snapshot is not { } snap) return;

        var existingLocal = _coverStore.GetExistingLocalPath(entity.MalId, mediaType);
        if (existingLocal is not null)
        {
            snap.CoverLocalPath = existingLocal;
            batch.ReferencedCovers.Add(Path.GetFullPath(existingLocal));
        }
        else if (HttpUrlGuard.IsTrustedCoverUrl(snap.CoverOriginalUrl))
        {
            batchPendingCovers.Add((entity, mediaType, snap.CoverOriginalUrl!));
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
                _coverStore.SweepUnreferenced(batch.ReferencedCovers);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Import from {Path} saved the library, but finishing its covers failed", filePath);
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
                var path = await _coverStore.EnsureAsync(work.MalId, work.MediaType, work.Url, token)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(path))
                    downloaded.Add((work.LibraryItemId, path));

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
        await using var coverDb = await _libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        foreach (var chunk in byItemId.Keys.Chunk(500))
        {
            var snapshots = await coverDb.Snapshots
                .Where(s => chunk.Contains(s.LibraryItemId))
                .ToListAsync(ct).ConfigureAwait(false);
            foreach (var snap in snapshots)
            {
                if (byItemId.TryGetValue(snap.LibraryItemId, out var resolvedPath))
                    snap.CoverLocalPath = resolvedPath;
            }
            await coverDb.SaveChangesAsync(ct).ConfigureAwait(false);
            coverDb.ChangeTracker.Clear();
        }
    }

    // ── Status reconciliation ──────────────────────────────────────────────────

    /// <summary>
    /// Maps each backup status name to its database <see cref="TrackingStatus.Id"/>, inserting
    /// and saving any custom statuses that don't already exist so item batches can clear the tracker safely.
    /// </summary>
    private static async Task<Dictionary<string, int>> EnsureStatusesAsync(
        LibraryDbContext db, IReadOnlyList<StatusDto> backupStatuses, CancellationToken ct)
    {
        var existing = await db.TrackingStatuses.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        var map = existing.ToDictionary(s => s.Name, s => s.Id, StringComparer.OrdinalIgnoreCase);
        var added = new List<TrackingStatus>();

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
            added.Add(status);
            map[trimmedName] = 0; // reserve name against duplicates in the same backup
        }

        if (added.Count > 0)
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            foreach (var status in added)
                map[status.Name] = status.Id;
            db.ChangeTracker.Clear();
        }

        return map;
    }

    private static int ResolveStatusId(
        Dictionary<string, int> map, string? statusName, MediaType mediaType)
    {
        if (!string.IsNullOrWhiteSpace(statusName) && map.TryGetValue(statusName.Trim(), out var statusId))
            return statusId;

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
        LibraryItemDto dto, MediaType mediaType, Dictionary<string, int> statusIds)
    {
        var sanitizedScore = SanitizeScore(dto.Score);
        var sanitizedRating = SanitizeUserRating(dto.UserRating);

        return new LibraryItem
        {
            MalId = dto.MalId,
            MediaType = mediaType,
            StatusId = ResolveStatusId(statusIds, dto.StatusName, mediaType),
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
