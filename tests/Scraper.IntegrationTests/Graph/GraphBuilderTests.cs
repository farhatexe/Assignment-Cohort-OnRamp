using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Scraper.Core.Graph;
using Scraper.Infrastructure.Graph;
using Scraper.IntegrationTests.Fixtures;
using Scraper.IntegrationTests.Indexing;
using static Scraper.IntegrationTests.Graph.GraphExtractorTests;

namespace Scraper.IntegrationTests.Graph;

/// <summary>
/// The graph tables (M11) on real PostgreSQL: built from the current facts, walked with WITH RECURSIVE,
/// searched by alias, and updated when a page changes (old evidence and unsupported edges go).
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class GraphBuilderTests(PostgresFixture fixture)
{
    private const string Site = "csu-catalog";

    private readonly string _s = new([.. Guid.NewGuid().ToString("N").Where(char.IsLetter).Take(4).Select(char.ToUpperInvariant)]);
    private readonly string _url = $"https://catalog.colostate.edu/test/{Guid.NewGuid():N}";

    private string Stub => $"Q{_s[..3]} 999"; // a course of its own per test, named but never crawled

    [Fact]
    public async Task Facts_become_nodes_edges_and_evidence_and_prerequisite_chains_are_walked()
    {
        var id = await SaveAsync(withOldPrerequisite: true);
        await ExtractAsync(id, Script(withOldPrerequisite: true));
        var build = await BuildAsync(force: true);

        Assert.Equal("Built", build.Outcome);
        await using var db = fixture.CreateContext();
        var graph = new GraphQueries(db);

        var chain = await graph.NeighborsAsync($"csu:{_s} 445", 2, ["REQUIRES"], "out", 50, default);
        Assert.NotNull(chain);
        Assert.Equal(
            new Dictionary<string, int> { [$"csu:{_s} 445"] = 0, [$"csu:{_s} 201"] = 1, [$"csu:{Stub}"] = 1, [$"csu:{_s} 101"] = 2 },
            chain.Nodes.ToDictionary(n => n.Key, n => n.Depth));
        Assert.Equal(3, chain.Edges.Count); // 445 -> 201, 445 -> the stub, 201 -> 101
        var edge = chain.Edges.Single(e => e.From == $"csu:{_s} 445" && e.To == $"csu:{_s} 201");
        var evidence = Assert.Single(edge.Evidence);
        Assert.Equal((_url, $"{_s} 201 with a minimum grade of C"), (evidence.Url, evidence.Span));
        Assert.NotNull(evidence.ChunkId);
        Assert.False(chain.Nodes.Single(n => n.Key == $"csu:{Stub}").Crawled); // named, not crawled: a stub

        var backwards = await graph.NeighborsAsync($"csu:{_s} 101", 2, ["REQUIRES"], "in", 50, default);
        Assert.Equal([$"csu:{_s} 101", $"csu:{_s} 201", $"csu:{_s} 445"], backwards!.Nodes.Select(n => n.Key));

        var found = await graph.FindAsync($"{_s}445", 5, default); // the code without its space is an alias
        Assert.Equal($"csu:{_s} 445", found[0].Key);
        Assert.Equal($"csu:{_s} 445", (await graph.FindAsync("machine learning " + _s.ToLowerInvariant(), 5, default))[0].Key);
    }

    [Fact]
    public async Task The_walk_stops_at_the_institution_and_respects_the_limit()
    {
        var id = await SaveAsync(withOldPrerequisite: false);
        await ExtractAsync(id, Script(withOldPrerequisite: false));
        await BuildAsync(force: true);
        await using var db = fixture.CreateContext();
        var graph = new GraphQueries(db);

        var around = await graph.NeighborsAsync($"csu:{_s} 445", 3, null, "both", 500, default);

        Assert.Contains(around!.Nodes, n => n.Key == "csu" && n.Depth == 2);
        Assert.DoesNotContain(around.Nodes, n => n.Type == "Department" && n.Key != $"csu:{_s}"); // not onward through "csu"
        Assert.Contains(around.Edges, e => e.Type == "IN_DEPARTMENT");
        var small = await graph.NeighborsAsync($"csu:{_s} 445", 3, null, "both", 2, default);
        Assert.Equal((2, true), (small!.Nodes.Count, small.Truncated));
        Assert.Null(await graph.NeighborsAsync("csu:NOPE 000", 1, null, "both", 10, default));
    }

    [Fact]
    public async Task A_new_version_drops_old_evidence_and_edges_that_no_page_supports()
    {
        var id = await SaveAsync(withOldPrerequisite: true);
        await ExtractAsync(id, Script(withOldPrerequisite: true));
        await BuildAsync(force: false);
        Assert.Equal("UpToDate", (await BuildAsync(force: false)).Outcome); // nothing changed since

        // The page changes: 445 no longer accepts the stub course.
        await SaveAsync(withOldPrerequisite: false);
        await IndexingHelpers.IndexAsync(fixture, Site, id, new CountingEmbedding());
        await ExtractAsync(id, Script(withOldPrerequisite: false));
        Assert.Equal("Built", (await BuildAsync(force: false)).Outcome);

        await using var db = fixture.CreateContext();
        var version = await db.Documents.Where(d => d.Id == id).Select(d => d.Version).SingleAsync();
        Assert.False(await db.GraphNodes.AnyAsync(n => n.Key == $"csu:{Stub}")); // the stub had no other page
        Assert.False(await db.GraphEdges.AnyAsync(e => e.ToKey == $"csu:{Stub}"));
        var edge = await db.GraphEdges.SingleAsync(e => e.Type == "REQUIRES" && e.FromKey == $"csu:{_s} 445");
        var facts = await db.GraphEvidence.Where(v => v.EdgeId == edge.Id)
            .Join(db.ExtractedFacts, v => v.FactId, f => f.Id, (v, f) => new { f.DocumentVersion, f.IsCurrent }).ToListAsync();
        Assert.All(facts, f => Assert.Equal((version, true), (f.DocumentVersion, f.IsCurrent))); // only the new version's evidence
    }

    [Fact]
    public async Task A_course_page_that_links_another_course_gives_a_links_to_edge_from_the_link_table()
    {
        var (other, _) = await IndexingHelpers.SaveAsync(fixture, Site, $"{_url}-201", $"""
            <h1>Links ({_s})</h1>
            <p>{_s} 201 Data Structures Credits: 3 (3-0-0)</p>
            <p>Course Description: Lists and trees.Prerequisite: None.Term Offered: Spring.</p>
            """);
        var (page, _) = await IndexingHelpers.SaveAsync(fixture, Site, _url, $"""
            <h1>Links ({_s})</h1>
            <p>{_s} 445 Machine Learning Credits: 4 (3-2-0)</p>
            <p>Course Description: Patterns.Prerequisite: <a href="{_url}-201">{_s} 201</a>.Terms Offered: Fall. <a href="/home">Home</a></p>
            """);
        foreach (var id in new[] { other, page })
        {
            await IndexingHelpers.IndexAsync(fixture, Site, id, new CountingEmbedding());
            await ExtractAsync(id, new ScriptedChat(_ => """{"requires":[],"excludes":[],"crossListed":[],"replaces":[],"topics":[]}"""));
        }

        await BuildAsync(force: true);

        await using var db = fixture.CreateContext();
        var edge = await db.GraphEdges.SingleAsync(e => e.Type == LinkEdges.Type && e.FromKey == $"csu:{_s} 445");
        Assert.Equal($"csu:{_s} 201", edge.ToKey);
        var evidence = await db.GraphEvidence.SingleAsync(v => v.EdgeId == edge.Id);
        Assert.Equal((LinkEdges.Source, _url, $"{_s} 201"), (evidence.Source, evidence.Url, evidence.Span));
        Assert.NotNull(evidence.ChunkId); // the linking course's own chunk
        Assert.False(await db.GraphEdges.AnyAsync(e => e.Type == LinkEdges.Type && e.FromKey == $"csu:{_s} 201"));
    }

    /// <summary>A CSU page: 101; 201 requires 101; 445 requires 201 (and, in the old version, the stub course).</summary>
    private async Task<Guid> SaveAsync(bool withOldPrerequisite)
    {
        var or = withOldPrerequisite ? $"; or {Stub}" : string.Empty;
        var html = $"""
            <h1>Graph testing ({_s})</h1>
            <p>{_s} 101 Programming Credits: 3 (3-0-0)</p>
            <p>Course Description: Programming.Prerequisite: None.Term Offered: Fall.</p>
            <p>{_s} 201 Data Structures Credits: 3 (3-0-0)</p>
            <p>Course Description: Lists and trees.Prerequisite: {_s} 101.Term Offered: Spring.</p>
            <p>{_s} 445 Machine Learning {_s} Credits: 4 (3-2-0)</p>
            <p>Course Description: Pattern classification.Prerequisite: {_s} 201 with a minimum grade of C{or}.Terms Offered: Fall.</p>
            """;
        var (id, _) = await IndexingHelpers.SaveAsync(fixture, Site, _url, html);
        await IndexingHelpers.IndexAsync(fixture, Site, id, new CountingEmbedding());
        return id;
    }

    private ScriptedChat Script(bool withOldPrerequisite) => new(prompt =>
    {
        static string Requires(string code, string span, int group) =>
            $$"""{"course":"{{code}}","kind":"prerequisite","group":{{group}},"minGrade":"","concurrent":false,"span":"{{span}}"}""";
        var items = prompt.Contains($"Course: {_s} 445", StringComparison.Ordinal)
            ? Requires($"{_s} 201", $"{_s} 201 with a minimum grade of C", 1) + (withOldPrerequisite ? "," + Requires(Stub, Stub, 1) : string.Empty)
            : prompt.Contains($"Course: {_s} 201", StringComparison.Ordinal) ? Requires($"{_s} 101", $"{_s} 101", 1) : string.Empty;
        return $$"""{"requires":[{{items}}],"excludes":[],"crossListed":[],"replaces":[],"topics":[]}""";
    });

    private async Task ExtractAsync(Guid id, ScriptedChat chat)
    {
        await using var db = fixture.CreateContext();
        var extractor = new GraphExtractor(db, new TestModels(new CountingEmbedding(), chat),
            Options.Create(new ExtractionOptions { Enabled = true, MaxCostUsd = 1_000_000m }), NullLogger<GraphExtractor>.Instance);
        await extractor.ExtractAsync(new ExtractJob(id, 0, Guid.Empty, Site, _url), default);
    }

    private async Task<GraphBuildResult> BuildAsync(bool force)
    {
        await using var db = fixture.CreateContext();
        var builder = new GraphBuilder(db, new TestModels(new CountingEmbedding(), new ScriptedChat(_ => string.Empty)), NullLogger<GraphBuilder>.Instance);
        return await builder.BuildAsync(force, default);
    }
}
