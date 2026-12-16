using Microsoft.EntityFrameworkCore;
using Scraper.Api.Auth;
using Scraper.Data;

namespace Scraper.Api.Endpoints;

/// <summary>Phase 2 model usage: what the models cost so far. Admin only, PostgreSQL only.</summary>
public static class AiEndpoints
{
    public static void MapAiEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/ai/usage", UsageAsync)
            .RequireAuthorization(Policies.Admin)
            .WithTags("AI")
            .WithSummary("Model calls, tokens and cost in USD, per role and model")
            .Produces<UsageResponse>()
            .ProducesProblem(StatusCodes.Status501NotImplemented);
    }

    private static async Task<IResult> UsageAsync(ScraperDbContext db, IConfiguration config, CancellationToken ct)
    {
        if (DatabaseSetup.GetProvider(config) != DatabaseProvider.PostgreSql)
        {
            return Phase2.NeedsPostgreSql();
        }

        var rows = await db.ModelCalls.AsNoTracking()
            .GroupBy(c => new { c.Role, c.Model })
            .Select(g => new UsageRow(
                g.Key.Role,
                g.Key.Model,
                g.Count(),
                g.Count(c => !c.Succeeded),
                g.Sum(c => c.InputTokens),
                g.Sum(c => c.OutputTokens),
                g.Sum(c => c.CacheReadTokens),
                g.Sum(c => c.CacheWriteTokens),
                g.Sum(c => c.CostUsd ?? 0),
                g.Count(c => c.CostUsd == null)))
            .ToListAsync(ct);

        var ordered = rows.OrderBy(r => r.Role, StringComparer.Ordinal).ThenBy(r => r.Model, StringComparer.Ordinal).ToList();
        return Results.Ok(new UsageResponse(ordered.Sum(r => r.CostUsd), ordered.Sum(r => r.Calls), ordered.Sum(r => r.UnpricedCalls), ordered));
    }
}

/// <summary>Phase 2 features need PostgreSQL (pgvector); on SQL Server they answer 501 (decision D4).</summary>
public static class Phase2
{
    public static IResult NeedsPostgreSql() => Results.Problem(
        "This Phase 2 feature needs PostgreSQL (it uses pgvector). Run the stack with Database__Provider=PostgreSql.",
        statusCode: StatusCodes.Status501NotImplemented,
        title: "Needs PostgreSQL");
}
