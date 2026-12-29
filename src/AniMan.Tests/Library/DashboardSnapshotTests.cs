using AniMan.Core.Common;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Library;
using FluentAssertions;
using Read = AniMan.Core.Common.Result<AniMan.Core.Library.DashboardSection>;

namespace AniMan.Tests.Library;

public class DashboardSnapshotTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PartialFailure_KeepsLastSnapshot(bool animeFailed)
    {
        var state = new DashboardSnapshot();
        var anime = Read.Success(new(1, 1, 0, [new(1, MediaType.Anime, "Current", null)]));
        var manga = Read.Success(new(1, 0, 1, []));
        state.Update(anime, manga);
        var failure = Read.Failure("read", ErrorKind.LocalData);
        var empty = Read.Success(new(0, 0, 0, []));

        var result = state.Update(animeFailed ? failure : empty, animeFailed ? empty : failure);

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().Be(ErrorKind.LocalData);
        state.Watching.Should().ContainSingle().Which.Title.Should().Be("Current");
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
    public void FirstFailure_IsNotAnEmptyLibrary()
    {
        var state = new DashboardSnapshot();
        var empty = Read.Success(new(0, 0, 0, []));
        state.Update(empty, Read.Failure("read")).IsSuccess.Should().BeFalse();
        state.HasData.Should().BeFalse();
        state.Update(empty, empty);
        state.HasData.Should().BeTrue();
    }
}
