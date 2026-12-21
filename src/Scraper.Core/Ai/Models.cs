using System.Text.Json;

namespace Scraper.Core.Ai;

/// <summary>
/// What a chat call is for. Configuration maps each role to a model (decision D1:
/// Haiku 5.5 for extraction, Opus 5.5 for answers and the judge), so code never names a model.
/// </summary>
public enum ModelRole
{
    /// <summary>Entities and relations from a chunk (many calls: the cheap model).</summary>
    Extraction,

    /// <summary>Cited answers to user questions.</summary>
    Answer,

    /// <summary>Grades answers in the evaluation.</summary>
    Judge,
}

/// <summary>Some embedding models embed documents and queries differently (nomic: "search_document:" / "search_query:").</summary>
public enum EmbeddingPurpose
{
    Document,
    Query,
}

/// <summary>One chat call: a system prompt and one user message.</summary>
/// <param name="System">Instructions. Cached when <see cref="CacheSystem"/> is set (for long, repeated prompts such as the ontology).</param>
/// <param name="Prompt">The user message.</param>
/// <param name="Operation">A short label for the usage log, e.g. "extract" or "ask".</param>
public sealed record ChatRequest(string System, string Prompt, string Operation)
{
    public int MaxTokens { get; init; } = 4096;

    /// <summary>When set, the model must answer with JSON matching this schema (structured output).</summary>
    public JsonElement? JsonSchema { get; init; }

    public bool CacheSystem { get; init; }
}

/// <param name="Model">The model that answered (a refusal fallback can make it differ from the one asked for).</param>
/// <param name="StopReason">"end_turn", "max_tokens", "refusal", ...</param>
public sealed record ChatResponse(string Text, string StopReason, string Model, ModelUsage Usage)
{
    public bool Refused => StopReason == "refusal";

    public bool Truncated => StopReason == "max_tokens";
}

/// <summary>Tokens of one call. Cache reads and writes are billed at their own rates.</summary>
public sealed record ModelUsage(long InputTokens, long OutputTokens, long CacheReadTokens = 0, long CacheWriteTokens = 0)
{
    public static readonly ModelUsage None = new(0, 0);
}

public sealed record EmbeddingResponse(IReadOnlyList<float[]> Vectors, ModelUsage Usage);

/// <summary>A chat model (Claude, or a fake in tests). Chosen by configuration per <see cref="ModelRole"/>.</summary>
public interface IChatModel
{
    string Provider { get; }

    string Model { get; }

    Task<ChatResponse> CompleteAsync(ChatRequest request, CancellationToken ct = default);
}

/// <summary>An embedding model (Ollama, or a fake in tests). Every vector has <see cref="Dimensions"/> values.</summary>
public interface IEmbeddingModel
{
    string Provider { get; }

    string Model { get; }

    int Dimensions { get; }

    Task<EmbeddingResponse> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPurpose purpose, CancellationToken ct = default);
}

/// <summary>How relevant each text is to the query, in the texts' order; higher is more relevant.</summary>
public sealed record RerankResponse(IReadOnlyList<double> Scores, ModelUsage Usage);

/// <summary>
/// A re-ranker (bonus A+, M15): a cross-encoder that reads the query and each text together, which
/// judges relevance better than comparing two separate embeddings, but is too slow for a whole corpus.
/// So it only re-orders the few candidates hybrid search found.
/// </summary>
public interface IRerankModel
{
    string Provider { get; }

    string Model { get; }

    Task<RerankResponse> RerankAsync(string query, IReadOnlyList<string> texts, CancellationToken ct = default);
}

/// <summary>The one entry point to models: <c>models.Chat(ModelRole.Answer)</c>, <c>models.Embedding</c>, <c>models.Reranker</c>.</summary>
public interface IModels
{
    IChatModel Chat(ModelRole role);

    /// <summary>The role's provider and effort, with another model (the 50-record Haiku vs Opus comparison).</summary>
    IChatModel Chat(ModelRole role, string model);

    IEmbeddingModel Embedding { get; }

    /// <summary>The configured re-ranker, or null when none is (Ai__Rerank__Provider = None, the default).</summary>
    IRerankModel? Reranker => null;
}
