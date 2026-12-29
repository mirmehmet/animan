using AniMan.Core.Common;
using AniMan.Core.Domain;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;

namespace AniMan.ViewModelTests;

public partial class DetailTests
{
    private static TaskCompletionSource<T> Pending<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void SetUpNextTitle()
    {
        _tracking.Setup(t => t.GetItemAsync(8, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<LibraryItem>.Success(new()
            {
                Id = 8, MalId = 28, MediaType = MediaType.Manga, StatusId = TrackingStatusIds.Reading,
                Snapshot = new() { Title = "Next", TotalChapters = 4 }
            }));
        _tracking.Setup(t => t.GetProgressAsync(8, default))
            .ReturnsAsync(Result<ProgressInfo>.Success(new(2, 4)));
    }

    [Fact]
    public Task DelayedDiscoverLookup_CannotRestartNavigationAfterLeaving() => ViewModelTest.Run(async () =>
    {
        var vm = await OpenMangaAsync();
        SetUpNextTitle();
        var lookup = Pending<Result<int?>>();
        _tracking.Setup(t => t.FindItemIdAsync(27, MediaType.Manga, It.IsAny<CancellationToken>()))
            .Returns(lookup.Task);
        var previous = vm.InitializeFromArgsAsync(new(27, MediaType.Manga, null, ""));
        await vm.InitializeFromArgsAsync(new(28, MediaType.Manga, 8, ""));
        lookup.SetResult(Result<int?>.Success(7));
        await previous;
        vm.LibraryItemId.Should().Be(8);
        vm.Item!.Id.Should().Be(8);
        vm.IsLoading.Should().BeFalse();
    });

    [Fact]
    public Task LeavingWhileConfirmingProgress_DoesNotClearMarksOrShowSaveError() => ViewModelTest.Run(async () =>
    {
        var vm = await OpenMangaAsync();
        var confirmation = Pending<bool>();
        _tracking.Setup(t => t.CountMarkedAboveAsync(7, 5, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<LaterProgressSummary>.Success(new(1, 12)));
        vm.ConfirmClearLaterProgress = _ => confirmation.Task;
        var failed = false;
        vm.ActionFailed += (_, _) => failed = true;
        vm.ChapterJumpText = "5";
        var jump = vm.JumpToChapterCommand.ExecuteAsync(null);
        jump.IsCompleted.Should().BeFalse();
        vm.CancelLoads();
        confirmation.SetResult(true);
        await jump;
        failed.Should().BeFalse();
        _tracking.Verify(t => t.MarkChaptersUpToAsync(7, 5, It.IsAny<CancellationToken>()), Times.Never);
    });

    [Fact]
    public Task LateChapterNote_DoesNotAddBadgeToNextTitle() => ViewModelTest.Run(async () =>
    {
        var vm = await OpenMangaAsync();
        SetUpNextTitle();
        var note = Pending<Result<Note>>();
        _tracking.Setup(t => t.SaveNoteAsync(7, null, 1, "old", default)).Returns(note.Task);
        var save = vm.SaveItemNoteAsync(null, 1, "old");
        await vm.InitializeFromArgsAsync(new(28, MediaType.Manga, 8, ""));
        note.SetResult(Result<Note>.Success(new() { Content = "old" }));
        (await save).IsSuccess.Should().BeTrue();
        vm.Pager.Visible[0].HasNote.Should().BeFalse();
        vm.Item!.Notes.Should().BeEmpty();
    });

    [Fact]
    public Task LateProgress_CannotReplaceNextTitleCounters() => ViewModelTest.Run(async () =>
    {
        var vm = await OpenMangaAsync();
        SetUpNextTitle();
        var progress = Pending<Result<ProgressInfo>>();
        _tracking.Setup(t => t.GetProgressAsync(7, default)).Returns(progress.Task);
        var old = vm.InitializeFromArgsAsync(new(27, MediaType.Manga, 7, ""));
        await vm.InitializeFromArgsAsync(new(28, MediaType.Manga, 8, ""));

        progress.SetResult(Result<ProgressInfo>.Success(new(9, 10)));
        await old;

        vm.Item!.Id.Should().Be(8);
        vm.Pager.Visible.Should().HaveCount(4);
        vm.WatchedCount.Should().Be(2);
        vm.TotalCount.Should().Be(4);
    });

    [Fact]
    public Task CancelledLoad_CannotHideNewerLoadingIndicator() => ViewModelTest.Run(async () =>
    {
        var vm = await OpenMangaAsync();
        var first = Pending<Result<LibraryItem>>();
        var second = Pending<Result<LibraryItem>>();
        CancellationToken token = default;
        _tracking.Setup(t => t.GetItemAsync(7, It.IsAny<CancellationToken>()))
            .Callback<int, CancellationToken>((_, ct) => token = ct).Returns(first.Task);
        _tracking.Setup(t => t.GetItemAsync(8, It.IsAny<CancellationToken>())).Returns(second.Task);

        var previous = vm.InitializeFromArgsAsync(new(27, MediaType.Manga, 7, ""));
        var current = vm.InitializeFromArgsAsync(new(28, MediaType.Manga, 8, ""));
        token.IsCancellationRequested.Should().BeTrue();
        first.SetResult(Result<LibraryItem>.Failure("old"));
        await previous;
        vm.IsLoading.Should().BeTrue();
        vm.HasLoadError.Should().BeFalse();

        vm.CancelLoads();
        second.SetCanceled();
        await current;
        vm.IsLoading.Should().BeFalse();
        vm.HasLoadError.Should().BeFalse();
    });

    [Fact]
    public Task RapidStatusClicks_SaveFirstAndLastOnly() => ViewModelTest.Run(async () =>
    {
        var vm = await OpenMangaAsync();
        var first = Pending<Result>();
        _tracking.Setup(t => t.UpdateStatusAsync(7, TrackingStatusIds.OnHold, default)).Returns(first.Task);
        _tracking.Setup(t => t.UpdateStatusAsync(7, TrackingStatusIds.Reading, default)).ReturnsAsync(Result.Success());

        var save = vm.UpdateStatusCommand.ExecuteAsync(TrackingStatusIds.OnHold);
        await vm.UpdateStatusCommand.ExecuteAsync(TrackingStatusIds.Dropped);
        await vm.UpdateStatusCommand.ExecuteAsync(TrackingStatusIds.Reading);
        _tracking.Verify(t => t.UpdateStatusAsync(7, It.IsAny<int>(), default), Times.Once);
        first.SetResult(Result.Success());
        await save;

        vm.CurrentStatusId.Should().Be(TrackingStatusIds.Reading);
        vm.Item!.StatusId.Should().Be(vm.CurrentStatusId);
        _tracking.Verify(t => t.UpdateStatusAsync(7, It.IsAny<int>(), default), Times.Exactly(2));
    });

    [Fact]
    public Task LateStatusSave_DoesNotChangeNextTitle() => ViewModelTest.Run(async () =>
    {
        var vm = await OpenMangaAsync();
        SetUpNextTitle();
        var first = Pending<Result>();
        _tracking.Setup(t => t.UpdateStatusAsync(7, TrackingStatusIds.OnHold, default)).Returns(first.Task);
        var save = vm.UpdateStatusCommand.ExecuteAsync(TrackingStatusIds.OnHold);
        await vm.InitializeFromArgsAsync(new(28, MediaType.Manga, 8, ""));
        first.SetResult(Result.Success());
        await save;

        vm.CurrentStatusId.Should().Be(TrackingStatusIds.Reading);
        vm.Item!.StatusId.Should().Be(TrackingStatusIds.Reading);
    });

    [Fact]
    public Task RapidRowToggle_PersistsLastCheckboxState() => ViewModelTest.Run(async () =>
    {
        var vm = await OpenMangaAsync();
        var row = vm.Pager.Visible[0];
        var first = Pending<Result<TrackingResult>>();
        var finished = Pending<bool>();
        row.Toggled += (_, _) => finished.TrySetResult(row.IsDone);
        _tracking.Setup(t => t.SetChapterReadAsync(7, 1, true, default)).Returns(first.Task);
        _tracking.Setup(t => t.SetChapterReadAsync(7, 1, false, default))
            .ReturnsAsync(Result<TrackingResult>.Success(new(false)));

        row.IsDone = true;
        row.IsDone = false;
        _tracking.Verify(t => t.SetChapterReadAsync(7, 1, false, default), Times.Never);
        first.SetResult(Result<TrackingResult>.Success(new(false)));

        (await finished.Task).Should().BeFalse();
        row.DoneAt.Should().BeNull();
        _tracking.Verify(t => t.SetChapterReadAsync(7, 1, false, default), Times.Once);
    });

    [Fact]
    public Task RatingWrites_AreSerializedAndRevertingToOriginalStillSaves() => ViewModelTest.Run(async () =>
    {
        var vm = await OpenMangaAsync();
        var first = Pending<Result>();
        _tracking.Setup(t => t.SetRatingAsync(7, 8m, default)).Returns(first.Task);
        _tracking.Setup(t => t.SetRatingAsync(7, null, default)).ReturnsAsync(Result.Success());

        var save = vm.SetRatingCommand.ExecuteAsync("8");
        var clear = vm.SetRatingCommand.ExecuteAsync("");
        _tracking.Verify(t => t.SetRatingAsync(7, null, default), Times.Never);
        first.SetResult(Result.Success());
        await Task.WhenAll(save, clear);

        _tracking.Verify(t => t.SetRatingAsync(7, null, default), Times.Once);
        vm.UserRating.Should().BeNull();
        vm.Item!.UserRating.Should().BeNull();
    });

    [Fact]
    public Task FailedSecondRating_RetainsLastSuccessfulWrite() => ViewModelTest.Run(async () =>
    {
        var vm = await OpenMangaAsync();
        var first = Pending<Result>();
        _tracking.Setup(t => t.SetRatingAsync(7, 6m, default)).Returns(first.Task);
        _tracking.Setup(t => t.SetRatingAsync(7, 9m, default))
            .ReturnsAsync(Result.Failure("write", ErrorKind.LocalData));
        var save = vm.SetRatingCommand.ExecuteAsync("6");
        var last = vm.SetRatingCommand.ExecuteAsync("9");
        vm.HasPendingRating.Should().BeTrue();
        first.SetResult(Result.Success());
        await Task.WhenAll(save, last);
        vm.HasPendingRating.Should().BeFalse();
        vm.UserRating.Should().Be(6m);
        vm.Item!.UserRating.Should().Be(6m);
    });

    [Fact]
    public Task ClosingDuringNoteSave_PersistsLatestTextAndDrainsOldWrite() => ViewModelTest.Run(async () =>
    {
        var vm = await OpenMangaAsync();
        var first = Pending<Result<Note>>();
        _tracking.Setup(t => t.SaveNoteAsync(7, null, null, "draft", default)).Returns(first.Task);
        _tracking.Setup(t => t.SaveNoteAsync(7, null, null, "saved", default))
            .ReturnsAsync(Result<Note>.Success(new() { Content = "saved" }));
        vm.SeriesNote = "draft";
        var save = vm.SaveSeriesNoteCommand.ExecuteAsync(null);
        vm.SeriesNote = "saved";
        vm.HasUnsavedSeriesNote.Should().BeTrue();
        first.SetResult(Result<Note>.Success(new() { Content = "draft" }));
        vm.SaveSeriesNoteBlocking().IsSuccess.Should().BeTrue();
        _tracking.Verify(t => t.SaveNoteAsync(7, null, null, "saved", default), Times.Once);
        await save;
        vm.HasUnsavedSeriesNote.Should().BeFalse();
        vm.Item!.Notes.Single().Content.Should().Be("saved");
    });

    [Fact]
    public Task ShutdownRating_FailedWriteIsReportedAndCanBeRetried() => ViewModelTest.Run(async () =>
    {
        var vm = await OpenMangaAsync();
        _tracking.SetupSequence(t => t.SetRatingAsync(7, 9m, default))
            .ReturnsAsync(Result.Failure("write", ErrorKind.LocalData))
            .ReturnsAsync(Result.Success());
        vm.SaveRatingBlocking(9m).IsSuccess.Should().BeFalse();
        vm.UserRating.Should().BeNull();
        vm.SaveRatingBlocking(9m).IsSuccess.Should().BeTrue();
        vm.UserRating.Should().Be(9m);
    });

    [Fact]
    public Task ShutdownRating_LateUiContinuationCannotRestoreOldValue() => ViewModelTest.Run(async () =>
    {
        var vm = await OpenMangaAsync();
        var first = Pending<Result>();
        _tracking.Setup(t => t.SetRatingAsync(7, 6m, default)).Returns(first.Task);
        _tracking.Setup(t => t.SetRatingAsync(7, 9m, default)).ReturnsAsync(Result.Success());
        var save = vm.SetRatingCommand.ExecuteAsync("6");
        first.SetResult(Result.Success());
        // The old write has finished, but its dispatcher continuation is still queued.
        vm.SaveRatingBlocking(9m);
        await save;
        vm.UserRating.Should().Be(9m);
        vm.Item!.UserRating.Should().Be(9m);
    });

    [Fact]
    public Task ShutdownNote_SuccessfulRetrySupersedesDelayedFailure() => ViewModelTest.Run(async () =>
    {
        var vm = await OpenMangaAsync();
        var first = Pending<Result<Note>>();
        _tracking.SetupSequence(t => t.SaveNoteAsync(7, null, null, "latest", default))
            .Returns(first.Task)
            .ReturnsAsync(Result<Note>.Success(new() { Content = "latest" }));
        vm.SeriesNote = "latest";
        var save = vm.SaveSeriesNoteCommand.ExecuteAsync(null);
        first.SetResult(Result<Note>.Failure("save", ErrorKind.LocalData));
        vm.SaveSeriesNoteBlocking().IsSuccess.Should().BeTrue();
        await save;
        vm.HasSeriesNoteError.Should().BeFalse();
        vm.HasUnsavedSeriesNote.Should().BeFalse();
        vm.Item!.Notes.Single().Content.Should().Be("latest");
    });

    [Fact]
    public Task ShutdownNote_FailureKeepsDraftForRetry() => ViewModelTest.Run(async () =>
    {
        var vm = await OpenMangaAsync();
        _tracking.SetupSequence(t => t.SaveNoteAsync(7, null, null, "latest", default))
            .ReturnsAsync(Result<Note>.Failure("save", ErrorKind.LocalData))
            .ReturnsAsync(Result<Note>.Success(new() { Content = "latest" }));
        vm.SeriesNote = "latest";
        vm.SaveSeriesNoteBlocking().IsSuccess.Should().BeFalse();
        vm.HasUnsavedSeriesNote.Should().BeTrue();
        vm.Item!.Notes.Single().Content.Should().Be("saved");
        vm.SaveSeriesNoteBlocking().IsSuccess.Should().BeTrue();
        vm.HasUnsavedSeriesNote.Should().BeFalse();
        vm.Item.Notes.Single().Content.Should().Be("latest");
    });
}
