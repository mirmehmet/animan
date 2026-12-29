using System.Net.Http;
using AniMan.Core.Common;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;
using AniMan.ViewModels.Detail;
using Microsoft.Extensions.Logging.Abstractions;

namespace AniMan.ViewModelTests;

public partial class DetailTests
{
    private readonly Mock<ITrackingService> _tracking = new(MockBehavior.Strict);

    private async Task<DetailViewModel> OpenMangaAsync(int chapters = 10)
    {
        var item = new LibraryItem
        {
            Id = 7, MalId = 27, MediaType = MediaType.Manga,
            Snapshot = new MediaSnapshot { Title = "Test", TotalChapters = chapters },
            Notes = [new Note { Content = "saved" }],
            ChapterProgress = [new ChapterProgress { ChapterNumber = 12, IsRead = true }]
        };
        _tracking.Setup(t => t.GetItemAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<LibraryItem>.Success(item));
        _tracking.Setup(t => t.GetProgressAsync(7, default))
            .ReturnsAsync(Result<ProgressInfo>.Success(new(1, chapters)));
        var vm = new DetailViewModel(_tracking.Object, Mock.Of<ISnapshotService>(),
            Mock.Of<ICatalogService>(), Mock.Of<IHttpClientFactory>(), NullLogger<DetailViewModel>.Instance);
        await vm.InitializeFromArgsAsync(new(27, MediaType.Manga, 7, "Library"));
        return vm;
    }

    [Fact]
    public Task OngoingManga_JumpAcrossPagesOpensNextUnreadChapter() => ViewModelTest.Run(async () =>
    {
        var vm = await OpenMangaAsync(0);
        _tracking.Setup(t => t.CountMarkedAboveAsync(7, 200, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<LaterProgressSummary>.Success(new(0, 0)));
        _tracking.Setup(t => t.MarkChaptersUpToAsync(7, 200, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<TrackingResult>.Success(new(false)));
        _tracking.Setup(t => t.GetProgressAsync(7, default))
            .ReturnsAsync(Result<ProgressInfo>.Success(new(200, 0)));

        vm.ChapterJumpText = "200";
        await vm.JumpToChapterCommand.ExecuteAsync(null);

        vm.WatchedCount.Should().Be(200);
        vm.Pager.Count.Should().Be(201);
        vm.Pager.Loaded.Should().ContainSingle().Which.Number.Should().Be(201);
        vm.Pager.Visible.Single().IsDone.Should().BeFalse();
        vm.Pager.SelectCommand.Execute(vm.Pager.Ranges[1]);
        vm.Pager.Visible.Should().HaveCount(100).And.OnlyContain(r => r.IsDone);
    });

    [Fact]
    public Task LongSeries_KeepsOnlyCurrentRangeAndPendingWrite() => ViewModelTest.Run(async () =>
    {
        var vm = await OpenMangaAsync(2000);
        var pager = vm.Pager;
        pager.Count.Should().Be(2000);
        pager.Ranges.Should().HaveCount(20);
        pager.Loaded.Should().HaveCount(100);
        var row = pager.Visible[0];
        var write = Pending<Result<TrackingResult>>();
        var saved = Pending<bool>();
        row.Toggled += (_, _) => saved.TrySetResult(row.IsDone);
        _tracking.Setup(t => t.SetChapterReadAsync(7, 1, true, default)).Returns(write.Task);
        row.IsDone = true;
        pager.SelectCommand.Execute(pager.Ranges[^1]);
        pager.Loaded.Should().HaveCount(101);
        pager.Visible[0].Number.Should().Be(1901);
        pager.Visible[^1].Number.Should().Be(2000);
        write.SetResult(Result<TrackingResult>.Success(new(false)));
        (await saved.Task).Should().BeTrue();

        _tracking.Setup(t => t.SaveNoteAsync(7, null, 2000, "note", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<Note>.Success(new() { Content = "note", ChapterNumber = 2000 }));
        (await vm.SaveItemNoteAsync(null, 2000, "note")).IsSuccess.Should().BeTrue();
        pager.SelectCommand.Execute(pager.Ranges[1]);
        pager.Loaded.Should().HaveCount(100);
        pager.SelectCommand.Execute(pager.Ranges[0]);
        pager.Visible[0].Should().NotBeSameAs(row);
        pager.Visible[0].IsDone.Should().BeTrue();
        pager.Visible[0].DoneAt.Should().Be(row.DoneAt);
        pager.SelectCommand.Execute(pager.Ranges[^1]);
        pager.Visible[^1].HasNote.Should().BeTrue();
    });

    [Fact]
    public Task AnimePager_OpensFirstGapAndRestoresTitlesAndDatesAcrossBulkChanges() => ViewModelTest.Run(() =>
    {
        var at = new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc);
        var state = new ProgressRowState(new LibraryItem
        {
            Snapshot = new() { TotalEpisodes = 205 },
            EpisodeProgress = Enumerable.Range(1, 150)
                .Select(n => new EpisodeProgress { EpisodeNumber = n, IsWatched = true, WatchedAt = at }).ToList(),
            Notes = [new() { EpisodeNumber = 205, Content = "Saved" }]
        }, false) { Titles = new Dictionary<int, string?> { [205] = "Finale" } };
        using var gate = new SemaphoreSlim(1, 1);
        var pager = new ProgressPager();
        pager.Reset(state, n =>
        {
            var row = new ProgressRowViewModel(_tracking.Object, NullLogger.Instance, gate, false) { Number = n };
            state.Initialize(row);
            return row;
        });
        pager.Visible[0].Number.Should().Be(101);
        state.MarkUpTo(205);
        pager.SelectCommand.Execute(pager.Ranges[2]);
        pager.Visible.Should().HaveCount(5);
        pager.Visible[^1].Title.Should().Be("Finale");
        pager.Visible[^1].HasNote.Should().BeTrue();
        pager.Visible[^1].IsDone.Should().BeTrue();
        state.MarkUpTo(100);
        pager.SelectCommand.Execute(pager.Ranges[0]);
        pager.Visible[^1].DoneAt.Should().Be(at);
        pager.SelectCommand.Execute(pager.Ranges[1]);
        pager.Visible.Should().OnlyContain(r => !r.IsDone && r.DoneAt == null);
        _tracking.VerifyNoOtherCalls();
        return Task.CompletedTask;
    });

    [Fact]
    public Task FailedNoteSave_PreservesDraftAndLastSavedNoteUntilRetry() => ViewModelTest.Run(async () =>
    {
        var vm = await OpenMangaAsync();
        _tracking.SetupSequence(t => t.SaveNoteAsync(7, null, null, "taslak", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<Note>.Failure("write", ErrorKind.LocalData))
            .ReturnsAsync(Result<Note>.Success(new() { Content = "taslak" }));
        var failures = new List<ActionFailedEventArgs>();
        vm.ActionFailed += (_, args) => failures.Add(args);
        vm.SeriesNote = "taslak";

        await vm.SaveSeriesNoteCommand.ExecuteAsync(null);

        vm.HasUnsavedSeriesNote.Should().BeTrue();
        vm.SeriesNote.Should().Be("taslak");
        vm.Item!.Notes.Should().ContainSingle().Which.Content.Should().Be("saved");
        vm.HasSeriesNoteError.Should().BeTrue();
        failures.Should().Equal(new ActionFailedEventArgs("Notify_NoteSaveFailed", ErrorKind.LocalData));

        await vm.SaveSeriesNoteCommand.ExecuteAsync(null);

        vm.HasUnsavedSeriesNote.Should().BeFalse();
        vm.HasSeriesNoteError.Should().BeFalse();
        vm.Item.Notes.Should().ContainSingle().Which.Content.Should().Be("taslak");
        failures.Should().ContainSingle();
    });

    [Fact]
    public Task ShorterTotal_RequiresConfirmationForMarksOutsideVisibleRows() => ViewModelTest.Run(async () =>
    {
        var vm = await OpenMangaAsync();
        vm.Pager.Visible.Should().HaveCount(10);
        _tracking.Setup(t => t.CountMarkedAboveAsync(7, 5, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<LaterProgressSummary>.Success(new(1, 12)));
        ClearLaterProgressRequest? prompt = null;
        vm.ConfirmClearLaterProgress = request =>
        {
            prompt = request;
            return Task.FromResult(false);
        };
        vm.ChapterJumpText = "5";
        await vm.JumpToChapterCommand.ExecuteAsync(null);

        prompt.Should().Be(new ClearLaterProgressRequest(5, 1, true, 10, 12));
        vm.Pager.Visible.Should().OnlyContain(row => !row.IsDone);
        vm.Item!.ChapterProgress.Should().ContainSingle(p => p.ChapterNumber == 12 && p.IsRead);
        _tracking.Verify(t => t.MarkChaptersUpToAsync(It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<CancellationToken>()), Times.Never);
    });

    [Fact]
    public Task FailedMarkCount_ReportsFailureWithoutWriting() => ViewModelTest.Run(async () =>
    {
        var vm = await OpenMangaAsync();
        _tracking.Setup(t => t.CountMarkedAboveAsync(7, 5, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<LaterProgressSummary>.Failure("count", ErrorKind.LocalData));
        ActionFailedEventArgs? failure = null;
        vm.ActionFailed += (_, args) => failure = args;
        vm.ChapterJumpText = "5";
        await vm.JumpToChapterCommand.ExecuteAsync(null);

        failure.Should().Be(new ActionFailedEventArgs("Notify_ProgressSaveFailed", ErrorKind.LocalData));
        vm.ChapterJumpText.Should().Be("5");
        _tracking.Verify(t => t.MarkChaptersUpToAsync(It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<CancellationToken>()), Times.Never);
    });
}
