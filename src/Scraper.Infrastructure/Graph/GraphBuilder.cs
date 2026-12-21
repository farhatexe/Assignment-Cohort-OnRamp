using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Scraper.Core.Ai;
using Scraper.Core.Graph;
using Scraper.Data;
using Scraper.Data.Entities;

namespace Scraper.Infrastructure.Graph;

/// <param name="Outcome">Built, UpToDate (no fact changed since the last build) or Busy (another worker is building).</param>
public sealed record GraphBuildResult(string Outcome, long? BuildId, int Facts, int Nodes, int Edges, int Merges, int Problems);

/// <summary>
/// Builds the graph tables (M11) from the current facts: entity resolution (<see cref="EntityResolver"/>)
/// over the structural facts and the configured extraction model's facts, written in one transaction.
///
/// The graph is always a function of the current facts. Updates follow from that: a new page version
/// retires the old version's facts (<see cref="GraphExtractor"/>), so the next build drops their
/// evidence, and an edge that no current fact supports is not in the graph any more.
/// A rebuild of the whole graph takes a few seconds, so it is not done edge by edge.
/// </summary>
public sealed class GraphBuilder(ScraperDbContext db, IModels models, ILogger<GraphBuilder> logger)
{
    private const long LockKey = 0x67726170685F6275; // "graph_bu": one builder at a time, across workers

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The model whose facts the graph uses besides the rules.</summary>
    public string Model => GraphExtractor.ModelName(models.Chat(ModelRole.Extraction));

    public async Task<GraphBuildResult> BuildAsync(bool force, CancellationToken ct)
    {
        var model = Model;
        var facts = Current(model);
        // Changes when a fact is added or retired, or when its provenance moves to new chunks.
        var watermark = $"{await facts.MaxAsync(f => (long?)f.Id, ct) ?? 0}:{await facts.CountAsync(ct)}:{await facts.SumAsync(f => f.ChunkId ?? 0, ct)}"
            + $":{await db.Links.MaxAsync(l => (long?)l.Id, ct) ?? 0}"; // and when a crawl stores new links (link edges, M15)
        var last = await db.GraphBuilds.AsNoTracking().Where(b => b.FinishedAt != null && b.Error == null)
            .OrderByDescending(b => b.Id).FirstOrDefaultAsync(ct);
        if (!force && last is not null && last.Watermark == watermark && last.Model == model)
        {
            return new GraphBuildResult("UpToDate", last.Id, last.Facts, last.Nodes, last.Edges, last.Merges, last.Problems);
        }

        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            if (!await TryLockAsync(connection, ct))
            {
                return new GraphBuildResult("Busy", null, 0, 0, 0, 0, 0);
            }

            try
            {
                return await BuildLockedAsync(connection, model, watermark, ct);
            }
            finally
            {
                await using var unlock = new NpgsqlCommand($"SELECT pg_advisory_unlock({LockKey})", connection);
                await unlock.ExecuteNonQueryAsync(CancellationToken.None);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private IQueryable<ExtractedFact> Current(string model) =>
        db.ExtractedFacts.Where(f => f.IsCurrent && (f.Model == GraphExtraction.RulesModel || f.Model == model));

    private async Task<GraphBuildResult> BuildLockedAsync(NpgsqlConnection connection, string model, string watermark, CancellationToken ct)
    {
        var build = new GraphBuild { StartedAt = DateTimeOffset.UtcNow, Watermark = watermark, Model = model };
        db.GraphBuilds.Add(build);
        await db.SaveChangesAsync(ct);

        try
        {
            var rows = await Current(model).AsNoTracking()
                .Select(f => new { f.Id, f.Kind, f.Type, f.FromKey, f.ToKey, f.PropertiesJson, f.Span, f.Source, f.Url, f.ChunkId })
                .ToListAsync(ct);
            var facts = rows.Select(f => new ResolverFact(
                f.Id, f.Kind, f.Type, f.FromKey, f.ToKey, Properties(f.PropertiesJson), f.Span, f.Source, f.Url, f.ChunkId)).ToList();
            var graph = EntityResolver.Resolve(facts, Ontology.Default);
            var linkEdges = LinkEdges.Add(graph, facts, await LinksAsync(ct));

            await using (var tx = await connection.BeginTransactionAsync(ct))
            {
                await using (var truncate = new NpgsqlCommand(
                    """TRUNCATE "GraphEvidence", "GraphEdges", "GraphAliases", "GraphMerges", "GraphNodes" RESTART IDENTITY""", connection, tx))
                {
                    await truncate.ExecuteNonQueryAsync(ct);
                }

                await WriteAsync(connection, graph, ct);
                await tx.CommitAsync(ct);
            }

            build.FinishedAt = DateTimeOffset.UtcNow;
            build.Facts = facts.Count;
            build.Nodes = graph.Nodes.Count;
            build.Edges = graph.Edges.Count;
            build.Merges = graph.Merges.Count;
            build.Problems = graph.Problems.Count;
            await db.SaveChangesAsync(ct);
            foreach (var problem in graph.Problems.Take(10))
            {
                logger.LogInformation("Graph build {Build}: {Problem}", build.Id, problem);
            }

            logger.LogInformation("Graph build {Build}: {Facts} facts ({Model}) -> {Nodes} nodes, {Edges} edges ({Links} from links), {Merges} merges, {Problems} problems in {Seconds:0.0}s",
                build.Id, build.Facts, model, build.Nodes, build.Edges, linkEdges, build.Merges, build.Problems, (build.FinishedAt - build.StartedAt).Value.TotalSeconds);
            return new GraphBuildResult("Built", build.Id, build.Facts, build.Nodes, build.Edges, build.Merges, build.Problems);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            build.FinishedAt = DateTimeOffset.UtcNow;
            build.Error = ex.Message.Length > 2000 ? ex.Message[..2000] : ex.Message;
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    /// <summary>
    /// The links on the current versions of the catalogs' pages whose text has a digit (a course
    /// code may be one; "Home" and "Fees" are not). <see cref="LinkEdges"/> decides which become edges.
    /// </summary>
    private async Task<List<PageLink>> LinksAsync(CancellationToken ct)
    {
        var sites = Ontology.Default.Institutions.Values.Select(i => i.Site).ToArray();
        return await db.Database.SqlQueryRaw<PageLink>(
            """
            SELECT l."Id", d."Url" AS "SourceUrl", l."TargetUrl", l."Text", l."Ordinal"
            FROM "Links" l
            JOIN "DocumentVersions" v ON v."Id" = l."DocumentVersionId"
            JOIN "Documents" d ON d."Id" = v."DocumentId" AND d."Version" = v."Version" AND NOT d."IsRemoved"
            WHERE d."SiteKey" = ANY(@sites) AND l."Text" ~ '[0-9]' AND length(l."Text") <= 40
            """, new NpgsqlParameter("sites", sites)).ToListAsync(ct);
    }

    /// <summary>Writes the resolved graph with binary COPY (tens of thousands of rows in well under a second).</summary>
    private static async Task WriteAsync(NpgsqlConnection connection, GraphResolution graph, CancellationToken ct)
    {
        await using (var nodes = await connection.BeginBinaryImportAsync(
            """COPY "GraphNodes" ("Key", "Type", "Institution", "Name", "PropertiesJson", "Crawled", "Pages") FROM STDIN (FORMAT BINARY)""", ct))
        {
            foreach (var n in graph.Nodes.Values)
            {
                await nodes.StartRowAsync(ct);
                await nodes.WriteAsync(n.Key, NpgsqlDbType.Text, ct);
                await nodes.WriteAsync(n.Type, NpgsqlDbType.Text, ct);
                await WriteNullableAsync(nodes, n.Institution, ct);
                await nodes.WriteAsync(n.Name.Length > 500 ? n.Name[..500] : n.Name, NpgsqlDbType.Text, ct);
                await nodes.WriteAsync(Serialize(n.Properties), NpgsqlDbType.Jsonb, ct);
                await nodes.WriteAsync(n.Crawled, NpgsqlDbType.Boolean, ct);
                await nodes.WriteAsync(n.Pages.Count, NpgsqlDbType.Integer, ct);
            }

            await nodes.CompleteAsync(ct);
        }

        await using (var aliases = await connection.BeginBinaryImportAsync(
            """COPY "GraphAliases" ("NodeKey", "Alias", "Normalized") FROM STDIN (FORMAT BINARY)""", ct))
        {
            foreach (var n in graph.Nodes.Values)
            {
                foreach (var (alias, normalized) in n.Aliases.Select(a => (a, GraphQueries.NormalizeName(a)))
                             .Where(x => x.Item2.Length is > 0 and <= 500).DistinctBy(x => x.Item2))
                {
                    await aliases.StartRowAsync(ct);
                    await aliases.WriteAsync(n.Key, NpgsqlDbType.Text, ct);
                    await aliases.WriteAsync(alias.Length > 500 ? alias[..500] : alias, NpgsqlDbType.Text, ct);
                    await aliases.WriteAsync(normalized, NpgsqlDbType.Text, ct);
                }
            }

            await aliases.CompleteAsync(ct);
        }

        // Edge ids are assigned here (the table was emptied with RESTART IDENTITY), so evidence can point at them.
        await using (var edges = await connection.BeginBinaryImportAsync(
            """COPY "GraphEdges" ("Id", "Type", "FromKey", "ToKey", "PropertiesJson") FROM STDIN (FORMAT BINARY)""", ct))
        {
            long id = 0;
            foreach (var e in graph.Edges)
            {
                await edges.StartRowAsync(ct);
                await edges.WriteAsync(++id, NpgsqlDbType.Bigint, ct);
                await edges.WriteAsync(e.Type, NpgsqlDbType.Text, ct);
                await edges.WriteAsync(e.From, NpgsqlDbType.Text, ct);
                await edges.WriteAsync(e.To, NpgsqlDbType.Text, ct);
                await edges.WriteAsync(Serialize(e.Properties), NpgsqlDbType.Jsonb, ct);
            }

            await edges.CompleteAsync(ct);
        }

        await using (var evidence = await connection.BeginBinaryImportAsync(
            """COPY "GraphEvidence" ("EdgeId", "FactId", "Url", "ChunkId", "Span", "Source") FROM STDIN (FORMAT BINARY)""", ct))
        {
            long id = 0;
            foreach (var e in graph.Edges)
            {
                id++;
                foreach (var f in e.Evidence)
                {
                    await evidence.StartRowAsync(ct);
                    await evidence.WriteAsync(id, NpgsqlDbType.Bigint, ct);
                    await evidence.WriteAsync(f.Id, NpgsqlDbType.Bigint, ct);
                    await evidence.WriteAsync(f.Url, NpgsqlDbType.Text, ct);
                    if (f.ChunkId is { } chunk)
                    {
                        await evidence.WriteAsync(chunk, NpgsqlDbType.Bigint, ct);
                    }
                    else
                    {
                        await evidence.WriteNullAsync(ct);
                    }

                    await WriteNullableAsync(evidence, f.Span, ct);
                    await evidence.WriteAsync(f.Source, NpgsqlDbType.Text, ct);
                }
            }

            await evidence.CompleteAsync(ct);
        }

        // Identity columns continue after the ids written above.
        await using var reset = new NpgsqlCommand(
            """SELECT setval(pg_get_serial_sequence('"GraphEdges"', 'Id'), GREATEST((SELECT max("Id") FROM "GraphEdges"), 1))""", connection);
        await reset.ExecuteNonQueryAsync(ct);

        await using var merges = await connection.BeginBinaryImportAsync(
            """COPY "GraphMerges" ("NodeKey", "Rule", "FormsJson", "PagesJson", "SpansJson") FROM STDIN (FORMAT BINARY)""", ct);
        foreach (var m in graph.Merges)
        {
            await merges.StartRowAsync(ct);
            await merges.WriteAsync(m.Key, NpgsqlDbType.Text, ct);
            await merges.WriteAsync(m.Rule, NpgsqlDbType.Text, ct);
            await merges.WriteAsync(JsonSerializer.Serialize(m.Forms, Json), NpgsqlDbType.Jsonb, ct);
            await merges.WriteAsync(JsonSerializer.Serialize(m.Pages, Json), NpgsqlDbType.Jsonb, ct);
            await merges.WriteAsync(JsonSerializer.Serialize(m.Spans, Json), NpgsqlDbType.Jsonb, ct);
        }

        await merges.CompleteAsync(ct);
    }

    private static async Task WriteNullableAsync(NpgsqlBinaryImporter importer, string? value, CancellationToken ct)
    {
        if (value is null)
        {
            await importer.WriteNullAsync(ct);
        }
        else
        {
            await importer.WriteAsync(value, NpgsqlDbType.Text, ct);
        }
    }

    private static async Task<bool> TryLockAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"SELECT pg_try_advisory_lock({LockKey})", connection);
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }

    private static Dictionary<string, object?> Properties(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone(), StringComparer.Ordinal);
    }

    private static string Serialize(IReadOnlyDictionary<string, object?> properties) => JsonSerializer.Serialize(properties, Json);
}
