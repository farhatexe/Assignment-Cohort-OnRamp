using Scraper.Core.Content;
using Scraper.Core.Validation;

namespace Scraper.UnitTests.Core;

public class DocumentSchemaTests
{
    private static CleanedDocument Valid() => new(
        Url: "https://books.example/item",
        Site: "books",
        Title: "A book",
        Blocks: [ContentBlock.HeadingBlock(1, "A book"), ContentBlock.ParagraphBlock("Text")],
        ContentHash: new string('a', 64),
        CrawledAt: DateTimeOffset.UtcNow,
        Version: 1,
        Fields: new Dictionary<string, string>());

    [Fact]
    public void Valid_document_has_no_errors() => Assert.Empty(DocumentSchema.Validate(Valid()));

    [Fact]
    public void Missing_required_fields_are_reported()
    {
        var doc = Valid() with { Url = "not-a-url", Site = "", Title = " ", Blocks = [], ContentHash = "xyz", Version = 0 };

        var errors = DocumentSchema.Validate(doc);

        Assert.Contains(errors, e => e.StartsWith("url:"));
        Assert.Contains(errors, e => e.StartsWith("site:"));
        Assert.Contains(errors, e => e.StartsWith("title:"));
        Assert.Contains(errors, e => e.StartsWith("blocks:"));
        Assert.Contains(errors, e => e.StartsWith("contentHash:"));
        Assert.Contains(errors, e => e.StartsWith("version:"));
    }

    [Fact]
    public void Invalid_blocks_are_reported_with_their_index()
    {
        var doc = Valid() with
        {
            Blocks =
            [
                new ContentBlock { Type = BlockTypes.Heading, Level = 9, Text = "x" },
                new ContentBlock { Type = BlockTypes.List, Items = [] },
                new ContentBlock { Type = "video" },
            ],
        };

        var errors = DocumentSchema.Validate(doc);

        Assert.Contains("blocks[0].level: heading level must be 1-6", errors);
        Assert.Contains("blocks[1].items: a list needs at least one item", errors);
        Assert.Contains("blocks[2].type: unknown block type 'video'", errors);
    }
}
