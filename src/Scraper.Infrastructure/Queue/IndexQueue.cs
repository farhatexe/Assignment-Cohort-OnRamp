using Scraper.Core.Indexing;

namespace Scraper.Infrastructure.Queue;

/// <summary>Publishing side of the index queue (lets tests record jobs instead of using RabbitMQ).</summary>
public interface IIndexPublisher
{
    Task PublishAsync(IndexJob job, TimeSpan? delay = null, CancellationToken ct = default);
}

/// <summary>
/// The index queue: "index this document version". Same layout as the crawl queue
/// (<see cref="QueueTopology.Index"/>: index.jobs, index.retry.*, index.poison), so slow
/// model calls get the same retries and dead-letter handling without slowing down crawling.
/// </summary>
public sealed class IndexQueue(RabbitMqConnection connection) : MessageQueue<IndexJob>(connection, QueueTopology.Index), IIndexPublisher
{
    public static readonly string JobsQueue = QueueTopology.Index.JobsQueue;
    public static readonly string PoisonQueue = QueueTopology.Index.PoisonQueue;

    protected override string MessageId(IndexJob job) => $"{job.DocumentId:N}:v{job.Version}:{job.Attempt}{(job.Force ? ":force" : string.Empty)}";
}
