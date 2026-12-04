using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Scraper.Core.Content;
using Scraper.Core.Crawling;
using Scraper.Core.Urls;
using Scraper.Data.Entities;
using Scraper.Infrastructure.Crawling;
using Scraper.IntegrationTests.Fixtures;
using Scraper.IntegrationTests.Worker;

namespace Scraper.IntegrationTests.TestSite;

/// <summary>
/// The real processor crawls the real test site, using the site definitions we ship in
/// config/sites.json: the catalog (500+ pages), the editable pages (versioning) and the
/// fault scenarios.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class TestSiteCrawlTests(PostgresFixture db, RedisFixture redis) : IClassFixture<RedisFixture>
{
    [Fact]
    public async Task Catalog_has_more_than_500_pages_within_the_configured_depth()
    {
        await using var site = await TestSiteHost.StartAsync();
        var catalog = TestSiteHost.ShippedSite("testsite-catalog");
        using var http = new HttpClient(site.Handler);

        // Breadth-first walk with the same scope rules and depth limit the crawler uses.
        var seen = new HashSet<string>();
        var frontier = catalog.StartUrls.Select(u => UrlNormalizer.Normalize(u)!).ToList();
        seen.UnionWith(frontier);
        for (var depth = 0; depth <= catalog.MaxDepth && frontier.Count > 0; depth++)
        {
            var next = new List<string>();
            foreach (var url in frontier)
            {
                var page = HtmlCleaner.Clean(await http.GetStringAsync(url), url, catalog);
                next.AddRange(page.Links.Select(l => l.TargetUrl).Where(u => catalog.IsInScope(u) && seen.Add(u)));
            }

            frontier = next;
        }

        Assert.Equal(600 + 24, seen.Count);
        Assert.True(catalog.MaxPages >= seen.Count, "maxPages in sites.json must cover the whole catalog");
    }

    [Fact]
    public async Task Catalog_crawl_stores_documents_with_site_fields_and_respects_robots()
    {
        await using var site = await TestSiteHost.StartAsync();
        await using var h = new ProcessorHarness(db, redis, site: TestSiteHost.ShippedSite("testsite-catalog"), web: site.Handler);
        var crawl = await h.StartCrawlAsync(maxPages: 80);

        var results = await h.RunUntilIdleAsync(workers: 4);

        Assert.DoesNotContain(results, r => r.Outcome is JobOutcome.DeadLettered);
        var tasks = await h.QueryAsync(c => c.CrawlTasks.Where(t => t.CrawlId == crawl.Id).ToListAsync());
        Assert.Equal(80, tasks.Count(t => t.Status == CrawlTaskStatus.Succeeded));
        Assert.DoesNotContain(site.Log.Entries, e => e.Path.StartsWith("/private", StringComparison.Ordinal));
        Assert.Equal(CrawlStatus.Completed, await h.QueryAsync(c => c.Crawls.Where(x => x.Id == crawl.Id).Select(x => x.Status).SingleAsync()));

        var item = await h.QueryAsync(c => c.Documents.SingleAsync(d => d.Url == $"http://{h.Host}:8080/catalog/items/7"));
        Assert.Equal("Solar Lamp 7", item.Title);
        var fields = JsonSerializer.Deserialize<Dictionary<string, string>>(item.FieldsJson)!;
        Assert.Equal("$7.59", fields["price"]);
        Assert.Equal("SKU-00007", fields["sku"]);
        Assert.Equal("Electronics", fields["category"]);
        var blocks = JsonSerializer.Deserialize<List<ContentBlock>>(item.BlocksJson, JsonSerializerOptions.Web)!;
        Assert.Contains(blocks, b => b.Type == BlockTypes.Table);
        Assert.Contains(blocks, b => b.Type == BlockTypes.List);
        Assert.DoesNotContain("Scraper test site", item.PlainText, StringComparison.Ordinal); // footer removed
    }

    [Fact]
    public async Task Editing_and_deleting_pages_between_crawls_creates_versions_and_marks_removed()
    {
        var folder = Directory.CreateTempSubdirectory("testsite-pages-").FullName;
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "pages")))
        {
            File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        }

        await using var site = await TestSiteHost.StartAsync(folder);
        await using var h = new ProcessorHarness(db, redis, site: TestSiteHost.ShippedSite("testsite-pages"), web: site.Handler);
        var priceListUrl = $"http://{h.Host}:8080/pages/price-list";
        var openingHoursUrl = $"http://{h.Host}:8080/pages/opening-hours";
        var announcementUrl = $"http://{h.Host}:8080/pages/announcement";

        // First crawl: index + 3 pages.
        await h.StartCrawlAsync();
        await h.RunUntilIdleAsync();
        Assert.Equal(4, await h.QueryAsync(c => c.Documents.CountAsync(d => d.SiteKey == h.Site.Key)));

        // Change one page, delete another, then re-crawl incrementally.
        var priceList = Path.Combine(folder, "price-list.html");
        await File.WriteAllTextAsync(priceList, (await File.ReadAllTextAsync(priceList)).Replace("$19.99", "$24.99", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(priceList, DateTime.UtcNow.AddMinutes(1));
        File.Delete(Path.Combine(folder, "announcement.html"));
        site.Log.Clear();

        var second = await h.StartCrawlAsync(CrawlMode.Incremental);
        await h.RunUntilIdleAsync();

        var changed = await h.QueryAsync(c => c.Documents.SingleAsync(d => d.Url == priceListUrl));
        Assert.Equal(2, changed.Version);
        Assert.Contains("$24.99", changed.PlainText, StringComparison.Ordinal);
        Assert.Equal(2, await h.QueryAsync(c => c.DocumentVersions.CountAsync(v => v.DocumentId == changed.Id)));

        var unchanged = await h.QueryAsync(c => c.Documents.SingleAsync(d => d.Url == openingHoursUrl));
        Assert.Equal(1, unchanged.Version);
        Assert.Contains(site.Log.Entries, e => e.Path == "/pages/opening-hours" && e.Status == 304);

        var removed = await h.QueryAsync(c => c.Pages.SingleAsync(p => p.Url == announcementUrl));
        Assert.True(removed.IsRemoved);
        Assert.True(await h.QueryAsync(c => c.Documents.AnyAsync(d => d.Url == announcementUrl)), "removed pages keep their document");
        Assert.Equal(CrawlTaskStatus.Removed, await StatusAsync(h, second.Id, announcementUrl));
    }

    [Fact]
    public async Task Fault_scenarios_end_as_expected()
    {
        await using var site = await TestSiteHost.StartAsync();
        await using var h = new ProcessorHarness(db, redis, maxAttempts: 3, timeoutMs: 1500,
            site: TestSiteHost.ShippedSite("testsite-faults"), web: site.Handler);
        var crawl = await h.StartCrawlAsync();

        await h.RunUntilIdleAsync();

        var tasks = await h.QueryAsync(c => c.CrawlTasks.Where(t => t.CrawlId == crawl.Id).ToListAsync());
        CrawlTask Task(string path) => tasks.Single(t => new Uri(t.Url).PathAndQuery.StartsWith(path, StringComparison.Ordinal));

        // Throttled twice, then OK on the third attempt; the retry waited for Retry-After.
        Assert.Equal(CrawlTaskStatus.Succeeded, Task("/faults/fail/429").Status);
        Assert.Equal(3, Task("/faults/fail/429").Attempts);
        Assert.Contains(h.Published.Jobs, j => j.Job.Url.Contains("/faults/fail/429", StringComparison.Ordinal)
                                               && j.Job.Attempt > 1 && j.Delay >= TimeSpan.FromSeconds(3));

        Assert.Equal(CrawlTaskStatus.Succeeded, Task("/faults/fail/503").Status);   // 503 twice, then OK
        Assert.Equal(CrawlTaskStatus.Succeeded, Task("/faults/slow/30000").Status); // timeout once, then OK
        Assert.Equal(CrawlTaskStatus.Redirected, Task("/faults/moved").Status);
        Assert.Equal(CrawlTaskStatus.Succeeded, Task("/faults/ok").Status);
        Assert.Equal(CrawlTaskStatus.Removed, Task("/faults/missing").Status);
        Assert.Equal(CrawlTaskStatus.SkippedRobots, Task("/private/hidden").Status);
        Assert.DoesNotContain(site.Log.Entries, e => e.Path.StartsWith("/private", StringComparison.Ordinal));

        // Always failing: dead-letter queue with the last error, after maxAttempts tries.
        var dead = await h.QueryAsync(c => c.DeadLetters.Where(d => d.CrawlId == crawl.Id).ToListAsync());
        Assert.Equal(2, dead.Count);
        var http500 = dead.Single(d => d.Url.Contains("/faults/fail/500", StringComparison.Ordinal));
        Assert.Equal(("HTTP 500", 3), (http500.LastError, http500.Attempts));
        var timeout = dead.Single(d => d.Url.Contains("/faults/slow/60000", StringComparison.Ordinal));
        Assert.Contains("timeout", timeout.LastError, StringComparison.OrdinalIgnoreCase);
    }

    private static Task<CrawlTaskStatus> StatusAsync(ProcessorHarness h, Guid crawlId, string url) =>
        h.QueryAsync(c => c.CrawlTasks.Where(t => t.CrawlId == crawlId && t.Url == url).Select(t => t.Status).SingleAsync());
}
