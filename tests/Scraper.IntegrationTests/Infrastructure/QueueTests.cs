using System.Diagnostics;
using RabbitMQ.Client;
using Scraper.Core.Crawling;
using Scraper.Core.Indexing;
using Scraper.Infrastructure.Queue;
using Scraper.IntegrationTests.Fixtures;

namespace Scraper.IntegrationTests.Infrastructure;

/// <summary>
/// Runs in order inside one collection because all tests share the same queues.
/// Each test only reacts to its own crawl id, and drains/acks anything else.
/// </summary>
[Collection(RabbitMqCollection.Name)]
public sealed class QueueTests(RabbitMqFixture rabbit)
{
    [Fact]
    public async Task Published_job_is_consumed_and_acked()
    {
        await using var connection = new RabbitMqConnection(rabbit.ConnectionString, "test");
        await using var queue = new JobQueue(connection);
        var job = NewJob();
        var received = new TaskCompletionSource<CrawlJob>();

        await using var channel = await queue.ConsumeAsync(JobQueue.JobsQueue, 1, (j, _, _) =>
        {
            if (j.CrawlId == job.CrawlId)
            {
                received.TrySetResult(j);
            }

            return Task.FromResult(true);
        }, CancellationToken.None);

        await queue.PublishAsync(job);

        Assert.Equal(job, await received.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Job_of_a_killed_worker_is_redelivered_to_another_worker()
    {
        var job = NewJob();
        var firstGotIt = new TaskCompletionSource();
        var secondGotIt = new TaskCompletionSource<bool>();

        // Worker A: receives the job and "dies" before acking (process stops, connection dropped).
        using var killA = new CancellationTokenSource();
        var workerA = new RabbitMqConnection(rabbit.ConnectionString, "worker-a");
        var queueA = new JobQueue(workerA);
        await queueA.ConsumeAsync(JobQueue.JobsQueue, 1, async (j, _, ct) =>
        {
            if (j.CrawlId != job.CrawlId)
            {
                return true;
            }

            firstGotIt.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct); // stuck mid-task, never acks
            return true;
        }, killA.Token);

        await using (var publisher = new RabbitMqConnection(rabbit.ConnectionString, "publisher"))
        await using (var pq = new JobQueue(publisher))
        {
            await pq.PublishAsync(job);
        }

        await firstGotIt.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Worker B starts, then A is killed.
        await using var workerB = new RabbitMqConnection(rabbit.ConnectionString, "worker-b");
        await using var queueB = new JobQueue(workerB);
        await using var channelB = await queueB.ConsumeAsync(JobQueue.JobsQueue, 1, (j, ea, _) =>
        {
            if (j.CrawlId == job.CrawlId)
            {
                secondGotIt.TrySetResult(ea.Redelivered);
            }

            return Task.FromResult(true);
        }, CancellationToken.None);

        // Kill A: its work stops and its connection goes away without an ack.
        await killA.CancelAsync();
        await workerA.DisposeAsync(); // the unacked message returns to the queue

        var redelivered = await secondGotIt.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(redelivered);
    }

    [Fact]
    public async Task Delayed_job_waits_in_a_retry_band_then_returns_to_the_main_queue()
    {
        await using var connection = new RabbitMqConnection(rabbit.ConnectionString, "test-delay");
        await using var queue = new JobQueue(connection);
        var job = NewJob() with { Attempt = 2 };
        var received = new TaskCompletionSource<long>();
        var clock = Stopwatch.StartNew();

        await using var channel = await queue.ConsumeAsync(JobQueue.JobsQueue, 1, (j, _, _) =>
        {
            if (j.CrawlId == job.CrawlId)
            {
                received.TrySetResult(clock.ElapsedMilliseconds);
            }

            return Task.FromResult(true);
        }, CancellationToken.None);

        await queue.PublishAsync(job, TimeSpan.FromSeconds(2));

        var elapsed = await received.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.InRange(elapsed, 1900, 10_000);
    }

    [Fact]
    public async Task Queue_stats_report_waiting_jobs()
    {
        await using var connection = new RabbitMqConnection(rabbit.ConnectionString, "test-stats");
        await using var queue = new JobQueue(connection);

        await queue.PublishAsync(NewJob(), TimeSpan.FromMinutes(5)); // parked in a retry band
        var stats = await queue.GetStatsAsync();

        Assert.True(stats.Retrying >= 1);
    }

    [Fact]
    public async Task Index_job_travels_on_its_own_queue()
    {
        await using var connection = new RabbitMqConnection(rabbit.ConnectionString, "test-index");
        await using var crawlQueue = new JobQueue(connection);
        await using var indexQueue = new IndexQueue(connection);
        var job = new IndexJob(Guid.NewGuid(), 3, Guid.NewGuid(), "books", "https://books.example/" + Guid.NewGuid().ToString("N"));
        var received = new TaskCompletionSource<IndexJob>();

        await using var channel = await indexQueue.ConsumeAsync(IndexQueue.JobsQueue, 1, (j, _, _) =>
        {
            if (j.DocumentId == job.DocumentId)
            {
                received.TrySetResult(j);
            }

            return Task.FromResult(true);
        }, CancellationToken.None);

        var crawlBefore = (await crawlQueue.GetStatsAsync()).Total;
        await indexQueue.PublishAsync(job);

        Assert.Equal(job, await received.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        await indexQueue.PublishAsync(job, TimeSpan.FromMinutes(5)); // waits in index.retry.10m, not in a crawl band
        Assert.True((await indexQueue.GetStatsAsync()).Retrying >= 1);
        Assert.Equal(crawlBefore, (await crawlQueue.GetStatsAsync()).Total);
    }

    [Theory]
    [InlineData(5, "index.retry.5s")]
    [InlineData(90, "index.retry.2m")]
    public void Index_delays_use_the_index_bands(int seconds, string band) =>
        Assert.Equal(band, QueueTopology.Index.BandFor(TimeSpan.FromSeconds(seconds)));

    [Theory]
    [InlineData(1, "crawl.retry.5s")]
    [InlineData(5, "crawl.retry.5s")]
    [InlineData(6, "crawl.retry.30s")]
    [InlineData(90, "crawl.retry.2m")]
    [InlineData(3600, "crawl.retry.10m")]
    public void Delay_maps_to_the_smallest_band_that_fits(int seconds, string band) =>
        Assert.Equal(band, JobQueue.BandFor(TimeSpan.FromSeconds(seconds)));

    private static CrawlJob NewJob() => new(Guid.NewGuid(), "books", "https://books.example/" + Guid.NewGuid().ToString("N"), 0);
}
