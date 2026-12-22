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

        // Each text is scored on its own against the query, so batches do not change the scores.
        var url = new Uri(new Uri(options.Url.TrimEnd('/') + "/"), "rerank");
        var scores = new List<double>(texts.Count);
        long tokens = 0;
        foreach (var batch in texts.Chunk(Math.Max(1, options.BatchSize)))
        {
            using var response = await http.PostAsJsonAsync(url, new RerankRequest(query, batch), ct);
            response.EnsureSuccessStatusCode();
            var ranks = await response.Content.ReadFromJsonAsync<List<Rank>>(ct)
                ?? throw new InvalidOperationException("The re-ranking server returned an empty response");
            scores.AddRange(InOrder(ranks, batch.Length));
            tokens += response.Headers.TryGetValues("x-compute-tokens", out var values) &&
                long.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                    ? n
                    : ((query.Length * batch.Length) + batch.Sum(t => t.Length)) / 4;
        }

        return new RerankResponse(scores, new ModelUsage(tokens, 0));
    }

    /// <summary>The server answers best first, by index; the scores go back in the texts' order.</summary>
    private static double[] InOrder(List<Rank> ranks, int count)
    {
        var scores = new double[count];
        Array.Fill(scores, double.NaN);
        foreach (var rank in ranks)
        {
            if (rank.Index < 0 || rank.Index >= count)
            {
                throw new InvalidOperationException($"The re-ranking server returned index {rank.Index} for {count} texts");
            }

            scores[rank.Index] = rank.Score;
        }

        return scores.Any(double.IsNaN)
            ? throw new InvalidOperationException($"The re-ranking server scored {ranks.Count} of {count} texts")
            : scores;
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
