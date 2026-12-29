using System.Collections.Concurrent;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AniMan.Core.Common;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Interfaces;
using AniMan.Core.Library;
using AniMan.Imaging;
using AniMan.Localization;
using AniMan.Theming;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AniMan.ViewModels.Library;

public partial class LibraryCardViewModel : ObservableObject, ILibraryEntry
{
    private static readonly ConcurrentDictionary<(string Hex, double Factor), SolidColorBrush> BrushCache = new();

    internal static LibraryCardViewModel FromOverview(LibraryOverviewItem entry, MediaType mediaType)
    {
        var item = entry.Item;
        var snap = item.Snapshot;
        return new LibraryCardViewModel
        {
            LibraryItemId = item.Id,
            MalId = item.MalId,
            MediaType = mediaType,
            Title = snap?.Title ?? LocalizationManager.Get("Library_NoTitle"),
            CoverLocalPath = snap?.CoverLocalPath,
            StatusId = item.StatusId,
            StatusName = TrackingStatusDisplay.GetDisplayName(item.StatusId, item.Status?.Name),
            StatusColor = item.Status?.Color,
            UserRating = RatingParser.EffectiveRating(item.UserRating, item.Score),
            MalScore = snap?.MalScore,
            IsFavorite = item.IsFavorite,
            ProgressWatched = entry.ProgressDone,
            ProgressTotal = mediaType == MediaType.Anime ? snap?.TotalEpisodes : snap?.TotalChapters,
            Format = NullIfBlank(snap?.Type),
            Year = MediaYear.Of(snap),
            Genres = NameList.Parse(snap?.Genres),
            Themes = NameList.Parse(snap?.Themes),
            Demographics = NameList.Parse(snap?.Demographics),
            ReleaseStatus = NullIfBlank(snap?.Status),
            Source = NullIfBlank(snap?.Source),
            AgeRating = AgeRatingCodes.Shorten(snap?.AgeRating),
            AddedAt = item.AddedAt,
            UpdatedAt = item.UpdatedAt
        };
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public int LibraryItemId { get; init; }
    public int MalId { get; init; }
    public MediaType MediaType { get; init; }
    public string Title { get; init; } = string.Empty;

    /// <summary><see cref="Title"/> folded for the search box (<see cref="TitleText.SearchKey"/>), built once.</summary>
    public string SearchKey => _searchKey ??= TitleText.SearchKey(Title);
    private string? _searchKey;

    public string? CoverLocalPath { get; init; }
    public int StatusId { get; init; }
    public string StatusName { get; init; } = string.Empty;
    public string? StatusColor { get; init; }
    public decimal? UserRating { get; init; }
    public double? MalScore { get; init; }
    public bool IsFavorite { get; init; }
    public int ProgressWatched { get; init; }
    public int? ProgressTotal { get; init; }

    // Filter / sort data (see ILibraryEntry), taken from the snapshot.
    public string? Format { get; init; }
    public int? Year { get; init; }
    public IReadOnlyList<string> Genres { get; init; } = [];
    public IReadOnlyList<string> Themes { get; init; } = [];
    public IReadOnlyList<string> Demographics { get; init; } = [];
    public string? ReleaseStatus { get; init; }
    public string? Source { get; init; }
    public string? AgeRating { get; init; }
    public DateTime AddedAt { get; init; }
    public DateTime UpdatedAt { get; init; }

    [ObservableProperty]
    private BitmapImage? _coverImage;

    public string ProgressText => ProgressTotal.HasValue
        ? $"{ProgressWatched} / {ProgressTotal}"
        : $"{ProgressWatched} / ?";

    public string MalScoreText   => MalScore is { } s ? s.ToString("0.0", LocalizationManager.Culture) : "–";
    public string UserRatingText => UserRating is { } r ? RatingParser.Format(r, LocalizationManager.Culture) : "–";

    public double ProgressPercent => ProgressTotal is > 0
        ? Math.Min(100.0 * ProgressWatched / ProgressTotal.Value, 100)
        : 0;

    public Brush StatusBackground => StatusColor is not null
        ? DimBrush(StatusColor, 0.15)
        : StatusPalette.ForCard(StatusId).Background;

    public Brush StatusForeground => StatusColor is not null
        ? ParseHexBrush(StatusColor)
        : StatusPalette.ForCard(StatusId).Foreground;

    public Brush ProgressAccent => StatusColor is not null
        ? DimBrush(StatusColor, 0.6)
        : StatusPalette.ForCard(StatusId).Accent;


    // ── Color helpers ─────────────────────────────────────────────────────────

    private static SolidColorBrush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush ParseHexBrush(string hex) =>
        BrushCache.GetOrAdd((hex, 1.0), static key =>
        {
            try
            {
                var c = (Color)ColorConverter.ConvertFromString(key.Hex);
                return FrozenBrush(c.R, c.G, c.B);
            }
            catch
            {
                return StatusPalette.FallbackForeground;
            }
        });

    // Returns a darkened version of the given hex color (factor = 0..1, lower = darker).
    private static SolidColorBrush DimBrush(string hex, double factor) =>
        BrushCache.GetOrAdd((hex, factor), static key =>
        {
            try
            {
                var c = (Color)ColorConverter.ConvertFromString(key.Hex);
                return FrozenBrush(
                    (byte)(c.R * key.Factor),
                    (byte)(c.G * key.Factor),
                    (byte)(c.B * key.Factor));
            }
            catch
            {
                return StatusPalette.FallbackBackground;
            }
        });
}
