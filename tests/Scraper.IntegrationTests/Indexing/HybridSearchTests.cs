using Microsoft.Extensions.Logging.Abstractions;
using Scraper.Core.Ai;
using Scraper.Infrastructure.Retrieval;
using Scraper.IntegrationTests.Fixtures;

namespace Scraper.IntegrationTests.Indexing;

/// <summary>Hybrid search on real PostgreSQL + pgvector over indexed pages (fake word-hash embeddings).</summary>
[Collection(PostgresCollection.Name)]
public sealed class HybridSearchTests(PostgresFixture fixture)
{
    private readonly CountingEmbedding _embedding = new();

    [Fact]
    public async Task Keyword_and_vector_results_are_fused_with_scores_and_filtered_by_site()
    {
        var tag = Tag();
        var (siteA, siteB) = ($"a{tag}", $"b{tag}");
        await IndexPageAsync(siteA, $"<h1>Catalog {tag}</h1><p>CS 320 Algorithms Credits: 3</p><p>Course Description: Graph algorithms, shortest paths and dynamic programming {tag}.</p>" +
            "<p>CS 330 Poetry Credits: 3</p><p>Course Description: Reading medieval French poems aloud.</p>");
        await IndexPageAsync(siteB, $"<h1>Other catalog {tag}</h1><p>MATH 340 Graph Theory Credits: 3</p><p>Course Description: Graph algorithms and colourings {tag}.</p>");

        var filtered = await SearchAsync($"graph algorithms {tag}", siteA);
        var all = await SearchAsync($"graph algorithms {tag}", null);

        var top = filtered.Items[0];
        Assert.Equal(siteA, top.Site);
        Assert.StartsWith("CS 320 Algorithms", top.Text, StringComparison.Ordinal);
        Assert.Equal((1, 1), (top.KeywordRank, top.VectorRank)); // first in both lists
        Assert.Equal(2.0 / 61, top.Score, precision: 12);       // reciprocal rank fusion, k = 60
        Assert.True(top.KeywordScore > 0 && top.VectorSimilarity > 0);
        Assert.Equal($"Catalog {tag}", top.Title);
        Assert.Equal(["Catalog " + tag], top.HeadingPath);
        Assert.All(filtered.Items, h => Assert.Equal(siteA, h.Site));
        var poetry = Assert.Single(filtered.Items, h => h.Text.StartsWith("CS 330 Poetry", StringComparison.Ordinal));
        Assert.Equal(2, poetry.KeywordRank); // shares only the tag (in the page title): after the chunk with every word
        Assert.Empty(filtered.Warnings);

        Assert.Contains(all.Items, h => h.Site == siteB);
        Assert.Equal(all.Items.OrderByDescending(h => h.Score).Select(h => h.ChunkId), all.Items.Select(h => h.ChunkId));
    }

    [Fact]
    public async Task Page_title_is_searchable_even_when_the_text_does_not_repeat_it()
    {
        var tag = Tag();
        var site = $"t{tag}";
        await IndexPageAsync(site, $"<html><head><title>CSC311H1{tag}: Machine Learning</title></head><body><p>Hours 24L/12T.</p><p>Classification and regression.</p></body></html>");

        var result = await SearchAsync($"CSC311H1{tag}", site);

        var hit = Assert.Single(result.Items, h => h.KeywordRank is not null);
        Assert.DoesNotContain($"CSC311H1{tag}", hit.Text, StringComparison.Ordinal);
        Assert.StartsWith($"CSC311H1{tag}", hit.Title, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_the_current_version_is_returned()
    {
        var tag = Tag();
        var site = $"v{tag}";
        var url = $"https://{site}.example/page";
        var (id, _) = await IndexingHelpers.SaveAsync(fixture, site, url, $"<h1>Fees {tag}</h1><p>The fee is alpha{tag} dollars.</p>");
        await IndexingHelpers.IndexAsync(fixture, site, id, _embedding);
        var (_, v2) = await IndexingHelpers.SaveAsync(fixture, site, url, $"<h1>Fees {tag}</h1><p>The fee is beta{tag} dollars.</p>");
        await IndexingHelpers.IndexAsync(fixture, site, id, _embedding);

        var old = await SearchAsync($"alpha{tag}", site);
        var current = await SearchAsync($"beta{tag}", site);

        Assert.DoesNotContain(old.Items, h => h.Text.Contains($"alpha{tag}", StringComparison.Ordinal));
        Assert.Equal(v2, current.Items[0].Version);
        Assert.All(current.Items, h => Assert.Equal(v2, h.Version));
    }

    [Fact]
    public async Task Same_text_on_two_pages_is_shown_once()
    {
        var tag = Tag();
        var site = $"d{tag}";
        await IndexPageAsync(site, $"<html><head><title>Page one {tag}</title></head><body><p>Shared menu text {tag} for every page.</p></body></html>");
        await IndexPageAsync(site, $"<html><head><title>Page two {tag}</title></head><body><p>Shared menu text {tag} for every page.</p></body></html>");

        var result = await SearchAsync($"shared menu {tag}", site);

        Assert.Equal(2, result.KeywordCandidates);
        Assert.Single(result.Items);
    }

    [Fact]
    public async Task A_question_matches_chunks_with_some_of_its_words_after_chunks_with_all_of_them()
    {
        var tag = Tag();
        var site = $"q{tag}";
        await IndexPageAsync(site, $"<h1>Rooms {tag}</h1><p>Seminar rooms {tag} can be booked online.</p>");
        await IndexPageAsync(site, $"<h1>Parking {tag}</h1><p>Parking permits {tag} are sold online.</p>");

        await using var db = fixture.CreateContext();
        var search = new HybridSearch(db, new TestModels(new CountingEmbedding(fail: true)), NullLogger<HybridSearch>.Instance);
        var result = await search.SearchAsync(new HybridQuery($"how are seminar rooms {tag} booked", site, "small", 10), default);

        Assert.Equal(2, result.KeywordCandidates); // "how" and "are" are stop words; the parking page shares only the tag
        Assert.Contains("Seminar rooms", result.Items[0].Text, StringComparison.Ordinal);
        Assert.Contains("Parking permits", result.Items[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Slow_embedding_server_gives_keyword_results_and_a_warning()
    {
        var tag = Tag();
        var site = $"s{tag}";
        await IndexPageAsync(site, $"<h1>Library {tag}</h1><p>Opening hours of the library {tag}.</p>");

        await using var db = fixture.CreateContext();
        var slow = new CountingEmbedding(delay: TimeSpan.FromSeconds(30));
        var search = new HybridSearch(db, new TestModels(slow), NullLogger<HybridSearch>.Instance) { QueryEmbeddingTimeout = TimeSpan.FromMilliseconds(200) };
        var result = await search.SearchAsync(new HybridQuery($"library {tag}", site, "small", 10), default);

        Assert.NotEmpty(result.Items);
        Assert.Contains("did not answer within", Assert.Single(result.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Embedding_server_down_gives_keyword_results_and_a_warning()
    {
        var tag = Tag();
        var site = $"w{tag}";
        await IndexPageAsync(site, $"<h1>Library {tag}</h1><p>Opening hours of the library {tag}.</p>");

        await using var db = fixture.CreateContext();
        var search = new HybridSearch(db, new TestModels(new CountingEmbedding(fail: true)), NullLogger<HybridSearch>.Instance);
        var result = await search.SearchAsync(new HybridQuery($"library {tag}", site, "small", 10), default);

        Assert.NotEmpty(result.Items);
        Assert.All(result.Items, h => Assert.Null(h.VectorRank));
        Assert.Contains("keyword results only", Assert.Single(result.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_reranker_reorders_the_candidates_and_keeps_the_best_within_the_limit()
    {
        var tag = Tag();
        var site = $"r{tag}";
        await IndexPageAsync(site, $"<h1>Catalog {tag}</h1><p>CS 320 Algorithms Credits: 3</p><p>Course Description: Graph algorithms {tag}.</p>" +
            $"<p>CS 330 Poetry Credits: 3</p><p>Course Description: Reading poems {tag}.</p>");
        var reranker = new ScriptedReranker(text => text.Contains("Poetry", StringComparison.Ordinal) ? 0.9 : 0.1);

        var plain = await SearchAsync($"graph algorithms {tag}", site);
        var reranked = await SearchAsync($"graph algorithms {tag}", site, reranker, limit: 1);

        Assert.StartsWith("CS 320", plain.Items[0].Text, StringComparison.Ordinal); // fused order
        var top = Assert.Single(reranked.Items);
        Assert.StartsWith("CS 330 Poetry", top.Text, StringComparison.Ordinal); // fused second, re-ranked first
        Assert.Equal(0.9, top.RerankScore);
        Assert.Equal(2, top.KeywordRank); // the fused ranks stay, to show what the re-ranker changed
        Assert.Equal($"graph algorithms {tag}", reranker.Query);
        Assert.Contains(reranker.Texts, t => t.StartsWith($"Catalog {tag}\n", StringComparison.Ordinal)); // the title is read with the chunk
        Assert.Empty(reranked.Warnings);
        Assert.All(plain.Items, h => Assert.Null(h.RerankScore));
    }

    [Fact]
    public async Task Without_a_working_reranker_the_fused_order_is_kept_with_a_warning()
    {
        var tag = Tag();
        var site = $"n{tag}";
        await IndexPageAsync(site, $"<h1>Library {tag}</h1><p>Opening hours of the library {tag}.</p>");

        var none = await SearchAsync($"library {tag}", site, reranker: null, rerank: true);
        var down = await SearchAsync($"library {tag}", site, new ScriptedReranker(_ => throw new HttpRequestException("connection refused")));

        Assert.NotEmpty(none.Items);
        Assert.Contains("not configured", Assert.Single(none.Warnings), StringComparison.Ordinal);
        Assert.NotEmpty(down.Items);
        Assert.All(down.Items, h => Assert.Null(h.RerankScore));
        Assert.Contains("Re-ranking is unavailable (connection refused)", Assert.Single(down.Warnings), StringComparison.Ordinal);
    }

    private static string Tag() => "x" + Guid.NewGuid().ToString("N")[..8];

    private async Task IndexPageAsync(string site, string html)
    {
        var (id, _) = await IndexingHelpers.SaveAsync(fixture, site, $"https://{site}.example/{Guid.NewGuid():N}", html);
        await IndexingHelpers.IndexAsync(fixture, site, id, _embedding);
    }

    private async Task<HybridResult> SearchAsync(string query, string? site, IRerankModel? reranker = null, int limit = 10, bool? rerank = null)
    {
        await using var db = fixture.CreateContext();
        var search = new HybridSearch(db, new TestModels(_embedding, reranker: reranker), NullLogger<HybridSearch>.Instance);
        return await search.SearchAsync(new HybridQuery(query, site, "small", limit, rerank ?? reranker is not null), default);
    }

    /// <summary>A re-ranker that scores each text with a function and remembers what it was given.</summary>
    private sealed class ScriptedReranker(Func<string, double> score) : IRerankModel
    {
        public string Provider => "Test";

        public string Model => "scripted";

        public string? Query { get; private set; }

        public IReadOnlyList<string> Texts { get; private set; } = [];

        public Task<RerankResponse> RerankAsync(string query, IReadOnlyList<string> texts, CancellationToken ct = default)
        {
            (Query, Texts) = (query, texts);
            return Task.FromResult(new RerankResponse([.. texts.Select(score)], ModelUsage.None));
        }
    }
}
