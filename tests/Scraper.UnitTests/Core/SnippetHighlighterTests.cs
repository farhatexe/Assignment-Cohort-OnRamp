using Scraper.Core.Search;

namespace Scraper.UnitTests.Core;

public class SnippetHighlighterTests
{
    [Fact]
    public void Marks_terms_with_prefix_matching()
    {
        var marked = SnippetHighlighter.BuildMarkedSnippet("Great books about poetry", ["book", "poetry"]);
        Assert.Equal("Great <mark>books</mark> about <mark>poetry</mark>", SnippetHighlighter.ToSafeHtml(marked));
    }

    [Fact]
    public void Page_text_cannot_inject_html()
    {
        var marked = SnippetHighlighter.BuildMarkedSnippet("<script>alert(1)</script> book", ["book"]);
        var html = SnippetHighlighter.ToSafeHtml(marked);

        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("<mark>book</mark>", html);
    }

    [Fact]
    public void Long_text_is_cut_around_the_first_match()
    {
        var text = new string('x', 1000) + " needle " + new string('y', 1000);
        var marked = SnippetHighlighter.BuildMarkedSnippet(text, ["needle"], maxLength: 100);

        Assert.StartsWith("…", marked);
        Assert.EndsWith("…", marked);
        Assert.Contains($"{SnippetHighlighter.Start}needle{SnippetHighlighter.Stop}", marked);
    }

    [Fact]
    public void Query_terms_are_split_and_lowercased() =>
        Assert.Equal(["light", "in", "the", "attic"], SnippetHighlighter.Terms("Light in the ATTIC! a"));
}
