using System.Windows;
using System.Windows.Controls;
using AniMan.Localization;

namespace AniMan.Views.Settings;

public partial class DeleteConfirmationContent : UserControl
{
    public event Action<string>? ConfirmTextChanged;

    public bool DeleteRecoveryBackups => DeleteRecoveryBackupsCheckBox.IsChecked == true;

    public DeleteConfirmationContent(string word, int? recoveryBackupCount = null)
    {
        InitializeComponent();
        WordDisplay.Text = word;

        var label = recoveryBackupCount is > 0
            ? string.Format(LocalizationManager.Culture,
                LocalizationManager.Get("Settings_DeleteAllDataIncludeRecoveryCount"), recoveryBackupCount.Value)
            : LocalizationManager.Get("Settings_DeleteAllDataIncludeRecovery");
        DeleteRecoveryBackupsCheckBox.Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
    }

    private void OnTextChanged(object sender, TextChangedEventArgs e) =>
        ConfirmTextChanged?.Invoke(ConfirmTextBox.Text);
}
