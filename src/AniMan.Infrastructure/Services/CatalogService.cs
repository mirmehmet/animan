using AniMan.Core.Common;
using AniMan.Core.Domain;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;
using AniMan.Infrastructure.Data;
using AniMan.Infrastructure.MediaSource;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AniMan.Infrastructure.Services;

public sealed class CatalogService : ICatalogService
{
    private readonly IDbContextFactory<CatalogDbContext> _catalogFactory;
    private readonly IMediaSourceClient _sourceClient;
    private readonly ILogger<CatalogService> _logger;
    private readonly CatalogWrites _writes;
    private readonly CatalogRefresh _refresh;
    private readonly CatalogMediaCache _cache;
    private readonly CatalogEpisodes _episodes;
    private readonly CatalogStreaming _streaming;

    public CatalogService(
        IDbContextFactory<CatalogDbContext> catalogFactory,
        IMediaSourceClient sourceClient,
        ISettingsService settingsService,
        BackgroundWork backgroundWork,
        ILogger<CatalogService> logger)
    {
        _catalogFactory = catalogFactory;
        _sourceClient = sourceClient;
        _logger = logger;
        _writes = new(catalogFactory, logger);
        _refresh = new(settingsService, backgroundWork);
        _cache = new(_writes);
        _episodes = new(catalogFactory, sourceClient, _writes, _refresh, LoadAnimeAsync, logger);
        _streaming = new(catalogFactory, sourceClient, _writes, _refresh, LoadAnimeAsync, logger);
    }

    // A missing parent must be loaded before child rows can be written.
    private Task<Result<CachedAnime>> LoadAnimeAsync(int malId, CancellationToken ct) =>
        GetAnimeAsync(malId, force: false, ct);

    public static void ClearCaches() => CatalogStreaming.ClearCaches();

    internal static Task RunExclusiveAsync(Func<Task> work, CancellationToken ct) =>
        CatalogWrites.RunExclusiveAsync(work, ct);

    public async Task<Result<IReadOnlyList<CachedAnime>>> SearchAnimeAsync(
        string query, CancellationToken ct = default)
    {
        try
        {
            var apiResult = await _sourceClient.SearchAnimeAsync(query, ct: ct).ConfigureAwait(false);
            if (!apiResult.IsSuccess)
                return Result<IReadOnlyList<CachedAnime>>.Failure(apiResult.Error!, apiResult.Kind);

            var items = apiResult.Value!.Data ?? [];
            var anime = await _cache.UpsertAnimeListAsync(items, ct).ConfigureAwait(false);
            return Result<IReadOnlyList<CachedAnime>>.Success(anime);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SearchAnime failed for '{Query}'", query);
            return Result<IReadOnlyList<CachedAnime>>.Failure("Search failed. Please try again.");
        }
    }

    public async Task<Result<IReadOnlyList<CachedManga>>> SearchMangaAsync(
        string query, CancellationToken ct = default)
    {
        try
        {
            var apiResult = await _sourceClient.SearchMangaAsync(query, ct: ct).ConfigureAwait(false);
            if (!apiResult.IsSuccess)
                return Result<IReadOnlyList<CachedManga>>.Failure(apiResult.Error!, apiResult.Kind);

            var items = apiResult.Value!.Data ?? [];
            var manga = await _cache.UpsertMangaListAsync(items, ct).ConfigureAwait(false);
            return Result<IReadOnlyList<CachedManga>>.Success(manga);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SearchManga failed for '{Query}'", query);
            return Result<IReadOnlyList<CachedManga>>.Failure("Search failed. Please try again.");
        }
    }

    public async Task<Result<CachedAnime>> GetAnimeAsync(
        int malId, bool force = false, CancellationToken ct = default)
    {
        if (malId <= 0)
            return Result<CachedAnime>.Failure("Invalid anime ID.");

        try
        {
            if (force)
                return await FetchAndCacheAnimeAsync(malId, ct).ConfigureAwait(false);

            await using var db = await _catalogFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var cached = await db.Anime.AsNoTracking()
                .FirstOrDefaultAsync(a => a.Id == malId, ct).ConfigureAwait(false);

            if (cached is not null)
            {
                if (cached.DataVersion >= MediaDataVersion.Current &&
                    !await _refresh.IsStaleAsync(cached.FetchedAt, ct).ConfigureAwait(false))
                    return Result<CachedAnime>.Success(cached);

                _refresh.Queue("anime", malId,
                    bg => FetchAndCacheAnimeAsync(malId, bg));
                return Result<CachedAnime>.Success(cached);
            }

            return await FetchAndCacheAnimeAsync(malId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetAnime failed for {Id}", malId);
            return Result<CachedAnime>.Failure("Failed to load anime details.");
        }
    }

    public async Task<Result<CachedAnime>> RefreshAnimeDetailsAsync(int malId, CancellationToken ct = default)
    {
        if (malId <= 0)
            return Result<CachedAnime>.Failure("Invalid anime ID.");

        try
        {
            // Backfill and re-snapshot used to queue a hidden streaming request per title (AM-119).
            return await FetchAndCacheAnimeAsync(malId, ct, refreshStreaming: false).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RefreshAnimeDetails failed for {Id}", malId);
            return Result<CachedAnime>.Failure("Failed to load anime details.");
        }
    }

    public async Task<Result<CachedManga>> GetMangaAsync(
        int malId, bool force = false, CancellationToken ct = default)
    {
        if (malId <= 0)
            return Result<CachedManga>.Failure("Invalid manga ID.");

        try
        {
            if (force)
                return await FetchAndCacheMangaAsync(malId, ct).ConfigureAwait(false);

            await using var db = await _catalogFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var cached = await db.Manga.AsNoTracking()
                .FirstOrDefaultAsync(m => m.Id == malId, ct).ConfigureAwait(false);

            if (cached is not null)
            {
                if (cached.DataVersion >= MediaDataVersion.Current &&
                    !await _refresh.IsStaleAsync(cached.FetchedAt, ct).ConfigureAwait(false))
                    return Result<CachedManga>.Success(cached);

                _refresh.Queue("manga", malId,
                    bg => FetchAndCacheMangaAsync(malId, bg));
                return Result<CachedManga>.Success(cached);
            }

            return await FetchAndCacheMangaAsync(malId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetManga failed for {Id}", malId);
            return Result<CachedManga>.Failure("Failed to load manga details.");
        }
    }

    public Task<Result<IReadOnlyList<CachedEpisode>>> GetAnimeEpisodesAsync(
        int malId, CancellationToken ct = default) =>
        _episodes.GetAnimeEpisodesAsync(malId, ct);

    public async Task<Result<IReadOnlyList<CachedAnime>>> GetCurrentSeasonAsync(
        CancellationToken ct = default)
    {
        try
        {
            var result = await _sourceClient.GetCurrentSeasonAsync(ct).ConfigureAwait(false);
            if (!result.IsSuccess)
                return Result<IReadOnlyList<CachedAnime>>.Failure(result.Error!, result.Kind);

            var anime = await _cache.UpsertAnimeListAsync(result.Value!.Data ?? [], ct).ConfigureAwait(false);
            return Result<IReadOnlyList<CachedAnime>>.Success(anime);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetCurrentSeason failed");
            return Result<IReadOnlyList<CachedAnime>>.Failure("Failed to load season data.");
        }
    }

    public async Task<Result<PagedList<CachedAnime>>> GetTopAnimeAsync(
        int page = 1, CancellationToken ct = default)
    {
        try
        {
            var result = await _sourceClient.GetTopAnimeAsync(page, ct).ConfigureAwait(false);
            if (!result.IsSuccess)
                return Result<PagedList<CachedAnime>>.Failure(result.Error!, result.Kind);

            var anime = await _cache.UpsertAnimeListAsync(result.Value!.Data ?? [], ct).ConfigureAwait(false);
            return Result<PagedList<CachedAnime>>.Success(
                new PagedList<CachedAnime>(anime, result.Value.Pagination?.HasNextPage ?? false));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetTopAnime page {Page} failed", page);
            return Result<PagedList<CachedAnime>>.Failure("Failed to load top anime.");
        }
    }

    public async Task<Result<PagedList<CachedManga>>> GetTopMangaAsync(
        int page = 1, CancellationToken ct = default)
    {
        try
        {
            var result = await _sourceClient.GetTopMangaAsync(page, ct).ConfigureAwait(false);
            if (!result.IsSuccess)
                return Result<PagedList<CachedManga>>.Failure(result.Error!, result.Kind);

            var manga = await _cache.UpsertMangaListAsync(result.Value!.Data ?? [], ct).ConfigureAwait(false);
            return Result<PagedList<CachedManga>>.Success(
                new PagedList<CachedManga>(manga, result.Value.Pagination?.HasNextPage ?? false));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetTopManga page {Page} failed", page);
            return Result<PagedList<CachedManga>>.Failure("Failed to load top manga.");
        }
    }

    public Task<Result<IReadOnlyList<CachedAnimeStreaming>>> GetAnimeStreamingAsync(
        int malId, bool force = false, CancellationToken ct = default) =>
        _streaming.GetAnimeStreamingAsync(malId, force, ct);

    public async Task<Result<IReadOnlyList<string>>> GetGenresAsync(
        int malId, string mediaType, CancellationToken ct = default)
    {
        try
        {
            await using var db = await _catalogFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var names = await db.GenreNamesOf(malId, mediaType).ToListAsync(ct).ConfigureAwait(false);
            return Result<IReadOnlyList<string>>.Success(names);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetGenres failed for {Id}/{Type}", malId, mediaType);
            return Result<IReadOnlyList<string>>.Failure("Failed to load genres.");
        }
    }

    private async Task<Result<CachedAnime>> FetchAndCacheAnimeAsync(
        int malId, CancellationToken ct, bool refreshStreaming = true)
    {
        var apiResult = await _sourceClient.GetAnimeFullAsync(malId, ct).ConfigureAwait(false);
        if (!apiResult.IsSuccess || apiResult.Value?.Data is null)
            return Result<CachedAnime>.Failure(apiResult.Error ?? "No data from the media source", apiResult.Kind);

        var anime = MediaMapper.ToAnime(apiResult.Value.Data);
        // Answer with the stored row after the merge: when the fallback source filled only
        // gaps, the MAL data already cached is the better answer (snapshots are built from it).
        var stored = anime;
        await _writes.TryCacheAsync($"anime {malId}", async () =>
        {
            stored = await _cache.UpsertAnimeAsync(anime, apiResult.Value.Data, ct).ConfigureAwait(false);
            // Queue only after the write gate has been released.
            if (refreshStreaming)
                _streaming.QueueRefresh(anime.Id);
        }).ConfigureAwait(false);
        return Result<CachedAnime>.Success(stored);
    }

    private async Task<Result<CachedManga>> FetchAndCacheMangaAsync(
        int malId, CancellationToken ct)
    {
        var apiResult = await _sourceClient.GetMangaFullAsync(malId, ct).ConfigureAwait(false);
        if (!apiResult.IsSuccess || apiResult.Value?.Data is null)
            return Result<CachedManga>.Failure(apiResult.Error ?? "No data from the media source", apiResult.Kind);

        var manga = MediaMapper.ToManga(apiResult.Value.Data);
        var stored = manga;
        await _writes.TryCacheAsync($"manga {malId}",
            async () => stored = await _cache.UpsertMangaAsync(manga, apiResult.Value.Data, ct).ConfigureAwait(false))
            .ConfigureAwait(false);
        return Result<CachedManga>.Success(stored);
    }
}
