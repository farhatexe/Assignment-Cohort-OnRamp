using Scraper.Core.Content;

namespace Scraper.Core.Validation;

/// <summary>The document shape every cleaned page must satisfy before it is stored.</summary>
public sealed record CleanedDocument(
    string Url,
    string Site,
    string Title,
    IReadOnlyList<ContentBlock> Blocks,
    string ContentHash,
    DateTimeOffset CrawledAt,
    int Version,
    IReadOnlyDictionary<string, string> Fields);

/// <summary>
/// Explicit schema for cleaned documents (the C# equivalent of a Zod/Pydantic model).
/// Invalid documents are rejected and the reasons are logged by the caller.
/// </summary>
public static class DocumentSchema
{
    public const int MaxTitleLength = 1000;

    public static IReadOnlyList<string> Validate(CleanedDocument doc)
    {
        var errors = new List<string>();

        if (!Uri.TryCreate(doc.Url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            errors.Add("url: must be an absolute http(s) URL");
        }

        if (string.IsNullOrWhiteSpace(doc.Site))
        {
            errors.Add("site: required");
        }

        if (string.IsNullOrWhiteSpace(doc.Title))
        {
            errors.Add("title: required");
        }
        else if (doc.Title.Length > MaxTitleLength)
        {
            errors.Add($"title: longer than {MaxTitleLength} characters");
        }

        if (doc.Blocks.Count == 0)
        {
            errors.Add("blocks: at least one content block is required");
        }

        if (doc.ContentHash.Length != 64 || !doc.ContentHash.All(Uri.IsHexDigit))
        {
            errors.Add("contentHash: must be a 64-character SHA-256 hex string");
        }

        if (doc.Version < 1)
        {
            errors.Add("version: must be >= 1");
        }

        if (doc.CrawledAt == default)
        {
            errors.Add("crawledAt: required");
        }

        for (var i = 0; i < doc.Blocks.Count; i++)
        {
            errors.AddRange(ValidateBlock(doc.Blocks[i]).Select(e => $"blocks[{i}].{e}"));
        }

        return errors;
    }

    private static IEnumerable<string> ValidateBlock(ContentBlock block)
    {
        if (!BlockTypes.All.Contains(block.Type))
        {
            yield return $"type: unknown block type '{block.Type}'";
            yield break;
        }

        switch (block.Type)
        {
            case BlockTypes.Heading:
                if (block.Level is null or < 1 or > 6)
                {
                    yield return "level: heading level must be 1-6";
                }

                if (string.IsNullOrWhiteSpace(block.Text))
                {
                    yield return "text: required";
                }

                break;
            case BlockTypes.Paragraph:
                if (string.IsNullOrWhiteSpace(block.Text))
                {
                    yield return "text: required";
                }

                break;
            case BlockTypes.List:
                if (block.Items is not { Count: > 0 })
                {
                    yield return "items: a list needs at least one item";
                }

                break;
            case BlockTypes.Table:
                if (block.Headers is null || block.Rows is null)
                {
                    yield return "table: headers and rows are required";
                }
                else if (block.Headers.Count == 0 && block.Rows.Count == 0)
                {
                    yield return "table: empty table";
                }

                break;
        }
    }
}
