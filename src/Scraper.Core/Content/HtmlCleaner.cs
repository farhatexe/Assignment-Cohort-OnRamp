using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Scraper.Core.Sites;
using Scraper.Core.Urls;

namespace Scraper.Core.Content;

/// <summary>
/// Cleans raw HTML into structured blocks using a real HTML parser (AngleSharp), never regex on HTML.
/// Steps: 1) collect links from the whole page, 2) extract site-specific fields,
/// 3) delete noise (scripts, styles, nav, footer, ads...), 4) walk the main content in reading
/// order and emit heading / paragraph / list / table blocks.
/// </summary>
public static partial class HtmlCleaner
{
    private static readonly string[] NoiseSelectors =
    [
        "script", "style", "noscript", "template", "iframe", "svg", "canvas", "object", "embed",
        "nav", "footer", "aside", "form", "button", "input", "select", "textarea", "dialog",
        "[role=navigation]", "[role=banner]", "[role=contentinfo]", "[role=complementary]",
        "[aria-hidden=true]", "[hidden]",
    ];

    private static readonly HashSet<string> InlineTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "span", "strong", "em", "b", "i", "u", "s", "small", "code", "abbr", "cite", "time",
        "mark", "sup", "sub", "label", "br", "q", "kbd", "var", "data", "img", "wbr",
    };

    public static CleanedPage Clean(string html, string pageUrl, SiteDefinition? site = null)
    {
        var document = new HtmlParser().ParseDocument(html);
        var baseUri = ResolveBaseUri(document, pageUrl);

        var links = ExtractLinks(document, baseUri);
        var fields = ExtractFields(document, site);
        var title = site?.TitleSelector is { Length: > 0 } titleSelector
            ? Normalize(document.QuerySelector(titleSelector)?.TextContent)
            : string.Empty;

        RemoveNoise(document, site);

        var root = (site?.ContentSelector is { Length: > 0 } selector ? document.QuerySelector(selector) : null)
                   ?? document.Body
                   ?? document.DocumentElement;

        var blocks = new List<ContentBlock>();
        Walk(root, blocks);

        if (title.Length == 0)
        {
            title = Normalize(root.QuerySelector("h1")?.TextContent);
        }

        if (title.Length == 0)
        {
            title = Normalize(document.Title);
        }

        if (title.Length == 0)
        {
            title = pageUrl;
        }

        return new CleanedPage(title, blocks, links, fields);
    }

    private static Uri ResolveBaseUri(IDocument document, string pageUrl)
    {
        var pageUri = new Uri(pageUrl);
        var href = document.QuerySelector("base[href]")?.GetAttribute("href");
        return href is not null && Uri.TryCreate(pageUri, href, out var baseUri) ? baseUri : pageUri;
    }

    private static List<PageLink> ExtractLinks(IDocument document, Uri baseUri)
    {
        var seen = new HashSet<(string, string)>();
        var links = new List<PageLink>();
        foreach (var anchor in document.QuerySelectorAll("a[href]"))
        {
            var url = UrlNormalizer.Normalize(anchor.GetAttribute("href"), baseUri);
            if (url is null)
            {
                continue;
            }

            var text = Normalize(anchor.TextContent);
            if (text.Length == 0)
            {
                text = Normalize(anchor.GetAttribute("title") ?? anchor.GetAttribute("aria-label"));
            }

            if (text.Length > 500)
            {
                text = text[..500];
            }

            if (seen.Add((url, text)))
            {
                links.Add(new PageLink(url, text));
            }
        }

        return links;
    }

    /// <summary>Field selectors may end with "@attr" to read an attribute instead of the text.</summary>
    private static Dictionary<string, string> ExtractFields(IDocument document, SiteDefinition? site)
    {
        var fields = new Dictionary<string, string>();
        if (site is null)
        {
            return fields;
        }

        foreach (var (name, spec) in site.Fields)
        {
            var at = spec.LastIndexOf('@');
            var selector = at > 0 ? spec[..at] : spec;
            var attribute = at > 0 ? spec[(at + 1)..] : null;

            var element = document.QuerySelector(selector);
            var value = attribute is null ? element?.TextContent : element?.GetAttribute(attribute);
            value = Normalize(value);
            if (value.Length > 0)
            {
                fields[name] = value;
            }
        }

        return fields;
    }

    private static void RemoveNoise(IDocument document, SiteDefinition? site)
    {
        foreach (var selector in NoiseSelectors.Concat(site?.RemoveSelectors ?? []))
        {
            foreach (var element in document.QuerySelectorAll(selector).ToList())
            {
                element.Remove();
            }
        }

        // Page-level <header> is navigation chrome; a <header> inside <article>/<main> holds the title, keep it.
        foreach (var header in document.QuerySelectorAll("header").ToList())
        {
            if (header.Closest("article, main") is null)
            {
                header.Remove();
            }
        }

        foreach (var element in document.All.Where(IsAd).ToList())
        {
            element.Remove();
        }
    }

    private static bool IsAd(IElement element)
    {
        var tokens = (element.ClassName ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Append(element.Id ?? string.Empty);
        return tokens.Any(t => AdPattern().IsMatch(t));
    }

    private static void Walk(IElement element, List<ContentBlock> blocks)
    {
        var inlineText = new List<string>();

        foreach (var node in element.ChildNodes)
        {
            if (node is IText textNode)
            {
                inlineText.Add(textNode.Data);
                continue;
            }

            if (node is not IElement child)
            {
                continue;
            }

            if (InlineTags.Contains(child.LocalName))
            {
                inlineText.Add(child.LocalName == "br" ? " " : child.TextContent);
                continue;
            }

            FlushParagraph(inlineText, blocks);
            EmitBlock(child, blocks);
        }

        FlushParagraph(inlineText, blocks);
    }

    private static void EmitBlock(IElement element, List<ContentBlock> blocks)
    {
        switch (element.LocalName)
        {
            case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                AddText(blocks, element.TextContent, t => ContentBlock.HeadingBlock(element.LocalName[1] - '0', t));
                break;
            case "p" or "pre" or "blockquote" or "address" or "figcaption":
                AddText(blocks, element.TextContent, ContentBlock.ParagraphBlock);
                break;
            case "ul" or "ol":
                var items = element.Children.Where(c => c.LocalName == "li")
                    .Select(li => Normalize(li.TextContent)).Where(t => t.Length > 0).ToList();
                if (items.Count > 0)
                {
                    blocks.Add(ContentBlock.ListBlock(element.LocalName == "ol", items));
                }

                break;
            case "dl":
                var terms = element.Children.Where(c => c.LocalName == "dt")
                    .Select(dt => $"{Normalize(dt.TextContent)}: {Normalize(dt.NextElementSibling?.TextContent)}")
                    .ToList();
                if (terms.Count > 0)
                {
                    blocks.Add(ContentBlock.ListBlock(false, terms));
                }

                break;
            case "table":
                AddTable(element, blocks);
                break;
            default:
                Walk(element, blocks); // div, section, article, main, ...
                break;
        }
    }

    private static void AddTable(IElement table, List<ContentBlock> blocks)
    {
        // Rows that belong to this table only (not to a nested table).
        var rows = table.QuerySelectorAll("tr").Where(r => r.Closest("table") == table).ToList();
        if (rows.Count == 0)
        {
            return;
        }

        List<string> headers = [];
        var first = rows[0];
        var firstCells = first.Children.Where(c => c.LocalName is "th" or "td").ToList();
        if (first.ParentElement?.LocalName == "thead" || firstCells.All(c => c.LocalName == "th"))
        {
            headers = firstCells.Select(c => Normalize(c.TextContent)).ToList();
            rows.RemoveAt(0);
        }

        var data = rows
            .Select(r => (IReadOnlyList<string>)r.Children.Where(c => c.LocalName is "th" or "td")
                .Select(c => Normalize(c.TextContent)).ToList())
            .Where(r => r.Any(c => c.Length > 0))
            .ToList();

        if (headers.Count > 0 || data.Count > 0)
        {
            blocks.Add(ContentBlock.TableBlock(headers, data));
        }
    }

    private static void FlushParagraph(List<string> parts, List<ContentBlock> blocks)
    {
        if (parts.Count == 0)
        {
            return;
        }

        AddText(blocks, string.Concat(parts), ContentBlock.ParagraphBlock);
        parts.Clear();
    }

    private static void AddText(List<ContentBlock> blocks, string? raw, Func<string, ContentBlock> factory)
    {
        var text = Normalize(raw);
        if (text.Length > 0)
        {
            blocks.Add(factory(text));
        }
    }

    public static string Normalize(string? text) =>
        string.IsNullOrWhiteSpace(text) ? string.Empty : Whitespace().Replace(text, " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    // Matches class/id tokens such as "ad", "ads", "ad-slot", "advert", "sponsored", "cookie-banner".
    [GeneratedRegex(@"^(ad|ads|ad[-_].*|.*[-_]ad|advert.*|sponsor.*|promo|promotion|cookie[-_]?(banner|consent|notice)|newsletter[-_]?signup|social[-_]share)$", RegexOptions.IgnoreCase)]
    private static partial Regex AdPattern();
}
