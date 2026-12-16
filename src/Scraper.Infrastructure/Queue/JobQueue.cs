using Scraper.Core.Crawling;

namespace Scraper.Infrastructure.Queue;

/// <summary>The crawl queue: "fetch this URL for this crawl" (layout in <see cref="QueueTopology"/>).</summary>
public sealed class JobQueue(RabbitMqConnection connection) : MessageQueue<CrawlJob>(connection, QueueTopology.Crawl), IJobPublisher
{
    public static readonly string JobsQueue = QueueTopology.Crawl.JobsQueue;
    public static readonly string PoisonQueue = QueueTopology.Crawl.PoisonQueue;
    public const int DeliveryLimit = QueueTopology.DeliveryLimit;

    public static string BandFor(TimeSpan delay) => QueueTopology.Crawl.BandFor(delay);

    protected override string MessageId(CrawlJob job) => $"{job.CrawlId:N}:{job.Url}:{job.Attempt}";
}
