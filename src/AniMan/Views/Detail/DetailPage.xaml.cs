using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using AniMan.Core.Common;
using AniMan.Core.Domain;
using AniMan.Core.Domain.Enums;
using AniMan.Localization;
using AniMan.Navigation;
using AniMan.ViewModels.Detail;
using Microsoft.Extensions.Logging;
using Wpf.Ui;
using Wpf.Ui.Abstractions.Controls;
using Wpf.Ui.Controls;
using SWC = System.Windows.Controls;

namespace AniMan.Views.Detail;

public partial class DetailPage : UserControl, INavigationAware, AniMan.Controls.ITransientPage
{
    private readonly Dialogs.IAppDialogs _dialogs;
    private readonly ISnackbarService _snackbar;
    private readonly INavigationService _navigationService;
    private readonly DetailNavigator _detailNavigator;
    private readonly ILogger<DetailPage> _logger;
    private bool _retryRatingOnClose;

    public DetailPage(
        DetailViewModel viewModel,
        Dialogs.IAppDialogs dialogs,
        ISnackbarService snackbar,
        DetailNavigator detailNavigator,
        INavigationService navigationService,
        ILogger<DetailPage> logger)
    {
        InitializeComponent();
        _dialogs = dialogs;
        _snackbar = snackbar;
        _navigationService = navigationService;
        _detailNavigator = detailNavigator;
        _logger = logger;
        DataContext = viewModel;
        viewModel.ConfirmAutoComplete = ConfirmAutoCompleteAsync;
        viewModel.AddToLibraryFromPreviewRequested += OnAddToLibraryFromPreviewRequested;
        viewModel.NoteEditRequested += OnNoteEditRequested;
        viewModel.SoftDeleteCompleted += OnSoftDeleteCompleted;
        viewModel.ActionFailed += (_, e) => _snackbar.ShowFailure(e.TitleKey, e.Kind);
        viewModel.ConfirmClearLaterProgress = ConfirmClearLaterProgressAsync;
        Unloaded += (_, _) => _detailNavigator.PageLeft(this);
    }

    internal bool HasPendingEdits
    {
        get
        {
            if (DataContext is not DetailViewModel vm || vm.IsPreviewMode || vm.LibraryItemId <= 0)
                return false;

            if (vm.HasPendingRating || vm.HasUnsavedSeriesNote || vm.HasUnsavedItemNoteDrafts)
                return true;

            return (_retryRatingOnClose || RatingTextBox.IsKeyboardFocusWithin) &&
                   RatingParser.TryParse(RatingTextBox.Text, out var parsed) &&
                   parsed != vm.UserRating;
        }
    }

    internal async Task FlushPendingEditsAsync()
    {
        if (DataContext is not DetailViewModel vm || vm.IsPreviewMode || vm.LibraryItemId <= 0)
            return;

        if (RatingParser.TryParse(RatingTextBox.Text, out var parsed) && (vm.HasPendingRating || parsed != vm.UserRating))
            await CommitRatingAsync(RatingTextBox);

        await vm.SaveSeriesNoteCommand.ExecuteAsync(null);
    }

    /// <summary>
    /// Last-chance save when the app is going away without waiting for us (Windows sign-out,
    /// restart): <c>Application.Shutdown</c> ignores a cancelled Closing, so the async flush
    /// in MainWindow could be cut off. Runs synchronously on the UI thread.
    /// </summary>
    internal Result FlushPendingEditsBlocking()
    {
        if (DataContext is not DetailViewModel vm || vm.IsPreviewMode || vm.LibraryItemId <= 0)
            return Result.Success();

        var ratingText = RatingTextBox.Text;
        var ratingResult = RatingParser.TryParse(ratingText, out var parsed)
            ? vm.SaveRatingBlocking(parsed)
            : vm.FinishPendingRatingBlocking();
        _retryRatingOnClose = !ratingResult.IsSuccess;
        if (_retryRatingOnClose)
            RatingTextBox.SetCurrentValue(SWC.TextBox.TextProperty, ratingText);
        var noteResult = vm.SaveSeriesNoteBlocking();
        if (!ratingResult.IsSuccess)
            return ratingResult;
        if (!noteResult.IsSuccess)
            return noteResult;

        return vm.HasUnsavedItemNoteDrafts
            ? Result.Failure("Unsaved episode or chapter note draft remains.", ErrorKind.LocalData)
            : Result.Success();
    }

    // Fires on every navigation to this page (robust against page caching).
    public async Task OnNavigatedToAsync()
    {
        _detailNavigator.PageShown(this);
        var args = _detailNavigator.TakeArgs();
        if (args is not null)
            await ((DetailViewModel)DataContext).InitializeFromArgsAsync(args);
    }

    public async Task OnNavigatedFromAsync()
    {
        _detailNavigator.PageLeft(this);

        ((DetailViewModel)DataContext).CancelLoads();
        await FlushPendingEditsAsync();
    }

    private async Task<bool> ConfirmClearLaterProgressAsync(ClearLaterProgressRequest request)
    {
        try
        {
            var message = string.Format(LocalizationManager.Culture,
                LocalizationManager.Get(request.IsManga ? "Detail_ClearLaterContentManga" : "Detail_ClearLaterContent"),
                request.Number, request.LaterMarks);

            if (request.HiddenAboveTotal is { } listed)
            {
                message += Environment.NewLine + Environment.NewLine + string.Format(LocalizationManager.Culture,
                    LocalizationManager.Get(request.IsManga ? "Detail_ClearLaterHiddenNoteManga" : "Detail_ClearLaterHiddenNote"),
                    listed, request.HighestMarked);
            }

            return await _dialogs.ConfirmAsync(
                LocalizationManager.Get("Detail_ClearLaterTitle"),
                message,
                LocalizationManager.Get("Detail_ClearLaterConfirm"));
        }
        catch (Exception ex)
        {
            // No answer means no: nothing is cleared.
            _logger.LogError(ex, "Clear-later-progress confirmation failed");
            return false;
        }
    }

    private async void OnGoBackClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is DetailViewModel vm && !vm.IsPreviewMode && vm.LibraryItemId > 0)
            {
                await FlushPendingEditsAsync();
                if (vm.HasUnsavedSeriesNote || vm.HasUnsavedItemNoteDrafts)
                {
                    var leaveAnyway = await _dialogs.ConfirmAsync(
                        LocalizationManager.Get("Detail_UnsavedNoteLeaveTitle"),
                        LocalizationManager.Get("Detail_UnsavedNoteLeaveContent"),
                        LocalizationManager.Get("Detail_LeaveWithoutSaving"),
                        LocalizationManager.Get("Detail_StayOnPage"));
                    if (!leaveAnyway)
                        return;
                }
            }
            _navigationService.GoBack();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Back navigation from detail page failed");
        }
    }

    private async void OnStreamingPlatformClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not SWC.Button { DataContext: StreamingBadgeViewModel { Url: { } url } badge }) return;

        if (badge.NeedsConfirmation && !await ConfirmUnknownStreamingLinkAsync(badge))
            return;

        SafeBrowserLauncher.TryOpen(url, allowLocalNetwork: badge.IsUserLink);
    }

    /// <summary>
    /// Shows the real host of a streaming link that does not go to a known service, so a badge
    /// named after a platform cannot quietly open some other site.
    /// </summary>
    private async Task<bool> ConfirmUnknownStreamingLinkAsync(StreamingBadgeViewModel badge)
    {
        try
        {
            return await _dialogs.ConfirmAsync(
                LocalizationManager.Get("Detail_UnknownLinkTitle"),
                string.Format(LocalizationManager.Culture,
                    LocalizationManager.Get("Detail_UnknownLinkContent"),
                    badge.Name, badge.DisplayHost),
                LocalizationManager.Get("Detail_UnknownLinkConfirm"));
        }
        catch (Exception ex)
        {
            // No answer means no: the link stays closed.
            _logger.LogError(ex, "Streaming link confirmation failed");
            return false;
        }
    }

    private async void OnNoteEditRequested(object? sender, NoteEditEventArgs e)
    {
        try
        {
            var vm = (DetailViewModel)DataContext;
            var currentText = e.CurrentText;
            string? errorMessage = null;
            var lastErrorKind = ErrorKind.LocalData;

            while (true)
            {
                var panel = new SWC.StackPanel { MinWidth = 340 };
                if (!string.IsNullOrEmpty(errorMessage))
                {
                    panel.Children.Add(new SWC.TextBlock
                    {
                        Text = errorMessage,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 0, 0, 8),
                        Foreground = (Brush)FindResource("SystemFillColorCriticalBrush")
                    });
                }

                var textBox = new SWC.TextBox
                {
                    Text = currentText,
                    AcceptsReturn = true,
                    MinHeight = 100,
                    MinWidth = 340,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                };
                AniMan.Controls.NoteEditing.SetListContinuation(textBox, true);
                panel.Children.Add(textBox);

                var confirmText = LocalizationManager.Get(
                    string.IsNullOrEmpty(errorMessage) ? "Common_Save" : "Common_Retry");
                if (!await _dialogs.ConfirmAsync(
                        LocalizationManager.Get("Detail_NoteDialogTitle"), panel, confirmText))
                {
                    if (!string.IsNullOrEmpty(errorMessage))
                        _snackbar.ShowFailure("Notify_NoteSaveFailed", lastErrorKind);
                    return;
                }

                currentText = textBox.Text;
                var result = await vm.SaveItemNoteAsync(e.EpisodeNumber, e.ChapterNumber, currentText);
                if (result.IsSuccess)
                    return;

                lastErrorKind = result.Kind;
                errorMessage = ErrorText.For(result.Kind);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Episode/chapter note dialog failed");
        }
    }

    private async void OnAddToLibraryFromPreviewRequested(object? sender, (int MalId, MediaType MediaType) e)
    {
        try
        {
            var vm = (DetailViewModel)DataContext;
            var statusId = await Dialogs.AddToLibraryDialog.ShowAsync(
                _dialogs, vm.MediaSnapshot?.Title ?? string.Empty, e.MediaType == MediaType.Manga);
            if (statusId is null || vm.IsAddingToLibrary) return;

            var result = await vm.AddToLibraryAndReloadAsync(e.MalId, e.MediaType, statusId.Value);
            if (!result.IsSuccess)
                _snackbar.ShowFailure("Notify_AddToLibraryFailed", result.Kind);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Add to library from preview failed for {MalId}", e.MalId);
            _snackbar.ShowFailure("Notify_AddToLibraryFailed", ErrorKind.Unexpected);
        }
    }

    private async Task<bool> ConfirmAutoCompleteAsync(AutoCompleteRequest request)
    {
        try
        {
            var titleKey = request.IsManga ? "Detail_AutoCompleteTitleManga" : "Detail_AutoCompleteTitle";
            var contentKey = request.IsManga ? "Detail_AutoCompleteContentManga" : "Detail_AutoCompleteContent";

            return await _dialogs.ConfirmAsync(
                LocalizationManager.Get(titleKey), LocalizationManager.Get(contentKey),
                LocalizationManager.Get("Detail_AutoCompletePrimary"),
                LocalizationManager.Get("Detail_AutoCompleteClose"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Auto-complete prompt failed for item {Id}", request.LibraryItemId);
            return false;
        }
    }

    private void OnSoftDeleteCompleted(object? sender, EventArgs e) =>
        _navigationService.GoBack();

    private void OnStatusPillClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Primitives.ButtonBase btn
            || btn.Tag is not string tagStr) return;
        if (!int.TryParse(tagStr, out int statusId)) return;
        var vm = (DetailViewModel)DataContext;
        vm.UpdateStatusCommand.Execute(statusId);
    }

    private async void OnDeleteClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var vm = (DetailViewModel)DataContext;
            var title = vm.MediaSnapshot?.Title ?? string.Empty;

            if (await _dialogs.ConfirmAsync(
                    string.Format(LocalizationManager.Get("Detail_DeleteTitle"), title),
                    LocalizationManager.Get("Detail_DeleteContent"),
                    LocalizationManager.Get("Detail_DeleteConfirm")))
                await vm.SoftDeleteCommand.ExecuteAsync(null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Soft delete confirmation failed");
        }
    }

    private async void OnRatingKeyDown(object sender, KeyEventArgs e)
    {
        try
        {
            if (e.Key != Key.Enter || sender is not SWC.TextBox tb)
                return;

            e.Handled = true;
            var moved = tb.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            if (!moved)
                await CommitRatingAsync(tb);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Rating key commit failed");
        }
    }

    private async void OnRatingLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is SWC.TextBox tb)
            await CommitRatingAsync(tb);
    }

    private async Task CommitRatingAsync(SWC.TextBox tb)
    {
        try
        {
            if (DataContext is DetailViewModel vm)
            {
                _retryRatingOnClose = false;
                await vm.SetRatingCommand.ExecuteAsync(tb.Text);
                if (!_retryRatingOnClose && !vm.HasPendingRating && !tb.IsKeyboardFocusWithin)
                    BindingOperations.GetBindingExpression(tb, SWC.TextBox.TextProperty)?.UpdateTarget();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Rating commit failed");
        }
    }

    private async void OnSeriesNoteEditFinished(object sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is DetailViewModel vm)
                await vm.SaveSeriesNoteCommand.ExecuteAsync(null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Series note save on lost focus failed");
        }
    }

    private void OnPagePreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.FocusedElement is not SWC.TextBox focusedTextBox)
            return;

        for (var current = e.OriginalSource as DependencyObject; current is not null; current = GetParentObject(current))
        {
            if (current is SWC.TextBox)
                return;
        }

        var scope = FocusManager.GetFocusScope(focusedTextBox);
        FocusManager.SetFocusedElement(scope, null);
        Keyboard.ClearFocus();
    }

    private static DependencyObject? GetParentObject(DependencyObject current)
    {
        if (current is ContentElement contentElement)
            return ContentOperations.GetParent(contentElement) ?? (contentElement as FrameworkContentElement)?.Parent;

        return VisualTreeHelper.GetParent(current);
    }
}
