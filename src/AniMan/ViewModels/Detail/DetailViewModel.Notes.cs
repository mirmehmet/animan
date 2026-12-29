using AniMan.Core.Common;
using AniMan.Localization;
using CommunityToolkit.Mvvm.Input;

namespace AniMan.ViewModels.Detail;

public partial class DetailViewModel
{
    partial void OnSeriesNoteChanged(string value) => _noteSession.UpdateSeriesText(value);

    [RelayCommand]
    private async Task SaveSeriesNoteAsync()
    {
        if (IsPreviewMode || LibraryItemId <= 0)
            return;

        var load = _loadCts;
        var version = ++_seriesSaveVersion;
        var result = await _noteSession.SaveSeriesAsync();
        if (load != _loadCts || version != _seriesSaveVersion) return;
        if (result.IsSuccess)
        {
            SeriesNoteErrorMessage = null;
            DetailNotes.ApplySaved(Item, null, null, _noteSession.LastSavedSeriesText);
        }
        else
        {
            SeriesNoteErrorMessage = ErrorText.For(result.Kind);
            ActionFailed?.Invoke(this, new ActionFailedEventArgs("Notify_NoteSaveFailed", result.Kind));
        }
    }

    /// <summary>
    /// Saves the series note synchronously, for app shutdown (Windows sign-out or restart),
    /// where the asynchronous save would be cut off. Safe on the UI thread: the tracking
    /// service never resumes on the caller's context.
    /// </summary>
    public Result SaveSeriesNoteBlocking()
    {
        if (!HasUnsavedSeriesNote)
            return Result.Success();

        // The dispatcher may still have the outcome of an earlier save queued.
        ++_seriesSaveVersion;
        var result = _noteSession.SaveSeriesBlocking();
        if (result.IsSuccess)
        {
            SeriesNoteErrorMessage = null;
            DetailNotes.ApplySaved(Item, null, null, _noteSession.LastSavedSeriesText);
        }
        else
        {
            SeriesNoteErrorMessage = ErrorText.For(result.Kind);
        }
        return result;
    }

    private void LoadSeriesNote()
    {
        var saved = DetailNotes.SeriesText(Item);
        _noteSession.Load(LibraryItemId, saved);
        SeriesNote = saved;
        SeriesNoteErrorMessage = null;
    }

    private void OnRowNoteRequested(object? sender, ProgressRowViewModel row)
    {
        int? episode = IsManga ? null : row.Number;
        int? chapter = IsManga ? row.Number : null;
        var saved = DetailNotes.ItemText(Item, episode, chapter);
        var current = _noteSession.GetItemNoteInitialText(episode, chapter, saved);
        NoteEditRequested?.Invoke(this, new NoteEditEventArgs(episode, chapter, current));
    }

    // ── Note persistence (called back from the view after the dialog) ──────────

    public async Task<Result> SaveItemNoteAsync(int? episodeNumber, int? chapterNumber, string content)
    {
        var load = _loadCts;
        var result = await _noteSession.SaveItemNoteAsync(episodeNumber, chapterNumber, content);
        if (load != _loadCts && result.IsSuccess) return Result.Success();
        if (!result.IsSuccess)
            return Result.Failure(result.Error ?? "Failed to save note.", result.Kind);

        bool hasText = !string.IsNullOrWhiteSpace(content);
        if ((episodeNumber ?? chapterNumber) is int number)
        {
            _rowState?.SetNote(number, hasText);
            if (Pager.Loaded.FirstOrDefault(r => r.Number == number) is { } row) row.HasNote = hasText;
        }

        DetailNotes.ApplySaved(Item, episodeNumber, chapterNumber, content);
        return Result.Success();
    }
}
