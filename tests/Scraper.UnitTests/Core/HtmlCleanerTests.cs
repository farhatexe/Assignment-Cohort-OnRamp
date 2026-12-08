using Scraper.Core.Content;
using Scraper.Core.Sites;

namespace Scraper.UnitTests.Core;

public class HtmlCleanerTests
{
    private const string PageUrl = "https://books.example/catalogue/a-light-in-the-attic_1000/index.html";

    private static readonly SiteDefinition Site = new()
    {
        Key = "books",
        Name = "Books",
        StartUrls = ["https://books.example/"],
        Fields = new()
        {
            ["price"] = ".product_main .price_color",
            ["availability"] = ".product_main .availability",
            ["missing"] = ".does-not-exist",
        },
    };

    private static readonly CleanedPage Page = HtmlCleaner.Clean(Fixture.Read("book_page.html"), PageUrl, Site);

    [Fact]
    public void Title_comes_from_the_main_heading() =>
        Assert.Equal("A Light in the Attic", Page.Title);

    [Fact]
    public void Scripts_styles_nav_footer_and_ads_are_removed()
    {
        var text = Page.PlainText();

        Assert.DoesNotContain("tracking", text);
        Assert.DoesNotContain("color:red", text);
        Assert.DoesNotContain("Footer text", text);
        Assert.DoesNotContain("BUY NOW", text);
        Assert.DoesNotContain(Page.Blocks, b => b.Text == "Books to Scrape");
    }

    [Fact]
    public void Structure_is_kept_as_separate_blocks()
    {
        Assert.Contains(Page.Blocks, b => b is { Type: BlockTypes.Heading, Level: 1, Text: "A Light in the Attic" });
        Assert.Contains(Page.Blocks, b => b is { Type: BlockTypes.Heading, Level: 2, Text: "Product Description" });
        Assert.Contains(Page.Blocks, b => b.Type == BlockTypes.Paragraph && b.Text!.StartsWith("It's hard to imagine"));

        var list = Assert.Single(Page.Blocks, b => b.Type == BlockTypes.List);
        Assert.Equal(["Poetry", "Shel Silverstein"], list.Items);
        Assert.False(list.Ordered);
    }

    [Fact]
    public void Inline_tags_stay_inside_their_paragraph() =>
        Assert.Contains(Page.Blocks, b => b.Text == "It's hard to imagine a world without A Light in the Attic.");

    [Fact]
    public void Tables_are_stored_as_rows_and_columns()
    {
        var tables = Page.Blocks.Where(b => b.Type == BlockTypes.Table).ToList();
        Assert.Equal(2, tables.Count);

        // Key/value table without a header row.
        Assert.Empty(tables[0].Headers!);
        Assert.Equal(["UPC", "a897fe39b1053632"], tables[0].Rows![0]);

        // Table with <thead>.
        Assert.Equal(["Edition", "Year"], tables[1].Headers);
        Assert.Equal(2, tables[1].Rows!.Count);
        Assert.Equal(["Special", "2001"], tables[1].Rows![1]);
    }

    [Fact]
    public void Site_specific_fields_are_extracted()
    {
        Assert.Equal("£51.77", Page.Fields["price"]);
        Assert.Equal("In stock (22 available)", Page.Fields["availability"]);
        Assert.False(Page.Fields.ContainsKey("missing"));
    }

    [Fact]
    public void Content_selector_limits_the_extracted_area()
    {
        var site = new SiteDefinition { Key = "s", Name = "s", StartUrls = ["https://books.example/"], ContentSelector = ".product_main" };
        var page = HtmlCleaner.Clean(Fixture.Read("book_page.html"), PageUrl, site);

        Assert.DoesNotContain(page.Blocks, b => b.Text == "Product Description");
        Assert.Contains(page.Blocks, b => b.Text == "£51.77");
    }

    [Fact]
    public void Title_selector_wins_over_the_heading_and_is_searched_outside_the_content()
    {
        const string html = """
            <html><head><title>Same title on every page</title></head><body>
            <div id="header"><h1 class="summary">11 - 20 of 94 results for: <span>CS</span></h1></div>
            <div id="results"><h2>CS 106A: Programming Methodology</h2><p>Intro.</p></div>
            </body></html>
            """;
        var site = new SiteDefinition { Key = "s", Name = "S", StartUrls = [PageUrl], ContentSelector = "#results" };

        Assert.Equal("Same title on every page", HtmlCleaner.Clean(html, PageUrl, site).Title);

        var withSelector = new SiteDefinition { Key = "s", Name = "S", StartUrls = [PageUrl], ContentSelector = "#results", TitleSelector = "h1.summary" };
        Assert.Equal("11 - 20 of 94 results for: CS", HtmlCleaner.Clean(html, PageUrl, withSelector).Title);

        var notFound = new SiteDefinition { Key = "s", Name = "S", StartUrls = [PageUrl], ContentSelector = "#results", TitleSelector = ".missing" };
        Assert.Equal("Same title on every page", HtmlCleaner.Clean(html, PageUrl, notFound).Title);
    }

    [Fact]
    public void Empty_document_produces_no_blocks()
    {
        var page = HtmlCleaner.Clean("<html><body><script>x</script></body></html>", PageUrl);
        Assert.Empty(page.Blocks);
        Assert.Equal(PageUrl, page.Title);
    }
}
