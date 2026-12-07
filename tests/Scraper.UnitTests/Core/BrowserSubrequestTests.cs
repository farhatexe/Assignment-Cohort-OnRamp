using Scraper.Core.Sites;
using Scraper.Infrastructure.Fetching;

namespace Scraper.UnitTests.Core;

/// <summary>What a browser page may load, at which rate, and which scripts are kept in memory.</summary>
public class BrowserSubrequestTests
{
    private static readonly SiteDefinition Site = new()
    {
        Key = "catalog",
        Name = "Catalog",
        StartUrls = ["https://catalog.example.edu/"],
        FetchMode = FetchMode.Browser,
        BlockedHosts = ["sentry.io", "analytics.example.com"],
        HostRequestsPerSecond = new() { ["static.cdn.example.com"] = 5 },
    };

    [Theory]
    [InlineData("sentry.io", true)]
    [InlineData("o451.ingest.us.sentry.io", true)] // subdomains are blocked too
    [InlineData("ANALYTICS.example.com", true)]
    [InlineData("notsentry.io", false)] // not a subdomain, just a similar name
    [InlineData("catalog.example.edu", false)]
    public void Blocks_listed_hosts_and_their_subdomains(string host, bool blocked) =>
        Assert.Equal(blocked, Site.IsBlockedHost(host));

    [Fact]
    public void Listed_hosts_get_their_own_rate_others_the_page_rate()
    {
        Assert.Equal(5, Site.RateForHost("static.cdn.example.com", 0.5));
        Assert.Equal(5, Site.RateForHost("STATIC.CDN.example.com", 0.5));
        Assert.Equal(0.5, Site.RateForHost("catalog.example.edu", 0.5));
        Assert.Equal(0.5, Site.RateForHost("api.example.com", 0.5));
    }

    [Fact]
    public void Keeps_a_cacheable_script_without_its_transfer_headers()
    {
        var cache = new ScriptCache();
        var body = "console.log(1)"u8.ToArray();

        Assert.True(cache.TryAdd("https://cdn/app.js", 200,
            [new("content-type", "text/javascript"), new("content-encoding", "gzip"), new("content-length", "40")], body));

        Assert.True(cache.TryGet("https://cdn/app.js", out var script));
        Assert.Equal(body, script.Body);
        Assert.Equal(["content-type"], script.Headers.Select(h => h.Key));
        Assert.Equal(body.Length, cache.Bytes);
    }

    [Theory]
    [InlineData(404, "public, max-age=60")]
    [InlineData(200, "no-store")]
    [InlineData(200, "no-cache")]
    [InlineData(200, "private, max-age=60")]
    public void Does_not_keep_failed_or_uncacheable_responses(int status, string cacheControl)
    {
        var cache = new ScriptCache();

        Assert.False(cache.TryAdd("https://cdn/app.js", status, [new("cache-control", cacheControl)], [1, 2, 3]));
        Assert.False(cache.TryGet("https://cdn/app.js", out _));
        Assert.Equal(0, cache.Bytes);
    }

    [Fact]
    public void Stops_adding_when_full()
    {
        var cache = new ScriptCache(maxBytes: 10);

        Assert.True(cache.TryAdd("https://cdn/a.js", 200, [], new byte[6]));
        Assert.False(cache.TryAdd("https://cdn/b.js", 200, [], new byte[6]));
        Assert.True(cache.TryAdd("https://cdn/c.js", 200, [], new byte[4]));
        Assert.Equal(10, cache.Bytes);
        Assert.Equal(2, cache.Count);
    }
}
