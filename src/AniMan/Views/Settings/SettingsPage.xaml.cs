using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using AniMan.Core.Common;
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
    private bool _backupOpInProgress;

    /// <summary>A very fast import would only flash the overlay; keep it up long enough to read.</summary>
    private static readonly TimeSpan MinimumOverlayTime = TimeSpan.FromMilliseconds(700);
    private const int MaxDisplayedBackupErrors = 5;
    private static string BackupFileFilter =>
        $"{LocalizationManager.Get("Settings_BackupFileType")} (*.AniMan)|*.AniMan";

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
        if (_backupOpInProgress) return;
        _backupOpInProgress = true;
        try
        {
            var dlg = new SaveFileDialog
            {
                Title = LocalizationManager.Get("Settings_Export"),
                Filter = BackupFileFilter,
                DefaultExt = ".AniMan",
                AddExtension = true,
                FileName = $"AniMan-backup-{DateTime.Today:yyyy-MM-dd}"
            };
            if (dlg.ShowDialog() != true) return;

            var result = await RunExportWithProgressAsync(dlg.FileName);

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
        finally
        {
            _backupOpInProgress = false;
        }
    }

    private async void OnImportClicked(object sender, RoutedEventArgs e)
    {
        if (_backupOpInProgress) return;
        _backupOpInProgress = true;
        try
        {
            var dlg = new OpenFileDialog
            {
                Title = LocalizationManager.Get("Settings_Import"),
                Filter = BackupFileFilter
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

            ImportSummary? summary;
            if (mode == ImportMode.Overwrite)
            {
                var outcome = await _viewModel.RunSafeReplaceImportAsync(
                    dlg.FileName,
                    InspectBackupWithProgressAsync,
                    new ReplacePrompts(this),
                    new MergePrompts(this),
                    (review, chosenMode, resolutions, ct) => RunImportWithProgressAsync(
                        progress => _viewModel.ImportAsync(review, chosenMode, progress, resolutions, ct)));

                if (outcome.Outcome == ReplaceImportOutcome.Cancelled)
                    return;

                if (outcome.Outcome == ReplaceImportOutcome.Failed)
                {
                    var message = outcome.InvalidReview is { HasErrors: true } invalidReview
                        ? BuildAllInvalidBackupMessage(invalidReview)
                        : ErrorText.For(outcome.ErrorKind);
                    await ShowMessageAsync(LocalizationManager.Get("Settings_ImportErrorTitle"), message);
                    return;
                }

                summary = outcome.Summary!;
            }
            else
            {
                var outcome = await _viewModel.RunSafeMergeImportAsync(
                    dlg.FileName,
                    InspectBackupWithProgressAsync,
                    new MergePrompts(this),
                    (review, resolutions, ct) => RunImportWithProgressAsync(
                        progress => _viewModel.ImportAsync(review, ImportMode.Merge, progress, resolutions, ct)));

                if (outcome.Outcome == MergeImportOutcome.Cancelled)
                    return;

                if (outcome.Outcome == MergeImportOutcome.Failed)
                {
                    var message = outcome.InvalidReview is { HasErrors: true } invalidReview
                        ? BuildAllInvalidBackupMessage(invalidReview)
                        : ErrorText.For(outcome.ErrorKind);
                    await ShowMessageAsync(LocalizationManager.Get("Settings_ImportErrorTitle"), message);
                    return;
                }

                summary = outcome.Summary!;
            }

            await ShowMessageAsync(
                LocalizationManager.Get("Settings_ImportRestartTitle"),
                BuildImportSummary(summary));

            // Safely shut down, flush SQLite pools + Serilog, and launch the fresh instance.
            App.RequestRestart();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Import workflow failed");
        }
        finally
        {
            _backupOpInProgress = false;
        }
    }

    private async Task<Result> RunExportWithProgressAsync(string filePath)
    {
        var stopwatch = Stopwatch.StartNew();
        _busy.Show(
            LocalizationManager.Get("Settings_ExportProgressTitle"),
            string.Empty);
        try
        {
            var progress = new Progress<ExportProgress>(p => _busy.Update(DescribeExportStage(p), p.Fraction));
            var result = await _viewModel.ExportAsync(filePath, progress);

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

    private async Task<Result<BackupReview>> InspectBackupWithProgressAsync(string filePath, CancellationToken ct)
    {
        _busy.Show(
            LocalizationManager.Get("Settings_ImportProgressTitle"),
            LocalizationManager.Get("Settings_ImportStageReading"));
        try
        {
            var progress = new Progress<ImportProgress>(p => _busy.Update(DescribeStage(p), p.Fraction));
            return await _viewModel.InspectBackupAsync(filePath, progress, ct);
        }
        finally
        {
            _busy.Hide();
        }
    }

    private static string DescribeExportStage(ExportProgress p) => p.Stage switch
    {
        ExportStage.Writing => string.Format(LocalizationManager.Culture, LocalizationManager.Get("Settings_ExportStageWriting"), p.Done, p.Total),
        _ => LocalizationManager.Get("Settings_ExportStageVerifying")
    };

    /// <summary>
    /// Runs the import behind the window-wide progress overlay. Progress callbacks arrive
    /// on the UI thread (Progress&lt;T&gt; captures it here), so they can update the overlay directly.
    /// </summary>
    private async Task<Result<ImportSummary>> RunImportWithProgressAsync(
        Func<IProgress<ImportProgress>, Task<Result<ImportSummary>>> execute)
    {
        var stopwatch = Stopwatch.StartNew();
        _busy.Show(
            LocalizationManager.Get("Settings_ImportProgressTitle"),
            LocalizationManager.Get("Settings_ImportStageReading"));
        try
        {
            var progress = new Progress<ImportProgress>(p => _busy.Update(DescribeStage(p), p.Fraction));
            var result = await execute(progress);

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
        ImportStage.Saving => string.Format(LocalizationManager.Culture, LocalizationManager.Get("Settings_ImportStageSaving"), p.Done, p.Total),
        _ => string.Format(LocalizationManager.Culture, LocalizationManager.Get("Settings_ImportStageCovers"), p.Done, p.Total)
    };

    private static string BuildImportSummary(ImportSummary summary)
    {
        var lines = new List<string>
        {
            string.Format(LocalizationManager.Culture, LocalizationManager.Get("Settings_ImportSummaryImported"), summary.Imported)
        };
        if (summary.Restored > 0)
            lines.Add(string.Format(LocalizationManager.Culture, LocalizationManager.Get("Settings_ImportSummaryRestored"), summary.Restored));
        if (summary.Skipped > 0)
            lines.Add(string.Format(LocalizationManager.Culture, LocalizationManager.Get("Settings_ImportSummarySkipped"), summary.Skipped));
        if (summary.CoversFailed > 0)
        {
            lines.Add(string.Format(LocalizationManager.Culture, LocalizationManager.Get("Settings_ImportSummaryCoversFailed"),
                summary.CoversFailed, LocalizationManager.Get("Detail_RefreshData")));
        }

        lines.Add(string.Empty);
        lines.Add(LocalizationManager.Get("Settings_ImportRestartContent"));
        return string.Join(Environment.NewLine, lines);
    }

    private sealed class MergePrompts(SettingsPage page) : IMergeImportPrompts
    {
        public async Task<IReadOnlyDictionary<MediaKey, MergeConflictAction>?> ResolveConflictsAsync(
            IReadOnlyList<MergeConflict> conflicts)
        {
            var content = new MergeConflictDialogContent(conflicts);
            var confirmed = await page._dialogs.ConfirmAsync(
                LocalizationManager.Get("Settings_MergeConflictTitle"),
                content,
                LocalizationManager.Get("Settings_MergeConflictApplyButton"));
            return confirmed ? content.GetSelections() : null;
        }
    }

    private sealed class ReplacePrompts(SettingsPage page) : IReplaceImportPrompts
    {
        public Task<bool> OfferMergeForMixedBackupAsync(BackupReview review) =>
            page._dialogs.ConfirmAsync(
                LocalizationManager.Get("Settings_ImportMixedTitle"),
                BuildMixedBackupMessage(review),
                LocalizationManager.Get("Settings_ImportMixedMergeButton"));

        public Task<bool> ConfirmReplaceAsync(int localItemCount, BackupReview review) =>
            page._dialogs.ConfirmAsync(
                LocalizationManager.Get("Settings_ImportReplaceConfirmTitle"),
                BuildReplaceConfirmMessage(localItemCount, review),
                LocalizationManager.Get("Settings_ImportReplaceConfirmButton"));
    }

    private static string BuildReplaceConfirmMessage(int localItemCount, BackupReview review)
    {
        var body = localItemCount > 0
            ? string.Format(LocalizationManager.Culture,
                LocalizationManager.Get("Settings_ImportReplaceConfirmContent"), localItemCount, review.ValidCount)
            : string.Format(LocalizationManager.Culture,
                LocalizationManager.Get("Settings_ImportReplaceEmptyLibraryContent"), review.ValidCount);

        if (review.DuplicateCount > 0)
        {
            body += Environment.NewLine + Environment.NewLine + string.Format(LocalizationManager.Culture,
                LocalizationManager.Get("Settings_ImportDuplicateNotice"), review.DuplicateCount);
        }

        return body;
    }

    private static string BuildMixedBackupMessage(BackupReview review) =>
        string.Format(LocalizationManager.Culture,
            LocalizationManager.Get("Settings_ImportMixedContent"), review.ValidCount, review.Errors.Count)
        + Environment.NewLine + Environment.NewLine
        + BuildErrorDetails(review.Errors);

    private static string BuildAllInvalidBackupMessage(BackupReview review) =>
        string.Format(LocalizationManager.Culture,
            LocalizationManager.Get("Settings_ImportAllInvalidContent"), review.Errors.Count)
        + Environment.NewLine + Environment.NewLine
        + BuildErrorDetails(review.Errors);

    private static string BuildErrorDetails(IReadOnlyList<BackupRowError> errors)
    {
        var lines = new List<string>();
        foreach (var error in errors.Take(MaxDisplayedBackupErrors))
        {
            var field = ReplaceImportWorkflow.FormatErrorField(error.Field);
            lines.Add(field is not null
                ? string.Format(LocalizationManager.Culture, LocalizationManager.Get("Settings_ImportErrorRowField"), error.Row, field)
                : string.Format(LocalizationManager.Culture, LocalizationManager.Get("Settings_ImportErrorRowGeneric"), error.Row));
        }

        var remaining = errors.Count - MaxDisplayedBackupErrors;
        if (remaining > 0)
        {
            lines.Add(string.Format(LocalizationManager.Culture,
                LocalizationManager.Get("Settings_ImportErrorMore"), remaining));
        }

        return string.Join(Environment.NewLine, lines);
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
            var backupCountResult = await _viewModel.CountRecoveryBackupsAsync();
            var backupCount = backupCountResult.IsSuccess ? backupCountResult.Value : (int?)null;

            var word = ConfirmationWords.GetRandom();
            var content = new DeleteConfirmationContent(word, backupCount);

            // The confirm button stays disabled until the shown word is typed exactly.
            var confirmed = await _dialogs.ConfirmAsync(
                LocalizationManager.Get("Settings_DeleteAllDataTitle"), content,
                LocalizationManager.Get("Settings_DeleteAllDataConfirm"),
                enableConfirm: setEnabled => content.ConfirmTextChanged += text =>
                    setEnabled(string.Equals(text, word, StringComparison.Ordinal)));
            if (!confirmed) return;

            // Called directly (not through a command) so the outcome is not lost: a failed
            // or partial reset must never be reported as "all data deleted".
            var reset = await _viewModel.DeleteAllDataAsync(content.DeleteRecoveryBackups);

            if (!reset.IsSuccess)
            {
                await _dialogs.ShowMessageAsync(
                    LocalizationManager.Get("Settings_DeleteAllDataFailedTitle"),
                    LocalizationManager.Get("Settings_DeleteAllDataFailedContent"));
                return;
            }

            var report = reset.Value!;
            var title = LocalizationManager.Get(report.HasPartialFailures
                ? "Settings_DeleteAllDataPartialTitle"
                : "Settings_DeleteAllDataSuccessTitle");
            await _dialogs.ShowMessageAsync(title, BuildDeleteAllDataResultMessage(report));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Delete all data workflow failed");
        }
    }

    private static string BuildDeleteAllDataResultMessage(ResetReport report)
    {
        var culture = LocalizationManager.Culture;
        var lines = new List<string>
        {
            LocalizationManager.Get("Settings_DeleteAllDataResultCore")
        };

        if (report.CoversFailed > 0)
        {
            lines.Add(string.Format(culture,
                LocalizationManager.Get("Settings_DeleteAllDataResultCoversFailed"), report.CoversFailed));
        }

        if (report.RecoveryBackupsRequested)
        {
            if (report.RecoveryBackupsFailed > 0)
            {
                lines.Add(string.Format(culture,
                    LocalizationManager.Get("Settings_DeleteAllDataResultRecoveryPartial"),
                    report.RecoveryBackupsDeleted, report.RecoveryBackupsFailed));
            }
            else if (report.RecoveryBackupsDeleted > 0)
            {
                lines.Add(string.Format(culture,
                    LocalizationManager.Get("Settings_DeleteAllDataResultRecoveryDeleted"),
                    report.RecoveryBackupsDeleted));
            }

            lines.Add(LocalizationManager.Get("Settings_DeleteAllDataResultKeptDefault"));
        }
        else if (report.RecoveryBackupsKept > 0)
        {
            lines.Add(string.Format(culture,
                LocalizationManager.Get("Settings_DeleteAllDataResultKeptWithRecovery"), report.RecoveryBackupsKept));
        }
        else
        {
            lines.Add(LocalizationManager.Get("Settings_DeleteAllDataResultKeptDefault"));
        }

        return string.Join(Environment.NewLine + Environment.NewLine, lines);
    }
}
