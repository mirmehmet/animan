using System.Collections.ObjectModel;
using AniMan.Core.Common;
using AniMan.Core.Domain.Enums;
using AniMan.Navigation;
using AniMan.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace AniMan.ViewModels.Detail;

public partial class DetailViewModel
{
    public async Task InitializeFromArgsAsync(DetailNavigationArgs args)
    {
        _lastArgs = args;
        BackLabel = args.BackLabel ?? string.Empty;
        var ct = BeginLoad();
        IsLoading = true;

        try
        {
            var id = await _loader.ResolveItemIdAsync(args, ct);
            ct.ThrowIfCancellationRequested();
            if (id is int itemId)
                await InitializeAsync(itemId, ct);
            else
                await InitializePreviewAsync(args.MalId, args.MediaType, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The page was left before the title finished loading.
        }
        finally
        {
            if (ct == _loadCts.Token) IsLoading = false;
        }
    }

    /// <summary>
    /// Stops the loads still running for this page (catalog, episode titles, streaming, cover),
    /// so leaving the page does not keep the network and the rate limiter busy for nothing.
    /// </summary>
    public void CancelLoads() => _loadCts.Cancel();

    /// <summary>"Try again" on the load error: loads the title the page was opened with once more.</summary>
    [RelayCommand]
    private async Task RetryLoadAsync()
    {
        if (_lastArgs is not null)
            await InitializeFromArgsAsync(_lastArgs);
    }

    private CancellationToken BeginLoad()
    {
        _loadCts.Cancel();
        _loadCts.Dispose();
        _loadCts = new CancellationTokenSource();
        _statusQueue = new();
        _ratingWrite = null;
        CoverImage = null;
        return _loadCts.Token;
    }

    private async Task InitializeAsync(int libraryItemId, CancellationToken ct)
    {
        LibraryItemId = libraryItemId;
        IsPreviewMode = false;
        IsLoading = true;
        LoadErrorMessage = null;
        try
        {
            var result = await _tracking.GetItemAsync(libraryItemId, ct);
            ct.ThrowIfCancellationRequested();
            if (!result.IsSuccess)
            {
                LoadErrorMessage = ErrorText.For(result.Kind);
                return;
            }

            Item = result.Value!;
            MediaSnapshot = Item.Snapshot;
            IsManga = Item.MediaType == MediaType.Manga;
            CurrentStatusId = Item.StatusId;
            UserRating = RatingParser.EffectiveRating(Item.UserRating, Item.Score);
            IsFavorite = Item.IsFavorite;

            LoadCoverImage();
            LoadSeriesNote();
            Genres = NameList.Parse(MediaSnapshot?.Genres);
            await LoadProgressAsync();
            ct.ThrowIfCancellationRequested();
            if (IsManga)
                BuildRows();
            else
                await LoadEpisodesAndExtrasAsync(forceStreaming: false, ct);
        }
        finally
        {
            if (ct == _loadCts.Token) IsLoading = false;
        }
    }

    /// <summary>True while a preview title is being added; disables the add button.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RequestAddFromPreviewCommand))]
    private bool _isAddingToLibrary;

    public async Task<Result> AddToLibraryAndReloadAsync(int malId, MediaType mediaType, int statusId)
    {
        IsAddingToLibrary = true;
        var preview = _loadCts.Token;
        try
        {
            var result = await _snapshot.SnapshotAsync(malId, mediaType, statusId);
            if (!result.IsSuccess) return Result.Failure(result.Error!, result.Kind);
            if (preview.IsCancellationRequested) return Result.Success();

            // The item is saved; reloading it is display work that leaving the page may cut short.
            // From now on the page shows the library item, so "Try again" must load that.
            if (_lastArgs is not null)
                _lastArgs = _lastArgs with { LibraryItemId = result.Value!.Id };
            var ct = BeginLoad();
            try
            {
                await InitializeAsync(result.Value!.Id, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            return Result.Success();
        }
        finally
        {
            IsAddingToLibrary = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRequestAddFromPreview))]
    private void RequestAddFromPreview() =>
        AddToLibraryFromPreviewRequested?.Invoke(this, (_previewMalId, _previewMediaType));

    private bool CanRequestAddFromPreview() => !IsAddingToLibrary;

    [RelayCommand]
    private async Task ReSnapshotAsync()
    {
        var ct = _loadCts.Token;
        var result = await _snapshot.ReSnapshotAsync(LibraryItemId);
        if (ct.IsCancellationRequested) return;
        if (!result.IsSuccess)
        {
            ActionFailed?.Invoke(this, new ActionFailedEventArgs("Notify_RefreshFailed", result.Kind));
            return;
        }

        // Re-read the item: the rows are rebuilt from its progress and notes, and the copy
        // loaded when the page opened does not know about marks made since then.
        var fresh = await _tracking.GetItemAsync(LibraryItemId);
        if (ct.IsCancellationRequested) return;
        if (fresh.IsSuccess)
            Item = fresh.Value!;
        if (Item is not null)
            Item.Snapshot = result.Value;

        MediaSnapshot = result.Value;
        Genres = NameList.Parse(MediaSnapshot?.Genres);
        LoadCoverImage();
        await LoadProgressAsync();
        if (ct.IsCancellationRequested) return;

        if (IsManga)
        {
            BuildRows();
        }
        else if (Item is not null)
        {
            try
            {
                await LoadEpisodesAndExtrasAsync(forceStreaming: true, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
        }
    }

    private async Task InitializePreviewAsync(int malId, MediaType mediaType, CancellationToken ct)
    {
        IsPreviewMode = true;
        IsManga = mediaType == MediaType.Manga;
        _previewMalId = malId;
        _previewMediaType = mediaType;
        IsLoading = true;
        LoadErrorMessage = null;

        var preview = await _loader.LoadPreviewAsync(malId, mediaType, ct);
        ct.ThrowIfCancellationRequested();
        if (!preview.IsSuccess)
        {
            LoadErrorMessage = ErrorText.For(preview.Kind);
            return;
        }

        MediaSnapshot = preview.Value!;
        var genreResult = await _catalog.GetGenresAsync(malId,
            mediaType == MediaType.Anime ? "anime" : "manga", ct);
        ct.ThrowIfCancellationRequested();
        Genres = genreResult.IsSuccess ? genreResult.Value! : [];
        if (mediaType == MediaType.Anime)
            await LoadStreamingAsync(malId, force: false, ct);

        await LoadCoverFromUrlAsync(preview.Value!.CoverOriginalUrl, ct);
    }

    private async Task LoadStreamingAsync(int malId, bool force, CancellationToken ct)
    {
        StreamingPlatforms.Clear();
        OnPropertyChanged(nameof(HasStreamingPlatforms));

        var badges = await _streaming.LoadAsync(malId, force, IsPreviewMode ? null : Item?.StreamingOverrides, ct);
        ct.ThrowIfCancellationRequested();
        if (badges.Count == 0) return;

        StreamingPlatforms = new ObservableCollection<StreamingBadgeViewModel>(badges);
        OnPropertyChanged(nameof(HasStreamingPlatforms));
    }

    private void LoadCoverImage()
    {
        var bmp = Imaging.CoverImageLoader.FromFile(MediaSnapshot?.CoverLocalPath, decodePixelWidth: 360);
        if (bmp is not null) CoverImage = bmp;
    }

    private async Task LoadCoverFromUrlAsync(string? url, CancellationToken ct)
    {
        try
        {
            if (await Imaging.CoverImageLoader.FromUrlAsync(_httpClientFactory, url, PreviewDecodeWidth, ct) is { } image && !ct.IsCancellationRequested)
                CoverImage = image;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// Shows the episode rows straight from local data, then fills in episode titles and
    /// streaming platforms side by side. Neither of those may hold the list back: they can
    /// need the network, and offline that is a slow failure.
    /// </summary>
    private async Task LoadEpisodesAndExtrasAsync(bool forceStreaming, CancellationToken ct)
    {
        if (Item is null) return;
        var rows = BuildRows();
        await Task.WhenAll(
            LoadEpisodeTitlesAsync(Item.MalId, rows, ct),
            LoadStreamingAsync(Item.MalId, forceStreaming, ct));
    }

    private async Task LoadEpisodeTitlesAsync(int malId, IReadOnlyList<ProgressRowViewModel> rows, CancellationToken ct)
    {
        // With a known total and no rows there is nothing to title; with an unknown total the
        // episode list may still bring rows.
        if (rows.Count == 0 && IsTotalKnown) return;
        try
        {
            // Best-effort: without titles the rows keep their "Ep N" label.
            var result = await _catalog.GetAnimeEpisodesAsync(malId, ct);
            if (ct.IsCancellationRequested || !result.IsSuccess) return;

            var titles = new Dictionary<int, string?>();
            foreach (var ce in result.Value!)
                titles[ce.EpisodeNumber] = ce.Title;

            // Ongoing anime without a total: list every aired episode (B3).
            if (titles.Count > 0 && GrowRowsTo(titles.Keys.Max()))
                rows = Rows;

            foreach (var row in rows)
            {
                if (titles.TryGetValue(row.Number, out var title))
                    row.Title = title;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Episode titles could not be loaded for anime {MalId}", malId);
        }
    }
}
