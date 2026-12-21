using Scraper.Core.Crawling;
using Scraper.Core.Graph;
using Scraper.Core.Indexing;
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
/// Jobs that hit a quorum queue's delivery limit (a worker crashed on them again and again)
/// land in crawl.poison, index.poison or extract.poison. Record them in the dead-letter table so admins can see and retry them.
/// </summary>
public sealed class PoisonQueueWorker(
    JobQueue crawlQueue, IndexQueue indexQueue, ExtractQueue extractQueue, IServiceScopeFactory scopes, ILogger<PoisonQueueWorker> logger)
    : BackgroundService
{
    private const string DeliveryLimitError = "Delivery limit exceeded: the job crashed a worker repeatedly";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var crawl = await ConsumeAsync(
            ct => crawlQueue.ConsumeAsync(JobQueue.PoisonQueue, 1, (job, _, c) => RecordCrawlJobAsync(job, c), ct), stoppingToken);
        await using var index = await ConsumeAsync(
            ct => indexQueue.ConsumeAsync(IndexQueue.PoisonQueue, 1, (job, _, c) => RecordIndexJobAsync(job, c), ct), stoppingToken);
        await using var extract = await ConsumeAsync(
            ct => extractQueue.ConsumeAsync(ExtractQueue.PoisonQueue, 1, (job, _, c) => RecordExtractJobAsync(job, c), ct), stoppingToken);

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    private async Task<bool> RecordCrawlJobAsync(CrawlJob job, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<CrawlStore>();
        // Two ways to get here: a worker gave up after unexpected errors (LastError says why),
        // or the broker's delivery limit was hit because workers kept crashing on this job.
        var (attempts, error) = job.LastError?.StartsWith("Unexpected", StringComparison.Ordinal) == true
            ? (job.Attempt, job.LastError)
            : (JobQueue.DeliveryLimit, DeliveryLimitError);
        await store.AddDeadLetterAsync(job.CrawlId, job.SiteKey, job.Url, UrlNormalizer.Hash(job.Url), job.Depth, attempts, error, ct);
        await store.TryCompleteCrawlAsync(job.CrawlId, ct);
        logger.LogError("Poison job {Url} recorded in the dead-letter queue", job.Url);
        return true;
    }

    private async Task<bool> RecordIndexJobAsync(IndexJob job, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<CrawlStore>();
        var (attempts, error) = job.LastError is not null
            ? (job.Attempt, job.LastError)
            : (QueueTopology.DeliveryLimit, DeliveryLimitError);
        await store.AddIndexDeadLetterAsync(job.CrawlId, job.SiteKey, job.Url, UrlNormalizer.Hash(job.Url), attempts, error,
            JobJson.Serialize(job), ct);
        logger.LogError("Poison index job {Url} v{Version} recorded in the dead-letter queue", job.Url, job.Version);
        return true;
    }

    private async Task<bool> RecordExtractJobAsync(ExtractJob job, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<CrawlStore>();
        var (attempts, error) = job.LastError is not null
            ? (job.Attempt, job.LastError)
            : (QueueTopology.DeliveryLimit, DeliveryLimitError);
        await store.AddExtractDeadLetterAsync(job.CrawlId, job.SiteKey, job.Url, UrlNormalizer.Hash(job.Url), attempts, error,
            JobJson.Serialize(job), ct);
        logger.LogError("Poison extract job {Url} v{Version} recorded in the dead-letter queue", job.Url, job.Version);
        return true;
    }

    /// <summary>Starts a consumer, retrying every 3 seconds while RabbitMQ is not reachable yet.</summary>
    private static async Task<ConsumerHandle?> ConsumeAsync(Func<CancellationToken, Task<ConsumerHandle>> start, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                return await start(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct).ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }

        return null;
    }
}
