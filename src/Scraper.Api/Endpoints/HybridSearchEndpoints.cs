using Microsoft.Extensions.Options;
using Scraper.Api.Auth;
using Scraper.Data;
using Scraper.Infrastructure.Indexing;
using Scraper.Infrastructure.Retrieval;

namespace Scraper.Api.Endpoints;

/// <summary>
/// Phase 2 hybrid search: keyword plus vector, fused (PostgreSQL only). Embedding the one question
/// happens in the request; all bulk embedding runs on the workers.
/// </summary>
public static class HybridSearchEndpoints
{
    public const int MaxLimit = 50;

    public static void MapHybridSearchEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/search/hybrid", SearchAsync)
            .RequireAuthorization(Policies.Viewer)
            .WithTags("Search")
            .WithSummary("Hybrid search over chunks: full-text and vector results fused by reciprocal rank fusion, with scores")
            .Produces<HybridSearchResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status501NotImplemented);
    }

    private static async Task<IResult> SearchAsync(
        HybridSearch search, IConfiguration config, IOptions<IndexingOptions> indexing, CancellationToken ct,
        string? q = null, string? site = null, string? setting = null, int limit = 10)
    {
        if (DatabaseSetup.GetProvider(config) != DatabaseProvider.PostgreSql)
        {
            return Phase2.NeedsPostgreSql();
        }

        var settings = indexing.Value.Settings;
        setting ??= settings.FirstOrDefault() ?? "small";
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(q) || q.Length > 500)
        {
            errors["q"] = ["q is required (1-500 characters)"];
        }

        if (!settings.Contains(setting, StringComparer.Ordinal))
        {
            errors["setting"] = [$"setting must be one of: {string.Join(", ", settings)}"];
        }

        if (limit is < 1 or > MaxLimit)
        {
            errors["limit"] = [$"limit must be between 1 and {MaxLimit}"];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var query = new HybridQuery(q!.Trim(), string.IsNullOrWhiteSpace(site) ? null : site, setting, limit);
        var result = await search.SearchAsync(query, ct);
        return Results.Ok(new HybridSearchResponse(query.Query, query.Site, setting, result.KeywordCandidates, result.VectorCandidates, result.Warnings, result.Items));
    }
}
