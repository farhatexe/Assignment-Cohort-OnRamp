using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Scraper.Data;
using Scraper.Infrastructure.Queue;
using Scraper.Infrastructure.Redis;
using Scraper.Infrastructure.Sites;
using StackExchange.Redis;

namespace Scraper.Infrastructure;

/// <summary>
/// Registers everything shared by the API and the workers. All settings come from configuration,
/// i.e. environment variables in Docker:
///   ConnectionStrings__Scraper, ConnectionStrings__Redis, ConnectionStrings__RabbitMq,
///   Database__Provider, Crawler__*.
/// </summary>
public static class InfrastructureSetup
{
    public static IServiceCollection AddScraperInfrastructure(this IServiceCollection services, IConfiguration config, string clientName)
    {
        services.Configure<CrawlerOptions>(config.GetSection(CrawlerOptions.Section));
        services.AddScraperDatabase(config);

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

        services.AddSingleton<DomainRateLimiter>();
        services.AddSingleton<SeenSet>();
        services.AddSingleton<RobotsCache>();
        services.AddSingleton<WorkerRegistry>();
        services.AddSingleton(sp => new SiteCatalog(SiteCatalog.Load(sp.GetRequiredService<IOptions<CrawlerOptions>>().Value.SitesPath)));
        services.AddScoped<CrawlCoordinator>();

        services.AddHttpClient(RobotsCache.HttpClientName, ConfigureClient)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All });

        return services;
    }

    internal static void ConfigureClient(IServiceProvider sp, HttpClient client)
    {
        var options = sp.GetRequiredService<IOptions<CrawlerOptions>>().Value;
        client.DefaultRequestHeaders.UserAgent.ParseAdd(options.UserAgent);
        client.Timeout = TimeSpan.FromSeconds(options.RequestTimeoutSeconds);
    }
}
