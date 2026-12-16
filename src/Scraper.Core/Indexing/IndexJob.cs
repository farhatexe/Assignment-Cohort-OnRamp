namespace Scraper.Core.Indexing;

/// <summary>
/// One unit of Phase 2 work on the index queue: "index this version of this document"
/// (chunk it, embed the chunks, extract entities and relations).
/// <see cref="CrawlId"/> is the crawl that stored the version; it ties a failed job to the dead-letter table.
/// </summary>
public sealed record IndexJob(
    Guid DocumentId,
    int Version,
    Guid CrawlId,
    string SiteKey,
    string Url,
    int Attempt = 1,
    string? LastError = null);
