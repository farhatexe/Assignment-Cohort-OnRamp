using System.Text.Json;
using Scraper.Core.Content;
using Scraper.Core.Crawling;

namespace Scraper.Api;

// Request / response shapes of the public API (shown in Swagger).

public sealed record LoginRequest(string UserName, string Password);

public sealed record LoginResponse(string AccessToken, string UserName, string Role, DateTimeOffset ExpiresAt);

public sealed record StartCrawlRequest(string Site, CrawlMode Mode = CrawlMode.Full, int? MaxPages = null, int? MaxDepth = null);

public sealed record CrawlSummary(
    Guid Id, string Site, string Mode, string Status, DateTimeOffset StartedAt, DateTimeOffset? CompletedAt,
    int MaxPages, int MaxDepth, string? RequestedBy);

public sealed record CrawlError(string Url, string Status, int Attempts, string? Error, DateTimeOffset UpdatedAt);

/// <param name="Crawl">The crawl itself.</param>
/// <param name="Counts">Number of URLs per task status (Queued, Succeeded, Unchanged, Retrying, DeadLettered...).</param>
/// <param name="Total">URLs registered in this crawl so far.</param>
/// <param name="Done">URLs that reached a final status.</param>
/// <param name="RecentErrors">Latest URLs that are retrying, dead-lettered or rejected.</param>
public sealed record CrawlProgress(
    CrawlSummary Crawl, IReadOnlyDictionary<string, int> Counts, int Total, int Done, IReadOnlyList<CrawlError> RecentErrors);

public sealed record DocumentSummary(
    Guid Id, Guid PageId, string Site, string Url, string Title, int Version, DateTimeOffset CrawledAt, bool IsRemoved);

public sealed record DocumentDetail(
    Guid Id, Guid PageId, string Site, string Url, string Title, int Version, string ContentHash,
    DateTimeOffset CrawledAt, bool IsRemoved, IReadOnlyList<ContentBlock> Blocks, IReadOnlyDictionary<string, string> Fields);

public sealed record VersionSummary(int Version, string Title, string ContentHash, Guid CrawlId, DateTimeOffset CrawledAt);

public sealed record VersionDetail(
    int Version, string Title, string ContentHash, Guid CrawlId, DateTimeOffset CrawledAt,
    IReadOnlyList<ContentBlock> Blocks, IReadOnlyDictionary<string, string> Fields);

// One line of an export file (JSON Lines): a document's current content plus its older versions
// (PreviousVersions, oldest first; empty when the document has one version).
public sealed record ExportedDocument(
    Guid Id, string Url, string Site, string Title, IReadOnlyList<ContentBlock> Blocks, IReadOnlyDictionary<string, string> Fields,
    string ContentHash, DateTimeOffset CrawledAt, int Version, bool IsRemoved, IReadOnlyList<VersionDetail> PreviousVersions);

public sealed record LinkInfo(string TargetUrl, string Text, Guid? TargetDocumentId);

public sealed record RawPage(
    Guid PageId, string Url, string Site, int? StatusCode, bool NotModified, string FetchMode, DateTimeOffset FetchedAt,
    int DurationMs, string? ETag, string? LastModified, IReadOnlyDictionary<string, string> Headers, string? RawHtml,
    string? ContentHash, bool IsRemoved, Guid CrawlId);

/// <summary>A failed job. Kind is the queue it came from: Crawl (fetch a URL) or Index (Phase 2 indexing).</summary>
public sealed record DeadLetterInfo(
    long Id, Guid CrawlId, string Site, string Url, int Attempts, string LastError, string Status,
    DateTimeOffset FirstFailedAt, DateTimeOffset LastFailedAt, DateTimeOffset? RetriedAt, string Kind);

public sealed record SiteInfo(string Key, string Name, string FetchMode, IReadOnlyList<string> StartUrls, int MaxPages, int MaxDepth, double RequestsPerSecond);

public sealed record QueueInfo(uint Ready, uint Retrying, uint Poison, uint Consumers, uint Total);

public sealed record WorkerSummary(string Id, DateTimeOffset StartedAt, DateTimeOffset LastSeen, long Processed, long Failed, string? CurrentUrl);

public sealed record HealthResponse(string Status, bool Database, bool Redis, bool Queue, QueueInfo? QueueLength, int ActiveWorkers);

public sealed record StatsResponse(
    QueueInfo Queue, IReadOnlyList<WorkerSummary> Workers, IReadOnlyDictionary<string, long> Counters,
    int Documents, int PendingDeadLetters, IReadOnlyList<CrawlSummary> RecentCrawls);

public sealed record Paged<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize);

internal static class Json
{
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>For export files: like <see cref="Web"/>, but empty (null) properties are left out.</summary>
    public static readonly JsonSerializerOptions Export = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static IReadOnlyList<ContentBlock> Blocks(string json) =>
        JsonSerializer.Deserialize<List<ContentBlock>>(json, Web) ?? [];

    public static IReadOnlyDictionary<string, string> Map(string? json) =>
        string.IsNullOrEmpty(json) ? new Dictionary<string, string>() : JsonSerializer.Deserialize<Dictionary<string, string>>(json, Web) ?? [];
}

/// <summary>Model usage so far. UnpricedCalls: calls to a model with no configured price, not in TotalCostUsd.</summary>
public sealed record UsageResponse(decimal TotalCostUsd, int Calls, int UnpricedCalls, IReadOnlyList<UsageRow> ByModel);

public sealed record UsageRow(
    string Role, string Model, int Calls, int Failed, long InputTokens, long OutputTokens, long CacheReadTokens, long CacheWriteTokens,
    decimal CostUsd, int UnpricedCalls);

/// <summary>Phase 2 index progress. A document counts as indexed for a setting when its current version is.</summary>
public sealed record IndexStatusResponse(
    bool Enabled, string EmbeddingModel, IReadOnlyList<string> Settings, int CachedEmbeddings, QueueInfo? Queue, IReadOnlyList<IndexStatusRow> Sites);

public sealed record IndexStatusRow(string Site, string Setting, int Documents, int IndexedDocuments, int CurrentChunks);

public sealed record RebuildResponse(int Queued);

/// <summary>
/// Hybrid search result. KeywordCandidates / VectorCandidates: how many chunks each side found
/// (up to 50 each) before fusion. Warnings: for example, vector search unavailable.
/// </summary>
public sealed record HybridSearchResponse(
    string Query, string? Site, string Setting, int KeywordCandidates, int VectorCandidates, IReadOnlyList<string> Warnings,
    IReadOnlyList<Scraper.Infrastructure.Retrieval.HybridHit> Items);

/// <summary>
/// Extract jobs queued (one per page); <c>Courses</c>: course records in a sample (0 for a full run);
/// <c>NotIndexed</c>: catalog pages left out because their current version is not indexed yet.
/// </summary>
public sealed record ExtractQueuedResponse(int Queued, int Courses, int NotIndexed, string? Model);

/// <summary>
/// Extraction progress. <c>SpentUsd</c>: what extraction calls have cost so far (all runs), from the usage
/// log; extraction stops calling the model at <c>CapUsd</c> (Extraction__MaxCostUsd).
/// </summary>
public sealed record ExtractStatusResponse(
    bool Enabled, string? Model, string PromptVersion, decimal SpentUsd, decimal CapUsd, int CurrentFacts, QueueInfo? Queue, IReadOnlyList<ExtractStatusRow> Sites);

/// <summary>
/// Course records with a current extraction by one model ("rules" for the structural facts), by status
/// (Accepted, Partial, Invalid, Refused, Rules), with the facts stored and the items rejected.
/// </summary>
public sealed record ExtractStatusRow(string Site, string Model, int Records, IReadOnlyDictionary<string, int> ByStatus, int Facts, int Rejected, int FromCache);

public sealed record ExtractionListResponse(int Count, IReadOnlyList<ExtractionItem> Items);

/// <summary>One course record's current extraction by one model, with its provenance.</summary>
public sealed record ExtractionItem(
    string Course, string Model, string Status, string Url, int Version, long? ChunkId, string PromptVersion, bool FromCache, DateTimeOffset CreatedAt,
    IReadOnlyList<FactItem> Facts, IReadOnlyList<Scraper.Core.Graph.Rejection> Rejected);

/// <summary>One accepted fact: <c>Span</c> is the supporting text, <c>ChunkId</c> the small chunk that holds it.</summary>
public sealed record FactItem(
    string Kind, string Type, string From, string? To, IReadOnlyDictionary<string, System.Text.Json.JsonElement> Properties, string? Span, string Source, long? ChunkId);

/// <summary>
/// Two models on the course records both extracted. <c>SameRelation</c>: relations (type, target, and the
/// kind of a requirement) both found; <c>SameExactly</c>: of those, how many also agree on every property;
/// <c>Agreement</c>: SameRelation over the relations found by either (Jaccard); <c>Cost</c>: every
/// extraction call of each model so far, not only this sample.
/// </summary>
public sealed record ExtractCompareResponse(
    int Courses, ModelSide A, ModelSide B, int SameRelation, int SameExactly, double Agreement,
    IReadOnlyDictionary<string, ModelCost> Cost, IReadOnlyList<CompareCourse> PerCourse);

public sealed record ModelSide(string Model, int Records, int Invalid, int RejectedItems, int Relations);

public sealed record ModelCost(int Calls, decimal Usd);

public sealed record CompareCourse(string Course, IReadOnlyList<string> Both, IReadOnlyList<string> OnlyA, IReadOnlyList<string> OnlyB);

/// <summary>The knowledge graph (M11). <c>Model</c>: whose facts the graph uses besides the rules; <c>Stubs</c>: courses named but not crawled.</summary>
public sealed record GraphStatusResponse(
    string Model, GraphBuildInfo? LastBuild, IReadOnlyDictionary<string, int> Nodes, int Stubs,
    IReadOnlyDictionary<string, int> Edges, int Evidence, IReadOnlyDictionary<string, int> Merges);

public sealed record GraphBuildInfo(
    long Id, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, string Model, int Facts, int Nodes, int Edges, int Merges, int Problems, string? Error);

/// <summary>Merges of entity resolution; <c>Total</c> counts all merges (of the rule, when filtered).</summary>
public sealed record GraphMergesResponse(int Total, IReadOnlyList<GraphMergeItem> Items);

/// <summary>One merge: the forms it joined, how many pages (the first five), and supporting text.</summary>
public sealed record GraphMergeItem(string Node, string Rule, IReadOnlyList<string> Forms, int PageCount, IReadOnlyList<string> Pages, IReadOnlyList<string> Spans);

public sealed record GraphSearchResponse(int Count, IReadOnlyList<Scraper.Infrastructure.Graph.GraphNodeView> Nodes);
