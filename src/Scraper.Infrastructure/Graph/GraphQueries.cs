using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Scraper.Core.Graph;
using Scraper.Data;

namespace Scraper.Infrastructure.Graph;

public sealed record GraphNodeView(string Key, string Type, string? Institution, string Name, bool Crawled, int Pages, int Depth, JsonElement Properties);

/// <summary>Why an edge exists: the page, its chunk and the supporting text.</summary>
public sealed record GraphEvidenceView(string Url, long? ChunkId, string? Span, string Source);

public sealed record GraphEdgeView(long Id, string Type, string From, string To, JsonElement Properties, IReadOnlyList<GraphEvidenceView> Evidence);

/// <param name="Truncated">True when more nodes were in reach than the limit; the nearest were kept.</param>
public sealed record Subgraph(string Start, int Depth, IReadOnlyList<GraphNodeView> Nodes, IReadOnlyList<GraphEdgeView> Edges, bool Truncated);

/// <summary>
/// Reads the graph tables (M11): find nodes by name or alias, and walk the edges from a node with
/// a recursive query (<c>WITH RECURSIVE</c>), plain PostgreSQL, no graph database.
/// </summary>
public sealed class GraphQueries(ScraperDbContext db)
{
    public const int MaxDepth = 4;
    public const int MaxNodes = 500;

    public static readonly IReadOnlyList<string> Directions = ["both", "out", "in"];

    /// <summary>How names are compared: lower case, one space, plain quotes and dashes, no invisible characters.</summary>
    public static string NormalizeName(string text) => ExtractionValidator.Normalize(text);

    /// <summary>Nodes whose key, name or an alias is the text (best), starts with it, or contains it.</summary>
    public async Task<IReadOnlyList<GraphNodeView>> FindAsync(string text, int limit, CancellationToken ct)
    {
        var name = NormalizeName(text);
        if (name.Length == 0)
        {
            return [];
        }

        var like = "%" + name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
        var prefix = like[1..];
        var hits = await db.Database.SqlQuery<Hit>($"""
            SELECT a."NodeKey" AS "Key", min(CASE WHEN a."Normalized" = {name} THEN 0 WHEN a."Normalized" LIKE {prefix} THEN 1 ELSE 2 END) AS "Rank"
            FROM "GraphAliases" a
            WHERE a."Normalized" LIKE {like}
            GROUP BY a."NodeKey"
            ORDER BY 2, length(a."NodeKey"), 1
            LIMIT {Math.Clamp(limit, 1, 100)}
            """).ToListAsync(ct);
        var nodes = await NodesAsync(hits.Select(h => h.Key).ToArray(), ct);
        return [.. hits.Select(h => nodes.GetValueOrDefault(h.Key)).OfType<GraphNodeView>()];
    }

    public async Task<GraphNodeView?> NodeAsync(string key, CancellationToken ct) =>
        (await NodesAsync([key], ct)).GetValueOrDefault(key);

    /// <summary>
    /// The nodes within <paramref name="depth"/> edges of <paramref name="key"/>, and the edges between
    /// them, each with its evidence. <paramref name="types"/> limits the edge types followed;
    /// <paramref name="direction"/> follows edges forward ("out"), backward ("in") or both ways.
    /// The walk does not pass through an institution node (every course reaches it), but it can start there.
    /// </summary>
    public async Task<Subgraph?> NeighborsAsync(
        string key, int depth, IReadOnlyList<string>? types, string direction, int limit, CancellationToken ct)
    {
        if (await NodeAsync(key, ct) is null)
        {
            return null;
        }

        depth = Math.Clamp(depth, 1, MaxDepth);
        limit = Math.Clamp(limit, 1, MaxNodes);
        var typeList = (types ?? []).ToArray();
        var walk = await db.Database.SqlQuery<Reach>($"""
            WITH RECURSIVE adjacent AS (
                SELECT "Type", "FromKey" AS "Here", "ToKey" AS "There" FROM "GraphEdges" WHERE {direction} <> 'in'
                UNION ALL
                SELECT "Type", "ToKey", "FromKey" FROM "GraphEdges" WHERE {direction} <> 'out'
            ),
            walk("Key", "Depth") AS (
                SELECT {key}::text, 0
                UNION
                SELECT e."There", w."Depth" + 1
                FROM walk w
                JOIN "GraphNodes" n ON n."Key" = w."Key"
                JOIN adjacent e ON e."Here" = w."Key"
                WHERE w."Depth" < {depth}
                  AND (w."Depth" = 0 OR n."Type" <> 'Institution')
                  AND (cardinality({typeList}::text[]) = 0 OR e."Type" = ANY({typeList}::text[]))
            )
            SELECT "Key", min("Depth") AS "Depth" FROM walk GROUP BY "Key" ORDER BY 2, 1 LIMIT {limit + 1}
            """).ToListAsync(ct);

        var truncated = walk.Count > limit;
        var reach = walk.Take(limit).ToDictionary(r => r.Key, r => r.Depth, StringComparer.Ordinal);
        var keys = reach.Keys.ToArray();
        var nodes = await NodesAsync(keys, ct);

        var edgeRows = await db.Database.SqlQuery<EdgeRow>($"""
            SELECT e."Id", e."Type", e."FromKey", e."ToKey", e."PropertiesJson"::text AS "Properties"
            FROM "GraphEdges" e
            WHERE e."FromKey" = ANY({keys}) AND e."ToKey" = ANY({keys})
              AND (cardinality({typeList}::text[]) = 0 OR e."Type" = ANY({typeList}::text[]))
            """).ToListAsync(ct);

        // An edge is in the subgraph when the walk could follow it: from a node that is not at the full depth,
        // in the allowed direction, and not onward from an institution.
        bool Followed(EdgeRow e, string from, string to) =>
            reach[from] < depth && (reach[from] == 0 || nodes[from].Type != "Institution") && reach[to] <= reach[from] + 1;
        var edges = edgeRows.Where(e =>
            (direction != "in" && Followed(e, e.FromKey, e.ToKey)) || (direction != "out" && Followed(e, e.ToKey, e.FromKey))).ToList();

        var ids = edges.Select(e => e.Id).ToArray();
        var evidence = (await db.GraphEvidence.AsNoTracking().Where(v => ids.Contains(v.EdgeId))
                .OrderBy(v => v.Id)
                .Select(v => new { v.EdgeId, v.Url, v.ChunkId, v.Span, v.Source })
                .ToListAsync(ct))
            .ToLookup(v => v.EdgeId, v => new GraphEvidenceView(v.Url, v.ChunkId, v.Span, v.Source));

        return new Subgraph(
            key,
            depth,
            [.. keys.Select(k => nodes[k] with { Depth = reach[k] }).OrderBy(n => n.Depth).ThenBy(n => n.Key, StringComparer.Ordinal)],
            [.. edges.Select(e => new GraphEdgeView(e.Id, e.Type, e.FromKey, e.ToKey, Parse(e.Properties), [.. evidence[e.Id]]))],
            truncated);
    }

    private async Task<Dictionary<string, GraphNodeView>> NodesAsync(string[] keys, CancellationToken ct) =>
        (await db.GraphNodes.AsNoTracking().Where(n => keys.Contains(n.Key))
            .Select(n => new { n.Key, n.Type, n.Institution, n.Name, n.Crawled, n.Pages, n.PropertiesJson })
            .ToListAsync(ct))
        .ToDictionary(
            n => n.Key,
            n => new GraphNodeView(n.Key, n.Type, n.Institution, n.Name, n.Crawled, n.Pages, 0, Parse(n.PropertiesJson)),
            StringComparer.Ordinal);

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private sealed record Hit(string Key, int Rank);

    private sealed record Reach(string Key, int Depth);

    private sealed record EdgeRow(long Id, string Type, string FromKey, string ToKey, string Properties);
}
