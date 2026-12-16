using System.Diagnostics;
using Scraper.Core.Ai;

namespace Scraper.Infrastructure.Ai;

/// <summary>Wraps a chat model: every call, successful or not, is recorded in the usage log.</summary>
public sealed class MeteredChatModel(IChatModel inner, ModelRole role, ModelUsageLog log) : IChatModel
{
    public string Provider => inner.Provider;

    public string Model => inner.Model;

    public async Task<ChatResponse> CompleteAsync(ChatRequest request, CancellationToken ct = default)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            var response = await inner.CompleteAsync(request, ct);
            // Price by the model that answered: a refusal fallback may hand the call to another model.
            await log.RecordAsync(role.ToString(), request.Operation, Provider, response.Model, response.Usage, watch.Elapsed,
                response.Refused ? "Refused by the model" : null);
            return response;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await log.RecordAsync(role.ToString(), request.Operation, Provider, Model, ModelUsage.None, watch.Elapsed, $"{ex.GetType().Name}: {ex.Message}");
            throw;
        }
    }
}

/// <summary>Wraps an embedding model: every call is recorded in the usage log.</summary>
public sealed class MeteredEmbeddingModel(IEmbeddingModel inner, ModelUsageLog log) : IEmbeddingModel
{
    public const string Role = "Embedding";

    public string Provider => inner.Provider;

    public string Model => inner.Model;

    public int Dimensions => inner.Dimensions;

    public async Task<EmbeddingResponse> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPurpose purpose, CancellationToken ct = default)
    {
        var operation = purpose == EmbeddingPurpose.Query ? "embed-query" : "embed-documents";
        var watch = Stopwatch.StartNew();
        try
        {
            var response = await inner.EmbedAsync(texts, purpose, ct);
            await log.RecordAsync(Role, operation, Provider, Model, response.Usage, watch.Elapsed, null);
            return response;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await log.RecordAsync(Role, operation, Provider, Model, ModelUsage.None, watch.Elapsed, $"{ex.GetType().Name}: {ex.Message}");
            throw;
        }
    }
}
