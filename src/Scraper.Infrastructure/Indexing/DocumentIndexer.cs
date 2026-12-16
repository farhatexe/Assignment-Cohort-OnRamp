using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Pgvector;
using Scraper.Core.Ai;
using Scraper.Core.Content;
using Scraper.Core.Indexing;
using Scraper.Data;
using Scraper.Data.Entities;
using Scraper.Infrastructure.Sites;

namespace Scraper.Infrastructure.Indexing;

/// <summary>What one index job did.</summary>
/// <param name="Outcome">Indexed, Retired (page removed) or Skipped.</param>
/// <param name="Chunks">Chunks written, over all settings.</param>
/// <param name="Embedded">Texts sent to the embedding model.</param>
/// <param name="CacheHits">Texts whose vector came from the cache.</param>
public sealed record IndexResult(string Outcome, int Chunks = 0, int Embedded = 0, int CacheHits = 0, string? Reason = null)
{
    public static IndexResult Skipped(string reason) => new("Skipped", Reason: reason);
}

/// <summary>
/// Indexes the current version of one document (Phase 2, PostgreSQL only):
///   1. Chunk it with every configured setting (<see cref="Chunker"/>).
///   2. Embed only the texts that are not in the embedding cache yet (content hash), and cache them.
///   3. In one transaction: retire the document's old chunks, insert the new ones, record the version.
/// Step 2 is where it can fail (the model server is down). Nothing has changed at that point, so
/// the old version stays searchable and the job is retried; a page is never half indexed.
/// </summary>
public sealed class DocumentIndexer(
    ScraperDbContext db, IModels models, SiteCatalog sites, IOptions<IndexingOptions> options, ILogger<DocumentIndexer> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ConcurrentDictionary<string, Regex> Patterns = new(StringComparer.Ordinal);

    public async Task<IndexResult> IndexAsync(IndexJob job, CancellationToken ct)
    {
        var document = await db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Id == job.DocumentId, ct);
        if (document is null)
        {
            return IndexResult.Skipped("document not found");
        }

        if (document.IsRemoved)
        {
            return await RetireAsync(document.Id, ct);
        }

        var settings = options.Value.Settings.Select(ChunkingOptions.ByName).ToList();
        var pending = await PendingAsync(document, settings, ct);
        if (pending.Count == 0)
        {
            return IndexResult.Skipped($"v{document.Version} already indexed");
        }

        var blocks = JsonSerializer.Deserialize<List<ContentBlock>>(document.BlocksJson, Json) ?? [];
        var pattern = RecordPattern(document.SiteKey);
        var chunks = pending.ToDictionary(s => s.Name, s => Chunker.Chunk(document.Title, blocks, s, pattern), StringComparer.Ordinal);

        var embedding = models.Embedding;
        var (vectors, embedded, hits) = await EmbedAsync(embedding, [.. chunks.Values.SelectMany(c => c)], ct);

        var written = 0;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            written = 0;
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await LockAsync(document.Id, ct);

            // Checked again under the lock: another worker may have indexed this version meanwhile.
            var current = await db.DocumentIndexes.Where(i => i.DocumentId == document.Id).ToDictionaryAsync(i => i.Setting, StringComparer.Ordinal, ct);
            var now = DateTimeOffset.UtcNow;
            foreach (var (setting, list) in chunks)
            {
                if (current.TryGetValue(setting, out var index) && index.Version >= document.Version)
                {
                    continue;
                }

                await db.Chunks.Where(c => c.DocumentId == document.Id && c.Setting == setting && c.IsCurrent)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.IsCurrent, false).SetProperty(c => c.RetiredAt, now), ct);

                db.Chunks.AddRange(list.Select(c => new Chunk
                {
                    DocumentId = document.Id,
                    DocumentVersion = document.Version,
                    SiteKey = document.SiteKey,
                    Url = document.Url,
                    Setting = setting,
                    Ordinal = c.Ordinal,
                    HeadingPath = [.. c.HeadingPath],
                    Text = c.Text,
                    Tokens = c.Tokens,
                    ContentHash = c.ContentHash,
                    EmbeddingModel = embedding.Model,
                    Embedding = vectors[c.ContentHash],
                    IsCurrent = true,
                    CreatedAt = now,
                }));
                written += list.Count;

                if (index is null)
                {
                    index = new DocumentIndex { DocumentId = document.Id, Setting = setting, EmbeddingModel = embedding.Model };
                    db.DocumentIndexes.Add(index);
                }

                index.Version = document.Version;
                index.ChunkCount = list.Count;
                index.EmbeddingModel = embedding.Model;
                index.IndexedAt = now;
            }

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        });

        logger.LogInformation("Indexed {Url} v{Version}: {Chunks} chunks, {Embedded} embedded, {Hits} from cache",
            document.Url, document.Version, written, embedded, hits);
        return new IndexResult("Indexed", written, embedded, hits);
    }

    /// <summary>Settings whose index is missing or older than the document's current version.</summary>
    private async Task<List<ChunkingOptions>> PendingAsync(Document document, List<ChunkingOptions> settings, CancellationToken ct)
    {
        var indexed = await db.DocumentIndexes.AsNoTracking()
            .Where(i => i.DocumentId == document.Id)
            .ToDictionaryAsync(i => i.Setting, i => i.Version, StringComparer.Ordinal, ct);
        return [.. settings.Where(s => !indexed.TryGetValue(s.Name, out var version) || version < document.Version)];
    }

    /// <summary>A removed page: its chunks stop being retrieved and its index record goes (kept rows are history).</summary>
    private async Task<IndexResult> RetireAsync(Guid documentId, CancellationToken ct)
    {
        var retired = 0;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await LockAsync(documentId, ct);
            var now = DateTimeOffset.UtcNow;
            retired = await db.Chunks.Where(c => c.DocumentId == documentId && c.IsCurrent)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.IsCurrent, false).SetProperty(c => c.RetiredAt, now), ct);
            await db.DocumentIndexes.Where(i => i.DocumentId == documentId).ExecuteDeleteAsync(ct);
            await tx.CommitAsync(ct);
        });

        return new IndexResult("Retired", retired);
    }

    /// <summary>One writer per document at a time (two versions' jobs may run on two workers).</summary>
    private Task LockAsync(Guid documentId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({documentId.ToString("N")}, 0))", ct);

    /// <summary>Vectors for every distinct text: from the cache, or embedded now and added to it.</summary>
    private async Task<(Dictionary<string, Vector> Vectors, int Embedded, int Hits)> EmbedAsync(
        IEmbeddingModel model, IReadOnlyList<TextChunk> chunks, CancellationToken ct)
    {
        var texts = chunks.GroupBy(c => c.ContentHash, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().EmbeddingText, StringComparer.Ordinal);
        var hashes = texts.Keys.ToList();
        var vectors = await db.EmbeddingCache.AsNoTracking()
            .Where(e => e.Model == model.Model && hashes.Contains(e.ContentHash))
            .ToDictionaryAsync(e => e.ContentHash, e => e.Embedding, StringComparer.Ordinal, ct);

        var missing = hashes.Where(h => !vectors.ContainsKey(h)).ToList();
        if (missing.Count > 0)
        {
            var response = await model.EmbedAsync([.. missing.Select(h => texts[h])], EmbeddingPurpose.Document, ct);
            for (var i = 0; i < missing.Count; i++)
            {
                vectors[missing[i]] = new Vector(response.Vectors[i]);
            }

            await CacheAsync(model.Model, missing, vectors, ct);
        }

        return (vectors, missing.Count, hashes.Count - missing.Count);
    }

    /// <summary>Adds vectors to the cache. Another worker may add the same text at the same time: first one wins.</summary>
    private async Task CacheAsync(string model, List<string> hashes, Dictionary<string, Vector> vectors, CancellationToken ct)
    {
        foreach (var batch in hashes.Chunk(200))
        {
            var sql = new StringBuilder("""INSERT INTO "EmbeddingCache" ("Model", "ContentHash", "Embedding", "CreatedAt") VALUES """);
            var parameters = new List<object> { new NpgsqlParameter("m", model) };
            for (var i = 0; i < batch.Length; i++)
            {
                sql.Append(CultureInfo.InvariantCulture, $"{(i > 0 ? ", " : string.Empty)}(@m, @h{i}, CAST(@v{i} AS vector), now())");
                parameters.Add(new NpgsqlParameter($"h{i}", batch[i]));
                parameters.Add(new NpgsqlParameter($"v{i}", VectorText(vectors[batch[i]])));
            }

            sql.Append(""" ON CONFLICT ("Model", "ContentHash") DO NOTHING""");
            await db.Database.ExecuteSqlRawAsync(sql.ToString(), parameters, ct);
        }
    }

    private static string VectorText(Vector vector) =>
        "[" + string.Join(",", vector.ToArray().Select(f => f.ToString("R", CultureInfo.InvariantCulture))) + "]";

    /// <summary>The site's record pattern (chunkStartPattern in sites.json), compiled once.</summary>
    private Regex? RecordPattern(string siteKey) =>
        sites.Find(siteKey)?.ChunkStartPattern is { Length: > 0 } pattern
            ? Patterns.GetOrAdd(pattern, p => new Regex(p, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            : null;
}
