using System.Text.RegularExpressions;
using System.Net;
using Scraper.Web.Api;

namespace Scraper.WebTests;

/// <summary>The Phase 2 pages: Ask (numbered citations, RAG / GraphRAG toggle) and the graph view.</summary>
public sealed class AskAndGraphTests : IDisposable
{
    private static readonly GraphNodeView Cs445 = new("csu:CS 445", "Course", "csu", "CS 445 Introduction to Machine Learning", true, 1, 0);
    private static readonly GraphNodeView Cs165 = new("csu:CS 165", "Course", "csu", "CS 165 CS2--Data Structures", true, 3, 1);
    private static readonly GraphEdgeView Requires = new(7, "REQUIRES", "csu:CS 445", "csu:CS 165",
        [new GraphEvidenceView("https://catalog.colostate.edu/cs", 11, "CS 165 with a minimum grade of C", "model")]);

    private readonly WebApp _app = new();

    public void Dispose() => _app.Dispose();

    [Fact]
    public async Task Asking_posts_the_mode_and_shows_claims_with_citations_that_open_the_source_and_the_subgraph()
    {
        _app.Api.Json("POST /ask", new Answer(
            "What does CS 445 need?", "graph", true, "CS 445 requires CS 165. [1]",
            [new AnswerClaim("CS 445 requires CS 165 <b>first</b>.", [1])],
            [new AnswerCitation(1, 11, Sample.DocId, 2, "https://catalog.colostate.edu/cs", "Computer Science", "csu-catalog", "CS 165 with a minimum grade of C")],
            null, 0, 0, [new RetrievedChunk(1, 11, "https://catalog.colostate.edu/cs", "csu-catalog", "Computer Science", 1)], "claude-opus-5-5", [],
            new GraphAnswerContext([new GraphSeed("csu:CS 445", "Course", Cs445.Name, "cs 445", "name")],
                [new GraphFactLine(1, 7, "CS 445 REQUIRES CS 165", [1])], [Cs445, Cs165], [Requires])));
        var client = await _app.LoginAsync("viewer");

        var response = await WebApp.PostFormAsync(client, "/ask", new() { ["Question"] = "What does CS 445 need?", ["Mode"] = "graph", ["Site"] = "" });
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var call = Assert.Single(_app.Api.Requests, r => r.Route == "POST /ask");
        Assert.Contains("\"mode\":\"graph\"", call.Body);
        Assert.Equal("viewer-token", call.Token);
        Assert.Contains("CS 445 requires CS 165 &lt;b&gt;first&lt;/b&gt;.", html); // model text is encoded
        Assert.Contains("class=\"cite\" href=\"https://catalog.colostate.edu/cs\"", html); // [1] opens the source page
        Assert.Contains("“CS 165 with a minimum grade of C”", html);
        Assert.Contains("Subgraph used", html);
        Assert.Contains("class=\"graph-data\"", html);
        Assert.Contains("/graph?node=csu%3ACS%20445", html);
        Assert.DoesNotContain("viewer-token", html);
    }

    [Fact]
    public async Task A_refusal_and_the_rate_limit_are_shown_plainly()
    {
        _app.Api.Json("POST /ask", new Answer("x", "rag", false, "The sources do not say.", [], [], "the term", 0, 0, [], null, [], null));
        var client = await _app.LoginAsync("viewer");

        var refused = await (await WebApp.PostFormAsync(client, "/ask", new() { ["Question"] = "x", ["Mode"] = "rag" })).Content.ReadAsStringAsync();
        _app.Api.Status("POST /ask", HttpStatusCode.TooManyRequests);
        var limited = await (await WebApp.PostFormAsync(client, "/ask", new() { ["Question"] = "x", ["Mode"] = "rag" })).Content.ReadAsStringAsync();

        Assert.Contains("The sources do not say.", refused);
        Assert.Contains("the term", refused);
        Assert.Contains("Too many questions", limited);
    }

    [Fact]
    public async Task A_slow_answer_shows_a_message_instead_of_crashing()
    {
        _app.Api.TimeOut("POST /ask");
        var client = await _app.LoginAsync("viewer");

        var response = await WebApp.PostFormAsync(client, "/ask", new() { ["Question"] = "x", ["Mode"] = "graph" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("took too long to answer", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_graph_view_searches_draws_the_neighborhood_and_lists_edges_with_their_sources()
    {
        _app.Api.Json("GET /graph/nodes", new GraphSearchResponse(1, [Cs445]));
        _app.Api.Json("GET /graph/nodes/csu%3ACS%20445/neighbors", new Subgraph("csu:CS 445", 2, [Cs445, Cs165], [Requires], false));
        var client = await _app.LoginAsync("viewer");

        var html = await client.GetStringAsync("/graph?q=CS445&depth=2");

        var neighbors = Assert.Single(_app.Api.Requests, r => r.Route.EndsWith("/neighbors", StringComparison.Ordinal));
        Assert.Contains("depth=2", neighbors.Query);
        Assert.Contains("CS 445 Introduction to Machine Learning", html);
        Assert.Contains("\"evidence\":[{\"url\":\"https://catalog.colostate.edu/cs\"", html); // for edge clicks
        Assert.Contains("<td>REQUIRES</td>", html);

        // The drawing library comes from the app itself, so the view works offline.
        Assert.DoesNotContain("<script src=\"http", html);
        var library = Regex.Match(html, "src=\"(/lib/cytoscape/[^\"]+)\"").Groups[1].Value;
        Assert.Contains("cytoscape", await client.GetStringAsync(library));
    }

    [Fact]
    public async Task An_unknown_node_says_so()
    {
        _app.Api.Status("GET /graph/nodes/nope/neighbors", HttpStatusCode.NotFound);
        var client = await _app.LoginAsync("viewer");

        Assert.Contains("is not in the graph", await client.GetStringAsync("/graph?node=nope"));
    }
}
