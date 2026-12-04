using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Scraper.Api.Auth;
using Scraper.Data;
using Scraper.Data.Entities;
using Scraper.Infrastructure;

namespace Scraper.Api.Endpoints;

public static class CrawlEndpoints
{
    public static void MapCrawlEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/crawls").WithTags("Crawls");

        group.MapPost("/", StartAsync)
            .RequireAuthorization(Policies.Admin)
            .WithSummary("Start a crawl of one site (Full or Incremental)")
            .Produces<CrawlSummary>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem();

        group.MapGet("/", ListAsync)
            .RequireAuthorization(Policies.Viewer)
            .WithSummary("Recent crawls, newest first");

        group.MapGet("/{id:guid}", GetAsync)
            .RequireAuthorization(Policies.Viewer)
            .WithSummary("A crawl's progress (URLs per status) and its recent errors")
            .Produces<CrawlProgress>()
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> StartAsync(StartCrawlRequest request, CrawlCoordinator coordinator, ClaimsPrincipal user, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (coordinator.FindSite(request.Site ?? string.Empty) is null)
        {
            errors["site"] = [$"Unknown site '{request.Site}'"];
        }

        if (request.MaxPages is < 1 or > 100_000)
        {
            errors["maxPages"] = ["maxPages must be between 1 and 100000"];
        }

        if (request.MaxDepth is < 0 or > 50)
        {
            errors["maxDepth"] = ["maxDepth must be between 0 and 50"];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var crawl = await coordinator.StartCrawlAsync(request.Site!, request.Mode, request.MaxPages, request.MaxDepth, user.Identity?.Name, ct);
        return Results.Accepted($"/crawls/{crawl.Id}", ToSummary(crawl));
    }

    private static async Task<IResult> ListAsync(ScraperDbContext db, CancellationToken ct, int take = 20)
    {
        take = Math.Clamp(take, 1, 100);
        var crawls = await db.Crawls.AsNoTracking().OrderByDescending(c => c.StartedAt).Take(take).ToListAsync(ct);
        return Results.Ok(crawls.Select(ToSummary));
    }

    private static async Task<IResult> GetAsync(Guid id, ScraperDbContext db, CrawlStore store, CancellationToken ct)
    {
        var crawl = await db.Crawls.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (crawl is null)
        {
            return Results.Problem($"Crawl {id} not found.", statusCode: StatusCodes.Status404NotFound);
        }

        var counts = await store.GetProgressAsync(id, ct);
        var errors = await db.CrawlTasks.AsNoTracking()
            .Where(t => t.CrawlId == id && t.LastError != null &&
                        (t.Status == CrawlTaskStatus.Retrying || t.Status == CrawlTaskStatus.DeadLettered || t.Status == CrawlTaskStatus.Rejected))
            .OrderByDescending(t => t.UpdatedAt)
            .Take(20)
            .Select(t => new CrawlError(t.Url, t.Status.ToString(), t.Attempts, t.LastError, t.UpdatedAt))
            .ToListAsync(ct);

        var total = counts.Values.Sum();
        var done = counts.Where(c => c.Key.IsFinal()).Sum(c => c.Value);
        return Results.Ok(new CrawlProgress(ToSummary(crawl), counts.ToDictionary(c => c.Key.ToString(), c => c.Value), total, done, errors));
    }

    internal static CrawlSummary ToSummary(Crawl c) =>
        new(c.Id, c.SiteKey, c.Mode, c.Status.ToString(), c.StartedAt, c.CompletedAt, c.MaxPages, c.MaxDepth, c.RequestedBy);
}
