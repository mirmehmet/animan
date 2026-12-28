using AniMan.Core.Interfaces;
using AniMan.Core.Common;
using AniMan.Localization;
using Serilog;
using Wpf.Ui;

namespace AniMan.ViewModels;

/// <summary>
/// Saves a UI preference and tells the user if it cannot be remembered.
/// </summary>
internal static class SettingWriter
{
    public static async void SaveInBackground(this ISettingsService settings, string key, string value,
        ISnackbarService snackbar, string failureTitle)
    {
        try
        {
            await settings.SetAsync(key, value);
        }
        catch (Exception ex)
        {
            Log.ForContext(typeof(SettingWriter)).Warning(ex, "Could not save setting {Key}", key);
            snackbar.ShowFailure(failureTitle, ErrorKind.LocalData);
        }
    }
}
