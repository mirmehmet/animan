using AniMan.Core.Domain.Models;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Domain;
using AniMan.Infrastructure.Data;
using AniMan.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using AniMan.Tests.Integration;

namespace AniMan.Tests.Services;

public class TrackingServiceTests : IDisposable
{
    private readonly SqliteContextFactory<LibraryDbContext> _factory;
    private readonly LibraryDbContext _db;

    public TrackingServiceTests()
    {
        _factory = new SqliteContextFactory<LibraryDbContext>(opts => new LibraryDbContext(opts));
        _db = _factory.CreateDbContext();

        SeedData();
    }

    private void SeedData()
    {
        // TrackingStatuses are already seeded by LibraryDbContext.HasData via EnsureCreated
        _db.LibraryItems.Add(new LibraryItem
        {
            Id = 1, MalId = 100,
            MediaType = AniMan.Core.Domain.Enums.MediaType.Anime,
            StatusId = 1, AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        _db.Snapshots.Add(new MediaSnapshot
        {
            LibraryItemId = 1, Title = "Test Anime",
            TotalEpisodes = 12, Genres = "[]",
            SnapshotAt = DateTime.UtcNow
        });

        _db.LibraryItems.Add(new LibraryItem
        {
            Id = 2, MalId = 200,
            MediaType = AniMan.Core.Domain.Enums.MediaType.Manga,
            StatusId = 2, AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        _db.Snapshots.Add(new MediaSnapshot
        {
            LibraryItemId = 2, Title = "Test Manga",
            TotalChapters = 10, Genres = "[]",
            SnapshotAt = DateTime.UtcNow
        });
        _db.SaveChanges();
    }

    private TrackingService Create(TimeProvider? time = null) => time is null
        ? new(_factory, NullLogger<TrackingService>.Instance, TestDoubles.UnusedCoverStore.Create())
        : new(_factory, NullLogger<TrackingService>.Instance, TestDoubles.UnusedCoverStore.Create(), time);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task LaterMarks_IncludeOutOfRangeNumbersButIgnoreClearedRows(int itemId)
    {
        var service = Create();
        foreach (var number in new[] { 3, 7, 15, 19 })
        {
            if (itemId == 1)
                await service.SetEpisodeWatchedAsync(itemId, number, true);
            else
                await service.SetChapterReadAsync(itemId, number, true);
        }
        if (itemId == 1)
            await service.SetEpisodeWatchedAsync(itemId, 19, false);
        else
            await service.SetChapterReadAsync(itemId, 19, false);

        var later = await service.CountMarkedAboveAsync(itemId, 3);
        later.Value!.Count.Should().Be(2);
        later.Value.HighestNumber.Should().Be(15);
        var none = await service.CountMarkedAboveAsync(itemId, 15);
        none.Value!.Count.Should().Be(0);
        none.Value.HighestNumber.Should().Be(0);
    }

    [Fact]
    public async Task SetEpisodeWatched_Unwatched_CreatesWatchedRow()
    {
        var svc = Create();
        var result = await svc.SetEpisodeWatchedAsync(1, 1, watched: true);

        result.IsSuccess.Should().BeTrue();
        var ep = _db.EpisodeProgress.Single(e => e.LibraryItemId == 1 && e.EpisodeNumber == 1);
        ep.IsWatched.Should().BeTrue();
    }

    [Fact]
    public async Task SetEpisodeWatched_FalseWhenMissing_DoesNotCreateRow()
    {
        var svc = Create();
        var result = await svc.SetEpisodeWatchedAsync(1, 9, watched: false);

        result.IsSuccess.Should().BeTrue();
        _db.EpisodeProgress.AsNoTracking().Where(e => e.LibraryItemId == 1 && e.EpisodeNumber == 9).Should().BeEmpty();
    }

    [Fact]
    public async Task SetEpisodeWatched_False_ClearsWatchedAt()
    {
        _db.EpisodeProgress.Add(new EpisodeProgress
        {
            LibraryItemId = 1, EpisodeNumber = 2,
            IsWatched = true, WatchedAt = DateTime.UtcNow
        });
        await _db.SaveChangesAsync();

        var svc = Create();
        var result = await svc.SetEpisodeWatchedAsync(1, 2, watched: false);

        result.IsSuccess.Should().BeTrue();
        var ep = _db.EpisodeProgress.AsNoTracking().Single(e => e.LibraryItemId == 1 && e.EpisodeNumber == 2);
        ep.IsWatched.Should().BeFalse();
        ep.WatchedAt.Should().BeNull();
    }

    [Fact]
    public async Task MarkUpToHere_Episode7Of12_Creates7Rows()
    {
        var svc = Create();
        var result = await svc.MarkUpToHereAsync(1, 7);

        result.IsSuccess.Should().BeTrue();
        var watched = _db.EpisodeProgress.Count(e => e.LibraryItemId == 1 && e.IsWatched);
        watched.Should().Be(7);
        result.Value!.AutoCompleteNeeded.Should().BeFalse();
    }

    [Fact]
    public async Task MarkUpToHere_AllEpisodes_AutoCompleteNeeded()
    {
        var svc = Create();
        var result = await svc.MarkUpToHereAsync(1, 12);

        result.IsSuccess.Should().BeTrue();
        result.Value!.AutoCompleteNeeded.Should().BeTrue();
    }

    [Fact]
    public async Task MarkUpToHere_LowerThanCurrent_RemovesRowsAbove()
    {
        var svc = Create();
        await svc.MarkUpToHereAsync(1, 8);

        var result = await svc.MarkUpToHereAsync(1, 3);

        result.IsSuccess.Should().BeTrue();
        var rows = _db.EpisodeProgress.AsNoTracking().Where(e => e.LibraryItemId == 1).ToList();
        rows.Should().HaveCount(3, "rows above the target must be deleted, not just unmarked");
        rows.Should().OnlyContain(e => e.EpisodeNumber <= 3 && e.IsWatched);
    }

    [Fact]
    public async Task MarkUpToHere_ClearsDetachedMarksAbove()
    {
        var svc = Create();
        await svc.SetEpisodeWatchedAsync(1, 11, watched: true); // lone mark far above

        await svc.MarkUpToHereAsync(1, 3);

        _db.EpisodeProgress.AsNoTracking()
            .Where(e => e.LibraryItemId == 1)
            .Should().OnlyContain(e => e.EpisodeNumber <= 3, "detached marks above the target are cleared too");
    }

    [Fact]
    public async Task MarkUpToHere_PreservesExistingWatchedAt()
    {
        var oldDate = DateTime.UtcNow.AddDays(-30);
        _db.EpisodeProgress.Add(new EpisodeProgress
        {
            LibraryItemId = 1, EpisodeNumber = 2,
            IsWatched = true, WatchedAt = oldDate
        });
        await _db.SaveChangesAsync();

        var svc = Create();
        await svc.MarkUpToHereAsync(1, 5);

        var ep2 = _db.EpisodeProgress.AsNoTracking()
            .Single(e => e.LibraryItemId == 1 && e.EpisodeNumber == 2);
        ep2.WatchedAt.Should().BeCloseTo(oldDate, TimeSpan.FromSeconds(1),
            "already-watched episodes keep their original watch date");
    }

    [Fact]
    public async Task MarkUpToHere_SameTarget_IsNoOp()
    {
        var svc = Create();
        await svc.MarkUpToHereAsync(1, 5);
        var updatedAtBefore = _db.LibraryItems.AsNoTracking().Single(i => i.Id == 1).UpdatedAt;

        var result = await svc.MarkUpToHereAsync(1, 5);

        result.IsSuccess.Should().BeTrue();
        result.Value!.AutoCompleteNeeded.Should().BeFalse();
        _db.EpisodeProgress.AsNoTracking().Count(e => e.LibraryItemId == 1).Should().Be(5);
        _db.LibraryItems.AsNoTracking().Single(i => i.Id == 1).UpdatedAt
            .Should().Be(updatedAtBefore, "an exact repeat must not even bump the item timestamp");
    }

    [Fact]
    public async Task MarkUpToHere_Rollback_KeepsNotesOfClearedEpisodes()
    {
        var svc = Create();
        await svc.MarkUpToHereAsync(1, 8);
        await svc.SaveNoteAsync(1, episodeNumber: 5, chapterNumber: null, "keep me");

        await svc.MarkUpToHereAsync(1, 3); // clears episodes 4-8

        _db.Notes.AsNoTracking()
            .Single(n => n.LibraryItemId == 1 && n.EpisodeNumber == 5)
            .Content.Should().Be("keep me", "notes are user data and survive progress rollback");
    }

    [Fact]
    public async Task MarkChaptersUpTo_LowerThanCurrent_RemovesRowsAbove()
    {
        var svc = Create();
        await svc.MarkChaptersUpToAsync(2, 7);

        var result = await svc.MarkChaptersUpToAsync(2, 4);

        result.IsSuccess.Should().BeTrue();
        var rows = _db.ChapterProgress.AsNoTracking().Where(c => c.LibraryItemId == 2).ToList();
        rows.Should().HaveCount(4);
        rows.Should().OnlyContain(c => c.ChapterNumber <= 4 && c.IsRead);
    }

    [Fact]
    public async Task SaveNote_Create_Update_ThenClearRemovesRow()
    {
        var svc = Create();

        await svc.SaveNoteAsync(1, null, null, "First note");
        var created = _db.Notes.AsNoTracking().Single(n => n.LibraryItemId == 1);
        created.Content.Should().Be("First note");

        await svc.SaveNoteAsync(1, null, null, "Updated note");
        var updated = _db.Notes.AsNoTracking().Single(n => n.LibraryItemId == 1);
        updated.Content.Should().Be("Updated note");
        _db.Notes.AsNoTracking().Count(n => n.LibraryItemId == 1).Should().Be(1);

        await svc.SaveNoteAsync(1, null, null, "   ");
        _db.Notes.AsNoTracking().Where(n => n.LibraryItemId == 1).Should().BeEmpty();
    }

    [Fact]
    public async Task SetEpisodeWatched_True_ThenFalse_SetsExactState()
    {
        var svc = Create();

        await svc.SetEpisodeWatchedAsync(1, 3, true);
        var ep = _db.EpisodeProgress.AsNoTracking().Single(e => e.LibraryItemId == 1 && e.EpisodeNumber == 3);
        ep.IsWatched.Should().BeTrue();
        ep.WatchedAt.Should().NotBeNull();

        await svc.SetEpisodeWatchedAsync(1, 3, false);
        ep = _db.EpisodeProgress.AsNoTracking().Single(e => e.LibraryItemId == 1 && e.EpisodeNumber == 3);
        ep.IsWatched.Should().BeFalse();
        ep.WatchedAt.Should().BeNull();
    }

    [Fact]
    public async Task SetEpisodeWatched_SameValueTwice_NoDuplicateRow()
    {
        var svc = Create();

        await svc.SetEpisodeWatchedAsync(1, 4, true);
        await svc.SetEpisodeWatchedAsync(1, 4, true);

        _db.EpisodeProgress.AsNoTracking()
            .Count(e => e.LibraryItemId == 1 && e.EpisodeNumber == 4)
            .Should().Be(1);
    }

    [Fact]
    public async Task SetChapterRead_True_ThenFalse_SetsExactState()
    {
        var svc = Create();

        await svc.SetChapterReadAsync(2, 5, true);
        var ch = _db.ChapterProgress.AsNoTracking().Single(c => c.LibraryItemId == 2 && c.ChapterNumber == 5);
        ch.IsRead.Should().BeTrue();
        ch.ReadAt.Should().NotBeNull();

        await svc.SetChapterReadAsync(2, 5, false);
        ch = _db.ChapterProgress.AsNoTracking().Single(c => c.LibraryItemId == 2 && c.ChapterNumber == 5);
        ch.IsRead.Should().BeFalse();
        ch.ReadAt.Should().BeNull();
    }

    [Fact]
    public async Task GetProgress_Anime_CountsEpisodes()
    {
        var svc = Create();
        await svc.MarkUpToHereAsync(1, 5);

        var result = await svc.GetProgressAsync(1);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Watched.Should().Be(5);
        result.Value.Total.Should().Be(12);
    }

    [Fact]
    public async Task GetProgress_Manga_CountsChapters()
    {
        var svc = Create();
        await svc.MarkChaptersUpToAsync(2, 3);

        var result = await svc.GetProgressAsync(2);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Watched.Should().Be(3);
        result.Value.Total.Should().Be(10);
    }

    [Theory]
    [InlineData(MediaType.Anime, TrackingStatusIds.Watching)]
    [InlineData(MediaType.Manga, TrackingStatusIds.Reading)]
    public async Task Dashboard_CountsAllActiveTitlesButReturnsOnlyTenLatest(MediaType type, int status)
    {
        var now = DateTime.UtcNow;
        for (int i = 1; i <= 13; i++)
        {
            _db.LibraryItems.Add(new LibraryItem
            {
                MalId = 500 + i, MediaType = type, StatusId = i == 12 ? TrackingStatusIds.Completed : status,
                UpdatedAt = now.AddMinutes(i), AddedAt = now, DeletedAt = i == 13 ? now : null,
                Snapshot = new() { Title = $"Title {i}", CoverLocalPath = $"{i}.jpg", SnapshotAt = now }
            });
        }
        await _db.SaveChangesAsync();

        var result = await Create().GetDashboardAsync(type);
        result.IsSuccess.Should().BeTrue();
        var section = result.Value!;
        section.Total.Should().Be(13);
        section.Completed.Should().Be(1);
        section.InProgress.Should().Be(12);
        section.Recent.Select(c => c.Title).Should().Equal(Enumerable.Range(2, 10).Reverse().Select(n => $"Title {n}"));
        section.Recent[0].CoverLocalPath.Should().Be("11.jpg");
    }

    [Theory]
    [InlineData(MediaType.Anime, 1, 12)]
    [InlineData(MediaType.Manga, 2, 10)]
    public async Task Stats_KeepDatesAndUndatedTotalsButExcludeUncheckedMarks(MediaType type, int id, int total)
    {
        var at = new DateTime(2026, 1, 1, 23, 30, 0, DateTimeKind.Utc);
        var item = _db.LibraryItems.Single(i => i.Id == id);
        item.Score = 8;
        item.RewatchCount = 2;
        item.Snapshot!.DurationMinutes = 24;
        item.Snapshot.AiringStart = "2015-01-01";
        item.Snapshot.Genres = """["Drama"]""";
        for (int i = 1; i <= 3; i++)
        {
            _db.EpisodeProgress.Add(new() { LibraryItemId = 1, EpisodeNumber = i, IsWatched = i < 3, WatchedAt = i == 2 ? null : at });
            _db.ChapterProgress.Add(new() { LibraryItemId = 2, ChapterNumber = i, IsRead = i < 3, ReadAt = i == 2 ? null : at });
        }
        await _db.SaveChangesAsync();

        var result = await Create().GetStatsAsync(type);
        result.IsSuccess.Should().BeTrue();
        var row = result.Value!.Should().ContainSingle().Which;
        row.StatusName.Should().NotBeNullOrEmpty();
        row.Entry.UnitsDone.Should().Be(2);
        row.Entry.UnitDates.Should().Equal(DateOnly.FromDateTime(at.ToLocalTime()));
        row.Entry.TotalUnits.Should().Be(total);
        row.Entry.MinutesPerUnit.Should().Be(type == MediaType.Anime ? 24 : null);
        row.Entry.RewatchCount.Should().Be(type == MediaType.Anime ? 2 : 0);
        row.Entry.Year.Should().Be(2015);
        row.Entry.Rating.Should().Be(8);
        row.Entry.Genres.Should().Equal("Drama");
    }

    [Fact]
    public async Task GetLibrary_FiltersByMediaType()
    {
        var svc = Create();

        var anime = await svc.GetLibraryAsync(AniMan.Core.Domain.Enums.MediaType.Anime);
        anime.IsSuccess.Should().BeTrue();
        anime.Value!.Should().ContainSingle(i => i.MalId == 100);

        var manga = await svc.GetLibraryAsync(AniMan.Core.Domain.Enums.MediaType.Manga);
        manga.IsSuccess.Should().BeTrue();
        manga.Value!.Should().ContainSingle(i => i.MalId == 200);
    }

    [Fact]
    public async Task SetRating_PreservesLegacyScoreUntilExplicitlyCleared_AndNeverResurfacesDeletedRating()
    {
        using (var seed = _factory.CreateDbContext())
        {
            var item = seed.LibraryItems.Single(i => i.Id == 1);
            item.Score = 9;
            item.UserRating = null;
            seed.SaveChanges();
        }

        var svc = Create();

        // Untouched legacy item resolves to 9 across Detail, Library and Stats.
        var initial = (await svc.GetItemAsync(1)).Value!;
        AniMan.Core.Common.RatingParser.EffectiveRating(initial.UserRating, initial.Score).Should().Be(9m);

        // Setting UserRating rounds with shared rules and takes priority over legacy Score.
        (await svc.SetRatingAsync(1, 8.25m)).IsSuccess.Should().BeTrue();
        var updated = (await svc.GetItemAsync(1)).Value!;
        updated.UserRating.Should().Be(8.3m);
        AniMan.Core.Common.RatingParser.EffectiveRating(updated.UserRating, updated.Score).Should().Be(8.3m);

        // Explicitly clearing rating (null) clears BOTH UserRating and legacy Score so 9 never comes back.
        (await svc.SetRatingAsync(1, null)).IsSuccess.Should().BeTrue();
        var cleared = (await svc.GetItemAsync(1)).Value!;
        cleared.UserRating.Should().BeNull();
        cleared.Score.Should().BeNull();
        AniMan.Core.Common.RatingParser.EffectiveRating(cleared.UserRating, cleared.Score).Should().BeNull();
    }

    [Fact]
    public async Task SetRating_RejectsOutOfRangeValues_AndAcceptsExplicitZero()
    {
        var svc = Create();

        (await svc.SetRatingAsync(1, -0.1m)).IsSuccess.Should().BeFalse();
        (await svc.SetRatingAsync(1, 10.1m)).IsSuccess.Should().BeFalse();

        (await svc.SetRatingAsync(1, 0m)).IsSuccess.Should().BeTrue();
        var item = (await svc.GetItemAsync(1)).Value!;
        item.UserRating.Should().Be(0.0m);
        AniMan.Core.Common.RatingParser.EffectiveRating(item.UserRating, item.Score).Should().Be(0.0m);
    }

    [Fact]
    public async Task AutoComplete_MissingEpisodesWithExtraMarksAboveTotal_NeverFalsePositives_SingleAndBulkAgree()
    {
        var svc = Create();

        // 12-episode anime: mark 1..10, plus detached 13 and 14 (12 watched rows == total 12, missing 11 and 12).
        await svc.MarkUpToHereAsync(1, 10);
        (await svc.SetEpisodeWatchedAsync(1, 13, true)).Value!.AutoCompleteNeeded.Should().BeFalse();
        var twelfthRow = await svc.SetEpisodeWatchedAsync(1, 14, true);

        twelfthRow.IsSuccess.Should().BeTrue();
        twelfthRow.Value!.AutoCompleteNeeded.Should().BeFalse("episodes 11 and 12 are still missing");

        // Marking 11 still leaves 12 missing.
        (await svc.SetEpisodeWatchedAsync(1, 11, true)).Value!.AutoCompleteNeeded.Should().BeFalse();

        // Marking 12 completes 1..12 for the first time -> prompts once.
        (await svc.SetEpisodeWatchedAsync(1, 12, true)).Value!.AutoCompleteNeeded.Should().BeTrue();

        // Unmarking extra episode 14 or rolling back to 12 must NOT re-prompt: 1..12 were already complete.
        (await svc.SetEpisodeWatchedAsync(1, 14, false)).Value!.AutoCompleteNeeded.Should().BeFalse();
        (await svc.MarkUpToHereAsync(1, 12)).Value!.AutoCompleteNeeded.Should().BeFalse();
    }

    [Fact]
    public async Task AutoComplete_AlreadyCompletedOrUnknownTotal_NeverPrompts_ForSingleOrBulk()
    {
        var svc = Create();

        // Item 1 marked Completed upfront: finishing episodes via single or bulk never re-prompts.
        await svc.UpdateStatusAsync(1, AniMan.Core.Domain.TrackingStatusIds.Completed);
        (await svc.MarkUpToHereAsync(1, 11)).Value!.AutoCompleteNeeded.Should().BeFalse();
        (await svc.SetEpisodeWatchedAsync(1, 12, true)).Value!.AutoCompleteNeeded.Should().BeFalse();

        // Item 2 with TotalChapters = 0 (uncertain/unknown total): neither bulk nor single ever prompts.
        using (var db = _factory.CreateDbContext())
        {
            db.Snapshots.Single(s => s.LibraryItemId == 2).TotalChapters = 0;
            db.SaveChanges();
        }
        (await svc.MarkChaptersUpToAsync(2, 9)).Value!.AutoCompleteNeeded.Should().BeFalse();
        (await svc.SetChapterReadAsync(2, 10, true)).Value!.AutoCompleteNeeded.Should().BeFalse();
    }

    [Fact]
    public async Task TrackingDates_PreserveExistingDates_AvoidInversion_AndSkipNoOpStatusSaves()
    {
        var clock = new TestDoubles.FakeTimeProvider();
        var day1 = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var svc = Create(clock);

        // First progress sets StartedAt once.
        await svc.SetEpisodeWatchedAsync(1, 1, true);
        (await svc.GetItemAsync(1)).Value!.StartedAt.Should().Be(day1);

        // Moving through statuses days later preserves original StartedAt and sets CompletedAt once.
        clock.Advance(TimeSpan.FromDays(10));
        var day11 = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        await svc.UpdateStatusAsync(1, AniMan.Core.Domain.TrackingStatusIds.Completed);
        var completed = (await svc.GetItemAsync(1)).Value!;
        completed.StartedAt.Should().Be(day1);
        completed.CompletedAt.Should().Be(day11);

        var updatedBeforeNoOp = completed.UpdatedAt;
        clock.Advance(TimeSpan.FromDays(5));
        await svc.UpdateStatusAsync(1, AniMan.Core.Domain.TrackingStatusIds.Completed);
        (await svc.GetItemAsync(1)).Value!.UpdatedAt.Should().Be(updatedBeforeNoOp,
            "repeating the same status with no date change must be a no-op");

        // Switching to OnHold and back to Watching never erases or overwrites StartedAt/CompletedAt.
        await svc.UpdateStatusAsync(1, AniMan.Core.Domain.TrackingStatusIds.OnHold);
        await svc.UpdateStatusAsync(1, AniMan.Core.Domain.TrackingStatusIds.Watching);
        var afterSwitches = (await svc.GetItemAsync(1)).Value!;
        afterSwitches.StartedAt.Should().Be(day1);
        afterSwitches.CompletedAt.Should().Be(day11);

        // Rolling back progress on a legacy item with null StartedAt must NOT invent StartedAt,
        // and new progress on an older completed item must NOT invent StartedAt > CompletedAt.
        using (var db = _factory.CreateDbContext())
        {
            var manga = db.LibraryItems.Single(i => i.Id == 2);
            manga.StartedAt = null;
            manga.CompletedAt = null;
            db.ChapterProgress.AddRange(
                new ChapterProgress { LibraryItemId = 2, ChapterNumber = 1, IsRead = true, ReadAt = DateTime.UtcNow },
                new ChapterProgress { LibraryItemId = 2, ChapterNumber = 2, IsRead = true, ReadAt = DateTime.UtcNow });
            db.SaveChanges();
        }

        await svc.MarkChaptersUpToAsync(2, 1); // rollback only removes chapter 2
        (await svc.GetItemAsync(2)).Value!.StartedAt.Should().BeNull();

        using (var db = _factory.CreateDbContext())
        {
            var manga = db.LibraryItems.Single(i => i.Id == 2);
            manga.CompletedAt = day1; // earlier than clock's current day16
            db.SaveChanges();
        }

        await svc.SetChapterReadAsync(2, 3, true);
        var legacyCompleted = (await svc.GetItemAsync(2)).Value!;
        legacyCompleted.CompletedAt.Should().Be(day1);
        legacyCompleted.StartedAt.Should().BeNull("progress after an older completion must not create StartedAt > CompletedAt");
    }

    public void Dispose()
    {
        _db.Dispose();
        _factory.Dispose();
    }
}
