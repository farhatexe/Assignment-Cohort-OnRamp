using System.Text.Json;
using System.Text.RegularExpressions;

namespace Scraper.Core.Graph;

/// <summary>An extracted item that was not accepted, with the reason (logged and stored for audit).</summary>
public sealed record Rejection(string Item, string Reason);

/// <param name="Parsed">False when the output was not a JSON object at all: nothing of it is used.</param>
public sealed record ExtractionResult(bool Parsed, IReadOnlyList<GraphFact> Facts, IReadOnlyList<Rejection> Rejected, string? Error);

/// <summary>
/// Checks the extraction model's output for one course record against the ontology
/// (graph/ontology.md, "Validation"). Every edge starts at the record's own course, so the model
/// never chooses a source; it only names targets, and each one must pass:
/// a known relation, declared properties with allowed values, a code matching the institution's
/// pattern, a topic on the closed list, a supporting span found in the record, no self-loop.
/// </summary>
public static partial class ExtractionValidator
{
    /// <summary>The output's arrays and the edge type each one produces. Nothing else is accepted.</summary>
    public static readonly IReadOnlyDictionary<string, string> Relations = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["requires"] = "REQUIRES",
        ["excludes"] = "EXCLUDES",
        ["crossListed"] = "CROSS_LISTED_AS",
        ["replaces"] = "REPLACES",
        ["topics"] = "COVERS",
    };

    private const int MaxGroup = 20;
    private const int MaxGradeLength = 12;

    /// <summary>The JSON schema the model must answer with (structured output). The validator still checks everything.</summary>
    public static readonly JsonElement Schema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "requires": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "course": { "type": "string" },
                  "kind": { "type": "string", "enum": ["prerequisite", "corequisite", "recommended"] },
                  "group": { "type": "integer" },
                  "minGrade": { "type": "string" },
                  "concurrent": { "type": "boolean" },
                  "span": { "type": "string" }
                },
                "required": ["course", "kind", "group", "minGrade", "concurrent", "span"],
                "additionalProperties": false
              }
            },
            "excludes": { "$ref": "#/$defs/link" },
            "crossListed": { "$ref": "#/$defs/link" },
            "replaces": { "$ref": "#/$defs/link" },
            "topics": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": { "topic": { "type": "string" }, "span": { "type": "string" } },
                "required": ["topic", "span"],
                "additionalProperties": false
              }
            }
          },
          "required": ["requires", "excludes", "crossListed", "replaces", "topics"],
          "additionalProperties": false,
          "$defs": {
            "link": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": { "course": { "type": "string" }, "span": { "type": "string" } },
                "required": ["course", "span"],
                "additionalProperties": false
              }
            }
          }
        }
        """).RootElement.Clone();

    public static ExtractionResult Validate(string output, CourseRecord record, Ontology ontology)
    {
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(output);
            root = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return new ExtractionResult(false, [], [], $"Not valid JSON: {ex.Message}");
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return new ExtractionResult(false, [], [], $"Expected a JSON object, got {root.ValueKind}");
        }

        var text = Normalize(record.Text);
        var facts = new List<GraphFact>();
        var rejected = new List<Rejection>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var relation in root.EnumerateObject())
        {
            if (!Relations.TryGetValue(relation.Name, out var type))
            {
                rejected.Add(new Rejection(Short(relation.Value), $"'{relation.Name}' is not a relation of the ontology"));
                continue;
            }

            if (relation.Value.ValueKind != JsonValueKind.Array)
            {
                rejected.Add(new Rejection(Short(relation.Value), $"'{relation.Name}' must be an array"));
                continue;
            }

            foreach (var item in relation.Value.EnumerateArray())
            {
                var (fact, reason) = Check(type, item, record, ontology, text);
                if (fact is null)
                {
                    rejected.Add(new Rejection(Short(item), reason!));
                }
                else if (seen.Add(fact.Identity + "|" + JsonSerializer.Serialize(fact.Properties)))
                {
                    facts.Add(fact);
                }
            }
        }

        return new ExtractionResult(true, facts, rejected, null);
    }

    private static (GraphFact? Fact, string? Reason) Check(string type, JsonElement item, CourseRecord record, Ontology ontology, string text)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return (null, "an item must be an object");
        }

        var allowed = type switch
        {
            "REQUIRES" => new[] { "course", "kind", "group", "minGrade", "concurrent", "span" },
            "COVERS" => ["topic", "span"],
            _ => ["course", "span"],
        };
        var extra = item.EnumerateObject().Select(p => p.Name).FirstOrDefault(n => !allowed.Contains(n, StringComparer.Ordinal));
        if (extra is not null)
        {
            return (null, $"property '{extra}' is not declared for {type}");
        }

        if (String(item, "span") is not { Length: >= 3 } span)
        {
            return (null, "no supporting span");
        }

        if (!text.Contains(Normalize(span), StringComparison.Ordinal))
        {
            return (null, "the span is not in the record");
        }

        if (type == "COVERS")
        {
            var name = String(item, "topic") ?? string.Empty;
            return ontology.MatchTopic(name) is { } topic
                ? (new GraphFact(GraphFact.Edge, type, record.Key, Ontology.TopicKey(topic), new Dictionary<string, object?>(), span, GraphFact.Model), null)
                : (null, $"topic '{name}' is not on the closed list");
        }

        var raw = String(item, "course") ?? string.Empty;
        var code = ontology.NormalizeCode(record.Institution, raw);
        if (code is null)
        {
            return (null, $"'{raw}' does not match the {record.Institution} code pattern");
        }

        if (code == record.Code)
        {
            return (null, "an edge from a course to itself");
        }

        var properties = new Dictionary<string, object?>();
        if (type == "REQUIRES")
        {
            var kind = String(item, "kind");
            if (kind is null || !ontology.EdgeTypes[type].Properties["kind"].Enum.Contains(kind, StringComparer.Ordinal))
            {
                return (null, $"kind '{kind}' is not one of {string.Join(", ", ontology.EdgeTypes[type].Properties["kind"].Enum)}");
            }

            if (!item.TryGetProperty("group", out var g) || g.ValueKind != JsonValueKind.Number || !g.TryGetInt32(out var group) || group is < 1 or > MaxGroup)
            {
                return (null, $"group must be a whole number from 1 to {MaxGroup}");
            }

            var grade = String(item, "minGrade")?.Trim() ?? string.Empty;
            if (grade.Length > MaxGradeLength)
            {
                return (null, "minGrade is too long to be a grade");
            }

            var concurrent = item.TryGetProperty("concurrent", out var c) && c.ValueKind == JsonValueKind.True;
            properties["kind"] = kind;
            properties["group"] = group;
            properties["minGrade"] = grade.Length == 0 ? null : grade;
            properties["concurrent"] = concurrent;
        }

        return (new GraphFact(GraphFact.Edge, type, record.Key, Ontology.CourseKey(record.Institution, code), properties, span, GraphFact.Model), null);
    }

    private static string? String(JsonElement item, string name) =>
        item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Short(JsonElement value)
    {
        var s = value.GetRawText();
        return s.Length > 300 ? s[..300] + "…" : s;
    }

    /// <summary>Case, spacing, invisible characters and typographic quotes and dashes do not matter when finding a span.</summary>
    public static string Normalize(string text)
    {
        var s = Invisible().Replace(text, string.Empty).ToLowerInvariant()
            .Replace('\u2018', '\'').Replace('\u2019', '\'').Replace('\u201C', '"').Replace('\u201D', '"')
            .Replace('\u2013', '-').Replace('\u2014', '-').Replace('\u00A0', ' ');
        return Whitespace().Replace(s, " ").Trim().TrimEnd('.', ',', ';', ':');
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"[\u200B-\u200D\uFEFF\u00AD]")]
    private static partial Regex Invisible();
}
