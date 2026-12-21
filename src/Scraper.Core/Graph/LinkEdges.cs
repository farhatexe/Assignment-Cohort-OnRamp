namespace Scraper.Core.Graph;

/// <summary>One hyperlink of Phase 1's link table: the page it is on, where it points, and its text.</summary>
public sealed record PageLink(long Id, string SourceUrl, string TargetUrl, string Text, int Ordinal);

/// <summary>
/// Bonus C+ (M15): Phase 1's link table as extra graph edges. A course page that links another
/// course (a Toronto course page links every course its requirements and exclusions name, with the
/// course code as the link text) gives a <c>LINKS_TO</c> edge between the two courses.
///
/// The edge only says "this course's page points at that course": not why. It is free (no model
/// call) and it reaches the course a requirement names before the model has read the requirement.
///
/// Rules, so that a link is read only when its two ends are clear:
/// - the source page states exactly one course (a Toronto or MIT course page; a CSU subject page
///   lists dozens of courses and the table does not say which course block a link sits in);
/// - the link text looks like a course code (it has a digit and is short), and it names exactly one
///   course node; failing that, the target page states exactly one course;
/// - a course never links itself; the same pair twice is one edge, the first link kept.
/// </summary>
public static class LinkEdges
{
    public const string Type = "LINKS_TO";

    /// <summary>The evidence source of a link edge. Its evidence's fact id is the <c>Links</c> row id.</summary>
    public const string Source = "links";

    private const int MaxTextLength = 15;

    /// <summary>Adds the link edges to a resolved graph.</summary>
    /// <param name="graph">The graph built from the facts.</param>
    /// <param name="facts">The facts the graph was built from (they say which page states which course, and in which chunk).</param>
    /// <param name="links">Links on the pages of the catalogs, in any order.</param>
    /// <returns>The number of edges added.</returns>
    public static int Add(GraphResolution graph, IEnumerable<ResolverFact> facts, IEnumerable<PageLink> links)
    {
        var byId = facts.ToDictionary(f => f.Id);
        var stated = new Dictionary<string, List<(string Key, long? Chunk)>>(StringComparer.OrdinalIgnoreCase);
        var byAlias = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var node in graph.Nodes.Values.Where(n => n.Type == "Course"))
        {
            foreach (var id in node.Evidence)
            {
                if (byId.TryGetValue(id, out var f) && f.Kind == GraphFact.Node && f.Type == "Course")
                {
                    var onPage = stated.TryGetValue(f.Url, out var list) ? list : stated[f.Url] = [];
                    if (!onPage.Exists(c => c.Key == node.Key))
                    {
                        onPage.Add((node.Key, f.ChunkId));
                    }
                }
            }

            foreach (var alias in node.Aliases.Append(node.Key[(node.Key.IndexOf(':') + 1)..]))
            {
                var normalized = ExtractionValidator.Normalize(alias);
                (byAlias.TryGetValue(normalized, out var keys) ? keys : byAlias[normalized] = []).Add(node.Key);
            }
        }

        var edges = new Dictionary<(string From, string To), ResolvedEdge>();
        foreach (var link in links.OrderBy(l => l.SourceUrl, StringComparer.Ordinal).ThenBy(l => l.Ordinal).ThenBy(l => l.Id))
        {
            var text = link.Text.Trim();
            if (text.Length is 0 or > MaxTextLength || !text.Any(char.IsAsciiDigit)
                || !stated.TryGetValue(link.SourceUrl, out var from) || from.Count != 1)
            {
                continue;
            }

            var to = byAlias.TryGetValue(ExtractionValidator.Normalize(text), out var named) && named.Count == 1
                ? named.First()
                : stated.TryGetValue(link.TargetUrl, out var there) && there.Count == 1 ? there[0].Key : null;
            var (source, chunk) = from[0];
            if (to is null || to == source || edges.ContainsKey((source, to)))
            {
                continue;
            }

            var edge = new ResolvedEdge(Type, source, to, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["text"] = text,
                ["ordinal"] = link.Ordinal,
            });
            edge.Evidence.Add(new ResolverFact(link.Id, GraphFact.Edge, Type, source, to, edge.Properties, text, Source, link.SourceUrl, chunk));
            edges.Add((source, to), edge);
            graph.Edges.Add(edge);
            graph.Nodes[to].Pages.Add(link.SourceUrl);
        }

        return edges.Count;
    }
}
