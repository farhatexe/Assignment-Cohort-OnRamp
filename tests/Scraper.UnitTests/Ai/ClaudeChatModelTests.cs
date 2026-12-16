using System.Text.Json;
using Anthropic;
using Scraper.Core.Ai;
using Scraper.Infrastructure.Ai;

namespace Scraper.UnitTests.Ai;

/// <summary>Checks the exact request sent to the Messages API, against a fake server (no key, no cost).</summary>
public sealed class ClaudeChatModelTests
{
    private const string Reply = """
        {
          "id": "msg_test", "type": "message", "role": "assistant", "model": "claude-opus-5-5",
          "content": [
            { "type": "thinking", "thinking": "", "signature": "sig" },
            { "type": "text", "text": "Hello " },
            { "type": "text", "text": "world" }
          ],
          "stop_reason": "end_turn", "stop_sequence": null,
          "usage": { "input_tokens": 12, "output_tokens": 5, "cache_read_input_tokens": 900, "cache_creation_input_tokens": 30 }
        }
        """;

    [Fact]
    public async Task Opus_request_sets_effort_cached_system_schema_and_refusal_fallback()
    {
        var (model, handler) = Create("claude-opus-5-5", "high");
        using var schema = JsonDocument.Parse("""{"type":"object","properties":{"name":{"type":"string"}},"required":["name"],"additionalProperties":false}""");

        var response = await model.CompleteAsync(new ChatRequest("You extract.", "Some text", "extract")
        {
            MaxTokens = 1000,
            CacheSystem = true,
            JsonSchema = schema.RootElement,
        });

        var (request, body) = Assert.Single(handler.Requests);
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        Assert.DoesNotContain(":null", body, StringComparison.Ordinal); // unset fields are left out, not sent as null
        Assert.Equal("claude-opus-5-5", root.GetProperty("model").GetString());
        Assert.Equal(1000, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal("high", root.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.Equal("json_schema", root.GetProperty("output_config").GetProperty("format").GetProperty("type").GetString());
        Assert.Equal("object", root.GetProperty("output_config").GetProperty("format").GetProperty("schema").GetProperty("type").GetString());
        var system = root.GetProperty("system")[0];
        Assert.Equal("You extract.", system.GetProperty("text").GetString());
        Assert.Equal("ephemeral", system.GetProperty("cache_control").GetProperty("type").GetString());
        Assert.Equal("Some text", root.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal("default", root.GetProperty("fallbacks").GetString());
        Assert.False(root.TryGetProperty("thinking", out _)); // thinking stays on its default (adaptive)
        Assert.Contains(ClaudeChatModel.FallbackBeta, string.Join(",", request.Headers.GetValues("anthropic-beta")), StringComparison.Ordinal);

        Assert.Equal("Hello world", response.Text);
        Assert.Equal("end_turn", response.StopReason);
        Assert.Equal("claude-opus-5-5", response.Model);
        Assert.Equal(new ModelUsage(12, 5, 900, 30), response.Usage);
    }

    [Fact]
    public async Task Haiku_request_has_no_fallback_and_no_cache_or_schema_unless_asked()
    {
        var (model, handler) = Create("claude-haiku-5-5", "medium");

        await model.CompleteAsync(new ChatRequest("System", "Prompt", "extract"));

        var (request, body) = Assert.Single(handler.Requests);
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        Assert.DoesNotContain(":null", body, StringComparison.Ordinal);
        Assert.Equal("medium", root.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.False(root.GetProperty("output_config").TryGetProperty("format", out _));
        Assert.False(root.GetProperty("system")[0].TryGetProperty("cache_control", out _));
        Assert.False(root.TryGetProperty("fallbacks", out _));
        Assert.False(request.Headers.Contains("anthropic-beta") &&
            request.Headers.GetValues("anthropic-beta").Any(v => v.Contains(ClaudeChatModel.FallbackBeta, StringComparison.Ordinal)));
    }

    [Fact]
    public void Unknown_effort_is_rejected() =>
        Assert.Throws<ArgumentException>(() => ClaudeChatModel.ParseEffort("extreme"));

    private static (ClaudeChatModel Model, RecordingHandler Handler) Create(string model, string effort)
    {
        var handler = new RecordingHandler((_, _) => Reply);
        var client = new AnthropicClient
        {
            ApiKey = "test-key",
            BaseUrl = "https://claude.test",
            HttpClient = new HttpClient(handler),
            MaxRetries = 0,
        };
        return (new ClaudeChatModel(client, model, effort), handler);
    }
}
