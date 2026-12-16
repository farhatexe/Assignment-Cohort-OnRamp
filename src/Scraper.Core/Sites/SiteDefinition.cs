using System.Text.RegularExpressions;

namespace Scraper.Core.Sites;

public enum FetchMode
{
    /// <summary>Plain HTTP GET; for static HTML.</summary>
    Http,

    /// <summary>Headless browser (Playwright); only for JavaScript-rendered sites.</summary>
    Browser,
}

/// <summary>
/// Everything that is specific to one website lives here (loaded from config/sites.json),
/// so the crawler code itself stays generic.
/// </summary>
public sealed class SiteDefinition
{
    public required string Key { get; init; }

    public required string Name { get; init; }

    public required List<string> StartUrls { get; init; }

    /// <summary>Hosts the crawl may visit. Defaults to the hosts of the start URLs.</summary>
    public List<string> AllowedHosts { get; init; } = [];

    public FetchMode FetchMode { get; init; } = FetchMode.Http;

    /// <summary>Browser mode only: wait for this selector before reading the DOM.</summary>
    public string? WaitForSelector { get; init; }

    /// <summary>
    /// Browser mode only: hosts the page may not contact (analytics, telemetry). Their requests
    /// are never sent. A host also blocks its subdomains.
    /// </summary>
    public List<string> BlockedHosts { get; init; } = [];

    /// <summary>
    /// Browser mode only: requests per second for other hosts the page loads from, for example
    /// a CDN that serves the site's scripts. Hosts not listed get <see cref="RequestsPerSecond"/>.
    /// </summary>
    public Dictionary<string, double> HostRequestsPerSecond { get; init; } = [];

    public int MaxDepth { get; init; } = 3;

    public int MaxPages { get; init; } = 200;

    /// <summary>Requests per second for this domain, shared by ALL workers.</summary>
    public double RequestsPerSecond { get; init; } = 1;

    public int Burst { get; init; } = 1;

    /// <summary>Regexes; a URL must match one of them (if any are given) to be crawled.</summary>
    public List<string> IncludePatterns { get; init; } = [];

    /// <summary>Regexes; a URL matching any of them is skipped.</summary>
    public List<string> ExcludePatterns { get; init; } = [];

    /// <summary>
    /// CSS selector of the element holding the page title, searched in the whole page. When empty
    /// or not found, the title is the first h1 of the content, then the HTML &lt;title&gt;.
    /// </summary>
    public string? TitleSelector { get; init; }

    /// <summary>CSS selector of the main content; the whole body is used when empty.</summary>
    public string? ContentSelector { get; init; }

    /// <summary>Extra CSS selectors to delete before extracting content (site-specific ads, widgets).</summary>
    public List<string> RemoveSelectors { get; init; } = [];

    /// <summary>Site-specific structured fields, e.g. "price" -> ".product_main .price_color".</summary>
    public Dictionary<string, string> Fields { get; init; } = [];

    /// <summary>
    /// Phase 2 chunking: a regular expression for the paragraph that starts one record on a page
    /// that lists many (a CSU course: "CS 165 Title Credits: 4"). A record's blocks stay together.
    /// </summary>
    public string? ChunkStartPattern { get; init; }

    /// <summary>Free-text compliance notes (robots.txt / terms review), shown in docs.</summary>
    public string? ComplianceNotes { get; init; }

    public bool Enabled { get; init; } = true;

    public IEnumerable<string> EffectiveHosts() =>
        AllowedHosts.Count > 0 ? AllowedHosts : StartUrls.Select(u => new Uri(u).Host).Distinct();

    /// <summary>Is this host (or a parent domain of it) in <see cref="BlockedHosts"/>?</summary>
    public bool IsBlockedHost(string host) =>
        BlockedHosts.Any(b => host.Equals(b, StringComparison.OrdinalIgnoreCase) ||
                              host.EndsWith("." + b, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The rate for a request the browser page sends to <paramref name="host"/>: the value in
    /// <see cref="HostRequestsPerSecond"/> if the host is listed, otherwise <paramref name="pageRate"/>
    /// (the site's rate, already lowered by robots.txt Crawl-delay).
    /// </summary>
    public double RateForHost(string host, double pageRate) =>
        HostRequestsPerSecond.FirstOrDefault(h => h.Key.Equals(host, StringComparison.OrdinalIgnoreCase)) is { Key: not null } entry
            ? entry.Value
            : pageRate;

    /// <summary>Is this URL inside the crawl scope (domain + include/exclude rules)?</summary>
    public bool IsInScope(string normalizedUrl)
    {
        var host = new Uri(normalizedUrl).Host;
        if (!EffectiveHosts().Any(h => string.Equals(h, host, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (ExcludePatterns.Any(p => Regex.IsMatch(normalizedUrl, p, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100))))
        {
            return false;
        }

        return IncludePatterns.Count == 0 ||
               StartUrls.Contains(normalizedUrl) ||
               IncludePatterns.Any(p => Regex.IsMatch(normalizedUrl, p, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100)));
    }
}
