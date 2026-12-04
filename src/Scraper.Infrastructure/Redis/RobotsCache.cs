using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Scraper.Core.Robots;
using StackExchange.Redis;

namespace Scraper.Infrastructure.Redis;

/// <summary>
/// Downloads and caches robots.txt per origin (scheme + host + port), shared by all workers.
/// Policy (RFC 9309):
///   2xx       -> parse and obey the file, cache for Crawler:RobotsCacheMinutes (default 24h);
///   4xx       -> no restrictions (the site has no robots.txt), same cache time;
///   5xx/error -> crawl nothing on that origin, retry the download after 5 minutes.
/// The robots.txt request itself also goes through the shared domain rate limiter.
/// </summary>
public sealed class RobotsCache(
    IConnectionMultiplexer redis,
    IHttpClientFactory httpFactory,
    DomainRateLimiter rateLimiter,
    IOptions<CrawlerOptions> options,
    ILogger<RobotsCache> logger)
{
    public const string HttpClientName = "robots";
    private static readonly TimeSpan ErrorTtl = TimeSpan.FromMinutes(5);

    public async Task<RobotsPolicy> GetPolicyAsync(Uri url, double requestsPerSecond, CancellationToken ct)
    {
        var origin = url.GetLeftPart(UriPartial.Authority);
        var key = $"robots:{origin.ToLowerInvariant()}";
        var db = redis.GetDatabase();

        var cached = await db.StringGetAsync(key);
        if (cached.HasValue)
        {
            return Decode(cached.ToString());
        }

        var (encoded, ttl) = await DownloadAsync(origin, url.Host, requestsPerSecond, ct);
        await db.StringSetAsync(key, encoded, ttl);
        return Decode(encoded);
    }

    private async Task<(string Encoded, TimeSpan Ttl)> DownloadAsync(string origin, string host, double rps, CancellationToken ct)
    {
        var okTtl = TimeSpan.FromMinutes(options.Value.RobotsCacheMinutes);
        try
        {
            await rateLimiter.WaitTurnAsync(host, rps, 1, TimeSpan.FromMinutes(1), ct);
            using var response = await httpFactory.CreateClient(HttpClientName).GetAsync(new Uri(origin + "/robots.txt"), ct);
            var status = (int)response.StatusCode;
            if (status is >= 200 and < 300)
            {
                return ("ok\n" + await response.Content.ReadAsStringAsync(ct), okTtl);
            }

            if (status is >= 400 and < 500)
            {
                return ("allow\n", okTtl);
            }

            logger.LogWarning("robots.txt for {Origin} returned {Status}; treating origin as disallowed", origin, status);
            return ("deny\n", ErrorTtl);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "robots.txt for {Origin} unreachable; treating origin as disallowed", origin);
            return ("deny\n", ErrorTtl);
        }
    }

    private static RobotsPolicy Decode(string encoded)
    {
        var newline = encoded.IndexOf('\n', StringComparison.Ordinal);
        var kind = newline < 0 ? encoded : encoded[..newline];
        return kind switch
        {
            "ok" => RobotsPolicy.Parse(encoded[(newline + 1)..]),
            "allow" => RobotsPolicy.AllowAll,
            _ => RobotsPolicy.DisallowAll,
        };
    }
}
