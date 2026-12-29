using AniMan.Core.Common;
using AniMan.Core.Domain;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace AniMan.ViewModels.Detail;

public partial class DetailViewModel
{
    private async Task LoadProgressAsync()
    {
        var ct = _loadCts.Token;
        var read = ++_progressRead;
        var result = await _tracking.GetProgressAsync(LibraryItemId);
        if (ct.IsCancellationRequested || read != _progressRead || !result.IsSuccess) return;
        WatchedCount = result.Value!.Watched;
        TotalCount = result.Value.Total;
    }

    private void BuildRows()
    {
        if (Item?.Snapshot is null) return;
        _rowState = new ProgressRowState(Item, IsManga);
        Pager.Reset(_rowState, CreateRow);
        OnPropertyChanged(nameof(HasProgress));
    }

    private ProgressRowState? _rowState;

    private ProgressRowViewModel CreateRow(int number)
    {
        var row = new ProgressRowViewModel(_tracking, _logger, _progressGate, IsManga)
        {
            LibraryItemId = LibraryItemId,
            Number = number
        };
        _rowState?.Initialize(row);

        row.Toggled += OnRowToggled;
        row.MarkUpToHereRequested += OnRowMarkUpToHere;
        row.NoteRequested += OnRowNoteRequested;
        row.SaveFailed += OnProgressSaveFailed;
        return row;
    }

    /// <summary>
    /// Adds rows up to <paramref name="count"/> when the total is unknown (B3): aired episodes
    /// that arrived with the episode list, or the next chapter after the last one read.
    /// Never shrinks the list.
    /// </summary>
    private void GrowRowsTo(int count)
    {
        if (IsTotalKnown || count <= Pager.Count || _rowState is null) return;

        Pager.Resize(count, _rowState);
        OnPropertyChanged(nameof(HasProgress));
    }

    /// <summary>Ongoing manga: keep one unread row after the highest chapter read.</summary>
    private void EnsureNextChapterRow()
    {
        if (IsManga && !IsTotalKnown && _rowState?.IsDone(Pager.Count) == true)
            GrowRowsTo(Pager.Count + 1);
    }

    private void OnProgressSaveFailed(object? sender, ErrorKind kind) =>
        ActionFailed?.Invoke(this, new ActionFailedEventArgs("Notify_ProgressSaveFailed", kind));

    /// <summary>Offers "mark as completed" through the shared single/bulk coordinator.</summary>
    private Task HandleAutoCompleteIfNeededAsync(int itemId, bool autoCompleteNeeded) =>
        _autoComplete.TryPromptAsync(
            itemId,
            IsManga,
            autoCompleteNeeded && !IsPreviewMode,
            () => IsPreviewMode ? 0 : LibraryItemId,
            () => CurrentStatusId,
            ConfirmAutoComplete,
            _ => UpdateStatusCommand.ExecuteAsync(TrackingStatusIds.Completed));

    // ── Row handlers ──────────────────────────────────────────────────────────

    // async void: event handlers must never let an exception escape to the dispatcher.
    private async void OnRowToggled(object? sender, ProgressRowToggledEventArgs e)
    {
        try
        {
            var ct = _loadCts.Token;
            if (ct.IsCancellationRequested || e.Row.LibraryItemId != LibraryItemId) return;
            _rowState?.SetDone(e.Row);
            EnsureNextChapterRow();
            await LoadProgressAsync();
            if (ct.IsCancellationRequested) return;

            if (e.Tracking.AutoCompleteNeeded && e.Row.IsDone)
                await HandleAutoCompleteIfNeededAsync(e.Row.LibraryItemId, autoCompleteNeeded: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Progress toggle handling failed for item {Id}", LibraryItemId);
        }
    }

    private async void OnRowMarkUpToHere(object? sender, ProgressRowViewModel row)
    {
        try
        {
            if (row.LibraryItemId == LibraryItemId) await MarkUpToAsync(row.Number);
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Mark-up-to-here failed for item {Id}", LibraryItemId);
            OnProgressSaveFailed(this, ErrorKind.Unexpected);
        }
    }

    /// <summary>"Read up to chapter N" for ongoing manga: the same as "mark up to here" on row N.</summary>
    [RelayCommand(CanExecute = nameof(CanJumpToChapter))]
    private async Task JumpToChapterAsync()
    {
        if (!TryParseJumpChapter(out var target)) return;
        try
        {
            if (await MarkUpToAsync(target))
                ChapterJumpText = string.Empty;
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Jump to chapter failed for item {Id}", LibraryItemId);
            OnProgressSaveFailed(this, ErrorKind.Unexpected);
        }
    }

    private bool CanJumpToChapter() => TryParseJumpChapter(out _);

    private bool TryParseJumpChapter(out int chapter) =>
        int.TryParse(ChapterJumpText.Trim(), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out chapter)
        && chapter is > 0 and <= MaxJumpChapter;

    /// <summary>
    /// "Mark up to here" means exactly up to here: marks after the chosen number are removed,
    /// with their dates. Counts real saved marks in the database (including any hidden beyond a
    /// shrunk or unknown total) so nothing is cleared without explicit confirmation.
    /// </summary>
    /// <returns><c>true</c> when saved; <c>false</c> when the user cancelled or the save failed.</returns>
    private async Task<bool> MarkUpToAsync(int target)
    {
        var ct = _loadCts.Token;
        var outcome = await ProgressMarkWorkflow.MarkUpToAsync(
            LibraryItemId,
            target,
            IsManga,
            _tracking,
            _progressGate,
            ConfirmClearLaterProgress,
            listedTotal: Pager.Count,
            onSavedUnderGate: number =>
            {
                if (!ct.IsCancellationRequested) SyncRowsAfterMarkUpTo(number);
            }, ct: ct);
        if (ct.IsCancellationRequested) return false;

        if (outcome.Outcome == MarkUpToOutcome.Cancelled)
            return false;

        if (outcome.Outcome == MarkUpToOutcome.Failed)
        {
            OnProgressSaveFailed(this, outcome.ErrorKind);
            return false;
        }

        await LoadProgressAsync();

        if (ct.IsCancellationRequested) return false;
        if (outcome.Tracking!.AutoCompleteNeeded)
            await HandleAutoCompleteIfNeededAsync(LibraryItemId, autoCompleteNeeded: true);
        return true;
    }

    private void SyncRowsAfterMarkUpTo(int target)
    {
        if (_rowState is null) return;
        _rowState.MarkUpTo(target);
        foreach (var row in Pager.Loaded) _rowState.Initialize(row);
        GrowRowsTo(IsManga ? target + 1 : target);
    }
}
