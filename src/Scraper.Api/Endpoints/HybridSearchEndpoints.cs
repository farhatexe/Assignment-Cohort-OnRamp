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

        app.MapGet("/search/graph", GraphAsync)
            .RequireAuthorization(Policies.Viewer)
            .WithTags("Search")
            .WithSummary("Graph retrieval without an answer (no model call): the entities found, the subgraph walked and the chunks /ask would show in mode graph, in order")
            .Produces<GraphRetrieval>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status501NotImplemented);
    }

    private static async Task<IResult> GraphAsync(
        GraphRetriever retriever, IConfiguration config, CancellationToken ct, string? q = null, string? site = null, int limit = 8, bool links = true)
    {
        if (DatabaseSetup.GetProvider(config) != DatabaseProvider.PostgreSql)
        {
            return Phase2.NeedsPostgreSql();
        }

        if (string.IsNullOrWhiteSpace(q) || q.Length > 500 || limit is < 1 or > AskEndpoints.MaxTopK)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["q"] = [$"q: 1-500 characters; limit: 1-{AskEndpoints.MaxTopK}."] });
        }

        // links=false leaves out the link edges (bonus C+), to measure what they add.
        return Results.Ok(await retriever.RetrieveAsync(q.Trim(), string.IsNullOrWhiteSpace(site) ? null : site, limit, links, ct));
    }

    private static async Task<IResult> SearchAsync(
        HybridSearch search, IConfiguration config, IOptions<IndexingOptions> indexing, CancellationToken ct,
        string? q = null, string? site = null, string? setting = null, int limit = 10, bool rerank = false)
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

        var query = new HybridQuery(q!.Trim(), string.IsNullOrWhiteSpace(site) ? null : site, setting, limit, rerank);
        var result = await search.SearchAsync(query, ct);
        return Results.Ok(new HybridSearchResponse(query.Query, query.Site, setting, result.KeywordCandidates, result.VectorCandidates, result.Warnings, result.Items));
    }
}
