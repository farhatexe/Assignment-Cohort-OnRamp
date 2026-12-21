using Scraper.Core.Graph;
using Xunit.Abstractions;

namespace Scraper.UnitTests.Graph;

/// <summary>Entity resolution (M10) on the structural facts of the real pages, and on small made-up cases.</summary>
public sealed class EntityResolverTests(ITestOutputHelper output)
{
    private static readonly Ontology Ontology = Ontology.Default;

    private static readonly Lazy<GraphResolution> Real = new(() =>
    {
        long id = 0;
        var facts = new[] { "csu-catalog", "uoft-artsci", "mit-ocw" }
            .SelectMany(site => Samples.Load(site).SelectMany(doc => Samples.Records(doc, site)
                .SelectMany(r => RuleFacts.For(r, Ontology, doc.Url))
                .Select(f => new ResolverFact(++id, f.Kind, f.Type, f.From, f.To, f.Properties, f.Span, f.Source, doc.Url))))
            .ToList();
        return EntityResolver.Resolve(facts, Ontology);
    });

    [Fact]
    public void The_real_pages_resolve_to_one_node_per_entity_without_problems()
    {
        var r = Real.Value;

        Assert.Empty(r.Problems);
        Assert.Equal(3, r.Nodes.Values.Count(n => n.Type == "Institution"));
        Assert.Equal(7440 + 443 + 118, r.Nodes.Values.Count(n => n.Type == "Course" && n.Crawled));
        Assert.Equal(82, Ontology.Topics.Count);
        Assert.True(r.Nodes.Values.Count(n => n.Type == "Topic") <= 82);
        Assert.All(r.Edges, e => Assert.True(r.Nodes.ContainsKey(e.From) && r.Nodes.ContainsKey(e.To)));
        output.WriteLine($"STATS nodes {r.Nodes.Count}, edges {r.Edges.Count}, merges {r.Merges.Count}: " +
            string.Join(", ", r.Merges.GroupBy(m => m.Rule).Select(g => $"{g.Key} {g.Count()}")));
    }

    [Fact]
    public void A_department_is_one_node_across_all_its_pages_with_its_names_as_aliases()
    {
        var r = Real.Value;
        var csc = r.Nodes["uoft:CSC"];
        var math = r.Nodes["mit:mathematics"];

        Assert.True(csc.Pages.Count > 10);
        Assert.Contains(r.Merges, m => m.Key == "uoft:CSC" && m.Rule == "department: same subject code");
        Assert.Contains(r.Merges, m => m.Key == "mit:mathematics" && m.Rule == "department: same name (MIT)");
        Assert.Contains("Mathematics", math.Aliases);
        Assert.Contains("Computer Science", r.Nodes["csu:CS"].Aliases);
        Assert.Contains("Toronto", r.Nodes["uoft"].Aliases);
    }

    [Fact]
    public void Runs_of_an_mit_course_stay_separate_nodes()
    {
        var runs = Real.Value.Nodes.Values.Where(n => n.Type == "Course" && n.Key.StartsWith("mit:12.491:", StringComparison.Ordinal)).ToList();

        Assert.Equal(2, runs.Count); // the organic geochemistry seminar (2005) and Biogeochemistry of Sulfur (2007)
        Assert.All(runs, n => Assert.Contains("12.491", n.Aliases)); // the bare number finds both
    }

    [Fact]
    public void A_renumbered_course_is_linked_to_its_old_number_not_merged()
    {
        var r = Real.Value;
        var edge = Assert.Single(r.Edges, e => e.Type == "REPLACES" && e.From == "uoft:CSC311H1");

        Assert.Equal("uoft:CSC411H1", edge.To);
        Assert.NotSame(r.Nodes["uoft:CSC311H1"], r.Nodes["uoft:CSC411H1"]);
    }

    [Fact]
    public void Mentions_of_a_course_join_its_record_and_keep_the_written_form()
    {
        var r = EntityResolver.Resolve(
        [
            Course(1, "csu:CS 165", "CS 165", "CS2--Data Structures", "https://a/cs"),
            Course(2, "csu:CS 445", "CS 445", "Introduction to Machine Learning", "https://a/cs"),
            Edge(3, "REQUIRES", "csu:CS 445", "csu:CS 165", "CS165 with a minimum grade of C", "https://a/cs", Requires(1)),
            Edge(4, "REQUIRES", "csu:DSCI 445", "csu:CS 165", "CS 165", "https://a/dsci", Requires(1)),
            Course(5, "csu:DSCI 445", "DSCI 445", "Data Science", "https://a/dsci"),
        ], Ontology);

        var cs165 = r.Nodes["csu:CS 165"];
        Assert.True(cs165.Crawled);
        Assert.Contains("CS165", cs165.Aliases);
        Assert.Contains("CS2--Data Structures", cs165.Aliases);
        Assert.Equal(["https://a/cs", "https://a/dsci"], cs165.Pages);
        var merge = Assert.Single(r.Merges, m => m.Key == "csu:CS 165");
        Assert.Equal("course: other written form", merge.Rule);
        Assert.Contains("CS165", merge.Forms);
    }

    [Fact]
    public void A_course_named_but_not_crawled_becomes_one_stub()
    {
        var r = EntityResolver.Resolve(
        [
            Course(1, "uoft:CSC311H1", "CSC311H1", "Introduction to Machine Learning", "https://u/csc311h1"),
            Course(2, "uoft:STA314H1", "STA314H1", "Statistical Methods", "https://u/sta314h1"),
            Edge(3, "EXCLUDES", "uoft:CSC311H1", "uoft:ECE421H1", "ECE421H1", "https://u/csc311h1"),
            Edge(4, "EXCLUDES", "uoft:STA314H1", "uoft:ECE421H1", "ECE421H1", "https://u/sta314h1"),
        ], Ontology);

        var stub = r.Nodes["uoft:ECE421H1"];
        Assert.False(stub.Crawled);
        Assert.Equal("ECE421H1", stub.Name);
        Assert.Equal("course: not crawled, named by several pages", Assert.Single(r.Merges).Rule);
    }

    [Fact]
    public void The_same_edge_from_two_pages_is_one_edge_with_two_pieces_of_evidence()
    {
        var r = EntityResolver.Resolve(
        [
            Course(1, "uoft:CSC311H1", "CSC311H1", "ML", "https://u/1"),
            Course(2, "uoft:STA314H1", "STA314H1", "Stats", "https://u/2"),
            Edge(3, "EXCLUDES", "uoft:CSC311H1", "uoft:STA314H1", "STA314H1", "https://u/1"),
            Edge(4, "EXCLUDES", "uoft:STA314H1", "uoft:CSC311H1", "CSC311H1", "https://u/2"), // symmetric: the same edge
            Edge(5, "REQUIRES", "uoft:CSC311H1", "uoft:STA314H1", "STA314H1", "https://u/1", Requires(1)),
        ], Ontology);

        var excludes = Assert.Single(r.Edges, e => e.Type == "EXCLUDES");
        Assert.Equal(2, excludes.Evidence.Count);
        Assert.Single(r.Edges, e => e.Type == "REQUIRES");
    }

    [Fact]
    public void Conflicts_are_kept_out_of_the_node_and_recorded_and_wrong_ends_are_problems()
    {
        var r = EntityResolver.Resolve(
        [
            Course(1, "csu:CS 445", "CS 445", "Introduction to Machine Learning", "https://a/cs"),
            Course(2, "csu:CS 445", "CS 445", "Machine Learning", "https://a/other"),
            Edge(3, "REQUIRES", "csu:CS 445", "artificial intelligence", "deep learning", "https://a/cs", Requires(1)),
            Edge(4, "COVERS", "csu:CS 445", "csu:CS 165", "CS 165", "https://a/cs"),
        ], Ontology);

        var node = r.Nodes["csu:CS 445"];
        Assert.Equal("Introduction to Machine Learning", node.Properties["title"]);
        Assert.Contains(node.Conflicts, c => c.StartsWith("title: kept", StringComparison.Ordinal));
        Assert.Equal(2, r.Problems.Count); // a REQUIRES to a topic, a COVERS to a course
        Assert.Empty(r.Edges);
    }

    [Fact]
    public void Courses_of_two_institutions_are_never_merged()
    {
        var r = EntityResolver.Resolve(
        [
            Course(1, "csu:CS 445", "CS 445", "Introduction to Machine Learning", "https://a/cs"),
            Course(2, "uoft:CSC311H1", "CSC311H1", "Introduction to Machine Learning", "https://u/1"),
        ], Ontology);

        Assert.Equal(2, r.Nodes.Count);
        Assert.Empty(r.Merges);
    }

    [Fact]
    public void The_merge_sample_is_fixed_and_takes_every_rule_in_turn()
    {
        var first = Real.Value.Sample(20);
        var second = Real.Value.Sample(20);

        Assert.Equal(first, second);
        Assert.Equal(20, first.Count);
        Assert.Equal(Real.Value.Merges.Select(m => m.Rule).Distinct().Count(), first.Select(m => m.Rule).Distinct().Count());
        foreach (var m in first)
        {
            output.WriteLine($"MERGE {m.Key} | {m.Rule} | forms: {string.Join(" / ", m.Forms.Take(4))} | {m.Pages.Count} pages: {string.Join(" ", m.Pages.Take(2))}");
        }
    }

    private static ResolverFact Course(long id, string key, string code, string title, string url) =>
        new(id, GraphFact.Node, "Course", key, null, new Dictionary<string, object?> { ["code"] = code, ["title"] = title, ["crawled"] = true }, null, GraphFact.Rules, url);

    private static ResolverFact Edge(long id, string type, string from, string to, string span, string url, Dictionary<string, object?>? properties = null) =>
        new(id, GraphFact.Edge, type, from, to, properties ?? [], span, GraphFact.Model, url);

    private static Dictionary<string, object?> Requires(int group) =>
        new() { ["kind"] = "prerequisite", ["group"] = group, ["minGrade"] = null, ["concurrent"] = false };
}
