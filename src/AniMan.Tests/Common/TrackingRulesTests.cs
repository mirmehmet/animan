using AniMan.Core.Common;
using AniMan.Core.Domain;
using FluentAssertions;

namespace AniMan.Tests.Common;

public class TrackingRulesTests
{
    private static readonly DateOnly Today = new(2026, 6, 15);

    [Fact]
    public void ResolveDatesForStatus_FillsMissingDates_WithoutOverwritingExistingDates()
    {
        var started = new DateOnly(2026, 1, 10);
        var completed = new DateOnly(2026, 2, 20);

        TrackingRules.ResolveDatesForStatus(null, null, TrackingStatusIds.Watching, Today)
            .Should().Be(new TrackingDates(Today, null));
        TrackingRules.ResolveDatesForStatus(null, null, TrackingStatusIds.Reading, Today)
            .Should().Be(new TrackingDates(Today, null));
        TrackingRules.ResolveDatesForStatus(null, null, TrackingStatusIds.Completed, Today)
            .Should().Be(new TrackingDates(null, Today));

        // Non-active/non-completed statuses neither invent nor erase dates.
        foreach (var statusId in new[]
        {
            TrackingStatusIds.PlanToWatch, TrackingStatusIds.PlanToRead,
            TrackingStatusIds.OnHold, TrackingStatusIds.Dropped
        })
        {
            TrackingRules.ResolveDatesForStatus(null, null, statusId, Today)
                .Should().Be(new TrackingDates(null, null));
            TrackingRules.ResolveDatesForStatus(started, completed, statusId, Today)
                .Should().Be(new TrackingDates(started, completed));
        }

        // Existing dates stay intact when switching back to Watching or Completed later.
        TrackingRules.ResolveDatesForStatus(started, completed, TrackingStatusIds.Watching, Today)
            .Should().Be(new TrackingDates(started, completed));
        TrackingRules.ResolveDatesForStatus(started, completed, TrackingStatusIds.Completed, Today)
            .Should().Be(new TrackingDates(started, completed));
    }

    [Fact]
    public void ResolveDatesForStatus_PreventsInvertedDateRanges()
    {
        var earlierCompletion = new DateOnly(2025, 5, 1);
        TrackingRules.ResolveDatesForStatus(null, earlierCompletion, TrackingStatusIds.Watching, Today)
            .Should().Be(new TrackingDates(null, earlierCompletion),
                "re-entering Watching must not invent a start date after an older completion date");

        var futureStart = new DateOnly(2026, 8, 1);
        TrackingRules.ResolveDatesForStatus(futureStart, null, TrackingStatusIds.Completed, Today)
            .Should().Be(new TrackingDates(futureStart, futureStart),
                "completion date must never land earlier than an existing start date");
    }

    [Fact]
    public void ResolveStartDateForProgress_OnlyFillsOnNewProgress_AndRespectsExistingDates()
    {
        var started = new DateOnly(2026, 1, 10);
        var earlierCompletion = new DateOnly(2025, 5, 1);

        TrackingRules.ResolveStartDateForProgress(null, null, recordedNewProgress: true, Today)
            .Should().Be(Today);
        TrackingRules.ResolveStartDateForProgress(null, null, recordedNewProgress: false, Today)
            .Should().BeNull("unmarking or rolling back must not invent a start date");
        TrackingRules.ResolveStartDateForProgress(started, null, recordedNewProgress: true, Today)
            .Should().Be(started);
        TrackingRules.ResolveStartDateForProgress(null, earlierCompletion, recordedNewProgress: true, Today)
            .Should().BeNull("progress on an older completed item must not invent StartedAt > CompletedAt");
    }

    [Fact]
    public void IsProgressComplete_RequiresKnownPositiveTotal_AndEveryUnitInRange()
    {
        TrackingRules.IsProgressComplete([1, 2, 3], total: null).Should().BeFalse();
        TrackingRules.IsProgressComplete([1, 2, 3], total: 0).Should().BeFalse();
        TrackingRules.IsProgressComplete([1, 2, 3], total: -5).Should().BeFalse();

        // Missing units cannot be masked by extra marks above total or duplicates.
        TrackingRules.IsProgressComplete([1, 2, 3, 4, 5, 6, 7, 8, 11, 12], total: 10)
            .Should().BeFalse("episodes 9 and 10 are missing even though 10 rows are marked");
        TrackingRules.IsProgressComplete([2, 3, 4, 5, 6, 7, 8, 9, 10, 11], total: 10)
            .Should().BeFalse("episode 1 is missing");
        TrackingRules.IsProgressComplete([0, -1, 1, 1, 2, 2], total: 4)
            .Should().BeFalse("invalid or duplicate numbers cannot satisfy missing episodes");

        TrackingRules.IsProgressComplete([1, 2, 3, 4], total: 4).Should().BeTrue();
        TrackingRules.IsProgressComplete([1, 2, 3, 4, 5], total: 4).Should().BeTrue();
    }

    [Fact]
    public void ShouldPromptAutoComplete_OnlyFiresOnFreshActiveNonCompletedTransition()
    {
        TrackingRules.ShouldPromptAutoComplete(
            TrackingStatusIds.Watching, deletedAt: null, wasCompleteBefore: false, isCompleteAfter: true)
            .Should().BeTrue();

        TrackingRules.ShouldPromptAutoComplete(
            TrackingStatusIds.Completed, deletedAt: null, wasCompleteBefore: false, isCompleteAfter: true)
            .Should().BeFalse("already Completed titles must not re-prompt");

        TrackingRules.ShouldPromptAutoComplete(
            TrackingStatusIds.Watching, deletedAt: DateTime.UtcNow, wasCompleteBefore: false, isCompleteAfter: true)
            .Should().BeFalse("trashed titles must not prompt");

        TrackingRules.ShouldPromptAutoComplete(
            TrackingStatusIds.Watching, deletedAt: null, wasCompleteBefore: true, isCompleteAfter: true)
            .Should().BeFalse("already-complete titles must not prompt again on rollback or extra-mark changes");

        TrackingRules.ShouldPromptAutoComplete(
            TrackingStatusIds.Watching, deletedAt: null, wasCompleteBefore: true, isCompleteAfter: false)
            .Should().BeFalse();
    }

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
