using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Scraper.Core.Ai;
using Scraper.Data;
using Scraper.Infrastructure;
using Scraper.Infrastructure.Ai;
using Scraper.IntegrationTests.Fixtures;

namespace Scraper.IntegrationTests.Ai;

/// <summary>Every model call, successful or not, is written to ModelCalls with its tokens and cost.</summary>
[Collection(PostgresCollection.Name)]
public sealed class ModelUsageTests(PostgresFixture db)
{
    [Fact]
    public async Task Chat_and_embedding_calls_are_recorded_with_their_cost()
    {
        await using var services = Build();
        var models = services.GetRequiredService<IModels>();
        var operation = Operation();

        var answer = await models.Chat(ModelRole.Answer).CompleteAsync(new ChatRequest(new string('s', 400), "What is CS 345?", operation));
        await models.Embedding.EmbedAsync(["one two three"], EmbeddingPurpose.Document);

        await using var context = db.CreateContext();
        var chat = await context.ModelCalls.SingleAsync(c => c.Operation == operation);
        Assert.Equal(("Answer", "Fake", "claude-opus-5-5", true), (chat.Role, chat.Provider, chat.Model, chat.Succeeded));
        Assert.Equal(answer.Usage.InputTokens, chat.InputTokens);
        Assert.Equal(0m, chat.CostUsd); // fakes cost nothing
        Assert.True(await context.ModelCalls.AnyAsync(c => c.Role == "Embedding" && c.Operation == "embed-documents" && c.InputTokens == 3));
    }

    [Fact]
    public async Task Failed_call_is_recorded_and_priced_calls_get_a_cost()
    {
        await using var services = Build();
        var log = services.GetRequiredService<ModelUsageLog>();
        var failing = new MeteredChatModel(new BrokenModel(), ModelRole.Extraction, log);
        var operation = Operation();

        await Assert.ThrowsAsync<HttpRequestException>(() => failing.CompleteAsync(new ChatRequest("s", "p", operation)));
        await log.RecordAsync("Extraction", operation, "Claude", "claude-haiku-5-5", new ModelUsage(10_000, 2_000), TimeSpan.FromSeconds(1), null);

        await using var context = db.CreateContext();
        var calls = await context.ModelCalls.Where(c => c.Operation == operation).OrderBy(c => c.Id).ToListAsync();
        Assert.Equal(2, calls.Count);
        Assert.False(calls[0].Succeeded);
        Assert.Contains("overloaded", calls[0].Error, StringComparison.Ordinal);
        Assert.Equal(0.002m, calls[1].CostUsd); // 10k input at $0.10 + 2k output at $0.50 per million
    }

    private static string Operation() => "test-" + Guid.NewGuid().ToString("N");

    private ServiceProvider Build()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Provider"] = "PostgreSql",
            ["Ai:Chat:Provider"] = "Fake",
            ["Ai:Embedding:Provider"] = "Fake",
            ["Ai:Embedding:Dimensions"] = "32",
        }).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddDbContext<ScraperDbContext>(o => DatabaseSetup.Configure(o, db.Provider, db.ConnectionString));
        services.AddAiModels(config);
        return services.BuildServiceProvider();
    }

    private sealed class BrokenModel : IChatModel
    {
        public string Provider => "Claude";

        public string Model => "claude-haiku-5-5";

        public Task<ChatResponse> CompleteAsync(ChatRequest request, CancellationToken ct = default) =>
            throw new HttpRequestException("529 overloaded");
    }
}
