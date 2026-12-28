using AniMan.Core.Common;
using AniMan.Core.Domain;
using AniMan.Core.Interfaces;
using AniMan.Core.Library;
using FluentAssertions;
using Read = AniMan.Core.Common.Result<System.Collections.Generic.IReadOnlyList<AniMan.Core.Interfaces.LibraryOverviewItem>>;

namespace AniMan.Tests.Library;

public class DashboardSnapshotTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PartialFailure_KeepsLastSnapshot(bool animeFailed)
    {
        var state = new DashboardSnapshot();
        var anime = Read.Success([new(new() { StatusId = TrackingStatusIds.Watching }, 0)]);
        var manga = Read.Success([new(new() { StatusId = TrackingStatusIds.Completed }, 0)]);
        state.Update(anime, manga);
        var failure = Read.Failure("read", ErrorKind.LocalData);
        var empty = Read.Success([]);

        var result = state.Update(animeFailed ? failure : empty, animeFailed ? empty : failure);

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().Be(ErrorKind.LocalData);
        state.Watching.Should().ContainSingle().Which.StatusId.Should().Be(TrackingStatusIds.Watching);
        state.TotalManga.Should().Be(1);
        state.TotalAnime.Should().Be(1);
        state.WatchingCount.Should().Be(1);
        state.CompletedCount.Should().Be(1);

        state.Update(empty, empty).IsSuccess.Should().BeTrue();
        state.Watching.Should().BeEmpty();
        state.TotalManga.Should().Be(0);
        state.TotalAnime.Should().Be(0);
        state.WatchingCount.Should().Be(0);
        state.CompletedCount.Should().Be(0);
    }

    [Fact]
    public void ContinueRows_AreLimitedWithoutTruncatingCounters()
    {
        var state = new DashboardSnapshot();
        var manga = Enumerable.Range(1, 12)
            .Select(id => new LibraryOverviewItem(new() { Id = id, StatusId = TrackingStatusIds.Reading }, 0))
            .ToList();

        state.Update(Read.Success([]), Read.Success(manga));

        state.TotalManga.Should().Be(12);
        state.WatchingCount.Should().Be(12);
        state.Reading.Select(item => item.Id).Should().Equal(Enumerable.Range(1, 10));
    }

    [Fact]
    public void FirstFailure_IsNotAnEmptyLibrary()
    {
        var state = new DashboardSnapshot();
        var empty = Read.Success([]);
        state.Update(empty, Read.Failure("read")).IsSuccess.Should().BeFalse();
        state.HasData.Should().BeFalse();
        state.Update(empty, empty);
        state.HasData.Should().BeTrue();
    }
}
