using System.Windows;
using AniMan.Localization;
using Wpf.Ui;
using Wpf.Ui.Controls;
using SWC = System.Windows.Controls;

namespace AniMan.Views.Dialogs;

/// <summary>The answer to a two-option question (<see cref="IAppDialogs.ChooseAsync"/>).</summary>
public enum DialogChoice { None, First, Second }

/// <summary>
/// The app's dialogs, built in one place (AM-096): every page used to assemble its own
/// <see cref="ContentDialog"/>. Text content is wrapped so long (Turkish) lines are not cut off.
/// </summary>
public interface IAppDialogs
{
    /// <summary>A message with an OK button.</summary>
    Task ShowMessageAsync(string title, string message);

    /// <summary>
    /// Asks to go ahead; true when <paramref name="confirmText"/> was pressed.
    /// <paramref name="content"/> is text or any element (an editor, a picker).
    /// </summary>
    /// <param name="cancelText">The other button; "Cancel" when null.</param>
    /// <param name="enableConfirm">
    /// When given, the confirm button starts disabled and the callback receives a setter to
    /// enable it (e.g. once the user has typed a confirmation word).
    /// </param>
    Task<bool> ConfirmAsync(string title, object content, string confirmText,
        string? cancelText = null, Action<Action<bool>>? enableConfirm = null);

    /// <summary>Two options and Cancel.</summary>
    Task<DialogChoice> ChooseAsync(string title, string message, string firstText, string secondText);
}

public sealed class AppDialogs(IContentDialogService dialogService) : IAppDialogs
{
    public async Task ShowMessageAsync(string title, string message) =>
        await dialogService.ShowAsync(new ContentDialog
        {
            Title = title,
            Content = Wrap(message),
            CloseButtonText = LocalizationManager.Get("Common_Ok")
        }, CancellationToken.None);

    public async Task<bool> ConfirmAsync(string title, object content, string confirmText,
        string? cancelText = null, Action<Action<bool>>? enableConfirm = null)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = Wrap(content),
            PrimaryButtonText = confirmText,
            CloseButtonText = cancelText ?? LocalizationManager.Get("Common_Cancel")
        };
        if (enableConfirm is not null)
        {
            dialog.IsPrimaryButtonEnabled = false;
            enableConfirm(enabled => dialog.IsPrimaryButtonEnabled = enabled);
        }

        return await dialogService.ShowAsync(dialog, CancellationToken.None) == ContentDialogResult.Primary;
    }

    public async Task<DialogChoice> ChooseAsync(string title, string message, string firstText, string secondText)
    {
        var result = await dialogService.ShowAsync(new ContentDialog
        {
            Title = title,
            Content = Wrap(message),
            PrimaryButtonText = firstText,
            SecondaryButtonText = secondText,
            CloseButtonText = LocalizationManager.Get("Common_Cancel")
        }, CancellationToken.None);

        return result switch
        {
            ContentDialogResult.Primary => DialogChoice.First,
            ContentDialogResult.Secondary => DialogChoice.Second,
            _ => DialogChoice.None
        };
    }

    // A bare string renders on one line and long lines get cut off.
    private static object Wrap(object content) =>
        content is string text ? new SWC.TextBlock { Text = text, TextWrapping = TextWrapping.Wrap } : content;
}
