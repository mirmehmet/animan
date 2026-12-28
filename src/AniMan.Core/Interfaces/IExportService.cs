using AniMan.Core.Common;

namespace AniMan.Core.Interfaces;

public enum ImportMode { Merge, Overwrite }

/// <summary>Import phases, in order. Cover downloads usually dominate the duration.</summary>
public enum ImportStage { Reading, Saving, DownloadingCovers }

/// <param name="Stage">Current phase.</param>
/// <param name="Fraction">Overall completion, 0–1, never decreasing.</param>
/// <param name="Done">Items processed in this phase (0 when the phase has no count).</param>
/// <param name="Total">Items in this phase (0 when the phase has no count).</param>
public sealed record ImportProgress(ImportStage Stage, double Fraction, int Done = 0, int Total = 0);

/// <param name="Imported">Items written to the library.</param>
/// <param name="Skipped">Items left out: already in the library, duplicated in the file, or invalid.</param>
/// <param name="CoversFailed">Covers that could not be downloaded (the item is imported without one).</param>
public sealed record ImportSummary(int Imported, int Skipped, int CoversFailed);

/// <summary>One invalid item row found while inspecting a backup file (1-based row index).</summary>
public sealed record BackupRowError(int Row, string Field);

/// <summary>
/// Summary of a validated backup file produced before modifying the library.
/// Passing a service-created review back to <see cref="IExportService.ImportAsync(BackupReview, ImportMode, IProgress{ImportProgress}?, CancellationToken)"/>
/// imports the exact validated rows, even if the file on disk changes later.
/// </summary>
public class BackupReview(
    int validCount,
    IReadOnlyList<BackupRowError> errors,
    int duplicateCount = 0,
    int missingMetadataCount = 0,
    int dateOrderWarningCount = 0)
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
}

public interface IExportService
{
    Task<Result> ExportAsync(string filePath, CancellationToken ct = default);

    Task<Result<BackupReview>> InspectBackupAsync(string filePath, CancellationToken ct = default);

    Task<Result<ImportSummary>> ImportAsync(
        string filePath, ImportMode mode,
        IProgress<ImportProgress>? progress = null,
        CancellationToken ct = default);

    Task<Result<ImportSummary>> ImportAsync(
        BackupReview review, ImportMode mode,
        IProgress<ImportProgress>? progress = null,
        CancellationToken ct = default);
}
