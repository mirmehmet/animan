using System.Windows.Controls;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Interfaces;
using AniMan.Localization;

namespace AniMan.Views.Settings;

public partial class MergeConflictDialogContent : UserControl
{
    private readonly List<MergeConflictRow> _rows;

    public MergeConflictDialogContent(IReadOnlyList<MergeConflict> conflicts)
    {
        InitializeComponent();

        var options = new List<MergeActionOption>
        {
            new(MergeConflictAction.KeepLocalInTrash, LocalizationManager.Get("Settings_MergeConflictActionKeep")),
            new(MergeConflictAction.RestoreLocal, LocalizationManager.Get("Settings_MergeConflictActionRestore")),
            new(MergeConflictAction.UseBackup, LocalizationManager.Get("Settings_MergeConflictActionUseBackup"))
        };

        _rows = conflicts.Select(c => new MergeConflictRow(c, options)).ToList();
        ConflictList.ItemsSource = _rows;
    }

    public IReadOnlyDictionary<MediaKey, MergeConflictAction> GetSelections() =>
        _rows.ToDictionary(r => r.Key, r => r.SelectedOption.Action);

    public sealed record MergeActionOption(MergeConflictAction Action, string Label);

    private sealed class MergeConflictRow
    {
        public MediaKey Key { get; }
        public string Header { get; }
        public string LocalSummary { get; }
        public string BackupSummary { get; }
        public IReadOnlyList<MergeActionOption> Options { get; }
        public MergeActionOption SelectedOption { get; set; }

        public MergeConflictRow(MergeConflict conflict, IReadOnlyList<MergeActionOption> options)
        {
            Key = conflict.Key;
            var mediaLabel = LocalizationManager.Get(
                conflict.Key.MediaType == MediaType.Manga ? "Nav_Manga" : "Nav_Anime");
            Header = $"{conflict.Title} ({mediaLabel})";

            var isManga = conflict.Key.MediaType == MediaType.Manga;
            LocalSummary = FormatCopy(
                isManga ? "Settings_MergeConflictLocalManga" : "Settings_MergeConflictLocalAnime",
                conflict.Local);
            BackupSummary = FormatCopy(
                isManga ? "Settings_MergeConflictBackupManga" : "Settings_MergeConflictBackupAnime",
                conflict.Backup);

            Options = options;
            SelectedOption = options[0]; // Default: KeepLocalInTrash
        }

        private static string FormatCopy(string baseKey, MergeConflictCopy copy)
        {
            var culture = LocalizationManager.Culture;
            var text = string.Format(culture, LocalizationManager.Get(baseKey), copy.ProgressCount, copy.NoteCount);

            if (copy.Rating.HasValue)
            {
                text += string.Format(culture,
                    LocalizationManager.Get("Settings_MergeConflictRatingPart"), copy.Rating.Value);
            }

            if (copy.UpdatedAtUtc != default)
            {
                var localDate = DateTime.SpecifyKind(copy.UpdatedAtUtc, DateTimeKind.Utc)
                    .ToLocalTime().ToString("d", culture);
                text += string.Format(culture,
                    LocalizationManager.Get("Settings_MergeConflictUpdatedPart"), localDate);
            }

            return text;
        }
    }
}
