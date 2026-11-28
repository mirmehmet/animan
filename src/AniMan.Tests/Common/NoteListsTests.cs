using AniMan.Core.Common;
using FluentAssertions;

namespace AniMan.Tests.Common;

public class NoteListsTests
{
    private static string Apply(string text, TextEdit edit) =>
        text[..edit.Start] + edit.Text + text[(edit.Start + edit.Length)..];

    private static string Enter(string text, int caret, out int newCaret)
    {
        var edit = NoteLists.ContinueOnEnter(text, caret, "\r\n");
        edit.Should().NotBeNull();
        newCaret = edit!.Value.SelectionStart;
        edit.Value.SelectionLength.Should().Be(0);
        return Apply(text, edit.Value);
    }

    [Theory]
    [InlineData("- one", "- one\r\n- ")]
    [InlineData("* one", "* one\r\n* ")]
    [InlineData("1. one", "1. one\r\n2. ")]
    [InlineData("9) one", "9) one\r\n10) ")]
    [InlineData("  - nested", "  - nested\r\n  - ")]
    [InlineData("- [x] done", "- [x] done\r\n- [ ] ")]
    [InlineData("intro\r\n- one", "intro\r\n- one\r\n- ")]
    public void Enter_AtEndOfItem_StartsNextItem(string text, string expected)
    {
        Enter(text, text.Length, out var caret).Should().Be(expected);
        caret.Should().Be(expected.Length);
    }

    [Fact]
    public void Enter_InMiddleOfItem_MovesRestToNextItemAndRenumbers()
    {
        Enter("1. ab\r\n2. c", 4, out var caret).Should().Be("1. a\r\n2. b\r\n3. c");
        caret.Should().Be(9);
    }

    [Fact]
    public void Enter_InNumberedList_RenumbersLaterItemsOnly()
    {
        const string text = "1. a\n   - sub\n2. b\n\n1. other list";
        var edit = NoteLists.ContinueOnEnter(text, 4, "\n")!.Value;
        Apply(text, edit).Should().Be("1. a\n2. \n   - sub\n3. b\n\n1. other list");
    }

    [Fact]
    public void Enter_KeepsLfLineEndings() =>
        Enter("x\n- a", 5, out _).Should().Be("x\n- a\r\n- ");

    [Theory]
    [InlineData("- one\r\n- ", "- one\r\n")]
    [InlineData("- one\r\n3. ", "- one\r\n")]
    [InlineData("- [ ] ", "")]
    public void Enter_OnEmptyItem_EndsList(string text, string expected)
    {
        Enter(text, text.Length, out var caret).Should().Be(expected);
        caret.Should().Be(expected.Length);
    }

    [Theory]
    [InlineData("plain text", 10)]
    [InlineData("-no space", 9)]
    [InlineData("-5 degrees", 10)]
    [InlineData("- one", 1)]   // caret inside the marker
    [InlineData("", 0)]
    [InlineData("- one", 99)]  // out of range
    public void Enter_OutsideListItem_IsPlainLineBreak(string text, int caret) =>
        NoteLists.ContinueOnEnter(text, caret).Should().BeNull();

    [Fact]
    public void Enter_OnSecondLine_UsesThatLine() =>
        NoteLists.ContinueOnEnter("- a\nplain", 9).Should().BeNull();

    [Fact]
    public void Tab_OnListItem_IndentsWholeItemAndKeepsCaret()
    {
        var edit = NoteLists.Indent("- a\n- b", 7, 0, outdent: false);
        Apply("- a\n- b", edit).Should().Be("- a\n  - b");
        edit.SelectionStart.Should().Be(9);
    }

    [Fact]
    public void Tab_OnPlainLine_InsertsSpacesAtCaret()
    {
        var edit = NoteLists.Indent("ab", 1, 0, outdent: false);
        Apply("ab", edit).Should().Be("a  b");
        edit.SelectionStart.Should().Be(3);
    }

    [Fact]
    public void Tab_NumberedItemUnderAnother_StartsAtOneAndParentListCloses()
    {
        const string text = "1. a\n2. b\n3. c";
        Apply(text, NoteLists.Indent(text, 7, 0, outdent: false)).Should().Be("1. a\n  1. b\n2. c");
    }

    [Fact]
    public void ShiftTab_NestedItem_JoinsParentList()
    {
        const string text = "1. a\n  1. b\n2. c";
        Apply(text, NoteLists.Indent(text, 9, 0, outdent: true)).Should().Be("1. a\n2. b\n3. c");
    }

    [Fact]
    public void Tab_Selection_IndentsEveryTouchedLineButNotTheOneItEndsBefore()
    {
        const string text = "a\n\nb\nc";
        var edit = NoteLists.Indent(text, 0, 5, outdent: false); // "a\n\nb\n" — ends at the start of "c"
        Apply(text, edit).Should().Be("  a\n\n  b\nc");
        (edit.SelectionStart, edit.SelectionLength).Should().Be((0, 9));
    }

    [Fact]
    public void ShiftTab_WithoutIndent_ChangesNothingButStillHandlesTheKey()
    {
        var edit = NoteLists.Indent("- a", 2, 0, outdent: true);
        Apply("- a", edit).Should().Be("- a");
        edit.SelectionStart.Should().Be(2);
    }

    [Theory]
    [InlineData("- [ ] a\r\n- [x] b", 0, true, "- [x] a\r\n- [x] b")]
    [InlineData("- [ ] a\r\n- [x] b", 1, false, "- [ ] a\r\n- [ ] b")]
    [InlineData("  1. [X] c", 0, false, "  1. [ ] c")]
    [InlineData("- plain", 0, true, "- plain")]
    [InlineData("- [ ] a", 5, true, "- [ ] a")]
    public void SetTask_TicksOnlyThatLine(string text, int line, bool done, string expected) =>
        NoteLists.SetTask(text, line, done).Should().Be(expected);
}
