using System.Globalization;
using AniMan.Core.Domain.Models;

namespace AniMan.Core.Library;

/// <summary>
/// The year a title is filed under: its season year when known, otherwise the year it started
/// airing or publishing. Shared by the library filter and the Stats page (AM-106: Stats used to
/// reach into the library page's view model for it).
/// </summary>
public static class MediaYear
{
    public static int? Of(MediaSnapshot? snapshot) => Of(snapshot?.Year, snapshot?.AiringStart);

    public static int? Of(int? seasonYear, string? start)
    {
        if (seasonYear is > 0) return seasonYear;
        return start is { Length: >= 4 } &&
               int.TryParse(start.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year) &&
               year > 1900
            ? year
            : null;
    }
}
