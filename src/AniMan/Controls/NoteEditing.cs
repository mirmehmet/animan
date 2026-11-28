using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AniMan.Core.Common;

namespace AniMan.Controls;

/// <summary>
/// Markdown-style list typing for multi-line note boxes (see <see cref="NoteLists"/>): Enter continues
/// a list, Tab / Shift+Tab indent and outdent. Shift+Enter still inserts a plain line break. Edits go through <see cref="TextBox.SelectedText"/>,
/// so Ctrl+Z undoes them like normal typing.
/// </summary>
public static class NoteEditing
{
    public static readonly DependencyProperty ListContinuationProperty =
        DependencyProperty.RegisterAttached(
            "ListContinuation", typeof(bool), typeof(NoteEditing),
            new PropertyMetadata(false, OnListContinuationChanged));

    public static bool GetListContinuation(DependencyObject element) =>
        (bool)element.GetValue(ListContinuationProperty);

    public static void SetListContinuation(DependencyObject element, bool value) =>
        element.SetValue(ListContinuationProperty, value);

    private static void OnListContinuationChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox textBox) return;
        textBox.PreviewKeyDown -= OnPreviewKeyDown;
        if (e.NewValue is true)
            textBox.PreviewKeyDown += OnPreviewKeyDown;
    }

    private static void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var textBox = (TextBox)sender;
        if (!textBox.AcceptsReturn || textBox.IsReadOnly) return;

        TextEdit? edit = (e.Key, Keyboard.Modifiers) switch
        {
            (Key.Enter, ModifierKeys.None) when textBox.SelectionLength == 0 =>
                NoteLists.ContinueOnEnter(textBox.Text, textBox.CaretIndex, Environment.NewLine),
            (Key.Tab, ModifierKeys.None) =>
                NoteLists.Indent(textBox.Text, textBox.SelectionStart, textBox.SelectionLength, outdent: false),
            (Key.Tab, ModifierKeys.Shift) =>
                NoteLists.Indent(textBox.Text, textBox.SelectionStart, textBox.SelectionLength, outdent: true),
            _ => null,
        };
        if (edit is not { } change) return;

        if (change.Length > 0 || change.Text.Length > 0)
        {
            textBox.Select(change.Start, change.Length);
            textBox.SelectedText = change.Text;
        }
        textBox.Select(change.SelectionStart, change.SelectionLength);
        e.Handled = true;
    }
}
