using AniMan.Core.Common;
using AniMan.Core.Domain;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;
using AniMan.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Logging;

namespace AniMan.Infrastructure.Services;

public sealed class SnapshotService(
    IDbContextFactory<LibraryDbContext> libraryFactory,
    IDbContextFactory<CatalogDbContext> catalogFactory,
    ICatalogService catalogService,
    CoverStore coverStore,
    ILogger<SnapshotService> logger) : ISnapshotService
{
    private readonly TimeProvider _time = TimeProvider.System;

    internal SnapshotService(
        IDbContextFactory<LibraryDbContext> libraryFactory,
        IDbContextFactory<CatalogDbContext> catalogFactory,
        ICatalogService catalogService,
        CoverStore coverStore,
        ILogger<SnapshotService> logger,
        TimeProvider time) : this(libraryFactory, catalogFactory, catalogService, coverStore, logger)
    {
        _time = time;
    }

    public async Task<Result<LibraryItem>> SnapshotAsync(
        int malId, MediaType mediaType, int statusId, CancellationToken ct = default)
    {
        if (malId <= 0)
            return Result<LibraryItem>.Failure("Invalid media ID.");

        try
        {
            // Guard: duplicate check (allow re-adding if the existing entry was soft-deleted to Trash)
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var existing = await db.LibraryItems
                .Include(i => i.Snapshot)
                .FirstOrDefaultAsync(i => i.MalId == malId && i.MediaType == mediaType, ct)
                .ConfigureAwait(false);
            if (existing is { DeletedAt: null })
                return Result<LibraryItem>.Failure($"{mediaType} {malId} is already in your library");

            // Fetch metadata BEFORE touching library.db so a network failure never destroys a trashed item.
            var fetched = await FetchSnapshotAsync(malId, mediaType, refresh: false, ct).ConfigureAwait(false);
            if (!fetched.IsSuccess)
                return Result<LibraryItem>.Failure(fetched.Error!, fetched.Kind);
            var (snapshot, coverUrl) = fetched.Value;

            // Download cover; fall back to any existing valid on-disk cover if offline
            snapshot.CoverLocalPath = await ResolveCoverAsync(
                malId, mediaType, coverUrl, existing?.Snapshot?.CoverLocalPath, ct).ConfigureAwait(false);
            snapshot.CoverOriginalUrl = coverUrl;
            snapshot.SnapshotAt = _time.GetUtcNow().UtcDateTime;

            var nowUtc = _time.GetUtcNow().UtcDateTime;
            var today = DateOnly.FromDateTime(_time.GetLocalNow().DateTime);

            if (existing is not null)
            {
                RestoreFromTrash(db, existing, snapshot, statusId, today, nowUtc);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                logger.LogInformation("Restored trashed {Type} {MalId} → LibraryItem {Id}", mediaType, malId, existing.Id);
                return Result<LibraryItem>.Success(existing);
            }

            var dates = TrackingRules.ResolveDatesForStatus(null, null, statusId, today);
            var item = new LibraryItem
            {
                MalId = malId,
                MediaType = mediaType,
                StatusId = statusId,
                StartedAt = dates.StartedAt,
                CompletedAt = dates.CompletedAt,
                AddedAt = nowUtc,
                UpdatedAt = nowUtc,
                Snapshot = snapshot
            };

            // Single SaveChangesAsync → EF wraps both inserts in an implicit transaction.
            // No orphaned LibraryItem if the snapshot fails to save.
            db.LibraryItems.Add(item);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            logger.LogInformation("Snapshot created for {Type} {MalId} → LibraryItem {Id}", mediaType, malId, item.Id);
            return Result<LibraryItem>.Success(item);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Snapshot failed for {Type} {MalId}", mediaType, malId);
            return Result<LibraryItem>.Failure("Failed to add the item to your library.");
        }
    }

    /// <summary>
    /// Brings a trashed item back with refreshed metadata, keeping all watched episodes, read
    /// chapters, ratings and notes. Start/completion dates follow <see cref="TrackingRules"/>
    /// so existing dates are preserved and only missing valid dates are filled.
    /// </summary>
    private static void RestoreFromTrash(
        LibraryDbContext db, LibraryItem existing, MediaSnapshot snapshot, int statusId,
        DateOnly today, DateTime nowUtc)
    {
        var dates = TrackingRules.ResolveDatesForStatus(existing.StartedAt, existing.CompletedAt, statusId, today);
        existing.DeletedAt = null;
        existing.StatusId = statusId;
        existing.UpdatedAt = nowUtc;
        existing.StartedAt = dates.StartedAt;
        existing.CompletedAt = dates.CompletedAt;

        snapshot.LibraryItemId = existing.Id;
        if (existing.Snapshot is null)
        {
            existing.Snapshot = snapshot;
            db.Snapshots.Add(snapshot);
        }
        else
        {
            MergeIntoSnapshot(db.Entry(existing.Snapshot), snapshot);
        }
    }

    public async Task<Result<MediaSnapshot>> ReSnapshotAsync(
        int libraryItemId, CancellationToken ct = default)
    {
        try
        {
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var item = await db.LibraryItems.AsNoTracking()
                .Include(i => i.Snapshot)
                .FirstOrDefaultAsync(i => i.Id == libraryItemId, ct).ConfigureAwait(false);

            if (item is null)
                return Result<MediaSnapshot>.Failure($"LibraryItem {libraryItemId} not found");

            var fetched = await FetchSnapshotAsync(item.MalId, item.MediaType, refresh: true, ct).ConfigureAwait(false);
            if (!fetched.IsSuccess)
                return Result<MediaSnapshot>.Failure(fetched.Error!, fetched.Kind);
            var (fresh, coverUrl) = fetched.Value;

            fresh.CoverLocalPath = await ResolveCoverAsync(
                item.MalId, item.MediaType, coverUrl, item.Snapshot?.CoverLocalPath, ct).ConfigureAwait(false);
            fresh.CoverOriginalUrl = coverUrl ?? item.Snapshot?.CoverOriginalUrl;
            fresh.StreamingPlatforms = item.Snapshot?.StreamingPlatforms;
            fresh.LibraryItemId = libraryItemId;
            fresh.SnapshotAt = DateTime.UtcNow;

            var existing = await db.Snapshots.FindAsync([libraryItemId], ct).ConfigureAwait(false);
            if (existing is null)
            {
                db.Snapshots.Add(fresh);
            }
            else
            {
                MergeIntoSnapshot(db.Entry(existing), fresh);
                fresh = existing;
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            logger.LogInformation("Re-snapshot complete for LibraryItem {Id}", libraryItemId);
            return Result<MediaSnapshot>.Success(fresh);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "ReSnapshot failed for LibraryItem {Id}", libraryItemId);
            return Result<MediaSnapshot>.Failure("Failed to refresh item data.");
        }
    }

    public async Task<Result> FillExtendedMetadataAsync(int libraryItemId, CancellationToken ct = default)
    {
        try
        {
            // Read what to fetch, then release the context before going to the network.
            var target = await LoadBackfillTargetAsync(libraryItemId, ct).ConfigureAwait(false);
            if (target is null)
                return Result.Failure($"Snapshot for LibraryItem {libraryItemId} not found");
            if (target.DataVersion >= MediaDataVersion.Current)
                return Result.Success();

            var fetched = await FetchExtendedFieldsAsync(target.MalId, target.MediaType, ct).ConfigureAwait(false);
            if (!fetched.IsSuccess)
                return Result.Failure(fetched.Error!, fetched.Kind);
            var (apply, dataVersion) = fetched.Value;

            var genres = await LoadGenresJsonAsync(target.MalId, CatalogKind(target.MediaType), ct)
                .ConfigureAwait(false);

            await using (var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
            {
                var snapshot = await db.Snapshots.FindAsync([libraryItemId], ct).ConfigureAwait(false);
                if (snapshot is null)
                    return Result.Failure($"Snapshot for LibraryItem {libraryItemId} disappeared");

                apply(snapshot);
                // An empty list here means the catalog write failed, not that the title lost
                // its genres — keep what the snapshot already has.
                if (genres != "[]")
                    snapshot.Genres = genres;

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            // Only fallback data was available: whatever it could add is saved, but the item is
            // still incomplete. Reported as a failure so the backfill's "stop after N failures in a
            // row" also stops it from re-fetching the whole library while the primary source is down.
            if (dataVersion < MediaDataVersion.Current)
                return Result.Failure("Only partial (fallback) data is available right now.", ErrorKind.ServiceUnavailable);

            return Result.Success();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Extended metadata fill failed for LibraryItem {Id}", libraryItemId);
            return Result.Failure("Failed to fill extended metadata.");
        }
    }

    private sealed record BackfillTarget(int MalId, MediaType MediaType, int DataVersion);

    private async Task<BackfillTarget?> LoadBackfillTargetAsync(int libraryItemId, CancellationToken ct)
    {
        await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Snapshots.AsNoTracking()
            .Where(s => s.LibraryItemId == libraryItemId && s.LibraryItem != null)
            .Select(s => new BackfillTarget(s.LibraryItem!.MalId, s.LibraryItem.MediaType, s.DataVersion))
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches the title fresh (the catalog row may itself predate the extended fields) and returns
    /// how to add its extended fields to a snapshot, with the data version the source delivered.
    /// </summary>
    private async Task<Result<(Action<MediaSnapshot> Apply, int DataVersion)>> FetchExtendedFieldsAsync(
        int malId, MediaType mediaType, CancellationToken ct)
    {
        if (mediaType == MediaType.Anime)
        {
            var result = await catalogService.RefreshAnimeDetailsAsync(malId, ct).ConfigureAwait(false);
            if (!result.IsSuccess)
                return Result<(Action<MediaSnapshot>, int)>.Failure(result.Error!, result.Kind);
            var a = result.Value!;
            // Only ever adds: a value the source did not send keeps what the snapshot has.
            return Result<(Action<MediaSnapshot>, int)>.Success((s =>
            {
                s.TitleEnglish = a.TitleEnglish ?? s.TitleEnglish;
                s.Themes = a.Themes ?? s.Themes;
                s.Demographics = a.Demographics ?? s.Demographics;
                s.DurationMinutes = a.DurationMinutes ?? s.DurationMinutes;
                s.AgeRating = a.AgeRating ?? s.AgeRating;
                s.Source = a.Source ?? s.Source;
                s.DataVersion = Math.Max(s.DataVersion, a.DataVersion);
            }, a.DataVersion));
        }

        var mangaResult = await catalogService.GetMangaAsync(malId, force: true, ct).ConfigureAwait(false);
        if (!mangaResult.IsSuccess)
            return Result<(Action<MediaSnapshot>, int)>.Failure(mangaResult.Error!, mangaResult.Kind);
        var m = mangaResult.Value!;
        return Result<(Action<MediaSnapshot>, int)>.Success((s =>
        {
            s.TitleEnglish = m.TitleEnglish ?? s.TitleEnglish;
            s.Themes = m.Themes ?? s.Themes;
            s.Demographics = m.Demographics ?? s.Demographics;
            s.Authors = m.Authors ?? s.Authors;
            s.DataVersion = Math.Max(s.DataVersion, m.DataVersion);
        }, m.DataVersion));
    }

    /// <summary>
    /// The title's data as a new snapshot (with genres) plus its cover URL. <paramref name="refresh"/>
    /// fetches from the source instead of the catalog cache, without queuing a streaming refresh.
    /// </summary>
    private async Task<Result<(MediaSnapshot Snapshot, string? CoverUrl)>> FetchSnapshotAsync(
        int malId, MediaType mediaType, bool refresh, CancellationToken ct)
    {
        MediaSnapshot snapshot;
        string? coverUrl;

        if (mediaType == MediaType.Anime)
        {
            var result = refresh
                ? await catalogService.RefreshAnimeDetailsAsync(malId, ct).ConfigureAwait(false)
                : await catalogService.GetAnimeAsync(malId, force: false, ct).ConfigureAwait(false);
            if (!result.IsSuccess)
                return Result<(MediaSnapshot, string?)>.Failure(result.Error!, result.Kind);
            snapshot = MapAnimeSnapshot(result.Value!);
            coverUrl = result.Value!.CoverLargeUrl ?? result.Value.CoverMediumUrl;
        }
        else
        {
            var result = await catalogService.GetMangaAsync(malId, force: refresh, ct).ConfigureAwait(false);
            if (!result.IsSuccess)
                return Result<(MediaSnapshot, string?)>.Failure(result.Error!, result.Kind);
            snapshot = MapMangaSnapshot(result.Value!);
            coverUrl = result.Value!.CoverLargeUrl ?? result.Value.CoverMediumUrl;
        }

        snapshot.Genres = await LoadGenresJsonAsync(malId, CatalogKind(mediaType), ct).ConfigureAwait(false);
        return Result<(MediaSnapshot, string?)>.Success((snapshot, coverUrl));
    }

    /// <summary>Downloads the cover; offline, falls back to a valid cover already on disk.</summary>
    private async Task<string?> ResolveCoverAsync(
        int malId, MediaType mediaType, string? coverUrl, string? previousPath, CancellationToken ct) =>
        await coverStore.DownloadAsync(malId, mediaType, coverUrl, ct).ConfigureAwait(false)
        ?? ResolveExistingCoverOnDisk(previousPath, malId, mediaType);

    private static string CatalogKind(MediaType mediaType) => mediaType == MediaType.Anime ? "anime" : "manga";

    // ── Mapping ───────────────────────────────────────────────────────────────

    private static MediaSnapshot MapAnimeSnapshot(Core.Domain.Models.CachedAnime a) => new()
    {
        Title = a.Title,
        TitleJapanese = a.TitleJapanese,
        Synopsis = a.Synopsis,
        Type = a.Type,
        Status = a.Status,
        Studio = a.Studios,
        TotalEpisodes = a.TotalEpisodes,
        AiringStart = a.AiringStart,
        AiringEnd = a.AiringEnd,
        Season = a.Season,
        Year = a.Year,
        MalScore = a.Score,
        Genres = "[]",
        TitleEnglish = a.TitleEnglish,
        Themes = a.Themes,
        Demographics = a.Demographics,
        DurationMinutes = a.DurationMinutes,
        AgeRating = a.AgeRating,
        Source = a.Source,
        // Inherit the catalog row's generation: a snapshot built from a row cached before
        // extended metadata existed stays Legacy, so the backfill still completes it.
        DataVersion = a.DataVersion
    };

    private static MediaSnapshot MapMangaSnapshot(Core.Domain.Models.CachedManga m) => new()
    {
        Title = m.Title,
        TitleJapanese = m.TitleJapanese,
        Synopsis = m.Synopsis,
        Type = m.Type,
        Status = m.Status,
        Studio = m.Serializations,
        TotalChapters = m.TotalChapters,
        TotalVolumes = m.TotalVolumes,
        AiringStart = m.PublishedStart,
        AiringEnd = m.PublishedEnd,
        MalScore = m.Score,
        Genres = "[]",
        TitleEnglish = m.TitleEnglish,
        Themes = m.Themes,
        Demographics = m.Demographics,
        Authors = m.Authors,
        DataVersion = m.DataVersion
    };

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// The snapshot is the user's own copy of a title's data: fresh data may extend or update
    /// it, never erase it, and fallback-source data only fills its gaps (see <see cref="EntityMerge"/>).
    /// </summary>
    private static void MergeIntoSnapshot(EntityEntry<MediaSnapshot> stored, MediaSnapshot fresh)
    {
        // An empty genre list means the catalog had none to give, not that the title lost its genres.
        if (fresh.Genres == "[]")
            fresh.Genres = stored.Entity.Genres;

        EntityMerge.Apply(stored, fresh, EntityMerge.FillOnly(stored.Entity.DataVersion, fresh.DataVersion));
    }

    private string? ResolveExistingCoverOnDisk(string? previousPath, int malId, MediaType mediaType)
    {
        if (!string.IsNullOrWhiteSpace(previousPath) &&
            new FileInfo(previousPath) is { Exists: true, Length: > 0 })
        {
            return previousPath;
        }

        return coverStore.GetExistingLocalPath(malId, mediaType);
    }

    private async Task<string> LoadGenresJsonAsync(int malId, string mediaType, CancellationToken ct)
    {
        try
        {
            await using var catalogDb = await catalogFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var genres = await catalogDb.GenreNamesOf(malId, mediaType).ToListAsync(ct).ConfigureAwait(false);
            return NameList.ToJson(genres);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Genre load failed for {MalId}", malId);
            return "[]";
        }
    }
}
