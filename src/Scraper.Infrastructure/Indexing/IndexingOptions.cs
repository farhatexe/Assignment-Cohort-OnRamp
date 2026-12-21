namespace Scraper.Infrastructure.Indexing;

/// <summary>
/// Phase 2 indexing settings (environment: Indexing__*).
/// Off by default: it is switched on once the indexer that consumes the jobs is running.
/// Versions stored while it is off are picked up later by a full re-index.
/// Always off on SQL Server: Phase 2 needs PostgreSQL (pgvector).
/// </summary>
public sealed class IndexingOptions
{
    public const string Section = "Indexing";

    /// <summary>Publish an index job each time a crawl stores a new document version, and run the indexer on the workers.</summary>
    public bool Enabled { get; set; }

    /// <summary>Chunking settings indexed for every document (both, for the comparison in the evaluation).</summary>
    public List<string> Settings { get; set; } = ["small", "large"];

    /// <summary>
    /// Index jobs one worker runs at the same time. Embedding is CPU-bound and the embedding
    /// server is shared: more jobs at once only mix more texts of different lengths in its batches.
    /// </summary>
    public int Concurrency { get; set; } = 1;

    /// <summary>Attempts before a failing index job goes to the dead-letter queue.</summary>
    public int MaxAttempts { get; set; } = 5;

    public int BaseDelaySeconds { get; set; } = 10;

    public int MaxDelaySeconds { get; set; } = 600;
}
