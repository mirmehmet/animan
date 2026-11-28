using System.Text;
using System.Text.RegularExpressions;

namespace AniMan.Core.Common;

public enum NoteBlockKind { Paragraph, Heading, ListItem, Quote, Rule, Blank }

[Flags]
public enum NoteInlineStyle { None = 0, Bold = 1, Italic = 2, Strike = 4, Code = 8 }

/// <summary>A run of note text with one style; <see cref="Url"/> is set for links.</summary>
public sealed record NoteInline(string Text, NoteInlineStyle Style = NoteInlineStyle.None, string? Url = null);

/// <summary>
/// One line of a note. <see cref="Level"/> is the heading level (1–3) or the list depth (0 = top);
/// <see cref="Marker"/> is "•" or the item number ("3."); <see cref="Task"/> is set for "- [ ]" items;
/// <see cref="Line"/> is the 0-based source line, so a ticked box can be written back.
/// </summary>
public sealed record NoteBlock(
    NoteBlockKind Kind,
    IReadOnlyList<NoteInline> Inlines,
    int Line,
    int Level = 0,
    string? Marker = null,
    bool? Task = null);

/// <summary>
/// The small Markdown subset notes are shown with: # headings, lists (bullets, numbers, task boxes,
/// nesting by indentation), &gt; quotes, --- rules, **bold**, *italic*, ~~strike~~, `code`,
/// [links](https://…) and bare https:// links. Every line break is kept, as people type notes
/// line by line. Anything else shows as plain text.
/// </summary>
public static partial class NoteMarkdown
{
    private const int MaxListDepth = 6;

    [GeneratedRegex(@"^\s{0,3}(?<marks>#{1,6})\s+(?<text>.*?)\s*#*\s*$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^\s{0,3}(?:(?:-\s*){3,}|(?:\*\s*){3,}|(?:_\s*){3,})$")]
    private static partial Regex Rule();

    [GeneratedRegex(@"^\s*>\s?(?<text>.*)$")]
    private static partial Regex Quote();

    public static IReadOnlyList<NoteBlock> Parse(string? text)
    {
        var blocks = new List<NoteBlock>();
        if (string.IsNullOrEmpty(text)) return blocks;

        var lines = text.Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
            {
                blocks.Add(new NoteBlock(NoteBlockKind.Blank, [], index));
                continue;
            }

            if (Rule().IsMatch(line))
            {
                blocks.Add(new NoteBlock(NoteBlockKind.Rule, [], index));
                continue;
            }

            var heading = Heading().Match(line);
            if (heading.Success)
            {
                blocks.Add(new NoteBlock(NoteBlockKind.Heading, ParseInlines(heading.Groups["text"].Value), index,
                    Math.Min(heading.Groups["marks"].Length, 3)));
                continue;
            }

            if (NoteLists.ListItem.Parse(line) is { } item)
            {
                var depth = Math.Min(item.IndentWidth / NoteLists.IndentUnit.Length, MaxListDepth);
                var marker = item.Bullet is not null ? "•" : item.Number + item.Delimiter;
                blocks.Add(new NoteBlock(NoteBlockKind.ListItem, ParseInlines(line[item.PrefixLength..]), index,
                    depth, marker, item.Task));
                continue;
            }

            var quote = Quote().Match(line);
            if (quote.Success)
            {
                blocks.Add(new NoteBlock(NoteBlockKind.Quote, ParseInlines(quote.Groups["text"].Value), index));
                continue;
            }

            blocks.Add(new NoteBlock(NoteBlockKind.Paragraph, ParseInlines(line.TrimStart()), index));
        }

        return blocks;
    }

    public static IReadOnlyList<NoteInline> ParseInlines(string text)
    {
        var inlines = new List<NoteInline>();
        ParseInto(text ?? string.Empty, NoteInlineStyle.None, inlines);
        return inlines;
    }

    private static void ParseInto(string text, NoteInlineStyle style, List<NoteInline> inlines)
    {
        var plain = new StringBuilder();

        void Flush()
        {
            if (plain.Length == 0) return;
            inlines.Add(new NoteInline(plain.ToString(), style));
            plain.Clear();
        }

        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];

            if (c == '\\' && i + 1 < text.Length && (char.IsPunctuation(text[i + 1]) || char.IsSymbol(text[i + 1])))
            {
                plain.Append(text[i + 1]);
                i += 2;
                continue;
            }

            if (c == '`' && text.IndexOf('`', i + 1) is var codeEnd and > 0 && codeEnd > i + 1)
            {
                Flush();
                inlines.Add(new NoteInline(text[(i + 1)..codeEnd], style | NoteInlineStyle.Code));
                i = codeEnd + 1;
                continue;
            }

            if (TryDelimited(text, i, "**", out var inner, out var next) || TryDelimited(text, i, "__", out inner, out next))
            {
                Flush();
                ParseInto(inner, style | NoteInlineStyle.Bold, inlines);
                i = next;
                continue;
            }

            if (TryDelimited(text, i, "~~", out inner, out next))
            {
                Flush();
                ParseInto(inner, style | NoteInlineStyle.Strike, inlines);
                i = next;
                continue;
            }

            if (TryDelimited(text, i, "*", out inner, out next) || TryDelimited(text, i, "_", out inner, out next))
            {
                Flush();
                ParseInto(inner, style | NoteInlineStyle.Italic, inlines);
                i = next;
                continue;
            }

            if (c == '[' && TryLink(text, i, out var label, out var url, out next))
            {
                Flush();
                inlines.Add(new NoteInline(label, style, url));
                i = next;
                continue;
            }

            if (c is 'h' or 'H' && (i == 0 || char.IsWhiteSpace(text[i - 1]) || text[i - 1] is '(' or '<') &&
                TryBareUrl(text, i, out url))
            {
                Flush();
                inlines.Add(new NoteInline(url, style, url));
                i += url.Length;
                continue;
            }

            plain.Append(c);
            i++;
        }

        Flush();
    }

    /// <summary>
    /// <paramref name="marker"/>text<paramref name="marker"/> starting at <paramref name="start"/>: the
    /// text must not start or end with a space, and "_" only counts at word edges (snake_case stays plain).
    /// </summary>
    private static bool TryDelimited(string text, int start, string marker, out string inner, out int next)
    {
        inner = string.Empty;
        next = start;
        if (string.CompareOrdinal(text, start, marker, 0, marker.Length) != 0) return false;

        var contentStart = start + marker.Length;
        if (contentStart >= text.Length || char.IsWhiteSpace(text[contentStart])) return false;
        if (marker.Length == 1 && text[contentStart] == marker[0]) return false; // "**" is not an empty italic
        var underscore = marker[0] == '_';
        if (underscore && start > 0 && char.IsLetterOrDigit(text[start - 1])) return false;

        for (var end = text.IndexOf(marker, contentStart + 1, StringComparison.Ordinal);
             end > 0;
             end = text.IndexOf(marker, end + 1, StringComparison.Ordinal))
        {
            if (char.IsWhiteSpace(text[end - 1])) continue;
            var after = end + marker.Length;
            if (marker.Length == 1 && after < text.Length && text[after] == marker[0]) { end++; continue; }
            // "**a *b***": the inner italic closes first, so the bold closes on the last two stars.
            while (marker.Length == 2 && after < text.Length && text[after] == marker[0]) { end++; after++; }
            if (underscore && after < text.Length && char.IsLetterOrDigit(text[after])) continue;

            inner = text[contentStart..end];
            next = after;
            return true;
        }
        return false;
    }

    private static bool TryLink(string text, int start, out string label, out string url, out int next)
    {
        label = url = string.Empty;
        next = start;
        var close = text.IndexOf("](", start + 1, StringComparison.Ordinal);
        if (close < 0) return false;
        var end = text.IndexOf(')', close + 2);
        if (end < 0) return false;

        var target = text[(close + 2)..end].Trim();
        if (!IsWebUrl(target) || target.Any(char.IsWhiteSpace)) return false;

        label = close > start + 1 ? text[(start + 1)..close] : target;
        url = target;
        next = end + 1;
        return true;
    }

    private static bool TryBareUrl(string text, int start, out string url)
    {
        url = string.Empty;
        var end = start;
        while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        while (end > start && text[end - 1] is '.' or ',' or ';' or ':' or '!' or '?' or ')' or '>' or '"' or '\'') end--;

        var candidate = text[start..end];
        if (!IsWebUrl(candidate)) return false;
        url = candidate;
        return true;
    }

    private static bool IsWebUrl(string value) =>
        (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && value.Length > 8) ||
        (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && value.Length > 7);
}
