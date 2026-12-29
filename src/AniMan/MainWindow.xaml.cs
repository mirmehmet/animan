using System.ComponentModel;
using AniMan.Core.Interfaces;
using AniMan.ViewModels;
using AniMan.ViewModels.Discover;
using Microsoft.Extensions.Logging;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace AniMan;

public partial class MainWindow : FluentWindow
{
    private readonly INavigationService _navigationService;
    private readonly ISettingsService _settingsService;
    private readonly DiscoverViewModel _discoverViewModel;
    private readonly BusyOverlayViewModel _busyOverlay;
    private readonly Navigation.DetailNavigator _detailNavigator;
    private readonly Views.Dialogs.IAppDialogs _dialogs;
    private readonly ISnackbarService _snackbar;
    private readonly ILogger<MainWindow> _logger;
    private bool _allowCloseWithoutSaving;
    private bool _closePromptOpen;

    public MainWindow(
        INavigationService navigationService,
        IContentDialogService contentDialogService,
        Views.Dialogs.IAppDialogs dialogs,
        ISnackbarService snackbarService,
        ISettingsService settingsService,
        DiscoverViewModel discoverViewModel,
        BusyOverlayViewModel busyOverlay,
        Navigation.DetailNavigator detailNavigator,
        ILogger<MainWindow> logger)
    {
        InitializeComponent();
        BusyOverlay.DataContext = busyOverlay;
        // The overlay blocks the mouse; disabling navigation also stops keyboard access behind it.
        busyOverlay.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(BusyOverlayViewModel.IsBusy))
                RootNavigation.IsEnabled = !busyOverlay.IsBusy;
        };
        _navigationService = navigationService;
        _settingsService = settingsService;
        _discoverViewModel = discoverViewModel;
        _busyOverlay = busyOverlay;
        _detailNavigator = detailNavigator;
        _dialogs = dialogs;
        _snackbar = snackbarService;
        _logger = logger;
        navigationService.SetNavigationControl(RootNavigation);
        contentDialogService.SetDialogHost(RootContentDialogHost);
        snackbarService.SetSnackbarPresenter(RootSnackbarPresenter);
        Loaded += OnWindowLoaded;
        Closing += OnWindowClosing;
    }

    // WPF-UI 4.3 removes WS_SYSMENU here. Keep the native system commands available.
    // Keep its border style. FluentWindow still installs the custom WindowChrome separately.
    protected override void OnExtendsContentIntoTitleBarChanged(bool oldValue, bool newValue) =>
        SetCurrentValue(WindowStyleProperty, System.Windows.WindowStyle.SingleBorderWindow);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        System.Windows.Interop.HwndSource.FromHwnd(handle)?.AddHook(HandleSystemMenu);
#if !ANIMAN_PERF
        // The performance harness deliberately opens its window off screen.
        if (WindowState == System.Windows.WindowState.Normal)
            WindowPlacement.EnsureTitleBarVisible(handle, this);
#endif
    }

    private nint HandleSystemMenu(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (WindowPlacement.IsSystemMenuRequest(message, wParam, lParam))
        {
            handled = true;
            WindowPlacement.ShowSystemMenu(hwnd, this, RootTitleBar.ActualHeight);
        }
        return 0;
    }

    private async void OnDiscoverNavClicked(object sender, System.Windows.RoutedEventArgs e)
    {
        try
        {
            // Re-clicking Discover while already on it resets to the initial view
            // (Anime tab, top list). From any other page the click navigates normally
            // and the preserved state is kept.
            if (_discoverViewModel.IsPageActive)
                await _discoverViewModel.ResetToInitialAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Discover navigation reset failed");
        }
    }

    private async void OnWindowLoaded(object sender, System.Windows.RoutedEventArgs e)
    {
        try
        {
            var startupPage = await _settingsService.GetStartupPageAsync();
            var pageType = startupPage switch
            {
                "Anime"    => typeof(Views.Library.AnimeLibraryPage),
                "Manga"    => typeof(Views.Library.MangaLibraryPage),
                "Discover" => typeof(Views.Discover.DiscoverPage),
                _          => typeof(Views.Dashboard.DashboardPage)
            };
            _navigationService.Navigate(pageType);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Initial startup page navigation failed");
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        // A backup import is rewriting the library: closing now would cut it off halfway.
        // (A system shutdown ignores this — the import's transaction then rolls back cleanly.)
        if (_busyOverlay.IsBusy)
        {
            e.Cancel = true;
            _snackbar.Show(
                Localization.LocalizationManager.Get("Notify_ImportRunningTitle"),
                Localization.LocalizationManager.Get("Notify_ImportRunningMessage"),
                ControlAppearance.Caution,
                new SymbolIcon(SymbolRegular.Info24),
                TimeSpan.FromSeconds(4));
            return;
        }

        if (_allowCloseWithoutSaving)
            return;

        // Saved synchronously: during Application.Shutdown (Windows sign-out, restart after an
        // import) a cancelled Closing is ignored, so an async save could be cut off and lose
        // the user's unsaved note. A local SQLite write is fast enough to block for.
        if (_detailNavigator.ActivePage is not { HasPendingEdits: true } detailPage)
        {
            return;
        }

        try
        {
            var flushed = detailPage.FlushPendingEditsBlocking();
            if (!flushed.IsSuccess)
            {
                e.Cancel = true;
                _ = PromptUnsavedNoteCloseAsync(flushed.Kind);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save pending detail edits on window close");
            e.Cancel = true;
            _ = PromptUnsavedNoteCloseAsync(Core.Common.ErrorKind.LocalData);
        }
    }

    private async Task PromptUnsavedNoteCloseAsync(Core.Common.ErrorKind kind)
    {
        if (_closePromptOpen) return;
        _closePromptOpen = true;
        try
        {
            var message = Localization.ErrorText.For(kind)
                + Environment.NewLine + Environment.NewLine
                + Localization.LocalizationManager.Get("Detail_UnsavedNoteCloseContent");

            var closeAnyway = await _dialogs.ConfirmAsync(
                Localization.LocalizationManager.Get("Detail_UnsavedNoteCloseTitle"),
                message,
                Localization.LocalizationManager.Get("Detail_CloseWithoutSaving"),
                Localization.LocalizationManager.Get("Detail_StayOnPage"));

            if (closeAnyway)
            {
                _allowCloseWithoutSaving = true;
                Close();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unsaved note close prompt failed");
        }
        finally
        {
            _closePromptOpen = false;
        }
    }
}
