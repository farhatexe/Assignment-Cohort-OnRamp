using System.Text.Json;
using System.Text.RegularExpressions;

namespace Scraper.Core.Graph;

/// <summary>One institution of the ontology: the site it was crawled from, its course-code pattern and the short names questions use.</summary>
public sealed record InstitutionDef(string Key, string Name, string Site, Regex CodePattern, IReadOnlyList<string> Aliases);

/// <summary>A declared property of an edge type: its JSON type and, for strings, the allowed values.</summary>
public sealed record PropertyDef(string Type, IReadOnlyList<string> Enum);

/// <summary>An edge type: allowed end types, whether the LLM may produce it, and its properties.</summary>
public sealed record EdgeTypeDef(string Name, string From, string To, bool Llm, bool Symmetric, IReadOnlyDictionary<string, PropertyDef> Properties);

/// <summary>
/// The fixed ontology of the course-catalog graph (graph/ontology.json, documented in graph/ontology.md).
/// Extraction may only produce these types; codes must match their institution's pattern and
/// topics must be on the closed list.
/// </summary>
public sealed partial class Ontology
{
    private static readonly Lazy<Ontology> Embedded = new(() =>
    {
        using var stream = typeof(Ontology).Assembly.GetManifestResourceStream("ontology.json")
            ?? throw new InvalidOperationException("ontology.json is not embedded in Scraper.Core");
        return Load(stream);
    });

    private readonly Dictionary<string, string> _topicsByKey;

    private Ontology(
        string version,
        IReadOnlyDictionary<string, InstitutionDef> institutions,
        IReadOnlySet<string> nodeTypes,
        IReadOnlyDictionary<string, EdgeTypeDef> edgeTypes,
        IReadOnlyList<string> topics)
    {
        Version = version;
        Institutions = institutions;
        NodeTypes = nodeTypes;
        EdgeTypes = edgeTypes;
        Topics = topics;
        _topicsByKey = topics.ToDictionary(TopicKey, t => t, StringComparer.Ordinal);
    }

    /// <summary>The ontology in graph/ontology.json, embedded at build time.</summary>
    public static Ontology Default => Embedded.Value;

    public string Version { get; }

    public IReadOnlyDictionary<string, InstitutionDef> Institutions { get; }

    public IReadOnlySet<string> NodeTypes { get; }

    public IReadOnlyDictionary<string, EdgeTypeDef> EdgeTypes { get; }

    /// <summary>The closed topic list.</summary>
    public IReadOnlyList<string> Topics { get; }

    public static Ontology Load(Stream json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var institutions = root.GetProperty("institutions").EnumerateObject().ToDictionary(
            p => p.Name,
            p => new InstitutionDef(
                p.Name,
                p.Value.GetProperty("name").GetString()!,
                p.Value.GetProperty("site").GetString()!,
                new Regex(p.Value.GetProperty("codePattern").GetString()!, RegexOptions.CultureInvariant),
                p.Value.TryGetProperty("aliases", out var a) ? [.. a.EnumerateArray().Select(x => x.GetString()!)] : []),
            StringComparer.Ordinal);
        var nodeTypes = root.GetProperty("nodeTypes").EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var edgeTypes = root.GetProperty("edgeTypes").EnumerateObject().ToDictionary(
            p => p.Name,
            p => new EdgeTypeDef(
                p.Name,
                p.Value.GetProperty("from").GetString()!,
                p.Value.GetProperty("to").GetString()!,
                p.Value.GetProperty("llm").GetBoolean(),
                p.Value.TryGetProperty("symmetric", out var s) && s.GetBoolean(),
                p.Value.GetProperty("properties").EnumerateObject().ToDictionary(
                    q => q.Name,
                    q => new PropertyDef(
                        q.Value.TryGetProperty("type", out var t) ? t.GetString()! : "string",
                        q.Value.TryGetProperty("enum", out var e) ? [.. e.EnumerateArray().Select(x => x.GetString()!)] : []),
                    StringComparer.Ordinal)),
            StringComparer.Ordinal);
        var topics = root.GetProperty("topics").EnumerateArray().Select(t => t.GetString()!).ToList();
        return new Ontology(root.GetProperty("version").ToString(), institutions, nodeTypes, edgeTypes, topics);
    }

    /// <summary>The institution crawled from a site, or null for sites outside the graph (the test site).</summary>
    public InstitutionDef? InstitutionForSite(string siteKey) =>
        Institutions.Values.FirstOrDefault(i => string.Equals(i.Site, siteKey, StringComparison.Ordinal));

    /// <summary>
    /// The normalized form of a course code written on a page, or null when it does not match the
    /// institution's pattern (graph/ontology.md, "Identity and normalization"):
    /// CSU "cs320", "CS-320" → "CS 320"; Toronto "csc 311 h1" → "CSC311H1"; MIT "18.650 (formerly 18.443)" → "18.650".
    /// </summary>
    public string? NormalizeCode(string institution, string raw)
    {
        if (!Institutions.TryGetValue(institution, out var def))
        {
            return null;
        }

        var code = Invisible().Replace(raw, string.Empty).Trim().ToUpperInvariant();
        code = institution switch
        {
            "csu" => CsuCode().Match(code) is { Success: true } m ? $"{m.Groups[1].Value} {m.Groups[2].Value}" : code,
            "uoft" => Whitespace().Replace(code, string.Empty),
            "mit" => BracketNote().Replace(code, string.Empty).Trim(),
            _ => code,
        };
        return def.CodePattern.IsMatch(code) ? code : null;
    }

    /// <summary>The node key of a course: "csu:CS 445"; MIT adds the term: "mit:18.06:spring-2010".</summary>
    public static string CourseKey(string institution, string code, string? term = null) =>
        term is { Length: > 0 } ? $"{institution}:{code}:{Slug(term)}" : $"{institution}:{code}";

    /// <summary>The canonical topic for a name (ignoring case and spacing), or null when it is not on the closed list.</summary>
    public string? MatchTopic(string name) => _topicsByKey.GetValueOrDefault(TopicKey(name));

    /// <summary>
    /// Splits a flattened topic line against the closed list, longest match first:
    /// "Mathematics Linear Algebra" → Mathematics, Linear Algebra. Words that start no topic are skipped.
    /// </summary>
    public IReadOnlyList<string> SplitTopics(string line)
    {
        var words = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var found = new List<string>();
        for (var i = 0; i < words.Length;)
        {
            string? match = null;
            var length = 0;
            for (var n = Math.Min(6, words.Length - i); n >= 1 && match is null; n--)
            {
                match = MatchTopic(string.Join(' ', words, i, n));
                length = n;
            }

            if (match is null)
            {
                i++;
                continue;
            }

            if (!found.Contains(match, StringComparer.Ordinal))
            {
                found.Add(match);
            }

            i += length;
        }

        return found;
    }

    /// <summary>Lower case, one space between words: the key of a Topic node.</summary>
    public static string TopicKey(string name) => Whitespace().Replace(name.Trim(), " ").ToLowerInvariant();

    /// <summary>Lower case, letters and digits joined by hyphens: "Spring 2010" → "spring-2010".</summary>
    public static string Slug(string text) => NonWord().Replace(text.Trim().ToLowerInvariant(), "-").Trim('-');

    [GeneratedRegex(@"^([A-Z]{1,4})[\s-]*(\d{3}[A-Z0-9]{0,2})$")]
    private static partial Regex CsuCode();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\s*\(.*\)\s*$")]
    private static partial Regex BracketNote();

    [GeneratedRegex(@"[\u200B-\u200D\uFEFF\u00AD]")]
    private static partial Regex Invisible();

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NonWord();
}
