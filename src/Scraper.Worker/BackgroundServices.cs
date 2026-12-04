using Scraper.Core.Urls;
using Scraper.Data;
using Scraper.Infrastructure.Queue;
using Scraper.Infrastructure.Redis;

namespace Scraper.Worker;

/// <summary>
/// Every 5 seconds: publish this worker's heartbeat to Redis (dashboard "active workers") and
/// touch a file that the Docker HEALTHCHECK looks at. A killed worker stops beating and
/// disappears from the dashboard after 15 seconds.
/// </summary>
public sealed class HeartbeatService(WorkerRegistry registry, WorkerState state, ILogger<HeartbeatService> logger) : BackgroundService
{
    public const string HealthFile = "/tmp/worker-healthy";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try
            {
                await registry.HeartbeatAsync(new WorkerInfo(
                    state.Id, Environment.MachineName, state.StartedAt, DateTimeOffset.UtcNow, state.Processed, state.Failed, state.CurrentUrl));
                await File.WriteAllTextAsync(Path.Combine(Path.GetTempPath(), "worker-healthy"), DateTimeOffset.UtcNow.ToString("O"), stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Heartbeat failed: {Message}", ex.Message);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).AsTask().ContinueWith(t => !t.IsCanceled && t.Result, TaskScheduler.Default));
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await registry.RemoveAsync(state.Id); // clean exit: leave the dashboard immediately
    }
}

/// <summary>
/// Jobs that hit the quorum queue's delivery limit (a worker crashed on them again and again)
/// land in crawl.poison. Record them in the dead-letter table so admins can see and retry them.
/// </summary>
public sealed class PoisonQueueWorker(JobQueue queue, IServiceScopeFactory scopes, ILogger<PoisonQueueWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ConsumerHandle? consumer = null;
        while (consumer is null && !stoppingToken.IsCancellationRequested)
        {
            try
            {
                consumer = await queue.ConsumeAsync(JobQueue.PoisonQueue, 1, async (job, _, ct) =>
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var store = scope.ServiceProvider.GetRequiredService<CrawlStore>();
                    // Two ways to get here: a worker gave up after unexpected errors (LastError says why),
                    // or the broker's delivery limit was hit because workers kept crashing on this job.
                    var (attempts, error) = job.LastError?.StartsWith("Unexpected", StringComparison.Ordinal) == true
                        ? (job.Attempt, job.LastError)
                        : (JobQueue.DeliveryLimit, "Delivery limit exceeded: the job crashed a worker repeatedly");
                    await store.AddDeadLetterAsync(job.CrawlId, job.SiteKey, job.Url, UrlNormalizer.Hash(job.Url), job.Depth,
                        attempts, error, ct);
                    await store.TryCompleteCrawlAsync(job.CrawlId, ct);
                    logger.LogError("Poison job {Url} recorded in the dead-letter queue", job.Url);
                    return true;
                }, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken).ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }

        if (consumer is not null)
        {
            await consumer.DisposeAsync();
        }
    }
}
