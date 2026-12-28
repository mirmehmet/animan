using System.Globalization;
using AniMan.Core.Common;
using FluentAssertions;

namespace AniMan.Tests.Common;

public class RatingParserTests
{
    [Theory]
    [InlineData("8,5", 8.5)]
    [InlineData("8.5", 8.5)]
    [InlineData(" 9,25 ", 9.3)]
    [InlineData("10", 10.0)]
    [InlineData("0", 0.0)]
    [InlineData("99", 10.0)]
    [InlineData("-4,5", 0.0)]
    public void TryParse_AcceptsDotAndCommaAcrossCultures(string input, double expected)
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            foreach (var cultureName in new[] { "tr-TR", "en-US" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
                RatingParser.TryParse(input, out var rating).Should().BeTrue();
                rating.Should().Be((decimal)expected);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TryParse_EmptyOrWhitespace_ClearsRating(string? input)
    {
        RatingParser.TryParse(input, out var rating).Should().BeTrue();
        rating.Should().BeNull();
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("8,5,2")]
    [InlineData("8.5.2")]
    public void TryParse_InvalidText_ReturnsFalse(string input)
    {
        RatingParser.TryParse(input, out var rating).Should().BeFalse();
        rating.Should().BeNull();
    }

    [Fact]
    public void EffectiveRating_PrioritizesUserRating_FallsBackToValidLegacyScore_AndIgnoresLegacyZero()
    {
        RatingParser.EffectiveRating(userRating: 8.25m, legacyScore: 9).Should().Be(8.3m, "UserRating takes priority and rounds cleanly");
        RatingParser.EffectiveRating(userRating: 0m, legacyScore: 9).Should().Be(0.0m, "explicit 0.0 UserRating still wins over legacy Score");
        RatingParser.EffectiveRating(userRating: null, legacyScore: 9).Should().Be(9m, "legacy Score is preserved when UserRating is absent");
        RatingParser.EffectiveRating(userRating: null, legacyScore: 0).Should().BeNull("legacy Score 0 means unrated");
        RatingParser.EffectiveRating(userRating: null, legacyScore: 11).Should().BeNull("out-of-range legacy Score is ignored");
        RatingParser.EffectiveRating(userRating: null, legacyScore: null).Should().BeNull();
    }

    [Fact]
    public void TryNormalizeStrict_RejectsOutOfRange_AndRoundsValidValues()
    {
        RatingParser.TryNormalizeStrict(-0.1m, out _).Should().BeFalse();
        RatingParser.TryNormalizeStrict(10.1m, out _).Should().BeFalse();

        RatingParser.TryNormalizeStrict(null, out var cleared).Should().BeTrue();
        cleared.Should().BeNull();

        RatingParser.TryNormalizeStrict(0m, out var zero).Should().BeTrue();
        zero.Should().Be(0.0m);

        RatingParser.TryNormalizeStrict(8.45m, out var rounded).Should().BeTrue();
        rounded.Should().Be(8.5m);
    }

    [Fact]
    public void Format_RespectsTurkishAndEnglishCulture()
    {
        RatingParser.Format(8.5m, CultureInfo.GetCultureInfo("tr-TR")).Should().Be("8,5");
        RatingParser.Format(8.5m, CultureInfo.GetCultureInfo("en-US")).Should().Be("8.5");
        RatingParser.Format(null, CultureInfo.GetCultureInfo("tr-TR")).Should().BeEmpty();
    }
}

