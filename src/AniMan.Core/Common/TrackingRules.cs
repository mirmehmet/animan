using AniMan.Core.Domain;

namespace AniMan.Core.Common;

/// <summary>Resolved start and completion dates for a library title.</summary>
public readonly record struct TrackingDates(DateOnly? StartedAt, DateOnly? CompletedAt);

/// <summary>Details passed to the auto-complete confirmation prompt.</summary>
public sealed record AutoCompleteRequest(int LibraryItemId, bool IsManga);

/// <summary>
/// Single source of truth for tracking start/completion dates and completion decisions
/// shared by library additions, status changes, single-row toggles and bulk progress updates.
/// </summary>
public static class TrackingRules
{
    public static bool IsActiveProgressStatus(int statusId) =>
        statusId is TrackingStatusIds.Watching or TrackingStatusIds.Reading;

    /// <summary>
    /// Resolves <c>StartedAt</c> and <c>CompletedAt</c> for a status assignment without ever
    /// overwriting existing dates or creating an inverted date range (<c>CompletedAt &lt; StartedAt</c>).
    /// </summary>
    public static TrackingDates ResolveDatesForStatus(
        DateOnly? currentStartedAt,
        DateOnly? currentCompletedAt,
        int statusId,
        DateOnly today)
    {
        var startedAt = currentStartedAt;
        var completedAt = currentCompletedAt;

        if (IsActiveProgressStatus(statusId))
        {
            if (startedAt is null && (completedAt is null || today <= completedAt.Value))
                startedAt = today;
        }
        else if (statusId == TrackingStatusIds.Completed)
        {
            if (completedAt is null)
                completedAt = startedAt is { } s && today < s ? s : today;
        }

        return new TrackingDates(startedAt, completedAt);
    }

    /// <summary>
    /// Resolves <c>StartedAt</c> after a progress write. Only newly recorded progress fills a
    /// missing start date; unmarking or rolling back never invents one, existing dates are kept,
    /// and a start date is never invented after an already-recorded completion date.
    /// </summary>
    public static DateOnly? ResolveStartDateForProgress(
        DateOnly? currentStartedAt,
        DateOnly? currentCompletedAt,
        bool recordedNewProgress,
        DateOnly today)
    {
        if (!recordedNewProgress || currentStartedAt is not null)
            return currentStartedAt;

        if (currentCompletedAt is { } completed && today > completed)
            return null;

        return today;
    }

    /// <summary>True only when the title has a definite positive episode/chapter total.</summary>
    public static bool IsTotalKnown(int? total) => total is > 0;

    /// <summary>
    /// True when the title has a known positive total and every episode/chapter from <c>1</c>
    /// through <paramref name="total"/> is marked done. Gaps cannot be masked by extra marks above total.
    /// </summary>
    public static bool IsProgressComplete(IEnumerable<int> markedNumbers, int? total)
    {
        if (total is not > 0)
            return false;

        var covered = new HashSet<int>();
        foreach (var number in markedNumbers)
        {
            if (number >= 1 && number <= total.Value)
                covered.Add(number);
        }

        return covered.Count == total.Value;
    }

    /// <summary>
    /// Equivalent overload when the caller already counted distinct marked units in <c>1..total</c>.
    /// </summary>
    public static bool IsProgressComplete(int distinctMarkedInRange, int? total) =>
        total is > 0 && distinctMarkedInRange >= total.Value;

    /// <summary>
    /// Prompts for completion only on a fresh transition into full <c>1..total</c> completion
    /// for an active title that is not already marked Completed.
    /// </summary>
    public static bool ShouldPromptAutoComplete(
        int statusId,
        DateTime? deletedAt,
        bool wasCompleteBefore,
        bool isCompleteAfter) =>
        deletedAt is null
        && statusId != TrackingStatusIds.Completed
        && !wasCompleteBefore
        && isCompleteAfter;
}

/// <summary>
/// Serializes auto-complete confirmation prompts for a detail page so rapid single/bulk
/// actions cannot stack duplicate dialogs or apply completion after navigation/status changes.
/// </summary>
public sealed class AutoCompleteCoordinator
{
    private bool _promptOpen;

    public bool IsPromptOpen => _promptOpen;

    public async Task<bool> TryPromptAsync(
        int itemId,
        bool isManga,
        bool autoCompleteNeeded,
        Func<int> getCurrentItemId,
        Func<int> getCurrentStatusId,
        Func<AutoCompleteRequest, Task<bool>>? confirmAsync,
        Func<int, Task> markCompletedAsync)
    {
        if (!autoCompleteNeeded || itemId <= 0 || _promptOpen || confirmAsync is null)
            return false;

        if (getCurrentItemId() != itemId || getCurrentStatusId() == TrackingStatusIds.Completed)
            return false;

        _promptOpen = true;
        try
        {
            // Keep SynchronizationContext across awaits: dialog and ViewModel status command run on caller context.
            var accepted = await confirmAsync(new AutoCompleteRequest(itemId, isManga));
            if (!accepted)
                return false;

            if (getCurrentItemId() != itemId || getCurrentStatusId() == TrackingStatusIds.Completed)
                return false;

            await markCompletedAsync(itemId);
            return true;
        }
        finally
        {
            _promptOpen = false;
        }
    }
}
