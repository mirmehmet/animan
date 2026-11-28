using AniMan.Core.Common;
using FluentAssertions;

namespace AniMan.Tests.Common;

public class NoteMarkdownTests
{
    [Fact]
    public void Parse_ReadsBlocksLineByLine()
    {
        var blocks = NoteMarkdown.Parse("# Title\r\nplain\r\n\r\n- a\r\n  2. b\r\n- [x] done\r\n> quote\r\n---");

        blocks.Select(b => b.Kind).Should().Equal(
            NoteBlockKind.Heading, NoteBlockKind.Paragraph, NoteBlockKind.Blank, NoteBlockKind.ListItem,
            NoteBlockKind.ListItem, NoteBlockKind.ListItem, NoteBlockKind.Quote, NoteBlockKind.Rule);
        blocks[0].Level.Should().Be(1);
        blocks[3].Should().Match<NoteBlock>(b => b.Marker == "•" && b.Level == 0 && b.Task == null);
        blocks[4].Should().Match<NoteBlock>(b => b.Marker == "2." && b.Level == 1);
        blocks[5].Should().Match<NoteBlock>(b => b.Task == true && b.Line == 5);
        blocks[6].Inlines.Single().Text.Should().Be("quote");
    }

    [Theory]
    [InlineData("#nospace")]
    [InlineData("-5 degrees")]
    [InlineData("1.5 seasons")]
    public void Parse_LookalikesStayParagraphs(string line) =>
        NoteMarkdown.Parse(line).Single().Kind.Should().Be(NoteBlockKind.Paragraph);

    [Fact]
    public void Parse_EmptyNote_HasNoBlocks() => NoteMarkdown.Parse(null).Should().BeEmpty();

    [Fact]
    public void Inlines_ReadEmphasisCodeAndStrike()
    {
        NoteMarkdown.ParseInlines("a **bold** *it* ~~gone~~ `x*y`").Should().Equal(
            new NoteInline("a "),
            new NoteInline("bold", NoteInlineStyle.Bold),
            new NoteInline(" "),
            new NoteInline("it", NoteInlineStyle.Italic),
            new NoteInline(" "),
            new NoteInline("gone", NoteInlineStyle.Strike),
            new NoteInline(" "),
            new NoteInline("x*y", NoteInlineStyle.Code));
    }

    [Fact]
    public void Inlines_NestEmphasis() =>
        NoteMarkdown.ParseInlines("**a *b***").Should().Equal(
            new NoteInline("a ", NoteInlineStyle.Bold),
            new NoteInline("b", NoteInlineStyle.Bold | NoteInlineStyle.Italic));

    [Theory]
    [InlineData("snake_case_name")]
    [InlineData("2 * 3 * 4")]
    [InlineData("** not bold **")]
    [InlineData("unclosed **bold")]
    public void Inlines_LeaveNonEmphasisAlone(string text) =>
        string.Concat(NoteMarkdown.ParseInlines(text).Select(i => i.Text)).Should().Be(text);

    [Fact]
    public void Inlines_EscapedMarkersArePlain() =>
        NoteMarkdown.ParseInlines(@"\*not italic\*").Should().Equal(new NoteInline("*not italic*"));

    [Fact]
    public void Inlines_ReadLinks()
    {
        NoteMarkdown.ParseInlines("see [site](https://example.com) or https://a.org/x.").Should().Equal(
            new NoteInline("see "),
            new NoteInline("site", Url: "https://example.com"),
            new NoteInline(" or "),
            new NoteInline("https://a.org/x", Url: "https://a.org/x"),
            new NoteInline("."));
    }

    [Theory]
    [InlineData("[x](javascript:alert(1))")]
    [InlineData("[x](file:///c:/a)")]
    [InlineData("xhttps://a.org")]
    public void Inlines_OnlyWebLinksBecomeLinks(string text) =>
        NoteMarkdown.ParseInlines(text).Should().OnlyContain(i => i.Url == null);
}
