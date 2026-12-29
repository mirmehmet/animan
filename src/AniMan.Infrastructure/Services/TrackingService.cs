using System.Globalization;
using AniMan.Core.Common;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;
using AniMan.Core.Domain;
using AniMan.Core.Library;
using AniMan.Core.Statistics;
using AniMan.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AniMan.Infrastructure.Services;

public sealed class TrackingService(
    IDbContextFactory<LibraryDbContext> libraryFactory,
    ILogger<TrackingService> logger,
    CoverStore coverStore) : ITrackingService
{
    private readonly TimeProvider _time = TimeProvider.System;

    internal TrackingService(
        IDbContextFactory<LibraryDbContext> libraryFactory,
        ILogger<TrackingService> logger,
        CoverStore coverStore,
        TimeProvider time) : this(libraryFactory, logger, coverStore)
    {
        _time = time;
    }
    private const string LoadError = "Failed to load your library.";
    private const string ProgressError = "Failed to update your progress.";
    private const string SaveError = "Failed to save your changes.";

    public async Task<Result<DashboardSection>> GetDashboardAsync(MediaType mediaType, CancellationToken ct = default)
    {
        try
        {
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            int activeStatus = mediaType == MediaType.Anime ? TrackingStatusIds.Watching : TrackingStatusIds.Reading;
            var titles = db.LibraryItems.AsNoTracking().Where(i => i.MediaType == mediaType && i.DeletedAt == null);
            var counts = await titles.GroupBy(i => i.StatusId)
                .Select(g => new { Status = g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.Status, g => g.Count, ct).ConfigureAwait(false);
            var active = counts.GetValueOrDefault(activeStatus);
            List<DashboardCard> recent = active == 0 ? [] : await titles.Where(i => i.StatusId == activeStatus)
                .OrderByDescending(i => i.UpdatedAt).ThenBy(i => i.Id).Take(10)
                .Select(i => new DashboardCard(i.Id, i.MediaType, i.Snapshot!.Title, i.Snapshot.CoverLocalPath))
                .ToListAsync(ct).ConfigureAwait(false);
            return Result<DashboardSection>.Success(new(counts.Values.Sum(), active,
                counts.GetValueOrDefault(TrackingStatusIds.Completed), recent));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "GetDashboard failed for {Type}", mediaType);
            return Result<DashboardSection>.Failure(LoadError, ErrorKind.LocalData);
        }
    }

    public async Task<Result<IReadOnlyList<StatsItem>>> GetStatsAsync(MediaType mediaType, CancellationToken ct = default)
    {
        try
        {
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var anime = mediaType == MediaType.Anime;
            var titles = db.LibraryItems.AsNoTracking().Where(i => i.MediaType == mediaType && i.DeletedAt == null);
            var marks = anime
                ? titles.SelectMany(i => i.EpisodeProgress.Where(e => e.IsWatched)
                    .Select(e => new { e.LibraryItemId, At = e.WatchedAt }))
                : titles.SelectMany(i => i.ChapterProgress.Where(c => c.IsRead)
                    .Select(c => new { c.LibraryItemId, At = c.ReadAt }));

            // Stream only completed units. An undated mark contributes to totals but not the calendar.
            var progress = new Dictionary<int, (int Count, List<DateOnly> Days)>();
            await foreach (var mark in marks.AsAsyncEnumerable().WithCancellation(ct).ConfigureAwait(false))
            {
                var (count, days) = progress.GetValueOrDefault(mark.LibraryItemId);
                days ??= [];
                if (mark.At is { } at) days.Add(DateOnly.FromDateTime(at.ToLocalTime()));
                progress[mark.LibraryItemId] = (count + 1, days);
            }

            var rows = titles.OrderByDescending(i => i.UpdatedAt).Select(i => new
            {
                i.Id, i.StatusId, i.Status!.Name, i.Status.Color, i.UserRating, i.Score, i.CompletedAt,
                i.Snapshot!.MalScore, i.Snapshot.Year, i.Snapshot.AiringStart, i.Snapshot.Genres,
                Minutes = anime ? i.Snapshot.DurationMinutes : null,
                Total = anime ? i.Snapshot.TotalEpisodes : i.Snapshot.TotalChapters,
                Rewatches = anime ? i.RewatchCount : 0
            });
            var items = new List<StatsItem>();
            await foreach (var row in rows.AsAsyncEnumerable().WithCancellation(ct).ConfigureAwait(false))
            {
                var (done, days) = progress.GetValueOrDefault(row.Id);
                items.Add(new(new StatsEntry
                {
                    StatusId = row.StatusId,
                    Rating = RatingParser.EffectiveRating(row.UserRating, row.Score),
                    MalScore = row.MalScore,
                    MinutesPerUnit = row.Minutes,
                    TotalUnits = row.Total,
                    RewatchCount = row.Rewatches,
                    UnitsDone = done,
                    UnitDates = days ?? [],
                    CompletedAt = row.CompletedAt,
                    Year = MediaYear.Of(row.Year, row.AiringStart),
                    Genres = NameList.Parse(row.Genres)
                }, row.Name, row.Color));
            }
            return Result<IReadOnlyList<StatsItem>>.Success(items);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "GetStats failed for {Type}", mediaType);
            return Result<IReadOnlyList<StatsItem>>.Failure(LoadError, ErrorKind.LocalData);
        }
    }

    public async Task<Result<IReadOnlyList<LibraryItem>>> GetLibraryAsync(
        MediaType mediaType, CancellationToken ct = default)
    {
        try
        {
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var items = await db.LibraryItems.AsNoTracking()
                .AsSplitQuery()
                .Include(i => i.Snapshot)
                .Include(i => i.Status)
                .Include(i => i.EpisodeProgress)
                .Include(i => i.ChapterProgress)
                .Where(i => i.MediaType == mediaType && i.DeletedAt == null)
                .OrderByDescending(i => i.UpdatedAt)
                .ToListAsync(ct).ConfigureAwait(false);
            return Result<IReadOnlyList<LibraryItem>>.Success(items);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "GetLibrary failed for {Type}", mediaType);
            return Result<IReadOnlyList<LibraryItem>>.Failure(LoadError, ErrorKind.LocalData);
        }
    }

    public async Task<Result<IReadOnlyList<LibraryOverviewItem>>> GetLibraryOverviewAsync(
        MediaType mediaType, CancellationToken ct = default)
    {
        try
        {
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            // Snapshot and status come along; progress rows stay in the database and only
            // their count is read, so a long-running series costs one number, not a row each.
            var rows = await db.LibraryItems.AsNoTracking()
                .Where(i => i.MediaType == mediaType && i.DeletedAt == null)
                .OrderByDescending(i => i.UpdatedAt)
                .Select(i => new
                {
                    Item = i,
                    i.Snapshot,
                    i.Status,
                    Done = mediaType == MediaType.Anime
                        ? i.EpisodeProgress.Count(e => e.IsWatched)
                        : i.ChapterProgress.Count(c => c.IsRead)
                })
                .ToListAsync(ct).ConfigureAwait(false);

            return Result<IReadOnlyList<LibraryOverviewItem>>.Success(
            [
                .. rows.Select(r =>
                {
                    r.Item.Snapshot = r.Snapshot;
                    r.Item.Status = r.Status;
                    return new LibraryOverviewItem(r.Item, r.Done);
                })
            ]);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "GetLibraryOverview failed for {Type}", mediaType);
            return Result<IReadOnlyList<LibraryOverviewItem>>.Failure(LoadError, ErrorKind.LocalData);
        }
    }

    public async Task<Result<IReadOnlySet<(int MalId, MediaType MediaType)>>> GetLibraryKeysAsync(
        CancellationToken ct = default)
    {
        try
        {
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var keys = await db.LibraryItems.AsNoTracking()
                .Where(i => i.DeletedAt == null)
                .Select(i => new { i.MalId, i.MediaType })
                .ToListAsync(ct).ConfigureAwait(false);
            return Result<IReadOnlySet<(int, MediaType)>>.Success(
                keys.Select(k => (k.MalId, k.MediaType)).ToHashSet());
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "GetLibraryKeys failed");
            return Result<IReadOnlySet<(int, MediaType)>>.Failure(LoadError, ErrorKind.LocalData);
        }
    }

    public async Task<Result<int?>> FindItemIdAsync(
        int malId, MediaType mediaType, CancellationToken ct = default)
    {
        try
        {
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var id = await db.LibraryItems.AsNoTracking()
                .Where(i => i.MalId == malId && i.MediaType == mediaType && i.DeletedAt == null)
                .Select(i => (int?)i.Id)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            return Result<int?>.Success(id);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "FindItemId failed for {MalId} {Type}", malId, mediaType);
            return Result<int?>.Failure(LoadError, ErrorKind.LocalData);
        }
    }

    public async Task<Result<int>> CountAllItemsAsync(CancellationToken ct = default)
    {
        try
        {
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            return Result<int>.Success(await db.LibraryItems.CountAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "CountAllItems failed");
            return Result<int>.Failure(LoadError, ErrorKind.LocalData);
        }
    }

    public async Task<Result<LibraryItem>> GetItemAsync(
        int libraryItemId, CancellationToken ct = default)
    {
        try
        {
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var item = await db.LibraryItems.AsNoTracking()
                .AsSplitQuery()
                .Include(i => i.Snapshot)
                .Include(i => i.Status)
                .Include(i => i.EpisodeProgress)
                .Include(i => i.ChapterProgress)
                .Include(i => i.Notes)
                .Include(i => i.StreamingOverrides)
                .FirstOrDefaultAsync(i => i.Id == libraryItemId, ct).ConfigureAwait(false);

            return item is null
                ? Result<LibraryItem>.Failure($"Item {libraryItemId} not found")
                : Result<LibraryItem>.Success(item);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "GetItem failed for {Id}", libraryItemId);
            return Result<LibraryItem>.Failure(LoadError, ErrorKind.LocalData);
        }
    }

    // ── Episode/chapter progress ──────────────────────────────────────────────

    public async Task<Result<LaterProgressSummary>> CountMarkedAboveAsync(
        int libraryItemId, int afterNumber, CancellationToken ct = default)
    {
        if (afterNumber < 0)
            return Result<LaterProgressSummary>.Failure("Progress number cannot be negative.");

        try
        {
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var mediaType = await GetMediaTypeAsync(db, libraryItemId, ct).ConfigureAwait(false);
            if (mediaType is null)
                return Result<LaterProgressSummary>.Failure($"Item {libraryItemId} not found", ErrorKind.LocalData);

            var summary = await MarkedNumbers(db, libraryItemId, mediaType == MediaType.Manga)
                .Where(number => number > afterNumber)
                .GroupBy(_ => 1)
                .Select(group => new LaterProgressSummary(group.Count(), group.Max()))
                .SingleOrDefaultAsync(ct).ConfigureAwait(false);
            return Result<LaterProgressSummary>.Success(summary ?? new LaterProgressSummary(0, 0));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "CountMarkedAbove failed for item {Id} after #{Number}", libraryItemId, afterNumber);
            return Result<LaterProgressSummary>.Failure(LoadError, ErrorKind.LocalData);
        }
    }

    public Task<Result<TrackingResult>> SetEpisodeWatchedAsync(
        int libraryItemId, int episodeNumber, bool watched, CancellationToken ct = default)
    {
        if (episodeNumber <= 0)
            return Task.FromResult(Result<TrackingResult>.Failure("Episode number must be positive."));

        return MutateProgressAsync(libraryItemId, isManga: false, nameof(SetEpisodeWatchedAsync), async db =>
        {
            var ep = await db.EpisodeProgress.FirstOrDefaultAsync(
                e => e.LibraryItemId == libraryItemId && e.EpisodeNumber == episodeNumber, ct).ConfigureAwait(false);

            if (ep is null)
            {
                if (!watched) return false;

                db.EpisodeProgress.Add(new EpisodeProgress
                {
                    LibraryItemId = libraryItemId,
                    EpisodeNumber = episodeNumber,
                    IsWatched = true,
                    WatchedAt = _time.GetUtcNow().UtcDateTime
                });
                return true;
            }
            else if (ep.IsWatched != watched)
            {
                ep.IsWatched = watched;
                ep.WatchedAt = watched ? _time.GetUtcNow().UtcDateTime : null;
                return watched;
            }

            return false;
        }, ct);
    }

    public Task<Result<TrackingResult>> MarkUpToHereAsync(
        int libraryItemId, int episodeNumber, CancellationToken ct = default)
    {
        if (episodeNumber < 0)
            return Task.FromResult(Result<TrackingResult>.Failure("Episode number cannot be negative."));

        return MutateProgressAsync(libraryItemId, isManga: false, nameof(MarkUpToHereAsync), async db =>
        {
            // "Exactly up to here": everything at or below the target is watched
            // (existing watch dates preserved), everything above it — including
            // detached marks further up — is removed.
            var nowUtc = _time.GetUtcNow().UtcDateTime;
            var all = await db.EpisodeProgress
                .Where(e => e.LibraryItemId == libraryItemId)
                .ToListAsync(ct).ConfigureAwait(false);

            db.EpisodeProgress.RemoveRange(all.Where(e => e.EpisodeNumber > episodeNumber));

            var recordedNewProgress = false;
            var existingSet = new HashSet<int>();
            foreach (var ep in all.Where(e => e.EpisodeNumber <= episodeNumber))
            {
                existingSet.Add(ep.EpisodeNumber);
                if (!ep.IsWatched)
                {
                    ep.IsWatched = true;
                    recordedNewProgress = true;
                }
                ep.WatchedAt ??= nowUtc;
            }

            for (int i = 1; i <= episodeNumber; i++)
            {
                if (!existingSet.Contains(i))
                {
                    db.EpisodeProgress.Add(new EpisodeProgress
                    {
                        LibraryItemId = libraryItemId,
                        EpisodeNumber = i,
                        IsWatched = true,
                        WatchedAt = nowUtc
                    });
                    recordedNewProgress = true;
                }
            }

            return recordedNewProgress;
        }, ct);
    }

    public Task<Result<TrackingResult>> SetChapterReadAsync(
        int libraryItemId, int chapterNumber, bool read, CancellationToken ct = default)
    {
        if (chapterNumber <= 0)
            return Task.FromResult(Result<TrackingResult>.Failure("Chapter number must be positive."));

        return MutateProgressAsync(libraryItemId, isManga: true, nameof(SetChapterReadAsync), async db =>
        {
            var ch = await db.ChapterProgress.FirstOrDefaultAsync(
                c => c.LibraryItemId == libraryItemId && c.ChapterNumber == chapterNumber, ct).ConfigureAwait(false);

            if (ch is null)
            {
                if (!read) return false;

                db.ChapterProgress.Add(new ChapterProgress
                {
                    LibraryItemId = libraryItemId,
                    ChapterNumber = chapterNumber,
                    IsRead = true,
                    ReadAt = _time.GetUtcNow().UtcDateTime
                });
                return true;
            }
            else if (ch.IsRead != read)
            {
                ch.IsRead = read;
                ch.ReadAt = read ? _time.GetUtcNow().UtcDateTime : null;
                return read;
            }

            return false;
        }, ct);
    }

    public Task<Result<TrackingResult>> MarkChaptersUpToAsync(
        int libraryItemId, int chapterNumber, CancellationToken ct = default)
    {
        if (chapterNumber < 0)
            return Task.FromResult(Result<TrackingResult>.Failure("Chapter number cannot be negative."));

        return MutateProgressAsync(libraryItemId, isManga: true, nameof(MarkChaptersUpToAsync), async db =>
        {
            // "Exactly up to here" — see MarkUpToHereAsync; chapter mirror.
            var nowUtc = _time.GetUtcNow().UtcDateTime;
            var all = await db.ChapterProgress
                .Where(c => c.LibraryItemId == libraryItemId)
                .ToListAsync(ct).ConfigureAwait(false);

            db.ChapterProgress.RemoveRange(all.Where(c => c.ChapterNumber > chapterNumber));

            var recordedNewProgress = false;
            var existingSet = new HashSet<int>();
            foreach (var ch in all.Where(c => c.ChapterNumber <= chapterNumber))
            {
                existingSet.Add(ch.ChapterNumber);
                if (!ch.IsRead)
                {
                    ch.IsRead = true;
                    recordedNewProgress = true;
                }
                ch.ReadAt ??= nowUtc;
            }

            for (int i = 1; i <= chapterNumber; i++)
            {
                if (!existingSet.Contains(i))
                {
                    db.ChapterProgress.Add(new ChapterProgress
                    {
                        LibraryItemId = libraryItemId,
                        ChapterNumber = i,
                        IsRead = true,
                        ReadAt = nowUtc
                    });
                    recordedNewProgress = true;
                }
            }

            return recordedNewProgress;
        }, ct);
    }

    // ── Item field updates ────────────────────────────────────────────────────

    public async Task<Result> UpdateStatusAsync(
        int libraryItemId, int statusId, CancellationToken ct = default)
    {
        try
        {
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var item = await db.LibraryItems.FindAsync([libraryItemId], ct).ConfigureAwait(false);
            if (item is null) return Result.Failure($"Item {libraryItemId} not found");

            var dates = TrackingRules.ResolveDatesForStatus(item.StartedAt, item.CompletedAt, statusId, LocalToday());
            if (item.StatusId == statusId && item.StartedAt == dates.StartedAt && item.CompletedAt == dates.CompletedAt)
                return Result.Success();

            item.StatusId = statusId;
            item.StartedAt = dates.StartedAt;
            item.CompletedAt = dates.CompletedAt;
            item.UpdatedAt = _time.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Result.Success();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Operation} failed for item {Id}", nameof(UpdateStatusAsync), libraryItemId);
            return Result.Failure(SaveError, ErrorKind.LocalData);
        }
    }

    public Task<Result> ToggleFavoriteAsync(
        int libraryItemId, CancellationToken ct = default) =>
        MutateItemAsync(libraryItemId, nameof(ToggleFavoriteAsync),
            item => item.IsFavorite = !item.IsFavorite, ct);

    public Task<Result> SetRatingAsync(
        int libraryItemId, decimal? rating, CancellationToken ct = default)
    {
        if (!RatingParser.TryNormalizeStrict(rating, out var normalized))
            return Task.FromResult(Result.Failure("Rating must be between 0.0 and 10.0"));

        return MutateItemAsync(libraryItemId, nameof(SetRatingAsync), item =>
        {
            item.UserRating = normalized;
            // Intentional rating removal clears any legacy Score too so the deleted rating never reappears.
            if (normalized is null)
                item.Score = null;
        }, ct);
    }

    public Task<Result> SoftDeleteAsync(
        int libraryItemId, CancellationToken ct = default) =>
        MutateItemAsync(libraryItemId, nameof(SoftDeleteAsync),
            item => item.DeletedAt = DateTime.UtcNow, ct);

    public Task<Result> RestoreFromTrashAsync(
        int libraryItemId, CancellationToken ct = default) =>
        MutateItemAsync(libraryItemId, nameof(RestoreFromTrashAsync),
            item => item.DeletedAt = null, ct);

    // ── Notes / progress info ─────────────────────────────────────────────────

    public async Task<Result<Note>> SaveNoteAsync(
        int libraryItemId, int? episodeNumber, int? chapterNumber,
        string content, CancellationToken ct = default)
    {
        try
        {
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

            var matching = await db.Notes
                .Where(n =>
                    n.LibraryItemId == libraryItemId &&
                    n.EpisodeNumber == episodeNumber &&
                    n.ChapterNumber == chapterNumber)
                .OrderByDescending(n => n.UpdatedAt)
                .ThenByDescending(n => n.Id)
                .ToListAsync(ct).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(content))
            {
                if (matching.Count > 0)
                {
                    db.Notes.RemoveRange(matching);
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                }

                return Result<Note>.Success(new Note
                {
                    LibraryItemId = libraryItemId,
                    EpisodeNumber = episodeNumber,
                    ChapterNumber = chapterNumber,
                    Content = string.Empty
                });
            }

            Note primary;
            if (matching.Count == 0)
            {
                primary = new Note
                {
                    LibraryItemId = libraryItemId,
                    EpisodeNumber = episodeNumber,
                    ChapterNumber = chapterNumber,
                    Content = content,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                db.Notes.Add(primary);
            }
            else
            {
                primary = matching[0];
                primary.Content = content;
                primary.UpdatedAt = DateTime.UtcNow;

                if (matching.Count > 1)
                    db.Notes.RemoveRange(matching.Skip(1));
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            logger.LogDebug("Note saved for item {Id} ep={Ep} ch={Ch}", libraryItemId, episodeNumber, chapterNumber);
            return Result<Note>.Success(primary);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "SaveNote failed for item {Id}", libraryItemId);
            return Result<Note>.Failure("Failed to save the note.", ErrorKind.LocalData);
        }
    }

    public async Task<Result<ProgressInfo>> GetProgressAsync(
        int libraryItemId, CancellationToken ct = default)
    {
        try
        {
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

            var mediaType = await GetMediaTypeAsync(db, libraryItemId, ct).ConfigureAwait(false);
            if (mediaType is null)
                return Result<ProgressInfo>.Failure($"Item {libraryItemId} not found");

            var isManga = mediaType == MediaType.Manga;
            var total = await GetTotalAsync(db, libraryItemId, isManga, ct).ConfigureAwait(false) ?? 0;
            var done = await MarkedNumbers(db, libraryItemId, isManga).CountAsync(ct).ConfigureAwait(false);
            return Result<ProgressInfo>.Success(new ProgressInfo(done, total));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "GetProgress failed for item {Id}", libraryItemId);
            return Result<ProgressInfo>.Failure(LoadError, ErrorKind.LocalData);
        }
    }

    // ── Trash ─────────────────────────────────────────────────────────────────

    public async Task<Result> EmptyTrashAsync(CancellationToken ct = default)
    {
        try
        {
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var trashed = await db.LibraryItems
                .Where(i => i.DeletedAt != null)
                .ToListAsync(ct).ConfigureAwait(false);
            if (trashed.Count == 0)
                return Result.Success();

            var purgedKeys = trashed.Select(i => (i.MalId, i.MediaType)).Distinct().ToList();
            db.LibraryItems.RemoveRange(trashed);
            var importHold = await db.Settings.FindAsync([SettingKeys.TrashImportProtectedUntil], ct).ConfigureAwait(false);
            if (importHold is not null)
                db.Settings.Remove(importHold);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            await DeleteCoversForPurgedKeysAsync(db, purgedKeys, ct).ConfigureAwait(false);
            return Result.Success();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "EmptyTrash failed");
            return Result.Failure(SaveError, ErrorKind.LocalData);
        }
    }

    public async Task<Result<IReadOnlyList<LibraryItem>>> GetTrashAsync(
        CancellationToken ct = default)
    {
        try
        {
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var items = await db.LibraryItems.AsNoTracking()
                .Include(i => i.Snapshot)
                .Where(i => i.DeletedAt != null)
                .OrderByDescending(i => i.DeletedAt)
                .ToListAsync(ct).ConfigureAwait(false);
            return Result<IReadOnlyList<LibraryItem>>.Success(items);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "GetTrash failed");
            return Result<IReadOnlyList<LibraryItem>>.Failure(LoadError, ErrorKind.LocalData);
        }
    }

    public async Task PurgeExpiredTrashAsync(CancellationToken ct = default)
    {
        // Called on startup — a purge failure must never block the app from launching.
        try
        {
            var nowUtc = _time.GetUtcNow().UtcDateTime;
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

            var holdSetting = await db.Settings.FindAsync([SettingKeys.TrashImportProtectedUntil], ct).ConfigureAwait(false);
            DateTime? activeHoldUtc = null;
            var removeExpiredHold = false;
            if (holdSetting is not null
                && DateTime.TryParse(holdSetting.Value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedHold))
            {
                var holdUtc = DateTime.SpecifyKind(parsedHold, DateTimeKind.Utc);
                if (holdUtc > nowUtc)
                    activeHoldUtc = holdUtc;
                else
                    removeExpiredHold = true;
            }

            var trashed = await db.LibraryItems
                .Where(i => i.DeletedAt != null)
                .ToListAsync(ct).ConfigureAwait(false);
            var expired = trashed
                .Where(i => TrashPolicy.IsExpired(i.DeletedAt!.Value, nowUtc, activeHoldUtc))
                .ToList();

            if (expired.Count > 0 || removeExpiredHold)
            {
                var purgedKeys = expired.Select(i => (i.MalId, i.MediaType)).Distinct().ToList();
                if (expired.Count > 0)
                    db.LibraryItems.RemoveRange(expired);
                if (removeExpiredHold && holdSetting is not null)
                    db.Settings.Remove(holdSetting);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);

                if (purgedKeys.Count > 0)
                {
                    await DeleteCoversForPurgedKeysAsync(db, purgedKeys, ct).ConfigureAwait(false);
                    logger.LogInformation("Purged {Count} expired trash items", expired.Count);
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "PurgeExpiredTrash failed");
        }
    }

    // ── Shared cores ──────────────────────────────────────────────────────────

    private async Task DeleteCoversForPurgedKeysAsync(
        LibraryDbContext db,
        IReadOnlyList<(int MalId, MediaType MediaType)> purgedKeys,
        CancellationToken ct)
    {
        if (purgedKeys.Count == 0)
            return;

        var malIds = purgedKeys.Select(k => k.MalId).Distinct().ToList();
        var stillPresent = (await db.LibraryItems.AsNoTracking()
            .Where(i => malIds.Contains(i.MalId))
            .Select(i => new { i.MalId, i.MediaType })
            .ToListAsync(ct).ConfigureAwait(false))
            .Select(i => (i.MalId, i.MediaType))
            .ToHashSet();

        foreach (var (malId, mediaType) in purgedKeys)
        {
            if (!stillPresent.Contains((malId, mediaType)))
                coverStore.Delete(malId, mediaType);
        }
    }

    /// <summary>Find-mutate-save skeleton shared by all single-item field updates.</summary>
    private async Task<Result> MutateItemAsync(
        int libraryItemId, string operation, Action<LibraryItem> mutate, CancellationToken ct)
    {
        try
        {
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var item = await db.LibraryItems.FindAsync([libraryItemId], ct).ConfigureAwait(false);
            if (item is null) return Result.Failure($"Item {libraryItemId} not found");

            mutate(item);
            item.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Result.Success();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Operation} failed for item {Id}", operation, libraryItemId);
            return Result.Failure(SaveError, ErrorKind.LocalData);
        }
    }

    /// <summary>
    /// Progress-mutation skeleton shared by the episode/chapter Set and MarkUpTo
    /// methods: mutate, apply shared start-date rules, save, and evaluate completion
    /// against the full <c>1..total</c> range.
    /// </summary>
    private async Task<Result<TrackingResult>> MutateProgressAsync(
        int libraryItemId, bool isManga, string operation,
        Func<LibraryDbContext, Task<bool>> mutate, CancellationToken ct)
    {
        try
        {
            await using var db = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var item = await db.LibraryItems.FindAsync([libraryItemId], ct).ConfigureAwait(false);
            if (item is null)
                return Result<TrackingResult>.Failure($"Item {libraryItemId} not found");

            var total = await GetTotalAsync(db, libraryItemId, isManga, ct).ConfigureAwait(false);
            var wasCompleteBefore = await IsCompleteInDbAsync(db, libraryItemId, isManga, total, ct).ConfigureAwait(false);

            var recordedNewProgress = await mutate(db).ConfigureAwait(false);

            // State already matches the target → true no-op: don't bump the item
            // timestamp (library sort order) and don't re-trigger auto-complete.
            if (!db.ChangeTracker.HasChanges())
                return Result<TrackingResult>.Success(new TrackingResult(AutoCompleteNeeded: false));

            item.UpdatedAt = _time.GetUtcNow().UtcDateTime;
            item.StartedAt = TrackingRules.ResolveStartDateForProgress(
                item.StartedAt, item.CompletedAt, recordedNewProgress, LocalToday());

            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            var isCompleteAfter = await IsCompleteInDbAsync(db, libraryItemId, isManga, total, ct).ConfigureAwait(false);
            var autoComplete = TrackingRules.ShouldPromptAutoComplete(
                item.StatusId, item.DeletedAt, wasCompleteBefore, isCompleteAfter);
            return Result<TrackingResult>.Success(new TrackingResult(autoComplete));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Operation} failed for item {Id}", operation, libraryItemId);
            return Result<TrackingResult>.Failure(ProgressError, ErrorKind.LocalData);
        }
    }

    private DateOnly LocalToday() => DateOnly.FromDateTime(_time.GetLocalNow().DateTime);

    private static Task<MediaType?> GetMediaTypeAsync(LibraryDbContext db, int libraryItemId, CancellationToken ct) =>
        db.LibraryItems.AsNoTracking()
            .Where(i => i.Id == libraryItemId)
            .Select(i => (MediaType?)i.MediaType)
            .FirstOrDefaultAsync(ct);

    private static Task<int?> GetTotalAsync(
        LibraryDbContext db, int libraryItemId, bool isManga, CancellationToken ct) =>
        db.Snapshots.AsNoTracking()
            .Where(s => s.LibraryItemId == libraryItemId)
            .Select(s => isManga ? s.TotalChapters : s.TotalEpisodes)
            .FirstOrDefaultAsync(ct);

    // Counts and rollback warnings include marks beyond a revised total. Only completion is bounded.
    private static IQueryable<int> MarkedNumbers(LibraryDbContext db, int libraryItemId, bool isManga) =>
        isManga
            ? db.ChapterProgress.AsNoTracking()
                .Where(c => c.LibraryItemId == libraryItemId && c.IsRead)
                .Select(c => c.ChapterNumber)
            : db.EpisodeProgress.AsNoTracking()
                .Where(e => e.LibraryItemId == libraryItemId && e.IsWatched)
                .Select(e => e.EpisodeNumber);

    private static async Task<bool> IsCompleteInDbAsync(
        LibraryDbContext db, int libraryItemId, bool isManga, int? total, CancellationToken ct)
    {
        if (!TrackingRules.IsTotalKnown(total))
            return false;

        var limit = total!.Value;
        var distinctInRange = await MarkedNumbers(db, libraryItemId, isManga)
            .Where(number => number >= 1 && number <= limit)
            .Distinct()
            .CountAsync(ct).ConfigureAwait(false);

        return TrackingRules.IsProgressComplete(distinctInRange, total);
    }
}
