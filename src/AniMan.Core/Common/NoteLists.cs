using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AniMan.Core.Common;

/// <summary>
/// A text change: replace <see cref="Length"/> characters at <see cref="Start"/> with <see cref="Text"/>,
/// then select <see cref="SelectionLength"/> characters at <see cref="SelectionStart"/>.
/// </summary>
public readonly record struct TextEdit(int Start, int Length, string Text, int SelectionStart, int SelectionLength = 0);

/// <summary>
/// Markdown-style list typing for note boxes:
/// <list type="bullet">
/// <item>Enter on a "- ", "* ", "1. ", "1) " or "- [ ] " line starts the next item; Enter on an empty item ends the list.</item>
/// <item>Tab / Shift+Tab indent and outdent the selected lines (or a list item) by <see cref="IndentUnit"/>.</item>
/// <item>Numbered items after the edit are renumbered so the list stays 1, 2, 3…</item>
/// </list>
/// </summary>
public static partial class NoteLists
{
    public const string IndentUnit = "  ";

    [GeneratedRegex(@"^(?<indent>[ \t]*)(?:(?<bullet>[-*+])|(?<number>\d{1,9})(?<delimiter>[.)]))(?<space> +)(?<task>\[[ xX]\] )?")]
    private static partial Regex ListItemPrefix();

    /// <summary>
    /// The edit Enter should make at <paramref name="caret"/>, or <c>null</c> to let Enter insert a
    /// plain line break (not on a list line, or the caret is inside the list marker).
    /// </summary>
    public static TextEdit? ContinueOnEnter(string text, int caret, string newLine = "\n")
    {
        ArgumentNullException.ThrowIfNull(text);
        if (caret < 0 || caret > text.Length) return null;

        var lines = new NoteText(text);
        var (line, column) = lines.Locate(caret);
        var body = lines[line];
        if (ListItem.Parse(body) is not { } item || column < item.PrefixLength) return null;

        if (string.IsNullOrWhiteSpace(body[item.PrefixLength..]))
        {
            lines[line] = string.Empty; // Enter on an empty item ends the list
            return lines.EditFrom(text, (line, 0), (line, 0));
        }

        var prefix = item.Indent + item.NextMarker + item.Space + (item.Task is null ? string.Empty : "[ ] ");
        lines.InsertAfter(line, prefix + body[column..], newLine == "\r\n");
        lines[line] = body[..column];
        Renumber(lines, line + 1);
        var caretAt = (line + 1, prefix.Length);
        return lines.EditFrom(text, caretAt, caretAt);
    }

    /// <summary>
    /// The edit Tab (<paramref name="outdent"/> false) or Shift+Tab should make. Lines touched by the
    /// selection are shifted; with no selection, a list item is shifted as a whole and on other lines
    /// Tab inserts <see cref="IndentUnit"/> at the caret. Always returns an edit (possibly empty) so
    /// Tab never leaves the note box.
    /// </summary>
    public static TextEdit Indent(string text, int selectionStart, int selectionLength, bool outdent)
    {
        ArgumentNullException.ThrowIfNull(text);
        selectionStart = Math.Clamp(selectionStart, 0, text.Length);
        selectionLength = Math.Clamp(selectionLength, 0, text.Length - selectionStart);

        var lines = new NoteText(text);
        var start = lines.Locate(selectionStart);
        var end = lines.Locate(selectionStart + selectionLength);

        if (selectionLength == 0 && !outdent && ListItem.Parse(lines[start.Line]) is null)
        {
            var body = lines[start.Line];
            lines[start.Line] = body[..start.Column] + IndentUnit + body[start.Column..];
            var caretAt = (start.Line, start.Column + IndentUnit.Length);
            return lines.EditFrom(text, caretAt, caretAt);
        }

        var lastLine = end.Line > start.Line && end.Column == 0 ? end.Line - 1 : end.Line;
        var oldLengths = new int[lastLine - start.Line + 1];
        for (var line = start.Line; line <= lastLine; line++)
        {
            var body = lines[line];
            oldLengths[line - start.Line] = body.Length;
            if (body.Length == 0) continue;
            lines[line] = outdent ? RemoveIndent(body) : IndentUnit + body;
        }

        if (!outdent)
        {
            // An item pushed under another starts its own list at 1.
            for (var line = start.Line; line <= lastLine; line++)
            {
                if (ListItem.Parse(lines[line]) is { Number: not null } item && PreviousSibling(lines, line, item) is null)
                    lines[line] = item.WithNumber(1, lines[line]);
            }
        }

        for (var line = start.Line; line <= Math.Min(lastLine + 1, lines.Count - 1); line++)
            Renumber(lines, line);

        int Shift((int Line, int Column) at)
        {
            if (at.Line < start.Line || at.Line > lastLine || at.Column == 0 && selectionLength > 0) return at.Column;
            return Math.Max(0, at.Column + lines[at.Line].Length - oldLengths[at.Line - start.Line]);
        }

        return lines.EditFrom(text, (start.Line, Shift(start)), (end.Line, Shift(end)));
    }

    /// <summary>The text with the task box on <paramref name="line"/> (0-based) ticked or cleared; unchanged when that line has none.</summary>
    public static string SetTask(string text, int line, bool done)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = new NoteText(text);
        if (line < 0 || line >= lines.Count || ListItem.Parse(lines[line]) is not { Task: not null } item)
            return text;

        var body = lines[line];
        var box = item.PrefixLength - 4; // "[ ] " ends the prefix
        lines[line] = body[..box] + (done ? "[x] " : "[ ] ") + body[item.PrefixLength..];
        return lines.ToString();
    }

    private static string RemoveIndent(string body)
    {
        if (body.StartsWith('\t')) return body[1..];
        var spaces = 0;
        while (spaces < IndentUnit.Length && spaces < body.Length && body[spaces] == ' ') spaces++;
        return body[spaces..];
    }

    /// <summary>
    /// Renumbers the numbered list from <paramref name="line"/> down: that item follows its previous
    /// sibling (or keeps its number when it is the first), and each later sibling counts on.
    /// Only lines at or after <paramref name="line"/> change.
    /// </summary>
    private static void Renumber(NoteText lines, int line)
    {
        if (ListItem.Parse(lines[line]) is not { Number: { } own } first) return;
        var next = PreviousSibling(lines, line, first) is { Number: { } previous } ? previous + 1 : own;

        for (var i = line; i < lines.Count; i++)
        {
            var body = lines[i];
            if (string.IsNullOrWhiteSpace(body)) return;
            var width = ListItem.WidthOf(body);
            if (width > first.IndentWidth) continue;            // nested content belongs to the item above
            if (width < first.IndentWidth) return;              // back to the parent list
            if (ListItem.Parse(body) is not { Number: not null } item) return;
            lines[i] = item.WithNumber(next++, body);
        }
    }

    /// <summary>The item just above <paramref name="line"/> at the same depth, skipping deeper lines.</summary>
    private static ListItem? PreviousSibling(NoteText lines, int line, ListItem item)
    {
        for (var i = line - 1; i >= 0; i--)
        {
            var body = lines[i];
            if (string.IsNullOrWhiteSpace(body)) return null;
            var width = ListItem.WidthOf(body);
            if (width > item.IndentWidth) continue;
            return width == item.IndentWidth ? ListItem.Parse(body) : null;
        }
        return null;
    }

    /// <summary>A parsed list-item prefix ("  1. [ ] ").</summary>
    internal sealed record ListItem(string Indent, string? Bullet, long? Number, int NumberEnd, string Delimiter, string Space, bool? Task, int PrefixLength)
    {
        public int IndentWidth => WidthOf(Indent);

        public string NextMarker => Bullet ?? (Number + 1)?.ToString(CultureInfo.InvariantCulture) + Delimiter;

        public static ListItem? Parse(string body)
        {
            var match = ListItemPrefix().Match(body);
            if (!match.Success) return null;
            var task = match.Groups["task"];
            return new ListItem(
                match.Groups["indent"].Value,
                match.Groups["bullet"].Success ? match.Groups["bullet"].Value : null,
                match.Groups["number"].Success ? long.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture) : null,
                match.Groups["number"].Index + match.Groups["number"].Length,
                match.Groups["delimiter"].Value,
                match.Groups["space"].Value,
                task.Success ? task.Value[1] is 'x' or 'X' : null,
                match.Length);
        }

        /// <summary>Columns of leading whitespace; a tab counts as one <see cref="IndentUnit"/>.</summary>
        public static int WidthOf(string body)
        {
            var width = 0;
            foreach (var c in body)
            {
                if (c == ' ') width++;
                else if (c == '\t') width += IndentUnit.Length;
                else break;
            }
            return width;
        }

        public string WithNumber(long number, string body) =>
            Indent + number.ToString(CultureInfo.InvariantCulture) + body[NumberEnd..];
    }

    /// <summary>The note split into lines, keeping each line's own "\r\n" or "\n" ending.</summary>
    private sealed class NoteText
    {
        private readonly List<string> _bodies = [];
        private readonly List<bool> _crlf = [];

        public NoteText(string text)
        {
            foreach (var part in text.Split('\n'))
            {
                var crlf = part.EndsWith('\r');
                _crlf.Add(crlf);
                _bodies.Add(crlf ? part[..^1] : part);
            }
        }

        public int Count => _bodies.Count;

        public string this[int line]
        {
            get => _bodies[line];
            set => _bodies[line] = value;
        }

        public void InsertAfter(int line, string body, bool crlf)
        {
            _bodies.Insert(line + 1, body);
            _crlf.Insert(line + 1, _crlf[line]);
            _crlf[line] = crlf;
        }

        public (int Line, int Column) Locate(int offset)
        {
            var start = 0;
            for (var line = 0; line < _bodies.Count; line++)
            {
                var next = start + _bodies[line].Length + (_crlf[line] ? 2 : 1);
                if (offset < next || line == _bodies.Count - 1)
                    return (line, Math.Min(offset - start, _bodies[line].Length));
                start = next;
            }
            return (0, 0);
        }

        public int OffsetOf(int line, int column)
        {
            var offset = 0;
            for (var i = 0; i < line; i++)
                offset += _bodies[i].Length + (_crlf[i] ? 2 : 1);
            return offset + Math.Clamp(column, 0, _bodies[line].Length);
        }

        /// <summary>The smallest replacement that turns <paramref name="original"/> into this text.</summary>
        public TextEdit EditFrom(string original, (int Line, int Column) selectionStart, (int Line, int Column) selectionEnd)
        {
            var updated = ToString();
            var prefix = 0;
            while (prefix < original.Length && prefix < updated.Length && original[prefix] == updated[prefix]) prefix++;
            var suffix = 0;
            while (suffix < original.Length - prefix && suffix < updated.Length - prefix &&
                   original[^(suffix + 1)] == updated[^(suffix + 1)]) suffix++;

            var from = OffsetOf(selectionStart.Line, selectionStart.Column);
            var to = OffsetOf(selectionEnd.Line, selectionEnd.Column);
            return new TextEdit(prefix, original.Length - prefix - suffix,
                updated.Substring(prefix, updated.Length - prefix - suffix), from, Math.Max(0, to - from));
        }

        public override string ToString()
        {
            var builder = new StringBuilder();
            for (var line = 0; line < _bodies.Count; line++)
            {
                if (line > 0) builder.Append(_crlf[line - 1] ? "\r\n" : "\n");
                builder.Append(_bodies[line]);
            }
            return builder.ToString();
        }
    }
}
