using AniMan.Core.Common;
using AniMan.Core.Domain.Enums;

namespace AniMan.Core.Interfaces;

public enum ImportMode { Merge, Overwrite }

/// <summary>Export phases, in order. Verification confirms the written file can be read back.</summary>
public enum ExportStage { Writing, Verifying }

/// <param name="Stage">Current export phase.</param>
/// <param name="Fraction">Overall completion, 0–1, never decreasing.</param>
/// <param name="Done">Items processed in this phase (0 when the phase has no item count).</param>
/// <param name="Total">Total items in this phase (0 when the phase has no item count).</param>
public sealed record ExportProgress(ExportStage Stage, double Fraction, int Done = 0, int Total = 0);

/// <summary>Import phases, in order. Cover downloads usually dominate the duration.</summary>
public enum ImportStage { Reading, Saving, DownloadingCovers }

/// <param name="Stage">Current phase.</param>
/// <param name="Fraction">Overall completion, 0–1, never decreasing.</param>
/// <param name="Done">Items processed in this phase (0 when the phase has no count).</param>
/// <param name="Total">Items in this phase (0 when the phase has no count).</param>
public sealed record ImportProgress(ImportStage Stage, double Fraction, int Done = 0, int Total = 0);

/// <param name="Imported">Items written to the library from the backup.</param>
/// <param name="Skipped">Items left out: already in the library, duplicated in the file, kept in trash, or invalid.</param>
/// <param name="CoversFailed">Covers that could not be downloaded (the item is imported without one).</param>
/// <param name="Restored">Locally trashed items restored from the trash without overwriting local notes or progress.</param>
public sealed record ImportSummary(int Imported, int Skipped, int CoversFailed, int Restored = 0);

/// <summary>Portable library key: backups identify titles by MAL ID and media type, not local row IDs.</summary>
public readonly record struct MediaKey(int MalId, MediaType MediaType);

/// <summary>User decision when a merge backup contains an active copy of a locally trashed title.</summary>
public enum MergeConflictAction
{
    /// <summary>Leave the local copy in the trash untouched and skip the backup entry.</summary>
    KeepLocalInTrash = 0,

    /// <summary>Restore the local copy from the trash, keeping local notes and progress.</summary>
    RestoreLocal = 1,

    /// <summary>Replace the local trashed copy (and its notes/progress) with the backup's active copy.</summary>
    UseBackup = 2
}

/// <summary>Summary of progress, notes, rating and timestamps for one side of a merge conflict.</summary>
public sealed record MergeConflictCopy(
    int ProgressCount,
    int NoteCount,
    decimal? Rating,
    DateTime UpdatedAtUtc,
    DateTime? DeletedAtUtc = null);

/// <summary>A title that is in the local trash while the backup holds an active copy.</summary>
public sealed record MergeConflict(
    MediaKey Key,
    string Title,
    MergeConflictCopy Local,
    MergeConflictCopy Backup);

/// <summary>One invalid item row found while inspecting a backup file (1-based row index).</summary>
public sealed record BackupRowError(int Row, string Field);

/// <summary>
/// Summary of a validated backup file produced before modifying the library.
/// Passing a service-created review back to <see cref="IExportService.ImportAsync(BackupReview, ImportMode, IProgress{ImportProgress}?, IReadOnlyDictionary{MediaKey, MergeConflictAction}?, CancellationToken)"/>
/// imports the exact validated rows, even if the file on disk changes later.
/// </summary>
public class BackupReview(
    int validCount,
    IReadOnlyList<BackupRowError> errors,
    int duplicateCount = 0,
    int missingMetadataCount = 0,
    int dateOrderWarningCount = 0) : IDisposable
{
    public int ValidCount { get; } = validCount;
    public IReadOnlyList<BackupRowError> Errors { get; } = errors;
    public int DuplicateCount { get; } = duplicateCount;
    public int MissingMetadataCount { get; } = missingMetadataCount;
    public int DateOrderWarningCount { get; } = dateOrderWarningCount;

    public bool IsEmpty => ValidCount == 0 && Errors.Count == 0;
    public bool HasErrors => Errors.Count > 0;
    public bool IsMixed => ValidCount > 0 && Errors.Count > 0;
    public bool CanReplace => ValidCount > 0 && Errors.Count == 0;

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing) { }
}

public interface IExportService
{
    Task<Result> ExportAsync(string filePath, CancellationToken ct = default);

    Task<Result> ExportAsync(
        string filePath, IProgress<ExportProgress>? progress, CancellationToken ct = default);

    Task<Result<BackupReview>> InspectBackupAsync(
        string filePath, IProgress<ImportProgress>? progress = null, CancellationToken ct = default);

    Task<Result<IReadOnlyList<MergeConflict>>> FindMergeConflictsAsync(
        BackupReview review, CancellationToken ct = default);

    Task<Result<ImportSummary>> ImportAsync(
        string filePath, ImportMode mode,
        IProgress<ImportProgress>? progress = null,
        CancellationToken ct = default);

    Task<Result<ImportSummary>> ImportAsync(
        BackupReview review, ImportMode mode,
        IProgress<ImportProgress>? progress = null,
        IReadOnlyDictionary<MediaKey, MergeConflictAction>? conflictResolutions = null,
        CancellationToken ct = default);
}
