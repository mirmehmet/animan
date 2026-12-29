using AniMan.Core.Domain.Models;

namespace AniMan.ViewModels.Detail;

internal static class PreviewMetadata
{
    internal static MediaSnapshot From(CachedAnime a) => new()
    {
        Title = a.Title,
        TitleJapanese = a.TitleJapanese,
        Synopsis = a.Synopsis,
        Type = a.Type,
        Status = a.Status,
        Studio = a.Studios,
        TotalEpisodes = a.TotalEpisodes,
        Season = a.Season,
        Year = a.Year,
        MalScore = a.Score,
        CoverOriginalUrl = a.CoverLargeUrl ?? a.CoverMediumUrl,
        Genres = "[]",
        SnapshotAt = DateTime.UtcNow,
        TitleEnglish = a.TitleEnglish,
        Themes = a.Themes,
        Demographics = a.Demographics,
        DurationMinutes = a.DurationMinutes,
        AgeRating = a.AgeRating,
        Source = a.Source
    };

    internal static MediaSnapshot From(CachedManga m) => new()
    {
        Title = m.Title,
        TitleJapanese = m.TitleJapanese,
        Synopsis = m.Synopsis,
        Type = m.Type,
        Status = m.Status,
        Studio = m.Serializations,
        TotalChapters = m.TotalChapters,
        TotalVolumes = m.TotalVolumes,
        MalScore = m.Score,
        CoverOriginalUrl = m.CoverLargeUrl ?? m.CoverMediumUrl,
        Genres = "[]",
        SnapshotAt = DateTime.UtcNow,
        TitleEnglish = m.TitleEnglish,
        Themes = m.Themes,
        Demographics = m.Demographics,
        Authors = m.Authors
    };
}
