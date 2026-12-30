using RaysLoader.Services;

namespace RaysLoader.Tests;

public sealed class ReleaseNotesTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \r\n\t ")]
    [InlineData("<!-- only a comment -->")]
    [InlineData("<div></div>")]
    public void TextWithoutContentIsEmpty(string? markdown) => Assert.True(ReleaseNotes.Parse(markdown).IsEmpty);

    [Fact]
    public void ReadsHeadingsListsAndParagraphs()
    {
        var notes = ReleaseNotes.Parse("Intro\r\nsecond line\r\n\r\n## What's new ##\r\n- One\r\n  * Nested\r\n12. Twelve\r\n### C#\r\n---\r\n#notaheading");

        Assert.Equal(
            [
                (ReleaseNoteBlockKind.Paragraph, 0, "", "Intro\nsecond line"),
                (ReleaseNoteBlockKind.Heading, 2, "", "What's new"),
                (ReleaseNoteBlockKind.ListItem, 0, "•", "One"),
                (ReleaseNoteBlockKind.ListItem, 1, "•", "Nested"),
                (ReleaseNoteBlockKind.ListItem, 0, "12.", "Twelve"),
                (ReleaseNoteBlockKind.Heading, 3, "", "C#"),
                (ReleaseNoteBlockKind.Rule, 0, "", ""),
                (ReleaseNoteBlockKind.Paragraph, 0, "", "#notaheading"),
            ],
            notes.Blocks.Select(block => (block.Kind, block.Level, block.Marker, TextOf(block))));
        Assert.False(notes.IsTruncated);
    }

    [Fact]
    public void ReadsEmphasisAndCode()
    {
        Assert.Equal(
            [
                new ReleaseNoteSpan("a "),
                new ReleaseNoteSpan("bold ", Bold: true),
                new ReleaseNoteSpan("both", Bold: true, Italic: true),
                new ReleaseNoteSpan(" "),
                new ReleaseNoteSpan("slanted", Italic: true),
                new ReleaseNoteSpan(" "),
                new ReleaseNoteSpan("**raw** <b>", Code: true),
            ],
            Spans("a **bold _both_** *slanted* `**raw** <b>`"));
    }

    [Theory]
    [InlineData("my_largefile_name.mp4")]
    [InlineData("2 * 3 * 4")]
    [InlineData("**not closed")]
    [InlineData("a < b and c > d")]
    [InlineData("[text] (not a link)")]
    [InlineData("[[[[")]
    public void OrdinaryTextStaysAsItIs(string text) => Assert.Equal([new ReleaseNoteSpan(text)], Spans(text));

    [Fact]
    public void EscapesAndEntitiesBecomeTheirCharacters() => Assert.Equal([new ReleaseNoteSpan("*a* & <b>")], Spans(@"\*a\* &amp; &lt;b&gt;"));

    [Fact]
    public void HttpsAddressesBecomeLinks()
    {
        var address = new Uri("https://github.com/PKRReaperr/Rays-Loader");
        Assert.Equal([new ReleaseNoteSpan("the ", Link: address), new ReleaseNoteSpan("app", Bold: true, Link: address)], Spans($"[the **app**]({address} \"title\")"));
        Assert.Equal([new ReleaseNoteSpan("See "), new ReleaseNoteSpan(address.AbsoluteUri, Link: address), new ReleaseNoteSpan(".")], Spans($"See {address}."));
        Assert.Equal([new ReleaseNoteSpan(address.AbsoluteUri, Link: address)], Spans($"<{address}>"));
        Assert.Equal("https://example.com/a_(b)", Assert.Single(Spans("[x](https://example.com/a_(b))")).Link?.AbsoluteUri);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("ms-settings:appsfeatures")]
    [InlineData("http://example.com")]
    [InlineData("https://github.com@example.com")]
    [InlineData("\\\\server\\share")]
    [InlineData("/relative")]
    public void OtherAddressesAreNotLinks(string address) => Assert.All(Spans($"[text]({address}) and {address}"), span => Assert.Null(span.Link));

    [Fact]
    public void HtmlAndImagesAreNotKept()
    {
        var blocks = ReleaseNotes.Parse("<h1 onclick=\"x()\">Hi</h1><script src='https://example.com/x.js'></script> <!-- a\nb -->![A picture](https://example.com/track.png)").Blocks;

        Assert.Equal("Hi A picture", TextOf(Assert.Single(blocks)));
        Assert.All(blocks[0].Spans, span => Assert.Null(span.Link));
    }

    [Fact]
    public void ControlAndDirectionCharactersAreRemoved() =>
        Assert.Equal([new ReleaseNoteSpan("exe.txt")], Spans("exe\u202E.\0t\u2066xt&#x202E;\uD83D"));

    [Fact]
    public void CodeBlocksKeepTheirLinesAndMayStayOpen()
    {
        var block = Assert.Single(ReleaseNotes.Parse("```text\n# one\n  **two**").Blocks);
        Assert.Equal((ReleaseNoteBlockKind.Code, "# one\n  **two**"), (block.Kind, TextOf(block)));
    }

    [Fact]
    public void TheSizeIsLimited()
    {
        var large = ReleaseNotes.Parse(new string('x', 1_000_000));
        Assert.True(large.IsTruncated);
        Assert.Equal(ReleaseNotes.MaximumBlockCharacters, TextOf(Assert.Single(large.Blocks)).Length);

        var many = ReleaseNotes.Parse(string.Join('\n', Enumerable.Repeat("- x", 2_000)));
        Assert.True(many.IsTruncated);
        Assert.Equal(ReleaseNotes.MaximumBlocks, many.Blocks.Count);
    }

    [Theory]
    [InlineData("[")]
    [InlineData("*a ")]
    [InlineData("![")]
    [InlineData("<a")]
    [InlineData("`` ` ")]
    [InlineData("**_~~[")]
    public void HostileTextIsReadQuickly(string pattern)
    {
        var text = string.Concat(Enumerable.Repeat(pattern, ReleaseNotes.MaximumCharacters / pattern.Length));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        ReleaseNotes.Parse(text);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"It took {watch.Elapsed}.");
    }

    private static IReadOnlyList<ReleaseNoteSpan> Spans(string markdown) => Assert.Single(ReleaseNotes.Parse(markdown).Blocks).Spans;
    private static string TextOf(ReleaseNoteBlock block) => string.Concat(block.Spans.Select(span => span.Text));
}
