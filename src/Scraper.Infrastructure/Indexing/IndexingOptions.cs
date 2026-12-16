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

    /// <summary>Publish an index job each time a crawl stores a new document version.</summary>
    public bool Enabled { get; set; }
}
