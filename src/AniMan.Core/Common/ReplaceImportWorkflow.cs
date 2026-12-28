using AniMan.Core.Interfaces;

namespace AniMan.Core.Common;

public enum ReplaceImportOutcome
{
    Completed,
    Cancelled,
    Failed
}

public sealed record ReplaceImportResult(
    ReplaceImportOutcome Outcome,
    ImportMode? AppliedMode = null,
    ImportSummary? Summary = null,
    ErrorKind ErrorKind = ErrorKind.Unexpected,
    BackupReview? InvalidReview = null)
{
    public static ReplaceImportResult Completed(ImportMode mode, ImportSummary summary) =>
        new(ReplaceImportOutcome.Completed, mode, summary);

    public static ReplaceImportResult Cancelled() =>
        new(ReplaceImportOutcome.Cancelled);

    public static ReplaceImportResult Failed(ErrorKind kind, BackupReview? invalidReview = null) =>
        new(ReplaceImportOutcome.Failed, ErrorKind: kind, InvalidReview: invalidReview);
}

public interface IReplaceImportPrompts
{
    /// <summary>
    /// Shown when a backup contains both valid and invalid entries. Replace is stopped;
    /// returns true only if the user explicitly chooses to merge the valid entries instead.
    /// </summary>
    Task<bool> OfferMergeForMixedBackupAsync(BackupReview review);

    /// <summary>
    /// Shown before replacing the library, displaying both how many local items will be
    /// deleted and how many valid items will be added from the backup.
    /// </summary>
    Task<bool> ConfirmReplaceAsync(int localItemCount, BackupReview review);
}

/// <summary>
/// Safe replace-import sequence: inspect the backup first, block empty/invalid/mixed
/// files without touching the library, offer Merge only as an explicit user choice for
/// mixed backups, require a real local item count (never assuming 0 on failure), confirm
/// delete and add counts, and import the exact inspected review.
/// </summary>
public static class ReplaceImportWorkflow
{
    public static Task<ReplaceImportResult> ExecuteAsync(
        string filePath,
        IExportService exportService,
        ITrackingService trackingService,
        IReplaceImportPrompts prompts,
        Func<BackupReview, ImportMode, CancellationToken, Task<Result<ImportSummary>>> runImport,
        CancellationToken ct = default) =>
        ExecuteAsync(
            filePath, exportService, trackingService, prompts, mergePrompts: null,
            (review, mode, _, token) => runImport(review, mode, token), ct);

    public static Task<ReplaceImportResult> ExecuteAsync(
        string filePath,
        IExportService exportService,
        ITrackingService trackingService,
        IReplaceImportPrompts prompts,
        IMergeImportPrompts? mergePrompts,
        Func<BackupReview, ImportMode, IReadOnlyDictionary<MediaKey, MergeConflictAction>?, CancellationToken, Task<Result<ImportSummary>>> runImport,
        CancellationToken ct = default) =>
        ExecuteAsync(
            filePath,
            (path, token) => exportService.InspectBackupAsync(path, ct: token),
            exportService, trackingService, prompts, mergePrompts, runImport, ct);

    public static async Task<ReplaceImportResult> ExecuteAsync(
        string filePath,
        Func<string, CancellationToken, Task<Result<BackupReview>>> inspectBackup,
        IExportService exportService,
        ITrackingService trackingService,
        IReplaceImportPrompts prompts,
        IMergeImportPrompts? mergePrompts,
        Func<BackupReview, ImportMode, IReadOnlyDictionary<MediaKey, MergeConflictAction>?, CancellationToken, Task<Result<ImportSummary>>> runImport,
        CancellationToken ct = default)
    {
        // Keep SynchronizationContext across awaits: prompts and runImport interact with UI state.
        var inspected = await inspectBackup(filePath, ct);
        if (!inspected.IsSuccess)
            return ReplaceImportResult.Failed(inspected.Kind);

        using var review = inspected.Value!;

        if (review.IsEmpty)
            return ReplaceImportResult.Failed(ErrorKind.BackupEmptyOverwrite, review);

        if (review.ValidCount == 0)
            return ReplaceImportResult.Failed(ErrorKind.BackupInvalid, review);

        if (review.IsMixed)
        {
            var mergeChosen = await prompts.OfferMergeForMixedBackupAsync(review);
            if (!mergeChosen)
                return ReplaceImportResult.Cancelled();

            if (mergePrompts is not null)
            {
                var resolvedMerge = await MergeImportWorkflow.ExecuteReviewedAsync(
                    review, exportService, mergePrompts,
                    (r, resolutions, token) => runImport(r, ImportMode.Merge, resolutions, token), ct);

                return resolvedMerge.Outcome switch
                {
                    MergeImportOutcome.Completed => ReplaceImportResult.Completed(ImportMode.Merge, resolvedMerge.Summary!),
                    MergeImportOutcome.Cancelled => ReplaceImportResult.Cancelled(),
                    _ => ReplaceImportResult.Failed(resolvedMerge.ErrorKind, resolvedMerge.InvalidReview)
                };
            }

            var merged = await runImport(review, ImportMode.Merge, null, ct);
            return merged.IsSuccess
                ? ReplaceImportResult.Completed(ImportMode.Merge, merged.Value!)
                : ReplaceImportResult.Failed(merged.Kind);
        }

        // Valid backup: require a real local item count before showing delete confirmation.
        // Never assume 0 if counting fails.
        var localCount = await trackingService.CountAllItemsAsync(ct);
        if (!localCount.IsSuccess)
            return ReplaceImportResult.Failed(localCount.Kind);

        var confirmed = await prompts.ConfirmReplaceAsync(localCount.Value, review);
        if (!confirmed)
            return ReplaceImportResult.Cancelled();

        var replaced = await runImport(review, ImportMode.Overwrite, null, ct);
        return replaced.IsSuccess
            ? ReplaceImportResult.Completed(ImportMode.Overwrite, replaced.Value!)
            : ReplaceImportResult.Failed(replaced.Kind);
    }

    /// <summary>Strips leading JSONPath syntax so field names read cleanly in error dialogs.</summary>
    public static string? FormatErrorField(string? field)
    {
        if (string.IsNullOrWhiteSpace(field))
            return null;

        var trimmed = field.Trim();
        if (trimmed == "$")
            return null;

        return trimmed.StartsWith("$.", StringComparison.Ordinal) ? trimmed[2..] : trimmed;
    }
}
