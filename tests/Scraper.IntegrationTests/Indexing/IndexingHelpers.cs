using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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

/// <summary>Store a page version and index it, as a crawl and an index job would.</summary>
internal static class IndexingHelpers
{
    public const string CsuPattern = @"^[A-Z]{1,4} \d{3}[A-Z0-9]{0,2} .*Credits?: ";

    public static async Task<(Guid Id, int Version)> SaveAsync(DatabaseFixture fixture, string site, string url, string html)
    {
        await using var db = fixture.CreateContext();
        var store = new CrawlStore(db);
        var crawl = await store.StartCrawlAsync(site, "Full", 10, 1, "test", default);
        var result = await store.SaveFetchAsync(new FetchOutcome(
            crawl.Id, site, url, UrlNormalizer.Hash(url), 200, NotModified: false, FetchMode: "Http", FetchedAt: DateTimeOffset.UtcNow,
            DurationMs: 5, Headers: new Dictionary<string, string>(), RawHtml: html, ETag: null, LastModified: null,
            Cleaned: HtmlCleaner.Clean(html, url)), default);
        return (result.DocumentId ?? throw new InvalidOperationException("no document"), result.Version);
    }

    public static async Task<IndexResult> IndexAsync(DatabaseFixture fixture, string site, Guid documentId, IEmbeddingModel embedding, bool force = false)
    {
        await using var db = fixture.CreateContext();
        var sites = new SiteCatalog([new SiteDefinition
        {
            Key = site,
            Name = site,
            StartUrls = [$"https://{site}.example/"],
            ChunkStartPattern = CsuPattern,
        }]);
        var indexer = new DocumentIndexer(db, new TestModels(embedding), sites, Options.Create(new IndexingOptions { Enabled = true }), NullLogger<DocumentIndexer>.Instance);
        return await indexer.IndexAsync(new IndexJob(documentId, 0, Guid.Empty, site, "unused", Force: force), default);
    }
}

/// <summary>Fake embeddings (word hashing) that count what they embed, or fail like a server that is down.</summary>
internal sealed class CountingEmbedding(bool fail = false, TimeSpan delay = default) : IEmbeddingModel
{
    public FakeEmbeddingModel Inner { get; } = new("test-embedding", 768);

    public int Texts { get; private set; }

    public string Provider => "Fake";

    public string Model => Inner.Model;

    public int Dimensions => Inner.Dimensions;

    public async Task<EmbeddingResponse> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPurpose purpose, CancellationToken ct = default)
    {
        await Task.Delay(delay, ct);
        if (fail)
        {
            throw new HttpRequestException("The embedding server is down");
        }

        Texts += texts.Count;
        return await Inner.EmbedAsync(texts, purpose, ct);
    }
}

internal sealed class TestModels(IEmbeddingModel embedding, IChatModel? chat = null, IRerankModel? reranker = null) : IModels
{
    public IEmbeddingModel Embedding => embedding;

    public IRerankModel? Reranker => reranker;

    public IChatModel Chat(ModelRole role) => chat ?? throw new NotSupportedException();

    public IChatModel Chat(ModelRole role, string model) => Chat(role);
}
