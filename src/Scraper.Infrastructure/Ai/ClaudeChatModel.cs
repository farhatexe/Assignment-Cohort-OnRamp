using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using Scraper.Core.Ai;

namespace Scraper.Infrastructure.Ai;

/// <summary>
/// Claude through the official Anthropic SDK. Thinking stays on its default (adaptive); depth is set
/// with <c>effort</c>. Models that support it get the server-side refusal fallback: if the model
/// declines in a category that has a recommended fallback model, that model answers in the same call.
/// </summary>
public sealed class ClaudeChatModel(AnthropicClient client, string model, string effort) : IChatModel
{
    public const string FallbackBeta = "server-side-fallback-2026-07-01";

    /// <summary>Models that accept <c>fallbacks: "default"</c> (Haiku 5.5 has no server-side fallback).</summary>
    private static readonly HashSet<string> FallbackModels =
        ["claude-opus-5-5", "claude-opus-5", "claude-sonnet-5-5", "claude-fable-5-2", "claude-fable-5-1"];

    public string Provider => "Claude";

    public string Model => model;

    public async Task<ChatResponse> CompleteAsync(ChatRequest request, CancellationToken ct = default)
    {
        // Optional fields are set only when used: an unset field is left out of the request,
        // while a field set to null would be sent as "null".
        var parameters = new MessageCreateParams
        {
            Model = model,
            MaxTokens = request.MaxTokens,
            System = new List<BetaTextBlockParam>
            {
                request.CacheSystem
                    ? new BetaTextBlockParam { Text = request.System, CacheControl = new BetaCacheControlEphemeral() }
                    : new BetaTextBlockParam { Text = request.System },
            },
            Messages = [new BetaUserMessageParam { Content = request.Prompt }],
            OutputConfig = request.JsonSchema is { } schema
                ? new BetaOutputConfig { Effort = ParseEffort(effort), Format = new BetaJsonOutputFormat { Schema = ToDictionary(schema) } }
                : new BetaOutputConfig { Effort = ParseEffort(effort) },
        };

        if (FallbackModels.Contains(model))
        {
            parameters = parameters with { Betas = [FallbackBeta], Fallbacks = new Default() };
        }

        var response = await client.Beta.Messages.Create(parameters, ct);

        var text = string.Concat(response.Content.Select(b => b.Value).OfType<BetaTextBlock>().Select(t => t.Text));
        var usage = new ModelUsage(
            response.Usage.InputTokens,
            response.Usage.OutputTokens,
            response.Usage.CacheReadInputTokens ?? 0,
            response.Usage.CacheCreationInputTokens ?? 0);
        return new ChatResponse(text, response.StopReason?.Raw() ?? "unknown", response.Model.Raw(), usage);
    }

    public static Effort ParseEffort(string value) => value.ToLowerInvariant() switch
    {
        "low" => Effort.Low,
        "medium" => Effort.Medium,
        "high" => Effort.High,
        "xhigh" => Effort.Xhigh,
        "max" => Effort.Max,
        _ => throw new ArgumentException($"Unknown effort '{value}' (use low, medium, high, xhigh or max)", nameof(value)),
    };

    private static Dictionary<string, JsonElement> ToDictionary(JsonElement schema) =>
        schema.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
}
