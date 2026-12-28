using AniMan.Core.Common;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;
using AniMan.Infrastructure.Data;
using AniMan.Infrastructure.Services;
using AniMan.Tests.Integration;
using AniMan.Tests.TestDoubles;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AniMan.Tests.Services;

public class ProgressMarkWorkflowTests : IDisposable
{
    private readonly SqliteContextFactory<LibraryDbContext> _factory = new(opts => new LibraryDbContext(opts));

    private TrackingService CreateTracking() =>
        new(_factory, NullLogger<TrackingService>.Instance, UnusedCoverStore.Create());

    private int SeedSeries(MediaType type, int? total)
    {
        using var db = _factory.CreateDbContext();
        var now = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        var item = new LibraryItem
        {
            MalId = Random.Shared.Next(1000, 999999),
            MediaType = type,
            StatusId = type == MediaType.Manga ? 2 : 1,
            AddedAt = now,
            UpdatedAt = now,
            Snapshot = new MediaSnapshot
            {
                Title = $"Test {type}",
                TotalEpisodes = type == MediaType.Anime ? total : null,
                TotalChapters = type == MediaType.Manga ? total : null,
                Genres = "[]",
                SnapshotAt = now
            }
        };
        db.LibraryItems.Add(item);
        db.SaveChanges();
        return item.Id;
    }

    [Fact]
    public async Task DecreasedAnimeTotal_12To10_MarkUpTo5_PromptsForHiddenEpisode12_AndCancelPreservesAllRecords()
    {
        var itemId = SeedSeries(MediaType.Anime, total: 12);
        var ep12Date = new DateTime(2026, 10, 15, 20, 0, 0, DateTimeKind.Utc);
        using (var db = _factory.CreateDbContext())
        {
            db.EpisodeProgress.Add(new EpisodeProgress
            {
                LibraryItemId = itemId, EpisodeNumber = 12, IsWatched = true, WatchedAt = ep12Date
            });
            db.Notes.Add(new Note
            {
                LibraryItemId = itemId, EpisodeNumber = 12, Content = "Finale note",
                CreatedAt = ep12Date, UpdatedAt = ep12Date
            });
            // Total drops from 12 to 10 (e.g. metadata correction), hiding row 12 from the 1..10 list.
            db.Snapshots.Single(s => s.LibraryItemId == itemId).TotalEpisodes = 10;
            db.SaveChanges();
        }

        var tracking = CreateTracking();
        using var gate = new SemaphoreSlim(1, 1);
        var prompts = new List<ClearLaterProgressRequest>();
        var syncedTarget = 0;

        // Cancel: hidden episode 12 must NOT be deleted without confirmation.
        var cancelled = await ProgressMarkWorkflow.MarkUpToAsync(
            itemId, target: 5, isManga: false, tracking, gate,
            req =>
            {
                prompts.Add(req);
                return Task.FromResult(false);
            },
            listedTotal: 10,
            onSavedUnderGate: t => syncedTarget = t);

        cancelled.Outcome.Should().Be(MarkUpToOutcome.Cancelled);
        syncedTarget.Should().Be(0);
        prompts.Should().ContainSingle().Which.Should().Be(
            new ClearLaterProgressRequest(Number: 5, LaterMarks: 1, IsManga: false, HiddenAboveTotal: 10, HighestMarked: 12));

        using (var verify = _factory.CreateDbContext())
        {
            var ep12 = verify.EpisodeProgress.AsNoTracking().Single(e => e.LibraryItemId == itemId);
            ep12.EpisodeNumber.Should().Be(12);
            ep12.IsWatched.Should().BeTrue();
            ep12.WatchedAt.Should().Be(ep12Date);
            verify.Notes.AsNoTracking().Single(n => n.LibraryItemId == itemId && n.EpisodeNumber == 12)
                .Content.Should().Be("Finale note");
        }

        // Single-row marking on visible episode 5 must also leave hidden episode 12 untouched.
        (await tracking.SetEpisodeWatchedAsync(itemId, 5, watched: true)).IsSuccess.Should().BeTrue();
        (await tracking.SetEpisodeWatchedAsync(itemId, 5, watched: false)).IsSuccess.Should().BeTrue();
        using (var verify = _factory.CreateDbContext())
        {
            var ep12 = verify.EpisodeProgress.AsNoTracking().Single(e => e.LibraryItemId == itemId && e.EpisodeNumber == 12);
            ep12.IsWatched.Should().BeTrue();
            ep12.WatchedAt.Should().Be(ep12Date);
        }

        // Confirm: clears hidden episode 12, marks 1..5 watched, keeps episode 12's note.
        var confirmed = await ProgressMarkWorkflow.MarkUpToAsync(
            itemId, target: 5, isManga: false, tracking, gate,
            _ => Task.FromResult(true),
            listedTotal: 10,
            onSavedUnderGate: t => syncedTarget = t);

        confirmed.Outcome.Should().Be(MarkUpToOutcome.Saved);
        syncedTarget.Should().Be(5);
        using (var verify = _factory.CreateDbContext())
        {
            var eps = verify.EpisodeProgress.AsNoTracking().Where(e => e.LibraryItemId == itemId).ToList();
            eps.Select(e => e.EpisodeNumber).Should().BeEquivalentTo([1, 2, 3, 4, 5]);
            eps.Should().OnlyContain(e => e.IsWatched);
            verify.Notes.AsNoTracking().Single(n => n.LibraryItemId == itemId && n.EpisodeNumber == 12)
                .Content.Should().Be("Finale note");
        }
    }

    [Fact]
    public async Task DecreasedMangaTotal_CountsBothVisibleAndHiddenChapters_AndSingleTogglePreservesHidden()
    {
        var itemId = SeedSeries(MediaType.Manga, total: 20);
        var readDate = new DateTime(2026, 10, 20, 18, 0, 0, DateTimeKind.Utc);
        using (var db = _factory.CreateDbContext())
        {
            db.ChapterProgress.AddRange(
                new ChapterProgress { LibraryItemId = itemId, ChapterNumber = 7, IsRead = true, ReadAt = readDate },
                new ChapterProgress { LibraryItemId = itemId, ChapterNumber = 18, IsRead = true, ReadAt = readDate },
                new ChapterProgress { LibraryItemId = itemId, ChapterNumber = 20, IsRead = true, ReadAt = readDate });
            db.Snapshots.Single(s => s.LibraryItemId == itemId).TotalChapters = 10;
            db.SaveChanges();
        }

        var tracking = CreateTracking();
        using var gate = new SemaphoreSlim(1, 1);
        ClearLaterProgressRequest? seenRequest = null;

        var cancelled = await ProgressMarkWorkflow.MarkUpToAsync(
            itemId, target: 5, isManga: true, tracking, gate,
            req =>
            {
                seenRequest = req;
                return Task.FromResult(false);
            },
            listedTotal: 10);

        cancelled.Outcome.Should().Be(MarkUpToOutcome.Cancelled);
        seenRequest.Should().Be(new ClearLaterProgressRequest(
            Number: 5, LaterMarks: 3, IsManga: true, HiddenAboveTotal: 10, HighestMarked: 20));

        // Single-chapter toggle preserves all three later chapters.
        (await tracking.SetChapterReadAsync(itemId, 5, read: true)).IsSuccess.Should().BeTrue();
        using var verify = _factory.CreateDbContext();
        verify.ChapterProgress.AsNoTracking()
            .Where(c => c.LibraryItemId == itemId && c.IsRead)
            .Select(c => c.ChapterNumber)
            .Should().BeEquivalentTo([5, 7, 18, 20]);
    }

    [Theory]
    [InlineData(MediaType.Anime)]
    [InlineData(MediaType.Manga)]
    public async Task UnknownTotalSeries_CountsRealDatabaseMarksAboveTarget_AndPreservesOnCancel(MediaType type)
    {
        var itemId = SeedSeries(type, total: null);
        var tracking = CreateTracking();
        if (type == MediaType.Manga)
        {
            await tracking.SetChapterReadAsync(itemId, 12, read: true);
            await tracking.SetChapterReadAsync(itemId, 15, read: true);
        }
        else
        {
            await tracking.SetEpisodeWatchedAsync(itemId, 12, watched: true);
            await tracking.SetEpisodeWatchedAsync(itemId, 15, watched: true);
        }

        using var gate = new SemaphoreSlim(1, 1);
        ClearLaterProgressRequest? seenRequest = null;

        var cancelled = await ProgressMarkWorkflow.MarkUpToAsync(
            itemId, target: 5, isManga: type == MediaType.Manga, tracking, gate,
            req =>
            {
                seenRequest = req;
                return Task.FromResult(false);
            },
            listedTotal: 8);

        cancelled.Outcome.Should().Be(MarkUpToOutcome.Cancelled);
        seenRequest.Should().Be(new ClearLaterProgressRequest(
            Number: 5, LaterMarks: 2, IsManga: type == MediaType.Manga, HiddenAboveTotal: 8, HighestMarked: 15));

        var countAfter = await tracking.CountMarkedAboveAsync(itemId, 5);
        countAfter.IsSuccess.Should().BeTrue();
        countAfter.Value.Should().Be(new LaterProgressSummary(Count: 2, HighestNumber: 15));
    }

    [Fact]
    public async Task UncheckedRowsAboveTarget_DoNotTriggerFalseConfirmation()
    {
        var itemId = SeedSeries(MediaType.Anime, total: 10);
        var tracking = CreateTracking();
        await tracking.SetEpisodeWatchedAsync(itemId, 12, watched: true);
        await tracking.SetEpisodeWatchedAsync(itemId, 12, watched: false); // leaves IsWatched=false row in DB

        using var gate = new SemaphoreSlim(1, 1);
        var prompted = false;

        var saved = await ProgressMarkWorkflow.MarkUpToAsync(
            itemId, target: 5, isManga: false, tracking, gate,
            _ =>
            {
                prompted = true;
                return Task.FromResult(false);
            },
            listedTotal: 10);

        saved.Outcome.Should().Be(MarkUpToOutcome.Saved);
        prompted.Should().BeFalse("unchecked rows have no watched marks to lose");
    }

    [Fact]
    public async Task CountFailure_NeverAssumesZero_StopsWithoutClearingProgress()
    {
        var mockTracking = new Mock<ITrackingService>(MockBehavior.Strict);
        mockTracking
            .Setup(t => t.CountMarkedAboveAsync(1, 5, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<LaterProgressSummary>.Failure("db error", ErrorKind.LocalData));

        using var gate = new SemaphoreSlim(1, 1);
        var prompted = false;

        var result = await ProgressMarkWorkflow.MarkUpToAsync(
            1, target: 5, isManga: false, mockTracking.Object, gate,
            _ =>
            {
                prompted = true;
                return Task.FromResult(true);
            },
            listedTotal: 10);

        result.Outcome.Should().Be(MarkUpToOutcome.Failed);
        result.ErrorKind.Should().Be(ErrorKind.LocalData);
        prompted.Should().BeFalse();
        mockTracking.Verify(t => t.MarkUpToHereAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task NullConfirmationHandler_WithLaterMarks_FailsSafeAndCancels()
    {
        var itemId = SeedSeries(MediaType.Anime, total: 10);
        var tracking = CreateTracking();
        await tracking.SetEpisodeWatchedAsync(itemId, 12, watched: true);

        using var gate = new SemaphoreSlim(1, 1);
        var result = await ProgressMarkWorkflow.MarkUpToAsync(
            itemId, target: 5, isManga: false, tracking, gate, confirmClearLater: null, listedTotal: 10);

        result.Outcome.Should().Be(MarkUpToOutcome.Cancelled);
        (await tracking.CountMarkedAboveAsync(itemId, 5)).Value!.Count.Should().Be(1);
    }

    [Fact]
    public async Task NewMarkArrivingDuringConfirmation_TriggersReconfirmationInsteadOfSilentDeletion()
    {
        var itemId = SeedSeries(MediaType.Anime, total: 10);
        var tracking = CreateTracking();
        await tracking.SetEpisodeWatchedAsync(itemId, 12, watched: true);

        using var gate = new SemaphoreSlim(1, 1);
        var seenCounts = new List<int>();

        var result = await ProgressMarkWorkflow.MarkUpToAsync(
            itemId, target: 5, isManga: false, tracking, gate,
            async req =>
            {
                seenCounts.Add(req.LaterMarks);
                if (seenCounts.Count == 1)
                {
                    // Simulate another single-row mark landing before confirmation returns.
                    await tracking.SetEpisodeWatchedAsync(itemId, 11, watched: true);
                    return true;
                }
                // User declines once they see the extra mark.
                return false;
            },
            listedTotal: 10);

        result.Outcome.Should().Be(MarkUpToOutcome.Cancelled);
        seenCounts.Should().Equal(1, 2);
        using var verify = _factory.CreateDbContext();
        verify.EpisodeProgress.AsNoTracking()
            .Where(e => e.LibraryItemId == itemId && e.IsWatched)
            .Select(e => e.EpisodeNumber)
            .Should().BeEquivalentTo([11, 12]);
    }

    public void Dispose() => _factory.Dispose();
}
