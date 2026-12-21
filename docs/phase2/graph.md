# The graph tables, traversal and updates (Phase 2, M11)

The knowledge graph lives in plain PostgreSQL tables and is walked with `WITH RECURSIVE`.
There is no graph database.

## Tables

| Table | One row per | Key columns |
|---|---|---|
| `GraphNodes` | entity (course, department, institution, topic, breadth category) | `Key` (the identity key of [ontology.md](../../graph/ontology.md)), `Type`, `Institution`, `Name`, `PropertiesJson`, `Crawled` (false: a stub, named but not crawled), `Pages` |
| `GraphAliases` | name a node can be asked by | `NodeKey`, `Alias`, `Normalized` (lower case, one space) |
| `GraphEdges` | relation between two nodes | `Type`, `FromKey`, `ToKey`, `PropertiesJson` (for example `kind`, `group`, `minGrade` of `REQUIRES`) |
| `GraphEvidence` | reason an edge exists | `EdgeId`, `FactId`, `Url`, `ChunkId`, `Span` (the supporting text), `Source` (`rules` or `model`) |
| `GraphMerges` | node made from more than one page | `NodeKey`, `Rule`, forms, pages, spans ([merge check](entity-resolution.md)) |
| `GraphBuilds` | build | facts read, nodes, edges, merges, problems, time, error |

Every edge has at least one piece of evidence: **no page, no edge**.

## Building

`GraphBuilder` reads the current facts, which are the structural facts plus the configured
extraction model's facts (`fake:…` facts in a dry run). It resolves them
([entity-resolution.md](entity-resolution.md)) and replaces the graph tables in one transaction,
using binary `COPY`.

- **When:** the workers check every `Extraction__GraphBuildSeconds` (60 s) and rebuild only
  when the facts changed.
- **One at a time:** an advisory lock keeps two workers from building at once.
- **On demand:** `POST /graph/build` (admin) rebuilds now. This is database work only, with no
  model call.
- **Live (structural facts):** 42,141 facts become 8,380 nodes and 9,327 edges in 12 seconds.

## Updates

The graph is always built from the current facts, so an update needs no special code:

1. A page changes. Crawling stores a new version, and indexing makes its chunks.
2. Extraction of the new version retires the old version's facts and extracts again. A
   record whose text did not change reuses its earlier answer, so there is no new model call.
3. The next build uses only current facts:
   - the old version's evidence is gone;
   - an edge that no current fact supports is gone;
   - a stub that no page names any more is gone.

`GraphBuilderTests` checks this: a page drops a prerequisite, and the edge and its stub
disappear, while the remaining edge keeps only the new version's evidence.

## Traversal

`GraphQueries.NeighborsAsync` walks from a node with `WITH RECURSIVE`:

```sql
WITH RECURSIVE adjacent AS (            -- each edge in the directions asked for
    SELECT "Type", "FromKey" AS "Here", "ToKey" AS "There" FROM "GraphEdges" WHERE @direction <> 'in'
    UNION ALL
    SELECT "Type", "ToKey", "FromKey" FROM "GraphEdges" WHERE @direction <> 'out'
),
walk("Key", "Depth") AS (
    SELECT @start, 0
    UNION                               -- (node, depth) pairs: no endless loops
    SELECT e."There", w."Depth" + 1
    FROM walk w
    JOIN "GraphNodes" n ON n."Key" = w."Key"
    JOIN adjacent e ON e."Here" = w."Key"
    WHERE w."Depth" < @depth
      AND (w."Depth" = 0 OR n."Type" <> 'Institution')   -- do not walk on through an institution
      AND (cardinality(@types) = 0 OR e."Type" = ANY(@types))
)
SELECT "Key", min("Depth") FROM walk GROUP BY "Key" ORDER BY 2, 1 LIMIT @limit + 1
```

Each walk returns the nodes in reach, the edges between them, and each edge's evidence.

- **Options:** a depth of 1 to 4, the edge types to follow, a direction, and a limit (500 nodes
  at most; the nearest are kept).
- **Prerequisite chain:** `types=REQUIRES&direction=out`.
- **What requires a course:** `direction=in`.
- **Institutions:** a walk can start at one but never passes through one, because every course
  reaches it.

Live examples:

| Walk | Nodes | Edges |
|---|---:|---:|
| `csu:CS 445`, depth 2 | 83 | 82 |
| `uoft:CSC311H1`, depth 3 | 178 | 308 |
| `csu`, depth 2 | 500 (limit) | 499 |

## Endpoints

| Endpoint | Role | What it does |
|---|---|---|
| `GET /graph/status` | viewer | Last build; nodes, edges and merges per type |
| `POST /graph/build?force=` | admin | Rebuild now |
| `GET /graph/nodes?q=` | viewer | Find nodes by code, name or alias (`CS165`, `machine learning`) |
| `GET /graph/nodes/{id}/neighbors?depth=&types=&direction=&limit=` | viewer | A node's neighborhood with every edge's evidence |
| `GET /graph/merges?rule=&sample=20` | viewer | Merges with their rules; the fixed hand-check sample |
