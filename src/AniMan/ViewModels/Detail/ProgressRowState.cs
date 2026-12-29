using AniMan.Core.Domain.Models;

namespace AniMan.ViewModels.Detail;

/// <summary>Saved state for initial rows and for rows added later as new episodes arrive.</summary>
internal sealed class ProgressRowState
{
    private readonly Dictionary<int, (bool Done, DateTime? At)> _progress;
    private readonly HashSet<int> _withNotes;
    internal int Count { get; }

    internal ProgressRowState(LibraryItem item, bool manga)
    {
        _progress = manga
            ? item.ChapterProgress
                .GroupBy(cp => cp.ChapterNumber)
                .ToDictionary(g => g.Key, g => (Done: g.First().IsRead, At: g.First().ReadAt))
            : item.EpisodeProgress
                .GroupBy(ep => ep.EpisodeNumber)
                .ToDictionary(g => g.Key, g => (Done: g.First().IsWatched, At: g.First().WatchedAt));
        _withNotes = item.Notes
            .Where(n => !string.IsNullOrWhiteSpace(n.Content))
            .Select(n => manga ? n.ChapterNumber : n.EpisodeNumber)
            .OfType<int>()
            .ToHashSet();

        // Unknown total (ongoing series, B3): list what is known for sure — everything up to
        // the highest mark — and for manga one more row for the next chapter. Anime grow to
        // the aired episodes once the episode list arrives (see DetailViewModel).
        var total = manga ? item.Snapshot?.TotalChapters : item.Snapshot?.TotalEpisodes;
        if (total is not > 0)
        {
            var highestDone = _progress.Where(kv => kv.Value.Done).Select(kv => kv.Key).DefaultIfEmpty(0).Max();
            total = manga ? highestDone + 1 : highestDone;
        }
        Count = total.Value;
    }

    internal void Initialize(ProgressRowViewModel row)
    {
        row.HasNote = _withNotes.Contains(row.Number);
        var done = _progress.TryGetValue(row.Number, out var p) && p.Done;
        row.InitDone(done, done ? p.At : null);
    }
}
