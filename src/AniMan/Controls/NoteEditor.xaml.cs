using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AniMan.Core.Common;

namespace AniMan.Controls;

/// <summary>
/// A note box that shows the note formatted (<see cref="NoteMarkdownView"/>) and switches to the
/// raw Markdown text while it is being edited. Empty notes always show the editor (with its
/// placeholder). <see cref="EditFinished"/> fires when editing ends or a task box is ticked, so the
/// owner can save.
/// </summary>
public partial class NoteEditor : UserControl
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(nameof(Text), typeof(string), typeof(NoteEditor),
            new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                (d, _) => ((NoteEditor)d).OnTextChanged()));

    public static readonly DependencyProperty PlaceholderTextProperty =
        DependencyProperty.Register(nameof(PlaceholderText), typeof(string), typeof(NoteEditor),
            new PropertyMetadata(string.Empty));

    public static readonly RoutedEvent EditFinishedEvent =
        EventManager.RegisterRoutedEvent(nameof(EditFinished), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(NoteEditor));

    private bool _editing;

    public NoteEditor()
    {
        InitializeComponent();
        Editor.SetBinding(TextBox.TextProperty, new Binding(nameof(Text))
        {
            Source = this,
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
        });
        Editor.SetBinding(Wpf.Ui.Controls.TextBox.PlaceholderTextProperty, new Binding(nameof(PlaceholderText)) { Source = this });
        UpdateMode();
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public string PlaceholderText
    {
        get => (string)GetValue(PlaceholderTextProperty);
        set => SetValue(PlaceholderTextProperty, value);
    }

    public event RoutedEventHandler EditFinished
    {
        add => AddHandler(EditFinishedEvent, value);
        remove => RemoveHandler(EditFinishedEvent, value);
    }

    private void OnTextChanged()
    {
        if (_editing) return; // the editor is the source; render when editing ends
        Rendered.Markdown = Text ?? string.Empty;
        UpdateMode();
    }

    private void UpdateMode()
    {
        var reading = !_editing && !string.IsNullOrWhiteSpace(Text);
        Editor.Visibility = reading ? Visibility.Collapsed : Visibility.Visible;
        Viewer.Visibility = reading ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BeginEdit()
    {
        _editing = true;
        UpdateMode();
        // The editor was collapsed a moment ago; focus it once layout has caught up.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            Editor.Focus();
            Editor.CaretIndex = Editor.Text.Length;
        });
    }

    private void OnEditorGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => _editing = true;

    private void OnEditorLostFocus(object sender, RoutedEventArgs e)
    {
        _editing = false;
        Rendered.Markdown = Text ?? string.Empty;
        UpdateMode();
        RaiseEvent(new RoutedEventArgs(EditFinishedEvent, this));
    }

    private void OnEditorPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        // Esc leaves the editor and shows the formatted note.
        FocusManager.SetFocusedElement(FocusManager.GetFocusScope(Editor), null);
        Keyboard.ClearFocus();
        e.Handled = true;
    }

    private void OnViewerGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ReferenceEquals(e.NewFocus, Viewer))
            BeginEdit();
    }

    private void OnViewerMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (IsInteractive(e.OriginalSource as DependencyObject)) return; // a task box or a link
        BeginEdit();
        e.Handled = true;
    }

    private void OnTaskToggled(object? sender, NoteTaskToggledEventArgs e)
    {
        Text = NoteLists.SetTask(Text ?? string.Empty, e.Line, e.Done);
        RaiseEvent(new RoutedEventArgs(EditFinishedEvent, this));
    }

    private static bool IsInteractive(DependencyObject? element)
    {
        for (var current = element; current is not null; current = Parent(current))
        {
            if (current is Hyperlink or ButtonBase) return true;
            if (current is NoteEditor) return false;
        }
        return false;

        static DependencyObject? Parent(DependencyObject current) =>
            current is ContentElement content
                ? ContentOperations.GetParent(content) ?? LogicalTreeHelper.GetParent(content)
                : VisualTreeHelper.GetParent(current);
    }
}
