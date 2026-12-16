using Scraper.Core.Content;

namespace Scraper.Web.Api;

// The JSON shapes returned by Scraper.Api. The UI only reads them.

public sealed record LoginResponse(string AccessToken, string UserName, string Role, DateTimeOffset ExpiresAt);

public sealed record CrawlSummary(
    Guid Id, string Site, string Mode, string Status, DateTimeOffset StartedAt, DateTimeOffset? CompletedAt,
    int MaxPages, int MaxDepth, string? RequestedBy);

public sealed record CrawlError(string Url, string Status, int Attempts, string? Error, DateTimeOffset UpdatedAt);

public sealed record CrawlProgress(
    CrawlSummary Crawl, IReadOnlyDictionary<string, int> Counts, int Total, int Done, IReadOnlyList<CrawlError> RecentErrors)
{
    public int Count(string status) => Counts.GetValueOrDefault(status);

    public int Percent => Total == 0 ? 0 : (int)Math.Round(100.0 * Done / Total);
}

public sealed record QueueInfo(uint Ready, uint Retrying, uint Poison, uint Consumers, uint Total);

public sealed record WorkerSummary(string Id, DateTimeOffset StartedAt, DateTimeOffset LastSeen, long Processed, long Failed, string? CurrentUrl);

public sealed record StatsResponse(
    QueueInfo Queue, IReadOnlyList<WorkerSummary> Workers, IReadOnlyDictionary<string, long> Counters,
    int Documents, int PendingDeadLetters, IReadOnlyList<CrawlSummary> RecentCrawls);

public sealed record SiteInfo(string Key, string Name, string FetchMode, IReadOnlyList<string> StartUrls, int MaxPages, int MaxDepth, double RequestsPerSecond);

public sealed record DeadLetterInfo(
    long Id, Guid CrawlId, string Site, string Url, int Attempts, string LastError, string Status,
    DateTimeOffset FirstFailedAt, DateTimeOffset LastFailedAt, DateTimeOffset? RetriedAt, string Kind = "Crawl");

public sealed record Paged<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize)
{
    public int Pages => PageSize == 0 ? 0 : (int)Math.Ceiling(Total / (double)PageSize);
}

public sealed record SearchHit(
    Guid DocumentId, string Url, string SiteKey, string Title, string SnippetHtml, double Rank, int Version, DateTimeOffset CrawledAt);

public sealed record SearchResult(IReadOnlyList<SearchHit> Items, int Total, int Page, int PageSize)
{
    public int Pages => PageSize == 0 ? 0 : (int)Math.Ceiling(Total / (double)PageSize);
}

public sealed record DocumentSummary(Guid Id, Guid PageId, string Site, string Url, string Title, int Version, DateTimeOffset CrawledAt, bool IsRemoved);

public sealed record DocumentDetail(
    Guid Id, Guid PageId, string Site, string Url, string Title, int Version, string ContentHash,
    DateTimeOffset CrawledAt, bool IsRemoved, IReadOnlyList<ContentBlock> Blocks, IReadOnlyDictionary<string, string> Fields);

public sealed record VersionSummary(int Version, string Title, string ContentHash, Guid CrawlId, DateTimeOffset CrawledAt);

public sealed record VersionDetail(
    int Version, string Title, string ContentHash, Guid CrawlId, DateTimeOffset CrawledAt,
    IReadOnlyList<ContentBlock> Blocks, IReadOnlyDictionary<string, string> Fields);

public sealed record LinkInfo(string TargetUrl, string Text, Guid? TargetDocumentId);
