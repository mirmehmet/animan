using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AniMan.Controls;
using AniMan.Diagnostics;
using AniMan.Navigation;
using AniMan.ViewModels.Library;
using Microsoft.Extensions.Logging;

namespace AniMan.Views.Library;

/// <summary>
/// The library page body shared by anime and manga (audit AM-097: the two pages were
/// line-for-line copies). The hosting page hands over its view model with <see cref="Attach"/>.
/// </summary>
public partial class LibraryView : UserControl
{
    private LibraryViewModelBase? _viewModel;
    private DetailNavigator? _detail;
    private LibraryNavigator? _library;
    private ILogger? _logger;
    private readonly LibraryCovers _covers = new();
    private CardRange _range;
    private int _decodeWidth;

    // A field initializer runs before InitializeComponent, so the first visit's time includes building this view.
    private readonly PageTiming _timing = new();

    public LibraryView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += (_, _) =>
        {
            if (_viewModel is not null)
                _viewModel.Layout.CoverResolutionChanged -= CoverResolutionChanged;
        };
    }

    public void Attach(LibraryViewModelBase viewModel, DetailNavigator detail, LibraryNavigator library, ILogger logger)
    {
        _viewModel = viewModel;
        _detail = detail;
        _library = library;
        _logger = logger;
        _timing.Page = $"Library {viewModel.MediaType}";
        _timing.Logger = logger;
        DataContext = viewModel;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null) return;
        _viewModel.Layout.CoverResolutionChanged += CoverResolutionChanged;
        try
        {
            var visit = _timing.BeginVisit();
            await _viewModel.LoadCommand.ExecuteAsync(null);
            if (IsLoaded) CoverResolutionChanged(this, _viewModel.Layout.CoverDecodeWidth);
            visit.DataLoaded();

            // Arriving from Stats with a filter (e.g. a clicked genre or year).
            if (_library?.TakeFilter(_viewModel.MediaType) is { } request)
                _viewModel.ApplyExternalFilter(request);

            await visit.LogWhenRenderedAsync(Dispatcher);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "{Type} library page load failed", _viewModel.MediaType);
        }
    }

    private void CardRangeChanged(object sender, CardRange range)
    {
        _range = range;
        if (_viewModel is not null && IsLoaded)
            CoverResolutionChanged(this, _decodeWidth > 0 ? _decodeWidth : _viewModel.Layout.CoverDecodeWidth);
    }

    private void CoverResolutionChanged(object? sender, int width)
    {
        _decodeWidth = width;
        if (_viewModel is not null)
            _ = _covers.UpdateAsync(_viewModel.Items, _range, width);
    }

    private void Card_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => OpenCard(sender);

    /// <summary>A card reached with Tab opens with Enter or Space, like a button (AM-128).</summary>
    private void Card_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space) || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true; // Space would otherwise scroll the page
        OpenCard(sender);
    }

    private void OpenCard(object sender)
    {
        if (_viewModel is null || (sender as FrameworkElement)?.DataContext is not LibraryCardViewModel card) return;
        _detail?.Open(card.MalId, card.MediaType, card.LibraryItemId, _viewModel.PageTitleKey);
    }
}
