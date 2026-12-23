using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Scraper.Core.Graph;
using Scraper.Data;
using Scraper.Infrastructure.Graph;

namespace Scraper.Infrastructure.Retrieval;

/// <summary>An entity the question names (or, failing that, one found through hybrid search).</summary>
/// <param name="Matched">The words of the question that named it.</param>
/// <param name="How">"name" (a code, title or alias in the question) or "search" (on a page hybrid search found).</param>
public sealed record GraphSeed(string Key, string Type, string Name, string Matched, string How);

/// <summary>One graph fact as the answer model sees it, with the numbers of the sources that state it.</summary>
public sealed record GraphFactLine(int Number, long EdgeId, string Text, IReadOnlyList<int> Sources);

/// <summary>What graph retrieval found: the seeds, the subgraph walked from them, and the chunks that are its evidence.</summary>
public sealed record GraphRetrieval(
    IReadOnlyList<GraphSeed> Seeds,
    IReadOnlyList<GraphNodeView> Nodes,
    IReadOnlyList<GraphEdgeView> Edges,
    IReadOnlyList<GraphFactLine> Facts,
    IReadOnlyList<HybridHit> Chunks,
    IReadOnlyList<string> Warnings);

/// <summary>
/// GraphRAG retrieval (M12):
///
///   1. Find the question's entities: every run of 1-6 words of the question is looked up among
///      the node aliases (codes such as "CS 445", "CS445", "CSC311H1", "6.036"; titles; department,
///      topic and institution names). Longer matches win over the words inside them.
///      No entity named: the course records on the pages hybrid search finds become the seeds.
///   2. Walk at least two hops from each seed (WITH RECURSIVE, <see cref="GraphQueries"/>): two hops
///      over the course relations (requires, excludes, cross-listed, replaces, covers), and one hop
///      over every relation (the department, the institution, the breadth category).
///   3. Give the answer model the facts (edges, nearest first) and the chunks that are their
///      evidence: the seeds' own records first, then the rest of a named course's own page. The
///      model cites chunks, checked as in mode "rag".
/// </summary>
public sealed partial class GraphRetriever(ScraperDbContext db, GraphQueries graph, HybridSearch search)
{
    public const int MaxSeeds = 6;
    public const int MaxFacts = 40;

    /// <summary>One name in the question may match many nodes ("Calculus"): at most this many are kept.</summary>
    public const int MaxNodesPerName = 4;

    /// <summary>At most this many chunks of a named course's own page, as in mode "rag".</summary>
    private const int MaxChunksPerPage = Answering.AnswerService.MaxChunksPerDocument;

    public static readonly IReadOnlyList<string> CourseRelations = ["REQUIRES", "EXCLUDES", "CROSS_LISTED_AS", "REPLACES", "COVERS"];

    /// <summary>The course relations plus the link edges of Phase 1's link table (bonus C+, M15).</summary>
    public static readonly IReadOnlyList<string> CourseRelationsAndLinks = [.. CourseRelations, LinkEdges.Type];

    private static readonly string[] AllButLinks = [.. Ontology.Default.EdgeTypes.Keys.Where(t => t != LinkEdges.Type)];

    /// <summary>Words that are never a name on their own, though some are aliases (a department "ART" is fine; "the" is not).</summary>
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "any", "are", "can", "course", "courses", "credit", "credits", "did", "do", "does", "for", "from",
        "has", "have", "how", "i", "in", "is", "it", "its", "many", "me", "my", "need", "not", "of", "on", "or", "other",
        "same", "take", "than", "that", "the", "their", "them", "then", "there", "these", "they", "this", "to", "what",
        "when", "where", "which", "who", "why", "with", "would", "you", "your", "both", "each", "first", "before", "after",
        "about", "also", "all", "more", "most", "one", "two", "three", "list", "give", "tell", "taught", "offered", "require",
        "requires", "required", "prerequisite", "prerequisites", "university", "level", "term", "terms", "year", "student",
        "students", "department", "departments", "topic", "topics", "covers", "cover", "teach", "teaches", "class", "classes",
    };

    public Task<GraphRetrieval> RetrieveAsync(string question, string? site, int topK, CancellationToken ct) =>
        RetrieveAsync(question, site, topK, links: true, ct);

    /// <param name="question">The question.</param>
    /// <param name="site">Only this catalog, or null for all three.</param>
    /// <param name="topK">How many chunks to return.</param>
    /// <param name="links">Walk the link edges too (the default); false measures the graph without them.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<GraphRetrieval> RetrieveAsync(string question, string? site, int topK, bool links, CancellationToken ct)
    {
        var warnings = new List<string>();
        var institution = site is null ? null : Ontology.Default.InstitutionForSite(site)?.Key;
        if (site is not null && institution is null)
        {
            warnings.Add($"The site '{site}' is not in the knowledge graph (graph mode covers the three course catalogs).");
            return new GraphRetrieval([], [], [], [], [], warnings);
        }

        var seeds = await FindSeedsAsync(question, institution, ct);
        if (seeds.All(s => s.Type == "Institution"))
        {
            // Only an institution named ("at Toronto"): it is the scope, not the subject; a walk from it
            // reaches arbitrary departments. Search within it instead (M15: a course that was not crawled).
            var scoped = site ?? (seeds.Count == 1 ? Ontology.Default.Institutions[seeds[0].Key].Site : null);
            var found = await SeedsFromSearchAsync(question, scoped, ct);
            if (found.Count > 0)
            {
                seeds = found;
                warnings.Add("The question names no course, department or topic of the graph; the walk starts from the courses on the best-matching pages.");
            }
        }

        if (seeds.Count == 0)
        {
            return new GraphRetrieval([], [], [], [], [], warnings);
        }

        // Step 2: walk from every seed and merge the subgraphs (a node keeps its smallest depth).
        var nodes = new Dictionary<string, GraphNodeView>(StringComparer.Ordinal);
        var edges = new Dictionary<long, GraphEdgeView>();
        var relations = links ? CourseRelationsAndLinks : CourseRelations;
        foreach (var seed in seeds)
        {
            var course = await graph.NeighborsAsync(seed.Key, 2, relations, "both", 40, ct);
            var around = await graph.NeighborsAsync(seed.Key, 1, links ? null : AllButLinks, "both", 25, ct);
            foreach (var part in new[] { course, around }.OfType<Subgraph>())
            {
                foreach (var n in part.Nodes)
                {
                    if (!nodes.TryGetValue(n.Key, out var known) || n.Depth < known.Depth)
                    {
                        nodes[n.Key] = n;
                    }
                }

                foreach (var e in part.Edges)
                {
                    edges.TryAdd(e.Id, e);
                }
            }
        }

        // Step 3: facts nearest the seeds first; course relations before structure; among those, the
        // course whose title shares words with the question, a stated relation before a bare link, and
        // a link the seed's page makes before a link to it.
        var seedKeys = seeds.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        var asked = Words(question).Where(w => !StopWords.Contains(w)).ToHashSet(StringComparer.Ordinal);
        string Far(GraphEdgeView e) => nodes[e.From].Depth > nodes[e.To].Depth ? e.From : e.To;
        var ranked = edges.Values
            .OrderBy(e => Math.Min(nodes[e.From].Depth, nodes[e.To].Depth))
            .ThenBy(e => relations.Contains(e.Type) ? 0 : 1)
            .ThenByDescending(e => Words(nodes[Far(e)].Name).Distinct().Count(asked.Contains))
            .ThenBy(e => e.Type == LinkEdges.Type ? 1 : 0)
            .ThenBy(e => e.Type == LinkEdges.Type && seedKeys.Contains(e.To) ? 1 : 0)
            .ThenBy(e => e.Id)
            .Take(MaxFacts)
            .ToList();

        // Chunks: the seeds' own records; the rest of the pages of the courses the question names (a long
        // page is several chunks, and its record points at one of them); then, fact by fact, the own record of the course the fact
        // reaches and the fact's evidence. The second step of a chain needs the reached course's page.
        var reached = ranked.Where(e => relations.Contains(e.Type)).Select(Far)
            .Where(k => !seedKeys.Contains(k) && nodes[k].Type == "Course" && nodes[k].Crawled).Distinct().ToList();
        var own = await OwnChunksAsync([.. seedKeys, .. reached], ct);
        var records = seeds.SelectMany(s => own.GetValueOrDefault(s.Key, []).Take(2)).ToList();
        var named = seeds.Where(s => s.Type == "Course" && s.How == "name").SelectMany(s => own.GetValueOrDefault(s.Key, []).Take(1)).ToList();
        var order = records.Concat(await RestOfPagesAsync(named, ct))
            .Concat(ranked.SelectMany(e => (relations.Contains(e.Type) && own.TryGetValue(Far(e), out var reachedOwn) ? reachedOwn.Take(1) : [])
                .Concat(e.Evidence.Select(v => v.ChunkId).OfType<long>())));
        var chunkIds = new List<long>();
        foreach (var id in order)
        {
            if (chunkIds.Count < topK && !chunkIds.Contains(id))
            {
                chunkIds.Add(id);
            }
        }

        var chunks = await ChunksAsync(chunkIds, ct);
        var sourceOf = chunks.Select((c, i) => (c.ChunkId, Number: i + 1)).ToDictionary(x => x.ChunkId, x => x.Number);
        var facts = ranked.Select((e, i) => new GraphFactLine(
            i + 1, e.Id, Describe(e, nodes),
            [.. e.Evidence.Select(v => v.ChunkId is { } c && sourceOf.TryGetValue(c, out var n) ? n : 0).Where(n => n > 0).Distinct().Order()]))
            .ToList();

        return new GraphRetrieval(
            seeds,
            [.. nodes.Values.OrderBy(n => n.Depth).ThenBy(n => n.Key, StringComparer.Ordinal)],
            ranked,
            facts,
            chunks,
            warnings);
    }

    /// <summary>Step 1: runs of 1-6 words of the question that are a node's alias; longest matches first.</summary>
    public async Task<List<GraphSeed>> FindSeedsAsync(string question, string? institution, CancellationToken ct)
    {
        var words = Words(question);
        var candidates = new Dictionary<string, (int Start, int Length)>(StringComparer.Ordinal);
        for (var length = Math.Min(6, words.Count); length >= 1; length--)
        {
            for (var start = 0; start + length <= words.Count; start++)
            {
                var phrase = string.Join(' ', words.Skip(start).Take(length));
                if (length == 1 && (phrase.Length < 2 || StopWords.Contains(phrase)))
                {
                    continue;
                }

                candidates.TryAdd(phrase, (start, length));

                // "CSC311" names CSC311H1 or CSC311Y1: Toronto codes without their weight and campus.
                if (length == 1 && TorontoStem().IsMatch(phrase))
                {
                    candidates.TryAdd(phrase + "h1", (start, length));
                    candidates.TryAdd(phrase + "y1", (start, length));
                }
            }
        }

        if (candidates.Count == 0)
        {
            return [];
        }

        var names = candidates.Keys.ToArray();
        var matches = await db.GraphAliases.AsNoTracking()
            .Where(a => names.Contains(a.Normalized))
            .Join(db.GraphNodes, a => a.NodeKey, n => n.Key, (a, n) => new { a.Normalized, n.Key, n.Type, n.Institution, n.Name, n.Pages })
            .ToListAsync(ct);

        // An institution named in the question ("at Toronto") scopes the other matches to it.
        var named = matches.Where(m => m.Type == "Institution").Select(m => m.Key).Distinct().ToList();
        var scope = institution is not null ? [institution] : named;
        var found = matches.Where(m => m.Type != "Institution" && (scope.Count == 0 || m.Institution is null || scope.Contains(m.Institution)))
            .GroupBy(m => m.Normalized)
            .Select(g => (Phrase: g.Key, Span: candidates[g.Key], Nodes: g
                .OrderBy(m => m.Type == "Course" ? 0 : 1).ThenByDescending(m => m.Pages).ThenBy(m => m.Key, StringComparer.Ordinal)
                .Take(MaxNodesPerName).ToList()))
            .OrderByDescending(x => x.Span.Length).ThenBy(x => x.Span.Start)
            .ToList();

        var used = new bool[words.Count];
        var seeds = new List<GraphSeed>();
        foreach (var (phrase, span, list) in found)
        {
            if (Enumerable.Range(span.Start, span.Length).Any(i => used[i]))
            {
                continue; // a word already part of a longer match
            }

            Array.Fill(used, true, span.Start, span.Length);
            seeds.AddRange(list.Where(m => seeds.All(s => s.Key != m.Key))
                .Select(m => new GraphSeed(m.Key, m.Type, m.Name, string.Join(' ', words.Skip(span.Start).Take(span.Length)), "name")));
        }

        if (seeds.Count == 0 && named.Count > 0 && institution is null)
        {
            seeds.AddRange(matches.Where(m => m.Type == "Institution").DistinctBy(m => m.Key)
                .Select(m => new GraphSeed(m.Key, m.Type, m.Name, m.Normalized, "name")));
        }

        return [.. seeds.Take(MaxSeeds)];
    }

    /// <summary>No entity named: the course records on the best chunks hybrid search finds.</summary>
    private async Task<List<GraphSeed>> SeedsFromSearchAsync(string question, string? site, CancellationToken ct)
    {
        var found = await search.SearchAsync(new HybridQuery(question, site, GraphExtractor.SmallSetting, 8), ct);
        var ids = found.Items.Select(h => h.ChunkId).ToArray();
        var courses = await db.ExtractedFacts.AsNoTracking()
            .Where(f => f.IsCurrent && f.Kind == GraphFact.Node && f.Type == "Course" && f.ChunkId != null && ids.Contains(f.ChunkId.Value))
            .Select(f => new { f.FromKey, ChunkId = f.ChunkId!.Value })
            .ToListAsync(ct);
        var keys = ids.SelectMany(id => courses.Where(c => c.ChunkId == id).Select(c => c.FromKey)).Distinct().Take(3).ToArray();
        var nodes = await db.GraphNodes.AsNoTracking().Where(n => keys.Contains(n.Key)).ToDictionaryAsync(n => n.Key, ct);
        return [.. keys.Where(nodes.ContainsKey).Select(k => new GraphSeed(k, nodes[k].Type, nodes[k].Name, string.Empty, "search"))];
    }

    /// <summary>The chunks that hold courses' own records (title, description, requirements), by course.</summary>
    private async Task<Dictionary<string, List<long>>> OwnChunksAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        var rows = await db.ExtractedFacts.AsNoTracking()
            .Where(f => f.IsCurrent && f.Kind == GraphFact.Node && f.Type == "Course" && keys.Contains(f.FromKey) && f.ChunkId != null)
            .OrderBy(f => f.Id)
            .Select(f => new { f.FromKey, f.ChunkId })
            .ToListAsync(ct);
        return rows.GroupBy(r => r.FromKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(r => r.ChunkId!.Value).Distinct().ToList(), StringComparer.Ordinal);
    }

    /// <summary>
    /// The other chunks of these records' pages, in page order, when the page is about one course (a
    /// Toronto or MIT course page). A page of many courses (a CSU subject) already has one chunk per course.
    /// </summary>
    private async Task<List<long>> RestOfPagesAsync(List<long> recordChunks, CancellationToken ct)
    {
        var pages = await db.Chunks.AsNoTracking().Where(c => recordChunks.Contains(c.Id)).Select(c => new { c.Id, c.DocumentId }).ToListAsync(ct);
        var ids = pages.Select(p => p.DocumentId).Distinct().ToList();
        var oneCourse = await db.ExtractedFacts.AsNoTracking()
            .Where(f => f.IsCurrent && f.Kind == GraphFact.Node && f.Type == "Course" && ids.Contains(f.DocumentId))
            .GroupBy(f => f.DocumentId)
            .Where(g => g.Select(f => f.FromKey).Distinct().Count() == 1)
            .Select(g => g.Key)
            .ToListAsync(ct);
        var rest = await db.Chunks.AsNoTracking()
            .Where(c => oneCourse.Contains(c.DocumentId) && c.IsCurrent && c.Setting == GraphExtractor.SmallSetting && !recordChunks.Contains(c.Id))
            .OrderBy(c => c.Ordinal)
            .Select(c => new { c.Id, c.DocumentId })
            .ToListAsync(ct);
        return [.. recordChunks.Select(r => pages.FirstOrDefault(p => p.Id == r)?.DocumentId).Distinct()
            .SelectMany(d => rest.Where(c => c.DocumentId == d).Take(MaxChunksPerPage - 1).Select(c => c.Id))];
    }

    private async Task<List<HybridHit>> ChunksAsync(List<long> ids, CancellationToken ct)
    {
        var rows = await db.Chunks.AsNoTracking()
            .Where(c => ids.Contains(c.Id) && c.IsCurrent)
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

        // The order of the graph is kept; the score only says it (first is best).
        return [.. ids.Where(rows.ContainsKey).Select((id, i) =>
        {
            var c = rows[id];
            return new HybridHit(c.Id, c.DocumentId, c.DocumentVersion, c.Url, c.SiteKey, c.Title, c.HeadingPath, c.Ordinal, c.Text,
                1.0 / (i + 1), null, null, null, null);
        })];
    }

    /// <summary>A fact in words: "CS 445 Introduction to Machine Learning REQUIRES CS 165 CS2--Data Structures (prerequisite, option group 1, minimum grade C)".</summary>
    public static string Describe(GraphEdgeView edge, IReadOnlyDictionary<string, GraphNodeView> nodes)
    {
        string Name(string key) => nodes.TryGetValue(key, out var n) ? n.Name + (n.Crawled ? string.Empty : " (page not crawled)") : key;
        var details = new List<string>();
        if (edge.Type == "REQUIRES")
        {
            var p = edge.Properties;
            if (Text(p, "kind") is { } kind)
            {
                details.Add(kind);
            }

            if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("group", out var g) && g.ValueKind == JsonValueKind.Number)
            {
                details.Add(string.Create(CultureInfo.InvariantCulture, $"option group {g.GetInt32()}: courses in one group are alternatives, every group is needed"));
            }

            if (Text(p, "minGrade") is { Length: > 0 } grade)
            {
                details.Add($"minimum grade {grade}");
            }

            if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("concurrent", out var c) && c.ValueKind == JsonValueKind.True)
            {
                details.Add("may be taken at the same time");
            }
        }

        if (edge.Type == LinkEdges.Type)
        {
            details.Add("the first course's page links the second; the link alone does not say why");
        }

        var suffix = details.Count == 0 ? string.Empty : $" ({string.Join("; ", details)})";
        return $"{Name(edge.From)} {edge.Type} {Name(edge.To)}{suffix}";
    }

    private static string? Text(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>The question's words, normalized like aliases; punctuation around a word is dropped ("6.036?" is "6.036").</summary>
    public static List<string> Words(string question) =>
        [.. GraphQueries.NormalizeName(question).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Trim('?', '!', ',', ';', ':', '(', ')', '"', '\'', '.'))
            .Select(w => w.EndsWith("'s", StringComparison.Ordinal) ? w[..^2] : w)
            .Where(w => w.Length > 0)];

    [GeneratedRegex("^[a-z]{3}[a-d0-9][0-9]{2}$")]
    private static partial Regex TorontoStem();
}
