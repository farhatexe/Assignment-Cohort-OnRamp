using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Scraper.Api.Auth;
using Scraper.Core.Indexing;
using Scraper.Data;
using Scraper.Infrastructure.Ai;
using Scraper.Infrastructure.Indexing;
using Scraper.Infrastructure.Queue;

namespace Scraper.Api.Endpoints;

/// <summary>
/// Phase 2 index (chunks and embeddings): progress per site and a full re-index. Admin only,
/// PostgreSQL only. The API only queues jobs; the workers do the chunking and embedding.
/// </summary>
public static class IndexEndpoints
{
    public static void MapIndexEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/index").WithTags("Index").RequireAuthorization(Policies.Admin);

        group.MapGet("/status", StatusAsync)
            .WithSummary("Documents indexed and current chunks per site and chunking setting, cache size, queue")
            .Produces<IndexStatusResponse>()
            .ProducesProblem(StatusCodes.Status501NotImplemented);

        group.MapPost("/rebuild", RebuildAsync)
            .WithSummary("Queue an index job for every document whose current version is not indexed yet (optionally one site). force=true re-indexes every document, for example after a chunking change; unchanged chunks reuse cached embeddings")
            .Produces<RebuildResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status501NotImplemented);
    }

    private static async Task<IResult> StatusAsync(
        ScraperDbContext db, IConfiguration config, IOptions<IndexingOptions> indexing, IOptions<AiOptions> ai, IndexQueue queue, CancellationToken ct)
    {
        if (DatabaseSetup.GetProvider(config) != DatabaseProvider.PostgreSql)
        {
            return Phase2.NeedsPostgreSql();
        }

        var settings = indexing.Value.Settings;
        var documents = await db.Documents.AsNoTracking().Where(d => !d.IsRemoved)
            .GroupBy(d => d.SiteKey).Select(g => new { Site = g.Key, Count = g.Count() }).ToListAsync(ct);
        var indexed = await (from i in db.DocumentIndexes
                             join d in db.Documents on i.DocumentId equals d.Id
                             where !d.IsRemoved && i.Version >= d.Version
                             group i by new { d.SiteKey, i.Setting } into g
                             select new { g.Key.SiteKey, g.Key.Setting, Count = g.Count() }).ToListAsync(ct);
        var chunks = await db.Chunks.AsNoTracking().Where(c => c.IsCurrent)
            .GroupBy(c => new { c.SiteKey, c.Setting }).Select(g => new { g.Key.SiteKey, g.Key.Setting, Count = g.Count() }).ToListAsync(ct);

        var rows = (from site in documents
                    from setting in settings
                    select new IndexStatusRow(
                        site.Site,
                        setting,
                        site.Count,
                        indexed.FirstOrDefault(i => i.SiteKey == site.Site && i.Setting == setting)?.Count ?? 0,
                        chunks.FirstOrDefault(c => c.SiteKey == site.Site && c.Setting == setting)?.Count ?? 0))
            .OrderBy(r => r.Site, StringComparer.Ordinal).ThenBy(r => r.Setting, StringComparer.Ordinal).ToList();

        QueueInfo? queueInfo = null;
        try
        {
            var s = await queue.GetStatsAsync(ct);
            queueInfo = new QueueInfo(s.Ready, s.Retrying, s.Poison, s.Consumers, s.Total);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // the queue is unreachable: report the database side only
        }

        return Results.Ok(new IndexStatusResponse(
            indexing.Value.Enabled, ai.Value.Embedding.Model, settings, await db.EmbeddingCache.CountAsync(ct), queueInfo, rows));
    }

    private static async Task<IResult> RebuildAsync(
        ScraperDbContext db, IConfiguration config, IOptions<IndexingOptions> indexing, IIndexPublisher publisher, CancellationToken ct, string? site = null, bool force = false)
    {
        if (DatabaseSetup.GetProvider(config) != DatabaseProvider.PostgreSql)
        {
            return Phase2.NeedsPostgreSql();
        }

        if (!indexing.Value.Enabled)
        {
            return Results.Problem("Indexing is off. Set Indexing__Enabled=true on the API and the workers.",
                statusCode: StatusCodes.Status409Conflict, title: "Indexing is off");
        }

        var settings = indexing.Value.Settings;
        var documents = db.Documents.AsNoTracking().Where(d => site == null || d.SiteKey == site);

        // Not removed, and some setting has no index of the current version;
        // or removed, with chunks still current (their job retires them).
        var jobs = await documents
            .Where(d => (force && !d.IsRemoved)
                || (!d.IsRemoved && db.DocumentIndexes.Count(i => i.DocumentId == d.Id && i.Version >= d.Version && settings.Contains(i.Setting)) < settings.Count)
                || (d.IsRemoved && db.Chunks.Any(c => c.DocumentId == d.Id && c.IsCurrent)))
            .OrderBy(d => d.SiteKey).ThenBy(d => d.Url)
            .Select(d => new
            {
                d.Id,
                d.Version,
                d.SiteKey,
                d.Url,
                CrawlId = db.DocumentVersions.Where(v => v.DocumentId == d.Id && v.Version == d.Version).Select(v => v.CrawlId).FirstOrDefault(),
            })
            .ToListAsync(ct);

        foreach (var d in jobs)
        {
            await publisher.PublishAsync(new IndexJob(d.Id, d.Version, d.CrawlId, d.SiteKey, d.Url, Force: force), ct: ct);
        }

        return Results.Accepted("/index/status", new RebuildResponse(jobs.Count));
    }
}
