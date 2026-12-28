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

public class NoteSaveSessionTests : IDisposable
{
    private readonly SqliteContextFactory<LibraryDbContext> _factory = new(opts => new LibraryDbContext(opts));

    private TrackingService CreateTracking() =>
        new(_factory, NullLogger<TrackingService>.Instance, UnusedCoverStore.Create());

    private int SeedItem(MediaType type = MediaType.Anime)
    {
        using var db = _factory.CreateDbContext();
        var now = DateTime.UtcNow;
        var item = new LibraryItem
        {
            MalId = Random.Shared.Next(1000, 999999),
            MediaType = type,
            StatusId = type == MediaType.Manga ? 2 : 1,
            AddedAt = now,
            UpdatedAt = now,
            Snapshot = new MediaSnapshot { Title = $"Note Test {type}", Genres = "[]", SnapshotAt = now }
        };
        db.LibraryItems.Add(item);
        db.SaveChanges();
        return item.Id;
    }

    [Fact]
    public async Task SeriesNote_WhenSaveFails_ReportsFailureKeepsTypedText_AndRetryPersistsAcrossReopen()
    {
        var itemId = SeedItem();
        var realTracking = CreateTracking();
        var failNext = true;

        var tracking = new Mock<ITrackingService>();
        tracking.Setup(t => t.SaveNoteAsync(itemId, null, null, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((int id, int? ep, int? ch, string text, CancellationToken ct) =>
                failNext
                    ? Task.FromResult(Result<Note>.Failure("disk busy", ErrorKind.LocalData))
                    : realTracking.SaveNoteAsync(id, ep, ch, text, ct));

        using var session = new NoteSaveSession(tracking.Object);
        session.Load(itemId, string.Empty);
        session.UpdateSeriesText("Important thoughts I cannot lose");

        var firstAttempt = await session.SaveSeriesAsync();

        firstAttempt.IsSuccess.Should().BeFalse();
        firstAttempt.Kind.Should().Be(ErrorKind.LocalData);
        session.SeriesText.Should().Be("Important thoughts I cannot lose", "failed save must keep user text");
        session.HasUnsavedSeriesNote.Should().BeTrue();
        session.LastSeriesError.Should().Be(ErrorKind.LocalData);

        // User retries once storage is available again.
        failNext = false;
        var retry = await session.SaveSeriesAsync();

        retry.IsSuccess.Should().BeTrue();
        session.HasUnsavedSeriesNote.Should().BeFalse();
        session.LastSeriesError.Should().BeNull();

        // Reopen from real SQLite and verify the saved note appears.
        var reloaded = await realTracking.GetItemAsync(itemId);
        reloaded.IsSuccess.Should().BeTrue();
        reloaded.Value!.Notes
            .Single(n => n.EpisodeNumber is null && n.ChapterNumber is null)
            .Content.Should().Be("Important thoughts I cannot lose");
    }

    [Theory]
    [InlineData(MediaType.Anime, 3, null)]
    [InlineData(MediaType.Manga, null, 7)]
    public async Task EpisodeAndChapterNote_WhenSaveFails_RetainsTypedDraftAndSucceedsOnRetry(
        MediaType type, int? episodeNumber, int? chapterNumber)
    {
        var itemId = SeedItem(type);
        var realTracking = CreateTracking();
        await realTracking.SaveNoteAsync(itemId, episodeNumber, chapterNumber, "Previous saved note");

        var failNext = true;
        var tracking = new Mock<ITrackingService>();
        tracking.Setup(t => t.SaveNoteAsync(itemId, episodeNumber, chapterNumber, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((int id, int? ep, int? ch, string text, CancellationToken ct) =>
                failNext
                    ? Task.FromResult(Result<Note>.Failure("db locked", ErrorKind.LocalData))
                    : realTracking.SaveNoteAsync(id, ep, ch, text, ct));

        using var session = new NoteSaveSession(tracking.Object);
        session.Load(itemId, string.Empty);

        var failed = await session.SaveItemNoteAsync(episodeNumber, chapterNumber, "Unsaved detailed review");

        failed.IsSuccess.Should().BeFalse();
        failed.Kind.Should().Be(ErrorKind.LocalData);
        session.HasUnsavedItemDrafts.Should().BeTrue();
        session.HasUnsavedItemDraft(episodeNumber, chapterNumber).Should().BeTrue();
        session.GetItemNoteInitialText(episodeNumber, chapterNumber, "Previous saved note")
            .Should().Be("Unsaved detailed review", "reopening the note dialog must restore the unsaved draft");

        // User refines the draft and retries.
        failNext = false;
        var retried = await session.SaveItemNoteAsync(episodeNumber, chapterNumber, "Final refined review");

        retried.IsSuccess.Should().BeTrue();
        session.HasUnsavedItemDrafts.Should().BeFalse();
        session.GetItemNoteInitialText(episodeNumber, chapterNumber, "Final refined review")
            .Should().Be("Final refined review");

        var reloaded = await realTracking.GetItemAsync(itemId);
        reloaded.Value!.Notes
            .Single(n => n.EpisodeNumber == episodeNumber && n.ChapterNumber == chapterNumber)
            .Content.Should().Be("Final refined review");
    }

    [Fact]
    public async Task RapidSeriesEdits_CoalesceInOrder_AndFinalEditWinsOnReopen()
    {
        var itemId = SeedItem();
        var realTracking = CreateTracking();
        var firstSaveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var savedSnapshots = new List<string>();
        var callCount = 0;

        var tracking = new Mock<ITrackingService>();
        tracking.Setup(t => t.SaveNoteAsync(itemId, null, null, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (int id, int? ep, int? ch, string text, CancellationToken ct) =>
            {
                var n = Interlocked.Increment(ref callCount);
                if (n == 1)
                {
                    firstSaveStarted.TrySetResult();
                    await releaseFirstSave.Task;
                }
                savedSnapshots.Add(text);
                return await realTracking.SaveNoteAsync(id, ep, ch, text, ct);
            });

        using var session = new NoteSaveSession(tracking.Object);
        session.Load(itemId, string.Empty);

        session.UpdateSeriesText("Draft 1");
        var firstSave = session.SaveSeriesAsync();
        await firstSaveStarted.Task;

        // Rapid edits arrive while the first write is still in flight.
        session.UpdateSeriesText("Draft 2");
        session.UpdateSeriesText("Draft 3");
        session.UpdateSeriesText("Draft 4 — final");
        var secondSave = session.SaveSeriesAsync();

        releaseFirstSave.SetResult();
        var results = await Task.WhenAll(firstSave, secondSave);

        results.Should().OnlyContain(r => r.IsSuccess);
        savedSnapshots.Should().Equal("Draft 1", "Draft 4 — final");
        session.HasUnsavedSeriesNote.Should().BeFalse();

        var reloaded = await realTracking.GetItemAsync(itemId);
        reloaded.Value!.Notes.Single().Content.Should().Be("Draft 4 — final");
    }

    [Fact]
    public async Task WindowCloseBlockingFlush_WaitsForInFlightAsyncSave_AndPersistsNewestEditWithoutOverwrite()
    {
        var itemId = SeedItem();
        var realTracking = CreateTracking();
        var firstSaveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeOrder = new List<string>();
        var callCount = 0;

        var tracking = new Mock<ITrackingService>();
        tracking.Setup(t => t.SaveNoteAsync(itemId, null, null, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (int id, int? ep, int? ch, string text, CancellationToken ct) =>
            {
                var n = Interlocked.Increment(ref callCount);
                if (n == 1)
                {
                    firstSaveStarted.TrySetResult();
                    await releaseFirstSave.Task;
                }
                lock (writeOrder) writeOrder.Add(text);
                return await realTracking.SaveNoteAsync(id, ep, ch, text, ct);
            });

        using var session = new NoteSaveSession(tracking.Object);
        session.Load(itemId, string.Empty);

        session.UpdateSeriesText("Earlier edit");
        var asyncSave = session.SaveSeriesAsync();
        await firstSaveStarted.Task;

        // User edits right before closing the window.
        session.UpdateSeriesText("Final edit at shutdown");
        var blockingTask = Task.Run(() => session.SaveSeriesBlocking());

        // Release the in-flight async save: blocking shutdown must wait for it and ensure the final edit wins.
        releaseFirstSave.SetResult();
        var asyncResult = await asyncSave;
        var blockingResult = await blockingTask;

        asyncResult.IsSuccess.Should().BeTrue();
        blockingResult.IsSuccess.Should().BeTrue();
        writeOrder.Should().Equal("Earlier edit", "Final edit at shutdown");

        var reloaded = await realTracking.GetItemAsync(itemId);
        reloaded.Value!.Notes.Single().Content.Should().Be("Final edit at shutdown");
    }

    [Fact]
    public void WindowCloseBlockingFlush_WhenSaveFails_ReturnsFailureAndKeepsUnsavedText()
    {
        var tracking = new Mock<ITrackingService>();
        tracking.Setup(t => t.SaveNoteAsync(1, null, null, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<Note>.Failure("read-only database", ErrorKind.LocalData));

        using var session = new NoteSaveSession(tracking.Object);
        session.Load(1, "Saved before");
        session.UpdateSeriesText("Edited before closing");

        var result = session.SaveSeriesBlocking();

        result.IsSuccess.Should().BeFalse();
        result.Kind.Should().Be(ErrorKind.LocalData);
        session.HasUnsavedSeriesNote.Should().BeTrue();
        session.SeriesText.Should().Be("Edited before closing");
        session.LastSavedSeriesText.Should().Be("Saved before");
        session.LastSeriesError.Should().Be(ErrorKind.LocalData);
    }

    [Fact]
    public async Task PageSwitchDuringInFlightSave_DoesNotCorruptNewlyLoadedItem()
    {
        var item1 = SeedItem();
        var item2 = SeedItem();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tracking = new Mock<ITrackingService>();
        tracking.Setup(t => t.SaveNoteAsync(item1, null, null, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                started.TrySetResult();
                await release.Task;
                return Result<Note>.Failure("item 1 write failed", ErrorKind.LocalData);
            });

        using var session = new NoteSaveSession(tracking.Object);
        session.Load(item1, string.Empty);
        session.UpdateSeriesText("Item 1 unsaved");

        var item1Save = session.SaveSeriesAsync();
        await started.Task;

        // Navigate to item 2 before item 1's save finishes.
        session.Load(item2, "Item 2 saved note");
        release.SetResult();
        await item1Save;

        session.LibraryItemId.Should().Be(item2);
        session.SeriesText.Should().Be("Item 2 saved note");
        session.LastSavedSeriesText.Should().Be("Item 2 saved note");
        session.HasUnsavedSeriesNote.Should().BeFalse();
        session.LastSeriesError.Should().BeNull("a failed write for the previous page must not taint the new page");
    }

    [Fact]
    public async Task PageLeaveFlush_PersistsFinalSeriesNoteAndCleanlyRemovesClearedNoteOnReopen()
    {
        var itemId = SeedItem();
        var tracking = CreateTracking();

        using var session = new NoteSaveSession(tracking);
        session.Load(itemId, string.Empty);
        session.UpdateSeriesText("Note before navigating away");
        (await session.SaveSeriesAsync()).IsSuccess.Should().BeTrue();

        // Simulate reopening the detail page fresh from DB.
        var firstReload = await tracking.GetItemAsync(itemId);
        var savedAfterFirst = firstReload.Value!.Notes.Single(n => n.EpisodeNumber is null && n.ChapterNumber is null).Content;
        savedAfterFirst.Should().Be("Note before navigating away");

        using var secondSession = new NoteSaveSession(tracking);
        secondSession.Load(itemId, savedAfterFirst);
        secondSession.UpdateSeriesText("   "); // clearing note
        (await secondSession.SaveSeriesAsync()).IsSuccess.Should().BeTrue();

        var secondReload = await tracking.GetItemAsync(itemId);
        secondReload.Value!.Notes.Should().BeEmpty();
    }

    public void Dispose() => _factory.Dispose();
}
