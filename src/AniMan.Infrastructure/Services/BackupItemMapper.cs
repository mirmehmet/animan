using AniMan.Core.Common;
using AniMan.Core.Domain;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;

namespace AniMan.Infrastructure.Services;

internal static class BackupItemMapper
{
    // Conflict previews and imports must agree on duplicate progress and note entries.
    private static IEnumerable<EpisodeDto> Episodes(LibraryItemDto dto) =>
        (dto.Episodes ?? []).DistinctBy(e => e.EpisodeNumber);

    private static IEnumerable<ChapterDto> Chapters(LibraryItemDto dto) =>
        (dto.Chapters ?? []).DistinctBy(c => c.ChapterNumber);

    private static IEnumerable<NoteDto> Notes(LibraryItemDto dto) =>
        (dto.Notes ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n.Content))
            .GroupBy(n => (n.EpisodeNumber, n.ChapterNumber))
            .Select(g => g.Last());

    internal static MergeConflictCopy Describe(LibraryItemDto dto, MediaType mediaType)
    {
        var progress = mediaType == MediaType.Manga
            ? Chapters(dto).Count(c => c.IsRead)
            : Episodes(dto).Count(e => e.IsWatched);
        return new MergeConflictCopy(progress, Notes(dto).Count(),
            RatingParser.EffectiveRating(dto.UserRating, dto.Score), dto.UpdatedAt);
    }

    private static int ResolveStatusId(
        Dictionary<string, int> map, string? statusName, MediaType mediaType)
    {
        if (!string.IsNullOrWhiteSpace(statusName) && map.TryGetValue(statusName.Trim(), out var statusId))
            return statusId;

        // Fall back to the media-appropriate "Plan to …" default, else any status.
        var fallback = mediaType == MediaType.Anime ? "Plan to watch" : "Plan to read";
        return map.TryGetValue(fallback, out var planned) ? planned : map.Values.First();
    }

    internal static LibraryItem ToEntity(
        LibraryItemDto dto, MediaType mediaType, Dictionary<string, int> statusIds)
    {
        return new LibraryItem
        {
            MalId = dto.MalId,
            MediaType = mediaType,
            StatusId = ResolveStatusId(statusIds, dto.StatusName, mediaType),
            Score = RatingParser.SanitizeLegacyScore(dto.Score),
            UserRating = RatingParser.Normalize(dto.UserRating),
            IsFavorite = dto.IsFavorite,
            RewatchCount = Math.Max(0, dto.RewatchCount),
            LastRewatchDate = dto.LastRewatchDate,
            StartedAt = dto.StartedAt,
            CompletedAt = dto.CompletedAt,
            AddedAt = dto.AddedAt == default ? DateTime.UtcNow : dto.AddedAt,
            UpdatedAt = dto.UpdatedAt == default ? DateTime.UtcNow : dto.UpdatedAt,
            DeletedAt = dto.DeletedAt,
            EpisodeProgress = Episodes(dto)
                .Select(e => new EpisodeProgress
                {
                    EpisodeNumber = e.EpisodeNumber, IsWatched = e.IsWatched, WatchedAt = e.WatchedAt
                }).ToList(),
            ChapterProgress = Chapters(dto)
                .Select(c => new ChapterProgress
                {
                    ChapterNumber = c.ChapterNumber, IsRead = c.IsRead, ReadAt = c.ReadAt
                }).ToList(),
            Notes = Notes(dto)
                .Select(n => new Note
                {
                    EpisodeNumber = n.EpisodeNumber,
                    ChapterNumber = n.ChapterNumber,
                    Content = n.Content,
                    CreatedAt = n.CreatedAt == default ? DateTime.UtcNow : n.CreatedAt,
                    UpdatedAt = n.UpdatedAt == default ? DateTime.UtcNow : n.UpdatedAt
                }).ToList(),
            StreamingOverrides = (dto.StreamingOverrides ?? [])
                .Where(o => !string.IsNullOrWhiteSpace(o.PlatformName))
                .Select(o => (Entry: o, Url: HttpUrlGuard.SanitizeWebUrl(o.Url)))
                .Where(x => string.IsNullOrWhiteSpace(x.Entry.Url) || x.Url is not null)
                .Select(x => new UserStreamingOverride
                {
                    PlatformName = x.Entry.PlatformName.Trim(),
                    Url = x.Url,
                    AddedAt = x.Entry.AddedAt == default ? DateTime.UtcNow : x.Entry.AddedAt
                }).ToList(),
            Snapshot = dto.Snapshot is { } snapshot ? BuildSnapshot(snapshot, dto.MalId) : null
        };
    }

    private static MediaSnapshot BuildSnapshot(SnapshotDto s, int malId) =>
        new()
        {
            Title = string.IsNullOrWhiteSpace(s.Title) ? $"#{malId}" : s.Title,
            TitleJapanese = s.TitleJapanese,
            Synopsis = s.Synopsis,
            Type = s.Type,
            Status = s.Status,
            Studio = s.Studio,
            TotalEpisodes = s.TotalEpisodes is > 0 ? s.TotalEpisodes : null,
            TotalChapters = s.TotalChapters is > 0 ? s.TotalChapters : null,
            TotalVolumes = s.TotalVolumes is > 0 ? s.TotalVolumes : null,
            AiringStart = s.AiringStart,
            AiringEnd = s.AiringEnd,
            Season = s.Season,
            Year = s.Year,
            MalScore = s.MalScore,
            Genres = NameList.Clean(s.Genres) ?? "[]",
            CoverLocalPath = null,
            CoverOriginalUrl = HttpUrlGuard.SanitizeWebUrl(s.CoverOriginalUrl),
            StreamingPlatforms = s.StreamingPlatforms,
            SnapshotAt = s.SnapshotAt == default ? DateTime.UtcNow : s.SnapshotAt,
            TitleEnglish = s.TitleEnglish,
            Themes = NameList.Clean(s.Themes),
            Demographics = NameList.Clean(s.Demographics),
            DurationMinutes = s.DurationMinutes is > 0 ? s.DurationMinutes : null,
            AgeRating = s.AgeRating,
            Source = s.Source,
            Authors = NameList.Clean(s.Authors),
            // Older files carry no version: their snapshots are Legacy and get backfilled.
            // Partial (fallback-source data) is kept as such, so it is still completed later.
            DataVersion = s.DataVersion is MediaDataVersion.Partial
                          or (>= MediaDataVersion.Legacy and <= MediaDataVersion.Current)
                ? s.DataVersion.Value
                : MediaDataVersion.Legacy
        };

    internal static LibraryItemDto ToDto(LibraryItem i) => new()
    {
        MalId = i.MalId,
        MediaType = i.MediaType.ToString(),
        StatusName = i.Status?.Name ?? string.Empty,
        Score = i.Score,
        UserRating = i.UserRating,
        IsFavorite = i.IsFavorite,
        RewatchCount = i.RewatchCount,
        LastRewatchDate = i.LastRewatchDate,
        StartedAt = i.StartedAt,
        CompletedAt = i.CompletedAt,
        AddedAt = i.AddedAt,
        UpdatedAt = i.UpdatedAt,
        DeletedAt = i.DeletedAt,
        Snapshot = i.Snapshot is null ? null : new SnapshotDto(
            i.Snapshot.Title, i.Snapshot.TitleJapanese, i.Snapshot.Synopsis, i.Snapshot.Type,
            i.Snapshot.Status, i.Snapshot.Studio,
            i.Snapshot.TotalEpisodes, i.Snapshot.TotalChapters, i.Snapshot.TotalVolumes,
            i.Snapshot.AiringStart, i.Snapshot.AiringEnd, i.Snapshot.Season, i.Snapshot.Year,
            i.Snapshot.MalScore, i.Snapshot.Genres, CoverLocalPath: null,
            i.Snapshot.CoverOriginalUrl, i.Snapshot.StreamingPlatforms, i.Snapshot.SnapshotAt,
            i.Snapshot.TitleEnglish, i.Snapshot.Themes, i.Snapshot.Demographics,
            i.Snapshot.DurationMinutes, i.Snapshot.AgeRating, i.Snapshot.Source,
            i.Snapshot.Authors, i.Snapshot.DataVersion),
        Episodes = i.EpisodeProgress
            .Select(e => new EpisodeDto(e.EpisodeNumber, e.IsWatched, e.WatchedAt)).ToList(),
        Chapters = i.ChapterProgress
            .Select(c => new ChapterDto(c.ChapterNumber, c.IsRead, c.ReadAt)).ToList(),
        Notes = i.Notes
            .Select(n => new NoteDto(n.EpisodeNumber, n.ChapterNumber, n.Content, n.CreatedAt, n.UpdatedAt)).ToList(),
        StreamingOverrides = i.StreamingOverrides
            .Select(o => new OverrideDto(o.PlatformName, o.Url, o.AddedAt)).ToList()
    };
}
