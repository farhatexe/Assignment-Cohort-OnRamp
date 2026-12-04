namespace Scraper.Core.Content;

public static class BlockTypes
{
    public const string Heading = "heading";
    public const string Paragraph = "paragraph";
    public const string List = "list";
    public const string Table = "table";

    public static readonly IReadOnlySet<string> All = new HashSet<string> { Heading, Paragraph, List, Table };
}

/// <summary>
/// One structural piece of a cleaned page. A page is a list of these, in reading order,
/// instead of one flat text blob. Only the fields relevant to <see cref="Type"/> are set:
/// heading: Level + Text; paragraph: Text; list: Ordered + Items; table: Headers + Rows.
/// </summary>
public sealed record ContentBlock
{
    public required string Type { get; init; }

    public string? Text { get; init; }

    public int? Level { get; init; }

    public bool? Ordered { get; init; }

    public IReadOnlyList<string>? Items { get; init; }

    public IReadOnlyList<string>? Headers { get; init; }

    public IReadOnlyList<IReadOnlyList<string>>? Rows { get; init; }

    public static ContentBlock HeadingBlock(int level, string text) => new() { Type = BlockTypes.Heading, Level = level, Text = text };

    public static ContentBlock ParagraphBlock(string text) => new() { Type = BlockTypes.Paragraph, Text = text };

    public static ContentBlock ListBlock(bool ordered, IReadOnlyList<string> items) => new() { Type = BlockTypes.List, Ordered = ordered, Items = items };

    public static ContentBlock TableBlock(IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows) =>
        new() { Type = BlockTypes.Table, Headers = headers, Rows = rows };

    /// <summary>Plain text of the block, used for the full-text index and snippets.</summary>
    public string ToPlainText() => Type switch
    {
        BlockTypes.List => string.Join(Environment.NewLine, Items ?? []),
        BlockTypes.Table => string.Join(Environment.NewLine,
            new[] { string.Join(" | ", Headers ?? []) }.Concat((Rows ?? []).Select(r => string.Join(" | ", r)))),
        _ => Text ?? string.Empty,
    };
}

/// <summary>An outgoing link found on a page.</summary>
public sealed record PageLink(string TargetUrl, string Text);

/// <summary>The result of cleaning one HTML page.</summary>
public sealed record CleanedPage(
    string Title,
    IReadOnlyList<ContentBlock> Blocks,
    IReadOnlyList<PageLink> Links,
    IReadOnlyDictionary<string, string> Fields)
{
    public string PlainText() =>
        string.Join(Environment.NewLine, Blocks.Select(b => b.ToPlainText()).Where(t => t.Length > 0));
}
