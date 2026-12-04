using Scraper.Core.Crawling;

namespace Scraper.Infrastructure.Queue;

/// <summary>Publishing side of the queue (lets tests record jobs instead of using RabbitMQ).</summary>
public interface IJobPublisher
{
    Task PublishAsync(CrawlJob job, TimeSpan? delay = null, CancellationToken ct = default);
}
