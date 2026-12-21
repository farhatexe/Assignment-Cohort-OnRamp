namespace Scraper.Core.Graph;

/// <summary>
/// One node or edge as found on a page, before entity resolution (M10) builds the graph from them.
/// <see cref="Span"/> is the supporting text: the words of the page that state the fact.
/// </summary>
/// <param name="Kind"><see cref="Node"/> or <see cref="Edge"/>.</param>
/// <param name="Type">An ontology type: "Course", "REQUIRES", ...</param>
/// <param name="From">The node's key, or the edge's source key.</param>
/// <param name="To">The edge's target key; null for a node.</param>
/// <param name="Source"><see cref="Rules"/> (page structure and selector fields) or <see cref="Model"/> (the extraction model).</param>
public sealed record GraphFact(
    string Kind,
    string Type,
    string From,
    string? To,
    IReadOnlyDictionary<string, object?> Properties,
    string? Span,
    string Source)
{
    public const string Node = "Node";
    public const string Edge = "Edge";
    public const string Rules = "rules";
    public const string Model = "model";

    /// <summary>What makes two facts the same fact (for de-duplication and model comparison).</summary>
    public string Identity => $"{Kind}|{Type}|{From}|{To}";
}

/// <summary>Facts known without a model, from the course record alone (spec 7.2: selector fields are reused).</summary>
public static class RuleFacts
{
    public static IReadOnlyList<GraphFact> For(CourseRecord record, Ontology ontology, string url)
    {
        var facts = new List<GraphFact>();
        var institution = ontology.Institutions[record.Institution];

        void Node(string type, string key, Dictionary<string, object?> properties, string? span) =>
            facts.Add(new GraphFact(GraphFact.Node, type, key, null, properties, span, GraphFact.Rules));

        void Edge(string type, string from, string to, string? span) =>
            facts.Add(new GraphFact(GraphFact.Edge, type, from, to, new Dictionary<string, object?>(), span, GraphFact.Rules));

        Node("Institution", institution.Key, new() { ["name"] = institution.Name }, null);
        if (record.DepartmentKey is not null)
        {
            Node("Department", record.DepartmentKey, new() { ["name"] = record.DepartmentName, ["code"] = record.DepartmentCode }, null);
            Edge("PART_OF", record.DepartmentKey, institution.Key, null);
        }

        var course = new Dictionary<string, object?>
        {
            ["code"] = record.Code,
            ["title"] = record.Title,
            ["url"] = url,
            ["crawled"] = true,
        };
        AddIfSet(course, "credits", record.Credits);
        AddIfSet(course, "hours", record.Hours);
        AddIfSet(course, "term", record.Term);
        AddIfSet(course, "level", record.Level);
        if (record.TermsOffered.Count > 0)
        {
            course["termsOffered"] = record.TermsOffered;
        }

        Node("Course", record.Key, course, record.Header);
        if (record.DepartmentKey is not null)
        {
            Edge("IN_DEPARTMENT", record.Key, record.DepartmentKey, record.Header);
        }

        foreach (var (topic, line) in record.PageTopics)
        {
            Node("Topic", Ontology.TopicKey(topic), new() { ["name"] = topic }, null);
            Edge("COVERS", record.Key, Ontology.TopicKey(topic), line);
        }

        foreach (var (code, span) in record.PreviousCodes)
        {
            // The old number gets no node here: a target without a record of its own becomes a
            // stub (crawled: false) when the graph is built, whichever source named it.
            Edge("REPLACES", record.Key, Ontology.CourseKey(record.Institution, code), span);
        }

        foreach (var (number, name, span) in record.Breadth)
        {
            var key = $"{record.Institution}:{number}";
            Node("BreadthCategory", key, new() { ["name"] = name, ["number"] = number }, span);
            Edge("COUNTS_FOR", record.Key, key, span);
        }

        return facts;
    }

    private static void AddIfSet(Dictionary<string, object?> properties, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            properties[name] = value.Trim();
        }
    }
}
