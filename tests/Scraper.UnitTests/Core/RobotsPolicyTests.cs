using Scraper.Core.Robots;

namespace Scraper.UnitTests.Core;

public class RobotsPolicyTests
{
    private static readonly RobotsPolicy Policy = RobotsPolicy.Parse(Fixture.Read("robots.txt"));

    [Theory]
    [InlineData("/books/1", true)]
    [InlineData("/private/secret.html", false)]
    [InlineData("/private/public-report.html", true)] // longer Allow rule wins
    [InlineData("/files/report.pdf", false)]          // wildcard + $ anchor
    [InlineData("/files/report.pdf?download=1", true)] // $ means "ends here"
    [InlineData("/robots.txt", true)]
    public void Generic_agent_follows_star_group(string path, bool allowed) =>
        Assert.Equal(allowed, Policy.IsAllowed("SomeCrawler/2.0", path));

    [Fact]
    public void Specific_group_overrides_star_group()
    {
        const string ua = "BookScraper/1.0 (+mailto:contact@example.com)";

        Assert.True(Policy.IsAllowed(ua, "/private/secret.html"));
        Assert.False(Policy.IsAllowed(ua, "/admin/users"));
        Assert.Null(Policy.CrawlDelaySeconds(ua));
    }

    [Fact]
    public void Disallow_all_group_blocks_everything()
    {
        Assert.False(Policy.IsAllowed("BadBot", "/"));
        Assert.False(Policy.IsAllowed("BadBot", "/anything"));
    }

    [Fact]
    public void Crawl_delay_is_read_for_the_matching_group() =>
        Assert.Equal(2, Policy.CrawlDelaySeconds("SomeCrawler"));

    [Fact]
    public void Empty_file_allows_everything() =>
        Assert.True(RobotsPolicy.Parse(string.Empty).IsAllowed("Any", "/x"));

    [Fact]
    public void Missing_and_unreachable_policies()
    {
        Assert.True(RobotsPolicy.AllowAll.IsAllowed("Any", "/x"));
        Assert.False(RobotsPolicy.DisallowAll.IsAllowed("Any", "/x"));
    }

    [Fact]
    public void Equal_length_rules_prefer_allow()
    {
        var policy = RobotsPolicy.Parse("User-agent: *\nDisallow: /page\nAllow: /page");
        Assert.True(policy.IsAllowed("x", "/page"));
    }
}
