using Microsoft.Extensions.Options;
using Scraper.Data;
using Scraper.Infrastructure.Graph;

namespace Scraper.Worker;

/// <summary>
/// Keeps the graph tables in step with the facts (M11): every Extraction__GraphBuildSeconds, if the
/// current facts changed since the last build, rebuild the graph (<see cref="GraphBuilder"/>). One
/// worker builds at a time (an advisory lock); the others see "Busy" and try again next time.
/// Runs only on PostgreSQL. It makes no model call, so it runs whether extraction is on or off.
/// </summary>
public sealed class GraphBuildService(
    IServiceScopeFactory scopes, IConfiguration config, IOptions<ExtractionOptions> options, ILogger<GraphBuildService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var seconds = options.Value.GraphBuildSeconds;
        if (DatabaseSetup.GetProvider(config) != DatabaseProvider.PostgreSql || seconds <= 0)
        {
            logger.LogInformation("Graph builds are off (PostgreSQL only; Extraction__GraphBuildSeconds={Seconds})", seconds);
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(seconds));
        while (await timer.WaitForNextTickAsync(stoppingToken).AsTask().ContinueWith(t => !t.IsCanceled && t.Result, TaskScheduler.Default))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<GraphBuilder>().BuildAsync(force: false, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Graph build failed: {Message}", ex.Message); // recorded in GraphBuilds; tried again next time
            }
        }
    }
}
