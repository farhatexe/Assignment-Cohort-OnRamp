using Microsoft.Extensions.Options;
using Scraper.Core.Crawling;
using Scraper.Core.Graph;
using Scraper.Infrastructure.Graph;
using Scraper.Infrastructure.Queue;

namespace Scraper.Worker;

/// <summary>
/// Consumes extract.jobs (Phase 2, M9): the graph facts of one document version per job (<see cref="GraphExtractor"/>).
/// Runs only when Extraction__Enabled is on (never on SQL Server), because model calls cost money.
///
/// Failures (Claude is unreachable or rate-limited, the version is not indexed yet) get the same
/// treatment as crawl and index jobs: the job is re-published with a growing delay, and after the
/// last attempt it goes to extract.poison and so to the dead-letter table. Records finished before
/// a failure are stored, so a retry does not pay for them again.
/// </summary>
public sealed class ExtractWorker(
    ExtractQueue queue,
    IServiceScopeFactory scopes,
    IOptions<ExtractionOptions> options,
    ILogger<ExtractWorker> logger) : BackgroundService
{
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(20);
    private int _inFlight;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        if (!o.Enabled)
        {
            logger.LogInformation("Extraction is off (Extraction__Enabled); not consuming {Queue}", ExtractQueue.JobsQueue);
            return;
        }

        using var processing = new CancellationTokenSource();
        var concurrency = (ushort)Math.Clamp(o.Concurrency, 1, 8);
        ConsumerHandle? consumer = null;
        while (consumer is null && !stoppingToken.IsCancellationRequested)
        {
            try
            {
                consumer = await queue.ConsumeAsync(ExtractQueue.JobsQueue, concurrency, HandleAsync, processing.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Queue not reachable yet ({Message}); retrying in 3s", ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken).ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }

        if (consumer is null)
        {
            return;
        }

        logger.LogInformation("Consuming {Queue} with concurrency {Concurrency}", ExtractQueue.JobsQueue, concurrency);
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }

        await consumer.StopReceivingAsync();
        var deadline = DateTime.UtcNow + DrainTimeout;
        while (Volatile.Read(ref _inFlight) > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(200, CancellationToken.None);
        }

        await processing.CancelAsync(); // unfinished jobs are not acked: they are redelivered
        await consumer.DisposeAsync();
    }

    private async Task<bool> HandleAsync(ExtractJob job, RabbitMQ.Client.Events.BasicDeliverEventArgs delivery, CancellationToken ct)
    {
        Interlocked.Increment(ref _inFlight);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<GraphExtractor>().ExtractAsync(job, ct);
            logger.LogInformation("{Outcome} {Url}: {Records} records, {Called} model calls, {Cached} from cache, {Accepted} facts, {Rejected} rejected{Reason}",
                result.Outcome, job.Url, result.Records, result.Called, result.Cached, result.Accepted, result.Rejected,
                result.Reason is null ? string.Empty : $" ({result.Reason})");

            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // shutting down: leave unacked
        }
        catch (Exception ex)
        {
            return await RescheduleAsync(job, ex);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    private async Task<bool> RescheduleAsync(ExtractJob job, Exception error)
    {
        var o = options.Value;
        var retry = new RetryPolicy(o.MaxAttempts, TimeSpan.FromSeconds(o.BaseDelaySeconds), TimeSpan.FromSeconds(o.MaxDelaySeconds));
        var next = job with { LastError = $"{error.GetType().Name}: {error.Message}" };
        try
        {
            if (retry.CanRetry(job.Attempt))
            {
                var delay = TimeSpan.FromSeconds(Math.Max(5, retry.NextDelay(job.Attempt, null, Random.Shared).TotalSeconds));
                logger.LogWarning("Extract job for {Url} failed (attempt {Attempt}/{Max}): {Message}; retrying in {Delay:0}s",
                    job.Url, job.Attempt, o.MaxAttempts, error.Message, delay.TotalSeconds);
                await queue.PublishAsync(next with { Attempt = job.Attempt + 1 }, delay, CancellationToken.None);
            }
            else
            {
                logger.LogError(error, "Extract job for {Url} failed {Attempt} times; moved to the dead-letter queue", job.Url, job.Attempt);
                await queue.PublishPoisonAsync(next, CancellationToken.None);
            }

            return true;
        }
        catch (Exception publishError)
        {
            logger.LogError(publishError, "Could not reschedule the extract job for {Url}; it will be redelivered", job.Url);
            await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None);
            return false;
        }
    }
}
