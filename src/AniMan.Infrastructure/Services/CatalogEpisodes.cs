using AniMan.Core.Common;
using AniMan.Core.Domain.Models;
using AniMan.Infrastructure.Data;
using AniMan.Infrastructure.MediaSource;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AniMan.Infrastructure.Services;

internal sealed class CatalogEpisodes(
    IDbContextFactory<CatalogDbContext> catalogFactory,
    IMediaSourceClient sourceClient,
    CatalogWrites writes,
    CatalogRefresh refresh,
    Func<int, CancellationToken, Task<Result<CachedAnime>>> loadAnime,
    ILogger<CatalogService> logger)
{
    private const int MaxEpisodePages = 100;

    internal async Task<Result<IReadOnlyList<CachedEpisode>>> GetAnimeEpisodesAsync(
        int malId, CancellationToken ct = default)
    {
        if (malId <= 0)
            return Result<IReadOnlyList<CachedEpisode>>.Failure("Invalid anime ID.");

        try
        {
            await using var db = await catalogFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var anime = await db.Anime.AsNoTracking().Where(a => a.Id == malId)
                .Select(a => new { a.TotalEpisodes }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            var totalEpisodes = anime?.TotalEpisodes;
            if (anime is null)
            {
                var animeResult = await loadAnime(malId, ct).ConfigureAwait(false);
                if (!animeResult.IsSuccess)
                    return Result<IReadOnlyList<CachedEpisode>>.Failure(animeResult.Error!, animeResult.Kind);
                totalEpisodes = animeResult.Value!.TotalEpisodes;
            }

            var cached = await db.Episodes.AsNoTracking()
                .Where(e => e.AnimeId == malId)
                .OrderBy(e => e.EpisodeNumber)
                .ToListAsync(ct).ConfigureAwait(false);

            if (cached.Count > 0)
            {
                // Freshness follows the episodes' own fetch time: the anime row is re-stamped
                // whenever the title shows up in a season/search/top list, which would otherwise
                // keep an airing show's episode list "fresh" forever.
                // Stale-while-revalidate, like the anime/manga rows: answer from the cache at once
                // (also offline) and refresh in the background.
                var oldestFetch = cached.Min(e => e.FetchedAt);
                if (await refresh.IsStaleAsync(oldestFetch, ct).ConfigureAwait(false))
                {
                    refresh.Queue("episodes", malId,
                        bg => FetchAndCacheEpisodesAsync(malId, totalEpisodes, cached, bg));
                }

                return Result<IReadOnlyList<CachedEpisode>>.Success(cached);
            }

            return await FetchAndCacheEpisodesAsync(malId, totalEpisodes, cached, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "GetAnimeEpisodes failed for {Id}", malId);
            return Result<IReadOnlyList<CachedEpisode>>.Failure("Failed to load episode list.");
        }
    }

    private async Task<Result<IReadOnlyList<CachedEpisode>>> FetchAndCacheEpisodesAsync(
        int malId, int? totalEpisodes, IReadOnlyList<CachedEpisode> existingCached, CancellationToken ct)
    {
        var (allEpisodes, failedMidway, failureError, page) =
            await FetchEpisodePagesAsync(malId, totalEpisodes, ct).ConfigureAwait(false);

        if (failedMidway)
        {
            if (existingCached.Count > 0)
            {
                logger.LogWarning(
                    "Episode refresh failed at page {Page} for anime {Id}; preserving {Count} cached episodes",
                    page, malId, existingCached.Count);
                return Result<IReadOnlyList<CachedEpisode>>.Success(existingCached);
            }

            if (allEpisodes.Count == 0)
                return Result<IReadOnlyList<CachedEpisode>>.Failure(failureError ?? "Failed to load episode list.");

            logger.LogWarning(
                "Episode fetch truncated at page {Page} for anime {Id}; serving {Count} episodes without overwriting cache",
                page, malId, allEpisodes.Count);
            return Result<IReadOnlyList<CachedEpisode>>.Success(allEpisodes);
        }

        // An empty answer is "nothing to add", never "the episodes are gone": the fallback
        // source has no episode lists at all, so it must not replace titled cached episodes.
        if (allEpisodes.Count == 0 && existingCached.Count > 0)
        {
            logger.LogDebug("Source returned no episodes for anime {Id}; keeping {Count} cached episodes",
                malId, existingCached.Count);
            return Result<IReadOnlyList<CachedEpisode>>.Success(existingCached);
        }

        // Placeholder fallback: the source lists no episodes but we know the total
        if (allEpisodes.Count == 0 && totalEpisodes > 0)
        {
            for (int i = 1; i <= totalEpisodes; i++)
                allEpisodes.Add(MediaMapper.ToPlaceholderEpisode(malId, i));
        }

        await writes.TryCacheAsync($"episodes for anime {malId}",
            () => ReplaceCachedEpisodesAsync(malId, allEpisodes, ct)).ConfigureAwait(false);

        return Result<IReadOnlyList<CachedEpisode>>.Success(allEpisodes);
    }

    /// <summary>
    /// The episode list page by page. <c>FailedMidway</c> means it is incomplete; <c>Page</c> is
    /// the page it stopped at. Episodes come back numbered, de-duplicated and in order.
    /// </summary>
    private async Task<(List<CachedEpisode> Episodes, bool FailedMidway, string? Error, int Page)> FetchEpisodePagesAsync(
        int malId, int? totalEpisodes, CancellationToken ct)
    {
        var allEpisodes = new List<CachedEpisode>();
        var failedMidway = false;
        string? failureError = null;
        int page = 1;

        while (page <= MaxEpisodePages)
        {
            var result = await sourceClient.GetAnimeEpisodesAsync(malId, page, ct).ConfigureAwait(false);
            if (!result.IsSuccess || result.Value?.Data is null)
            {
                failedMidway = true;
                failureError = result.Error;
                break;
            }

            if (result.Value.Data.Count == 0)
            {
                // If an earlier page reported HasNextPage == true and we still haven't reached
                // totalEpisodes, an empty page (e.g. AniList fallback on page > 1) means the
                // multi-page list was truncated rather than legitimately empty.
                if (page > 1 && (totalEpisodes is null || allEpisodes.Count < totalEpisodes.Value))
                    failedMidway = true;
                break;
            }

            allEpisodes.AddRange(result.Value.Data.Select(e => MediaMapper.ToEpisode(e, malId)));

            if (result.Value.Pagination?.HasNextPage != true) break;
            page++;
        }

        var cleaned = allEpisodes
            .Where(e => e.EpisodeNumber > 0)
            .DistinctBy(e => e.EpisodeNumber)
            .OrderBy(e => e.EpisodeNumber)
            .ToList();
        return (cleaned, failedMidway, failureError, page);
    }

    private Task ReplaceCachedEpisodesAsync(int malId, List<CachedEpisode> episodes, CancellationToken ct) =>
        writes.ExecuteAsync(async db =>
        {
            if (!await db.Anime.AnyAsync(a => a.Id == malId, ct).ConfigureAwait(false))
            {
                logger.LogDebug("Skipping episode cache write for anime {Id}: parent anime not in catalog", malId);
                return;
            }

            // Compare under the write gate, not against the stale list handed to the caller.
            var query = db.Episodes.Where(e => e.AnimeId == malId);
            var existing = await query.AsNoTracking().OrderBy(e => e.EpisodeNumber)
                .ToListAsync(ct).ConfigureAwait(false);
            static (int, string?, string?, string?, int?) Content(CachedEpisode e) =>
                (e.EpisodeNumber, e.Title, e.TitleJapanese, e.AiredAt, e.Duration);

            if (existing.Select(Content).SequenceEqual(episodes.Select(Content)))
            {
                if (episodes.Count == 0) return;
                var fetched = episodes[0].FetchedAt;
                await query.ExecuteUpdateAsync(s => s.SetProperty(e => e.FetchedAt, fetched), ct).ConfigureAwait(false);
                return;
            }

            db.Episodes.RemoveRange(existing);
            db.Episodes.AddRange(episodes);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            logger.LogInformation("Cached {Count} episodes for anime {Id}", episodes.Count, malId);
        }, ct);
}
