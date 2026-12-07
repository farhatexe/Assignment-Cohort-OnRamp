using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace Scraper.TestSite;

public sealed class TestSiteOptions
{
    /// <summary>Simulated server time per request, so adding workers has something to overlap.</summary>
    public int LatencyMs { get; set; } = 100;

    public int CatalogItems { get; set; } = 600;

    public int ItemsPerPage { get; set; } = 25;

    /// <summary>Folder with the editable pages served under /pages/.</summary>
    public string PagesPath { get; set; } = "pages";
}

public static class TestSiteSetup
{
    public const string RobotsTxt = """
        User-agent: *
        Disallow: /private/
        Disallow: /_control/
        """;

    public static IServiceCollection AddTestSite(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<TestSiteOptions>(configuration.GetSection("TestSite"));
        services.AddSingleton<RequestLog>();
        services.AddSingleton<FaultCounters>();
        return services;
    }

    public static WebApplication MapTestSite(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<IOptions<TestSiteOptions>>().Value;
        var log = app.Services.GetRequiredService<RequestLog>();

        // Every request is logged; content pages also get the simulated latency.
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path.Value ?? "/";
            var isControl = path.StartsWith("/_control", StringComparison.Ordinal);
            if (!isControl && options.LatencyMs > 0)
            {
                await Task.Delay(options.LatencyMs, context.RequestAborted);
            }

            await next(context);
            // Docker's healthcheck sends no Host header: keep it out of the crawler's request log.
            if (!isControl && context.Request.Host.HasValue)
            {
                log.Add(context);
            }
        });

        app.MapGet("/robots.txt", () => Results.Text(RobotsTxt + "\n", "text/plain"));
        app.MapGet("/", (HttpContext http) => Html.Page(http, "Scraper test site", """
            <p>A local site for testing the crawler.</p>
            <ul>
              <li><a href="/catalog">Catalog</a>: 600 items on 24 listing pages</li>
              <li><a href="/js/">JavaScript catalog</a>: rendered in the browser</li>
              <li><a href="/pages/">Editable pages</a>: for versioning</li>
              <li><a href="/faults/">Faults</a>: throttling, errors and timeouts</li>
            </ul>
            """));
        app.MapGet("/private/{**rest}", (HttpContext http) => Html.Page(http, "Private", "<p>robots.txt disallows this page.</p>"));

        CatalogEndpoints.Map(app, options);
        JsEndpoints.Map(app);
        PagesEndpoints.Map(app, options);
        FaultEndpoints.Map(app);
        ControlEndpoints.Map(app);
        return app;
    }
}

/// <summary>HTML helpers. Pages get an ETag, so the crawler's conditional GET gets a 304.</summary>
internal static class Html
{
    public static string Encode(string text) => WebUtility.HtmlEncode(text);

    public static IResult Page(HttpContext http, string title, string body, DateTimeOffset? lastModified = null)
    {
        var html = $"""
            <!DOCTYPE html>
            <html lang="en">
            <head><meta charset="utf-8"><title>{Encode(title)}</title></head>
            <body>
            <nav><a href="/">Home</a> | <a href="/catalog">Catalog</a> | <a href="/pages/">Pages</a> | <a href="/faults/">Faults</a></nav>
            <main>
            <h1>{Encode(title)}</h1>
            {body}
            </main>
            <footer>Scraper test site</footer>
            </body>
            </html>
            """;
        return WithValidators(http, html, "text/html; charset=utf-8", lastModified);
    }

    /// <summary>Sends the body with ETag (and Last-Modified when known); answers 304 when the client already has it.</summary>
    public static IResult WithValidators(HttpContext http, string body, string contentType, DateTimeOffset? lastModified = null)
    {
        var etag = $"\"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)))[..16].ToLowerInvariant()}\"";
        http.Response.Headers.ETag = etag;
        if (lastModified is { } modified)
        {
            http.Response.Headers.LastModified = modified.ToString("R");
        }

        var request = http.Request.GetTypedHeaders();
        var notModified = request.IfNoneMatch.Count > 0
            ? request.IfNoneMatch.Any(t => t.Tag.ToString() == etag)
            : lastModified is { } m && request.IfModifiedSince is { } since && TrimToSeconds(m) <= since;

        return notModified ? Results.StatusCode(StatusCodes.Status304NotModified) : Results.Content(body, contentType);
    }

    private static DateTimeOffset TrimToSeconds(DateTimeOffset value) => value.AddTicks(-(value.Ticks % TimeSpan.TicksPerSecond));
}

/// <summary>Recent requests, for checking rate limits, retries and benchmarks.</summary>
public sealed class RequestLog
{
    private const int Capacity = 50_000;
    private readonly ConcurrentQueue<LoggedRequest> _entries = new();

    public void Add(HttpContext context)
    {
        _entries.Enqueue(new LoggedRequest(
            DateTimeOffset.UtcNow,
            context.Request.Host.Host,
            context.Request.Path + context.Request.QueryString,
            context.Response.StatusCode,
            context.Request.Headers.UserAgent.ToString()));
        while (_entries.Count > Capacity && _entries.TryDequeue(out _))
        {
        }
    }

    public IReadOnlyList<LoggedRequest> Entries => [.. _entries];

    public void Clear() => _entries.Clear();
}

public sealed record LoggedRequest(DateTimeOffset At, string Host, string Path, int Status, string UserAgent);
