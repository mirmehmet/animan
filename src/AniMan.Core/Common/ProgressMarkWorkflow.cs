using AniMan.Core.Interfaces;

namespace AniMan.Core.Common;

public sealed record ClearLaterProgressRequest(
    int Number,
    int LaterMarks,
    bool IsManga,
    int? HiddenAboveTotal = null,
    int HighestMarked = 0);

public enum MarkUpToOutcome
{
    Saved,
    Cancelled,
    Failed
}

public sealed record MarkUpToResult(
    MarkUpToOutcome Outcome,
    TrackingResult? Tracking = null,
    ErrorKind ErrorKind = ErrorKind.Unexpected)
{
    public static MarkUpToResult Saved(TrackingResult tracking) =>
        new(MarkUpToOutcome.Saved, tracking);

    public static MarkUpToResult Cancelled() =>
        new(MarkUpToOutcome.Cancelled);

    public static MarkUpToResult Failed(ErrorKind kind) =>
        new(MarkUpToOutcome.Failed, ErrorKind: kind);
}

/// <summary>
/// Safe bulk "mark up to N" flow: always counts real watched/read rows in the database
/// (including rows hidden when a title's total drops or is unknown), never assumes 0 when
/// counting fails, requires explicit confirmation before removing later marks, and re-verifies
/// under the progress gate before writing.
/// </summary>
public static class ProgressMarkWorkflow
{
    public static async Task<MarkUpToResult> MarkUpToAsync(
        int libraryItemId,
        int target,
        bool isManga,
        ITrackingService tracking,
        SemaphoreSlim progressGate,
        Func<ClearLaterProgressRequest, Task<bool>>? confirmClearLater,
        int? listedTotal = null,
        Action<int>? onSavedUnderGate = null,
        CancellationToken ct = default)
    {
        // Keep SynchronizationContext across awaits: confirmation prompt and UI row sync run on the caller context.
        Result<LaterProgressSummary> initial;
        await progressGate.WaitAsync(ct);
        try
        {
            initial = await tracking.CountMarkedAboveAsync(libraryItemId, target, ct);
        }
        finally
        {
            progressGate.Release();
        }

        if (!initial.IsSuccess)
            return MarkUpToResult.Failed(initial.Kind);

        var confirmedLimit = initial.Value!.Count;
        if (confirmedLimit > 0)
        {
            var confirmed = confirmClearLater is not null
                && await confirmClearLater(BuildRequest(target, initial.Value, isManga, listedTotal));
            if (!confirmed)
                return MarkUpToResult.Cancelled();
        }

        while (true)
        {
            LaterProgressSummary current;
            await progressGate.WaitAsync(ct);
            try
            {
                var recheck = await tracking.CountMarkedAboveAsync(libraryItemId, target, ct);
                if (!recheck.IsSuccess)
                    return MarkUpToResult.Failed(recheck.Kind);

                current = recheck.Value!;
                if (current.Count <= confirmedLimit)
                {
                    var write = isManga
                        ? await tracking.MarkChaptersUpToAsync(libraryItemId, target, ct)
                        : await tracking.MarkUpToHereAsync(libraryItemId, target, ct);
                    if (!write.IsSuccess)
                        return MarkUpToResult.Failed(write.Kind);

                    onSavedUnderGate?.Invoke(target);
                    return MarkUpToResult.Saved(write.Value!);
                }
            }
            finally
            {
                progressGate.Release();
            }

            // Extra marks appeared above target while waiting — re-confirm before clearing them.
            var reconfirmed = confirmClearLater is not null
                && await confirmClearLater(BuildRequest(target, current, isManga, listedTotal));
            if (!reconfirmed)
                return MarkUpToResult.Cancelled();

            confirmedLimit = current.Count;
        }
    }

    private static ClearLaterProgressRequest BuildRequest(
        int target, LaterProgressSummary summary, bool isManga, int? listedTotal)
    {
        int? hiddenAbove = listedTotal is > 0 && summary.HighestNumber > listedTotal
            ? listedTotal
            : null;
        return new ClearLaterProgressRequest(target, summary.Count, isManga, hiddenAbove, summary.HighestNumber);
    }
}
