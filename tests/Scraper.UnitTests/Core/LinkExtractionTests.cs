using Scraper.Core.Content;

namespace Scraper.UnitTests.Core;

public class LinkExtractionTests
{
    private const string PageUrl = "https://books.example/catalogue/a-light-in-the-attic_1000/index.html";

    private static readonly CleanedPage Page = HtmlCleaner.Clean(Fixture.Read("book_page.html"), PageUrl);

    [Fact]
    public void Links_are_resolved_and_normalized()
    {
        Assert.Contains(new PageLink("https://books.example/catalogue/page-2.html", "Next page"), Page.Links);
        Assert.Contains(new PageLink("https://books.example/catalogue/a-light-in-the-attic_1000/index.html?a=1&b=2", "Sorted"), Page.Links);
    }

    [Fact]
    public void Navigation_and_footer_links_are_still_collected_for_the_crawl_frontier()
    {
        // Content cleaning removes <nav>/<footer>, but the crawler still needs their links.
        Assert.Contains(Page.Links, l => l.TargetUrl == "https://books.example/catalogue/category/books_1/index.html");
        Assert.Contains(Page.Links, l => l.TargetUrl == "https://books.example/about");
    }

    [Fact]
    public void Javascript_links_are_ignored() =>
        Assert.DoesNotContain(Page.Links, l => l.Text == "ignored");

    [Fact]
    public void Base_href_is_respected()
    {
        const string html = "<html><head><base href='https://cdn.example/root/'></head><body><a href='x.html'>X</a></body></html>";
        var page = HtmlCleaner.Clean(html, "https://books.example/a/b.html");

        Assert.Equal("https://cdn.example/root/x.html", Assert.Single(page.Links).TargetUrl);
    }

    [Fact]
    public void Duplicate_links_are_stored_once()
    {
        const string html = "<body><a href='/a'>A</a><a href='/a#x'>A</a><a href='/a'>Other text</a></body>";
        var page = HtmlCleaner.Clean(html, "https://books.example/");

        Assert.Equal(2, page.Links.Count);
    }
}
