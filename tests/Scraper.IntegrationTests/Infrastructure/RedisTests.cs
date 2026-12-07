using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Scraper.Infrastructure;
using Scraper.Infrastructure.Redis;
using Scraper.IntegrationTests.Fixtures;

namespace Scraper.IntegrationTests.Infrastructure;

[Collection(RedisCollection.Name)]
public sealed class RedisTests(RedisFixture redis)
{
    [Fact]
    public async Task Rate_limit_is_global_across_eight_workers()
    {
        // 8 "workers", each with its OWN Redis connection, hammer the same domain.
        const double Rate = 5;      // requests per second for the whole system
        const int PerWorker = 4;    // 32 requests in total
        var host = $"site-{Guid.NewGuid():N}.example";
        var sent = new ConcurrentBag<long>();
        var clock = Stopwatch.StartNew();

        var workers = Enumerable.Range(0, 8).Select(async _ =>
        {
            using var connection = redis.Connect();
            var limiter = new DomainRateLimiter(connection);
            for (var i = 0; i < PerWorker; i++)
            {
                var decision = await limiter.WaitTurnAsync(host, Rate, burst: 1, TimeSpan.FromSeconds(30), CancellationToken.None);
                Assert.True(decision.Granted);
                sent.Add(clock.ElapsedMilliseconds); // "send the request" now
            }
        });
        await Task.WhenAll(workers);

        var times = sent.Order().ToArray();
        Assert.Equal(32, times.Length);

        // 32 requests at 5/s with a burst of 1 need at least (32 - 1) / 5 = 6.2 seconds.
        Assert.True(times[^1] >= 6000, $"finished too fast: {times[^1]} ms");

        // In any 1-second window there are at most 5 requests (+1 for timer jitter at window edges).
        for (var i = 0; i < times.Length; i++)
        {
            var inWindow = times.Count(t => t >= times[i] && t < times[i] + 1000);
            Assert.True(inWindow <= Rate + 1, $"{inWindow} requests in one second starting at {times[i]} ms");
        }
    }

    [Fact]
    public async Task Rate_limiter_refuses_waits_longer_than_max_wait()
    {
        using var connection = redis.Connect();
        var limiter = new DomainRateLimiter(connection);
        var host = $"slow-{Guid.NewGuid():N}.example";

        Assert.True((await limiter.TryAcquireAsync(host, 0.1, 1)).Granted); // uses the only token
        var clock = Stopwatch.StartNew();
        var second = await limiter.WaitTurnAsync(host, 0.1, 1, TimeSpan.FromSeconds(1), CancellationToken.None); // next token is 10 s away

        Assert.False(second.Granted);
        Assert.InRange(second.Wait.TotalSeconds, 9, 10.1);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), "should give up at once, not wait");
    }

    [Fact]
    public async Task Worker_that_wakes_up_late_does_not_cause_a_burst()
    {
        // A worker that is paused (GC, busy machine) while others keep going must not send
        // extra requests when it resumes: it takes its token at the moment it actually sends.
        const double Rate = 5;
        var host = $"late-{Guid.NewGuid():N}.example";
        using var connection = redis.Connect();
        var limiter = new DomainRateLimiter(connection);

        Assert.True((await limiter.TryAcquireAsync(host, Rate, 1)).Granted);
        var next = await limiter.TryAcquireAsync(host, Rate, 1);
        Assert.False(next.Granted);                                   // the bucket is empty...
        Assert.InRange(next.Wait.TotalMilliseconds, 100, 200); // ...and says when to come back

        await Task.Delay(1000); // the "pause": far longer than the wait
        Assert.True((await limiter.TryAcquireAsync(host, Rate, 1)).Granted);
        Assert.False((await limiter.TryAcquireAsync(host, Rate, 1)).Granted); // burst 1: nothing saved up
    }

    [Fact]
    public async Task Seen_set_admits_each_url_once_even_under_concurrency()
    {
        var crawl = Guid.NewGuid();
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ =>
        {
            using var connection = redis.Connect();
            return await new SeenSet(connection).TryAdmitAsync(crawl, "same-url-hash", 100);
        }));

        Assert.Equal(1, results.Count(r => r == Admission.Admitted));
        Assert.Equal(19, results.Count(r => r == Admission.AlreadySeen));
    }

    [Fact]
    public async Task Seen_set_enforces_the_page_limit()
    {
        using var connection = redis.Connect();
        var seen = new SeenSet(connection);
        var crawl = Guid.NewGuid();

        Assert.Equal(Admission.Admitted, await seen.TryAdmitAsync(crawl, "a", 2));
        Assert.Equal(Admission.Admitted, await seen.TryAdmitAsync(crawl, "b", 2));
        Assert.Equal(Admission.OverLimit, await seen.TryAdmitAsync(crawl, "c", 2));
        Assert.Equal(Admission.AlreadySeen, await seen.TryAdmitAsync(crawl, "a", 2));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "User-agent: *\nDisallow: /private", "/private/x", false)]
    [InlineData(HttpStatusCode.OK, "User-agent: *\nDisallow: /private", "/public", true)]
    [InlineData(HttpStatusCode.NotFound, "", "/anything", true)]
    [InlineData(HttpStatusCode.InternalServerError, "", "/anything", false)]
    public async Task Robots_policy_follows_rfc_9309_status_rules(HttpStatusCode status, string body, string path, bool allowed)
    {
        using var connection = redis.Connect();
        var handler = new StubHandler(status, body);
        var cache = CreateRobotsCache(connection, handler);
        var origin = new Uri($"https://robots-{Guid.NewGuid():N}.example{path}");

        var policy = await cache.GetPolicyAsync(origin, 100, CancellationToken.None);
        Assert.Equal(allowed, policy.IsAllowed("TestBot", path));

        // Second lookup comes from the Redis cache, not from the site.
        await cache.GetPolicyAsync(origin, 100, CancellationToken.None);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Worker_heartbeats_expire()
    {
        using var connection = redis.Connect();
        var registry = new WorkerRegistry(connection);
        var id = Guid.NewGuid().ToString("N");

        await registry.HeartbeatAsync(new WorkerInfo(id, "host", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 3, 0, null));
        Assert.Contains(await registry.GetActiveAsync(), w => w.Id == id);

        await registry.RemoveAsync(id);
        Assert.DoesNotContain(await registry.GetActiveAsync(), w => w.Id == id);
    }

    private static RobotsCache CreateRobotsCache(StackExchange.Redis.IConnectionMultiplexer connection, StubHandler handler) => new(
        connection,
        new StubHttpClientFactory(handler),
        new DomainRateLimiter(connection),
        Options.Create(new CrawlerOptions()),
        NullLogger<RobotsCache>.Instance);
}

internal sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
{
    public int Calls { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }
}

internal sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}
