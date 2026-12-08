using Scraper.Core.Urls;

namespace Scraper.UnitTests.Core;

public class UrlNormalizerTests
{
    [Theory]
    [InlineData("HTTP://Example.COM/a/b/", "http://example.com/a/b")]
    [InlineData("https://example.com:443/x", "https://example.com/x")]
    [InlineData("http://example.com:8080/x", "http://example.com:8080/x")]
    [InlineData("https://example.com/page#section", "https://example.com/page")]
    [InlineData("https://example.com/?b=2&a=1", "https://example.com/?a=1&b=2")]
    [InlineData("https://example.com/p?utm_source=news&id=5&fbclid=abc", "https://example.com/p?id=5")]
    [InlineData("https://example.com/a/./b/../c", "https://example.com/a/c")]
    [InlineData("https://example.com", "https://example.com/")]
    [InlineData("https://example.com/?", "https://example.com/")]
    public void Normalizes_absolute_urls(string input, string expected) =>
        Assert.Equal(expected, UrlNormalizer.Normalize(input));

    [Theory]
    [InlineData("../page-2.html", "https://books.example/catalogue/page-2.html")]
    [InlineData("/about/", "https://books.example/about")]
    [InlineData("detail.html?id=1#top", "https://books.example/catalogue/sub/detail.html?id=1")]
    public void Resolves_relative_urls(string href, string expected) =>
        Assert.Equal(expected, UrlNormalizer.Normalize(href, new Uri("https://books.example/catalogue/sub/index.html")));

    [Theory]
    [InlineData("#top")]
    [InlineData("javascript:void(0)")]
    [InlineData("mailto:someone@example.com")]
    [InlineData("ftp://example.com/file")]
    [InlineData("")]
    [InlineData(null)]
    public void Rejects_non_crawlable_links(string? href) =>
        Assert.Null(UrlNormalizer.Normalize(href, new Uri("https://example.com/")));

    [Fact]
    public void Same_page_spelled_differently_gets_same_hash()
    {
        var a = UrlNormalizer.Normalize("HTTPS://Example.com/Books/?b=1&a=2#x")!;
        var b = UrlNormalizer.Normalize("https://example.com/Books?a=2&b=1")!;

        Assert.Equal(a, b);
        Assert.Equal(UrlNormalizer.Hash(a), UrlNormalizer.Hash(b));
        Assert.Equal(64, UrlNormalizer.Hash(a).Length);
    }

    [Theory]
    [InlineData("https://ocw.mit.edu/search/?t=Social+Science")]
    [InlineData("https://ocw.mit.edu/search/?t=Social%20Science")]
    public void A_space_in_the_query_is_spelled_one_way(string url) =>
        Assert.Equal("https://ocw.mit.edu/search?t=Social%20Science", UrlNormalizer.Normalize(url));

    [Fact]
    public void Percent_escapes_are_upper_cased() =>
        Assert.Equal(
            UrlNormalizer.Normalize("https://example.com/s?t=Atomic%2C%20Optics"),
            UrlNormalizer.Normalize("https://example.com/s?t=Atomic%2c+Optics"));

    [Fact]
    public void Path_case_is_preserved()
    {
        // Paths are case-sensitive on most servers, only scheme and host are lower-cased.
        Assert.Equal("https://example.com/Books", UrlNormalizer.Normalize("https://EXAMPLE.com/Books"));
    }
}
