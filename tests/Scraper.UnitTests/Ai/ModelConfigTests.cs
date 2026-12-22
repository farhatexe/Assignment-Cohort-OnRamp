using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Scraper.Core.Ai;
using Scraper.Infrastructure;
using Scraper.Infrastructure.Ai;

namespace Scraper.UnitTests.Ai;

public sealed class ModelConfigTests
{
    [Fact]
    public void Cost_uses_each_token_kind_at_its_own_rate()
    {
        var opus = new AiOptions().Prices["claude-opus-5-5"];

        Assert.Equal(24m, opus.CostOf(new ModelUsage(1_000_000, 1_000_000)));
        Assert.Equal(5.20m, opus.CostOf(new ModelUsage(0, 0, CacheReadTokens: 1_000_000, CacheWriteTokens: 1_000_000)));
        Assert.Equal(0.0006m, new AiOptions().Prices["claude-haiku-5-5"].CostOf(new ModelUsage(1000, 1000)));
    }

    [Fact]
    public void Defaults_follow_decision_D1_and_configuration_can_override_them()
    {
        var defaults = Build([]);
        Assert.Equal("claude-haiku-5-5", defaults.Chat(ModelRole.Extraction).Model);
        Assert.Equal("claude-opus-5-5", defaults.Chat(ModelRole.Answer).Model);
        Assert.Equal("claude-opus-5-5", defaults.Chat(ModelRole.Judge).Model);

        var custom = Build(new()
        {
            ["Ai:Chat:Provider"] = "Fake",
            ["Ai:Chat:Roles:Extraction:Model"] = "claude-opus-5-5",
            ["Ai:Embedding:Provider"] = "Fake",
            ["Ai:Embedding:Dimensions"] = "64",
        });
        Assert.Equal(("Fake", "claude-opus-5-5"), (custom.Chat(ModelRole.Extraction).Provider, custom.Chat(ModelRole.Extraction).Model));
        Assert.Equal("claude-haiku-5-5", new AiOptions().Chat.Roles[ModelRole.Extraction].Model); // defaults not changed by binding
        Assert.Equal(("Fake", 64), (custom.Embedding.Provider, custom.Embedding.Dimensions));
    }

    [Fact]
    public void The_local_provider_serves_every_role_with_its_one_model()
    {
        var models = Build(new() { ["Ai:Chat:Provider"] = "Local", ["Ai:Chat:Local:Model"] = "small-model" });

        // Named by the model that runs, so the usage log never shows a Claude model that was not called.
        Assert.All(Enum.GetValues<ModelRole>(), role => Assert.Equal(("Local", "small-model"), (models.Chat(role).Provider, models.Chat(role).Model)));
        Assert.Equal("small-model", models.Chat(ModelRole.Extraction, "claude-opus-5-5").Model);
    }

    [Fact]
    public void Unknown_provider_is_a_clear_error()
    {
        var models = Build(new() { ["Ai:Chat:Provider"] = "Gpt" });
        var error = Assert.Throws<InvalidOperationException>(() => models.Chat(ModelRole.Answer));
        Assert.Contains("Ai__Chat__Provider", error.Message, StringComparison.Ordinal);
    }

    private static IModels Build(Dictionary<string, string?> settings)
    {
        settings["Database:Provider"] = "SqlServer"; // no usage table: nothing is written
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IConfiguration>(config);
        services.AddAiModels(config);
        return services.BuildServiceProvider().GetRequiredService<IModels>();
    }
}
