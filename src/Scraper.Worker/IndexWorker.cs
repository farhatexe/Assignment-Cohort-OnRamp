using Microsoft.Extensions.Options;
using Scraper.Core.Crawling;
using Scraper.Core.Graph;
using Scraper.Core.Indexing;
using Scraper.Infrastructure.Graph;
using Scraper.Infrastructure.Indexing;
using Scraper.Infrastructure.Queue;

namespace Scraper.Worker;

/// <summary>
/// Consumes index.jobs (Phase 2): chunk and embed one document version per job (<see cref="DocumentIndexer"/>).
/// Runs only when Indexing__Enabled is on (never on SQL Server).
///
/// Failures (the embedding server is down, the database is busy) get the same treatment as crawl
/// jobs: the job is re-published with a growing delay, and after the last attempt it goes to
/// index.poison and so to the dead-letter table. A message is acked only once its result is
/// committed or its retry is safely queued; a worker killed mid-job leaves it to another worker.
///
/// After a catalog page is indexed, the provenance of its graph facts is re-linked to the new chunks
/// (no model call). When graph extraction is on (Extraction__Enabled), the page also queues its extract
/// job: extraction reads the new chunks, so it must come after indexing.
/// </summary>
public sealed class IndexWorker(
    IndexQueue queue,
    IExtractPublisher extractQueue,
    IServiceScopeFactory scopes,
    IOptions<IndexingOptions> options,
    IOptions<ExtractionOptions> extraction,
    ILogger<IndexWorker> logger) : BackgroundService
{
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(20);
    private int _inFlight;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        if (!o.Enabled)
        {
            logger.LogInformation("Indexing is off (Indexing__Enabled); not consuming {Queue}", IndexQueue.JobsQueue);
            return;
        }

        using var processing = new CancellationTokenSource();
        var concurrency = (ushort)Math.Clamp(o.Concurrency, 1, 16);
        ConsumerHandle? consumer = null;
        while (consumer is null && !stoppingToken.IsCancellationRequested)
        {
            try
            {
                consumer = await queue.ConsumeAsync(IndexQueue.JobsQueue, concurrency, HandleAsync, processing.Token);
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

        logger.LogInformation("Consuming {Queue} with concurrency {Concurrency}", IndexQueue.JobsQueue, concurrency);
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

    private async Task<bool> HandleAsync(IndexJob job, RabbitMQ.Client.Events.BasicDeliverEventArgs delivery, CancellationToken ct)
    {
        Interlocked.Increment(ref _inFlight);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<DocumentIndexer>().IndexAsync(job, ct);
            if (result.Outcome != "Indexed")
            {
                logger.LogInformation("{Outcome} {Url} v{Version}: {Reason}", result.Outcome, job.Url, job.Version, result.Reason ?? $"{result.Chunks} chunks");
            }
            else if (Ontology.Default.InstitutionForSite(job.SiteKey) is not null)
            {
                // New chunks: the facts' provenance follows them (no model call; indexing runs on PostgreSQL only).
                await scope.ServiceProvider.GetRequiredService<GraphExtractor>().RelinkAsync(job.DocumentId, ct);
                if (extraction.Value.Enabled)
                {
                    await extractQueue.PublishAsync(new ExtractJob(job.DocumentId, job.Version, job.CrawlId, job.SiteKey, job.Url), ct: CancellationToken.None);
                }
            }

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

    private async Task<bool> RescheduleAsync(IndexJob job, Exception error)
    {
        var o = options.Value;
        var retry = new RetryPolicy(o.MaxAttempts, TimeSpan.FromSeconds(o.BaseDelaySeconds), TimeSpan.FromSeconds(o.MaxDelaySeconds));
        var next = job with { LastError = $"{error.GetType().Name}: {error.Message}" };
        try
        {
            if (retry.CanRetry(job.Attempt))
            {
                var delay = TimeSpan.FromSeconds(Math.Max(5, retry.NextDelay(job.Attempt, null, Random.Shared).TotalSeconds));
                logger.LogWarning("Index job for {Url} failed (attempt {Attempt}/{Max}): {Message}; retrying in {Delay:0}s",
                    job.Url, job.Attempt, o.MaxAttempts, error.Message, delay.TotalSeconds);
                await queue.PublishAsync(next with { Attempt = job.Attempt + 1 }, delay, CancellationToken.None);
            }
            else
            {
                logger.LogError(error, "Index job for {Url} failed {Attempt} times; moved to the dead-letter queue", job.Url, job.Attempt);
                await queue.PublishPoisonAsync(next, CancellationToken.None);
            }

            return true;
        }
        catch (Exception publishError)
        {
            logger.LogError(publishError, "Could not reschedule the index job for {Url}; it will be redelivered", job.Url);
            await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None);
            return false;
        }
    }
}
