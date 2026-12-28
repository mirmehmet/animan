using System.Collections.ObjectModel;
using System.Net.Http;
using AniMan.Core.Library;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Interfaces;
using AniMan.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AniMan.ViewModels.Dashboard;

public sealed partial class DashboardViewModel : ObservableObject, IDisposable
{
    private readonly ITrackingService _tracking;
    private readonly ILibraryVersion _libraryVersion;

    /// <summary>Library version the counters and rows were built at; -1 = never.</summary>
    private long _loadedLibraryVersion = -1;
    private readonly ICatalogService _catalog;
    private readonly IHttpClientFactory _httpClientFactory;
    private CancellationTokenSource? _seasonCoverCts;

    private readonly DashboardSnapshot _snapshot = new();
    private int _librarySequence;
    [ObservableProperty] private string? _libraryErrorMessage;
    public bool HasLibraryData => _snapshot.HasData;
    public bool ShowEmptyLibrary => HasLibraryData && LibraryErrorMessage is null && !HasContinueItems;

    [ObservableProperty] private int _totalAnime;
    [ObservableProperty] private int _totalManga;
    [ObservableProperty] private int _watchingCount;
    [ObservableProperty] private int _completedCount;
    [ObservableProperty] private bool _isLoadingLibrary;
    [ObservableProperty] private bool _isLoadingSeason;
    [ObservableProperty] private string? _seasonErrorMessage;
    [ObservableProperty] private ObservableCollection<LibraryItemSummary> _continueWatchingItems = [];
    [ObservableProperty] private ObservableCollection<LibraryItemSummary> _continueReadingItems = [];
    [ObservableProperty] private ObservableCollection<SeasonCardViewModel> _thisSeasonItems = [];

    public bool HasContinueWatchingItems => ContinueWatchingItems.Count > 0;
    public bool HasContinueReadingItems => ContinueReadingItems.Count > 0;
    public bool HasContinueItems => HasContinueWatchingItems || HasContinueReadingItems;
    public LibraryItemSummary? HeroItem => ContinueWatchingItems.FirstOrDefault() ?? ContinueReadingItems.FirstOrDefault();
    public string HeroBadgeText => HeroItem?.MediaType == MediaType.Manga
        ? LocalizationManager.Get("Dashboard_ContinueReading")
        : LocalizationManager.Get("Dashboard_ContinueWatching");
    public bool HasSeasonItems => ThisSeasonItems.Count > 0;
    public bool HasSeasonError => !string.IsNullOrEmpty(SeasonErrorMessage);

    public event EventHandler<int>? NavigateToLibraryItemRequested;
    public event EventHandler? NavigateToDiscoverRequested;

    public DashboardViewModel(
        ITrackingService tracking,
        ICatalogService catalog,
        IHttpClientFactory httpClientFactory,
        ILibraryVersion libraryVersion)
    {
        _tracking = tracking;
        _libraryVersion = libraryVersion;
        _catalog = catalog;
        _httpClientFactory = httpClientFactory;
    }

    [RelayCommand]
    public async Task LoadAsync()
    {
        await Task.WhenAll(LoadLibraryAsync(), LoadSeasonAsync());
    }

    [RelayCommand]
    private void OpenLibraryItem(int libraryItemId) =>
        NavigateToLibraryItemRequested?.Invoke(this, libraryItemId);

    [RelayCommand]
    private void GoToDiscover() =>
        NavigateToDiscoverRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private async Task RetrySeasonAsync() => await LoadSeasonAsync(force: true);

    private async Task LoadSeasonAsync(bool force = false)
    {
        if (!force && ThisSeasonItems.Count > 0) return;

        IsLoadingSeason = true;
        SeasonErrorMessage = null;
        OnPropertyChanged(nameof(HasSeasonError));
        try
        {
            var result = await _catalog.GetCurrentSeasonAsync();
            if (result.IsSuccess)
            {
                var cards = result.Value!
                    .Take(10)
                    .Select(a => new SeasonCardViewModel
                    {
                        Id = a.Id,
                        Title = a.Title,
                        CoverUrl = a.CoverMediumUrl ?? a.CoverLargeUrl
                    })
                    .ToList();

                ThisSeasonItems = new ObservableCollection<SeasonCardViewModel>(cards);
                OnPropertyChanged(nameof(HasSeasonItems));
                _ = LoadSeasonCoversAsync(cards);
            }
            else
            {
                SeasonErrorMessage = ErrorText.For(result.Kind);
                OnPropertyChanged(nameof(HasSeasonError));
            }
        }
        finally { IsLoadingSeason = false; }
    }

    private async Task LoadSeasonCoversAsync(IReadOnlyList<SeasonCardViewModel> cards)
    {
        // AM-065: the old run is cancelled without blocking (CancelAsync), and each run disposes
        // its own token source when it ends — disposing it here, while the old downloads
        // still held its token, was not safe.
        var previous = _seasonCoverCts;
        var cts = _seasonCoverCts = new CancellationTokenSource();
        var ct = cts.Token;
        if (previous is not null)
            await previous.CancelAsync();

        try
        {
            using var gate = new SemaphoreSlim(4);
            var tasks = cards.Select(async card =>
            {
                await gate.WaitAsync(ct);
                try { await card.LoadCoverAsync(_httpClientFactory, ct); }
                catch (OperationCanceledException) { }
                finally { gate.Release(); }
            });

            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_seasonCoverCts, cts))
                _seasonCoverCts = null;
            cts.Dispose();
        }
    }

    /// <summary>Builds the counters and "continue" rows; skipped while the library is unchanged since the last visit.</summary>
    [RelayCommand]
    private async Task LoadLibraryAsync()
    {
        var version = _libraryVersion.Current;
        if (version == _loadedLibraryVersion) return;

        var sequence = ++_librarySequence;
        IsLoadingLibrary = true;
        try
        {
            var animeResult = await _tracking.GetLibraryOverviewAsync(MediaType.Anime);
            var mangaResult = await _tracking.GetLibraryOverviewAsync(MediaType.Manga);

            if (sequence != _librarySequence) return;

            var result = _snapshot.Update(animeResult, mangaResult);
            if (!result.IsSuccess)
            {
                LibraryErrorMessage = ErrorText.For(result.Kind);
                return;
            }

            LibraryErrorMessage = null;
            _loadedLibraryVersion = version;
            TotalAnime = _snapshot.TotalAnime;
            TotalManga = _snapshot.TotalManga;
            WatchingCount = _snapshot.WatchingCount;
            CompletedCount = _snapshot.CompletedCount;

            static LibraryItemSummary ToSummary(Core.Domain.Models.LibraryItem item) => new()
            {
                Id = item.Id,
                Title = item.Snapshot?.Title ?? LocalizationManager.Get("Library_NoTitle"),
                CoverLocalPath = item.Snapshot?.CoverLocalPath,
                MediaType = item.MediaType
            };

            var watchingAnime = _snapshot.Watching.Select(ToSummary).ToList();
            var readingManga = _snapshot.Reading.Select(ToSummary).ToList();

            foreach (var item in watchingAnime) item.LoadCoverImage();
            foreach (var item in readingManga) item.LoadCoverImage();

            ContinueWatchingItems = new ObservableCollection<LibraryItemSummary>(watchingAnime);
            ContinueReadingItems = new ObservableCollection<LibraryItemSummary>(readingManga);

            OnPropertyChanged(nameof(HasContinueWatchingItems));
            OnPropertyChanged(nameof(HasContinueReadingItems));
            OnPropertyChanged(nameof(HasContinueItems));
            OnPropertyChanged(nameof(HeroItem));
            OnPropertyChanged(nameof(HeroBadgeText));
        }
        finally
        {
            if (sequence == _librarySequence)
            {
                IsLoadingLibrary = false;
                OnPropertyChanged(nameof(HasLibraryData));
                OnPropertyChanged(nameof(ShowEmptyLibrary));
            }
        }
    }

    partial void OnSeasonErrorMessageChanged(string? value) =>
        OnPropertyChanged(nameof(HasSeasonError));

    /// <summary>Stops the cover downloads still running; their run disposes the token source when it ends.</summary>
    public void Dispose()
    {
        _seasonCoverCts?.Cancel();
        _seasonCoverCts = null;
    }
}

public class LibraryItemSummary
{
    public int Id { get; init; }
    public string Title { get; init; } = string.Empty;
    public string? CoverLocalPath { get; init; }
    public MediaType MediaType { get; init; }
    public System.Windows.Media.Imaging.BitmapImage? CoverImage { get; private set; }

    public void LoadCoverImage() =>
        CoverImage = Imaging.CoverImageLoader.FromFile(CoverLocalPath);
}
