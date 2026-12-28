using AniMan.Core.Common;
using AniMan.Core.Domain;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;

namespace AniMan.Core.Library;

/// <summary>Keep both sides of the dashboard at the same successful refresh.</summary>
public sealed class DashboardSnapshot
{
    public bool HasData { get; private set; }
    public int TotalAnime { get; private set; }
    public int TotalManga { get; private set; }
    public int WatchingCount { get; private set; }
    public int CompletedCount { get; private set; }
    public IReadOnlyList<LibraryItem> Watching { get; private set; } = [];
    public IReadOnlyList<LibraryItem> Reading { get; private set; } = [];

    public Result Update(Result<IReadOnlyList<LibraryOverviewItem>> anime,
        Result<IReadOnlyList<LibraryOverviewItem>> manga)
    {
        if (!anime.IsSuccess) return Result.Failure(anime.Error!, anime.Kind);
        if (!manga.IsSuccess) return Result.Failure(manga.Error!, manga.Kind);

        var titles = anime.Value!;
        var books = manga.Value!;
        TotalAnime = titles.Count;
        TotalManga = books.Count;
        WatchingCount = titles.Count(o => o.Item.StatusId == TrackingStatusIds.Watching)
            + books.Count(o => o.Item.StatusId == TrackingStatusIds.Reading);
        CompletedCount = titles.Count(o => o.Item.StatusId == TrackingStatusIds.Completed)
            + books.Count(o => o.Item.StatusId == TrackingStatusIds.Completed);
        Watching = titles.Select(o => o.Item).Where(i => i.StatusId == TrackingStatusIds.Watching).Take(10).ToList();
        Reading = books.Select(o => o.Item).Where(i => i.StatusId == TrackingStatusIds.Reading).Take(10).ToList();
        HasData = true;
        return Result.Success();
    }
}
