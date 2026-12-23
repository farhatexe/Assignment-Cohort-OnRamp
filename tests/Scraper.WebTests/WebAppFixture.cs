using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Scraper.Web.Api;

namespace Scraper.WebTests;

/// <summary>A scripted stand-in for Scraper.Api. Routes are "METHOD /path" (query string ignored).</summary>
public sealed class FakeApi : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> _routes = new();

    public ConcurrentQueue<(string Route, string Query, string? Body, string? Token)> Requests { get; } = new();

    public void Json(string route, object body, HttpStatusCode status = HttpStatusCode.OK) =>
        _routes[route] = _ => new HttpResponseMessage(status) { Content = JsonContent.Create(body) };

    public void Status(string route, HttpStatusCode status) =>
        _routes[route] = _ => new HttpResponseMessage(status) { Content = new StringContent(string.Empty) };

    public void Throw(string route) => _routes[route] = _ => throw new HttpRequestException("connection refused");

    /// <summary>What HttpClient throws when its own timeout passes.</summary>
    public void TimeOut(string route) => _routes[route] = _ => throw new TaskCanceledException("timeout", new TimeoutException());

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var route = $"{request.Method} {request.RequestUri!.AbsolutePath}";
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Enqueue((route, request.RequestUri.Query, body, request.Headers.Authorization?.Parameter));
        return _routes.TryGetValue(route, out var handler) ? handler(request) : new HttpResponseMessage(HttpStatusCode.NotFound);
    }
}

/// <summary>The real web UI, hosted in memory, talking to <see cref="FakeApi"/>.</summary>
public sealed class WebApp : IDisposable
{
    private readonly WebApplicationFactory<Program> _factory;

    public WebApp()
    {
        Api.Json("POST /auth/token", new LoginResponse("admin-token", "admin", "admin", DateTimeOffset.UtcNow.AddHours(1)));
        Api.Json("GET /stats", Sample.Stats);
        Api.Json("GET /sites", Sample.Sites);
        Api.Json("GET /dlq", new Paged<DeadLetterInfo>(Sample.DeadLetters, 1, 1, 50));
        Api.Json($"GET /crawls/{Sample.CrawlId}", Sample.Progress);

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Api:BaseUrl", "http://api.test/")
            .ConfigureTestServices(s => s.AddHttpClient<ApiClient>().ConfigurePrimaryHttpMessageHandler(() => Api)));
    }

    public FakeApi Api { get; } = new();

    public HttpClient Client(bool followRedirects = false) =>
        _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = followRedirects, HandleCookies = true });

    /// <summary>Logs in through the real login form (with its anti-forgery token).</summary>
    public async Task<HttpClient> LoginAsync(string role)
    {
        Api.Json("POST /auth/token", new LoginResponse($"{role}-token", role, role, DateTimeOffset.UtcNow.AddHours(1)));
        var client = Client();
        var response = await PostFormAsync(client, "/login", new() { ["UserName"] = role, ["Password"] = "secret" });
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return client;
    }

    /// <summary>Loads a page, copies its anti-forgery token, and posts a form to it.</summary>
    public static async Task<HttpResponseMessage> PostFormAsync(HttpClient client, string pageUrl, Dictionary<string, string> fields, string? action = null)
    {
        var html = await client.GetStringAsync(pageUrl);
        var token = new HtmlParser().ParseDocument(html).QuerySelector("input[name=__RequestVerificationToken]")?.GetAttribute("value");
        fields["__RequestVerificationToken"] = token ?? throw new InvalidOperationException("No anti-forgery token on " + pageUrl);
        return await client.PostAsync(action ?? pageUrl, new FormUrlEncodedContent(fields));
    }

    public void Dispose() => _factory.Dispose();
}

internal static class Sample
{
    public static readonly Guid CrawlId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid DocId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    public static readonly CrawlSummary Crawl = new(CrawlId, "books", "Full", "Running", DateTimeOffset.UtcNow, null, 500, 3, "admin");

    public static readonly StatsResponse Stats = new(
        new QueueInfo(7, 2, 0, 3, 9),
        [new WorkerSummary("worker-abc123", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 42, 1, "https://books.example/p1")],
        new Dictionary<string, long> { ["errors"] = 0 },
        120,
        1,
        [Crawl]);

    public static readonly CrawlProgress Progress = new(
        Crawl,
        new Dictionary<string, int> { ["Succeeded"] = 30, ["Queued"] = 9, ["Retrying"] = 1 },
        40,
        30,
        [new CrawlError("https://books.example/slow", "Retrying", 2, "HTTP 503", DateTimeOffset.UtcNow)]);

    public static readonly List<SiteInfo> Sites =
    [
        new("books", "Books to Scrape", "Http", ["https://books.example/"], 600, 3, 2),
        new("js", "JS site", "Browser", ["https://js.example/"], 150, 2, 1),
    ];

    public static readonly List<DeadLetterInfo> DeadLetters =
    [
        new(77, CrawlId, "books", "https://books.example/broken", 4, "HTTP 500", "Pending", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null),
    ];
}
