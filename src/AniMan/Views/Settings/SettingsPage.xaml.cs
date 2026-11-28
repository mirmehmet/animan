using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using AniMan.Core.Interfaces;
using AniMan.Localization;
using AniMan.ViewModels;
using AniMan.ViewModels.Settings;
using AniMan.Views.Dialogs;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace AniMan.Views.Settings;

public partial class SettingsPage : UserControl
{
    private readonly SettingsViewModel _viewModel;
    private readonly IAppDialogs _dialogs;
    private readonly ISnackbarService _snackbar;
    private readonly BusyOverlayViewModel _busy;
    private readonly ILogger<SettingsPage> _logger;

    /// <summary>A very fast import would only flash the overlay; keep it up long enough to read.</summary>
    private static readonly TimeSpan MinimumOverlayTime = TimeSpan.FromMilliseconds(700);

    public SettingsPage(
        SettingsViewModel viewModel,
        IAppDialogs dialogs,
        ISnackbarService snackbar,
        BusyOverlayViewModel busy,
        ILogger<SettingsPage> logger)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _dialogs = dialogs;
        _snackbar = snackbar;
        _busy = busy;
        _logger = logger;
        DataContext = viewModel;
        viewModel.LanguageChangeRequiresRestart += OnLanguageChangeRequiresRestart;
        // Both live for the whole app (singletons), so this subscription never leaks.
        viewModel.RestoreFailed += (_, kind) => _snackbar.ShowFailure("Notify_RestoreFailed", kind);
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.InitializeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Settings page initialization failed");
        }
    }

    private async void OnLanguageChangeRequiresRestart(object? sender, EventArgs e)
    {
        try
        {
            await _dialogs.ShowMessageAsync(
                LocalizationManager.Get("Settings_RestartTitle"),
                LocalizationManager.Get("Settings_RestartMessage"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Language restart notification dialog failed");
        }
    }

    // ── Backup / Restore ─────────────────────────────────────────────────────

    private async void OnExportClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var dlg = new SaveFileDialog
            {
                Title = LocalizationManager.Get("Settings_Export"),
                Filter = "AniMan Backup (*.AniMan)|*.AniMan",
                DefaultExt = ".AniMan",
                AddExtension = true,
                FileName = $"AniMan-backup-{DateTime.Today:yyyy-MM-dd}"
            };
            if (dlg.ShowDialog() != true) return;

            var result = await _viewModel.ExportAsync(dlg.FileName);

            if (result.IsSuccess)
            {
                await ShowMessageAsync(
                    LocalizationManager.Get("Settings_ExportSuccessTitle"),
                    LocalizationManager.Get("Settings_ExportSuccessContent"));
            }
            else
            {
                await ShowMessageAsync(
                    LocalizationManager.Get("Settings_ExportErrorTitle"),
                    ErrorText.For(result.Kind));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Export workflow failed");
        }
    }

    private async void OnImportClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var dlg = new OpenFileDialog
            {
                Title = LocalizationManager.Get("Settings_Import"),
                Filter = "AniMan Backup (*.AniMan)|*.AniMan"
            };
            if (dlg.ShowDialog() != true) return;

            var choice = await _dialogs.ChooseAsync(
                LocalizationManager.Get("Settings_ImportModeTitle"),
                LocalizationManager.Get("Settings_ImportModeContent"),
                LocalizationManager.Get("Settings_ImportModeMerge"),
                LocalizationManager.Get("Settings_ImportModeOverwrite"));
            var mode = choice switch
            {
                DialogChoice.First => ImportMode.Merge,
                DialogChoice.Second => ImportMode.Overwrite,
                _ => (ImportMode?)null
            };
            if (mode is null) return;
            if (mode == ImportMode.Overwrite && !await ConfirmReplaceAsync()) return;

            var result = await RunImportWithProgressAsync(dlg.FileName, mode.Value);

            if (!result.IsSuccess)
            {
                await ShowMessageAsync(
                    LocalizationManager.Get("Settings_ImportErrorTitle"),
                    ErrorText.For(result.Kind));
                return;
            }

            await ShowMessageAsync(
                LocalizationManager.Get("Settings_ImportRestartTitle"),
                BuildImportSummary(result.Value!));

            // Safely shut down, flush SQLite pools + Serilog, and launch the fresh instance.
            App.RequestRestart();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Import workflow failed");
        }
    }

    /// <summary>
    /// Runs the import behind the window-wide progress overlay. Progress callbacks arrive
    /// on the UI thread (Progress&lt;T&gt; captures it here), so they can update the overlay directly.
    /// </summary>
    private async Task<Core.Common.Result<ImportSummary>> RunImportWithProgressAsync(string filePath, ImportMode mode)
    {
        var stopwatch = Stopwatch.StartNew();
        _busy.Show(
            LocalizationManager.Get("Settings_ImportProgressTitle"),
            LocalizationManager.Get("Settings_ImportStageReading"));
        try
        {
            var progress = new Progress<ImportProgress>(p => _busy.Update(DescribeStage(p), p.Fraction));
            var result = await _viewModel.ImportAsync(filePath, mode, progress);

            var remaining = MinimumOverlayTime - stopwatch.Elapsed;
            if (result.IsSuccess && remaining > TimeSpan.Zero)
                await Task.Delay(remaining);

            return result;
        }
        finally
        {
            _busy.Hide();
        }
    }

    private static string DescribeStage(ImportProgress p) => p.Stage switch
    {
        ImportStage.Reading => LocalizationManager.Get("Settings_ImportStageReading"),
        ImportStage.Saving => string.Format(LocalizationManager.Get("Settings_ImportStageSaving"), p.Done, p.Total),
        _ => string.Format(LocalizationManager.Get("Settings_ImportStageCovers"), p.Done, p.Total)
    };

    private static string BuildImportSummary(ImportSummary summary)
    {
        var lines = new List<string>
        {
            string.Format(LocalizationManager.Get("Settings_ImportSummaryImported"), summary.Imported)
        };
        if (summary.Skipped > 0)
            lines.Add(string.Format(LocalizationManager.Get("Settings_ImportSummarySkipped"), summary.Skipped));
        if (summary.CoversFailed > 0)
        {
            lines.Add(string.Format(LocalizationManager.Get("Settings_ImportSummaryCoversFailed"),
                summary.CoversFailed, LocalizationManager.Get("Detail_RefreshData")));
        }

        lines.Add(string.Empty);
        lines.Add(LocalizationManager.Get("Settings_ImportRestartContent"));
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// "Replace" deletes the whole library, so it gets its own confirmation naming how much will go.
    /// An empty library has nothing to lose and is not asked about.
    /// </summary>
    private async Task<bool> ConfirmReplaceAsync()
    {
        var count = await _viewModel.CountLibraryItemsAsync();
        if (count == 0) return true;

        return await _dialogs.ConfirmAsync(
            LocalizationManager.Get("Settings_ImportReplaceConfirmTitle"),
            string.Format(LocalizationManager.Culture,
                LocalizationManager.Get("Settings_ImportReplaceConfirmContent"), count),
            LocalizationManager.Get("Settings_ImportReplaceConfirmButton"));
    }

    private Task ShowMessageAsync(string title, string content) => _dialogs.ShowMessageAsync(title, content);

    private async void OnEmptyTrashClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!await _dialogs.ConfirmAsync(
                    LocalizationManager.Get("Settings_EmptyTrashTitle"),
                    LocalizationManager.Get("Settings_EmptyTrashContent"),
                    LocalizationManager.Get("Settings_EmptyTrashConfirm")))
                return;

            var emptied = await _viewModel.EmptyTrashAsync();
            if (!emptied.IsSuccess)
                _snackbar.ShowFailure("Notify_EmptyTrashFailed", emptied.Kind);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Empty trash workflow failed");
            _snackbar.ShowFailure("Notify_EmptyTrashFailed", Core.Common.ErrorKind.Unexpected);
        }
    }

    private async void OnDeleteAllDataClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var word = ConfirmationWords.GetRandom();
            var content = new DeleteConfirmationContent(word);

            // The confirm button stays disabled until the shown word is typed exactly.
            var confirmed = await _dialogs.ConfirmAsync(
                LocalizationManager.Get("Settings_DeleteAllDataTitle"), content,
                LocalizationManager.Get("Settings_DeleteAllDataConfirm"),
                enableConfirm: setEnabled => content.ConfirmTextChanged += text =>
                    setEnabled(string.Equals(text, word, StringComparison.Ordinal)));
            if (!confirmed) return;

            // Called directly (not through a command) so the outcome is not lost: a failed
            // reset must never be reported as "all data deleted".
            var reset = await _viewModel.DeleteAllDataAsync();

            await _dialogs.ShowMessageAsync(
                LocalizationManager.Get(reset.IsSuccess
                    ? "Settings_DeleteAllDataSuccessTitle"
                    : "Settings_DeleteAllDataFailedTitle"),
                LocalizationManager.Get(reset.IsSuccess
                    ? "Settings_DeleteAllDataSuccessContent"
                    : "Settings_DeleteAllDataFailedContent"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Delete all data workflow failed");
        }
    }
}
