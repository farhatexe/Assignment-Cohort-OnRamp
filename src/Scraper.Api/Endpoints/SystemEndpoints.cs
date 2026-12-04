using Microsoft.EntityFrameworkCore;
using Scraper.Api.Auth;
using Scraper.Data;
using Scraper.Data.Entities;
using Scraper.Infrastructure.Queue;
using Scraper.Infrastructure.Redis;
using Scraper.Infrastructure.Sites;
using StackExchange.Redis;

namespace Scraper.Api.Endpoints;

public static class SystemEndpoints
{
    private static readonly string[] Counters = ["pages", "skipped", "retried", "deadlettered", "errors"];

    public static void MapSystemEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health", HealthAsync)
            .AllowAnonymous()
            .WithTags("System")
            .WithSummary("Public health check: database, Redis, queue length and active workers")
            .Produces<HealthResponse>()
            .Produces<HealthResponse>(StatusCodes.Status503ServiceUnavailable);

        app.MapGet("/stats", StatsAsync)
            .RequireAuthorization(Policies.Viewer)
            .WithTags("System")
            .WithSummary("Dashboard data: queue, workers, counters, recent crawls")
            .Produces<StatsResponse>();

        app.MapGet("/sites", (SiteCatalog sites) => sites.All
                .Where(s => s.Enabled)
                .Select(s => new SiteInfo(s.Key, s.Name, s.FetchMode.ToString(), s.StartUrls, s.MaxPages, s.MaxDepth, s.RequestsPerSecond)))
            .RequireAuthorization(Policies.Viewer)
            .WithTags("System")
            .WithSummary("Configured sites");
    }

    private static async Task<IResult> HealthAsync(ScraperDbContext db, IConnectionMultiplexer redis, JobQueue queue, WorkerRegistry workers, CancellationToken ct)
    {
        var database = await Try(() => db.Database.CanConnectAsync(ct));
        var redisOk = await Try(async () => (await redis.GetDatabase().PingAsync()) < TimeSpan.FromSeconds(5));
        var stats = await TryGet(() => queue.GetStatsAsync(ct));
        var active = redisOk ? (await workers.GetActiveAsync()).Count : 0;

        var healthy = database && redisOk && stats is not null;
        var response = new HealthResponse(healthy ? "healthy" : "unhealthy", database, redisOk, stats is not null, ToInfo(stats), active);
        return Results.Json(response, statusCode: healthy ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> StatsAsync(ScraperDbContext db, JobQueue queue, WorkerRegistry workers, CancellationToken ct)
    {
        var stats = await queue.GetStatsAsync(ct);
        var active = await workers.GetActiveAsync();
        var counters = new Dictionary<string, long>();
        foreach (var name in Counters)
        {
            counters[name] = await workers.GetCounterAsync(name);
        }

        var recent = await db.Crawls.AsNoTracking().OrderByDescending(c => c.StartedAt).Take(10).ToListAsync(ct);
        return Results.Ok(new StatsResponse(
            ToInfo(stats)!,
            active.Select(w => new WorkerSummary(w.Id, w.StartedAt, w.LastSeen, w.Processed, w.Failed, w.CurrentUrl)).ToList(),
            counters,
            await db.Documents.CountAsync(d => !d.IsRemoved, ct),
            await db.DeadLetters.CountAsync(d => d.Status == DeadLetterStatus.Pending, ct),
            recent.Select(CrawlEndpoints.ToSummary).ToList()));
    }

    private static QueueInfo? ToInfo(QueueStats? s) => s is null ? null : new QueueInfo(s.Ready, s.Retrying, s.Poison, s.Consumers, s.Total);

    private static async Task<bool> Try(Func<Task<bool>> check)
    {
        try
        {
            return await check();
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static async Task<T?> TryGet<T>(Func<Task<T>> get)
        where T : class
    {
        try
        {
            return await get();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
