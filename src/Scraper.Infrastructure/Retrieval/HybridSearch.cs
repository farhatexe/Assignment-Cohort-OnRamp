using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Scraper.Core.Ai;
using Scraper.Core.Search;
using Scraper.Data;

namespace Scraper.Infrastructure.Retrieval;

/// <param name="Setting">Chunking setting to search: "small" or "large".</param>
/// <param name="Rerank">Re-order the candidates with the re-ranker (bonus A+), when one is configured.</param>
public sealed record HybridQuery(string Query, string? Site, string Setting, int Limit, bool Rerank = false);

/// <summary>One chunk found by hybrid search, with where it comes from and why it ranked.</summary>
/// <param name="Score">Reciprocal rank fusion score; higher is better.</param>
/// <param name="KeywordRank">Position in the keyword list (from 1), null if keyword search did not find it.</param>
/// <param name="KeywordScore">PostgreSQL ts_rank.</param>
/// <param name="VectorRank">Position in the vector list (from 1), null if vector search did not find it.</param>
/// <param name="VectorSimilarity">Cosine similarity to the question, from -1 to 1.</param>
/// <param name="RerankScore">The re-ranker's relevance score (0 to 1), when the results were re-ranked.</param>
public sealed record HybridHit(
    long ChunkId,
    Guid DocumentId,
    int Version,
    string Url,
    string Site,
    string Title,
    IReadOnlyList<string> HeadingPath,
    int Ordinal,
    string Text,
    double Score,
    int? KeywordRank,
    double? KeywordScore,
    int? VectorRank,
    double? VectorSimilarity,
    double? RerankScore = null);

public sealed record HybridResult(IReadOnlyList<HybridHit> Items, int KeywordCandidates, int VectorCandidates, IReadOnlyList<string> Warnings);

/// <summary>
/// Hybrid retrieval over the current chunks of one chunking setting (Phase 2, PostgreSQL only):
///   1. Keyword: Phase 1's full-text search (english tsvector, websearch syntax, ts_rank) on chunks.
///      Chunks with every word come first, then chunks with some of them (a question has words the
///      answer does not repeat: "what are the prerequisites for X").
///   2. Vector: the question is embedded once, then the nearest chunks by cosine distance (pgvector HNSW).
///   3. The two ranked lists are fused with reciprocal rank fusion; chunks with the same text are kept once.
/// Both lists use the same site filter, and only current chunks (retired versions never come back).
/// If the embedding server is down or slow (busy with bulk indexing), the result is keyword-only
/// and says so in Warnings.
/// </summary>
public sealed partial class HybridSearch(ScraperDbContext db, IModels models, ILogger<HybridSearch> logger)
{
    /// <summary>How many fused candidates the re-ranker reads (at least the limit).</summary>
    public const int RerankCandidates = 20;

    /// <summary>How many candidates each list contributes to the fusion.</summary>
    public const int Candidates = 50;

    /// <summary>The question's embedding must come back within this time, or vector search is skipped.</summary>
    public TimeSpan QueryEmbeddingTimeout { get; init; } = TimeSpan.FromSeconds(10);

    private const string SiteFilter = """ AND c."SiteKey" = @site""";

    public async Task<HybridResult> SearchAsync(HybridQuery query, CancellationToken ct)
    {
        var warnings = new List<string>();
        var keyword = await KeywordAsync(query, ct);

        List<Scored> vector = [];
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(QueryEmbeddingTimeout);
            var embedded = await models.Embedding.EmbedAsync([query.Query], EmbeddingPurpose.Query, timeout.Token);
            vector = await VectorAsync(query, embedded.Vectors[0], ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            var reason = ex is OperationCanceledException ? $"the embedding server did not answer within {QueryEmbeddingTimeout.TotalSeconds:0} s" : ex.Message;
            logger.LogWarning("Vector search unavailable, keyword results only: {Reason}", reason);
            warnings.Add($"Vector search is unavailable ({reason}); these are keyword results only.");
        }

        var fused = RankFusion.Fuse([keyword.Select(s => s.Id).ToList(), vector.Select(s => s.Id).ToList()]);
        var ids = fused.Select(f => f.Item).ToList();
        var rows = await db.Chunks.AsNoTracking()
            .Where(c => ids.Contains(c.Id))
            .Select(c => new
            {
                c.Id,
                c.DocumentId,
                c.DocumentVersion,
                c.Url,
                c.SiteKey,
                c.HeadingPath,
                c.Ordinal,
                c.Text,
                Title = db.Documents.Where(d => d.Id == c.DocumentId).Select(d => d.Title).FirstOrDefault() ?? string.Empty,
            })
            .ToDictionaryAsync(c => c.Id, ct);

        var keywordRanks = keyword.Select((s, i) => (s.Id, Rank: i + 1, s.Value)).ToDictionary(x => x.Id);
        var vectorRanks = vector.Select((s, i) => (s.Id, Rank: i + 1, s.Value)).ToDictionary(x => x.Id);
        var reranker = query.Rerank ? models.Reranker : null;
        if (query.Rerank && reranker is null)
        {
            warnings.Add("Re-ranking is not configured (Ai__Rerank__Provider); the results are in fused order.");
        }

        var take = reranker is null ? query.Limit : Math.Max(query.Limit, RerankCandidates);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var hits = new List<HybridHit>();
        foreach (var (id, score) in fused)
        {
            if (hits.Count == take)
            {
                break;
            }

            // The same text twice (a page repeated under two URLs, a menu on every page) is shown once.
            if (!rows.TryGetValue(id, out var c) || !seen.Add(Whitespace().Replace(c.Text, " ").Trim()))
            {
                continue;
            }

            var k = keywordRanks.TryGetValue(id, out var kr) ? kr : default;
            var v = vectorRanks.TryGetValue(id, out var vr) ? vr : default;
            hits.Add(new HybridHit(
                c.Id, c.DocumentId, c.DocumentVersion, c.Url, c.SiteKey, c.Title, c.HeadingPath, c.Ordinal, c.Text, score,
                k.Rank > 0 ? k.Rank : null, k.Rank > 0 ? k.Value : null,
                v.Rank > 0 ? v.Rank : null, v.Rank > 0 ? 1 - v.Value : null));
        }

        if (reranker is not null && hits.Count > 0)
        {
            hits = await RerankAsync(reranker, query, hits, warnings, ct);
        }

        return new HybridResult(hits, keyword.Count, vector.Count, warnings);
    }

    /// <summary>
    /// Bonus A+: the cross-encoder scores each candidate against the question; the best
    /// <see cref="HybridQuery.Limit"/> are kept, ties in fused order. If the re-ranker fails, the
    /// fused order is kept with a warning, as when vector search is down.
    /// </summary>
    private async Task<List<HybridHit>> RerankAsync(IRerankModel reranker, HybridQuery query, List<HybridHit> hits, List<string> warnings, CancellationToken ct)
    {
        try
        {
            var texts = hits.Select(h => $"{h.Title}\n{h.Text}").ToList();
            var scores = (await reranker.RerankAsync(query.Query, texts, ct)).Scores;
            return [.. hits.Select((h, i) => h with { RerankScore = scores[i] })
                .Select((h, i) => (Hit: h, Fused: i))
                .OrderByDescending(x => x.Hit.RerankScore).ThenBy(x => x.Fused)
                .Take(query.Limit)
                .Select(x => x.Hit)];
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("Re-ranking unavailable, fused order kept: {Reason}", ex.Message);
            warnings.Add($"Re-ranking is unavailable ({ex.Message}); the results are in fused order.");
            return [.. hits.Take(query.Limit)];
        }
    }

    /// <summary>
    /// Keyword candidates, best first: (chunk id, ts_rank). "strict" is the query as typed (every
    /// word); "loose" is the same words joined by OR (the lexemes are already stemmed, so the
    /// 'simple' configuration keeps them as they are). A query with a NOT (-word) stays strict.
    /// </summary>
    private async Task<List<Scored>> KeywordAsync(HybridQuery query, CancellationToken ct)
    {
        var sql = """
            SELECT c."Id", ts_rank(c."SearchVector", q.loose)::float8 AS "Value"
            FROM "Chunks" c,
                (SELECT w AS strict,
                        CASE WHEN w::text LIKE '%!%' THEN w ELSE to_tsquery('simple', replace(w::text, ' & ', ' | ')) END AS loose
                 FROM websearch_to_tsquery('english', @q) w) q
            WHERE c."IsCurrent" AND c."Setting" = @setting AND c."SearchVector" @@ q.loose
            """ + (query.Site is null ? string.Empty : SiteFilter) + """

            ORDER BY (c."SearchVector" @@ q.strict) DESC, "Value" DESC, c."Id"
            LIMIT @take
            """;
        return await db.Database.SqlQueryRaw<Scored>(sql, Parameters(query, new NpgsqlParameter("q", query.Query))).ToListAsync(ct);
    }

    /// <summary>
    /// Vector candidates, best first: (chunk id, cosine distance). The HNSW index covers current
    /// chunks; with the setting and site filters on top, iterative scan keeps looking until it has
    /// enough matching rows instead of returning fewer.
    /// </summary>
    private async Task<List<Scored>> VectorAsync(HybridQuery query, float[] embedding, CancellationToken ct)
    {
        var sql = """
            SELECT x."Id", x."Value" FROM (
                SELECT c."Id", (c."Embedding" <=> CAST(@v AS vector))::float8 AS "Value"
                FROM "Chunks" c
                WHERE c."IsCurrent" AND c."Setting" = @setting
            """ + (query.Site is null ? string.Empty : SiteFilter) + """

                ORDER BY c."Embedding" <=> CAST(@v AS vector)
                LIMIT @take) x
            ORDER BY x."Value", x."Id"
            """;

        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL hnsw.iterative_scan = relaxed_order; SET LOCAL hnsw.ef_search = 100", ct);
            var rows = await db.Database.SqlQueryRaw<Scored>(sql, Parameters(query, new NpgsqlParameter("v", VectorText(embedding)))).ToListAsync(ct);
            await tx.CommitAsync(ct);
            return rows;
        });
    }

    private static object[] Parameters(HybridQuery query, NpgsqlParameter first)
    {
        var list = new List<object> { first, new NpgsqlParameter("setting", query.Setting), new NpgsqlParameter("take", Candidates) };
        if (query.Site is not null)
        {
            list.Add(new NpgsqlParameter("site", query.Site));
        }

        return [.. list];
    }

    /// <summary>pgvector's text form, "[0.1,0.2,...]", culture-independent.</summary>
    public static string VectorText(IEnumerable<float> vector) =>
        "[" + string.Join(",", vector.Select(f => f.ToString("R", CultureInfo.InvariantCulture))) + "]";

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    private sealed record Scored(long Id, double Value);
}
