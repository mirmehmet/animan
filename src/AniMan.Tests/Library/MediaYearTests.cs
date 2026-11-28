using AniMan.Core.Domain.Models;
using AniMan.Core.Library;
using FluentAssertions;

namespace AniMan.Tests.Library;

public class MediaYearTests
{
    [Theory]
    [InlineData(2013, "2012-10-05", 2013)]   // season year wins
    [InlineData(null, "2013-04-07", 2013)]   // full date
    [InlineData(null, "1989-08", 1989)]      // AniList month-only date
    [InlineData(null, "1989", 1989)]         // year only
    [InlineData(0, "2001", 2001)]            // 0 means unknown
    [InlineData(null, "1850-01-01", null)]   // not a plausible year
    [InlineData(null, "n/a", null)]
    [InlineData(null, null, null)]
    public void Of_UsesSeasonYearThenStartYear(int? year, string? airingStart, int? expected) =>
        MediaYear.Of(new MediaSnapshot { Title = "x", Genres = "[]", Year = year, AiringStart = airingStart })
            .Should().Be(expected);

    [Fact]
    public void Of_NoSnapshot_IsUnknown() => MediaYear.Of(null).Should().BeNull();
}
