using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using AniMan.Core.Common;
using AniMan.Navigation;

namespace AniMan.Controls;

/// <summary>A task box in a rendered note was ticked or cleared.</summary>
public sealed class NoteTaskToggledEventArgs(int line, bool done) : EventArgs
{
    /// <summary>0-based source line of the item.</summary>
    public int Line { get; } = line;
    public bool Done { get; } = done;
}

/// <summary>
/// Shows a note as formatted text (see <see cref="NoteMarkdown"/>). Task boxes can be ticked
/// (<see cref="TaskToggled"/>) and links open in the browser; everything else is read-only.
/// </summary>
public sealed class NoteMarkdownView : StackPanel
{
    private static readonly string[] Bullets = ["•", "◦", "▪"];
    private const double ListIndent = 18;

    public static readonly DependencyProperty MarkdownProperty =
        DependencyProperty.Register(nameof(Markdown), typeof(string), typeof(NoteMarkdownView),
            new PropertyMetadata(string.Empty, (d, _) => ((NoteMarkdownView)d).Render()));

    public string Markdown
    {
        get => (string)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public event EventHandler<NoteTaskToggledEventArgs>? TaskToggled;

    private void Render()
    {
        Children.Clear();
        var previousBlank = true; // no gap above the first block
        foreach (var block in NoteMarkdown.Parse(Markdown))
        {
            if (block.Kind == NoteBlockKind.Blank)
            {
                if (!previousBlank) Children.Add(new Border { Height = 8 });
                previousBlank = true;
                continue;
            }

            Children.Add(block.Kind switch
            {
                NoteBlockKind.Heading => Heading(block, previousBlank),
                NoteBlockKind.ListItem => ListItem(block),
                NoteBlockKind.Quote => Quote(block),
                NoteBlockKind.Rule => Rule(),
                _ => Text(block.Inlines),
            });
            previousBlank = false;
        }
    }

    private static TextBlock Heading(NoteBlock block, bool atTop)
    {
        var text = Text(block.Inlines);
        text.FontWeight = FontWeights.SemiBold;
        text.FontSize = block.Level switch { 1 => 20, 2 => 17, _ => 15 };
        text.Margin = new Thickness(0, atTop ? 0 : 6, 0, 2);
        return text;
    }

    private Grid ListItem(NoteBlock block)
    {
        var grid = new Grid { Margin = new Thickness(block.Level * ListIndent, 1, 0, 1) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        FrameworkElement marker;
        var text = Text(block.Inlines);
        if (block.Task is { } done)
        {
            var box = new CheckBox
            {
                IsChecked = done,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Focusable = false,
            };
            var line = block.Line;
            box.Click += (_, _) => TaskToggled?.Invoke(this, new NoteTaskToggledEventArgs(line, box.IsChecked == true));
            marker = box;
            text.VerticalAlignment = VerticalAlignment.Center;
            if (done)
            {
                text.TextDecorations = TextDecorations.Strikethrough;
                text.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            }
        }
        else
        {
            var glyph = block.Marker == "•" ? Bullets[block.Level % Bullets.Length] : block.Marker;
            marker = new TextBlock
            {
                Text = glyph,
                MinWidth = 14,
                Margin = new Thickness(0, 0, 6, 0),
                TextAlignment = TextAlignment.Right,
            };
            marker.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        }

        Grid.SetColumn(text, 1);
        grid.Children.Add(marker);
        grid.Children.Add(text);
        return grid;
    }

    private static Border Quote(NoteBlock block)
    {
        var text = Text(block.Inlines);
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        var border = new Border
        {
            BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(10, 1, 0, 1),
            Margin = new Thickness(0, 1, 0, 1),
            Child = text,
        };
        border.SetResourceReference(Border.BorderBrushProperty, "BrandAccentBrush");
        return border;
    }

    private static Border Rule()
    {
        var rule = new Border { Height = 1, Margin = new Thickness(0, 8, 0, 8) };
        rule.SetResourceReference(Border.BackgroundProperty, "DividerStrokeColorDefaultBrush");
        return rule;
    }

    private static TextBlock Text(IReadOnlyList<NoteInline> inlines)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
        foreach (var inline in inlines)
            text.Inlines.Add(ToInline(inline));
        return text;
    }

    private static Inline ToInline(NoteInline inline)
    {
        var run = new Run(inline.Text);
        if (inline.Style.HasFlag(NoteInlineStyle.Bold)) run.FontWeight = FontWeights.SemiBold;
        if (inline.Style.HasFlag(NoteInlineStyle.Italic)) run.FontStyle = FontStyles.Italic;
        if (inline.Style.HasFlag(NoteInlineStyle.Strike)) run.TextDecorations = TextDecorations.Strikethrough;
        if (inline.Style.HasFlag(NoteInlineStyle.Code))
        {
            run.FontFamily = new FontFamily("Cascadia Mono, Consolas");
            run.SetResourceReference(TextElement.BackgroundProperty, "SubtleFillColorSecondaryBrush");
        }

        if (inline.Url is not { } url || !HttpUrlGuard.IsLaunchableWebUrl(url, false, out _)) return run;

        var link = new Hyperlink(run) { ToolTip = url };
        link.SetResourceReference(TextElement.ForegroundProperty, "BrandAccentBrush");
        link.Click += (_, _) => SafeBrowserLauncher.TryOpen(url);
        return link;
    }
}
