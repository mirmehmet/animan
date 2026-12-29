using System.Collections.Concurrent;
using AniMan.Core.Common;
using AniMan.Core.Domain.Models;
using AniMan.Infrastructure.Data;
using AniMan.Infrastructure.MediaSource;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AniMan.Infrastructure.Services;

internal sealed class CatalogStreaming(
    IDbContextFactory<CatalogDbContext> catalogFactory,
    IMediaSourceClient sourceClient,
    CatalogWrites writes,
    CatalogRefresh refresh,
    Func<int, CancellationToken, Task<Result<CachedAnime>>> loadAnime,
    ILogger<CatalogService> logger)
{
    private static readonly ConcurrentDictionary<int, DateTime> NegativeStreamingCache = new();
    private static readonly ConcurrentDictionary<int, Task<Result<IReadOnlyList<CachedAnimeStreaming>>>> StreamingFetches = new();

    internal static void ClearCaches() => NegativeStreamingCache.Clear();

    internal void QueueRefresh(int malId) =>
        refresh.Queue("streaming", malId, bg => FetchAndCacheStreamingAsync(malId, bg));

    internal async Task<Result<IReadOnlyList<CachedAnimeStreaming>>> GetAnimeStreamingAsync(
        int malId, bool force = false, CancellationToken ct = default)
    {
        if (malId <= 0)
            return Result<IReadOnlyList<CachedAnimeStreaming>>.Failure("Invalid anime ID.");

        try
        {
            if (!force)
            {
                await using var db = await catalogFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                var rows = await db.AnimeStreaming.AsNoTracking()
                    .Where(s => s.AnimeId == malId).ToListAsync(ct).ConfigureAwait(false);

                if (rows.Count > 0)
                    return Result<IReadOnlyList<CachedAnimeStreaming>>.Success(rows);

                if (NegativeStreamingCache.TryGetValue(malId, out var lastChecked) &&
                    DateTime.UtcNow - lastChecked < TimeSpan.FromHours(24))
                {
                    return Result<IReadOnlyList<CachedAnimeStreaming>>.Success(rows);
                }
            }

            return await FetchStreamingSharedAsync(malId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "GetAnimeStreaming failed for {Id}", malId);
            return Result<IReadOnlyList<CachedAnimeStreaming>>.Failure("Failed to load streaming info.");
        }
    }

    /// <summary>
    /// Fetches an anime's streaming links once even when several callers ask at the same time
    /// (the detail page and a refresh, say): the first caller fetches, the others await its
    /// result. If the first caller gives up (its page closed), a caller still waiting fetches
    /// for itself instead of failing. While the fetch runs, the background refresh for the same
    /// title stands down.
    /// </summary>
    private async Task<Result<IReadOnlyList<CachedAnimeStreaming>>> FetchStreamingSharedAsync(
        int malId, CancellationToken ct)
    {
        while (true)
        {
            var mine = new TaskCompletionSource<Result<IReadOnlyList<CachedAnimeStreaming>>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var shared = StreamingFetches.GetOrAdd(malId, mine.Task);
            if (shared != mine.Task)
            {
                try
                {
                    return await shared.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    continue; // the fetching caller was cancelled, not this one: fetch again
                }
            }

            var ownsInFlight = CatalogRefresh.TryBegin("streaming", malId);
            try
            {
                var result = await FetchAndCacheStreamingAsync(malId, ct).ConfigureAwait(false);
                mine.SetResult(result);
                return result;
            }
            catch (OperationCanceledException)
            {
                mine.SetCanceled(CancellationToken.None);
                throw;
            }
            catch (Exception ex)
            {
                // Handed to waiters as a failed result rather than an exception, so a fetch
                // nobody else awaited cannot surface later as an unobserved task exception.
                logger.LogError(ex, "Streaming fetch failed for {Id}", malId);
                var failure = Result<IReadOnlyList<CachedAnimeStreaming>>.Failure("Failed to load streaming info.");
                mine.SetResult(failure);
                return failure;
            }
            finally
            {
                StreamingFetches.TryRemove(new KeyValuePair<int, Task<Result<IReadOnlyList<CachedAnimeStreaming>>>>(malId, mine.Task));
                if (ownsInFlight)
                    CatalogRefresh.End("streaming", malId);
            }
        }
    }

    private async Task<Result<IReadOnlyList<CachedAnimeStreaming>>> FetchAndCacheStreamingAsync(
        int malId, CancellationToken ct)
    {
        var result = await sourceClient.GetAnimeStreamingAsync(malId, ct).ConfigureAwait(false);
        if (!result.IsSuccess)
            return Result<IReadOnlyList<CachedAnimeStreaming>>.Failure(result.Error ?? "Failed to load streaming info.", result.Kind);

        var data = result.Value?.Data ?? [];
        var streaming = data
            .Where(s => !string.IsNullOrWhiteSpace(s.Name))
            .Select(s => MediaMapper.ToStreaming(s, malId))
            .DistinctBy(s => s.PlatformName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (streaming.Count == 0)
        {
            NegativeStreamingCache[malId] = DateTime.UtcNow;
        }
        else
        {
            NegativeStreamingCache.TryRemove(malId, out _);
        }

        await writes.TryCacheAsync($"streaming for anime {malId}", async () =>
        {
            // Ensure parent anime exists BEFORE taking WriteGate so GetAnimeAsync -> UpsertAnimeAsync
            // never deadlocks on WriteGate.
            bool hasParent;
            await using (var checkDb = await catalogFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
            {
                hasParent = await checkDb.Anime.AnyAsync(a => a.Id == malId, ct).ConfigureAwait(false);
            }

            if (!hasParent)
            {
                var parentResult = await loadAnime(malId, ct).ConfigureAwait(false);
                if (!parentResult.IsSuccess)
                {
                    logger.LogDebug("Skipping streaming cache write for anime {Id}: parent anime not in catalog", malId);
                    return;
                }
            }

            await writes.ExecuteAsync(async db =>
            {
                if (!await db.Anime.AnyAsync(a => a.Id == malId, ct).ConfigureAwait(false))
                {
                    logger.LogDebug("Skipping streaming cache write for anime {Id}: parent anime not in catalog", malId);
                    return;
                }

                var existing = db.AnimeStreaming.Where(s => s.AnimeId == malId);
                db.AnimeStreaming.RemoveRange(existing);
                db.AnimeStreaming.AddRange(streaming);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }).ConfigureAwait(false);

        return Result<IReadOnlyList<CachedAnimeStreaming>>.Success(streaming);
    }
}
