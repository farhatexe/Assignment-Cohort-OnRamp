using System.Net;
using System.Text.Json;
using Scraper.Core.Ai;
using Scraper.Infrastructure.Ai;

namespace Scraper.UnitTests.Ai;

/// <summary>The local chat model: the request llama.cpp and Ollama accept, and how its answer is read.</summary>
public sealed class LocalChatModelTests
{
    private const string Reply = """
        {"choices":[{"message":{"role":"assistant","content":"{\"ok\":true}"},"finish_reason":"stop"}],
         "usage":{"prompt_tokens":100,"completion_tokens":7,"prompt_tokens_details":{"cached_tokens":60}}}
        """;

    [Fact]
    public async Task Sends_the_schema_and_repeatable_settings_and_reads_the_usage()
    {
        var handler = new RecordingHandler((_, _) => Reply);
        var schema = JsonDocument.Parse("""{"type":"object"}""").RootElement;

        var response = await Model(handler).CompleteAsync(new ChatRequest("rules", "question", "ask") { JsonSchema = schema, MaxTokens = 16_000 });

        Assert.Equal(("""{"ok":true}""", "end_turn", "small-model"), (response.Text, response.StopReason, response.Model));
        Assert.Equal(new ModelUsage(40, 7, CacheReadTokens: 60), response.Usage); // input: the uncached part only
        Assert.Equal("http://chat.test:8080/v1/chat/completions", handler.Requests[0].Request.RequestUri!.ToString());

        var body = JsonDocument.Parse(handler.Requests[0].Body).RootElement;
        Assert.Equal(["system:rules", "user:question"],
            body.GetProperty("messages").EnumerateArray().Select(m => $"{m.GetProperty("role")}:{m.GetProperty("content")}"));
        Assert.Equal(500, body.GetProperty("max_tokens").GetInt32()); // the local limit, not the caller's 16,000
        Assert.Equal(0, body.GetProperty("temperature").GetDouble());
        Assert.False(body.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
        var format = body.GetProperty("response_format");
        Assert.Equal("json_schema", format.GetProperty("type").GetString());
        Assert.Equal("object", format.GetProperty("json_schema").GetProperty("schema").GetProperty("type").GetString());
    }

    [Fact]
    public async Task Without_a_schema_no_format_is_sent_and_a_cut_off_answer_is_truncated()
    {
        var handler = new RecordingHandler((_, _) => """{"choices":[{"message":{"role":"assistant","content":"half an ans"},"finish_reason":"length"}]}""");

        var response = await Model(handler).CompleteAsync(new ChatRequest("s", "p", "ask") { MaxTokens = 50 });

        Assert.True(response.Truncated);
        Assert.Equal(ModelUsage.None, response.Usage); // a server that reports no usage
        var body = JsonDocument.Parse(handler.Requests[0].Body).RootElement;
        Assert.False(body.TryGetProperty("response_format", out _));
        Assert.Equal(50, body.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task A_server_error_carries_the_servers_reason()
    {
        using var http = new HttpClient(new ErrorHandler());

        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            new LocalChatModel(http, Options()).CompleteAsync(new ChatRequest("s", "p", "ask")));

        Assert.Contains("503", error.Message, StringComparison.Ordinal);
        Assert.Contains("Loading model", error.Message, StringComparison.Ordinal);
    }

    private static LocalChatModel Model(RecordingHandler handler) => new(new HttpClient(handler), Options());

    private static LocalChatOptions Options() => new() { Url = "http://chat.test:8080", Model = "small-model", MaxTokens = 500 };

    private sealed class ErrorHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("""{"error":{"message":"Loading model"}}""") });
    }
}
