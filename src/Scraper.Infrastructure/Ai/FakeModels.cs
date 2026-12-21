using System.Text;
using Scraper.Core.Ai;

namespace Scraper.Infrastructure.Ai;

/// <summary>
/// A chat model for tests and for running without an API key (Ai__Chat__Provider=Fake).
/// Answers are canned, or come from <see cref="Respond"/>. Usage is estimated at 4 characters per token.
/// </summary>
public sealed class FakeChatModel(string model, Func<ChatRequest, string>? respond = null) : IChatModel
{
    public string Provider => "Fake";

    public string Model => model;

    public Func<ChatRequest, string> Respond { get; } = respond ?? Canned;

    public Task<ChatResponse> CompleteAsync(ChatRequest request, CancellationToken ct = default)
    {
        var text = Respond(request);
        var usage = new ModelUsage((request.System.Length + request.Prompt.Length) / 4, text.Length / 4);
        return Task.FromResult(new ChatResponse(text, "end_turn", model, usage));
    }

    private static string Canned(ChatRequest request) => request.JsonSchema is null
        ? $"Fake answer to: {request.Prompt[..Math.Min(60, request.Prompt.Length)]}"
        : request.Operation switch
        {
            "ask" => CannedAnswer(request.Prompt),
            // Valid and empty: without an API key the extraction pipeline runs end to end, finding nothing.
            "extract" => """{"requires":[],"excludes":[],"crossListed":[],"replaces":[],"topics":[]}""",
            _ => "{}",
        };

    /// <summary>
    /// For /ask without an API key: one claim that quotes the first line of source [1], marked as
    /// fake, so the whole flow (retrieval, citation check, UI) can be tried at no cost.
    /// </summary>
    private static string CannedAnswer(string prompt)
    {
        var lines = prompt.Split('\n');
        var site = Array.FindIndex(lines, l => l.StartsWith("Site: ", StringComparison.Ordinal));
        var quote = site >= 0 && site + 1 < lines.Length ? lines[site + 1].Trim() : string.Empty;
        quote = quote.Length > 120 ? quote[..120] : quote;
        return quote.Length == 0
            ? """{"answerable":false,"claims":[],"missing":""}"""
            : System.Text.Json.JsonSerializer.Serialize(new
            {
                answerable = true,
                claims = new[] { new { text = $"[Fake model, no API key] Source 1 says: {quote}", citations = new[] { new { source = 1, quote } } } },
                missing = string.Empty,
            });
    }
}

/// <summary>
/// A deterministic embedding model for tests (Ai__Embedding__Provider=Fake): each word adds 1 to a
/// position chosen by its hash, then the vector is scaled to length 1. Texts that share words get
/// similar vectors, which is enough to test vector search without a model server.
/// </summary>
public sealed class FakeEmbeddingModel(string model, int dimensions) : IEmbeddingModel
{
    public string Provider => "Fake";

    public string Model => model;

    public int Dimensions => dimensions;

    public Task<EmbeddingResponse> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPurpose purpose, CancellationToken ct = default)
    {
        var vectors = texts.Select(Embed).ToList();
        var tokens = texts.Sum(t => (long)Words(t).Count());
        return Task.FromResult(new EmbeddingResponse(vectors, new ModelUsage(tokens, 0)));
    }

    public float[] Embed(string text)
    {
        var vector = new float[dimensions];
        foreach (var word in Words(text))
        {
            vector[(int)(Fnv1a(word) % (uint)dimensions)] += 1;
        }

        var length = Math.Sqrt(vector.Sum(v => (double)v * v));
        if (length == 0)
        {
            vector[0] = 1; // no words: a fixed unit vector (cosine distance needs a non-zero vector)
            return vector;
        }

        for (var i = 0; i < vector.Length; i++)
        {
            vector[i] = (float)(vector[i] / length);
        }

        return vector;
    }

    private static IEnumerable<string> Words(string text) =>
        text.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new string([.. w.Where(char.IsLetterOrDigit)]))
            .Where(w => w.Length > 0);

    private static uint Fnv1a(string word)
    {
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(word))
        {
            hash = (hash ^ b) * 16777619u;
        }

        return hash;
    }
}

/// <summary>
/// A re-ranker for tests (Ai__Rerank__Provider=Fake): the share of the query's words (3 letters or
/// more) that the text contains. Deterministic and free; not a model, so it measures nothing.
/// </summary>
public sealed class FakeRerankModel(string model) : IRerankModel
{
    public string Provider => "Fake";

    public string Model => model;

    public Task<RerankResponse> RerankAsync(string query, IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        var words = Words(query).Where(w => w.Length >= 3).ToHashSet(StringComparer.Ordinal);
        var scores = texts.Select(t =>
        {
            var have = Words(t).ToHashSet(StringComparer.Ordinal);
            return words.Count == 0 ? 0.0 : (double)words.Count(have.Contains) / words.Count;
        }).ToList();
        return Task.FromResult(new RerankResponse(scores, new ModelUsage((query.Length + texts.Sum(t => t.Length)) / 4, 0)));
    }

    private static IEnumerable<string> Words(string text) =>
        text.ToLowerInvariant().Split((char[])[' ', '\n', '\t', ',', '.', ';', ':', '?', '!', '(', ')', '"', '/'], StringSplitOptions.RemoveEmptyEntries);
}
