using Scraper.Core.Graph;

namespace Scraper.Infrastructure.Queue;

/// <summary>Publishing side of the extract queue (lets tests record jobs instead of using RabbitMQ).</summary>
public interface IExtractPublisher
{
    Task PublishAsync(ExtractJob job, TimeSpan? delay = null, CancellationToken ct = default);
}

/// <summary>
/// The extract queue: "extract the graph facts of this document version" (M9). Same layout as the
/// crawl and index queues (<see cref="QueueTopology.Extract"/>), so model calls get the same retries
/// and dead-letter handling, and paid extraction never waits behind embedding (or the reverse).
/// </summary>
public sealed class ExtractQueue(RabbitMqConnection connection) : MessageQueue<ExtractJob>(connection, QueueTopology.Extract), IExtractPublisher
{
    public static readonly string JobsQueue = QueueTopology.Extract.JobsQueue;
    public static readonly string PoisonQueue = QueueTopology.Extract.PoisonQueue;

    protected override string MessageId(ExtractJob job) => $"{job.DocumentId:N}:v{job.Version}:{job.Model ?? "default"}:{job.Attempt}";
}
