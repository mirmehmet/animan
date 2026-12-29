using System.Collections.ObjectModel;
using System.Net.Http;
using System.Windows.Media.Imaging;
using AniMan.Core.Common;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;
using AniMan.Localization;
using AniMan.Navigation;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace AniMan.ViewModels.Detail;

// Not IDisposable on purpose: the container would then keep every transient instance alive
// until shutdown. Neither field needs disposing — the semaphore's wait handle is never
// requested and the token source has no timer.
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "Transient view model; see the comment above.")]
public partial class DetailViewModel : ObservableObject
{
    private const int PreviewDecodeWidth = 200;

    private readonly ITrackingService _tracking;
    private readonly ISnapshotService _snapshot;
    private readonly ICatalogService _catalog;
    private readonly DetailLoader _loader;
    private readonly DetailStreaming _streaming;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<DetailViewModel> _logger;
    private readonly NoteSaveSession _noteSession;
    private readonly AutoCompleteCoordinator _autoComplete = new();

    /// <summary>One progress write at a time for this title: row toggles and "mark up to here".</summary>
    private readonly SemaphoreSlim _progressGate = new(1, 1);

    /// <summary>Cancelled when the page is left or a new title is loaded into it.</summary>
    private CancellationTokenSource _loadCts = new();

    private sealed class StatusQueue
    {
        public int? Pending { get; set; }
        public bool Saving { get; set; }
    }

    private StatusQueue _statusQueue = new();
    private int _progressRead;
    private int _seriesSaveVersion;

    private int _previewMalId;
    private MediaType _previewMediaType;

    public int LibraryItemId { get; private set; }

    [ObservableProperty] private LibraryItem? _item;
    [ObservableProperty] private MediaSnapshot? _mediaSnapshot;
    [ObservableProperty] private BitmapImage? _coverImage;
    /// <summary>Episode rows (anime) or chapter rows (manga) of the title, one per number.</summary>
    [ObservableProperty] private ObservableCollection<ProgressRowViewModel> _rows = [];

    /// <summary>What the list shows of <see cref="Rows"/>: one 100-row range at a time.</summary>
    public ProgressPager<ProgressRowViewModel> Pager { get; } = new(r => r.Number, r => r.IsDone);
    [ObservableProperty] private int _watchedCount;
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private string _seriesNote = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSeriesNoteError))]
    private string? _seriesNoteErrorMessage;
    [ObservableProperty] private bool _isLoading;

    public bool HasSeriesNoteError => !string.IsNullOrEmpty(SeriesNoteErrorMessage);

    /// <summary>Why the title could not be loaded; null while it loaded (or is loading). The page then shows only the error.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLoadError))]
    private string? _loadErrorMessage;

    public bool HasLoadError => LoadErrorMessage is not null;

    /// <summary>What the page was opened with, so "Try again" can load the same title.</summary>
    private DetailNavigationArgs? _lastArgs;

    [ObservableProperty] private bool _isPreviewMode;
    [ObservableProperty] private bool _isManga;
    [ObservableProperty] private string _backLabel = string.Empty;
    [ObservableProperty] private int _currentStatusId;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UserRatingText))]
    private decimal? _userRating;

    public string UserRatingText => RatingParser.Format(UserRating, LocalizationManager.Culture);
    [ObservableProperty] private bool _isFavorite;
    [ObservableProperty] private IReadOnlyList<string> _genres = [];
    [ObservableProperty] private ObservableCollection<StreamingBadgeViewModel> _streamingPlatforms = [];

    public bool HasUnsavedSeriesNote => !IsPreviewMode &&
        (_noteSession.HasUnsavedSeriesNote || SaveSeriesNoteCommand.IsRunning);
    public bool HasUnsavedItemNoteDrafts => !IsPreviewMode && _noteSession.HasUnsavedItemDrafts;
    public bool HasStreamingPlatforms => StreamingPlatforms.Count > 0;
    /// <summary>Shown when there is a list to track: a known total, or rows built without one (B3).</summary>
    public bool HasProgress => TotalCount > 0 || Rows.Count > 0;

    /// <summary>
    /// The source knows how many episodes/chapters the title has. Ongoing series often do not:
    /// anime then list the episodes aired so far, manga the highest chapter read plus one.
    /// </summary>
    public bool IsTotalKnown =>
        (IsManga ? MediaSnapshot?.TotalChapters : MediaSnapshot?.TotalEpisodes) is > 0;

    /// <summary>"12", or "?" while the total is unknown.</summary>
    public string ProgressTotalText => TotalCount > 0
        ? TotalCount.ToString(Localization.LocalizationManager.Culture)
        : "?";

    /// <summary>The "read up to chapter" box: ongoing manga only, where no chapter count exists to list.</summary>
    public bool ShowChapterJump => IsManga && !IsPreviewMode && LibraryItemId > 0 && !IsTotalKnown;

    /// <summary>Text of the "read up to chapter" box.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(JumpToChapterCommand))]
    private string _chapterJumpText = string.Empty;

    /// <summary>Highest number the jump box accepts; keeps a typo from creating tens of thousands of rows.</summary>
    private const int MaxJumpChapter = 9999;
    public string ProgressListTitle => Localization.LocalizationManager.Get(IsManga ? "Detail_Chapters" : "Detail_Episodes");
    public string ProgressSuffix => IsManga
        ? Localization.LocalizationManager.Get("Detail_ChaptersSuffix")
        : Localization.LocalizationManager.Get("Detail_EpisodesSuffix");

    public string SeasonDisplay => MediaMetadataDisplay.Season(MediaSnapshot?.Season, MediaSnapshot?.Year);
    public string StatusDisplay => MediaMetadataDisplay.Status(MediaSnapshot?.Status);
    public string AiringDisplay => MediaMetadataDisplay.AiringRange(MediaSnapshot?.AiringStart, MediaSnapshot?.AiringEnd);
    public string StudioLabel => Localization.LocalizationManager.Get(IsManga ? "Detail_Publisher" : "Detail_Studio");

    // ── Extended metadata (empty strings/lists hide their rows) ──────────────
    public string EnglishTitleDisplay => MediaMetadataDisplay.EnglishTitle(MediaSnapshot?.Title, MediaSnapshot?.TitleEnglish);
    public bool HasEnglishTitle => EnglishTitleDisplay.Length > 0;
    public string DurationDisplay => MediaMetadataDisplay.Duration(MediaSnapshot?.DurationMinutes, MediaSnapshot?.TotalEpisodes);
    public string DemographicsDisplay => string.Join(", ", NameList.Parse(MediaSnapshot?.Demographics));
    public string AuthorsDisplay => string.Join(" · ", NameList.Parse(MediaSnapshot?.Authors));
    public IReadOnlyList<string> Themes => NameList.Parse(MediaSnapshot?.Themes);

    /// <summary>
    /// Asks the user whether to mark the title Completed once all episodes/chapters are done.
    /// Set by the page; guarded against duplicate prompts and navigation races by <see cref="AutoCompleteCoordinator"/>.
    /// </summary>
    public Func<AutoCompleteRequest, Task<bool>>? ConfirmAutoComplete { get; set; }
    public event EventHandler<(int MalId, MediaType MediaType)>? AddToLibraryFromPreviewRequested;
    public event EventHandler<NoteEditEventArgs>? NoteEditRequested;
    public event EventHandler? SoftDeleteCompleted;

    /// <summary>A single action failed; the page shows it (resx title key + reason).</summary>
    public event EventHandler<ActionFailedEventArgs>? ActionFailed;

    /// <summary>
    /// Asks the user before "mark up to here" clears marks after the chosen row. Set by the
    /// page; without it nothing is cleared, so a missing dialog can never lose progress.
    /// </summary>
    public Func<ClearLaterProgressRequest, Task<bool>>? ConfirmClearLaterProgress { get; set; }

    public DetailViewModel(ITrackingService tracking, ISnapshotService snapshot,
        ICatalogService catalog, IHttpClientFactory httpClientFactory,
        ILogger<DetailViewModel> logger)
    {
        _tracking = tracking;
        _snapshot = snapshot;
        _catalog = catalog;
        _loader = new DetailLoader(tracking, catalog);
        _streaming = new DetailStreaming(catalog);
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _noteSession = new NoteSaveSession(tracking);
    }

    [RelayCommand]
    private async Task ToggleFavoriteAsync()
    {
        var ct = _loadCts.Token;
        var result = await _tracking.ToggleFavoriteAsync(LibraryItemId);
        if (ct.IsCancellationRequested) return;
        if (!result.IsSuccess)
        {
            ActionFailed?.Invoke(this, new ActionFailedEventArgs("Notify_FavoriteFailed", result.Kind));
            return;
        }

        if (Item is not null)
        {
            Item.IsFavorite = !Item.IsFavorite;
            IsFavorite = Item.IsFavorite;
            OnPropertyChanged(nameof(Item));
        }
    }

    /// <summary>
    /// Saves the chosen status. Quick successive clicks are coalesced: one save runs at a time
    /// and the last choice wins, so they can never land in the wrong order. Afterwards the pills
    /// are re-synced to what was actually saved — a failed save must not leave the clicked
    /// pill selected.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task UpdateStatusAsync(int statusId)
    {
        // Keep pending choices attached to their original title across navigation.
        var queue = _statusQueue;
        var itemId = LibraryItemId;
        var saved = CurrentStatusId;
        queue.Pending = statusId;
        if (queue.Saving) return; // the running save picks the newest choice up

        queue.Saving = true;
        try
        {
            while (queue.Pending is int desired)
            {
                queue.Pending = null;
                if (desired == saved) continue;

                var result = await _tracking.UpdateStatusAsync(itemId, desired);
                if (result.IsSuccess) saved = desired;
                if (queue != _statusQueue) continue;
                if (result.IsSuccess)
                {
                    CurrentStatusId = desired;
                    if (Item is not null)
                    {
                        var dates = TrackingRules.ResolveDatesForStatus(
                            Item.StartedAt, Item.CompletedAt, desired, DateOnly.FromDateTime(DateTime.Now));
                        Item.StatusId = desired;
                        Item.StartedAt = dates.StartedAt;
                        Item.CompletedAt = dates.CompletedAt;
                    }
                }
                else
                {
                    ActionFailed?.Invoke(this, new ActionFailedEventArgs("Notify_StatusUpdateFailed", result.Kind));
                }
            }
        }
        finally
        {
            queue.Saving = false;
            // The clicked pill checked itself; put the selection back on the saved status.
            if (queue == _statusQueue) OnPropertyChanged(nameof(CurrentStatusId));
        }
    }

    // Only the last request updates the binding. The write chain itself must never
    // wait for the dispatcher, because window close may synchronously drain it.
    private sealed record RatingWrite(Result Result, decimal? Saved, bool ClearedLegacyScore);
    private Task<RatingWrite>? _ratingWrite;
    private decimal? _requestedRating;
    public bool HasPendingRating => _ratingWrite is not null;

    private Task<RatingWrite> QueueRating(decimal? rating)
    {
        if (_ratingWrite is not null && rating == _requestedRating) return _ratingWrite;
        _requestedRating = rating;
        return _ratingWrite = WriteRatingAsync(_ratingWrite, LibraryItemId, UserRating, rating);
    }

    private async Task<RatingWrite> WriteRatingAsync(
        Task<RatingWrite>? previous, int id, decimal? saved, decimal? rating)
    {
        var prior = previous is null ? null : await previous.ConfigureAwait(false);
        if (prior is not null) saved = prior.Saved;
        var result = saved == rating
            ? Result.Success()
            : await _tracking.SetRatingAsync(id, rating).ConfigureAwait(false);
        return new(result, result.IsSuccess ? rating : saved,
            prior?.ClearedLegacyScore == true || (result.IsSuccess && rating is null));
    }

    private void ApplyRating(RatingWrite write)
    {
        _ratingWrite = null;
        UserRating = write.Saved;
        if (Item is null) return;
        Item.UserRating = write.Saved;
        if (write.ClearedLegacyScore) Item.Score = null;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SetRatingAsync(string? ratingText)
    {
        if (!RatingParser.TryParse(ratingText, out var rating) || IsPreviewMode || LibraryItemId <= 0)
            return;
        if (!HasPendingRating && rating == UserRating) return;

        var pending = QueueRating(rating);
        var write = await pending;
        if (pending != _ratingWrite) return;
        ApplyRating(write);
        if (!write.Result.IsSuccess)
            ActionFailed?.Invoke(this, new ActionFailedEventArgs("Notify_RatingSaveFailed", write.Result.Kind));
    }

    [RelayCommand]
    private async Task SoftDeleteAsync()
    {
        var result = await _tracking.SoftDeleteAsync(LibraryItemId);
        if (result.IsSuccess)
            SoftDeleteCompleted?.Invoke(this, EventArgs.Empty);
        else
            ActionFailed?.Invoke(this, new ActionFailedEventArgs("Notify_DeleteFailed", result.Kind));
    }

    /// <summary>Saves a rating synchronously, for app shutdown (see <see cref="SaveSeriesNoteBlocking"/>).</summary>
    public Result SaveRatingBlocking(decimal? rating)
    {
        if (IsPreviewMode || LibraryItemId <= 0 || (!HasPendingRating && rating == UserRating))
            return Result.Success();

        var write = QueueRating(rating).GetAwaiter().GetResult();
        ApplyRating(write);
        return write.Result;
    }

    public Result FinishPendingRatingBlocking() =>
        HasPendingRating ? SaveRatingBlocking(_requestedRating) : Result.Success();

    [RelayCommand]
    private void OpenOnMal()
    {
        var type = IsManga ? "manga" : "anime";
        var id = IsPreviewMode ? _previewMalId : Item?.MalId;
        if (id is null or <= 0) return;
        SafeBrowserLauncher.TryOpen($"https://myanimelist.net/{type}/{id}");
    }

    partial void OnTotalCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasProgress));
        OnPropertyChanged(nameof(ProgressTotalText));
    }

    partial void OnIsMangaChanged(bool value)
    {
        OnPropertyChanged(nameof(ProgressListTitle));
        OnPropertyChanged(nameof(ProgressSuffix));
        OnPropertyChanged(nameof(IsTotalKnown));
        OnPropertyChanged(nameof(ShowChapterJump));
        OnPropertyChanged(nameof(StudioLabel));
    }

    partial void OnMediaSnapshotChanged(MediaSnapshot? value)
    {
        OnPropertyChanged(nameof(SeasonDisplay));
        OnPropertyChanged(nameof(StatusDisplay));
        OnPropertyChanged(nameof(AiringDisplay));
        OnPropertyChanged(nameof(EnglishTitleDisplay));
        OnPropertyChanged(nameof(HasEnglishTitle));
        OnPropertyChanged(nameof(DurationDisplay));
        OnPropertyChanged(nameof(DemographicsDisplay));
        OnPropertyChanged(nameof(AuthorsDisplay));
        OnPropertyChanged(nameof(Themes));
        OnPropertyChanged(nameof(IsTotalKnown));
        OnPropertyChanged(nameof(ShowChapterJump));
    }

    partial void OnRowsChanged(ObservableCollection<ProgressRowViewModel> value) =>
        OnPropertyChanged(nameof(HasProgress));

    partial void OnIsPreviewModeChanged(bool value) => OnPropertyChanged(nameof(ShowChapterJump));
}

public record NoteEditEventArgs(int? EpisodeNumber, int? ChapterNumber, string CurrentText);

/// <summary>A failed single action: <paramref name="TitleKey"/> is the snackbar's resx title.</summary>
public record ActionFailedEventArgs(string TitleKey, ErrorKind Kind);
