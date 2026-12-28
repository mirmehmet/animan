using AniMan.Core.Interfaces;

namespace AniMan.Core.Common;

public enum MergeImportOutcome
{
    Completed,
    Cancelled,
    Failed
}

public sealed record MergeImportResult(
    MergeImportOutcome Outcome,
    ImportSummary? Summary = null,
    ErrorKind ErrorKind = ErrorKind.Unexpected,
    BackupReview? InvalidReview = null)
{
    public static MergeImportResult Completed(ImportSummary summary) =>
        new(MergeImportOutcome.Completed, summary);

    public static MergeImportResult Cancelled() =>
        new(MergeImportOutcome.Cancelled);

    public static MergeImportResult Failed(ErrorKind kind, BackupReview? invalidReview = null) =>
        new(MergeImportOutcome.Failed, ErrorKind: kind, InvalidReview: invalidReview);
}

public interface IMergeImportPrompts
{
    /// <summary>
    /// Shown when active entries in the backup match items in the local trash.
    /// Returns per-item resolutions, or null if the user cancels the merge.
    /// </summary>
    Task<IReadOnlyDictionary<MediaKey, MergeConflictAction>?> ResolveConflictsAsync(
        IReadOnlyList<MergeConflict> conflicts);
}

/// <summary>
/// Safe merge-import sequence: inspect the backup, detect local-trash vs backup-active
/// conflicts before modifying the library, require explicit user choices when conflicts exist,
/// cancel cleanly without touching local data if aborted, and import the exact inspected review.
/// </summary>
public static class MergeImportWorkflow
{
    public static async Task<MergeImportResult> ExecuteAsync(
        string filePath,
        IExportService exportService,
        IMergeImportPrompts prompts,
        Func<BackupReview, IReadOnlyDictionary<MediaKey, MergeConflictAction>?, CancellationToken, Task<Result<ImportSummary>>> runMerge,
        CancellationToken ct = default) =>
        await ExecuteAsync(
            filePath,
            (path, token) => exportService.InspectBackupAsync(path, ct: token),
            exportService, prompts, runMerge, ct);

    public static async Task<MergeImportResult> ExecuteAsync(
        string filePath,
        Func<string, CancellationToken, Task<Result<BackupReview>>> inspectBackup,
        IExportService exportService,
        IMergeImportPrompts prompts,
        Func<BackupReview, IReadOnlyDictionary<MediaKey, MergeConflictAction>?, CancellationToken, Task<Result<ImportSummary>>> runMerge,
        CancellationToken ct = default)
    {
        // Keep SynchronizationContext across awaits: prompts and runMerge interact with UI state.
        var inspected = await inspectBackup(filePath, ct);
        if (!inspected.IsSuccess)
            return MergeImportResult.Failed(inspected.Kind);

        using var review = inspected.Value!;
        return await ExecuteReviewedAsync(review, exportService, prompts, runMerge, ct);
    }

    public static async Task<MergeImportResult> ExecuteReviewedAsync(
        BackupReview review,
        IExportService exportService,
        IMergeImportPrompts prompts,
        Func<BackupReview, IReadOnlyDictionary<MediaKey, MergeConflictAction>?, CancellationToken, Task<Result<ImportSummary>>> runMerge,
        CancellationToken ct = default)
    {
        if (review.ValidCount == 0)
            return MergeImportResult.Failed(ErrorKind.BackupInvalid, review);

        var conflictsResult = await exportService.FindMergeConflictsAsync(review, ct);
        if (!conflictsResult.IsSuccess)
            return MergeImportResult.Failed(conflictsResult.Kind);

        IReadOnlyDictionary<MediaKey, MergeConflictAction>? resolutions = null;
        var conflicts = conflictsResult.Value!;
        if (conflicts.Count > 0)
        {
            resolutions = await prompts.ResolveConflictsAsync(conflicts);
            if (resolutions is null)
                return MergeImportResult.Cancelled();
        }

        var merged = await runMerge(review, resolutions, ct);
        return merged.IsSuccess
            ? MergeImportResult.Completed(merged.Value!)
            : MergeImportResult.Failed(merged.Kind);
    }
}
