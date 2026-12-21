using Scraper.Core.Graph;

namespace Scraper.UnitTests.Graph;

/// <summary>Phase 1's link table as LINKS_TO edges (bonus C+, M15).</summary>
public sealed class LinkEdgesTests
{
    private const string Sta261 = "https://artsci.calendar.utoronto.ca/course/sta261h1";
    private const string Sta257 = "https://artsci.calendar.utoronto.ca/course/sta257h1";
    private const string CsuStat = "https://catalog.colostate.edu/general-catalog/courses-az/stat";

    private static readonly ResolverFact[] Facts =
    [
        Course(1, "uoft:STA261H1", "STA261H1", "Probability and Statistics II", Sta261, 11),
        Course(2, "uoft:STA257H1", "STA257H1", "Probability and Statistics I", Sta257, 12),
        Course(3, "uoft:MAT237Y1", "MAT237Y1", "Multivariable Calculus", "https://artsci.calendar.utoronto.ca/course/mat237y1", 13),
        Course(4, "csu:STAT 301", "STAT 301", "Introduction to Statistical Methods", CsuStat, 14),
        Course(5, "csu:STAT 315", "STAT 315", "Statistics for Engineers", CsuStat, 15),
    ];

    [Fact]
    public void A_course_page_linking_a_course_code_gives_an_edge_with_the_link_as_evidence()
    {
        var graph = EntityResolver.Resolve(Facts, Ontology.Default);

        var added = LinkEdges.Add(graph, Facts,
        [
            new PageLink(100, Sta261, "https://artsci.calendar.utoronto.ca/", "Home", 1),
            new PageLink(101, Sta261, "https://artsci.calendar.utoronto.ca/course/STA261H1", "STA261H1", 2), // itself
            new PageLink(102, Sta261, "https://artsci.calendar.utoronto.ca/course/STA257H1", "STA257H1", 3),
            new PageLink(103, Sta261, "https://utsc.calendar.utoronto.ca/course/STAB52H3", "STAB52H3", 4), // no such node
            new PageLink(104, Sta261, "https://artsci.calendar.utoronto.ca/course/MAT237Y1", "MAT237Y1", 5),
            new PageLink(105, Sta261, "https://artsci.calendar.utoronto.ca/course/STA257H1", "STA257H1", 9), // the pair again
        ]);

        Assert.Equal(2, added);
        var links = graph.Edges.Where(e => e.Type == LinkEdges.Type).ToList();
        Assert.Equal(["uoft:STA257H1", "uoft:MAT237Y1"], links.Select(e => e.To));
        Assert.All(links, e => Assert.Equal("uoft:STA261H1", e.From));
        var evidence = Assert.Single(links[0].Evidence);
        Assert.Equal((102L, LinkEdges.Source, Sta261, 11L, "STA257H1"), (evidence.Id, evidence.Source, evidence.Url, evidence.ChunkId!.Value, evidence.Span!));
        Assert.Equal(3, links[0].Properties["ordinal"]);
    }

    [Fact]
    public void A_page_of_many_courses_gives_no_edges_because_the_link_belongs_to_no_one_course()
    {
        var graph = EntityResolver.Resolve(Facts, Ontology.Default);

        var added = LinkEdges.Add(graph, Facts, [new PageLink(200, CsuStat, Sta257, "STA257H1", 1)]);

        Assert.Equal(0, added);
    }

    [Fact]
    public void A_link_text_that_is_not_a_code_is_resolved_through_the_target_page_or_skipped()
    {
        var graph = EntityResolver.Resolve(Facts, Ontology.Default);

        var added = LinkEdges.Add(graph, Facts,
        [
            new PageLink(300, Sta257, "https://artsci.calendar.utoronto.ca/course/sta261h1", "Part 2", 1), // no alias: the target page decides
            new PageLink(301, Sta257, "https://artsci.calendar.utoronto.ca/search?page=2", "Page 2", 2), // nothing there
            new PageLink(302, Sta257, Sta261, "Probability and Statistics II", 3), // no digit... it has one, but is too long
        ]);

        Assert.Equal(1, added);
        Assert.Equal("uoft:STA261H1", Assert.Single(graph.Edges, e => e.Type == LinkEdges.Type).To);
    }

    private static ResolverFact Course(long id, string key, string code, string title, string url, long chunk) =>
        new(id, GraphFact.Node, "Course", key, null, new Dictionary<string, object?> { ["code"] = code, ["title"] = title, ["crawled"] = true },
            null, GraphFact.Rules, url, chunk);
}
