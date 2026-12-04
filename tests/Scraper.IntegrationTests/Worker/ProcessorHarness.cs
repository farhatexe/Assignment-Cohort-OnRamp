using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Scraper.Core.Crawling;
using Scraper.Core.Sites;
using Scraper.Data;
using Scraper.Infrastructure;
using Scraper.Infrastructure.Crawling;
using Scraper.Infrastructure.Fetching;
using Scraper.Infrastructure.Queue;
using Scraper.Infrastructure.Redis;
using Scraper.Infrastructure.Sites;
using Scraper.IntegrationTests.Fixtures;
using StackExchange.Redis;

namespace Scraper.IntegrationTests.Worker;

/// <summary>
/// Real PostgreSQL + real Redis + the real processor; the website is a scripted fake
/// (<see cref="FakeSite"/>) and published jobs are recorded instead of sent to RabbitMQ.
/// </summary>
public sealed class ProcessorHarness : IAsyncDisposable
{
    private readonly ServiceProvider _services;

    public ProcessorHarness(DatabaseFixture db, RedisFixture redis, int maxAttempts = 3, int timeoutMs = 2000)
    {
        Host = $"site-{Guid.NewGuid():N}.test";
        Site = new SiteDefinition
        {
            Key = "test",
            Name = "Test site",
            StartUrls = [$"https://{Host}/"],
            RequestsPerSecond = 1000,
            Burst = 100,
            MaxDepth = 2,
            MaxPages = 50,
        };

        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<CrawlerOptions>(o =>
        {
            o.UserAgent = "TestBot/1.0 (+mailto:test@example.com)";
            o.MaxAttempts = maxAttempts;
            o.BaseDelaySeconds = 0.5;
            o.MaxDelaySeconds = 5;
        });
        services.AddDbContext<ScraperDbContext>(o => DatabaseSetup.Configure(o, db.Provider, db.ConnectionString));
        services.AddScoped<CrawlStore>();
        services.AddSingleton<IConnectionMultiplexer>(_ => redis.Connect());
        services.AddSingleton<SeenSet>();
        services.AddSingleton<DomainRateLimiter>();
        services.AddSingleton<RobotsCache>();
        services.AddSingleton(new SiteCatalog([Site]));
        services.AddSingleton<IJobPublisher>(Published);
        services.AddSingleton<IHttpClientFactory>(new FakeClientFactory(Web, TimeSpan.FromMilliseconds(timeoutMs)));
        services.AddSingleton<IPageFetcher, HttpPageFetcher>();
        services.AddScoped<CrawlCoordinator>();
        services.AddScoped<CrawlJobProcessor>();
        _services = services.BuildServiceProvider();
    }

    public string Host { get; }

    public SiteDefinition Site { get; }

    public FakeSite Web { get; } = new();

    public RecordingPublisher Published { get; } = new();

    public string Url(string path) => $"https://{Host}{path}";

    public async Task<Scraper.Data.Entities.Crawl> StartCrawlAsync(CrawlMode mode = CrawlMode.Full)
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CrawlCoordinator>()
            .StartCrawlAsync(Site.Key, mode, null, null, "test", default);
    }

    public async Task<JobOutcome> ProcessAsync(CrawlJob job, bool redelivered = false)
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CrawlJobProcessor>().ProcessAsync(job, redelivered, default);
    }

    public async Task<T> QueryAsync<T>(Func<ScraperDbContext, Task<T>> query)
    {
        await using var scope = _services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<ScraperDbContext>());
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();
}

/// <summary>A fake website: each path returns a scripted response; calls are counted.</summary>
public sealed class FakeSite : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, Func<HttpRequestMessage, Task<HttpResponseMessage>>> _routes = new();
    private readonly ConcurrentDictionary<string, int> _calls = new();

    public FakeSite() => Html("/robots.txt", "User-agent: *\nDisallow: /private", "text/plain");

    public void Route(string path, Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) => _routes[path] = handler;

    public void Html(string path, string body, string contentType = "text/html") =>
        Route(path, _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, null, contentType) }));

    public void Status(string path, HttpStatusCode status, Action<HttpResponseMessage>? configure = null) =>
        Route(path, _ =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(string.Empty) };
            configure?.Invoke(response);
            return Task.FromResult(response);
        });

    public int Calls(string path) => _calls.GetValueOrDefault(path);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.PathAndQuery;
        _calls.AddOrUpdate(path, 1, (_, n) => n + 1);
        // WaitAsync honors the client's timeout/cancellation, like a real network connection does.
        return _routes.TryGetValue(path, out var handler)
            ? handler(request).WaitAsync(cancellationToken)
            : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}

public sealed class FakeClientFactory(HttpMessageHandler handler, TimeSpan timeout) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { Timeout = timeout };
}

public sealed class RecordingPublisher : IJobPublisher
{
    public ConcurrentQueue<(CrawlJob Job, TimeSpan? Delay)> Jobs { get; } = new();

    public Task PublishAsync(CrawlJob job, TimeSpan? delay = null, CancellationToken ct = default)
    {
        Jobs.Enqueue((job, delay));
        return Task.CompletedTask;
    }
}
