using AniMan.Core.Common;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;

namespace AniMan.ViewModelTests;

public class SettingsTests
{
    [Fact]
    public Task FailedStartupPageSave_RestoresSelectionAndShowsOneNotice() => ViewModelTest.Run(async () =>
    {
        var services = new TestServices();
        services.Settings.Setup(s => s.GetThemeAsync(default)).ReturnsAsync("system");
        services.Settings.Setup(s => s.GetFontAsync(default)).ReturnsAsync("Segoe UI");
        services.Settings.Setup(s => s.GetLanguageAsync(default)).ReturnsAsync("en");
        services.Settings.Setup(s => s.GetStartupPageAsync(default)).ReturnsAsync("Manga");
        services.Tracking.Setup(t => t.GetTrashAsync(default))
            .ReturnsAsync(Result<IReadOnlyList<LibraryItem>>.Success([]));
        services.Settings.Setup(s => s.SetStartupPageAsync("Anime", default))
            .ThrowsAsync(new InvalidOperationException("write"));
        var vm = services.CreateSettings();
        await vm.InitializeAsync();

        vm.SelectedStartupPageOption = vm.StartupPageOptions.Single(p => p.Key == "Anime");

        vm.SelectedStartupPageOption!.Key.Should().Be("Manga");
        services.Settings.Verify(s => s.SetStartupPageAsync(It.IsAny<string>(), default), Times.Once);
        services.Notices.Invocations.Should().ContainSingle(i => i.Method.Name == "Show");
    });

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(17)]
    public Task Replace_UsesActualCountAndStopsBeforeConfirmationOnReadError(int? count) =>
        ViewModelTest.Run(async () =>
        {
            var services = new TestServices();
            var vm = services.CreateSettings();
            services.Tracking.Setup(t => t.CountAllItemsAsync(default)).ReturnsAsync(count.HasValue
                ? Result<int>.Success(count.Value)
                : Result<int>.Failure("count", ErrorKind.LocalData));
            var prompts = new Mock<IReplaceImportPrompts>(MockBehavior.Strict);
            if (count.HasValue)
                prompts.Setup(p => p.ConfirmReplaceAsync(count.Value, It.Is<BackupReview>(r => r.ValidCount == 2)))
                    .ReturnsAsync(false);

            var outcome = await vm.RunSafeReplaceImportAsync("synthetic.AniMan",
                (_, _) => Task.FromResult(Result<BackupReview>.Success(new(2, []))),
                prompts.Object, Mock.Of<IMergeImportPrompts>(),
                (_, _, _, _) => throw new InvalidOperationException("Import must not start."));

            if (count.HasValue)
            {
                outcome.Outcome.Should().Be(ReplaceImportOutcome.Cancelled);
                prompts.Verify(p => p.ConfirmReplaceAsync(count.Value, It.IsAny<BackupReview>()), Times.Once);
            }
            else
            {
                outcome.Outcome.Should().Be(ReplaceImportOutcome.Failed);
                outcome.ErrorKind.Should().Be(ErrorKind.LocalData);
                prompts.VerifyNoOtherCalls();
            }
        });

    [Fact]
    public Task FailedTrashRead_DisablesChangesUntilRetry() => ViewModelTest.Run(async () =>
    {
        var services = new TestServices();
        var vm = services.CreateSettings();
        services.Tracking.SetupSequence(t => t.GetTrashAsync(default))
            .ReturnsAsync(Result<IReadOnlyList<LibraryItem>>.Success([new() { Id = 7 }]))
            .ReturnsAsync(Result<IReadOnlyList<LibraryItem>>.Failure("read", ErrorKind.LocalData))
            .ReturnsAsync(Result<IReadOnlyList<LibraryItem>>.Success([]));

        await vm.LoadTrashCommand.ExecuteAsync(null);
        vm.CanManageTrash.Should().BeTrue();
        await vm.LoadTrashCommand.ExecuteAsync(null);
        vm.TrashItems.Should().ContainSingle().Which.Id.Should().Be(7);
        vm.TrashErrorMessage.Should().NotBeNullOrEmpty();
        vm.CanManageTrash.Should().BeFalse();
        vm.IsTrashEmpty.Should().BeFalse();

        await vm.LoadTrashCommand.ExecuteAsync(null);
        vm.TrashErrorMessage.Should().BeNull();
        vm.IsTrashEmpty.Should().BeTrue();
        vm.CanManageTrash.Should().BeTrue();
    });
}
