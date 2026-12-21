using System.Text.Json;
using Scraper.Core.Ai;
using Scraper.Infrastructure.Ai;

namespace Scraper.UnitTests.Ai;

public sealed class EmbeddingModelTests
{
    [Fact]
    public async Task Ollama_sends_batches_with_the_task_prefix()
    {
        var handler = new RecordingHandler((_, body) =>
        {
            var count = JsonDocument.Parse(body).RootElement.GetProperty("input").GetArrayLength();
            var vectors = string.Join(",", Enumerable.Repeat("[0.1,0.2,0.3]", count));
            return $$"""{"model":"nomic-embed-text","embeddings":[{{vectors}}],"prompt_eval_count":{{count * 4}}}""";
        });
        var model = new OllamaEmbeddingModel(new HttpClient(handler), Options(dimensions: 3, batchSize: 2));

        var documents = await model.EmbedAsync(["a", "b", "c"], EmbeddingPurpose.Document);
        var query = await model.EmbedAsync(["q"], EmbeddingPurpose.Query);

        Assert.Equal(3, documents.Vectors.Count);
        Assert.Equal(12, documents.Usage.InputTokens);
        Assert.Equal(3, handler.Requests.Count); // two batches, then the query
        Assert.Equal("http://ollama.test:11434/api/embed", handler.Requests[0].Request.RequestUri!.ToString());
        Assert.Equal(["search_document: a", "search_document: b"], Inputs(handler.Requests[0].Body));
        Assert.Equal(["search_document: c"], Inputs(handler.Requests[1].Body));
        Assert.Equal(["search_query: q"], Inputs(handler.Requests[2].Body));
        Assert.Equal([0.1f, 0.2f, 0.3f], query.Vectors[0]);
    }

    [Fact]
    public async Task Tei_sends_batches_with_the_task_prefix_and_reads_the_token_header()
    {
        var handler = new RecordingHandler(
            (_, body) => "[" + string.Join(",", Enumerable.Repeat("[0.6,0.8,0.0]", JsonDocument.Parse(body).RootElement.GetProperty("inputs").GetArrayLength())) + "]",
            new Dictionary<string, string> { ["x-compute-tokens"] = "7" });
        var options = Options(dimensions: 3, batchSize: 2);
        options.Url = "http://embeddings.test";
        var model = new TeiEmbeddingModel(new HttpClient(handler), options);

        var documents = await model.EmbedAsync(["a", "b", "c"], EmbeddingPurpose.Document);
        var query = await model.EmbedAsync(["q"], EmbeddingPurpose.Query);

        Assert.Equal(("Tei", 3), (model.Provider, documents.Vectors.Count));
        Assert.Equal(14, documents.Usage.InputTokens); // two batches, 7 tokens each (from the header)
        Assert.Equal("http://embeddings.test/embed", handler.Requests[0].Request.RequestUri!.ToString());
        var first = JsonDocument.Parse(handler.Requests[0].Body).RootElement;
        Assert.Equal(["search_document: a", "search_document: b"], first.GetProperty("inputs").EnumerateArray().Select(e => e.GetString()));
        Assert.True(first.GetProperty("truncate").GetBoolean());
        Assert.True(first.GetProperty("normalize").GetBoolean());
        Assert.Equal("search_query: q", JsonDocument.Parse(handler.Requests[2].Body).RootElement.GetProperty("inputs")[0].GetString());
        Assert.Equal([0.6f, 0.8f, 0f], query.Vectors[0]);
    }

    [Fact]
    public async Task Tei_sends_texts_sorted_by_length_and_returns_vectors_in_the_callers_order()
    {
        // The fake server encodes each input's length in its vector, so we can see which vector belongs to which text.
        var handler = new RecordingHandler((_, body) => "[" + string.Join(",",
            JsonDocument.Parse(body).RootElement.GetProperty("inputs").EnumerateArray().Select(e => $"[{e.GetString()!.Length},0,0]")) + "]");
        var options = Options(dimensions: 3, batchSize: 2);
        options.DocumentPrefix = string.Empty;
        var model = new TeiEmbeddingModel(new HttpClient(handler), options);
        string[] texts = ["a long text here", "x", "medium one", "abc"];

        var result = await model.EmbedAsync(texts, EmbeddingPurpose.Document);

        Assert.Equal(texts.Select(t => (float)t.Length), result.Vectors.Select(v => v[0]));
        var sent = handler.Requests.SelectMany(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("inputs").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["x", "abc", "medium one", "a long text here"], sent);
    }

    [Fact]
    public async Task Tei_vector_of_the_wrong_size_is_an_error()
    {
        var model = new TeiEmbeddingModel(new HttpClient(new RecordingHandler((_, _) => "[[0.1,0.2]]")), Options(dimensions: 768, batchSize: 8));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => model.EmbedAsync(["a"], EmbeddingPurpose.Document));
        Assert.Contains("Ai__Embedding__Dimensions", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ollama_vector_of_the_wrong_size_is_an_error()
    {
        var handler = new RecordingHandler((_, _) => """{"embeddings":[[0.1,0.2]],"prompt_eval_count":1}""");
        var model = new OllamaEmbeddingModel(new HttpClient(handler), Options(dimensions: 768, batchSize: 8));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => model.EmbedAsync(["a"], EmbeddingPurpose.Document));
        Assert.Contains("Ai__Embedding__Dimensions", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fake_embeddings_are_stable_unit_vectors_and_shared_words_are_closer()
    {
        var model = new FakeEmbeddingModel("fake", 256);

        var result = await model.EmbedAsync(
            ["Introduction to machine learning", "Machine learning for beginners", "Medieval French poetry", ""], EmbeddingPurpose.Document);
        var v = result.Vectors;

        Assert.All(v, x => Assert.Equal(1.0, Math.Sqrt(x.Sum(f => (double)f * f)), precision: 5));
        Assert.Equal(v[0], model.Embed("Introduction to machine learning")); // deterministic
        Assert.True(Cosine(v[0], v[1]) > Cosine(v[0], v[2]));
    }

    private static EmbeddingOptions Options(int dimensions, int batchSize) => new()
    {
        Model = "nomic-embed-text",
        Dimensions = dimensions,
        Url = "http://ollama.test:11434",
        BatchSize = batchSize,
    };

    private static string[] Inputs(string body) =>
        [.. JsonDocument.Parse(body).RootElement.GetProperty("input").EnumerateArray().Select(e => e.GetString()!)];

    private static double Cosine(float[] a, float[] b) => a.Zip(b, (x, y) => (double)x * y).Sum();
}
