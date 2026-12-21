using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Scraper.Core.Ai;

namespace Scraper.Infrastructure.Ai;

/// <summary>
/// A cross-encoder re-ranker in Hugging Face Text Embeddings Inference (POST /rerank), bonus A+.
/// The same server image as the embeddings, with a re-ranking model (BAAI/bge-reranker-base by
/// default), in its own container: compose profile "rerank". Local: no cost per call, no text leaves
/// the network. Scores are the model's relevance probabilities, 0 to 1.
/// </summary>
public sealed class TeiRerankModel(HttpClient http, RerankOptions options) : IRerankModel
{
    public const string ClientName = "tei-rerank";

    public string Provider => "Tei";

    public string Model => options.Model;

    public async Task<RerankResponse> RerankAsync(string query, IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        if (texts.Count == 0)
        {
            return new RerankResponse([], ModelUsage.None);
        }

        var url = new Uri(new Uri(options.Url.TrimEnd('/') + "/"), "rerank");
        using var response = await http.PostAsJsonAsync(url, new RerankRequest(query, texts), ct);
        response.EnsureSuccessStatusCode();
        var ranks = await response.Content.ReadFromJsonAsync<List<Rank>>(ct)
            ?? throw new InvalidOperationException("The re-ranking server returned an empty response");

        var scores = new double[texts.Count];
        Array.Fill(scores, double.NaN);
        foreach (var rank in ranks)
        {
            if (rank.Index < 0 || rank.Index >= texts.Count)
            {
                throw new InvalidOperationException($"The re-ranking server returned index {rank.Index} for {texts.Count} texts");
            }

            scores[rank.Index] = rank.Score;
        }

        if (scores.Any(double.IsNaN))
        {
            throw new InvalidOperationException($"The re-ranking server scored {ranks.Count} of {texts.Count} texts");
        }

        var tokens = response.Headers.TryGetValues("x-compute-tokens", out var values) &&
            long.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                ? n
                : (query.Length * texts.Count + texts.Sum(t => t.Length)) / 4;
        return new RerankResponse(scores, new ModelUsage(tokens, 0));
    }

    /// <summary>truncate: a chunk longer than the model's limit (512 tokens) is cut, not refused.</summary>
    private sealed record RerankRequest(
        [property: JsonPropertyName("query")] string Query,
        [property: JsonPropertyName("texts")] IReadOnlyList<string> Texts,
        [property: JsonPropertyName("truncate")] bool Truncate = true,
        [property: JsonPropertyName("raw_scores")] bool RawScores = false);

    private sealed record Rank(
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("score")] double Score);
}
