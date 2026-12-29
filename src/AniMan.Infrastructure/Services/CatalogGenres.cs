using AniMan.Core.Domain.Models;
using AniMan.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AniMan.Infrastructure.Services;

internal static class CatalogGenres
{
    /// <summary>
    /// Batched genre upsert for one or more media items: one query for existing
    /// genres and a diff against existing links, instead of two round-trips per item.
    /// </summary>
    internal static async Task UpsertAsync(
        CatalogDbContext db,
        IReadOnlyList<(int MediaId, IReadOnlyList<CachedGenre> Genres)> items,
        string mediaType,
        CancellationToken ct)
    {
        await ResolveGenreIdsByNameAsync(db, items, ct).ConfigureAwait(false);

        // Items with no genres keep their existing links (same as the old per-item
        // early return).
        var withGenres = items
            .Select(i => (i.MediaId, Genres: i.Genres
                .Where(g => g.Id > 0 && !string.IsNullOrWhiteSpace(g.Name))
                .DistinctBy(g => g.Id)
                .ToList()))
            .Where(i => i.Genres.Count > 0)
            .ToList();
        if (withGenres.Count == 0) return;

        await AddMissingGenresAsync(db, withGenres, ct).ConfigureAwait(false);
        await SyncGenreLinksAsync(db, withGenres, mediaType, ct).ConfigureAwait(false);
    }

    /// <summary>Stages the genres that are neither stored nor already staged in this unit of work.</summary>
    private static async Task AddMissingGenresAsync(
        CatalogDbContext db, List<(int MediaId, List<CachedGenre> Genres)> withGenres, CancellationToken ct)
    {
        var genreIds = withGenres.SelectMany(i => i.Genres.Select(g => g.Id)).Distinct().ToList();
        var existingGenreIds = (await db.Genres
            .Where(g => genreIds.Contains(g.Id))
            .Select(g => g.Id)
            .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet();

        // Include genres already staged in this unit of work but not yet saved to DB.
        // Without this, a genre shared by multiple anime in the same batch (e.g. "Action")
        // would be Add()ed twice → EF "already tracked" InvalidOperationException.
        foreach (var entry in db.ChangeTracker.Entries<CachedGenre>()
            .Where(e => e.State == EntityState.Added))
            existingGenreIds.Add(entry.Entity.Id);

        foreach (var genre in withGenres.SelectMany(i => i.Genres))
            if (existingGenreIds.Add(genre.Id))
                db.Genres.Add(genre);
    }

    /// <summary>Makes each item's genre links exactly its genre list: stale links go, missing ones are staged.</summary>
    private static async Task SyncGenreLinksAsync(
        CatalogDbContext db, List<(int MediaId, List<CachedGenre> Genres)> withGenres, string mediaType, CancellationToken ct)
    {
        var mediaIds = withGenres.Select(i => i.MediaId).ToList();
        var existingLinks = await db.MediaGenres
            .Where(mg => mediaIds.Contains(mg.MediaId) && mg.MediaType == mediaType)
            .ToListAsync(ct).ConfigureAwait(false);

        var desiredPairs = withGenres
            .SelectMany(i => i.Genres.Select(g => (i.MediaId, GenreId: g.Id)))
            .ToHashSet();

        foreach (var link in existingLinks)
        {
            if (!desiredPairs.Remove((link.MediaId, link.GenreId)))
                db.MediaGenres.Remove(link);
        }

        var stagedPairs = db.ChangeTracker.Entries<CachedMediaGenre>()
            .Where(e => e.State == EntityState.Added && e.Entity.MediaType == mediaType)
            .Select(e => (e.Entity.MediaId, e.Entity.GenreId))
            .ToHashSet();

        foreach (var (mediaId, genreId) in desiredPairs)
        {
            if (stagedPairs.Add((mediaId, genreId)))
            {
                db.MediaGenres.Add(new CachedMediaGenre
                {
                    MediaId = mediaId,
                    MediaType = mediaType,
                    GenreId = genreId
                });
            }
        }
    }

    /// <summary>
    /// First id handed out to a genre that arrived without one. MyAnimeList's genre ids are
    /// small two- and three-digit numbers, so this range can never collide with them.
    /// </summary>
    private const int GeneratedGenreIdBase = 10000;

    /// <summary>
    /// Gives an id to genres that arrived with <c>Id == 0</c>, which is how a source without
    /// MyAnimeList genre ids (AniList) reports them. An existing genre of the same name keeps
    /// its id so "Action" stays a single row whichever source supplied it — otherwise the
    /// Stats page would show the same genre twice.
    /// </summary>
    /// <remarks>
    /// Matching is by name only, not by media type: the table's key is the id alone, so a
    /// genre row is already shared between anime and manga.
    /// </remarks>
    private static async Task ResolveGenreIdsByNameAsync(
        CatalogDbContext db,
        IReadOnlyList<(int MediaId, IReadOnlyList<CachedGenre> Genres)> items,
        CancellationToken ct)
    {
        var unresolved = items
            .SelectMany(i => i.Genres)
            .Where(g => g.Id == 0 && !string.IsNullOrWhiteSpace(g.Name))
            .ToList();
        if (unresolved.Count == 0) return;

        // Load the full genre dictionary (a few dozen rows at most) so matching is truly
        // case-insensitive even on SQLite's default case-sensitive TEXT collation.
        var allStored = await db.Genres.AsNoTracking()
            .Select(g => new { g.Id, g.Name })
            .ToListAsync(ct).ConfigureAwait(false);

        var byName = allStored
            .GroupBy(g => g.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

        // Genres added earlier in this same unit of work are not queryable yet.
        var staged = db.ChangeTracker.Entries<CachedGenre>()
            .Where(e => e.State == EntityState.Added && e.Entity.Id != 0)
            .Select(e => e.Entity)
            .ToList();
        foreach (var genre in staged)
            byName.TryAdd(genre.Name.Trim(), genre.Id);

        // Continue after the highest generated id, counting both saved and staged rows.
        var maxStored = allStored
            .Where(g => g.Id >= GeneratedGenreIdBase)
            .Select(g => g.Id)
            .DefaultIfEmpty(0)
            .Max();

        var maxStaged = staged
            .Where(g => g.Id >= GeneratedGenreIdBase)
            .Select(g => g.Id)
            .DefaultIfEmpty(0)
            .Max();

        var nextId = Math.Max(GeneratedGenreIdBase, Math.Max(maxStored, maxStaged) + 1);

        foreach (var genre in unresolved)
        {
            var trimmed = genre.Name.Trim();
            genre.Name = trimmed;
            if (byName.TryGetValue(trimmed, out var existingId))
            {
                genre.Id = existingId;
                continue;
            }

            genre.Id = nextId++;
            byName[trimmed] = genre.Id;
        }
    }
}
