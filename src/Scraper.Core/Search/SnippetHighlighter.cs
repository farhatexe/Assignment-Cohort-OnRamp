using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Scraper.Core.Search;

/// <summary>
/// Builds safe, highlighted search snippets.
/// The database marks matches with two control characters (Start/Stop). We HTML-encode the
/// whole snippet first and only then turn the markers into &lt;mark&gt; tags, so page text can
/// never inject HTML into the results page.
/// </summary>
public static partial class SnippetHighlighter
{
    public const char Start = '\u0002';
    public const char Stop = '\u0003';

    /// <summary>Encodes text and converts Start/Stop markers to &lt;mark&gt;...&lt;/mark&gt;.</summary>
    public static string ToSafeHtml(string markedSnippet) =>
        WebUtility.HtmlEncode(markedSnippet)
            .Replace(Start.ToString(), "<mark>", StringComparison.Ordinal)
            .Replace(Stop.ToString(), "</mark>", StringComparison.Ordinal);

    /// <summary>Splits a user query into lower-case search terms (letters/digits only).</summary>
    public static IReadOnlyList<string> Terms(string query) =>
        Word().Matches(query).Select(m => m.Value.ToLowerInvariant()).Where(t => t.Length > 1).Distinct().ToList();

    /// <summary>
    /// Used for SQL Server, which has no ts_headline(): find the first matching term in the text,
    /// cut a window around it and wrap every term occurrence (prefix match, so "book" marks "books").
    /// </summary>
    public static string BuildMarkedSnippet(string text, IReadOnlyList<string> terms, int maxLength = 240)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var firstHit = terms
            .Select(t => text.IndexOf(t, StringComparison.OrdinalIgnoreCase))
            .Where(i => i >= 0)
            .DefaultIfEmpty(0)
            .Min();

        var start = Math.Max(0, firstHit - (maxLength / 3));
        var length = Math.Min(maxLength, text.Length - start);
        var window = text.Substring(start, length).ReplaceLineEndings(" ");

        var sb = new StringBuilder();
        if (start > 0)
        {
            sb.Append('…');
        }

        sb.Append(terms.Count == 0
            ? window
            : Regex.Replace(
                window,
                @"\b(" + string.Join('|', terms.Select(Regex.Escape)) + @")\w*",
                m => $"{Start}{m.Value}{Stop}",
                RegexOptions.IgnoreCase,
                TimeSpan.FromMilliseconds(200)));

        if (start + length < text.Length)
        {
            sb.Append('…');
        }

        return sb.ToString();
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Word();
}
