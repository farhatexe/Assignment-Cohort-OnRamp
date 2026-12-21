using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using Scraper.Api.Auth;
using Scraper.Data;
using Scraper.Infrastructure.Answering;
using Scraper.Infrastructure.Indexing;

namespace Scraper.Api.Endpoints;

/// <param name="Question">The question, 1-1000 characters.</param>
/// <param name="Mode">"rag" (default): hybrid retrieval over chunks. "graph": GraphRAG (M12, not built yet).</param>
/// <param name="Site">Only this site's pages; empty for all sites.</param>
/// <param name="Setting">Chunking setting: "small" (default) or "large".</param>
/// <param name="TopK">How many chunks the model sees (1-20, default 8).</param>
public sealed record AskRequest(string? Question, string? Mode = null, string? Site = null, string? Setting = null, int? TopK = null);

/// <summary>
/// Phase 2 questions: POST /ask gives an answer with numbered citations (exact URL and snippet).
/// Retrieval and one answer call run in the request, as the spec allows; bulk embedding never does.
/// </summary>
public static class AskEndpoints
{
    public const string RateLimitPolicy = "ask";
    public const int DefaultTopK = 8;
    public const int MaxTopK = 20;
    public static readonly string[] Modes = ["rag", "graph"];

    /// <summary>Each question is a paid model call: at most this many per user per minute.</summary>
    public const int QuestionsPerMinute = 20;

    public static IServiceCollection AddAskRateLimit(this IServiceCollection services) =>
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy(RateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
                http.User.FindFirstValue(ClaimTypes.Name) ?? http.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = QuestionsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });

    public static void MapAskEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/ask", AskAsync)
            .RequireAuthorization(Policies.Viewer)
            .RequireRateLimiting(RateLimitPolicy)
            .WithTags("Ask")
            .WithSummary("Answer a question from the indexed pages, with numbered citations (URL and snippet), or say the sources do not contain it")
            .Produces<Answer>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status501NotImplemented)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> AskAsync(
        AskRequest request, AnswerService answers, IConfiguration config, IOptions<IndexingOptions> indexing, CancellationToken ct)
    {
        if (DatabaseSetup.GetProvider(config) != DatabaseProvider.PostgreSql)
        {
            return Phase2.NeedsPostgreSql();
        }

        var settings = indexing.Value.Settings;
        var mode = string.IsNullOrWhiteSpace(request.Mode) ? "rag" : request.Mode.Trim().ToLowerInvariant();
        var setting = request.Setting ?? settings.FirstOrDefault() ?? "small";
        var topK = request.TopK ?? DefaultTopK;
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(request.Question) || request.Question.Length > 1000)
        {
            errors["question"] = ["question is required (1-1000 characters)"];
        }

        if (!Modes.Contains(mode))
        {
            errors["mode"] = [$"mode must be one of: {string.Join(", ", Modes)} (default rag)"];
        }

        if (!settings.Contains(setting, StringComparer.Ordinal))
        {
            errors["setting"] = [$"setting must be one of: {string.Join(", ", settings)}"];
        }

        if (topK is < 1 or > MaxTopK)
        {
            errors["topK"] = [$"topK must be between 1 and {MaxTopK}"];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        if (mode == "graph")
        {
            return Results.Problem("Graph mode (GraphRAG) is not built yet; it arrives in module M12. Use mode rag.",
                statusCode: StatusCodes.Status501NotImplemented, title: "Not built yet");
        }

        try
        {
            var query = new AskQuery(request.Question!.Trim(), string.IsNullOrWhiteSpace(request.Site) ? null : request.Site.Trim(), setting, topK);
            return Results.Ok(await answers.AskAsync(query, ct));
        }
        catch (AnswerUnavailableException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable, title: "Answer model unavailable");
        }
    }
}
