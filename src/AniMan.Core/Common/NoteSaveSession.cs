using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;

namespace AniMan.Core.Common;

public readonly record struct ItemNoteKey(int? EpisodeNumber, int? ChapterNumber);

/// <summary>
/// Serializes series and episode/chapter note persistence for one loaded library item.
/// Never discards unsaved user text on failure, prevents older in-flight saves from
/// overwriting newer rapid edits (including synchronous shutdown flush), and retains failed
/// episode/chapter drafts so the user can retry without retyping.
/// </summary>
public sealed class NoteSaveSession : IDisposable
{
    private readonly ITrackingService _tracking;
    private readonly SemaphoreSlim _seriesGate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly Dictionary<ItemNoteKey, string> _unsavedItemDrafts = [];

    private int _libraryItemId;
    private string _seriesText = string.Empty;
    private string _lastSavedSeriesText = string.Empty;
    private ErrorKind? _lastSeriesError;
    private bool _disposed;

    public NoteSaveSession(ITrackingService tracking) => _tracking = tracking;

    public int LibraryItemId { get { lock (_stateLock) return _libraryItemId; } }
    public string SeriesText { get { lock (_stateLock) return _seriesText; } }
    public string LastSavedSeriesText { get { lock (_stateLock) return _lastSavedSeriesText; } }
    public ErrorKind? LastSeriesError { get { lock (_stateLock) return _lastSeriesError; } }

    public bool HasUnsavedSeriesNote
    {
        get { lock (_stateLock) return _libraryItemId > 0 && _seriesText != _lastSavedSeriesText; }
    }

    public bool HasUnsavedItemDrafts
    {
        get { lock (_stateLock) return _unsavedItemDrafts.Count > 0; }
    }

    public void Load(int libraryItemId, string savedSeriesText)
    {
        lock (_stateLock)
        {
            _libraryItemId = libraryItemId;
            _seriesText = savedSeriesText ?? string.Empty;
            _lastSavedSeriesText = _seriesText;
            _lastSeriesError = null;
            _unsavedItemDrafts.Clear();
        }
    }

    public void UpdateSeriesText(string? text)
    {
        lock (_stateLock)
        {
            _seriesText = text ?? string.Empty;
        }
    }

    /// <summary>
    /// Saves the latest series note text asynchronously, coalescing rapid edits in order
    /// under a single gate. Keeps typed text intact on failure and records the error kind.
    /// </summary>
    public async Task<Result> SaveSeriesAsync(CancellationToken ct = default)
    {
        await _seriesGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (true)
            {
                int itemId;
                string snapshot;
                lock (_stateLock)
                {
                    if (_libraryItemId <= 0 || _seriesText == _lastSavedSeriesText)
                    {
                        _lastSeriesError = null;
                        return Result.Success();
                    }
                    itemId = _libraryItemId;
                    snapshot = _seriesText;
                }

                var result = await _tracking.SaveNoteAsync(itemId, null, null, snapshot, ct).ConfigureAwait(false);
                if (!result.IsSuccess)
                {
                    lock (_stateLock)
                    {
                        if (_libraryItemId == itemId)
                            _lastSeriesError = result.Kind;
                    }
                    return Result.Failure(result.Error ?? "Could not save note.", result.Kind);
                }

                lock (_stateLock)
                {
                    if (_libraryItemId != itemId)
                        return Result.Success();

                    _lastSavedSeriesText = snapshot;
                    _lastSeriesError = null;

                    if (_seriesText == _lastSavedSeriesText)
                        return Result.Success();
                }
            }
        }
        finally
        {
            _seriesGate.Release();
        }
    }

    /// <summary>
    /// Synchronous flush for window close / OS shutdown. Shares the same gate as
    /// <see cref="SaveSeriesAsync"/> (which uses <c>ConfigureAwait(false)</c> throughout),
    /// so waiting for an in-flight async save cannot deadlock the UI thread and older saves
    /// can never overwrite newer text.
    /// </summary>
    public Result SaveSeriesBlocking()
    {
        _seriesGate.Wait();
        try
        {
            while (true)
            {
                int itemId;
                string snapshot;
                lock (_stateLock)
                {
                    if (_libraryItemId <= 0 || _seriesText == _lastSavedSeriesText)
                    {
                        _lastSeriesError = null;
                        return Result.Success();
                    }
                    itemId = _libraryItemId;
                    snapshot = _seriesText;
                }

                var result = _tracking.SaveNoteAsync(itemId, null, null, snapshot).GetAwaiter().GetResult();
                if (!result.IsSuccess)
                {
                    lock (_stateLock)
                    {
                        if (_libraryItemId == itemId)
                            _lastSeriesError = result.Kind;
                    }
                    return Result.Failure(result.Error ?? "Could not save note.", result.Kind);
                }

                lock (_stateLock)
                {
                    if (_libraryItemId != itemId)
                        return Result.Success();

                    _lastSavedSeriesText = snapshot;
                    _lastSeriesError = null;

                    if (_seriesText == _lastSavedSeriesText)
                        return Result.Success();
                }
            }
        }
        finally
        {
            _seriesGate.Release();
        }
    }

    /// <summary>Returns the retained unsaved draft if a previous save failed, otherwise the saved text.</summary>
    public string GetItemNoteInitialText(int? episodeNumber, int? chapterNumber, string savedText)
    {
        lock (_stateLock)
        {
            return _unsavedItemDrafts.TryGetValue(new ItemNoteKey(episodeNumber, chapterNumber), out var draft)
                ? draft
                : savedText;
        }
    }

    public bool HasUnsavedItemDraft(int? episodeNumber, int? chapterNumber)
    {
        lock (_stateLock)
            return _unsavedItemDrafts.ContainsKey(new ItemNoteKey(episodeNumber, chapterNumber));
    }

    /// <summary>
    /// Persists an episode/chapter note. On failure, retains the typed draft so retrying or
    /// reopening never loses the user's text; on success, removes any retained draft.
    /// </summary>
    public async Task<Result<Note>> SaveItemNoteAsync(
        int? episodeNumber, int? chapterNumber, string content, CancellationToken ct = default)
    {
        int itemId;
        lock (_stateLock)
            itemId = _libraryItemId;

        if (itemId <= 0)
            return Result<Note>.Failure("No library item loaded.", ErrorKind.LocalData);

        var key = new ItemNoteKey(episodeNumber, chapterNumber);
        var result = await _tracking.SaveNoteAsync(itemId, episodeNumber, chapterNumber, content, ct)
            .ConfigureAwait(false);

        lock (_stateLock)
        {
            if (_libraryItemId == itemId)
            {
                if (result.IsSuccess)
                    _unsavedItemDrafts.Remove(key);
                else
                    _unsavedItemDrafts[key] = content;
            }
        }

        return result;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _seriesGate.Dispose();
    }
}
