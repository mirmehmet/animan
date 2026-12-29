using AniMan.Core.Domain.Models;
using AniMan.Infrastructure.Data;
using AniMan.Infrastructure.MediaSource.Dtos;
using AniMan.Infrastructure.MediaSource;
using Microsoft.EntityFrameworkCore;

namespace AniMan.Infrastructure.Services;

internal sealed class CatalogMediaCache(CatalogWrites writes)
{
    /// <summary>Writes <paramref name="anime"/> through <see cref="EntityMerge"/> and returns the stored row.</summary>
    internal async Task<CachedAnime> UpsertAnimeAsync(CachedAnime anime, AnimeDto dto, CancellationToken ct)
    {
        CachedAnime stored = anime;
        await writes.ExecuteAsync(async db =>
        {
            var existing = await db.Anime.FindAsync([anime.Id], ct).ConfigureAwait(false);
            var fillOnly = false;
            if (existing is null)
            {
                db.Anime.Add(anime);
            }
            else
            {
                fillOnly = EntityMerge.FillOnly(existing.DataVersion, anime.DataVersion);
                EntityMerge.Apply(db.Entry(existing), anime, fillOnly);
                stored = existing;
            }

            // The fallback source's genre names differ from MAL's; they never replace MAL's links.
            if (!fillOnly)
                await CatalogGenres.UpsertAsync(db, [(anime.Id, MediaMapper.ExtractAnimeGenres(dto))], "anime", ct).ConfigureAwait(false);

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return stored;
    }

    /// <summary>Writes <paramref name="manga"/> through <see cref="EntityMerge"/> and returns the stored row.</summary>
    internal async Task<CachedManga> UpsertMangaAsync(CachedManga manga, MangaDto dto, CancellationToken ct)
    {
        CachedManga stored = manga;
        await writes.ExecuteAsync(async db =>
        {
            var existing = await db.Manga.FindAsync([manga.Id], ct).ConfigureAwait(false);
            var fillOnly = false;
            if (existing is null)
            {
                db.Manga.Add(manga);
            }
            else
            {
                fillOnly = EntityMerge.FillOnly(existing.DataVersion, manga.DataVersion);
                EntityMerge.Apply(db.Entry(existing), manga, fillOnly);
                stored = existing;
            }

            if (!fillOnly)
                await CatalogGenres.UpsertAsync(db, [(manga.Id, MediaMapper.ExtractMangaGenres(dto))], "manga", ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return stored;
    }

    internal async Task<List<CachedAnime>> UpsertAnimeListAsync(
        IReadOnlyList<AnimeDto> dtos, CancellationToken ct)
    {
        // seasons/now can return duplicate MAL IDs — filter invalid IDs and deduplicate before tracking.
        var uniqueDtos = dtos
            .Where(d => d.MalId > 0)
            .GroupBy(d => d.MalId)
            .Select(g => g.First())
            .ToList();
        var mapped = uniqueDtos.Select(MediaMapper.ToAnime).ToList();
        if (mapped.Count == 0)
            return mapped;

        // Mapping is complete above; caching below is best-effort so a database
        // failure cannot discard results the API already returned successfully.
        await writes.TryCacheAsync("anime list", () => writes.ExecuteAsync(async db =>
        {
            var ids = mapped.Select(a => a.Id).ToList();
            var existingMap = await db.Anime
                .Where(a => ids.Contains(a.Id))
                .ToDictionaryAsync(a => a.Id, ct).ConfigureAwait(false);

            var genreWrites = new List<(int, IReadOnlyList<CachedGenre>)>();
            for (var i = 0; i < mapped.Count; i++)
            {
                var anime = mapped[i];
                var fillOnly = false;
                if (existingMap.TryGetValue(anime.Id, out var existing))
                {
                    // List entries are often thinner than the full record: merge, never blank out.
                    fillOnly = EntityMerge.FillOnly(existing.DataVersion, anime.DataVersion);
                    EntityMerge.Apply(db.Entry(existing), anime, fillOnly);
                    mapped[i] = existing;
                }
                else
                {
                    db.Anime.Add(anime);
                }

                if (!fillOnly)
                    genreWrites.Add((anime.Id, MediaMapper.ExtractAnimeGenres(uniqueDtos[i])));
            }

            await CatalogGenres.UpsertAsync(db, genreWrites, "anime", ct).ConfigureAwait(false);

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }, ct)).ConfigureAwait(false);

        return mapped;
    }

    internal async Task<List<CachedManga>> UpsertMangaListAsync(
        IReadOnlyList<MangaDto> dtos, CancellationToken ct)
    {
        var uniqueDtos = dtos
            .Where(d => d.MalId > 0)
            .GroupBy(d => d.MalId)
            .Select(g => g.First())
            .ToList();
        var mapped = uniqueDtos.Select(MediaMapper.ToManga).ToList();
        if (mapped.Count == 0)
            return mapped;

        await writes.TryCacheAsync("manga list", () => writes.ExecuteAsync(async db =>
        {
            var ids = mapped.Select(m => m.Id).ToList();
            var existingMap = await db.Manga
                .Where(m => ids.Contains(m.Id))
                .ToDictionaryAsync(m => m.Id, ct).ConfigureAwait(false);

            var genreWrites = new List<(int, IReadOnlyList<CachedGenre>)>();
            for (var i = 0; i < mapped.Count; i++)
            {
                var manga = mapped[i];
                var fillOnly = false;
                if (existingMap.TryGetValue(manga.Id, out var existing))
                {
                    fillOnly = EntityMerge.FillOnly(existing.DataVersion, manga.DataVersion);
                    EntityMerge.Apply(db.Entry(existing), manga, fillOnly);
                    mapped[i] = existing;
                }
                else
                {
                    db.Manga.Add(manga);
                }

                if (!fillOnly)
                    genreWrites.Add((manga.Id, MediaMapper.ExtractMangaGenres(uniqueDtos[i])));
            }

            await CatalogGenres.UpsertAsync(db, genreWrites, "manga", ct).ConfigureAwait(false);

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }, ct)).ConfigureAwait(false);

        return mapped;
    }
}
