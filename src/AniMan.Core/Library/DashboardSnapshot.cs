using AniMan.Core.Common;
using AniMan.Core.Domain.Enums;

namespace AniMan.Core.Library;

public sealed record DashboardCard(int Id, MediaType MediaType, string? Title, string? CoverLocalPath);
public sealed record DashboardSection(int Total, int InProgress, int Completed, IReadOnlyList<DashboardCard> Recent);

/// <summary>Keep both sides of the dashboard at the same successful refresh.</summary>
public sealed class DashboardSnapshot
{
    public bool HasData { get; private set; }
    public int TotalAnime { get; private set; }
    public int TotalManga { get; private set; }
    public int WatchingCount { get; private set; }
    public int CompletedCount { get; private set; }
    public IReadOnlyList<DashboardCard> Watching { get; private set; } = [];
    public IReadOnlyList<DashboardCard> Reading { get; private set; } = [];

    public Result Update(Result<DashboardSection> anime,
        Result<DashboardSection> manga)
    {
        if (!anime.IsSuccess) return Result.Failure(anime.Error!, anime.Kind);
        if (!manga.IsSuccess) return Result.Failure(manga.Error!, manga.Kind);

        var titles = anime.Value!;
        var books = manga.Value!;
        TotalAnime = titles.Total;
        TotalManga = books.Total;
        WatchingCount = titles.InProgress + books.InProgress;
        CompletedCount = titles.Completed + books.Completed;
        Watching = titles.Recent;
        Reading = books.Recent;
        HasData = true;
        return Result.Success();
    }
}
