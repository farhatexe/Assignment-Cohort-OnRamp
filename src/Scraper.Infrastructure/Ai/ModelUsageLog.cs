using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Scraper.Core.Ai;
using Scraper.Data;
using Scraper.Data.Entities;

namespace Scraper.Infrastructure.Ai;

/// <summary>
/// Writes one ModelCalls row per model call, with its cost. On SQL Server (no Phase 2 tables)
/// calls are only logged. A failure to write the row is logged and never fails the model call.
/// </summary>
public sealed class ModelUsageLog(IServiceScopeFactory scopes, IOptions<AiOptions> options, DatabaseProvider provider, ILogger<ModelUsageLog> logger)
{
    /// <summary>Local models (TEI, Ollama, llama.cpp) and fakes cost nothing per call.</summary>
    private static readonly HashSet<string> FreeProviders = new(StringComparer.OrdinalIgnoreCase) { "Tei", "Ollama", "Local", "Fake" };

    public decimal? CostOf(string provider, string model, ModelUsage usage) =>
        FreeProviders.Contains(provider) ? 0m
        : options.Value.Prices.TryGetValue(model, out var price) ? price.CostOf(usage)
        : null;

    public async Task RecordAsync(
        string role, string operation, string providerName, string model, ModelUsage usage, TimeSpan duration, string? error)
    {
        var cost = CostOf(providerName, model, usage);
        if (cost is null)
        {
            logger.LogWarning("No price configured for model {Model}: its cost is not counted (set Ai__Prices__{Model}__*)", model, model);
        }

        if (provider != DatabaseProvider.PostgreSql)
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ScraperDbContext>();
            db.ModelCalls.Add(new ModelCall
            {
                At = DateTimeOffset.UtcNow,
                Role = role,
                Operation = operation,
                Provider = providerName,
                Model = model,
                InputTokens = usage.InputTokens,
                OutputTokens = usage.OutputTokens,
                CacheReadTokens = usage.CacheReadTokens,
                CacheWriteTokens = usage.CacheWriteTokens,
                CostUsd = cost,
                DurationMs = (int)duration.TotalMilliseconds,
                Succeeded = error is null,
                Error = error is { Length: > 2000 } ? error[..2000] : error,
            });
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record a {Model} call in ModelCalls", model);
        }
    }
}
