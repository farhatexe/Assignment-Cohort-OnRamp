using Microsoft.EntityFrameworkCore;
using Scraper.Core.Content;
using Scraper.Core.Urls;
using Scraper.Data;
using Scraper.Data.Entities;
using Scraper.IntegrationTests.Fixtures;

namespace Scraper.IntegrationTests.Data;

/// <summary>
/// The same storage tests run on PostgreSQL and on SQL Server (see the two subclasses below),
/// proving both providers behave identically.
/// </summary>
public abstract class CrawlStoreTests(DatabaseFixture fixture)
{
    private const string Site = "books";

    [Fact]
    public async Task Same_job_twice_stores_one_version_one_fetch_and_one_set_of_links()
    {
        var crawl = await StartCrawlAsync();
        var url = UniqueUrl();
        var outcome = Outcome(crawl.Id, url, "<h1>Dune</h1><p>A desert planet.</p><a href='/next'>Next</a>");

        await RegisterAsync(crawl.Id, url);
        var first = await SaveAsync(outcome);
        var second = await SaveAsync(outcome); // redelivered message / killed worker

        Assert.Equal(ChangeKind.New, first.Change);
        Assert.Equal(ChangeKind.Unchanged, second.Change);

        await using var db = fixture.CreateContext();
        var page = await db.Pages.SingleAsync(p => p.UrlHash == UrlNormalizer.Hash(url));
        var doc = await db.Documents.SingleAsync(d => d.PageId == page.Id);
        Assert.Equal(1, await db.DocumentVersions.CountAsync(v => v.DocumentId == doc.Id));
        Assert.Equal(1, await db.PageFetches.CountAsync(f => f.PageId == page.Id));
        Assert.Equal(1, await db.Links.CountAsync(l => l.SourcePageId == page.Id));
    }

    [Fact]
    public async Task Changed_content_adds_a_version_and_keeps_the_old_one()
    {
        var url = UniqueUrl();
        var crawl1 = await StartCrawlAsync();
        await SaveAsync(Outcome(crawl1.Id, url, "<h1>Dune</h1><p>Price 10</p>"));

        var crawl2 = await StartCrawlAsync();
        var result = await SaveAsync(Outcome(crawl2.Id, url, "<h1>Dune</h1><p>Price 12</p>"));

        Assert.Equal(ChangeKind.Changed, result.Change);
        Assert.Equal(2, result.Version);

        await using var db = fixture.CreateContext();
        var page = await db.Pages.SingleAsync(p => p.UrlHash == UrlNormalizer.Hash(url));
        var doc = await db.Documents.SingleAsync(d => d.PageId == page.Id);
        var versions = await db.DocumentVersions.Where(v => v.DocumentId == doc.Id).OrderBy(v => v.Version).ToListAsync();

        Assert.Equal([1, 2], versions.Select(v => v.Version));
        Assert.Contains("Price 10", versions[0].BlocksJson);
        Assert.Contains("Price 12", versions[1].BlocksJson);
        Assert.Equal(2, doc.Version);
    }

    [Fact]
    public async Task Unchanged_content_or_304_creates_no_version()
    {
        var url = UniqueUrl();
        const string html = "<h1>Emma</h1><p>Same text.</p>";
        await SaveAsync(Outcome((await StartCrawlAsync()).Id, url, html));

        var sameHash = await SaveAsync(Outcome((await StartCrawlAsync()).Id, url, html));
        var notModified = await SaveAsync(Outcome((await StartCrawlAsync()).Id, url, null, statusCode: 304));

        Assert.Equal(ChangeKind.Unchanged, sameHash.Change);
        Assert.Equal(ChangeKind.Unchanged, notModified.Change);

        await using var db = fixture.CreateContext();
        var page = await db.Pages.SingleAsync(p => p.UrlHash == UrlNormalizer.Hash(url));
        Assert.Equal(1, page.CurrentVersion);
    }

    [Fact]
    public async Task Removed_page_is_marked_not_deleted()
    {
        var url = UniqueUrl();
        await SaveAsync(Outcome((await StartCrawlAsync()).Id, url, "<h1>Gone soon</h1><p>x</p>"));

        await using (var db = fixture.CreateContext())
        {
            await new CrawlStore(db).MarkRemovedAsync((await StartCrawlAsync()).Id, Site, url, UrlNormalizer.Hash(url), 404, default);
        }

        await using var check = fixture.CreateContext();
        var page = await check.Pages.SingleAsync(p => p.UrlHash == UrlNormalizer.Hash(url));
        var doc = await check.Documents.SingleAsync(d => d.PageId == page.Id);
        Assert.True(page.IsRemoved);
        Assert.True(doc.IsRemoved);
        Assert.Equal(1, await check.DocumentVersions.CountAsync(v => v.DocumentId == doc.Id));
    }

    [Fact]
    public async Task Invalid_document_is_rejected_with_reason()
    {
        var crawl = await StartCrawlAsync();
        var url = UniqueUrl();
        await RegisterAsync(crawl.Id, url);

        var result = await SaveAsync(Outcome(crawl.Id, url, "<html><body><script>only script</script></body></html>"));

        Assert.True(result.Rejected);
        Assert.Contains(result.ValidationErrors, e => e.StartsWith("blocks:"));

        await using var db = fixture.CreateContext();
        var task = await db.CrawlTasks.SingleAsync(t => t.CrawlId == crawl.Id);
        Assert.Equal(CrawlTaskStatus.Rejected, task.Status);
        Assert.False(await db.Documents.AnyAsync(d => d.Url == url));
    }

    [Fact]
    public async Task Registering_a_url_twice_is_idempotent()
    {
        var crawl = await StartCrawlAsync();
        var url = UniqueUrl();

        Assert.True(await RegisterAsync(crawl.Id, url));
        Assert.False(await RegisterAsync(crawl.Id, url));
    }

    [Fact]
    public async Task Dead_letter_is_upserted_and_crawl_completes_when_nothing_is_pending()
    {
        var crawl = await StartCrawlAsync();
        var url = UniqueUrl();
        await RegisterAsync(crawl.Id, url);

        await using (var db = fixture.CreateContext())
        {
            var store = new CrawlStore(db);
            Assert.False(await store.TryCompleteCrawlAsync(crawl.Id, default));
            await store.AddDeadLetterAsync(crawl.Id, Site, url, UrlNormalizer.Hash(url), 0, 3, "HTTP 500", default);
            await store.AddDeadLetterAsync(crawl.Id, Site, url, UrlNormalizer.Hash(url), 0, 4, "HTTP 503", default);
            Assert.True(await store.TryCompleteCrawlAsync(crawl.Id, default));
        }

        await using var check = fixture.CreateContext();
        var dead = await check.DeadLetters.SingleAsync(d => d.CrawlId == crawl.Id);
        Assert.Equal(4, dead.Attempts);
        Assert.Equal("HTTP 503", dead.LastError);
        Assert.Equal(CrawlStatus.Completed, (await check.Crawls.SingleAsync(c => c.Id == crawl.Id)).Status);
    }

    [Fact]
    public async Task Index_dead_letter_sits_beside_the_crawl_one_and_leaves_the_crawl_task_alone()
    {
        var crawl = await StartCrawlAsync();
        var url = UniqueUrl();
        var hash = UrlNormalizer.Hash(url);
        await RegisterAsync(crawl.Id, url);

        await using (var db = fixture.CreateContext())
        {
            var store = new CrawlStore(db);
            await store.AddIndexDeadLetterAsync(crawl.Id, Site, url, hash, 2, "Model timeout", "{\"version\":1}", default);
            await store.AddIndexDeadLetterAsync(crawl.Id, Site, url, hash, 3, "Invalid JSON", "{\"version\":2}", default);
            Assert.Equal(CrawlTaskStatus.Queued, (await store.GetTaskAsync(crawl.Id, hash, default))!.Status);

            await store.AddDeadLetterAsync(crawl.Id, Site, url, hash, 0, 4, "HTTP 500", default);
            Assert.Equal(CrawlTaskStatus.DeadLettered, (await store.GetTaskAsync(crawl.Id, hash, default))!.Status);
        }

        await using var check = fixture.CreateContext();
        var dead = await check.DeadLetters.Where(d => d.CrawlId == crawl.Id).OrderBy(d => d.Kind).ToListAsync();
        Assert.Equal([JobKind.Crawl, JobKind.Index], dead.Select(d => d.Kind));
        Assert.Null(dead[0].Payload);
        Assert.Equal((3, "Invalid JSON", "{\"version\":2}"), (dead[1].Attempts, dead[1].LastError, dead[1].Payload));
    }

    [Fact]
    public async Task Phase2_tables_exist_only_on_PostgreSQL()
    {
        await using var db = fixture.CreateContext();
        foreach (var type in new[] { typeof(ModelCall), typeof(Chunk), typeof(EmbeddingCacheEntry), typeof(DocumentIndex) })
        {
            Assert.Equal(fixture.Provider == DatabaseProvider.PostgreSql, db.Model.FindEntityType(type) is not null);
        }
    }

    [Fact]
    public async Task Full_text_search_ranks_highlights_and_filters_by_site()
    {
        var token = "zebra" + Guid.NewGuid().ToString("N")[..6];
        var crawl = await StartCrawlAsync();
        await SaveAsync(Outcome(crawl.Id, UniqueUrl(), $"<h1>Striped {token}</h1><p>The {token} runs. <b>x</b> &lt;script&gt;</p>"));
        await SaveAsync(Outcome(crawl.Id, UniqueUrl(), $"<h1>Other</h1><p>Mentions {token} once.</p>"));
        await SaveAsync(Outcome(crawl.Id, UniqueUrl(), $"<h1>Other site</h1><p>{token}</p>", site: "other"));

        var result = await WaitForSearchAsync(token, null, expected: 3);
        Assert.Equal(3, result.Total);
        Assert.Contains("<mark>", result.Items[0].SnippetHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", string.Concat(result.Items.Select(i => i.SnippetHtml)), StringComparison.Ordinal);
        Assert.StartsWith("Striped", result.Items[0].Title, StringComparison.Ordinal); // title match ranks first

        var filtered = await WaitForSearchAsync(token, "other", expected: 1);
        Assert.Equal("other", Assert.Single(filtered.Items).SiteKey);

        await using var db = fixture.CreateContext();
        var paged = await fixture.CreateSearch(db).SearchAsync(token, null, page: 2, pageSize: 2, default);
        Assert.Single(paged.Items);
        Assert.Equal(3, paged.Total);
    }

    private async Task<Scraper.Data.Search.SearchResult> WaitForSearchAsync(string query, string? site, int expected)
    {
        // SQL Server populates its full-text index asynchronously, so give it a few seconds.
        for (var i = 0; ; i++)
        {
            await using var db = fixture.CreateContext();
            var result = await fixture.CreateSearch(db).SearchAsync(query, site, 1, 20, default);
            if (result.Total >= expected || i >= 60)
            {
                return result;
            }

            await Task.Delay(500);
        }
    }

    private async Task<Crawl> StartCrawlAsync()
    {
        await using var db = fixture.CreateContext();
        return await new CrawlStore(db).StartCrawlAsync(Site, "Full", 100, 3, "test", default);
    }

    private async Task<bool> RegisterAsync(Guid crawlId, string url)
    {
        await using var db = fixture.CreateContext();
        return await new CrawlStore(db).TryAddTaskAsync(crawlId, url, UrlNormalizer.Hash(url), 0, default);
    }

    private async Task<SaveResult> SaveAsync(FetchOutcome outcome)
    {
        await using var db = fixture.CreateContext();
        return await new CrawlStore(db).SaveFetchAsync(outcome, default);
    }

    private static string UniqueUrl() => $"https://books.example/item/{Guid.NewGuid():N}";

    private static FetchOutcome Outcome(Guid crawlId, string url, string? html, int statusCode = 200, string site = Site) => new(
        crawlId,
        site,
        url,
        UrlNormalizer.Hash(url),
        statusCode,
        NotModified: statusCode == 304,
        FetchMode: "Http",
        FetchedAt: DateTimeOffset.UtcNow,
        DurationMs: 5,
        Headers: new Dictionary<string, string> { ["content-type"] = "text/html" },
        RawHtml: html,
        ETag: null,
        LastModified: null,
        Cleaned: html is null ? null : HtmlCleaner.Clean(html, url));
}

[Collection(PostgresCollection.Name)]
public sealed class PostgresCrawlStoreTests(PostgresFixture fixture) : CrawlStoreTests(fixture);

[Collection(SqlServerCollection.Name)]
public sealed class SqlServerCrawlStoreTests(SqlServerFixture fixture) : CrawlStoreTests(fixture);
