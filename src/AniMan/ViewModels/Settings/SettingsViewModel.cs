using System.Collections.ObjectModel;
using System.Globalization;
using System.Reflection;
using AniMan.Core.Common;
using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;
using AniMan.Localization;
using AniMan.Theming;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Wpf.Ui;

namespace AniMan.ViewModels.Settings;

public record StartupPageOption(string Key, string Display);

public partial class SettingsViewModel(
    ISettingsService settingsService,
    ITrackingService trackingService,
    IDataManagementService dataManagementService,
    IExportService exportService,
    ISnackbarService snackbar,
    ILogger<SettingsViewModel> logger) : ObservableObject
{
    private bool _initialized;
    private bool _restoringSelection;
    private LanguageOption? _savedLanguage;
    private StartupPageOption? _savedStartupPage;

    public event EventHandler? LanguageChangeRequiresRestart;

    // ── Appearance ────────────────────────────────────────────────────────────

    [ObservableProperty] private ThemeMode _selectedThemeMode = ThemeMode.System;
    public IReadOnlyList<LanguageOption> Languages => LocalizationManager.SupportedLanguages;
    [ObservableProperty] private LanguageOption? _selectedLanguage;

    // 10 telif-güvenli Windows/OFL fontları
    public IReadOnlyList<string> FontOptions { get; } =
    [
        "Segoe UI",
        "Segoe UI Variable",
        "Calibri",
        "Trebuchet MS",
        "Comic Sans MS",
        "Georgia",
        "Verdana",
        "Tahoma",
        "Arial",
        "Consolas"
    ];

    [ObservableProperty] private string _selectedFont = SettingDefaults.FontFamily;

    // ── Startup page ──────────────────────────────────────────────────────────

    public IReadOnlyList<StartupPageOption> StartupPageOptions { get; } =
    [
        new("Dashboard", LocalizationManager.Get("StartupPage_Dashboard")),
        new("Anime", LocalizationManager.Get("StartupPage_Anime")),
        new("Manga", LocalizationManager.Get("StartupPage_Manga")),
        new("Discover", LocalizationManager.Get("StartupPage_Discover"))
    ];

    [ObservableProperty] private StartupPageOption? _selectedStartupPageOption;

    // ── About ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Version shown in Settings, read from the MinVer-generated informational
    /// version so tagging a release is enough to update the UI. Untagged builds
    /// therefore show a pre-release suffix (e.g. "v0.2.3-alpha.0.4"), which is
    /// accurate — they are not the tagged release.
    /// </summary>
    public string AppVersion { get; } = ResolveAppVersion();

    private static string ResolveAppVersion()
    {
        var informational = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        if (string.IsNullOrWhiteSpace(informational))
            return "v0.0.0";

        // .NET appends "+{commit sha}" to the attribute; that is build metadata, not version.
        var metadata = informational.IndexOf('+', StringComparison.Ordinal);
        return "v" + (metadata >= 0 ? informational[..metadata] : informational);
    }

    // ── Trash ─────────────────────────────────────────────────────────────────

    [ObservableProperty] private ObservableCollection<LibraryItem> _trashItems = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsTrashEmpty), nameof(CanManageTrash))]
    private bool _isTrashLoading;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsTrashEmpty), nameof(CanManageTrash))]
    private string? _trashErrorMessage;
    [NotifyPropertyChangedFor(nameof(IsTrashEmpty), nameof(CanManageTrash))]
    [ObservableProperty] private bool _hasLoadedTrash;
    public bool CanManageTrash => HasLoadedTrash && !IsTrashLoading && TrashErrorMessage is null;
    public bool IsTrashEmpty => CanManageTrash && !HasTrashItems;
    [ObservableProperty] private DateTime? _trashImportProtectedUntil;

    public bool HasTrashItems => TrashItems.Count > 0;

    // ── Init ──────────────────────────────────────────────────────────────────

    public async Task InitializeAsync()
    {
        _initialized = false;
        try
        {
            var theme = await settingsService.GetThemeAsync();
            SelectedThemeMode = AppThemeManager.Parse(theme);

            var language = await settingsService.GetLanguageAsync();
            SelectedLanguage = Languages.FirstOrDefault(l => l.Code == language) ?? Languages[0];

            var startupKey = await settingsService.GetStartupPageAsync();
            SelectedStartupPageOption = StartupPageOptions.FirstOrDefault(
                o => string.Equals(o.Key, startupKey, StringComparison.OrdinalIgnoreCase)) ?? StartupPageOptions[0];

            _savedLanguage = SelectedLanguage;
            _savedStartupPage = SelectedStartupPageOption;
            SelectedFont = await settingsService.GetFontAsync();

            await RefreshLastBackupAsync();
            await LoadTrashAsync();
        }
        finally
        {
            _initialized = true;
        }
    }

    // ── Backup ────────────────────────────────────────────────────────────────

    /// <summary>"Last backup: …" under the export button, in the UI language and local time.</summary>
    [ObservableProperty] private string _lastBackupText = string.Empty;

    /// <summary>Re-reads the time of the last export (written by the export service on success).</summary>
    public async Task RefreshLastBackupAsync()
    {
        var stored = await settingsService.GetAsync(SettingKeys.LastBackupAt);
        LastBackupText = DateTime.TryParse(stored, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var at)
            ? string.Format(LocalizationManager.Culture, LocalizationManager.Get("Settings_LastBackup"),
                DateTime.SpecifyKind(at, DateTimeKind.Utc).ToLocalTime().ToString("g", LocalizationManager.Culture))
            : LocalizationManager.Get("Settings_LastBackupNever");
    }

    // ── Theme ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Only the theme buttons call this, so it runs on a click, never while the page is
    /// being filled. Clicking the theme already in use changes nothing (AM-069: the old
    /// check skipped it only before initialization, the wrong way round).
    /// </summary>
    [RelayCommand]
    private async Task SetThemeModeAsync(ThemeMode mode)
    {
        if (mode == SelectedThemeMode) return;

        SelectedThemeMode = mode;
        try
        {
            AppThemeManager.Apply(mode);
            await settingsService.SetThemeAsync(AppThemeManager.ToStored(mode));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to apply or save theme {Mode}", mode);
            snackbar.ShowFailure("Notify_ThemeSaveFailed", ErrorKind.LocalData);
        }
    }

    // Restore failed selections without starting another write.
    async partial void OnSelectedLanguageChanged(LanguageOption? value)
    {
        if (!_initialized || _restoringSelection || value is null) return;
        try
        {
            await settingsService.SetLanguageAsync(value.Code);
            _savedLanguage = value;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to save language setting");
            snackbar.ShowFailure("Notify_LanguageSaveFailed", ErrorKind.LocalData);
            if (SelectedLanguage == value)
            {
                _restoringSelection = true;
                try { SelectedLanguage = _savedLanguage; }
                finally { _restoringSelection = false; }
            }
            return;
        }

        if (SelectedLanguage == value)
            LanguageChangeRequiresRestart?.Invoke(this, EventArgs.Empty);
    }

    // ── Startup page ──────────────────────────────────────────────────────────

    async partial void OnSelectedStartupPageOptionChanged(StartupPageOption? value)
    {
        if (!_initialized || _restoringSelection || value is null) return;
        try
        {
            await settingsService.SetStartupPageAsync(value.Key);
            _savedStartupPage = value;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to save startup page setting");
            snackbar.ShowFailure("Notify_StartupPageSaveFailed", ErrorKind.LocalData);
            if (SelectedStartupPageOption == value)
            {
                _restoringSelection = true;
                try { SelectedStartupPageOption = _savedStartupPage; }
                finally { _restoringSelection = false; }
            }
        }
    }

    async partial void OnSelectedFontChanged(string value)
    {
        if (!_initialized) return;
        try
        {
            AppThemeManager.ApplyFont(value);
            await settingsService.SetFontAsync(value);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to save font setting");
            snackbar.ShowFailure("Notify_FontSaveFailed", ErrorKind.LocalData);
        }
    }

    // ── Backup / Restore ──────────────────────────────────────────────────────

    public async Task<Result> ExportAsync(
        string filePath, IProgress<ExportProgress>? progress = null, CancellationToken ct = default)
    {
        var result = await exportService.ExportAsync(filePath, progress, ct);
        if (result.IsSuccess)
            await RefreshLastBackupAsync();
        return result;
    }

    /// <summary>Every title a replace-import would delete: anime, manga and the trash.</summary>
    public Task<Result<int>> CountLibraryItemsAsync(CancellationToken ct = default) =>
        trackingService.CountAllItemsAsync(ct);

    public Task<Result<BackupReview>> InspectBackupAsync(
        string filePath, IProgress<ImportProgress>? progress = null, CancellationToken ct = default) =>
        exportService.InspectBackupAsync(filePath, progress, ct);

    public Task<Result<ImportSummary>> ImportAsync(
        string filePath, ImportMode mode, IProgress<ImportProgress>? progress = null, CancellationToken ct = default) =>
        exportService.ImportAsync(filePath, mode, progress, ct);

    public Task<Result<ImportSummary>> ImportAsync(
        BackupReview review, ImportMode mode, IProgress<ImportProgress>? progress = null,
        IReadOnlyDictionary<MediaKey, MergeConflictAction>? conflictResolutions = null,
        CancellationToken ct = default) =>
        exportService.ImportAsync(review, mode, progress, conflictResolutions, ct);

    public Task<MergeImportResult> RunSafeMergeImportAsync(
        string filePath,
        Func<string, CancellationToken, Task<Result<BackupReview>>> inspectBackup,
        IMergeImportPrompts prompts,
        Func<BackupReview, IReadOnlyDictionary<MediaKey, MergeConflictAction>?, CancellationToken, Task<Result<ImportSummary>>> runMerge,
        CancellationToken ct = default) =>
        MergeImportWorkflow.ExecuteAsync(filePath, inspectBackup, exportService, prompts, runMerge, ct);

    public Task<ReplaceImportResult> RunSafeReplaceImportAsync(
        string filePath,
        Func<string, CancellationToken, Task<Result<BackupReview>>> inspectBackup,
        IReplaceImportPrompts prompts,
        IMergeImportPrompts mergePrompts,
        Func<BackupReview, ImportMode, IReadOnlyDictionary<MediaKey, MergeConflictAction>?, CancellationToken, Task<Result<ImportSummary>>> runImport,
        CancellationToken ct = default) =>
        ReplaceImportWorkflow.ExecuteAsync(filePath, inspectBackup, exportService, trackingService, prompts, mergePrompts, runImport, ct);

    // ── Trash management ─────────────────────────────────────────────────────

    [RelayCommand]
    private async Task LoadTrashAsync()
    {
        if (IsTrashLoading) return;
        IsTrashLoading = true;
        TrashErrorMessage = null;
        try
        {
            var hold = await settingsService.GetAsync(SettingKeys.TrashImportProtectedUntil);
            TrashImportProtectedUntil = DateTime.TryParse(
                hold, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? DateTime.SpecifyKind(parsed, DateTimeKind.Utc)
                : null;

            var result = await trackingService.GetTrashAsync();
            if (!result.IsSuccess)
            {
                TrashErrorMessage = ErrorText.For(result.Kind);
                return;
            }

            TrashItems = new ObservableCollection<LibraryItem>(result.Value!);
            HasLoadedTrash = true;
        }
        finally { IsTrashLoading = false; }
    }

    /// <summary>Raised when restoring an item from the trash fails; the page tells the user why.</summary>
    public event EventHandler<ErrorKind>? RestoreFailed;

    [RelayCommand]
    private async Task RestoreItemAsync(LibraryItem item)
    {
        var result = await trackingService.RestoreFromTrashAsync(item.Id);
        if (result.IsSuccess)
        {
            TrashItems.Remove(item);
            OnPropertyChanged(nameof(HasTrashItems));
            OnPropertyChanged(nameof(IsTrashEmpty));
        }
        else
        {
            RestoreFailed?.Invoke(this, result.Kind);
        }
    }

    public async Task<Result> EmptyTrashAsync()
    {
        var result = await trackingService.EmptyTrashAsync();
        if (result.IsSuccess)
        {
            TrashErrorMessage = null;
            HasLoadedTrash = true;
            TrashItems.Clear();
            TrashImportProtectedUntil = null;
            OnPropertyChanged(nameof(HasTrashItems));
            OnPropertyChanged(nameof(IsTrashEmpty));
        }
        return result;
    }

    partial void OnTrashItemsChanged(ObservableCollection<LibraryItem> value) =>
        OnPropertyChanged(nameof(HasTrashItems));

    // ── Data reset ────────────────────────────────────────────────────

    public Task<Result<int>> CountRecoveryBackupsAsync(CancellationToken ct = default) =>
        dataManagementService.CountRecoveryBackupsAsync(ct);

    public async Task<Result<ResetReport>> DeleteAllDataAsync(
        bool deleteRecoveryBackups = false, CancellationToken ct = default)
    {
        var result = await dataManagementService.ResetAllDataAsync(new ResetOptions(deleteRecoveryBackups), ct);
        if (result.IsSuccess)
        {
            TrashErrorMessage = null;
            HasLoadedTrash = true;
            TrashItems.Clear();
            TrashImportProtectedUntil = null;
            OnPropertyChanged(nameof(HasTrashItems));
            OnPropertyChanged(nameof(IsTrashEmpty));
        }
        await RefreshLastBackupAsync(); // the reset clears the stored backup time
        return result;
    }
}
