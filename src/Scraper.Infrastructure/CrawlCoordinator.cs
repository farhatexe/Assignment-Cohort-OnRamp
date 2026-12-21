using Microsoft.EntityFrameworkCore;
using Scraper.Core.Crawling;
using Scraper.Core.Indexing;
using Scraper.Core.Sites;
using Scraper.Core.Urls;
using Scraper.Data;
using Scraper.Data.Entities;
using Scraper.Infrastructure.Queue;
using Scraper.Infrastructure.Redis;
using Scraper.Infrastructure.Sites;

namespace Scraper.Infrastructure;

/// <summary>
/// The one way a URL enters a crawl ("the frontier"):
///   1. Redis seen set: is it new for this crawl, and still under the page limit?
///   2. Database: register the CrawlTask (unique key, so idempotent).
///   3. Queue: publish the job (persistent, confirmed by the broker).
/// Used by the API (start crawl, retry DLQ) and by workers (links found on a page).
/// </summary>
public sealed class CrawlCoordinator(
    ScraperDbContext db, CrawlStore store, SeenSet seen, IJobPublisher queue, IIndexPublisher indexQueue, IExtractPublisher extractQueue, SiteCatalog sites)
{
    public async Task<Crawl> StartCrawlAsync(string siteKey, CrawlMode mode, int? maxPages, int? maxDepth, string? user, CancellationToken ct)
    {
        var site = sites.Find(siteKey) ?? throw new KeyNotFoundException($"Unknown site '{siteKey}'");
        var crawl = await store.StartCrawlAsync(site.Key, mode.ToString(), maxPages ?? site.MaxPages, maxDepth ?? site.MaxDepth, user, ct);

        foreach (var start in site.StartUrls)
        {
            var url = UrlNormalizer.Normalize(start) ?? throw new InvalidOperationException($"Bad start URL {start}");
            await EnqueueAsync(crawl, url, 0, ct);
        }

        return crawl;
    }

    /// <summary>Adds a discovered URL to the crawl. Returns the admission result.</summary>
    public async Task<Admission> EnqueueAsync(Crawl crawl, string normalizedUrl, int depth, CancellationToken ct)
    {
        var hash = UrlNormalizer.Hash(normalizedUrl);
        var admission = await seen.TryAdmitAsync(crawl.Id, hash, crawl.MaxPages);
        if (admission != Admission.Admitted)
        {
            return admission;
        }

        await store.TryAddTaskAsync(crawl.Id, normalizedUrl, hash, depth, ct);
        await queue.PublishAsync(new CrawlJob(crawl.Id, crawl.SiteKey, normalizedUrl, depth), ct: ct);
        return admission;
    }

    /// <summary>
    /// Recovery path for a redelivered job: a worker may have crashed after admitting children
    /// to the seen set but before publishing them. Re-publish children still "Queued" in the
    /// database; duplicates are harmless because workers skip tasks that are already finished.
    /// </summary>
    public async Task RepublishQueuedAsync(Crawl crawl, IEnumerable<string> normalizedUrls, int depth, CancellationToken ct)
    {
        var hashes = normalizedUrls.Select(UrlNormalizer.Hash).ToHashSet();
        var queued = await db.CrawlTasks.AsNoTracking()
            .Where(t => t.CrawlId == crawl.Id && t.Status == CrawlTaskStatus.Queued && hashes.Contains(t.UrlHash))
            .Select(t => new { t.Url, t.Depth })
            .ToListAsync(ct);

        foreach (var task in queued)
        {
            await queue.PublishAsync(new CrawlJob(crawl.Id, crawl.SiteKey, task.Url, task.Depth), ct: ct);
        }
    }

    /// <summary>Admin action: send a dead-lettered job back to its queue with a fresh attempt counter.</summary>
    public async Task<bool> RetryDeadLetterAsync(long deadLetterId, CancellationToken ct)
    {
        var dead = await db.DeadLetters.FirstOrDefaultAsync(d => d.Id == deadLetterId, ct);
        if (dead is null)
        {
            return false;
        }

        dead.Status = DeadLetterStatus.Retried;
        dead.RetriedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        if (dead.Kind == JobKind.Index)
        {
            // The page was crawled fine; only its indexing failed. Send the same job again, attempt 1.
            var job = JobJson.Deserialize<IndexJob>(
                dead.Payload ?? throw new InvalidOperationException($"Dead letter {dead.Id} has no job payload."));
            await indexQueue.PublishAsync(job with { Attempt = 1, LastError = null }, ct: ct);
            return true;
        }

        if (dead.Kind == JobKind.Extract)
        {
            var job = JobJson.Deserialize<Core.Graph.ExtractJob>(
                dead.Payload ?? throw new InvalidOperationException($"Dead letter {dead.Id} has no job payload."));
            await extractQueue.PublishAsync(job with { Attempt = 1, LastError = null }, ct: ct);
            return true;
        }

        await store.SetTaskStatusAsync(dead.CrawlId, dead.UrlHash, CrawlTaskStatus.Queued, 0, null, ct);
        await db.Crawls.Where(c => c.Id == dead.CrawlId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, CrawlStatus.Running).SetProperty(c => c.CompletedAt, (DateTimeOffset?)null), ct);

        await queue.PublishAsync(new CrawlJob(dead.CrawlId, dead.SiteKey, dead.Url, dead.Depth), ct: ct);
        return true;
    }

    public SiteDefinition? FindSite(string key) => sites.Find(key);
}
