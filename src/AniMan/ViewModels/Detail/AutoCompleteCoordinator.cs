using AniMan.Core.Domain;

namespace AniMan.ViewModels.Detail;

/// <summary>Details passed to the auto-complete confirmation prompt.</summary>
public sealed record AutoCompleteRequest(int LibraryItemId, bool IsManga);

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
