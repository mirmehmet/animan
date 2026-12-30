using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using AniMan.Core.Domain.Enums;
using AniMan.Diagnostics;
using AniMan.Navigation;
using AniMan.ViewModels.Stats;
using Microsoft.Extensions.Logging;
using Wpf.Ui;

namespace AniMan.Views.Stats;

public partial class StatsPage : UserControl
{
    private readonly LibraryNavigator _libraryNavigator;
    private readonly ILogger<StatsPage> _logger;

    // A field initializer runs before InitializeComponent, so the first visit's time includes building the page.
    private readonly PageTiming _timing = new() { Page = "Stats" };

    public StatsPage(StatsViewModel viewModel, LibraryNavigator libraryNavigator, ILogger<StatsPage> logger)
    {
        InitializeComponent();
        DataContext = viewModel;
        _libraryNavigator = libraryNavigator;
        _logger = logger;
        _timing.Logger = logger;

        // Singleton page and VM: subscribe once for the app's lifetime.
        viewModel.OpenLibraryRequested += OnOpenLibraryRequested;
    }

    // Width is measured in device-independent units after navigation and scrollbar space.
    private void OnChartRowSizeChanged(object sender, SizeChangedEventArgs e) =>
        ((UniformGrid)sender).Columns = e.NewSize.Width < 760 ? 1 : 2;

    private void OnTileRowSizeChanged(object sender, SizeChangedEventArgs e) =>
        ((UniformGrid)sender).Columns = e.NewSize.Width < 760 ? 2 : 4;

    // async void event handler: never let an exception escape to the dispatcher.
    private async void OnLoaded(object sender, System.Windows.RoutedEventArgs e)
    {
        try
        {
            var visit = _timing.BeginVisit();
            await ((StatsViewModel)DataContext).LoadCommand.ExecuteAsync(null);
            visit.DataLoaded();
            await visit.LogWhenRenderedAsync(Dispatcher);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Stats page load failed");
        }
    }

    /// <summary>A chart element was clicked: open that library page with the matching filter.</summary>
    private void OnOpenLibraryRequested(object? sender, LibraryFilterRequest request)
    {
        _libraryNavigator.OpenFiltered(request);
    }
}
