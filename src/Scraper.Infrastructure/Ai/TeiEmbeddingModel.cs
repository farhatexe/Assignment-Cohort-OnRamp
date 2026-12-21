using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Scraper.Core.Ai;

namespace Scraper.Infrastructure.Ai;

/// <summary>
/// Embeddings from Hugging Face Text Embeddings Inference (POST /embed), the default (decision D2).
/// Runs in our own container: no cost per call, no text leaves the network. Vectors come back
/// normalized (length 1), so cosine similarity is a dot product. The token count is read from
/// the x-compute-tokens response header.
///
/// Texts are sent sorted by length and the vectors put back in the caller's order. The server
/// pads every text in a batch to the longest one, so a batch that mixes a 100-token course with
/// a 750-token chunk wastes most of its work on padding.
/// </summary>
public sealed class TeiEmbeddingModel(HttpClient http, EmbeddingOptions options) : IEmbeddingModel
{
    public const string ClientName = "tei";

    public string Provider => "Tei";

    public string Model => options.Model;

    public int Dimensions => options.Dimensions;

    public async Task<EmbeddingResponse> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPurpose purpose, CancellationToken ct = default)
    {
        var prefix = purpose == EmbeddingPurpose.Query ? options.QueryPrefix : options.DocumentPrefix;
        var url = new Uri(new Uri(options.Url.TrimEnd('/') + "/"), "embed");
        var order = Enumerable.Range(0, texts.Count).OrderBy(i => texts[i].Length).ToArray();
        var vectors = new float[texts.Count][];
        var done = 0;
        long tokens = 0;

        foreach (var batch in order.Select(i => texts[i]).Chunk(Math.Max(1, options.BatchSize)))
        {
            using var response = await http.PostAsJsonAsync(url, new EmbedRequest([.. batch.Select(t => prefix + t)]), ct);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<List<float[]>>(ct)
                ?? throw new InvalidOperationException("The embedding server returned an empty response");

            if (body.Count != batch.Length)
            {
                throw new InvalidOperationException($"The embedding server returned {body.Count} vectors for {batch.Length} texts");
            }

            foreach (var vector in body)
            {
                if (vector.Length != options.Dimensions)
                {
                    throw new InvalidOperationException(
                        $"Model {options.Model} returned {vector.Length} values, but Ai__Embedding__Dimensions is {options.Dimensions}");
                }

                vectors[order[done++]] = vector;
            }

            tokens += response.Headers.TryGetValues("x-compute-tokens", out var values) &&
                long.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                    ? n
                    : batch.Sum(t => (prefix.Length + t.Length) / 4);
        }

        return new EmbeddingResponse(vectors, new ModelUsage(tokens, 0));
    }

    /// <summary>truncate: a text longer than the model's limit (8,192 tokens) is cut instead of failing.</summary>
    private sealed record EmbedRequest(
        [property: JsonPropertyName("inputs")] IReadOnlyList<string> Inputs,
        [property: JsonPropertyName("truncate")] bool Truncate = true,
        [property: JsonPropertyName("normalize")] bool Normalize = true);
}
