namespace Scraper.Core.Crawling;

/// <summary>One unit of work on the queue: "fetch this URL for this crawl".</summary>
public sealed record CrawlJob(
    Guid CrawlId,
    string SiteKey,
    string Url,
    int Depth,
    int Attempt = 1,
    string? LastError = null);

public enum CrawlMode
{
    /// <summary>Fetch everything again; content hash decides whether a version is created.</summary>
    Full,

    /// <summary>Send ETag / If-Modified-Since so unchanged pages answer 304 and cost almost nothing.</summary>
    Incremental,
}
