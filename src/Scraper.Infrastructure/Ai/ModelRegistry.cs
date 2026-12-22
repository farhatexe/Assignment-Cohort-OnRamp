using Anthropic;
using Microsoft.Extensions.Options;
using Scraper.Core.Ai;

namespace Scraper.Infrastructure.Ai;

/// <summary>
/// Builds the configured models (<see cref="AiOptions"/>) and wraps each in the usage log.
/// The Claude client is created on first use, so services start without an API key
/// and only a call that needs Claude fails when the key is missing.
/// </summary>
public sealed class ModelRegistry(IOptions<AiOptions> options, IHttpClientFactory http, ModelUsageLog log) : IModels
{
    private readonly Lazy<AnthropicClient> _claude = new(() => new AnthropicClient());

    public IEmbeddingModel Embedding
    {
        get
        {
            var o = options.Value.Embedding;
            IEmbeddingModel model = o.Provider.ToLowerInvariant() switch
            {
                "tei" => new TeiEmbeddingModel(http.CreateClient(TeiEmbeddingModel.ClientName), o),
                "ollama" => new OllamaEmbeddingModel(http.CreateClient(OllamaEmbeddingModel.ClientName), o),
                "fake" => new FakeEmbeddingModel(o.Model, o.Dimensions),
                _ => throw new InvalidOperationException($"Unknown Ai__Embedding__Provider '{o.Provider}' (use Tei, Ollama or Fake)"),
            };
            return new MeteredEmbeddingModel(model, log);
        }
    }

    public IRerankModel? Reranker
    {
        get
        {
            var o = options.Value.Rerank;
            IRerankModel? model = o.Provider.ToLowerInvariant() switch
            {
                "none" or "" => null,
                "tei" => new TeiRerankModel(http.CreateClient(TeiRerankModel.ClientName), o),
                "fake" => new FakeRerankModel(o.Model),
                _ => throw new InvalidOperationException($"Unknown Ai__Rerank__Provider '{o.Provider}' (use None, Tei or Fake)"),
            };
            return model is null ? null : new MeteredRerankModel(model, log);
        }
    }

    public IChatModel Chat(ModelRole role)
    {
        var o = options.Value.Chat;
        if (!o.Roles.TryGetValue(role, out var settings) || string.IsNullOrWhiteSpace(settings.Model))
        {
            throw new InvalidOperationException($"No model configured for role {role} (Ai__Chat__Roles__{role}__Model)");
        }

        return Chat(role, settings.Model);
    }

    public IChatModel Chat(ModelRole role, string model)
    {
        var o = options.Value.Chat;
        var effort = o.Roles.TryGetValue(role, out var settings) ? settings.Effort : "medium";
        IChatModel chat = o.Provider.ToLowerInvariant() switch
        {
            "claude" => new ClaudeChatModel(_claude.Value, model, effort),
            "local" => new LocalChatModel(http.CreateClient(LocalChatModel.ClientName), o.Local), // one loaded model for every role
            "fake" => new FakeChatModel(model),
            _ => throw new InvalidOperationException($"Unknown Ai__Chat__Provider '{o.Provider}' (use Claude, Local or Fake)"),
        };
        return new MeteredChatModel(chat, role, log);
    }
}
