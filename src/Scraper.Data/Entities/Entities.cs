namespace Scraper.Data.Entities;

public enum CrawlStatus
{
    Running,
    Completed,
    Cancelled,
}

/// <summary>One crawl run of one site (full or incremental).</summary>
public class Crawl
{
    public Guid Id { get; set; }

    public required string SiteKey { get; set; }

    public required string Mode { get; set; }

    public CrawlStatus Status { get; set; } = CrawlStatus.Running;

    public int MaxPages { get; set; }

    public int MaxDepth { get; set; }

    public string? RequestedBy { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }
}

public enum CrawlTaskStatus
{
    Queued,
    Succeeded,
    Unchanged,
    Removed,
    SkippedRobots,
    Rejected,
    Retrying,
    DeadLettered,
    Redirected,
}

public static class CrawlTaskStatusExtensions
{
    /// <summary>A finished task is never processed again (duplicate deliveries are skipped).</summary>
    public static bool IsFinal(this CrawlTaskStatus status) =>
        status is not (CrawlTaskStatus.Queued or CrawlTaskStatus.Retrying);
}

/// <summary>
/// One URL inside one crawl. The unique (CrawlId, UrlHash) key makes enqueueing idempotent,
/// and counting rows by status gives the crawl's progress.
/// </summary>
public class CrawlTask
{
    public long Id { get; set; }

    public Guid CrawlId { get; set; }

    public required string UrlHash { get; set; }

    public required string Url { get; set; }

    public int Depth { get; set; }

    public CrawlTaskStatus Status { get; set; } = CrawlTaskStatus.Queued;

    public int Attempts { get; set; }

    public string? LastError { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A unique URL we know about. Pages are never deleted, only marked removed.</summary>
public class Page
{
    public Guid Id { get; set; }

    public required string SiteKey { get; set; }

    public required string Url { get; set; }

    public required string UrlHash { get; set; }

    public DateTimeOffset FirstSeenAt { get; set; }

    public DateTimeOffset? LastFetchedAt { get; set; }

    public int? LastStatusCode { get; set; }

    /// <summary>Validators for conditional requests on the next crawl.</summary>
    public string? ETag { get; set; }

    public string? LastModified { get; set; }

    public string? ContentHash { get; set; }

    public int CurrentVersion { get; set; }

    public bool IsRemoved { get; set; }

    public DateTimeOffset? RemovedAt { get; set; }
}

/// <summary>Raw fetch record: HTML, status code, headers and timing. One per page per crawl.</summary>
public class PageFetch
{
    public long Id { get; set; }

    public Guid PageId { get; set; }

    public Guid CrawlId { get; set; }

    public required string Url { get; set; }

    public int StatusCode { get; set; }

    public bool NotModified { get; set; }

    public required string FetchMode { get; set; }

    public DateTimeOffset FetchedAt { get; set; }

    public int DurationMs { get; set; }

    public string? HeadersJson { get; set; }

    public string? RawHtml { get; set; }

    public string? ContentHash { get; set; }

    public string? Error { get; set; }
}

/// <summary>
/// The CURRENT cleaned version of a page. This is the table the full-text index is built on.
/// History lives in <see cref="DocumentVersion"/>.
/// </summary>
public class Document
{
    public Guid Id { get; set; }

    public Guid PageId { get; set; }

    public required string SiteKey { get; set; }

    public required string Url { get; set; }

    public required string Title { get; set; }

    public required string PlainText { get; set; }

    public required string BlocksJson { get; set; }

    public required string FieldsJson { get; set; }

    public required string ContentHash { get; set; }

    public int Version { get; set; }

    public DateTimeOffset CrawledAt { get; set; }

    public bool IsRemoved { get; set; }
}

/// <summary>Immutable snapshot of a document. A new row is added only when the content hash changes.</summary>
public class DocumentVersion
{
    public long Id { get; set; }

    public Guid DocumentId { get; set; }

    public int Version { get; set; }

    public required string Title { get; set; }

    public required string BlocksJson { get; set; }

    public required string FieldsJson { get; set; }

    public required string ContentHash { get; set; }

    public Guid CrawlId { get; set; }

    public DateTimeOffset CrawledAt { get; set; }
}

/// <summary>An outgoing link of a document version (source page -> target URL, with its text).</summary>
public class Link
{
    public long Id { get; set; }

    public long DocumentVersionId { get; set; }

    public Guid SourcePageId { get; set; }

    public int Ordinal { get; set; }

    public required string TargetUrl { get; set; }

    public required string TargetUrlHash { get; set; }

    public required string Text { get; set; }
}

public enum DeadLetterStatus
{
    Pending,
    Retried,
}

/// <summary>A job that failed permanently. Admins can inspect and retry it.</summary>
public class DeadLetter
{
    public long Id { get; set; }

    /// <summary>Which queue the job came from: a crawl job (fetch a URL) or an index job (Phase 2).</summary>
    public JobKind Kind { get; set; } = JobKind.Crawl;

    /// <summary>The crawl the job belongs to (for an index job: the crawl that stored the version).</summary>
    public Guid CrawlId { get; set; }

    public required string SiteKey { get; set; }

    public required string Url { get; set; }

    public required string UrlHash { get; set; }

    public int Depth { get; set; }

    public int Attempts { get; set; }

    public required string LastError { get; set; }

    public DeadLetterStatus Status { get; set; } = DeadLetterStatus.Pending;

    public DateTimeOffset FirstFailedAt { get; set; }

    public DateTimeOffset LastFailedAt { get; set; }

    public DateTimeOffset? RetriedAt { get; set; }

    /// <summary>The failed job as JSON, for kinds that need more than the URL to be retried (index jobs).</summary>
    public string? Payload { get; set; }
}

public enum JobKind
{
    Crawl,
    Index,
    Extract,
}

/// <summary>
/// One call to a model (Phase 2, PostgreSQL only): tokens, cost and duration.
/// Summed, it gives the total indexing and evaluation cost.
/// </summary>
public class ModelCall
{
    public long Id { get; set; }

    public DateTimeOffset At { get; set; }

    /// <summary>Extraction, Answer, Judge or Embedding.</summary>
    public required string Role { get; set; }

    /// <summary>What the call was for, e.g. "extract" or "ask".</summary>
    public required string Operation { get; set; }

    public required string Provider { get; set; }

    public required string Model { get; set; }

    public long InputTokens { get; set; }

    public long OutputTokens { get; set; }

    public long CacheReadTokens { get; set; }

    public long CacheWriteTokens { get; set; }

    /// <summary>USD. Null when the model has no price in the configuration.</summary>
    public decimal? CostUsd { get; set; }

    public int DurationMs { get; set; }

    public bool Succeeded { get; set; }

    public string? Error { get; set; }
}

/// <summary>
/// One chunk of one document version, for one chunking setting (Phase 2, PostgreSQL only).
/// Rows are never updated in place: a new version adds new rows and retires the old ones
/// (<see cref="IsCurrent"/> false), which stay for audit and are never retrieved.
/// </summary>
public class Chunk
{
    public long Id { get; set; }

    public Guid DocumentId { get; set; }

    public int DocumentVersion { get; set; }

    public required string SiteKey { get; set; }

    public required string Url { get; set; }

    /// <summary>The chunking setting: "small" or "large".</summary>
    public required string Setting { get; set; }

    /// <summary>Position in the document, from 0.</summary>
    public int Ordinal { get; set; }

    /// <summary>Headings above the chunk, outermost first.</summary>
    public required string[] HeadingPath { get; set; }

    public required string Text { get; set; }

    public int Tokens { get; set; }

    /// <summary>SHA-256 of the embedded text: the key of <see cref="EmbeddingCacheEntry"/>.</summary>
    public required string ContentHash { get; set; }

    public required string EmbeddingModel { get; set; }

    public required Pgvector.Vector Embedding { get; set; }

    /// <summary>True for the chunks of the version being retrieved; false once superseded or the page is removed.</summary>
    public bool IsCurrent { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? RetiredAt { get; set; }
}

/// <summary>
/// Embedding cache: one vector per (model, content hash). Text that was embedded once is never
/// embedded again, whichever page, version or setting it comes from.
/// </summary>
public class EmbeddingCacheEntry
{
    public required string Model { get; set; }

    public required string ContentHash { get; set; }

    public required Pgvector.Vector Embedding { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Which version of a document is indexed, per chunking setting. Written in the same transaction as the chunks.</summary>
public class DocumentIndex
{
    public Guid DocumentId { get; set; }

    public required string Setting { get; set; }

    public int Version { get; set; }

    public int ChunkCount { get; set; }

    public required string EmbeddingModel { get; set; }

    public DateTimeOffset IndexedAt { get; set; }
}

/// <summary>
/// One extraction of one course record of one document version (Phase 2, M9): by the rules
/// (<see cref="Model"/> "rules") or by a model. Rows are never updated: a new version or a changed
/// prompt adds rows and retires the old ones. Invalid output is kept here with the reasons, for audit.
/// </summary>
public class GraphExtraction
{
    public const string RulesModel = "rules";

    public long Id { get; set; }

    public Guid DocumentId { get; set; }

    public int DocumentVersion { get; set; }

    public required string SiteKey { get; set; }

    public required string Url { get; set; }

    /// <summary>The record's Course key, for example "csu:CS 445".</summary>
    public required string CourseKey { get; set; }

    /// <summary>The small chunk where the record starts.</summary>
    public long? ChunkId { get; set; }

    /// <summary>SHA-256 of what the model read (prompt version and record text): the cache key.</summary>
    public required string InputHash { get; set; }

    /// <summary>"rules", or the model that extracted, for example claude-haiku-5-5.</summary>
    public required string Model { get; set; }

    public required string PromptVersion { get; set; }

    /// <summary>Accepted (every item passed), Partial (some rejected), Invalid (not a JSON object), Refused, Rules.</summary>
    public required string Status { get; set; }

    public int Accepted { get; set; }

    public int Rejected { get; set; }

    /// <summary>JSON: the rejected items and why.</summary>
    public string? RejectionsJson { get; set; }

    /// <summary>The model's raw answer (null for rules).</summary>
    public string? Output { get; set; }

    /// <summary>True when the answer came from an earlier extraction of the same input (no model call).</summary>
    public bool FromCache { get; set; }

    public bool IsCurrent { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? RetiredAt { get; set; }
}

/// <summary>
/// One accepted node or edge with its provenance: the extraction, chunk, document version, URL
/// and the supporting text. Entity resolution and the graph tables (M10, M11) are built from these.
/// </summary>
public class ExtractedFact
{
    public long Id { get; set; }

    public long ExtractionId { get; set; }

    public Guid DocumentId { get; set; }

    public int DocumentVersion { get; set; }

    public required string Url { get; set; }

    /// <summary>The small chunk that contains <see cref="Span"/> (or the record's first chunk).</summary>
    public long? ChunkId { get; set; }

    /// <summary>Node or Edge.</summary>
    public required string Kind { get; set; }

    public required string Type { get; set; }

    public required string FromKey { get; set; }

    public string? ToKey { get; set; }

    public required string PropertiesJson { get; set; }

    public string? Span { get; set; }

    /// <summary>"rules" or "model".</summary>
    public required string Source { get; set; }

    public required string Model { get; set; }

    public bool IsCurrent { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// A node of the knowledge graph (M11), rebuilt from the current facts by <c>GraphBuilder</c>.
/// <see cref="Key"/> is the identity key of graph/ontology.md ("csu:CS 445", "uoft:CSC", "linear algebra").
/// </summary>
public class GraphNode
{
    public required string Key { get; set; }

    public required string Type { get; set; }

    /// <summary>"csu", "uoft" or "mit"; null for topics.</summary>
    public string? Institution { get; set; }

    public required string Name { get; set; }

    public required string PropertiesJson { get; set; }

    /// <summary>False for a stub: a course named by other pages whose own page was not crawled.</summary>
    public bool Crawled { get; set; }

    /// <summary>Pages that state the node or point at it.</summary>
    public int Pages { get; set; }
}

/// <summary>A name a node can be asked by; <see cref="Normalized"/> is lower case with single spaces.</summary>
public class GraphAlias
{
    public long Id { get; set; }

    public required string NodeKey { get; set; }

    public required string Alias { get; set; }

    public required string Normalized { get; set; }
}

/// <summary>An edge of the knowledge graph. Every edge has at least one piece of evidence: no page, no edge.</summary>
public class GraphEdge
{
    public long Id { get; set; }

    public required string Type { get; set; }

    public required string FromKey { get; set; }

    public required string ToKey { get; set; }

    public required string PropertiesJson { get; set; }
}

/// <summary>Why an edge exists: the fact, its page version, chunk and supporting text.</summary>
public class GraphEvidence
{
    public long Id { get; set; }

    public long EdgeId { get; set; }

    public long FactId { get; set; }

    public required string Url { get; set; }

    public long? ChunkId { get; set; }

    public string? Span { get; set; }

    /// <summary>"rules" or the extraction model.</summary>
    public required string Source { get; set; }
}

/// <summary>A node made from more than one page, with the rule that joined them (the merge check reads these).</summary>
public class GraphMergeRecord
{
    public long Id { get; set; }

    public required string NodeKey { get; set; }

    public required string Rule { get; set; }

    public required string FormsJson { get; set; }

    public required string PagesJson { get; set; }

    public required string SpansJson { get; set; }
}

/// <summary>One rebuild of the graph tables, with the facts it was built from.</summary>
public class GraphBuild
{
    public long Id { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    /// <summary>The largest current fact id and the number of current facts: a build is needed when either changes.</summary>
    public required string Watermark { get; set; }

    /// <summary>Whose facts the graph uses besides the rules: the configured extraction model.</summary>
    public required string Model { get; set; }

    public int Facts { get; set; }

    public int Nodes { get; set; }

    public int Edges { get; set; }

    public int Merges { get; set; }

    public int Problems { get; set; }

    public string? Error { get; set; }
}

public class AppUser
{
    public int Id { get; set; }

    public required string UserName { get; set; }

    public required string PasswordHash { get; set; }

    public required string Role { get; set; }
}
