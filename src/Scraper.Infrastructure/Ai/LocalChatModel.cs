using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Scraper.Core.Ai;

namespace Scraper.Infrastructure.Ai;

/// <summary>
/// A chat model on our own machine (Ai__Chat__Provider = Local), through the chat-completions request
/// that llama.cpp and Ollama both accept (POST /v1/chat/completions). No cost per call and no text
/// leaves the network, but a model small enough for a laptop CPU is weaker than Claude and slow.
/// The server limits the output to the JSON schema, so the answer has the right shape; whether its
/// content is right is checked by the caller, as for Claude.
/// </summary>
public sealed class LocalChatModel(HttpClient http, LocalChatOptions options) : IChatModel
{
    public const string ClientName = "local-chat";

    public string Provider => "Local";

    public string Model => options.Model;

    public async Task<ChatResponse> CompleteAsync(ChatRequest request, CancellationToken ct = default)
    {
        var body = new CompletionRequest(
            options.Model,
            [new Message("system", request.System), new Message("user", request.Prompt)],
            Math.Min(request.MaxTokens, options.MaxTokens),
            request.JsonSchema is { } schema ? new ResponseFormat(new NamedSchema("answer", schema)) : null);

        var url = new Uri(new Uri(options.Url.TrimEnd('/') + "/"), "v1/chat/completions");
        using var response = await http.PostAsJsonAsync(url, body, ct);
        if (!response.IsSuccessStatusCode)
        {
            // The server's message says what is wrong (still loading, prompt longer than the context).
            var detail = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException(
                $"The local chat server answered {(int)response.StatusCode}: {detail[..Math.Min(300, detail.Length)]}", null, response.StatusCode);
        }

        var completion = await response.Content.ReadFromJsonAsync<CompletionResponse>(ct);
        var choice = completion?.Choices is [var first, ..]
            ? first
            : throw new InvalidOperationException("The local chat server returned an empty response");

        // Input is the uncached part of the prompt, as for Claude (see AiOptions.Prices).
        var cached = completion.Usage?.Details?.CachedTokens ?? 0;
        var usage = new ModelUsage((completion.Usage?.PromptTokens ?? 0) - cached, completion.Usage?.CompletionTokens ?? 0, CacheReadTokens: cached);
        return new ChatResponse(choice.Message.Content ?? string.Empty, StopReason(choice.FinishReason), options.Model, usage);
    }

    /// <summary>The server's words for why it stopped, in the words the rest of the code uses (Claude's).</summary>
    private static string StopReason(string? reason) => reason switch
    {
        "stop" => "end_turn",
        "length" => "max_tokens",
        _ => reason ?? "unknown",
    };

    /// <summary>
    /// temperature 0: the same question gets the same answer, so an evaluation can be repeated.
    /// enable_thinking false: hidden reasoning would take minutes per question on a CPU.
    /// </summary>
    private sealed record CompletionRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("messages")] IReadOnlyList<Message> Messages,
        [property: JsonPropertyName("max_tokens")] int MaxTokens,
        [property: JsonPropertyName("response_format"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ResponseFormat? Format)
    {
        [JsonPropertyName("temperature")]
        public double Temperature => 0;

        [JsonPropertyName("chat_template_kwargs")]
        public TemplateSettings Template => new(false);
    }

    private sealed record TemplateSettings([property: JsonPropertyName("enable_thinking")] bool EnableThinking);

    private sealed record Message(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string? Content);

    private sealed record ResponseFormat([property: JsonPropertyName("json_schema")] NamedSchema Schema)
    {
        [JsonPropertyName("type")]
        public string Type => "json_schema";
    }

    private sealed record NamedSchema(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("schema")] JsonElement Schema)
    {
        [JsonPropertyName("strict")]
        public bool Strict => true;
    }

    private sealed record CompletionResponse(
        [property: JsonPropertyName("choices")] IReadOnlyList<Choice>? Choices,
        [property: JsonPropertyName("usage")] TokenUsage? Usage);

    private sealed record Choice(
        [property: JsonPropertyName("message")] Message Message,
        [property: JsonPropertyName("finish_reason")] string? FinishReason);

    private sealed record TokenUsage(
        [property: JsonPropertyName("prompt_tokens")] long PromptTokens,
        [property: JsonPropertyName("completion_tokens")] long CompletionTokens,
        [property: JsonPropertyName("prompt_tokens_details")] TokenDetails? Details);

    private sealed record TokenDetails([property: JsonPropertyName("cached_tokens")] long CachedTokens);
}
