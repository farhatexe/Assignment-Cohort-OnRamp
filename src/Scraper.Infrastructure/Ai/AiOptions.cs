using Scraper.Core.Ai;

namespace Scraper.Infrastructure.Ai;

/// <summary>
/// Which models Phase 2 uses (environment: Ai__*). Defaults follow decisions D1 and D2:
///   Ai__Chat__Provider = Claude | Local | Fake   (Local: Ai__Chat__Local__Url and __Model)
///   Ai__Chat__Roles__Extraction__Model = claude-haiku-5-5   (and __Effort)
///   Ai__Chat__Roles__Answer__Model = claude-opus-5-5
///   Ai__Embedding__Provider = Tei | Ollama | Fake, Ai__Embedding__Model, __Dimensions, __Url
///   Ai__Prices__{model}__Input / __Output / __CacheRead / __CacheWrite (USD per million tokens)
/// The Claude key is read from ANTHROPIC_API_KEY, never from a file in the repository.
/// </summary>
public sealed class AiOptions
{
    public const string Section = "Ai";

    public ChatOptions Chat { get; set; } = new();

    public EmbeddingOptions Embedding { get; set; } = new();

    public RerankOptions Rerank { get; set; } = new();

    /// <summary>
    /// USD per million tokens, from Anthropic's pricing page (December 2026). Input is the uncached
    /// part of the prompt; a cache write costs 1.25x input (5-minute cache). Haiku 5.5 costs 5x more
    /// for prompts above 100K tokens; our prompts are one chunk, far below that.
    /// </summary>
    public Dictionary<string, ModelPrice> Prices { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude-opus-5-5"] = new() { Input = 4m, Output = 20m, CacheRead = 0.20m, CacheWrite = 5m },
        ["claude-haiku-5-5"] = new() { Input = 0.10m, Output = 0.50m, CacheRead = 0.01m, CacheWrite = 0.125m },
    };
}

public sealed class ChatOptions
{
    /// <summary>Claude (the default), Local (a model on our own machine, for every role) or Fake.</summary>
    public string Provider { get; set; } = "Claude";

    public LocalChatOptions Local { get; set; } = new();

    public Dictionary<ModelRole, RoleOptions> Roles { get; set; } = new()
    {
        [ModelRole.Extraction] = new() { Model = "claude-haiku-5-5", Effort = "medium" },
        [ModelRole.Answer] = new() { Model = "claude-opus-5-5", Effort = "high" },
        [ModelRole.Judge] = new() { Model = "claude-opus-5-5", Effort = "high" },
    };
}

public sealed class RoleOptions
{
    public string Model { get; set; } = string.Empty;

    /// <summary>low | medium | high | xhigh | max. How hard the model thinks (and how many tokens it spends).</summary>
    public string Effort { get; set; } = "medium";
}

/// <summary>The local chat server (compose profile "local-chat"): Ai__Chat__Local__Url, __Model, __MaxTokens.</summary>
public sealed class LocalChatOptions
{
    /// <summary>The server (with Ollama: http://ollama:11434).</summary>
    public string Url { get; set; } = "http://chat:8080";

    /// <summary>The one model the server has loaded; it serves every role, whatever model the role names.</summary>
    public string Model { get; set; } = "qwen3.5-4b";

    /// <summary>Most tokens per answer. Lower than Claude's limit: a small model that repeats itself would run for half an hour.</summary>
    public int MaxTokens { get; set; } = 1500;
}

public sealed class EmbeddingOptions
{
    /// <summary>Tei (Hugging Face Text Embeddings Inference, the default), Ollama or Fake.</summary>
    public string Provider { get; set; } = "Tei";

    /// <summary>The model's name for the server and the embedding cache (with Ollama: nomic-embed-text).</summary>
    public string Model { get; set; } = "nomic-ai/nomic-embed-text-v1.5";

    /// <summary>Length of every vector; the database column is created with this size.</summary>
    public int Dimensions { get; set; } = 768;

    /// <summary>The embedding server (with Ollama: http://ollama:11434).</summary>
    public string Url { get; set; } = "http://embeddings:80";

    /// <summary>nomic-embed-text expects these task prefixes; empty for models that do not.</summary>
    public string DocumentPrefix { get; set; } = "search_document: ";

    public string QueryPrefix { get; set; } = "search_query: ";

    /// <summary>A question must be embedded within this time, or the search uses keywords only. Raise it when the machine is busy (a local chat model).</summary>
    public int QueryTimeoutSeconds { get; set; } = 10;

    /// <summary>Texts per request to the embedding server.</summary>
    public int BatchSize { get; set; } = 32;
}

/// <summary>The re-ranker (bonus A+): Ai__Rerank__Provider = None (default) | Tei | Fake, __Model, __Url.</summary>
public sealed class RerankOptions
{
    /// <summary>None: no re-ranking. Tei: a cross-encoder in Text Embeddings Inference (compose profile "rerank"). Fake: word overlap, for tests.</summary>
    public string Provider { get; set; } = "None";

    public string Model { get; set; } = "BAAI/bge-reranker-base";

    public string Url { get; set; } = "http://reranker:80";

    /// <summary>Texts per request; the server refuses more than its --max-client-batch-size (32).</summary>
    public int BatchSize { get; set; } = 32;
}

/// <summary>USD per million tokens.</summary>
public sealed class ModelPrice
{
    public decimal Input { get; set; }

    public decimal Output { get; set; }

    public decimal CacheRead { get; set; }

    public decimal CacheWrite { get; set; }

    public decimal CostOf(ModelUsage u) =>
        ((u.InputTokens * Input) + (u.OutputTokens * Output) + (u.CacheReadTokens * CacheRead) + (u.CacheWriteTokens * CacheWrite)) / 1_000_000m;
}
