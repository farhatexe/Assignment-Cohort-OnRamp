using System.Net;
using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Scraper.Core.Crawling;
using Scraper.Core.Urls;
using Scraper.Data.Entities;
using Scraper.Infrastructure.Crawling;
using Scraper.IntegrationTests.Fixtures;

namespace Scraper.IntegrationTests.Worker;

/// <summary>The failure scenarios of Task 3.2, plus the normal paths, end to end through the processor.</summary>
[Collection(PostgresCollection.Name)]
public sealed class CrawlJobProcessorTests(PostgresFixture db, RedisFixture redis) : IClassFixture<RedisFixture>
{
    [Fact]
    public async Task Page_is_stored_and_only_in_scope_links_are_queued()
    {
        await using var h = new ProcessorHarness(db, redis);
        h.Web.Html("/", "<h1>Home</h1><p>Welcome</p><a href='/a'>A</a><a href='/b'>B</a><a href='https://elsewhere.test/x'>Out</a>");
        var crawl = await h.StartCrawlAsync();
        var root = h.Published.Jobs.Single().Job;

        Assert.Equal(JobOutcome.Done, await h.ProcessAsync(root));

        var children = h.Published.Jobs.Skip(1).Select(j => j.Job).ToList();
        Assert.Equal([h.Url("/a"), h.Url("/b")], children.Select(j => j.Url).Order());
        Assert.All(children, j => Assert.Equal(1, j.Depth));
        Assert.Equal(CrawlTaskStatus.Succeeded, await TaskStatusAsync(h, crawl.Id, h.Url("/")));
        Assert.True(await h.QueryAsync(c => c.Documents.AnyAsync(d => d.Url == h.Url("/") && d.Title == "Home")));
    }

    [Fact]
    public async Task Throttled_429_is_retried_after_retry_after()
    {
        await using var h = new ProcessorHarness(db, redis);
        h.Web.Status("/", HttpStatusCode.TooManyRequests, r => r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3)));
        var crawl = await h.StartCrawlAsync();

        Assert.Equal(JobOutcome.Retried, await h.ProcessAsync(h.Published.Jobs.Single().Job));

        var (retry, delay) = h.Published.Jobs.Last();
        Assert.Equal(2, retry.Attempt);
        Assert.Equal("HTTP 429", retry.LastError);
        Assert.True(delay >= TimeSpan.FromSeconds(3), $"delay {delay} ignores Retry-After");
        Assert.Equal(CrawlTaskStatus.Retrying, await TaskStatusAsync(h, crawl.Id, h.Url("/")));
    }

    [Fact]
    public async Task Url_that_always_fails_goes_to_the_dead_letter_queue_after_N_attempts()
    {
        await using var h = new ProcessorHarness(db, redis, maxAttempts: 3);
        h.Web.Status("/", HttpStatusCode.InternalServerError);
        var crawl = await h.StartCrawlAsync();
        var job = h.Published.Jobs.Single().Job;

        var outcomes = new List<JobOutcome>();
        for (var i = 0; i < 3; i++)
        {
            outcomes.Add(await h.ProcessAsync(job));
            job = h.Published.Jobs.Last().Job; // the re-published retry
        }

        Assert.Equal([JobOutcome.Retried, JobOutcome.Retried, JobOutcome.DeadLettered], outcomes);
        Assert.Equal(3, h.Web.Calls("/"));

        var dead = await h.QueryAsync(c => c.DeadLetters.SingleAsync(d => d.CrawlId == crawl.Id));
        Assert.Equal(3, dead.Attempts);
        Assert.Equal("HTTP 500", dead.LastError);
        Assert.Equal(h.Url("/"), dead.Url);
        Assert.Equal(CrawlStatus.Completed, await h.QueryAsync(c => c.Crawls.Where(x => x.Id == crawl.Id).Select(x => x.Status).SingleAsync()));
    }

    [Fact]
    public async Task Network_timeout_is_retried_with_backoff()
    {
        await using var h = new ProcessorHarness(db, redis, timeoutMs: 200);
        h.Web.Route("/", async _ =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        await h.StartCrawlAsync();

        Assert.Equal(JobOutcome.Retried, await h.ProcessAsync(h.Published.Jobs.Single().Job));

        var (retry, delay) = h.Published.Jobs.Last();
        Assert.StartsWith("TimeoutException", retry.LastError);
        Assert.InRange(delay!.Value.TotalSeconds, 0.1, 5);
    }

    [Fact]
    public async Task Timeout_then_success_stores_the_page()
    {
        await using var h = new ProcessorHarness(db, redis, timeoutMs: 200);
        var calls = 0;
        h.Web.Route("/", async _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<h1>Back</h1><p>ok</p>", null, "text/html") };
        });
        await h.StartCrawlAsync();

        Assert.Equal(JobOutcome.Retried, await h.ProcessAsync(h.Published.Jobs.Single().Job));
        Assert.Equal(JobOutcome.Done, await h.ProcessAsync(h.Published.Jobs.Last().Job));
    }

    [Fact]
    public async Task Fetcher_failure_is_retried_with_backoff_then_dead_lettered()
    {
        // Not a network error: e.g. the browser service is down or its driver cannot start.
        // It must not escape the retry logic (it once caused a tight redelivery loop).
        await using var h = new ProcessorHarness(db, redis, maxAttempts: 3);
        h.Web.Route("/", _ => throw new InvalidOperationException("driver could not start"));
        var crawl = await h.StartCrawlAsync();
        var job = h.Published.Jobs.Single().Job;

        var outcomes = new List<JobOutcome>();
        for (var i = 0; i < 3; i++)
        {
            outcomes.Add(await h.ProcessAsync(job));
            job = h.Published.Jobs.Last().Job;
        }

        Assert.Equal([JobOutcome.Retried, JobOutcome.Retried, JobOutcome.DeadLettered], outcomes);
        Assert.All(h.Published.Jobs.Skip(1), j => Assert.True(j.Delay > TimeSpan.Zero, "retries must wait (backoff)"));
        var dead = await h.QueryAsync(c => c.DeadLetters.SingleAsync(d => d.CrawlId == crawl.Id));
        Assert.Equal(3, dead.Attempts);
        Assert.Contains("InvalidOperationException: driver could not start", dead.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Robots_disallowed_url_is_never_fetched()
    {
        await using var h = new ProcessorHarness(db, redis);
        h.Web.Html("/private/page", "<h1>secret</h1>");
        var crawl = await h.StartCrawlAsync();

        var outcome = await h.ProcessAsync(new CrawlJob(crawl.Id, "test", h.Url("/private/page"), 1));

        Assert.Equal(JobOutcome.Skipped, outcome);
        Assert.Equal(0, h.Web.Calls("/private/page"));
        Assert.Equal(CrawlTaskStatus.SkippedRobots, await TaskStatusAsync(h, crawl.Id, h.Url("/private/page")));
    }

    [Fact]
    public async Task Duplicate_delivery_of_a_finished_job_is_skipped()
    {
        await using var h = new ProcessorHarness(db, redis);
        h.Web.Html("/", "<h1>Once</h1><p>x</p>");
        await h.StartCrawlAsync();
        var job = h.Published.Jobs.Single().Job;

        Assert.Equal(JobOutcome.Done, await h.ProcessAsync(job));
        Assert.Equal(JobOutcome.Skipped, await h.ProcessAsync(job, redelivered: true));
        Assert.Equal(1, h.Web.Calls("/"));
    }

    [Fact]
    public async Task Redelivered_job_republishes_children_a_crashed_worker_may_have_lost()
    {
        await using var h = new ProcessorHarness(db, redis);
        h.Web.Html("/", "<h1>Home</h1><p>x</p><a href='/a'>A</a>");
        var crawl = await h.StartCrawlAsync();
        var job = h.Published.Jobs.Single().Job;
        await h.ProcessAsync(job);
        var before = h.Published.Jobs.Count(j => j.Job.Url == h.Url("/a"));

        // Simulate: the worker crashed after storing but before acking, so the job comes back.
        await h.QueryAsync(c => c.CrawlTasks.Where(t => t.CrawlId == crawl.Id && t.Url == h.Url("/"))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, CrawlTaskStatus.Queued)));
        await h.ProcessAsync(job, redelivered: true);

        Assert.Equal(before + 1, h.Published.Jobs.Count(j => j.Job.Url == h.Url("/a")));
        Assert.Equal(1, await h.QueryAsync(c => c.DocumentVersions.CountAsync(v => v.Title == "Home" &&
            c.Documents.Any(d => d.Id == v.DocumentId && d.Url == h.Url("/")))));
    }

    [Fact]
    public async Task Page_that_disappears_is_marked_removed()
    {
        await using var h = new ProcessorHarness(db, redis);
        h.Web.Html("/", "<h1>Here</h1><p>x</p>");
        await h.StartCrawlAsync();
        await h.ProcessAsync(h.Published.Jobs.Single().Job);

        h.Web.Status("/", HttpStatusCode.NotFound);
        var crawl2 = await h.StartCrawlAsync();
        Assert.Equal(JobOutcome.Done, await h.ProcessAsync(h.Published.Jobs.Last().Job));

        Assert.True(await h.QueryAsync(c => c.Pages.Where(p => p.Url == h.Url("/")).Select(p => p.IsRemoved).SingleAsync()));
        Assert.Equal(CrawlTaskStatus.Removed, await TaskStatusAsync(h, crawl2.Id, h.Url("/")));
    }

    [Fact]
    public async Task Incremental_crawl_uses_etag_and_follows_stored_links_on_304()
    {
        await using var h = new ProcessorHarness(db, redis);
        h.Web.Route("/", request =>
        {
            if (request.Headers.IfNoneMatch.Any(t => t.Tag == "\"v1\""))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<h1>Home</h1><p>x</p><a href='/a'>A</a>", null, "text/html"),
            };
            response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            return Task.FromResult(response);
        });

        await h.StartCrawlAsync();
        await h.ProcessAsync(h.Published.Jobs.Single().Job);

        var crawl2 = await h.StartCrawlAsync(CrawlMode.Incremental);
        var rootJob = h.Published.Jobs.Last().Job;
        Assert.Equal(JobOutcome.Done, await h.ProcessAsync(rootJob));

        Assert.Equal(CrawlTaskStatus.Unchanged, await TaskStatusAsync(h, crawl2.Id, h.Url("/")));
        Assert.Contains(h.Published.Jobs, j => j.Job.CrawlId == crawl2.Id && j.Job.Url == h.Url("/a"));
        Assert.Equal(1, await h.QueryAsync(c => c.Pages.Where(p => p.Url == h.Url("/")).Select(p => p.CurrentVersion).SingleAsync()));
    }

    [Fact]
    public async Task Redirect_target_is_queued_as_its_own_url()
    {
        await using var h = new ProcessorHarness(db, redis);
        h.Web.Status("/", HttpStatusCode.MovedPermanently, r => r.Headers.Location = new Uri("/home", UriKind.Relative));
        var crawl = await h.StartCrawlAsync();

        Assert.Equal(JobOutcome.Done, await h.ProcessAsync(h.Published.Jobs.Single().Job));

        Assert.Contains(h.Published.Jobs, j => j.Job.Url == h.Url("/home"));
        Assert.Equal(CrawlTaskStatus.Redirected, await TaskStatusAsync(h, crawl.Id, h.Url("/")));
    }

    [Fact]
    public async Task Redirect_that_only_adds_a_trailing_slash_is_followed_in_place()
    {
        // /a and /a/ normalize to the same URL, so queueing the target would drop it as already seen.
        await using var h = new ProcessorHarness(db, redis);
        h.Web.Html("/", "<h1>Home</h1><p>x</p><a href='/a/'>A</a>");
        h.Web.Status("/a", HttpStatusCode.MovedPermanently, r => r.Headers.Location = new Uri("/a/", UriKind.Relative));
        h.Web.Html("/a/", "<h1>Page A</h1><p>Content of A.</p>");
        var crawl = await h.StartCrawlAsync();
        await h.ProcessAsync(h.Published.Jobs.Single().Job);
        var jobA = h.Published.Jobs.Single(j => j.Job.Url == h.Url("/a")).Job;
        var published = h.Published.Jobs.Count;

        Assert.Equal(JobOutcome.Done, await h.ProcessAsync(jobA));

        Assert.Equal(1, h.Web.Calls("/a"));
        Assert.Equal(1, h.Web.Calls("/a/"));
        Assert.Equal(published, h.Published.Jobs.Count); // nothing queued again
        Assert.Equal(CrawlTaskStatus.Succeeded, await TaskStatusAsync(h, crawl.Id, h.Url("/a")));
        Assert.Equal("Page A", await h.QueryAsync(c => c.Documents.Where(d => d.Url == h.Url("/a")).Select(d => d.Title).SingleAsync()));
    }

    private static Task<CrawlTaskStatus> TaskStatusAsync(ProcessorHarness h, Guid crawlId, string url)
    {
        var hash = UrlNormalizer.Hash(UrlNormalizer.Normalize(url)!);
        return h.QueryAsync(c => c.CrawlTasks.Where(t => t.CrawlId == crawlId && t.UrlHash == hash).Select(t => t.Status).SingleAsync());
    }
}
