using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pgvector;
using Pgvector.EntityFrameworkCore;
using Scraper.Core.Ai;
using Scraper.Core.Content;
using Scraper.Core.Indexing;
using Scraper.Core.Sites;
using Scraper.Core.Urls;
using Scraper.Data;
using Scraper.Infrastructure.Ai;
using Scraper.Infrastructure.Indexing;
using Scraper.Infrastructure.Sites;
using Scraper.IntegrationTests.Fixtures;

namespace Scraper.IntegrationTests.Indexing;

/// <summary>
/// The indexer on real PostgreSQL + pgvector, with a fake embedding model that counts what it embeds:
/// provenance, the content-hash cache, re-indexing a new version, a failed re-index and removal.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class DocumentIndexerTests(PostgresFixture fixture)
{
    private const string Site = "catalog";

    [Fact]
    public async Task New_version_is_chunked_embedded_and_stored_with_its_provenance()
    {
        var tag = Tag();
        var url = $"https://catalog.example/cs/{tag}";
        var (id, version) = await SaveAsync(url,
            $"<h1>Computer Science {tag}</h1><h2>Courses</h2>" +
            $"<p>CS 165 Data Structures {tag} Credits: 4</p><p>Course Description: Lists, trees and graphs.</p><p>Prerequisite: CS 164.</p>" +
            $"<p>CS 220 Discrete Structures {tag} Credits: 3</p><p>Course Description: Logic and proofs.</p>");
        var embedding = new CountingEmbedding();

        var result = await IndexAsync(id, embedding);

        Assert.Equal("Indexed", result.Outcome);
        await using var db = fixture.CreateContext();
        var small = await db.Chunks.Where(c => c.DocumentId == id && c.Setting == "small").OrderBy(c => c.Ordinal).ToListAsync();
        var large = await db.Chunks.Where(c => c.DocumentId == id && c.Setting == "large").ToListAsync();

        // One course per small chunk (the site's chunkStartPattern), both courses in one large chunk.
        Assert.Equal(2, small.Count);
        Assert.StartsWith("CS 165", small[0].Text, StringComparison.Ordinal);
        Assert.Contains("Prerequisite: CS 164.", small[0].Text, StringComparison.Ordinal);
        Assert.StartsWith("CS 220", small[1].Text, StringComparison.Ordinal);
        Assert.Single(large);

        var chunk = small[0];
        Assert.Equal((version, Site, url, true, "test-embedding"), (chunk.DocumentVersion, chunk.SiteKey, chunk.Url, chunk.IsCurrent, chunk.EmbeddingModel));
        Assert.Equal(["Computer Science " + tag, "Courses"], chunk.HeadingPath);
        Assert.Equal(64, chunk.ContentHash.Length);
        Assert.Equal(768, chunk.Embedding.ToArray().Length);
        Assert.Equal(embedding.Inner.Embed($"Computer Science {tag} > Courses\n{chunk.Text}"), chunk.Embedding.ToArray());

        var indexes = await db.DocumentIndexes.Where(i => i.DocumentId == id).OrderBy(i => i.Setting).ToListAsync();
        Assert.Equal([("large", version, 1), ("small", version, 2)], indexes.Select(i => (i.Setting, i.Version, i.ChunkCount)));
        Assert.Equal(3, await db.EmbeddingCache.CountAsync(e => e.Model == "test-embedding" && db.Chunks.Any(c => c.DocumentId == id && c.ContentHash == e.ContentHash)));
    }

    [Fact]
    public async Task Unchanged_text_is_never_embedded_twice_and_a_new_version_replaces_the_old_chunks()
    {
        var tag = Tag();
        var url = $"https://catalog.example/guide/{tag}";
        var (id, v1) = await SaveAsync(url, Page(tag, "The first section is about sorting."));
        var embedding = new CountingEmbedding();

        await IndexAsync(id, embedding);
        var firstRun = embedding.Texts;
        var again = await IndexAsync(id, embedding); // the same job delivered twice

        Assert.Equal("Skipped", again.Outcome);
        Assert.Equal(firstRun, embedding.Texts);

        // Version 2 changes one section out of three.
        var (_, v2) = await SaveAsync(url, Page(tag, "The first section is about hashing now."));
        var result = await IndexAsync(id, embedding);

        Assert.Equal(v1 + 1, v2);
        Assert.True(result.CacheHits >= 2, $"cache hits {result.CacheHits}"); // the two small chunks that did not change
        Assert.Equal(result.Embedded, embedding.Texts - firstRun);
        Assert.True(result.Embedded < firstRun, $"embedded {result.Embedded} of {firstRun}");

        await using var db = fixture.CreateContext();
        var chunks = await db.Chunks.Where(c => c.DocumentId == id).ToListAsync();
        Assert.All(chunks.Where(c => c.IsCurrent), c => Assert.Equal(v2, c.DocumentVersion));
        Assert.All(chunks.Where(c => c.DocumentVersion == v1), c => Assert.False(c.IsCurrent));
        Assert.All(chunks.Where(c => c.DocumentVersion == v1), c => Assert.NotNull(c.RetiredAt)); // kept for audit

        // Nearest-neighbour search (cosine, pgvector) over current chunks finds the new text, never the old one.
        var query = new Vector(embedding.Inner.Embed("section about hashing"));
        var hits = await db.Chunks.Where(c => c.DocumentId == id && c.IsCurrent)
            .OrderBy(c => c.Embedding.CosineDistance(query)).Take(3).ToListAsync();
        Assert.Contains("hashing", hits[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain(hits, c => c.Text.Contains("sorting", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Failed_re_index_leaves_the_previous_version_searchable()
    {
        var tag = Tag();
        var url = $"https://catalog.example/failing/{tag}";
        var (id, v1) = await SaveAsync(url, Page(tag, "Original text."));
        await IndexAsync(id, new CountingEmbedding());
        await SaveAsync(url, Page(tag, "Changed text."));

        await Assert.ThrowsAsync<HttpRequestException>(() => IndexAsync(id, new CountingEmbedding(fail: true)));

        await using var db = fixture.CreateContext();
        var current = await db.Chunks.Where(c => c.DocumentId == id && c.IsCurrent).ToListAsync();
        Assert.NotEmpty(current);
        Assert.All(current, c => Assert.Equal(v1, c.DocumentVersion)); // still the complete old version, nothing half done
        Assert.All(await db.DocumentIndexes.Where(i => i.DocumentId == id).ToListAsync(), i => Assert.Equal(v1, i.Version));

        // The retry (the embedding server is back) finishes the job.
        var retry = await IndexAsync(id, new CountingEmbedding());
        Assert.Equal("Indexed", retry.Outcome);
    }

    [Fact]
    public async Task Removed_page_stops_being_retrieved()
    {
        var tag = Tag();
        var url = $"https://catalog.example/gone/{tag}";
        var (id, _) = await SaveAsync(url, Page(tag, "Soon removed."));
        await IndexAsync(id, new CountingEmbedding());

        await using (var store = fixture.CreateContext())
        {
            var crawl = await new CrawlStore(store).StartCrawlAsync(Site, "Full", 10, 1, "test", default);
            var removed = await new CrawlStore(store).MarkRemovedAsync(crawl.Id, Site, url, UrlNormalizer.Hash(url), 404, default);
            Assert.Equal(id, removed?.Id);
        }

        var result = await IndexAsync(id, new CountingEmbedding());

        Assert.Equal("Retired", result.Outcome);
        await using var db = fixture.CreateContext();
        Assert.False(await db.Chunks.AnyAsync(c => c.DocumentId == id && c.IsCurrent));
        Assert.True(await db.Chunks.AnyAsync(c => c.DocumentId == id)); // history kept
        Assert.False(await db.DocumentIndexes.AnyAsync(i => i.DocumentId == id));
    }

    /// <summary>Three sections, each long enough to be its own small chunk; only the first one varies.</summary>
    private static string Page(string tag, string first)
    {
        var filler = string.Join(" ", Enumerable.Range(1, 120).Select(i => $"word{i}"));
        return $"<h1>Guide {tag}</h1>" +
            $"<h2>One</h2><p>{first} {filler}</p>" +
            $"<h2>Two</h2><p>The second section is about trees. {filler}</p>" +
            $"<h2>Three</h2><p>The third section is about graphs. {filler}</p>";
    }

    private static string Tag() => Guid.NewGuid().ToString("N")[..10];

    private async Task<(Guid Id, int Version)> SaveAsync(string url, string html)
    {
        await using var db = fixture.CreateContext();
        var store = new CrawlStore(db);
        var crawl = await store.StartCrawlAsync(Site, "Full", 10, 1, "test", default);
        var result = await store.SaveFetchAsync(new FetchOutcome(
            crawl.Id, Site, url, UrlNormalizer.Hash(url), 200, NotModified: false, FetchMode: "Http", FetchedAt: DateTimeOffset.UtcNow,
            DurationMs: 5, Headers: new Dictionary<string, string>(), RawHtml: html, ETag: null, LastModified: null,
            Cleaned: HtmlCleaner.Clean(html, url)), default);
        return (result.DocumentId ?? throw new InvalidOperationException("no document"), result.Version);
    }

    private async Task<IndexResult> IndexAsync(Guid documentId, IEmbeddingModel embedding)
    {
        await using var db = fixture.CreateContext();
        var sites = new SiteCatalog([new SiteDefinition
        {
            Key = Site,
            Name = "Catalog",
            StartUrls = ["https://catalog.example/"],
            ChunkStartPattern = @"^[A-Z]{2,4} \d{3}[A-Z]{0,2} .*Credits?: ",
        }]);
        var indexer = new DocumentIndexer(db, new TestModels(embedding), sites, Options.Create(new IndexingOptions { Enabled = true }), NullLogger<DocumentIndexer>.Instance);
        return await indexer.IndexAsync(new IndexJob(documentId, 0, Guid.Empty, Site, "unused"), default);
    }

    private sealed class CountingEmbedding(bool fail = false) : IEmbeddingModel
    {
        public FakeEmbeddingModel Inner { get; } = new("test-embedding", 768);

        public int Texts { get; private set; }

        public string Provider => "Fake";

        public string Model => Inner.Model;

        public int Dimensions => Inner.Dimensions;

        public Task<EmbeddingResponse> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPurpose purpose, CancellationToken ct = default)
        {
            if (fail)
            {
                throw new HttpRequestException("The embedding server is down");
            }

            Texts += texts.Count;
            return Inner.EmbedAsync(texts, purpose, ct);
        }
    }

    private sealed class TestModels(IEmbeddingModel embedding) : IModels
    {
        public IEmbeddingModel Embedding => embedding;

        public IChatModel Chat(ModelRole role) => throw new NotSupportedException();
    }
}
