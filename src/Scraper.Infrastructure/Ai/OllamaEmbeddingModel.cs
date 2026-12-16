using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Scraper.Core.Ai;

namespace Scraper.Infrastructure.Ai;

/// <summary>
/// Embeddings from a local Ollama server (POST /api/embed). Runs on our machine: no cost per call,
/// no text leaves the network. Texts are sent in batches; every vector must have the configured size.
/// </summary>
public sealed class OllamaEmbeddingModel(HttpClient http, EmbeddingOptions options) : IEmbeddingModel
{
    public const string ClientName = "ollama";

    public string Provider => "Ollama";

    public string Model => options.Model;

    public int Dimensions => options.Dimensions;

    public async Task<EmbeddingResponse> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPurpose purpose, CancellationToken ct = default)
    {
        var prefix = purpose == EmbeddingPurpose.Query ? options.QueryPrefix : options.DocumentPrefix;
        var vectors = new List<float[]>(texts.Count);
        long tokens = 0;

        foreach (var batch in texts.Chunk(Math.Max(1, options.BatchSize)))
        {
            var url = new Uri(new Uri(options.Url.TrimEnd('/') + "/"), "api/embed");
            using var response = await http.PostAsJsonAsync(url, new EmbedRequest(options.Model, [.. batch.Select(t => prefix + t)]), ct);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<EmbedResponse>(ct)
                ?? throw new InvalidOperationException("Ollama returned an empty response");

            if (body.Embeddings.Count != batch.Length)
            {
                throw new InvalidOperationException($"Ollama returned {body.Embeddings.Count} vectors for {batch.Length} texts");
            }

            foreach (var vector in body.Embeddings)
            {
                if (vector.Length != options.Dimensions)
                {
                    throw new InvalidOperationException(
                        $"Model {options.Model} returned {vector.Length} values, but Ai__Embedding__Dimensions is {options.Dimensions}");
                }

                vectors.Add(vector);
            }

            tokens += body.PromptEvalCount;
        }

        return new EmbeddingResponse(vectors, new ModelUsage(tokens, 0));
    }

    private sealed record EmbedRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("input")] IReadOnlyList<string> Input);

    private sealed record EmbedResponse(
        [property: JsonPropertyName("embeddings")] IReadOnlyList<float[]> Embeddings,
        [property: JsonPropertyName("prompt_eval_count")] long PromptEvalCount);
}
