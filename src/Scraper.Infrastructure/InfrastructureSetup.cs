using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Scraper.Core.Ai;
using Scraper.Data;
using Scraper.Infrastructure.Ai;
using Scraper.Infrastructure.Crawling;
using Scraper.Infrastructure.Fetching;
using Scraper.Infrastructure.Indexing;
using Scraper.Infrastructure.Queue;
using Scraper.Infrastructure.Redis;
using Scraper.Infrastructure.Sites;
using StackExchange.Redis;

namespace Scraper.Infrastructure;

/// <summary>
/// Registers everything shared by the API and the workers. All settings come from configuration,
/// i.e. environment variables in Docker:
///   ConnectionStrings__Scraper, ConnectionStrings__Redis, ConnectionStrings__RabbitMq,
///   Database__Provider, Crawler__*, Indexing__*, Extraction__*, Ai__* (and ANTHROPIC_API_KEY).
/// </summary>
public static class InfrastructureSetup
{
    public static IServiceCollection AddScraperInfrastructure(this IServiceCollection services, IConfiguration config, string clientName)
    {
        services.Configure<CrawlerOptions>(config.GetSection(CrawlerOptions.Section));
        services.Configure<IndexingOptions>(config.GetSection(IndexingOptions.Section));
        services.Configure<Graph.ExtractionOptions>(config.GetSection(Graph.ExtractionOptions.Section));
        if (DatabaseSetup.GetProvider(config) != DatabaseProvider.PostgreSql)
        {
            services.PostConfigure<IndexingOptions>(o => o.Enabled = false); // Phase 2 is PostgreSQL only
            services.PostConfigure<Graph.ExtractionOptions>(o => o.Enabled = false);
        }

        services.AddScraperDatabase(config);
        services.AddAiModels(config);

        var redis = config.GetConnectionString("Redis") ?? "localhost:6379";
        services.AddSingleton<IConnectionMultiplexer>(_ =>
        {
            var options = ConfigurationOptions.Parse(redis);
            options.AbortOnConnectFail = false; // keep retrying while Redis starts
            options.ClientName = clientName;
            return ConnectionMultiplexer.Connect(options);
        });

        var rabbit = config.GetConnectionString("RabbitMq") ?? "amqp://guest:guest@localhost:5672/";
        services.AddSingleton(_ => new RabbitMqConnection(rabbit, clientName));
        services.AddSingleton<JobQueue>();
        services.AddSingleton<IJobPublisher>(sp => sp.GetRequiredService<JobQueue>());
        services.AddSingleton<IndexQueue>();
        services.AddSingleton<IIndexPublisher>(sp => sp.GetRequiredService<IndexQueue>());
        services.AddSingleton<ExtractQueue>();
        services.AddSingleton<IExtractPublisher>(sp => sp.GetRequiredService<ExtractQueue>());

        services.AddSingleton<DomainRateLimiter>();
        services.AddSingleton<SeenSet>();
        services.AddSingleton<RobotsCache>();
        services.AddSingleton<WorkerRegistry>();
        services.AddSingleton(sp => new SiteCatalog(SiteCatalog.Load(sp.GetRequiredService<IOptions<CrawlerOptions>>().Value.SitesPath)));
        services.AddScoped<CrawlCoordinator>();
        services.AddScoped<DocumentIndexer>();
        services.AddScoped(sp => new Retrieval.HybridSearch(
            sp.GetRequiredService<ScraperDbContext>(), sp.GetRequiredService<IModels>(), sp.GetRequiredService<ILogger<Retrieval.HybridSearch>>())
        {
            QueryEmbeddingTimeout = TimeSpan.FromSeconds(sp.GetRequiredService<IOptions<AiOptions>>().Value.Embedding.QueryTimeoutSeconds),
        });
        services.AddScoped<Retrieval.GraphRetriever>();
        services.AddScoped<Answering.AnswerService>();
        services.AddScoped<Graph.GraphExtractor>();
        services.AddScoped<Graph.GraphBuilder>();
        services.AddScoped<Graph.GraphQueries>();

        services.AddHttpClient(RobotsCache.HttpClientName, ConfigureClient)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All });

        return services;
    }

    /// <summary>Phase 2 models behind <see cref="IModels"/>; which ones is configuration (<see cref="AiOptions"/>).</summary>
    public static IServiceCollection AddAiModels(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<AiOptions>(config.GetSection(AiOptions.Section));
        var provider = DatabaseSetup.GetProvider(config);
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<ModelUsageLog>(sp, provider));
        services.AddSingleton<IModels, ModelRegistry>();
        services.AddHttpClient(TeiEmbeddingModel.ClientName, c => c.Timeout = TimeSpan.FromMinutes(5)); // a batch of large chunks on CPU
        services.AddHttpClient(TeiRerankModel.ClientName, c => c.Timeout = TimeSpan.FromMinutes(2)); // one question, a few dozen chunks: 20 took about 20 s on a laptop CPU
        services.AddHttpClient(OllamaEmbeddingModel.ClientName, c => c.Timeout = TimeSpan.FromMinutes(5)); // first call loads the model
        services.AddHttpClient(LocalChatModel.ClientName, c => c.Timeout = TimeSpan.FromMinutes(10)); // a small model reading a few thousand tokens on a laptop CPU
        return services;
    }

    /// <summary>Worker-only services: fetchers and the job processor.</summary>
    public static IServiceCollection AddCrawlerPipeline(this IServiceCollection services)
    {
        services.AddHttpClient(HttpPageFetcher.ClientName, ConfigureClient)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false, // redirects are queued as their own URL
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });
        services.AddSingleton<IPageFetcher, HttpPageFetcher>();
        services.AddSingleton<IPageFetcher, BrowserPageFetcher>();
        services.AddScoped<CrawlJobProcessor>();
        return services;
    }

    internal static void ConfigureClient(IServiceProvider sp, HttpClient client)
    {
        var options = sp.GetRequiredService<IOptions<CrawlerOptions>>().Value;
        client.DefaultRequestHeaders.UserAgent.ParseAdd(options.UserAgent);
        client.Timeout = TimeSpan.FromSeconds(options.RequestTimeoutSeconds);
    }
}
