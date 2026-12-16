using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Scraper.Core.Content;
using Scraper.Core.Crawling;
using Scraper.Core.Indexing;
using Scraper.Core.Sites;
using Scraper.Core.Urls;
using Scraper.Data;
using Scraper.Data.Entities;
using Scraper.Infrastructure.Fetching;
using Scraper.Infrastructure.Indexing;
using Scraper.Infrastructure.Queue;
using Scraper.Infrastructure.Redis;
using Scraper.Infrastructure.Sites;

namespace Scraper.Infrastructure.Crawling;

public enum JobOutcome
{
    /// <summary>Fetched and stored (or removed / redirected / rejected): the task is finished.</summary>
    Done,

    /// <summary>Nothing to do: duplicate delivery, robots.txt disallow, cancelled crawl.</summary>
    Skipped,

    /// <summary>Re-published with a delay (backoff, Retry-After or rate limit).</summary>
    Retried,

    /// <summary>Gave up: stored in the dead-letter table.</summary>
    DeadLettered,
}

/// <summary>
/// The life of one URL inside a worker:
///   duplicate? -> robots.txt -> shared rate limit -> fetch (HTTP or browser)
///   -> 2xx: clean, validate, store version, queue new links (and an index job, Phase 2)
///   -> 304: unchanged, queue links of the stored version
///   -> 404/410: mark removed      -> 3xx: queue the redirect target
///   -> 429/5xx/timeout: retry with backoff + jitter (Retry-After wins), then dead-letter
///   -> other 4xx: dead-letter now.
/// Every step that writes is idempotent, so the caller can safely ack only at the very end.
/// </summary>
public sealed class CrawlJobProcessor(
    CrawlStore store,
    CrawlCoordinator coordinator,
    IJobPublisher publisher,
    IIndexPublisher indexPublisher,
    SiteCatalog sites,
    RobotsCache robots,
    DomainRateLimiter rateLimiter,
    IEnumerable<IPageFetcher> fetchers,
    IOptions<CrawlerOptions> options,
    IOptions<IndexingOptions> indexing,
    ILogger<CrawlJobProcessor> logger)
{
    private readonly CrawlerOptions _options = options.Value;
    private readonly bool _indexing = indexing.Value.Enabled;
    private readonly RetryPolicy _retry = new(
        options.Value.MaxAttempts,
        TimeSpan.FromSeconds(options.Value.BaseDelaySeconds),
        TimeSpan.FromSeconds(options.Value.MaxDelaySeconds));

    public async Task<JobOutcome> ProcessAsync(CrawlJob job, bool redelivered, CancellationToken ct)
    {
        var crawl = await store.GetCrawlAsync(job.CrawlId, ct);
        if (crawl is null || crawl.Status == CrawlStatus.Cancelled)
        {
            return JobOutcome.Skipped;
        }

        var urlHash = UrlNormalizer.Hash(job.Url);
        var site = sites.Find(job.SiteKey);
        if (site is null)
        {
            return await DeadLetterAsync(job, urlHash, job.Attempt, $"Unknown site '{job.SiteKey}'", ct);
        }

        // 1. Duplicate delivery? (at-least-once queue: the same job may arrive twice)
        var task = await store.GetTaskAsync(job.CrawlId, urlHash, ct);
        if (task is null)
        {
            await store.TryAddTaskAsync(job.CrawlId, job.Url, urlHash, job.Depth, ct);
        }
        else if (task.Status.IsFinal())
        {
            logger.LogDebug("Skipping {Url}: already {Status}", job.Url, task.Status);
            return JobOutcome.Skipped;
        }

        // 2. robots.txt
        var uri = new Uri(job.Url);
        var policy = await robots.GetPolicyAsync(uri, site.RequestsPerSecond, ct);
        if (!policy.IsAllowed(_options.UserAgent, uri.PathAndQuery))
        {
            logger.LogInformation("robots.txt disallows {Url}", job.Url);
            await store.SetTaskStatusAsync(job.CrawlId, urlHash, CrawlTaskStatus.SkippedRobots, job.Attempt, "Disallowed by robots.txt", ct);
            await store.TryCompleteCrawlAsync(job.CrawlId, ct);
            return JobOutcome.Skipped;
        }

        // 3. Shared per-domain rate limit (Crawl-delay can only make it slower).
        var rate = site.RequestsPerSecond;
        if (policy.CrawlDelaySeconds(_options.UserAgent) is > 0 and var delaySeconds)
        {
            rate = Math.Min(rate, 1 / delaySeconds);
        }

        // The browser fetcher takes its tokens itself, right as each request leaves the browser
        // (the page and everything it loads), so its timing is exact.
        if (site.FetchMode == FetchMode.Http)
        {
            var turn = await rateLimiter.WaitTurnAsync(uri.Host, rate, site.Burst, TimeSpan.FromSeconds(_options.MaxRateLimitWaitSeconds), ct);
            if (!turn.Granted)
            {
                return await ParkAsync(job, turn.Wait, ct);
            }
        }

        // 4. Fetch (conditional request on incremental crawls).
        var page = await store.GetPageAsync(urlHash, ct);
        var conditional = crawl.Mode == nameof(CrawlMode.Incremental) && page is { IsRemoved: false, CurrentVersion: > 0 };
        var request = new FetchRequest(job.Url, conditional ? page!.ETag : null, conditional ? page!.LastModified : null, rate);

        FetchResponse response;
        try
        {
            response = await Fetcher(site).FetchAsync(request, site, ct);

            // A redirect to another spelling of this same URL, most often a trailing slash
            // (/courses/cs -> /courses/cs/). Both spellings normalize to this job's URL, so the
            // target, if queued, would be dropped as already seen. Follow it once, here, with
            // its own rate-limit token. The page is stored under the job's (normalized) URL.
            if (SameUrlRedirect(response, uri, job.Url) is { } exactUrl)
            {
                var again = await rateLimiter.WaitTurnAsync(uri.Host, rate, site.Burst, TimeSpan.FromSeconds(_options.MaxRateLimitWaitSeconds), ct);
                if (!again.Granted)
                {
                    return await ParkAsync(job, again.Wait, ct);
                }

                response = await Fetcher(site).FetchAsync(request with { Url = exactUrl }, site, ct);
            }
        }
        catch (RateLimitedException ex)
        {
            return await ParkAsync(job, ex.Wait, ct);
        }
        catch (InvalidDataException ex)
        {
            return await DeadLetterAsync(job, urlHash, job.Attempt, ex.Message, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Network errors, timeouts, and failures of the fetcher itself (e.g. the browser
            // service is down): retry with backoff, then the dead-letter queue.
            return await RetryOrDeadLetterAsync(job, urlHash, $"{ex.GetType().Name}: {ex.Message}", null, ct);
        }

        // 5. Decide by status code.
        var status = (HttpStatusCode)response.StatusCode;
        JobOutcome outcome;
        if (response.StatusCode == 304)
        {
            outcome = await StoreAsync(job, crawl, site, urlHash, response, cleaned: null, redelivered, ct);
        }
        else if (response.StatusCode is >= 200 and < 300)
        {
            if (!response.IsHtml || response.Html is null)
            {
                await store.SetTaskStatusAsync(job.CrawlId, urlHash, CrawlTaskStatus.Rejected, job.Attempt, "Not an HTML page", ct);
                outcome = JobOutcome.Done;
            }
            else
            {
                var cleaned = HtmlCleaner.Clean(response.Html, job.Url, site);
                outcome = await StoreAsync(job, crawl, site, urlHash, response, cleaned, redelivered, ct);
            }
        }
        else if (response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Location is not null)
        {
            var target = UrlNormalizer.Normalize(response.Location, uri);
            if (target is not null && site.IsInScope(target))
            {
                await coordinator.EnqueueAsync(crawl, target, job.Depth, ct);
            }

            await store.SetTaskStatusAsync(job.CrawlId, urlHash, CrawlTaskStatus.Redirected, job.Attempt, $"Redirect to {target}", ct);
            outcome = JobOutcome.Done;
        }
        else if (status is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            var removed = await store.MarkRemovedAsync(job.CrawlId, site.Key, job.Url, urlHash, response.StatusCode, ct);
            if (_indexing && removed is { } document)
            {
                // The indexer sees the page is removed and retires its chunks.
                await indexPublisher.PublishAsync(new IndexJob(document.Id, document.Version, job.CrawlId, site.Key, job.Url), ct: ct);
            }

            outcome = JobOutcome.Done;
        }
        else if (RetryPolicy.IsTransient(status))
        {
            return await RetryOrDeadLetterAsync(job, urlHash, $"HTTP {response.StatusCode}", response.RetryAfter, ct);
        }
        else
        {
            return await DeadLetterAsync(job, urlHash, job.Attempt, $"HTTP {response.StatusCode} (not retryable)", ct);
        }

        await store.TryCompleteCrawlAsync(job.CrawlId, ct);
        return outcome;
    }

    /// <summary>The domain is busy for a while: park the job instead of holding the worker. Not an attempt.</summary>
    private async Task<JobOutcome> ParkAsync(CrawlJob job, TimeSpan wait, CancellationToken ct)
    {
        await publisher.PublishAsync(job, wait, ct);
        return JobOutcome.Retried;
    }

    private async Task<JobOutcome> StoreAsync(
        CrawlJob job, Crawl crawl, SiteDefinition site, string urlHash, FetchResponse response, CleanedPage? cleaned, bool redelivered, CancellationToken ct)
    {
        var result = await store.SaveFetchAsync(
            new FetchOutcome(
                job.CrawlId, site.Key, job.Url, urlHash, response.StatusCode, response.StatusCode == 304,
                site.FetchMode.ToString(), DateTimeOffset.UtcNow, response.DurationMs, response.Headers,
                response.Html, response.ETag, response.LastModified, cleaned, job.Attempt),
            ct);

        if (result.Rejected)
        {
            logger.LogWarning("Rejected {Url}: {Errors}", job.Url, string.Join("; ", result.ValidationErrors));
            return JobOutcome.Done;
        }

        logger.LogInformation("{Url} -> {Change} (v{Version})", job.Url, result.Change, result.Version);

        if (_indexing && result.DocumentId is { } documentId)
        {
            // A new version: hand it to the Phase 2 indexer through its own queue. If this worker dies
            // right here, the redelivered job is skipped as already done and this publish is lost;
            // a full re-index (which indexes every version that has no index yet) covers that case.
            await indexPublisher.PublishAsync(new IndexJob(documentId, result.Version, job.CrawlId, site.Key, job.Url), ct: ct);
        }

        if (job.Depth >= crawl.MaxDepth)
        {
            return JobOutcome.Done;
        }

        var links = cleaned?.Links.Select(l => l.TargetUrl).ToList()
            ?? (await store.GetLatestLinksAsync(urlHash, ct)).ToList(); // 304: follow links we stored last time

        var alreadySeen = new List<string>();
        foreach (var link in links.Distinct().Where(site.IsInScope))
        {
            if (await coordinator.EnqueueAsync(crawl, link, job.Depth + 1, ct) == Admission.AlreadySeen)
            {
                alreadySeen.Add(link);
            }
        }

        if (redelivered && alreadySeen.Count > 0)
        {
            // A previous worker may have died between "seen" and "published": publish those again.
            await coordinator.RepublishQueuedAsync(crawl, alreadySeen, job.Depth + 1, ct);
        }

        return JobOutcome.Done;
    }

    private async Task<JobOutcome> RetryOrDeadLetterAsync(CrawlJob job, string urlHash, string error, TimeSpan? retryAfter, CancellationToken ct)
    {
        if (!_retry.CanRetry(job.Attempt))
        {
            return await DeadLetterAsync(job, urlHash, job.Attempt, error, ct);
        }

        var delay = _retry.NextDelay(job.Attempt, retryAfter, Random.Shared);
        logger.LogWarning("{Url} failed ({Error}), attempt {Attempt}/{Max}; retrying in {Delay:F1}s",
            job.Url, error, job.Attempt, _retry.MaxAttempts, delay.TotalSeconds);

        await store.SetTaskStatusAsync(job.CrawlId, urlHash, CrawlTaskStatus.Retrying, job.Attempt, error, ct);
        await publisher.PublishAsync(job with { Attempt = job.Attempt + 1, LastError = error }, delay, ct);
        return JobOutcome.Retried;
    }

    private async Task<JobOutcome> DeadLetterAsync(CrawlJob job, string urlHash, int attempts, string error, CancellationToken ct)
    {
        logger.LogError("{Url} moved to the dead-letter queue after {Attempts} attempt(s): {Error}", job.Url, attempts, error);
        await store.AddDeadLetterAsync(job.CrawlId, job.SiteKey, job.Url, urlHash, job.Depth, attempts, error, ct);
        await store.TryCompleteCrawlAsync(job.CrawlId, ct);
        return JobOutcome.DeadLettered;
    }

    private IPageFetcher Fetcher(SiteDefinition site) =>
        fetchers.FirstOrDefault(f => f.Mode == site.FetchMode)
        ?? throw new InvalidOperationException($"No fetcher for mode {site.FetchMode}");

    /// <summary>The exact redirect target, when it is only another spelling of <paramref name="jobUrl"/>.</summary>
    private static string? SameUrlRedirect(FetchResponse response, Uri requested, string jobUrl)
    {
        if (response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Location is null ||
            !Uri.TryCreate(requested, response.Location, out var target))
        {
            return null;
        }

        return target.AbsoluteUri != requested.AbsoluteUri && UrlNormalizer.Normalize(target.AbsoluteUri) == jobUrl
            ? target.AbsoluteUri
            : null;
    }
}
