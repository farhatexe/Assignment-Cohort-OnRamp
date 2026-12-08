using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Scraper.Core.Urls;

/// <summary>
/// Turns any href found on a page into one canonical absolute URL, so the same page
/// is never crawled twice under two spellings.
/// Rules: resolve relative links, http/https only, lower-case scheme and host, drop default
/// ports, drop the #fragment, drop tracking parameters, sort the query string, spell a space
/// in the query one way (`+` and `%20` mean the same there), upper-case percent-escapes, and
/// remove a trailing slash (except for the root path).
/// </summary>
public static partial class UrlNormalizer
{
    private static readonly HashSet<string> TrackingParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "fbclid", "gclid", "msclkid", "mc_cid", "mc_eid", "ref_src", "_ga",
    };

    public static string? Normalize(string? href, Uri? baseUri = null)
    {
        if (string.IsNullOrWhiteSpace(href))
        {
            return null;
        }

        href = href.Trim();
        if (href.StartsWith('#') ||
            href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
            href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ||
            href.StartsWith("tel:", StringComparison.OrdinalIgnoreCase) ||
            href.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        Uri? uri;
        if (baseUri is not null)
        {
            if (!Uri.TryCreate(baseUri, href, out uri))
            {
                return null;
            }
        }
        else if (!Uri.TryCreate(href, UriKind.Absolute, out uri))
        {
            return null;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        var builder = new StringBuilder();
        builder.Append(uri.Scheme).Append("://").Append(uri.IdnHost.ToLowerInvariant());
        if (!uri.IsDefaultPort)
        {
            builder.Append(':').Append(uri.Port);
        }

        var path = uri.AbsolutePath;
        if (path.Length > 1 && path.EndsWith('/'))
        {
            path = path.TrimEnd('/');
        }

        builder.Append(path.Length == 0 ? "/" : path);

        var query = NormalizeQuery(uri.Query);
        if (query.Length > 0)
        {
            builder.Append('?').Append(query);
        }

        return builder.ToString();
    }

    /// <summary>Stable key for a URL (fits in an index even when the URL is very long).</summary>
    public static string Hash(string normalizedUrl) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedUrl)));

    public static string Host(string normalizedUrl) => new Uri(normalizedUrl).Host;

    private static string NormalizeQuery(string query)
    {
        if (string.IsNullOrEmpty(query) || query == "?")
        {
            return string.Empty;
        }

        var pairs = query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .Where(p => !IsTracking(p[0]))
            .Select(p => p.Length == 2 ? $"{CanonicalComponent(p[0])}={CanonicalComponent(p[1])}" : CanonicalComponent(p[0]))
            .OrderBy(p => p, StringComparer.Ordinal);

        return string.Join('&', pairs);
    }

    // In a query string "+" and "%20" both mean a space, and "%2c" and "%2C" are the same byte.
    private static string CanonicalComponent(string value) =>
        PercentEscape().Replace(value.Replace("+", "%20", StringComparison.Ordinal), m => m.Value.ToUpperInvariant());

    [GeneratedRegex("%[0-9a-fA-F]{2}")]
    private static partial Regex PercentEscape();

    private static bool IsTracking(string name) =>
        name.StartsWith("utm_", StringComparison.OrdinalIgnoreCase) || TrackingParameters.Contains(name);
}
