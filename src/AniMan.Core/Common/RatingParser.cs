using System.Globalization;

namespace AniMan.Core.Common;

/// <summary>
/// Single source of truth for user rating rules: 0.0–10.0 range, 1-decimal half-away-from-zero
/// rounding, Turkish/English decimal input, legacy integer <c>Score</c> fallback (1–10), and
/// <c>UserRating</c> precedence over legacy <c>Score</c>.
/// </summary>
public static class RatingParser
{
    public const decimal MinRating = 0m;
    public const decimal MaxRating = 10m;
    public const int DecimalPlaces = 1;
    public const int LegacyMinScore = 1;
    public const int LegacyMaxScore = 10;

    /// <summary>Clamps to 0.0–10.0 and rounds to one decimal place (half away from zero).</summary>
    public static decimal Normalize(decimal rating) =>
        Math.Round(Math.Clamp(rating, MinRating, MaxRating), DecimalPlaces, MidpointRounding.AwayFromZero);

    public static decimal? Normalize(decimal? rating) =>
        rating.HasValue ? Normalize(rating.Value) : null;

    /// <summary>
    /// Validates an explicit API rating without silently clamping out-of-range values.
    /// Null is valid (clears the rating); valid values in 0.0–10.0 are rounded to one decimal place.
    /// </summary>
    public static bool TryNormalizeStrict(decimal? rating, out decimal? normalized)
    {
        if (!rating.HasValue)
        {
            normalized = null;
            return true;
        }

        if (rating.Value is < MinRating or > MaxRating)
        {
            normalized = null;
            return false;
        }

        normalized = Normalize(rating.Value);
        return true;
    }

    /// <summary>Validates a legacy integer score (1–10; 0 or out-of-range means unrated).</summary>
    public static int? SanitizeLegacyScore(int? score) =>
        score is >= LegacyMinScore and <= LegacyMaxScore ? score : null;

    /// <summary>
    /// Resolves the effective rating shown across Detail, Library, Statistics and merge conflicts:
    /// <paramref name="userRating"/> always wins when set; otherwise falls back to valid legacy <paramref name="legacyScore"/>.
    /// </summary>
    public static decimal? EffectiveRating(decimal? userRating, int? legacyScore)
    {
        if (userRating.HasValue)
            return Normalize(userRating.Value);

        return SanitizeLegacyScore(legacyScore) is { } legacy ? (decimal)legacy : null;
    }

    /// <summary>Formats a rating in the chosen UI culture, or returns empty string when unrated.</summary>
    public static string Format(decimal? rating, CultureInfo culture) =>
        rating.HasValue ? Normalize(rating.Value).ToString("0.0", culture) : string.Empty;

    /// <summary>
    /// Culture-independent parser accepting both '.' and ',' as decimal separators so
    /// Turkish ("8,5") and English ("8.5") inputs behave identically. Blank input clears the rating.
    /// </summary>
    public static bool TryParse(string? text, out decimal? rating)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            rating = null;
            return true;
        }

        var normalized = text.Trim().Replace(',', '.');
        if (!decimal.TryParse(
                normalized,
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out var parsed))
        {
            rating = null;
            return false;
        }

        rating = Normalize(parsed);
        return true;
    }
}
