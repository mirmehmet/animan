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

    private async Task<DetailViewModel> OpenMangaAsync()
    {
        var item = new LibraryItem
        {
            Id = 7, MalId = 27, MediaType = MediaType.Manga,
            Snapshot = new MediaSnapshot { Title = "Test", TotalChapters = 10 },
            Notes = [new Note { Content = "saved" }],
            ChapterProgress = [new ChapterProgress { ChapterNumber = 12, IsRead = true }]
        };
        _tracking.Setup(t => t.GetItemAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<LibraryItem>.Success(item));
        _tracking.Setup(t => t.GetProgressAsync(7, default))
            .ReturnsAsync(Result<ProgressInfo>.Success(new(1, 10)));
        var vm = new DetailViewModel(_tracking.Object, Mock.Of<ISnapshotService>(),
            Mock.Of<ICatalogService>(), Mock.Of<IHttpClientFactory>(), NullLogger<DetailViewModel>.Instance);
        await vm.InitializeFromArgsAsync(new(27, MediaType.Manga, 7, "Library"));
        return vm;
    }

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
        vm.Rows.Should().HaveCount(10);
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
        vm.Rows.Should().OnlyContain(row => !row.IsDone);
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
