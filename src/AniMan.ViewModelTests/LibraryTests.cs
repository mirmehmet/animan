using AniMan.Core.Common;
using AniMan.Core.Domain;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;
using AniMan.Core.Library;
using Section = AniMan.Core.Common.Result<AniMan.Core.Library.DashboardSection>;
using AniMan.ViewModels.Dashboard;
using AniMan.ViewModels.Library;
using System.Net.Http;
using Overview = AniMan.Core.Common.Result<System.Collections.Generic.IReadOnlyList<AniMan.Core.Interfaces.LibraryOverviewItem>>;

namespace AniMan.ViewModelTests;

public class LibraryTests
{
    [Fact]
    public Task ExternalFilter_ReplacesSearchAndChips_ClearKeepsNewSearch() => ViewModelTest.Run(async () =>
    {
        var services = new TestServices();
        var settings = services.Settings.Object;
        var vm = new AnimeLibraryViewModel(services.Tracking.Object, settings,
            new LibraryLayoutViewModel(settings, services.Notices.Object), services.Version.Object);
        var first = Entry(MediaType.Anime, 1, "Alpha");
        var second = Entry(MediaType.Anime, 2, "Beta");
        first.Item.Snapshot!.Genres = """["Drama"]""";
        second.Item.Snapshot!.Genres = """["Action"]""";
        services.Tracking.Setup(t => t.GetLibraryOverviewAsync(MediaType.Anime, default))
            .ReturnsAsync(Overview.Success([first, second]));
        await vm.LoadCommand.ExecuteAsync(null);

        vm.ApplyExternalFilter(new(MediaType.Anime, Genre: "Drama"));
        vm.SearchQuery = "Alpha";
        vm.ApplyExternalFilter(new(MediaType.Anime, Genre: "action"));
        vm.SearchQuery.Should().BeEmpty();
        vm.Items.Should().ContainSingle().Which.Title.Should().Be("Beta");

        vm.SearchQuery = "Alpha";
        vm.Items.Should().BeEmpty();
        vm.ClearFiltersCommand.Execute(null);
        vm.ActiveFilters.Should().BeEmpty();
        vm.Items.Should().ContainSingle().Which.Title.Should().Be("Alpha");
    });

    private static LibraryOverviewItem Entry(MediaType type, int id, string title) =>
        new(new LibraryItem
        {
            Id = id, MediaType = type,
            StatusId = type == MediaType.Anime ? TrackingStatusIds.Watching : TrackingStatusIds.Reading,
            Snapshot = new MediaSnapshot { Title = title, TotalEpisodes = 10, TotalChapters = 25 }
        }, 3);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task OlderRefresh_CannotOverwriteNewLibraryVersion(bool dashboard) => ViewModelTest.Run(async () =>
    {
        var services = new TestServices();
        var first = new TaskCompletionSource<Overview>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldSection = new TaskCompletionSource<Section>(TaskCreationOptions.RunContinuationsAsynchronously);
        services.Tracking.SetupSequence(t => t.GetDashboardAsync(MediaType.Anime, default))
            .Returns(oldSection.Task)
            .ReturnsAsync(Section.Success(new(1, 1, 0, [new(2, MediaType.Anime, "Latest", null)])));
        services.Tracking.Setup(t => t.GetDashboardAsync(MediaType.Manga, default))
            .ReturnsAsync(Section.Success(new(0, 0, 0, [])));
        var tracking = services.Tracking.Object;
        var version = services.Version.Object;
        services.Tracking.SetupSequence(t => t.GetLibraryOverviewAsync(MediaType.Anime, default))
            .Returns(first.Task)
            .ReturnsAsync(Overview.Success([Entry(MediaType.Anime, 2, "Latest")]));
        using var home = new DashboardViewModel(tracking, Mock.Of<ICatalogService>(),
            Mock.Of<IHttpClientFactory>(), version);
        var settings = services.Settings.Object;
        var library = new AnimeLibraryViewModel(tracking, settings,
            new LibraryLayoutViewModel(settings, services.Notices.Object), version);
        var command = dashboard ? home.LoadLibraryCommand : library.LoadCommand;

        var old = command.ExecuteAsync(null);
        old.IsCompleted.Should().BeFalse();
        services.Version.SetupGet(v => v.Current).Returns(1);
        await command.ExecuteAsync(null);
        first.SetResult(Overview.Success([Entry(MediaType.Anime, 1, "Old")]));
        oldSection.SetResult(Section.Success(new(1, 1, 0, [new(1, MediaType.Anime, "Old", null)])));
        await old;

        if (dashboard)
            home.ContinueWatchingItems.Should().ContainSingle().Which.Id.Should().Be(2);
        else
            library.Items.Should().ContainSingle().Which.LibraryItemId.Should().Be(2);
    });

    [Theory]
    [InlineData(MediaType.Manga)]
    [InlineData(MediaType.Anime)]
    public Task FailedRefresh_PreservesFilteredCardsAndCountsUntilSuccessfulRetry(MediaType type) =>
        ViewModelTest.Run(async () =>
        {
            var services = new TestServices();
            var layout = new LibraryLayoutViewModel(services.Settings.Object, services.Notices.Object);
            var tracking = services.Tracking.Object;
            var settings = services.Settings.Object;
            var version = services.Version.Object;
            LibraryViewModelBase vm = type == MediaType.Anime
                ? new AnimeLibraryViewModel(tracking, settings, layout, version)
                : new MangaLibraryViewModel(tracking, settings, layout, version);
            var failed = Overview.Failure("read", ErrorKind.LocalData);
            services.Tracking.SetupSequence(t => t.GetLibraryOverviewAsync(type, default))
                .ReturnsAsync(failed)
                .ReturnsAsync(Overview.Success([Entry(type, 1, "Alpha"), Entry(type, 2, "Beta")]))
                .ReturnsAsync(failed)
                .ReturnsAsync(Overview.Success([]));

            await vm.LoadCommand.ExecuteAsync(null);
            vm.IsEmptyLibrary.Should().BeFalse();
            vm.LoadErrorMessage.Should().NotBeNullOrEmpty();

            await vm.LoadCommand.ExecuteAsync(null);
            vm.ResultCountText.Should().Be("2");
            vm.SearchQuery = "Beta";
            vm.ResultCountText.Should().Be("1 / 2");
            var card = vm.Items.Should().ContainSingle().Which;
            card.LibraryItemId.Should().Be(2);
            card.ProgressWatched.Should().Be(3);
            card.ProgressTotal.Should().Be(type == MediaType.Anime ? 10 : 25);

            services.Version.SetupGet(v => v.Current).Returns(1);
            await vm.LoadCommand.ExecuteAsync(null);
            vm.LoadErrorMessage.Should().NotBeNullOrEmpty();
            vm.Items.Should().ContainSingle().Which.Should().BeSameAs(card);
            vm.ResultCountText.Should().Be("1 / 2");

            await vm.LoadCommand.ExecuteAsync(null);
            vm.LoadErrorMessage.Should().BeNull();
            vm.IsEmptyLibrary.Should().BeTrue();
            vm.Items.Should().BeEmpty();
        });

    [Theory]
    [InlineData(MediaType.Anime)]
    [InlineData(MediaType.Manga)]
    public Task Dashboard_PartialReadNeverReplacesLastSuccessfulSummary(MediaType failedType) =>
        ViewModelTest.Run(async () =>
        {
            var services = new TestServices();
            using var vm = new DashboardViewModel(services.Tracking.Object, Mock.Of<ICatalogService>(),
                Mock.Of<IHttpClientFactory>(), services.Version.Object);
            foreach (var type in new[] { MediaType.Anime, MediaType.Manga })
            {
                var empty = Section.Success(new(0, 0, 0, []));
                var partial = type == failedType ? Section.Failure("read", ErrorKind.LocalData) : empty;
                services.Tracking.SetupSequence(t => t.GetDashboardAsync(type, default))
                    .ReturnsAsync(partial)
                    .ReturnsAsync(Section.Success(new(1, 1, 0, [new(1, type, type.ToString(), null)])))
                    .ReturnsAsync(partial)
                    .ReturnsAsync(empty);
            }

            await vm.LoadLibraryCommand.ExecuteAsync(null);
            vm.LibraryErrorMessage.Should().NotBeNullOrEmpty();
            vm.HasLibraryData.Should().BeFalse();
            vm.ShowEmptyLibrary.Should().BeFalse();

            await vm.LoadLibraryCommand.ExecuteAsync(null);
            vm.HasLibraryData.Should().BeTrue();
            vm.LibraryErrorMessage.Should().BeNull();
            services.Version.SetupGet(v => v.Current).Returns(1);
            await vm.LoadLibraryCommand.ExecuteAsync(null);

            vm.LibraryErrorMessage.Should().NotBeNullOrEmpty();
            vm.IsLoadingLibrary.Should().BeFalse();
            vm.TotalAnime.Should().Be(1);
            vm.TotalManga.Should().Be(1);
            vm.WatchingCount.Should().Be(2);
            vm.ContinueWatchingItems.Should().ContainSingle().Which.Title.Should().Be("Anime");
            vm.ContinueReadingItems.Should().ContainSingle().Which.Title.Should().Be("Manga");

            await vm.LoadLibraryCommand.ExecuteAsync(null);
            vm.LibraryErrorMessage.Should().BeNull();
            vm.ShowEmptyLibrary.Should().BeTrue();
            vm.WatchingCount.Should().Be(0);
            vm.HasContinueItems.Should().BeFalse();
        });
}
