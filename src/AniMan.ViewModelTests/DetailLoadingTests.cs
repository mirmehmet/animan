using System.Net.Http;
using AniMan.Core.Common;
using AniMan.Core.Domain;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;
using AniMan.ViewModels.Detail;
using Microsoft.Extensions.Logging.Abstractions;

namespace AniMan.ViewModelTests;

public partial class DetailTests
{
    [Fact]
    public async Task Discover_ResolvesExistingLibraryItemWithoutPreview()
    {
        _tracking.Setup(t => t.FindItemIdAsync(27, MediaType.Anime, default))
            .ReturnsAsync(Result<int?>.Success(7));
        var loader = new DetailLoader(_tracking.Object, new Mock<ICatalogService>(MockBehavior.Strict).Object);
        var id = await loader.ResolveItemIdAsync(new(27, MediaType.Anime, null, "Discover"), default);
        id.Should().Be(7);
    }

    [Fact]
    public void OngoingManga_RestoresReadDateAndLeavesOneMoreChapter()
    {
        var readAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var state = new ProgressRowState(new LibraryItem
        {
            Snapshot = new(),
            ChapterProgress = [new() { ChapterNumber = 5, IsRead = true, ReadAt = readAt }],
            Notes = [new() { ChapterNumber = 5, Content = "saved" }]
        }, manga: true);
        using var gate = new SemaphoreSlim(1, 1);
        var row = new ProgressRowViewModel(_tracking.Object, NullLogger.Instance, gate, true) { Number = 5 };
        state.Initialize(row);
        state.Count.Should().Be(6);
        row.IsDone.Should().BeTrue();
        row.DoneAt.Should().Be(readAt);
        row.HasNote.Should().BeTrue();
        _tracking.VerifyNoOtherCalls();
    }

    [Fact]
    public Task Preview_AddAndRefresh_UsesSavedItemAndLatestProgress() => ViewModelTest.Run(async () =>
    {
        var catalog = new Mock<ICatalogService>(MockBehavior.Strict);
        var snapshots = new Mock<ISnapshotService>(MockBehavior.Strict);
        var vm = new DetailViewModel(_tracking.Object, snapshots.Object, catalog.Object,
            Mock.Of<IHttpClientFactory>(), NullLogger<DetailViewModel>.Instance);
        _tracking.Setup(t => t.FindItemIdAsync(27, MediaType.Manga, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<int?>.Success(null));
        catalog.Setup(c => c.GetMangaAsync(27, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<CachedManga>.Success(new() { Title = "Preview", Serializations = "Magazine" }));
        catalog.Setup(c => c.GetGenresAsync(27, "manga", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<IReadOnlyList<string>>.Success(["Drama"]));

        await vm.InitializeFromArgsAsync(new(27, MediaType.Manga, null, "Discover"));
        vm.IsPreviewMode.Should().BeTrue();
        vm.MediaSnapshot!.Studio.Should().Be("Magazine");
        vm.Genres.Should().Equal("Drama");

        var saved = new LibraryItem
        {
            Id = 7, MalId = 27, MediaType = MediaType.Manga,
            Snapshot = new() { Title = "Saved", TotalChapters = 2 },
            Notes = [new() { Content = "series" }]
        };
        snapshots.Setup(s => s.SnapshotAsync(27, MediaType.Manga, TrackingStatusIds.Reading, default))
            .ReturnsAsync(Result<LibraryItem>.Success(saved));
        _tracking.Setup(t => t.GetItemAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<LibraryItem>.Success(saved));
        _tracking.Setup(t => t.GetProgressAsync(7, default))
            .ReturnsAsync(Result<ProgressInfo>.Success(new(0, 2)));

        (await vm.AddToLibraryAndReloadAsync(27, MediaType.Manga, TrackingStatusIds.Reading))
            .IsSuccess.Should().BeTrue();
        vm.IsPreviewMode.Should().BeFalse();
        vm.LibraryItemId.Should().Be(7);
        vm.SeriesNote.Should().Be("series");
        vm.Pager.Visible.Should().HaveCount(2);

        snapshots.Setup(s => s.ReSnapshotAsync(7, default))
            .ReturnsAsync(Result<MediaSnapshot>.Success(new() { Title = "Updated", TotalChapters = 3 }));
        _tracking.Setup(t => t.GetItemAsync(7, default)).ReturnsAsync(Result<LibraryItem>.Success(new()
        {
            Id = 7, MalId = 27, MediaType = MediaType.Manga,
            ChapterProgress = [new() { ChapterNumber = 2, IsRead = true }],
            Notes = [new() { Content = "series" }, new() { ChapterNumber = 2, Content = "chapter" }]
        }));
        _tracking.Setup(t => t.GetProgressAsync(7, default))
            .ReturnsAsync(Result<ProgressInfo>.Success(new(1, 3)));

        await vm.ReSnapshotCommand.ExecuteAsync(null);
        vm.MediaSnapshot!.Title.Should().Be("Updated");
        vm.Pager.Visible.Should().HaveCount(3);
        vm.Pager.Visible[1].IsDone.Should().BeTrue();
        vm.Pager.Visible[1].HasNote.Should().BeTrue();
        vm.WatchedCount.Should().Be(1);
        vm.SeriesNote.Should().Be("series");
    });

    [Fact]
    public Task Streaming_PrefersUserLinksAndRejectsLocalCatalogLinks() => ViewModelTest.Run(async () =>
    {
        var catalog = new Mock<ICatalogService>(MockBehavior.Strict);
        catalog.Setup(c => c.GetAnimeStreamingAsync(27, true, default))
            .ReturnsAsync(Result<IReadOnlyList<CachedAnimeStreaming>>.Success([
                new() { PlatformName = "netflix", Url = "https://example.org/catalog" },
                new() { PlatformName = "Blocked", Url = "http://127.0.0.1/" },
                new() { PlatformName = "Other", Url = "https://example.org/other" }
            ]));

        var badges = await new DetailStreaming(catalog.Object).LoadAsync(27, true,
            [new() { PlatformName = " Netflix ", Url = "https://example.org/user" }], default);

        badges.Select(b => b.Name).Should().Equal("Netflix", "Other");
        badges[0].IsUserLink.Should().BeTrue();
        badges[0].Url.Should().Be("https://example.org/user");
        badges[0].NeedsConfirmation.Should().BeTrue();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Streaming_UsesValidatedTargetForLaunchTooltipAndConfirmation(bool force) => ViewModelTest.Run(async () =>
    {
        const string click = "https://click.justwatch.com/a?cx=test&r=";
        const string target = "https://www.netflix.com/title/123?lang=tr&next=x%2By#part";
        var catalog = new Mock<ICatalogService>(MockBehavior.Strict);
        catalog.Setup(c => c.GetAnimeStreamingAsync(27, force, default))
            .ReturnsAsync(Result<IReadOnlyList<CachedAnimeStreaming>>.Success([
                new() { PlatformName = "Netflix", Url = click + Uri.EscapeDataString(target) + "&uct_country=tr" },
                new() { PlatformName = "Other", Url = click + "https%3A%2F%2Fother.example%2Fanime" },
                new() { PlatformName = "Direct", Url = "https://www.hulu.com/watch/1" }
            ]));

        var badges = await new DetailStreaming(catalog.Object).LoadAsync(27, force, null, default);
        badges[0].Url.Should().Be(target);
        badges[0].DisplayHost.Should().Be("netflix.com");
        badges[0].NeedsConfirmation.Should().BeFalse();
        badges[1].Url.Should().Be("https://other.example/anime");
        badges[1].DisplayHost.Should().Be("other.example");
        badges[1].NeedsConfirmation.Should().BeTrue();
        badges[2].Url.Should().Be("https://www.hulu.com/watch/1");
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Streaming_OpensOnlyVerifiedCrunchyrollTarget(bool viaJustWatch) => ViewModelTest.Run(async () =>
    {
        const string target = "https://www.crunchyroll.com/series/ABC/test?lang=tr&next=a%2Bb#episodes";
        var affiliate = "https://crunchyroll.pxf.io/c/123/456/789?subId1=test&u=" + Uri.EscapeDataString(target);
        string Wrap(string url) => viaJustWatch
            ? "https://click.justwatch.com/a?cx=test&r=" + Uri.EscapeDataString(url)
            : url;
        var other = "https://crunchyroll.pxf.io/c/123?u=https%3A%2F%2Fwww.netflix.com";
        var catalog = new Mock<ICatalogService>(MockBehavior.Strict);
        catalog.Setup(c => c.GetAnimeStreamingAsync(27, false, default))
            .ReturnsAsync(Result<IReadOnlyList<CachedAnimeStreaming>>.Success([
                new() { PlatformName = "Crunchyroll", Url = Wrap(affiliate) },
                new() { PlatformName = "Other", Url = Wrap(other) }
            ]));

        var badges = await new DetailStreaming(catalog.Object).LoadAsync(27, false, null, default);
        badges[0].Url.Should().Be(target);
        badges[0].DisplayHost.Should().Be("crunchyroll.com");
        badges[0].NeedsConfirmation.Should().BeFalse();
        badges[1].Url.Should().Be(other);
        badges[1].DisplayHost.Should().Be("crunchyroll.pxf.io");
        badges[1].NeedsConfirmation.Should().BeTrue();
    });

    [Fact]
    public Task Streaming_HomeServerRequiresConfirmationAndShowsPort() => ViewModelTest.Run(() =>
    {
        var badge = new StreamingBadgeViewModel { Url = "http://192.168.1.2:8096/web", IsUserLink = true };
        badge.DisplayHost.Should().Be("http://192.168.1.2:8096");
        badge.NeedsConfirmation.Should().BeTrue();
        return Task.CompletedTask;
    });

    [Fact]
    public void SavedNotes_EditAndClearOnlyTheSelectedEpisode()
    {
        var item = new LibraryItem { Id = 7 };
        DetailNotes.ApplySaved(item, null, null, "series");
        DetailNotes.ApplySaved(item, 1, null, "first");
        DetailNotes.ApplySaved(item, 1, null, "edited");
        DetailNotes.ItemText(item, 1, null).Should().Be("edited");
        DetailNotes.ApplySaved(item, 1, null, " ");
        item.Notes.Should().ContainSingle();
        DetailNotes.SeriesText(item).Should().Be("series");
    }

    [Fact]
    public void AnimePreview_UsesMediumCoverAndKeepsEpisodeMetadata()
    {
        var snapshot = PreviewMetadata.From(new CachedAnime
        {
            CoverMediumUrl = "https://example.org/cover", TotalEpisodes = 12,
            DurationMinutes = 24, Studios = "Studio"
        });
        snapshot.CoverOriginalUrl.Should().Be("https://example.org/cover");
        snapshot.TotalEpisodes.Should().Be(12);
        snapshot.DurationMinutes.Should().Be(24);
        snapshot.Studio.Should().Be("Studio");
    }
}
