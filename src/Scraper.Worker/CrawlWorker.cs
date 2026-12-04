using Microsoft.Extensions.Options;
using Scraper.Infrastructure;
using Scraper.Infrastructure.Crawling;
using Scraper.Infrastructure.Queue;
using Scraper.Infrastructure.Redis;

namespace Scraper.Worker;

/// <summary>
/// Consumes crawl.jobs. A message is acked only after the processor has committed its result,
/// so if this container is killed mid-task the broker hands the job to another worker.
///
/// Graceful shutdown (docker stop / scale down): stop receiving new jobs, let the jobs in
/// progress finish for up to <see cref="DrainTimeout"/>, then cancel the rest; unfinished
/// jobs are not acked and are redelivered.
/// </summary>
public sealed class CrawlWorker(
    JobQueue queue,
    IServiceScopeFactory scopes,
    WorkerState state,
    WorkerRegistry registry,
    IOptions<CrawlerOptions> options,
    ILogger<CrawlWorker> logger) : BackgroundService
{
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(20);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var processing = new CancellationTokenSource();
        var concurrency = (ushort)Math.Clamp(options.Value.Concurrency, 1, 32);

        var consumer = await ConnectAsync(concurrency, processing.Token, stoppingToken);
        if (consumer is null)
        {
            return;
        }

        logger.LogInformation("Worker {Id} consuming {Queue} with concurrency {Concurrency}", state.Id, JobQueue.JobsQueue, concurrency);

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }

        logger.LogInformation("Worker {Id} stopping: draining {InFlight} job(s)", state.Id, state.InFlight);
        await consumer.StopReceivingAsync();

        var deadline = DateTime.UtcNow + DrainTimeout;
        while (state.InFlight > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(200, CancellationToken.None);
        }

        await processing.CancelAsync(); // anything still running is abandoned (not acked -> redelivered)
        await consumer.DisposeAsync();
    }

    private async Task<ConsumerHandle?> ConnectAsync(ushort concurrency, CancellationToken processing, CancellationToken stoppingToken)
    {
        // RabbitMQ may still be starting: retry until it accepts us.
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                return await queue.ConsumeAsync(JobQueue.JobsQueue, concurrency, HandleAsync, processing);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Queue not reachable yet ({Message}); retrying in 3s", ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken).ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }

        return null;
    }

    private async Task<bool> HandleAsync(Core.Crawling.CrawlJob job, RabbitMQ.Client.Events.BasicDeliverEventArgs delivery, CancellationToken ct)
    {
        state.Begin(job.Url);
        var failed = true;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var processor = scope.ServiceProvider.GetRequiredService<CrawlJobProcessor>();
            var outcome = await processor.ProcessAsync(job, delivery.Redelivered, ct);
            failed = outcome == JobOutcome.DeadLettered;
            await registry.IncrementAsync(outcome == JobOutcome.Done ? "pages" : outcome.ToString().ToLowerInvariant());
            return true; // ack: the result is committed
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // shutting down: leave unacked
        }
        catch (Exception ex)
        {
            // Unexpected (database down, bug...): requeue; the quorum queue's delivery limit
            // moves it to crawl.poison if it keeps failing.
            logger.LogError(ex, "Job for {Url} failed unexpectedly; it will be redelivered", job.Url);
            await registry.IncrementAsync("errors");
            return false;
        }
        finally
        {
            state.End(failed);
        }
    }
}
