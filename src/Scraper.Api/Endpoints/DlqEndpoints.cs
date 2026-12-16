using Microsoft.EntityFrameworkCore;
using Scraper.Api.Auth;
using Scraper.Data;
using Scraper.Data.Entities;
using Scraper.Infrastructure;

namespace Scraper.Api.Endpoints;

/// <summary>The dead-letter queue: URLs that failed permanently. Admin only.</summary>
public static class DlqEndpoints
{
    public static void MapDlqEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/dlq").WithTags("Dead-letter queue").RequireAuthorization(Policies.Admin);

        group.MapGet("/", ListAsync)
            .WithSummary("Failed jobs (crawl or index) with URL, last error and attempt count")
            .Produces<Paged<DeadLetterInfo>>()
            .ProducesValidationProblem();

        group.MapPost("/{id:long}/retry", RetryAsync)
            .WithSummary("Send a failed job back to the queue with a fresh attempt counter")
            .Produces(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> ListAsync(
        ScraperDbContext db, CancellationToken ct, DeadLetterStatus? status = DeadLetterStatus.Pending, JobKind? kind = null,
        int page = 1, int pageSize = 20)
    {
        var errors = Validation.Paging(page, pageSize);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var query = db.DeadLetters.AsNoTracking();
        if (status is not null)
        {
            query = query.Where(d => d.Status == status);
        }

        if (kind is not null)
        {
            query = query.Where(d => d.Kind == kind);
        }

        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(d => d.LastFailedAt)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(d => new DeadLetterInfo(d.Id, d.CrawlId, d.SiteKey, d.Url, d.Attempts, d.LastError, d.Status.ToString(),
                d.FirstFailedAt, d.LastFailedAt, d.RetriedAt, d.Kind.ToString()))
            .ToListAsync(ct);

        return Results.Ok(new Paged<DeadLetterInfo>(items, total, page, pageSize));
    }

    private static async Task<IResult> RetryAsync(long id, CrawlCoordinator coordinator, CancellationToken ct) =>
        await coordinator.RetryDeadLetterAsync(id, ct)
            ? Results.Accepted()
            : Results.Problem($"Dead letter {id} not found.", statusCode: StatusCodes.Status404NotFound);
}
