using AniMan.Core.Domain;
using AniMan.ViewModels.Detail;

namespace AniMan.ViewModelTests;

public class AutoCompleteCoordinatorTests
{
    [Fact]
    public async Task AutoCompleteCoordinator_SuppressesConcurrentDuplicatePrompts_AndGuardsNavigation()
    {
        var coordinator = new AutoCompleteCoordinator();
        var currentItemId = 42;
        var currentStatusId = TrackingStatusIds.Watching;
        var promptCalls = 0;
        var completedItemIds = new List<int>();
        var firstPromptGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = coordinator.TryPromptAsync(
            itemId: 42, isManga: false, autoCompleteNeeded: true,
            () => currentItemId, () => currentStatusId,
            _ => { promptCalls++; return firstPromptGate.Task; },
            id => { completedItemIds.Add(id); currentStatusId = TrackingStatusIds.Completed; return Task.CompletedTask; });

        coordinator.IsPromptOpen.Should().BeTrue();

        // Overlapping trigger while the first confirmation dialog is open is ignored.
        var duplicate = await coordinator.TryPromptAsync(
            itemId: 42, isManga: false, autoCompleteNeeded: true,
            () => currentItemId, () => currentStatusId,
            _ => { promptCalls++; return Task.FromResult(true); },
            id => { completedItemIds.Add(id); return Task.CompletedTask; });

        duplicate.Should().BeFalse();
        promptCalls.Should().Be(1);

        firstPromptGate.SetResult(true);
        (await first).Should().BeTrue();
        completedItemIds.Should().Equal(42);
        coordinator.IsPromptOpen.Should().BeFalse();

        // Now that the item is Completed, another trigger does not open a dialog.
        var afterCompleted = await coordinator.TryPromptAsync(
            itemId: 42, isManga: false, autoCompleteNeeded: true,
            () => currentItemId, () => currentStatusId,
            _ => { promptCalls++; return Task.FromResult(true); },
            id => { completedItemIds.Add(id); return Task.CompletedTask; });

        afterCompleted.Should().BeFalse();
        promptCalls.Should().Be(1);

        // Navigating to a different item while the prompt is open prevents marking the wrong title Completed.
        currentItemId = 77;
        currentStatusId = TrackingStatusIds.Watching;
        var navGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var navPrompt = coordinator.TryPromptAsync(
            itemId: 77, isManga: true, autoCompleteNeeded: true,
            () => currentItemId, () => currentStatusId,
            _ => { promptCalls++; return navGate.Task; },
            id => { completedItemIds.Add(id); return Task.CompletedTask; });

        currentItemId = 99;
        navGate.SetResult(true);
        (await navPrompt).Should().BeFalse();
        completedItemIds.Should().Equal(42);
        coordinator.IsPromptOpen.Should().BeFalse();
    }
}
