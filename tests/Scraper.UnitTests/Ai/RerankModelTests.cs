using System.Text.Json;
using Scraper.Infrastructure.Ai;

namespace Scraper.UnitTests.Ai;

/// <summary>The re-ranker (bonus A+): TEI's /rerank and the fake used in tests.</summary>
public sealed class RerankModelTests
{
    [Fact]
    public async Task Tei_sends_the_query_and_texts_and_puts_the_scores_back_in_the_texts_order()
    {
        // TEI answers best first, by index; the model returns scores in the caller's order.
        var handler = new RecordingHandler((_, _) => """[{"index":2,"score":0.97},{"index":0,"score":0.40},{"index":1,"score":0.01}]""",
            new Dictionary<string, string> { ["x-compute-tokens"] = "42" });
        var model = new TeiRerankModel(new HttpClient(handler), new RerankOptions { Url = "http://reranker.test", Model = "BAAI/bge-reranker-base" });

        var result = await model.RerankAsync("machine learning", ["a", "b", "c"]);

        Assert.Equal([0.40, 0.01, 0.97], result.Scores);
        Assert.Equal(42, result.Usage.InputTokens);
        Assert.Equal("http://reranker.test/rerank", handler.Requests[0].Request.RequestUri!.ToString());
        var body = JsonDocument.Parse(handler.Requests[0].Body).RootElement;
        Assert.Equal("machine learning", body.GetProperty("query").GetString());
        Assert.Equal(["a", "b", "c"], body.GetProperty("texts").EnumerateArray().Select(e => e.GetString()));
        Assert.True(body.GetProperty("truncate").GetBoolean());
        Assert.False(body.GetProperty("raw_scores").GetBoolean());
    }

    [Fact]
    public async Task Tei_sends_no_more_texts_at_once_than_the_server_accepts()
    {
        // Each batch is answered with its own indexes; the score is the text's number, so the order can be checked.
        var handler = new RecordingHandler((_, body) => "[" + string.Join(",", JsonDocument.Parse(body).RootElement.GetProperty("texts")
            .EnumerateArray().Select((t, i) => $$"""{"index":{{i}},"score":{{t.GetString()}}}""").Reverse()) + "]");
        var model = new TeiRerankModel(new HttpClient(handler), new RerankOptions { Url = "http://reranker.test" });

        var numbers = Enumerable.Range(0, 60).Select(i => 159 - (3 * i)).ToList(); // 159 down to -18: mixed lengths, longest first
        var result = await model.RerankAsync("q", [.. numbers.Select(i => $"{i}")]);

        Assert.Equal(numbers.Select(i => (double)i), result.Scores); // sent sorted by length, returned in the caller's order
        Assert.Equal(2, handler.Requests.Count); // 32 + 28
    }

    [Fact]
    public async Task Tei_answer_that_misses_a_text_is_an_error_and_no_texts_need_no_call()
    {
        var handler = new RecordingHandler((_, _) => """[{"index":0,"score":0.5}]""");
        var model = new TeiRerankModel(new HttpClient(handler), new RerankOptions { Url = "http://reranker.test" });

        await Assert.ThrowsAsync<InvalidOperationException>(() => model.RerankAsync("q", ["a", "b"]));
        Assert.Empty((await model.RerankAsync("q", [])).Scores);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Fake_scores_the_share_of_query_words_a_text_has()
    {
        var result = await new FakeRerankModel("fake").RerankAsync("graph algorithms course", ["Graph algorithms.", "graph", "poetry"]);

        Assert.Equal([2.0 / 3, 1.0 / 3, 0.0], result.Scores);
    }
}
