using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Scraper.Core.Graph;

/// <summary>One stored fact as the resolver reads it (an <c>ExtractedFacts</c> row, or a fact built in a test).</summary>
public sealed record ResolverFact(
    long Id, string Kind, string Type, string From, string? To, IReadOnlyDictionary<string, object?> Properties, string? Span, string Source, string Url, long? ChunkId = null);

/// <summary>One entity of the graph after resolution: every fact about it, from every page, in one node.</summary>
public sealed class ResolvedNode(string key, string type)
{
    public string Key { get; } = key;

    public string Type { get; } = type;

    /// <summary>The institution key ("csu", "uoft", "mit"); null for topics.</summary>
    public string? Institution { get; init; }

    public string Name { get; set; } = key;

    public Dictionary<string, object?> Properties { get; } = new(StringComparer.Ordinal);

    /// <summary>Every name and written form of the node (questions are matched against them).</summary>
    public SortedSet<string> Aliases { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>False for a course only named by other pages (its own page was not crawled).</summary>
    public bool Crawled { get; set; } = true;

    /// <summary>The facts the node was made from.</summary>
    public List<long> Evidence { get; } = [];

    /// <summary>Pages that state the node or point at it.</summary>
    public SortedSet<string> Pages { get; } = new(StringComparer.Ordinal);

    /// <summary>Written forms that are not one of the node's own names (for example "CS165" for "CS 165").</summary>
    public SortedSet<string> WrittenForms { get; } = new(StringComparer.Ordinal);

    public List<string> Spans { get; } = [];

    /// <summary>Properties two sources gave different values for: the first (the node's own page) is kept.</summary>
    public List<string> Conflicts { get; } = [];
}

/// <summary>One edge after resolution; the same edge stated by several pages is one edge with several pieces of evidence.</summary>
public sealed class ResolvedEdge(string type, string from, string to, IReadOnlyDictionary<string, object?> properties)
{
    public string Type { get; } = type;

    public string From { get; } = from;

    public string To { get; } = to;

    public IReadOnlyDictionary<string, object?> Properties { get; } = properties;

    /// <summary>The facts (supporting text, chunk, page) that state the edge.</summary>
    public List<ResolverFact> Evidence { get; } = [];
}

/// <summary>A node made from more than one page, with the rule that joined them (for the merge check).</summary>
public sealed record Merge(string Key, string Type, string Rule, IReadOnlyList<string> Forms, IReadOnlyList<string> Pages, IReadOnlyList<string> Spans);

public sealed class GraphResolution
{
    public Dictionary<string, ResolvedNode> Nodes { get; } = new(StringComparer.Ordinal);

    public List<ResolvedEdge> Edges { get; } = [];

    public List<Merge> Merges { get; } = [];

    /// <summary>Facts that could not be used (an end of the wrong type, an unknown type), with the reason.</summary>
    public List<string> Problems { get; } = [];

    /// <summary>
    /// A fixed sample of merges for the hand check: the merge rules take turns, and within a rule the
    /// order is a hash of the key, so the sample is the same every time and is not the alphabet's start.
    /// </summary>
    public IReadOnlyList<Merge> Sample(int size) => EntityResolver.SampleMerges(Merges, size);
}

public static partial class EntityResolver
{
    /// <summary>The fixed merge sample of <see cref="GraphResolution.Sample"/>, for merges read back from the database.</summary>
    public static IReadOnlyList<Merge> SampleMerges(IEnumerable<Merge> merges, int size)
    {
        var queues = merges.GroupBy(m => m.Rule, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new Queue<Merge>(g.OrderBy(m => EntityResolver.StableHash(m.Key), StringComparer.Ordinal)))
            .ToList();
        var picked = new List<Merge>();
        while (picked.Count < size && queues.Any(q => q.Count > 0))
        {
            foreach (var q in queues.Where(q => q.Count > 0))
            {
                if (picked.Count < size)
                {
                    picked.Add(q.Dequeue());
                }
            }
        }

        return picked;
    }
}

/// <summary>
/// Entity resolution (M10, graph/ontology.md "Identity and normalization"). Facts already carry
/// normalized keys (institution + normalized code; MIT adds the term), so resolution joins facts
/// by key, never by similar names:
///
///   - node facts with the same key, from any page, become one node; the node's own page wins a
///     property conflict, and the conflict is recorded;
///   - an edge end with no node of its own becomes a stub (a course that was not crawled);
///   - every name and written form is kept as an alias ("CS165", "CS 165", the title, "Toronto");
///   - every node made from more than one page is a merge, recorded with the rule that made it.
/// </summary>
public static partial class EntityResolver
{
    public static GraphResolution Resolve(IEnumerable<ResolverFact> facts, Ontology ontology)
    {
        var result = new GraphResolution();
        var all = facts.ToList();

        // Nodes: the node's own record first (a crawled course before a mention of it).
        foreach (var fact in all.Where(f => f.Kind == GraphFact.Node)
                     .OrderBy(f => f.Type == "Course" && Bool(f.Properties, "crawled") == false ? 1 : 0)
                     .ThenBy(f => f.Id))
        {
            if (!ontology.NodeTypes.Contains(fact.Type))
            {
                result.Problems.Add($"fact {fact.Id}: '{fact.Type}' is not a node type");
                continue;
            }

            var node = Node(result, ontology, fact.From, fact.Type);
            if (node is null)
            {
                result.Problems.Add($"fact {fact.Id}: {fact.From} is already a node of another type");
                continue;
            }

            AddEvidence(node, fact);
            foreach (var (name, value) in fact.Properties)
            {
                if (IsNull(value))
                {
                    continue;
                }

                if (!node.Properties.TryGetValue(name, out var existing) || IsNull(existing))
                {
                    node.Properties[name] = value;
                }
                else if (Canonical(existing) != Canonical(value) && name is not "url" and not "crawled")
                {
                    node.Conflicts.Add($"{name}: kept {Canonical(existing)}, not {Canonical(value)} ({fact.Url})");
                }
            }

            if (fact.Type == "Course" && Bool(fact.Properties, "crawled") == true)
            {
                node.Crawled = true;
            }

            Name(node, fact);
        }

        // Edges: ends must exist with the declared types; a missing course end becomes a stub.
        var seen = new Dictionary<string, ResolvedEdge>(StringComparer.Ordinal);
        foreach (var fact in all.Where(f => f.Kind == GraphFact.Edge).OrderBy(f => f.Id))
        {
            if (!ontology.EdgeTypes.TryGetValue(fact.Type, out var def) || fact.To is null)
            {
                result.Problems.Add($"fact {fact.Id}: '{fact.Type}' is not an edge type");
                continue;
            }

            var from = End(result, ontology, fact.From, def.From);
            var to = End(result, ontology, fact.To, def.To);
            if (from is null || to is null)
            {
                result.Problems.Add($"fact {fact.Id}: {fact.Type} {fact.From} -> {fact.To} does not join a {def.From} to a {def.To}");
                continue;
            }

            if (from.Key == to.Key)
            {
                result.Problems.Add($"fact {fact.Id}: {fact.Type} from {from.Key} to itself");
                continue;
            }

            // The page that names the target is evidence for it too, with the form it was written in.
            to.Pages.Add(fact.Url);
            if (fact.Span is { Length: > 0 } span && to.Type == "Course")
            {
                foreach (var form in WrittenForms(ontology, to, span))
                {
                    to.Aliases.Add(form);
                    if (!string.Equals(form, (string?)Text(to.Properties, "code"), StringComparison.Ordinal))
                    {
                        to.WrittenForms.Add(form);
                    }
                }

                if (to.Spans.Count < 3 && !to.Spans.Contains(span, StringComparer.Ordinal))
                {
                    to.Spans.Add(span);
                }
            }

            // One edge per type, ends and properties; a symmetric edge stated both ways is one edge.
            var ends = def.Symmetric && string.CompareOrdinal(from.Key, to.Key) > 0 ? $"{to.Key}|{from.Key}" : $"{from.Key}|{to.Key}";
            var id = $"{fact.Type}|{ends}|{Canonical(fact.Properties)}";
            if (!seen.TryGetValue(id, out var edge))
            {
                edge = new ResolvedEdge(fact.Type, from.Key, to.Key, fact.Properties);
                seen[id] = edge;
                result.Edges.Add(edge);
            }

            edge.Evidence.Add(fact);
        }

        foreach (var node in result.Nodes.Values)
        {
            if (Rule(node) is { } rule)
            {
                result.Merges.Add(new Merge(
                    node.Key, node.Type, rule,
                    [.. node.WrittenForms.Concat(NamesAsWritten(node)).Distinct(StringComparer.Ordinal)],
                    [.. node.Pages], [.. node.Spans]));
            }
        }

        return result;
    }

    /// <summary>Why the pages of a node were joined; null when only one page made it (no merge).</summary>
    private static string? Rule(ResolvedNode node)
    {
        if (node.Pages.Count < 2 || node.Type is "Institution" or "Topic")
        {
            // An institution or a closed-list topic is the same node by definition, not by a decision.
            return null;
        }

        return node.Type switch
        {
            "Course" when node.Crawled && node.WrittenForms.Count > 0 => "course: other written form",
            "Course" when node.Crawled => "course: same code on another page",
            "Course" => "course: not crawled, named by several pages",
            "Department" when node.Institution == "mit" => "department: same name (MIT)",
            "Department" => "department: same subject code",
            "BreadthCategory" => "breadth: same number",
            _ => $"{node.Type}: same key",
        };
    }

    private static ResolvedNode? Node(GraphResolution result, Ontology ontology, string key, string type)
    {
        if (result.Nodes.TryGetValue(key, out var existing))
        {
            return existing.Type == type ? existing : null;
        }

        var institution = type == "Topic" ? null : key.Split(':')[0];
        var node = new ResolvedNode(key, type) { Institution = institution };
        if (type == "Institution" && ontology.Institutions.TryGetValue(key, out var def))
        {
            node.Name = def.Name;
            node.Aliases.UnionWith([key, def.Name, .. def.Aliases]);
        }

        result.Nodes[key] = node;
        return node;
    }

    /// <summary>An edge's end: the node, or a stub for a course (or topic) that has no fact of its own yet.</summary>
    private static ResolvedNode? End(GraphResolution result, Ontology ontology, string key, string type)
    {
        if (result.Nodes.TryGetValue(key, out var node))
        {
            return node.Type == type ? node : null;
        }

        // Departments, institutions and breadth categories always come from a page. A stub is made
        // only for a valid course key or a topic of the closed list.
        var parts = key.Split(':');
        var valid = type switch
        {
            "Course" => parts.Length >= 2 && ontology.NormalizeCode(parts[0], parts[1]) == parts[1],
            "Topic" => ontology.MatchTopic(key) is not null,
            _ => false,
        };
        if (!valid)
        {
            return null;
        }

        var stub = Node(result, ontology, key, type)!;
        if (type == "Course")
        {
            stub.Crawled = false;
            stub.Properties["code"] = parts[1];
            stub.Properties["crawled"] = false;
            stub.Name = parts[1];
            stub.Aliases.Add(parts[1]);
            AddCodeForms(stub, parts[1]);
        }
        else
        {
            var name = ontology.MatchTopic(key) ?? key;
            stub.Name = name;
            stub.Aliases.Add(name);
        }

        return stub;
    }

    private static void AddEvidence(ResolvedNode node, ResolverFact fact)
    {
        node.Evidence.Add(fact.Id);
        node.Pages.Add(fact.Url);
    }

    /// <summary>The node's display name and the names it can be asked by.</summary>
    private static void Name(ResolvedNode node, ResolverFact fact)
    {
        var p = fact.Properties;
        switch (node.Type)
        {
            case "Course":
                var code = Text(p, "code");
                var title = Text(p, "title");
                if (code is not null)
                {
                    node.Aliases.Add(code);
                    AddCodeForms(node, code);
                }

                if (title is not null)
                {
                    node.Aliases.Add(title);
                    node.Name = code is null ? title : $"{code} {title}";
                }

                break;
            case "Department":
            case "BreadthCategory":
            case "Topic":
                if (Text(p, "name") is { } name)
                {
                    node.Name = name;
                    node.Aliases.Add(name);
                }

                if (Text(p, "code") is { } c)
                {
                    node.Aliases.Add(c);
                }

                break;
        }
    }

    /// <summary>Forms of a code a question may use: CSU "CS 165" is also "CS165"; an MIT run is also its bare number.</summary>
    private static void AddCodeForms(ResolvedNode node, string code)
    {
        if (node.Institution == "csu")
        {
            node.Aliases.Add(code.Replace(" ", string.Empty, StringComparison.Ordinal));
        }
    }

    /// <summary>The names as written in the node's facts, for the merge record (for example both department names).</summary>
    private static IEnumerable<string> NamesAsWritten(ResolvedNode node) =>
        node.Type == "Course" ? [node.Name] : node.Aliases.Where(a => !string.Equals(a, node.Key, StringComparison.Ordinal));

    /// <summary>How the span writes the target's code, when that differs only in spacing, case or invisible characters.</summary>
    private static IEnumerable<string> WrittenForms(Ontology ontology, ResolvedNode target, string span)
    {
        var code = Text(target.Properties, "code");
        if (code is null || target.Institution is null)
        {
            yield break;
        }

        var shape = target.Institution switch
        {
            "csu" => CsuShape(),
            "uoft" => TorontoShape(),
            _ => MitShape(),
        };
        foreach (Match m in shape.Matches(span))
        {
            if (ontology.NormalizeCode(target.Institution, m.Value) == code)
            {
                yield return m.Value.Trim();
            }
        }
    }

    private static string? Text(IReadOnlyDictionary<string, object?> p, string name) => p.TryGetValue(name, out var v) ? v switch
    {
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
        _ => null,
    } : null;

    private static bool? Bool(IReadOnlyDictionary<string, object?> p, string name) => p.TryGetValue(name, out var v) ? v switch
    {
        bool b => b,
        JsonElement { ValueKind: JsonValueKind.True } => true,
        JsonElement { ValueKind: JsonValueKind.False } => false,
        _ => null,
    } : null;

    private static bool IsNull(object? value) => value is null or JsonElement { ValueKind: JsonValueKind.Null };

    /// <summary>One text for equal values, whether they came from a database row (JSON) or from code.</summary>
    public static string Canonical(object? value) => value switch
    {
        null => "null",
        IReadOnlyDictionary<string, object?> d => "{" + string.Join(",", d.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key}:{Canonical(x.Value)}")) + "}",
        JsonElement e => e.ValueKind == JsonValueKind.String ? JsonSerializer.Serialize(e.GetString()) : e.GetRawText(),
        _ => JsonSerializer.Serialize(value),
    };

    public static string StableHash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    [GeneratedRegex(@"\b[A-Za-z]{1,4}[\s-]?\d{3}[A-Za-z0-9]{0,2}\b")]
    private static partial Regex CsuShape();

    [GeneratedRegex(@"[A-Za-z]{3}\s?[A-Da-d0-9][\s\u200B]?\d{2}\s?[HYhy]\s?\d")]
    private static partial Regex TorontoShape();

    [GeneratedRegex(@"\b[A-Za-z0-9]{1,4}\.[A-Za-z0-9-]{1,8}\b")]
    private static partial Regex MitShape();
}
