using AniMan.Core.Common;
using AniMan.Core.Domain;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;
using AniMan.ViewModels.Dashboard;
using AniMan.ViewModels.Library;
using System.Net.Http;
using Overview = AniMan.Core.Common.Result<System.Collections.Generic.IReadOnlyList<AniMan.Core.Interfaces.LibraryOverviewItem>>;

namespace AniMan.ViewModelTests;

public class LibraryTests
{
    private static LibraryOverviewItem Entry(MediaType type, int id, string title) =>
        new(new LibraryItem
        {
            Id = id, MediaType = type,
            StatusId = type == MediaType.Anime ? TrackingStatusIds.Watching : TrackingStatusIds.Reading,
            Snapshot = new MediaSnapshot { Title = title, TotalEpisodes = 10, TotalChapters = 25 }
        }, 3);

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
                var empty = Overview.Success([]);
                var partial = type == failedType ? Overview.Failure("read", ErrorKind.LocalData) : empty;
                services.Tracking.SetupSequence(t => t.GetLibraryOverviewAsync(type, default))
                    .ReturnsAsync(partial)
                    .ReturnsAsync(Overview.Success([Entry(type, 1, type.ToString())]))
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
