using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Scraper.Core.Ai;
using Scraper.Core.Graph;
using Scraper.Infrastructure.Answering;
using Scraper.Infrastructure.Graph;
using Scraper.Infrastructure.Retrieval;
using Scraper.IntegrationTests.Fixtures;
using Scraper.IntegrationTests.Indexing;
using static Scraper.IntegrationTests.Graph.GraphExtractorTests;

namespace Scraper.IntegrationTests.Graph;

/// <summary>
/// GraphRAG answers (M12) on real PostgreSQL: the question's entities are found by code or name,
/// the graph is walked two hops, the model gets the facts and their chunks, and the answer
/// returns the subgraph it used.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class GraphAnswerTests(PostgresFixture fixture)
{
    private const string Site = "csu-catalog";

    private readonly string _s = new([.. Guid.NewGuid().ToString("N").Where(char.IsLetter).Take(4).Select(char.ToUpperInvariant)]);
    private readonly string _url = $"https://catalog.colostate.edu/test/{Guid.NewGuid():N}";

    [Fact]
    public async Task A_two_hop_question_gets_the_facts_and_chunks_of_the_chain_and_returns_its_subgraph()
    {
        await PrepareAsync();
        ChatRequest? sent = null;
        var answerModel = new AnswerChat(request =>
        {
            sent = request;
            var source = SourceOf(request.Prompt, $"{_s} 101 Programming");
            return Claim($"{_s} 445 needs {_s} 201, which needs {_s} 101.", source, $"{_s} 101 Programming");
        });

        var answer = await AskAsync($"What must I take before {_s}201, and before that?", answerModel);

        Assert.Equal(("graph", true), (answer.Mode, answer.Answerable));
        var graph = answer.Graph!;
        var seed = Assert.Single(graph.Seeds);
        Assert.Equal(($"csu:{_s} 201", "name", $"{_s.ToLowerInvariant()}201"), (seed.Key, seed.How, seed.Matched));
        Assert.Contains(graph.Nodes, n => n.Key == $"csu:{_s} 445" && n.Depth == 1); // what requires it
        Assert.Contains(graph.Nodes, n => n.Key == $"csu:{_s} 101" && n.Depth == 1);
        Assert.Contains(graph.Edges, e => e.Type == "REQUIRES" && e.From == $"csu:{_s} 201" && e.Evidence.Single().Url == _url);
        var fact = graph.Facts.First(f => f.Text.Contains($"{_s} 201 Data Structures {_s} REQUIRES {_s} 101 Programming", StringComparison.Ordinal));
        Assert.NotEmpty(fact.Sources);

        Assert.Contains("<graph>", sent!.Prompt, StringComparison.Ordinal);
        Assert.Contains($"[F{fact.Number}] {fact.Text}", sent.Prompt, StringComparison.Ordinal);
        Assert.Contains("option group 1", sent.Prompt, StringComparison.Ordinal);
        var citation = Assert.Single(answer.Citations);
        Assert.Equal(_url, citation.Url);
    }

    [Fact]
    public async Task Entities_are_found_by_spaced_code_title_and_department_and_the_walk_reaches_two_hops()
    {
        await PrepareAsync();
        await using var db = fixture.CreateContext();
        var retriever = Retriever(db);

        var byCode = await retriever.FindSeedsAsync($"Is {_s} 445 hard?", null, default);
        var byTitle = await retriever.FindSeedsAsync($"tell me about data structures {_s.ToLowerInvariant()}", null, default);
        var byDepartment = await retriever.FindSeedsAsync($"Which {_s} courses are there?", null, default);
        var named = await retriever.FindSeedsAsync($"{_s} 445 at CSU", null, default); // "CSU" scopes, and is not a seed itself
        var scoped = await retriever.FindSeedsAsync($"{_s} 445", "uoft", default); // asked about Toronto's pages: no such course

        Assert.Equal($"csu:{_s} 445", Assert.Single(byCode).Key);
        Assert.Equal($"csu:{_s} 201", Assert.Single(byTitle).Key); // the whole title, not the subject code inside it
        Assert.Equal(($"csu:{_s}", "Department"), (Assert.Single(byDepartment).Key, byDepartment[0].Type));
        Assert.Equal($"csu:{_s} 445", Assert.Single(named).Key);
        Assert.Empty(scoped);

        var found = await retriever.RetrieveAsync($"Is {_s} 445 hard?", null, 8, default);
        Assert.Contains(found.Nodes, n => n.Key == $"csu:{_s} 101" && n.Depth == 2); // 445 -> 201 -> 101
        Assert.Contains(found.Nodes, n => n.Key == $"csu:{_s}" && n.Depth == 1); // the department, one hop
        Assert.Equal(found.Chunks.Count, found.Chunks.Select(c => c.ChunkId).Distinct().Count());
    }

    [Fact]
    public async Task A_question_outside_the_graph_finds_no_seed_and_is_refused_without_a_call()
    {
        await PrepareAsync();
        var answerModel = new AnswerChat(_ => throw new InvalidOperationException("no call expected"));

        var answer = await AskAsync("How do lighthouses work?", answerModel, site: "books");

        Assert.False(answer.Answerable);
        Assert.Contains(answer.Warnings, w => w.Contains("not in the knowledge graph", StringComparison.Ordinal));
        Assert.Empty(answer.Graph!.Seeds);
    }

    [Fact]
    public async Task A_named_course_whose_page_is_several_chunks_is_shown_with_all_of_them()
    {
        var code = $"{_s[..3]}311H1";
        var filler = string.Concat(Enumerable.Range(1, 60).Select(i => $"Subject {i} is studied with examples. "));
        await PrepareAsync("uoft-artsci", $"https://artsci.calendar.utoronto.ca/course/{Guid.NewGuid():N}", $"""
            <html><head><title>{code}: Long Page</title></head><body><h1>{code}: Long Page</h1>
            <p>Hours</p><p>24L/12T</p>
            <p>{filler}</p>
            <p>Exclusion</p><p>{_s[..3]}411H1 is excluded.</p></body></html>
            """, _ => string.Empty);
        await using var db = fixture.CreateContext();

        var found = await Retriever(db).RetrieveAsync($"Which courses are exclusions of {code}?", null, 8, default);

        Assert.Equal($"uoft:{code}", Assert.Single(found.Seeds).Key);
        Assert.True(found.Chunks.Count > 1);
        Assert.Contains("24L/12T", found.Chunks[0].Text, StringComparison.Ordinal); // the record first
        Assert.Contains(found.Chunks, c => c.Text.Contains("411H1 is excluded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_page_of_many_courses_shows_only_the_named_course()
    {
        await PrepareAsync(Site, _url, $"""
            <h1>Graph testing ({_s})</h1>
            <p>{_s} 110 Pottery Credits: 3 (3-0-0)</p>
            <p>Course Description: Clay.Prerequisite: None.Term Offered: Fall.</p>
            <p>{_s} 120 Weaving Credits: 3 (3-0-0)</p>
            <p>Course Description: Looms.Prerequisite: None.Term Offered: Fall.</p>
            """, _ => string.Empty);
        await using var db = fixture.CreateContext();

        var found = await Retriever(db).RetrieveAsync($"Is {_s} 110 hard?", null, 8, default);

        Assert.Contains("Pottery", found.Chunks[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain(found.Chunks, c => c.Text.Contains("Weaving", StringComparison.Ordinal));
    }

    /// <summary>The three-course CSU page of <see cref="GraphBuilderTests"/>, extracted and built into the graph.</summary>
    private Task PrepareAsync()
    {
        var html = $"""
            <h1>Graph testing ({_s})</h1>
            <p>{_s} 101 Programming Credits: 3 (3-0-0)</p>
            <p>Course Description: Programming.Prerequisite: None.Term Offered: Fall.</p>
            <p>{_s} 201 Data Structures {_s} Credits: 3 (3-0-0)</p>
            <p>Course Description: Lists and trees.Prerequisite: {_s} 101.Term Offered: Spring.</p>
            <p>{_s} 445 Machine Learning Credits: 4 (3-2-0)</p>
            <p>Course Description: Pattern classification.Prerequisite: {_s} 201 with a minimum grade of C.Terms Offered: Fall.</p>
            """;
        return PrepareAsync(Site, _url, html, prompt =>
        {
            static string Requires(string code, string span) =>
                $$"""{"course":"{{code}}","kind":"prerequisite","group":1,"minGrade":"","concurrent":false,"span":"{{span}}"}""";
            return prompt.Contains($"Course: {_s} 445", StringComparison.Ordinal) ? Requires($"{_s} 201", $"{_s} 201 with a minimum grade of C")
                : prompt.Contains($"Course: {_s} 201", StringComparison.Ordinal) ? Requires($"{_s} 101", $"{_s} 101")
                : string.Empty;
        });
    }

    /// <summary>Stores, indexes and extracts one page, and builds the graph; <paramref name="requires"/> gives the model's REQUIRES items.</summary>
    private async Task PrepareAsync(string site, string url, string html, Func<string, string> requires)
    {
        var (id, _) = await IndexingHelpers.SaveAsync(fixture, site, url, html);
        await IndexingHelpers.IndexAsync(fixture, site, id, new CountingEmbedding());

        var extraction = new ScriptedChat(prompt => $$"""{"requires":[{{requires(prompt)}}],"excludes":[],"crossListed":[],"replaces":[],"topics":[]}""");
        await using var db = fixture.CreateContext();
        var models = new TestModels(new CountingEmbedding(), extraction);
        await new GraphExtractor(db, models, Options.Create(new ExtractionOptions { Enabled = true, MaxCostUsd = 1_000_000m }), NullLogger<GraphExtractor>.Instance)
            .ExtractAsync(new ExtractJob(id, 0, Guid.Empty, site, url), default);
        await new GraphBuilder(db, models, NullLogger<GraphBuilder>.Instance).BuildAsync(force: true, default);
    }

    private async Task<Answer> AskAsync(string question, AnswerChat chat, string? site = null)
    {
        await using var db = fixture.CreateContext();
        var models = new TestModels(new CountingEmbedding(), chat);
        var service = new AnswerService(new HybridSearch(db, models, NullLogger<HybridSearch>.Instance), models, NullLogger<AnswerService>.Instance, Retriever(db));
        return await service.AskAsync(new AskQuery(question, site, "small", 8, "graph"), default);
    }

    private static GraphRetriever Retriever(Scraper.Data.ScraperDbContext db) =>
        new(db, new GraphQueries(db), new HybridSearch(db, new TestModels(new CountingEmbedding()), NullLogger<HybridSearch>.Instance));

    /// <summary>The number of the first source in the prompt whose text contains <paramref name="text"/>.</summary>
    private static int SourceOf(string prompt, string text)
    {
        var block = prompt.Split("\n[", StringSplitOptions.None).First(b => b.Contains(text, StringComparison.Ordinal) && char.IsDigit(b.TrimStart('[')[0]));
        return int.Parse(block.TrimStart('[').Split(']')[0], System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string Claim(string text, int source, string quote) => JsonSerializer.Serialize(new
    {
        answerable = true,
        claims = new[] { new { text, citations = new[] { new { source, quote } } } },
        missing = string.Empty,
    });

    private sealed class AnswerChat(Func<ChatRequest, string> respond) : IChatModel
    {
        public string Provider => "Test";

        public string Model => "answer-model";

        public Task<ChatResponse> CompleteAsync(ChatRequest request, CancellationToken ct = default) =>
            Task.FromResult(new ChatResponse(respond(request), "end_turn", Model, new ModelUsage(100, 20)));
    }
}
