using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using Scraper.Core.Crawling;
using Scraper.Core.Sites;
using Scraper.Infrastructure.Redis;

namespace Scraper.Infrastructure.Fetching;

/// <param name="Url">The page to fetch.</param>
/// <param name="ETag">Validator from the previous fetch (incremental crawls only).</param>
/// <param name="LastModified">Validator from the previous fetch (incremental crawls only).</param>
/// <param name="RequestsPerSecond">The domain's effective rate (site limit, lowered by robots.txt Crawl-delay).</param>
public sealed record FetchRequest(string Url, string? ETag, string? LastModified, double RequestsPerSecond);

/// <summary>
/// The domain's shared rate limit has no free slot soon enough. The job is parked and tried
/// again later; this does not count as a failed attempt.
/// </summary>
public sealed class RateLimitedException : Exception
{
    public RateLimitedException()
    {
    }

    public RateLimitedException(string message)
        : base(message)
    {
    }

    public RateLimitedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public RateLimitedException(TimeSpan wait)
        : base($"Rate limited: next slot in {wait.TotalSeconds:0.0}s") => Wait = wait;

    public TimeSpan Wait { get; }
}

public sealed record FetchResponse(
    int StatusCode,
    string? Html,
    IReadOnlyDictionary<string, string> Headers,
    string? ETag,
    string? LastModified,
    TimeSpan? RetryAfter,
    string? Location,
    int DurationMs,
    bool IsHtml);

public interface IPageFetcher
{
    FetchMode Mode { get; }

    /// <summary>Throws HttpRequestException / TimeoutException on network problems (treated as transient).</summary>
    Task<FetchResponse> FetchAsync(FetchRequest request, SiteDefinition site, CancellationToken ct);
}

/// <summary>
/// Plain HTTP GET for static pages. Sends If-None-Match / If-Modified-Since when we have validators,
/// does not follow redirects itself (the redirect target is queued as its own URL, so it gets its
/// own robots.txt check and rate-limit token), and refuses bodies larger than Crawler:MaxBodyBytes.
/// </summary>
public sealed class HttpPageFetcher(IHttpClientFactory factory, IOptions<CrawlerOptions> options) : IPageFetcher
{
    public const string ClientName = "pages";

    public FetchMode Mode => FetchMode.Http;

    public async Task<FetchResponse> FetchAsync(FetchRequest request, SiteDefinition site, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, request.Url);
        message.Headers.Accept.ParseAdd("text/html,application/xhtml+xml;q=0.9,*/*;q=0.5");
        if (request.ETag is not null)
        {
            message.Headers.TryAddWithoutValidation("If-None-Match", request.ETag);
        }

        if (request.LastModified is not null)
        {
            message.Headers.TryAddWithoutValidation("If-Modified-Since", request.LastModified);
        }

        var clock = Stopwatch.StartNew();
        try
        {
            using var response = await factory.CreateClient(ClientName).SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);

            var headers = response.Headers.Concat(response.Content.Headers)
                .GroupBy(h => h.Key.ToLowerInvariant())
                .ToDictionary(g => g.Key, g => string.Join(", ", g.SelectMany(h => h.Value)));

            var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            var isHtml = mediaType.Contains("html", StringComparison.OrdinalIgnoreCase);
            string? html = null;
            if (response.IsSuccessStatusCode && isHtml)
            {
                html = await ReadLimitedAsync(response.Content, options.Value.MaxBodyBytes, ct);
            }

            return new FetchResponse(
                (int)response.StatusCode,
                html,
                headers,
                response.Headers.ETag?.ToString(),
                response.Content.Headers.LastModified?.ToString("R"),
                RetryAfter(response.Headers.RetryAfter),
                response.Headers.Location?.ToString(),
                (int)clock.ElapsedMilliseconds,
                isHtml);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out after {clock.ElapsedMilliseconds} ms", ex);
        }
    }

    private static TimeSpan? RetryAfter(RetryConditionHeaderValue? value) => value switch
    {
        { Delta: { } delta } => delta,
        { Date: { } date } => RetryPolicy.ParseRetryAfter(date.ToString("R"), DateTimeOffset.UtcNow),
        _ => null,
    };

    private static async Task<string> ReadLimitedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                throw new InvalidDataException($"Page larger than {maxBytes} bytes");
            }

            buffer.Write(chunk, 0, read);
        }

        var charset = content.Headers.ContentType?.CharSet?.Trim('"');
        var encoding = Encoding.UTF8;
        try
        {
            if (!string.IsNullOrEmpty(charset))
            {
                encoding = Encoding.GetEncoding(charset);
            }
        }
        catch (ArgumentException)
        {
            // unknown charset: fall back to UTF-8
        }

        return encoding.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }
}

/// <summary>
/// Headless Chromium for JavaScript-rendered sites only (chosen per site in sites.json).
/// The browser runs in its own container (Playwright run-server); workers connect over WebSocket.
/// Images, fonts, media and stylesheets are blocked so one page view costs the site as few
/// requests as possible; scripts and XHR are allowed because the content needs them.
/// Requests to the site's <c>blockedHosts</c> (analytics, telemetry) are never sent, and script
/// files are kept in memory (<see cref="ScriptCache"/>) so later pages do not download them again.
/// </summary>
public sealed class BrowserPageFetcher(IOptions<CrawlerOptions> options, DomainRateLimiter rateLimiter) : IPageFetcher, IAsyncDisposable
{
    private static readonly HashSet<string> BlockedResources = ["image", "font", "media", "stylesheet"];
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly ScriptCache _scripts = new();
    private IPlaywright? _playwright;
    private IBrowser? _browser;

    public FetchMode Mode => FetchMode.Browser;

    public async Task<FetchResponse> FetchAsync(FetchRequest request, SiteDefinition site, CancellationToken ct)
    {
        var browser = await GetBrowserAsync(ct);
        var timeout = options.Value.BrowserTimeoutSeconds * 1000f;
        var clock = Stopwatch.StartNew();

        await using var context = await browser.NewContextAsync(new BrowserNewContextOptions { UserAgent = options.Value.UserAgent });
        var page = await context.NewPageAsync();
        TimeSpan? parkFor = null;
        await page.RouteAsync("**/*", async route =>
        {
            var sub = route.Request;
            var hasUri = Uri.TryCreate(sub.Url, UriKind.Absolute, out var subUri);
            if (BlockedResources.Contains(sub.ResourceType) || (hasUri && site.IsBlockedHost(subUri!.Host)))
            {
                await route.AbortAsync();
                return;
            }

            // A script an earlier page already loaded: served from memory, no request sent.
            var isScript = sub.ResourceType == "script" && sub.Method == "GET";
            if (isScript && _scripts.TryGet(sub.Url, out var cached))
            {
                await route.FulfillAsync(new RouteFulfillOptions { Status = cached.Status, Headers = cached.Headers, BodyBytes = cached.Body });
                return;
            }

            // Every request the browser sends, the page itself and everything it loads on its own
            // (scripts, XHR/fetch), takes a token from its host's shared bucket right before it
            // leaves. So each host's limit counts ALL requests, at the moment they are sent.
            if (hasUri)
            {
                // The page itself waits at most MaxRateLimitWaitSeconds (then the job is parked);
                // what the page loads may wait until the page's own timeout.
                var maxWait = sub.IsNavigationRequest ? options.Value.MaxRateLimitWaitSeconds : options.Value.BrowserTimeoutSeconds;
                var turn = await rateLimiter.WaitTurnAsync(subUri!.Host, site.RateForHost(subUri.Host, request.RequestsPerSecond), site.Burst,
                    TimeSpan.FromSeconds(maxWait), ct);
                if (!turn.Granted)
                {
                    if (sub.IsNavigationRequest)
                    {
                        parkFor = turn.Wait; // the page itself: park the whole job
                    }

                    await route.AbortAsync(); // a sub-request: the page fails or times out and is retried
                    return;
                }
            }

            if (isScript)
            {
                await FetchScriptAsync(route, timeout);
                return;
            }

            await route.ContinueAsync();
        });

        try
        {
            var response = await page.GotoAsync(request.Url, new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle, Timeout = timeout });
            if (site.WaitForSelector is { Length: > 0 } selector && response is { Ok: true })
            {
                await page.WaitForSelectorAsync(selector, new PageWaitForSelectorOptions { Timeout = timeout });
            }

            ct.ThrowIfCancellationRequested();
            var headers = response is null ? new Dictionary<string, string>() : await response.AllHeadersAsync();
            var status = response?.Status ?? 0;
            var html = status is >= 200 and < 300 ? await page.ContentAsync() : null;

            return new FetchResponse(
                status,
                html,
                headers,
                headers.GetValueOrDefault("etag"),
                headers.GetValueOrDefault("last-modified"),
                RetryPolicy.ParseRetryAfter(headers.GetValueOrDefault("retry-after"), DateTimeOffset.UtcNow),
                Location: null, // the browser follows redirects itself
                (int)clock.ElapsedMilliseconds,
                IsHtml: true);
        }
        catch (PlaywrightException ex) // timeouts arrive as System.TimeoutException and pass through as transient
        {
            if (parkFor is { } wait)
            {
                throw new RateLimitedException(wait);
            }

            throw new HttpRequestException("Browser fetch failed: " + ex.Message, ex);
        }
    }

    /// <summary>Sends a script request ourselves, keeps the response in the cache, and hands it to the page.</summary>
    private async Task FetchScriptAsync(IRoute route, float timeout)
    {
        IAPIResponse response;
        byte[] body;
        try
        {
            response = await route.FetchAsync(new RouteFetchOptions { Timeout = timeout });
            body = await response.BodyAsync();
        }
        catch (PlaywrightException)
        {
            await route.AbortAsync(); // network error: the page fails or times out and is retried
            return;
        }

        _scripts.TryAdd(route.Request.Url, response.Status, response.Headers, body);
        await route.FulfillAsync(new RouteFulfillOptions
        {
            Status = response.Status,
            Headers = ScriptCache.Cleaned(response.Headers),
            BodyBytes = body,
        });
    }

    /// <summary>
    /// Connects once and reuses the connection. Starting the driver and connecting are both
    /// time-limited: if either hangs (driver cannot start, browser service down), the fetch
    /// fails with a TimeoutException and the job is retried instead of blocking the worker.
    /// </summary>
    private async Task<IBrowser> GetBrowserAsync(CancellationToken ct)
    {
        if (_browser is { IsConnected: true })
        {
            return _browser;
        }

        await _lock.WaitAsync(ct);
        try
        {
            if (_browser is { IsConnected: true })
            {
                return _browser;
            }

            try
            {
                _playwright ??= await Playwright.CreateAsync().WaitAsync(ConnectTimeout, ct);
                _browser = await _playwright.Chromium
                    .ConnectAsync(options.Value.BrowserWsEndpoint, new BrowserTypeConnectOptions { Timeout = (float)ConnectTimeout.TotalMilliseconds })
                    .WaitAsync(ConnectTimeout, ct);
                return _browser;
            }
            catch (Exception ex) when (ex is TimeoutException or PlaywrightException)
            {
                // Start from scratch next time: the driver process may be dead.
                _playwright?.Dispose();
                _playwright = null;
                throw new TimeoutException($"Browser service not reachable at {options.Value.BrowserWsEndpoint}: {ex.Message}", ex);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_browser is not null)
        {
            await _browser.CloseAsync();
        }

        _playwright?.Dispose();
        _lock.Dispose();
    }
}
