using Microsoft.EntityFrameworkCore;
using Scraper.Data.Entities;

namespace Scraper.Data;

/// <summary>
/// One model for both databases. The few provider differences (JSON column type, text
/// column sizes) are decided here; full-text index DDL lives in each provider's migrations.
/// </summary>
public class ScraperDbContext(DbContextOptions<ScraperDbContext> options) : DbContext(options)
{
    public DbSet<Crawl> Crawls => Set<Crawl>();

    public DbSet<CrawlTask> CrawlTasks => Set<CrawlTask>();

    public DbSet<Page> Pages => Set<Page>();

    public DbSet<PageFetch> PageFetches => Set<PageFetch>();

    public DbSet<Document> Documents => Set<Document>();

    public DbSet<DocumentVersion> DocumentVersions => Set<DocumentVersion>();

    public DbSet<Link> Links => Set<Link>();

    public DbSet<DeadLetter> DeadLetters => Set<DeadLetter>();

    public DbSet<AppUser> Users => Set<AppUser>();

    /// <summary>Phase 2 (PostgreSQL only, decision D4).</summary>
    public DbSet<ModelCall> ModelCalls => Set<ModelCall>();

    public DbSet<Chunk> Chunks => Set<Chunk>();

    public DbSet<EmbeddingCacheEntry> EmbeddingCache => Set<EmbeddingCacheEntry>();

    public DbSet<DocumentIndex> DocumentIndexes => Set<DocumentIndex>();

    public DbSet<GraphExtraction> GraphExtractions => Set<GraphExtraction>();

    public DbSet<ExtractedFact> ExtractedFacts => Set<ExtractedFact>();

    public DbSet<GraphNode> GraphNodes => Set<GraphNode>();

    public DbSet<GraphAlias> GraphAliases => Set<GraphAlias>();

    public DbSet<GraphEdge> GraphEdges => Set<GraphEdge>();

    public DbSet<GraphEvidence> GraphEvidence => Set<GraphEvidence>();

    public DbSet<GraphMergeRecord> GraphMerges => Set<GraphMergeRecord>();

    public DbSet<GraphBuild> GraphBuilds => Set<GraphBuild>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // PostgreSQL stores JSON as jsonb (queryable, and Phase 2 can index it). SQL Server uses nvarchar(max).
        var json = Database.IsNpgsql() ? "jsonb" : null;
        const int UrlLength = 2048;
        const int HashLength = 64;

        modelBuilder.Entity<Crawl>(e =>
        {
            e.Property(x => x.SiteKey).HasMaxLength(100);
            e.Property(x => x.Mode).HasMaxLength(20);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.RequestedBy).HasMaxLength(100);
            e.HasIndex(x => x.StartedAt);
        });

        modelBuilder.Entity<CrawlTask>(e =>
        {
            e.Property(x => x.UrlHash).HasMaxLength(HashLength);
            e.Property(x => x.Url).HasMaxLength(UrlLength);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.LastError).HasMaxLength(2000);
            e.HasIndex(x => new { x.CrawlId, x.UrlHash }).IsUnique();
            e.HasIndex(x => new { x.CrawlId, x.Status });
            e.HasOne<Crawl>().WithMany().HasForeignKey(x => x.CrawlId);
        });

        modelBuilder.Entity<Page>(e =>
        {
            e.Property(x => x.SiteKey).HasMaxLength(100);
            e.Property(x => x.Url).HasMaxLength(UrlLength);
            e.Property(x => x.UrlHash).HasMaxLength(HashLength);
            e.Property(x => x.ETag).HasMaxLength(500);
            e.Property(x => x.LastModified).HasMaxLength(100);
            e.Property(x => x.ContentHash).HasMaxLength(HashLength);
            e.HasIndex(x => x.UrlHash).IsUnique();
            e.HasIndex(x => x.SiteKey);
        });

        modelBuilder.Entity<PageFetch>(e =>
        {
            e.Property(x => x.Url).HasMaxLength(UrlLength);
            e.Property(x => x.FetchMode).HasMaxLength(20);
            e.Property(x => x.ContentHash).HasMaxLength(HashLength);
            e.Property(x => x.Error).HasMaxLength(2000);
            e.Property(x => x.HeadersJson).HasColumnType(json);
            e.HasIndex(x => new { x.PageId, x.CrawlId }).IsUnique();
            e.HasOne<Page>().WithMany().HasForeignKey(x => x.PageId);
        });

        modelBuilder.Entity<Document>(e =>
        {
            e.Property(x => x.SiteKey).HasMaxLength(100);
            e.Property(x => x.Url).HasMaxLength(UrlLength);
            e.Property(x => x.Title).HasMaxLength(1000);
            e.Property(x => x.ContentHash).HasMaxLength(HashLength);
            e.Property(x => x.BlocksJson).HasColumnType(json);
            e.Property(x => x.FieldsJson).HasColumnType(json);
            e.HasIndex(x => x.PageId).IsUnique();
            e.HasIndex(x => new { x.SiteKey, x.CrawledAt });
            e.HasOne<Page>().WithOne().HasForeignKey<Document>(x => x.PageId);
        });

        modelBuilder.Entity<DocumentVersion>(e =>
        {
            e.Property(x => x.Title).HasMaxLength(1000);
            e.Property(x => x.ContentHash).HasMaxLength(HashLength);
            e.Property(x => x.BlocksJson).HasColumnType(json);
            e.Property(x => x.FieldsJson).HasColumnType(json);
            e.HasIndex(x => new { x.DocumentId, x.Version }).IsUnique();
            e.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId);
        });

        modelBuilder.Entity<Link>(e =>
        {
            e.Property(x => x.TargetUrl).HasMaxLength(UrlLength);
            e.Property(x => x.TargetUrlHash).HasMaxLength(HashLength);
            e.Property(x => x.Text).HasMaxLength(500);
            e.HasIndex(x => new { x.DocumentVersionId, x.Ordinal }).IsUnique();
            e.HasIndex(x => x.SourcePageId);
            e.HasIndex(x => x.TargetUrlHash);
            e.HasOne<DocumentVersion>().WithMany().HasForeignKey(x => x.DocumentVersionId);
        });

        modelBuilder.Entity<DeadLetter>(e =>
        {
            e.Property(x => x.SiteKey).HasMaxLength(100);
            e.Property(x => x.Url).HasMaxLength(UrlLength);
            e.Property(x => x.UrlHash).HasMaxLength(HashLength);
            e.Property(x => x.LastError).HasMaxLength(2000);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(x => new { x.Kind, x.CrawlId, x.UrlHash }).IsUnique();
            e.HasIndex(x => x.Status);
        });

        modelBuilder.Entity<AppUser>(e =>
        {
            e.Property(x => x.UserName).HasMaxLength(100);
            e.Property(x => x.Role).HasMaxLength(20);
            e.HasIndex(x => x.UserName).IsUnique();
        });

        // Phase 2 tables exist only on PostgreSQL (decision D4): the SQL Server model leaves them out,
        // so its migrations do not change.
        if (Database.IsNpgsql())
        {
            ConfigurePhase2(modelBuilder);
        }
        else
        {
            modelBuilder.Ignore<ModelCall>();
            modelBuilder.Ignore<Chunk>();
            modelBuilder.Ignore<EmbeddingCacheEntry>();
            modelBuilder.Ignore<DocumentIndex>();
            modelBuilder.Ignore<GraphExtraction>();
            modelBuilder.Ignore<ExtractedFact>();
            modelBuilder.Ignore<GraphNode>();
            modelBuilder.Ignore<GraphAlias>();
            modelBuilder.Ignore<GraphEdge>();
            modelBuilder.Ignore<GraphEvidence>();
            modelBuilder.Ignore<GraphMergeRecord>();
            modelBuilder.Ignore<GraphBuild>();
        }
    }

    private static void ConfigurePhase2(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ModelCall>(e =>
        {
            e.Property(x => x.Role).HasMaxLength(20);
            e.Property(x => x.Operation).HasMaxLength(50);
            e.Property(x => x.Provider).HasMaxLength(20);
            e.Property(x => x.Model).HasMaxLength(100);
            e.Property(x => x.CostUsd).HasPrecision(18, 8);
            e.Property(x => x.Error).HasMaxLength(2000);
            e.HasIndex(x => x.At);
        });

        // Vectors: the size must match Ai__Embedding__Dimensions (768 for nomic-embed-text).
        modelBuilder.HasPostgresExtension("vector");

        modelBuilder.Entity<Chunk>(e =>
        {
            e.Property(x => x.SiteKey).HasMaxLength(100);
            e.Property(x => x.Url).HasMaxLength(2048);
            e.Property(x => x.Setting).HasMaxLength(20);
            e.Property(x => x.ContentHash).HasMaxLength(64);
            e.Property(x => x.EmbeddingModel).HasMaxLength(100);
            e.Property(x => x.Embedding).HasColumnType($"vector({EmbeddingDimensions})");
            e.HasIndex(x => new { x.DocumentId, x.Setting, x.IsCurrent });
            e.HasIndex(x => new { x.Setting, x.SiteKey }).HasFilter("\"IsCurrent\"");

            // Approximate nearest neighbours (cosine), over current chunks only.
            e.HasIndex(x => x.Embedding)
                .HasMethod("hnsw")
                .HasOperators("vector_cosine_ops")
                .HasFilter("\"IsCurrent\"")
                .HasDatabaseName("IX_Chunks_Embedding_Current");
        });

        modelBuilder.Entity<EmbeddingCacheEntry>(e =>
        {
            e.HasKey(x => new { x.Model, x.ContentHash });
            e.Property(x => x.Model).HasMaxLength(100);
            e.Property(x => x.ContentHash).HasMaxLength(64);
            e.Property(x => x.Embedding).HasColumnType($"vector({EmbeddingDimensions})");
        });

        modelBuilder.Entity<DocumentIndex>(e =>
        {
            e.HasKey(x => new { x.DocumentId, x.Setting });
            e.Property(x => x.Setting).HasMaxLength(20);
            e.Property(x => x.EmbeddingModel).HasMaxLength(100);
        });

        modelBuilder.Entity<GraphExtraction>(e =>
        {
            e.Property(x => x.SiteKey).HasMaxLength(100);
            e.Property(x => x.Url).HasMaxLength(2048);
            e.Property(x => x.CourseKey).HasMaxLength(200);
            e.Property(x => x.InputHash).HasMaxLength(64);
            e.Property(x => x.Model).HasMaxLength(100);
            e.Property(x => x.PromptVersion).HasMaxLength(20);
            e.Property(x => x.Status).HasMaxLength(20);
            e.Property(x => x.RejectionsJson).HasColumnType("jsonb");
            e.HasIndex(x => new { x.InputHash, x.Model, x.PromptVersion });
            e.HasIndex(x => new { x.DocumentId, x.Model, x.IsCurrent });
            e.HasIndex(x => new { x.CourseKey, x.Model }).HasFilter("\"IsCurrent\"");
        });

        modelBuilder.Entity<ExtractedFact>(e =>
        {
            e.Property(x => x.Url).HasMaxLength(2048);
            e.Property(x => x.Kind).HasMaxLength(10);
            e.Property(x => x.Type).HasMaxLength(40);
            e.Property(x => x.FromKey).HasMaxLength(200);
            e.Property(x => x.ToKey).HasMaxLength(200);
            e.Property(x => x.PropertiesJson).HasColumnType("jsonb");
            e.Property(x => x.Source).HasMaxLength(10);
            e.Property(x => x.Model).HasMaxLength(100);
            e.HasOne<GraphExtraction>().WithMany().HasForeignKey(x => x.ExtractionId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.Type, x.FromKey }).HasFilter("\"IsCurrent\"");
            e.HasIndex(x => x.ToKey).HasFilter("\"IsCurrent\"");
            e.HasIndex(x => new { x.DocumentId, x.IsCurrent });
        });

        // The graph (M11): plain tables, traversed with WITH RECURSIVE (no graph database).
        modelBuilder.Entity<GraphNode>(e =>
        {
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(200);
            e.Property(x => x.Type).HasMaxLength(40);
            e.Property(x => x.Institution).HasMaxLength(10);
            e.Property(x => x.Name).HasMaxLength(500);
            e.Property(x => x.PropertiesJson).HasColumnType("jsonb");
            e.HasIndex(x => new { x.Type, x.Institution });
        });

        modelBuilder.Entity<GraphAlias>(e =>
        {
            e.Property(x => x.NodeKey).HasMaxLength(200);
            e.Property(x => x.Alias).HasMaxLength(500);
            e.Property(x => x.Normalized).HasMaxLength(500);
            e.HasOne<GraphNode>().WithMany().HasForeignKey(x => x.NodeKey).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.Normalized);
            e.HasIndex(x => new { x.NodeKey, x.Normalized }).IsUnique();
        });

        modelBuilder.Entity<GraphEdge>(e =>
        {
            e.Property(x => x.Type).HasMaxLength(40);
            e.Property(x => x.FromKey).HasMaxLength(200);
            e.Property(x => x.ToKey).HasMaxLength(200);
            e.Property(x => x.PropertiesJson).HasColumnType("jsonb");
            e.HasOne<GraphNode>().WithMany().HasForeignKey(x => x.FromKey).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<GraphNode>().WithMany().HasForeignKey(x => x.ToKey).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.FromKey, x.Type });
            e.HasIndex(x => new { x.ToKey, x.Type });
        });

        modelBuilder.Entity<GraphEvidence>(e =>
        {
            e.Property(x => x.Url).HasMaxLength(2048);
            e.Property(x => x.Source).HasMaxLength(100);
            e.HasOne<GraphEdge>().WithMany().HasForeignKey(x => x.EdgeId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.EdgeId);
        });

        modelBuilder.Entity<GraphMergeRecord>(e =>
        {
            e.Property(x => x.NodeKey).HasMaxLength(200);
            e.Property(x => x.Rule).HasMaxLength(100);
            e.Property(x => x.FormsJson).HasColumnType("jsonb");
            e.Property(x => x.PagesJson).HasColumnType("jsonb");
            e.Property(x => x.SpansJson).HasColumnType("jsonb");
            e.HasIndex(x => x.Rule);
        });

        modelBuilder.Entity<GraphBuild>(e =>
        {
            e.Property(x => x.Watermark).HasMaxLength(100);
            e.Property(x => x.Model).HasMaxLength(100);
            e.Property(x => x.Error).HasMaxLength(2000);
        });
    }

    /// <summary>Size of the vector columns. Changing the embedding model's size needs a new migration.</summary>
    public const int EmbeddingDimensions = 768;
}
