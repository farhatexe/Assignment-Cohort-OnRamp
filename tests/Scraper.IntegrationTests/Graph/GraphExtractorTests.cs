using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Scraper.Core.Ai;
using Scraper.Core.Graph;
using Scraper.Data.Entities;
using Scraper.Infrastructure.Ai;
using Scraper.Infrastructure.Graph;
using Scraper.IntegrationTests.Fixtures;
using Scraper.IntegrationTests.Indexing;

namespace Scraper.IntegrationTests.Graph;

/// <summary>
/// Graph extraction (M9) on real PostgreSQL, with a scripted model that counts its calls:
/// rule facts and model facts with provenance, rejected items kept with their reasons, the
/// extraction cache, a new version, invalid output, the spending cap and sample jobs.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class GraphExtractorTests(PostgresFixture fixture)
{
    private const string Site = "csu-catalog";

    // A subject of its own per test: the extraction cache is shared by the whole database.
    private readonly string _subject = new([.. Guid.NewGuid().ToString("N").Where(char.IsLetter).Take(4).Select(char.ToUpperInvariant)]);

    [Fact]
    public async Task Rule_facts_and_checked_model_facts_are_stored_with_their_provenance()
    {
        var (id, version) = await SavePageAsync("Fundamentals of programming.");
        var valid = $$"""{"course":"{{_subject}} 101","kind":"prerequisite","group":1,"minGrade":"C","concurrent":false,"span":"{{_subject}} 101 with a minimum grade of C"}""";
        const string invalid = """{"course":"Data Structures","kind":"prerequisite","group":2,"minGrade":"","concurrent":false,"span":"Deep learning"}""";
        var chat = new ScriptedChat(prompt => prompt.Contains($"{_subject} 445", StringComparison.Ordinal)
            ? Output(valid + "," + invalid)
            : Output(string.Empty));

        var result = await ExtractAsync(id, chat);

        Assert.Equal(("Extracted", 2, 2, 0), (result.Outcome, result.Records, result.Called, result.Cached));
        await using var db = fixture.CreateContext();
        var extractions = await db.GraphExtractions.Where(e => e.DocumentId == id && e.IsCurrent).ToListAsync();
        Assert.Equal(4, extractions.Count); // rules and model, for each of the two records
        var partial = extractions.Single(e => e.CourseKey == $"csu:{_subject} 445" && e.Model == chat.Model);
        Assert.Equal(("Partial", 1, 1, version), (partial.Status, partial.Accepted, partial.Rejected, partial.DocumentVersion));
        Assert.Contains("does not match the csu code pattern", partial.RejectionsJson, StringComparison.Ordinal);
        Assert.NotNull(partial.Output);

        var requires = await db.ExtractedFacts.SingleAsync(f => f.ExtractionId == partial.Id);
        var chunk = await db.Chunks.SingleAsync(c => c.Id == requires.ChunkId);
        Assert.Equal(("REQUIRES", $"csu:{_subject} 445", $"csu:{_subject} 101", GraphFact.Model), (requires.Type, requires.FromKey, requires.ToKey, requires.Source));
        Assert.Equal((id, version, "small"), (chunk.DocumentId, chunk.DocumentVersion, chunk.Setting));
        Assert.Contains(requires.Span!, chunk.Text, StringComparison.Ordinal); // the chunk holds the supporting text
        Assert.Equal(PageUrl, requires.Url);
        Assert.Equal("C", Property(requires, "minGrade"));

        var course = await db.ExtractedFacts.SingleAsync(f => f.DocumentId == id && f.IsCurrent && f.Type == "Course" && f.FromKey == $"csu:{_subject} 445");
        Assert.Equal((GraphFact.Rules, GraphExtraction.RulesModel), (course.Source, course.Model));
        Assert.Equal(("4", "Machine Learning"), (Property(course, "credits"), Property(course, "title")));
    }

    [Fact]
    public async Task The_same_input_is_never_sent_twice_and_a_new_version_retires_old_facts()
    {
        var (id, v1) = await SavePageAsync("Fundamentals of programming.");
        var chat = new ScriptedChat(_ => Output(string.Empty));
        await ExtractAsync(id, chat);

        var again = await ExtractAsync(id, chat);
        Assert.Equal((0, 2), (again.Called, chat.Calls)); // already current: no call

        var (_, v2) = await SavePageAsync("Fundamentals of programming, now in Python.");
        await IndexAsync(id);
        var changed = await ExtractAsync(id, chat);

        Assert.Equal(v1 + 1, v2);
        Assert.Equal((1, 1, 3), (changed.Called, changed.Cached, chat.Calls)); // only the changed record is sent
        await using var db = fixture.CreateContext();
        var current = await db.GraphExtractions.Where(e => e.DocumentId == id && e.IsCurrent).ToListAsync();
        Assert.All(current, e => Assert.Equal(v2, e.DocumentVersion));
        Assert.Equal(4, current.Count);
        Assert.Contains(current, e => e.FromCache);
        Assert.False(await db.ExtractedFacts.AnyAsync(f => f.DocumentId == id && f.IsCurrent && f.DocumentVersion == v1));
    }

    [Fact]
    public async Task A_forced_reindex_moves_the_facts_provenance_to_the_new_chunks_without_a_model_call()
    {
        var (id, _) = await SavePageAsync("Fundamentals of programming.");
        var valid = $$"""{"course":"{{_subject}} 101","kind":"prerequisite","group":1,"minGrade":"C","concurrent":false,"span":"{{_subject}} 101 with a minimum grade of C"}""";
        var chat = new ScriptedChat(prompt => prompt.Contains($"{_subject} 445", StringComparison.Ordinal) ? Output(valid) : Output(string.Empty));
        await ExtractAsync(id, chat);

        await IndexingHelpers.IndexAsync(fixture, Site, id, new CountingEmbedding(), force: true); // same version, new chunk rows
        await using (var db = fixture.CreateContext())
        {
            Assert.True(await StaleAsync(db, id) > 0);
            var relinked = await new GraphExtractor(db, new TestModels(new CountingEmbedding(), chat),
                Options.Create(new ExtractionOptions()), NullLogger<GraphExtractor>.Instance).RelinkAsync(id, default);
            Assert.True(relinked > 0);
        }

        await using var check = fixture.CreateContext();
        Assert.Equal(0, await StaleAsync(check, id));
        Assert.Equal(2, chat.Calls); // the re-link asked no model
        var requires = await check.ExtractedFacts.SingleAsync(f => f.DocumentId == id && f.IsCurrent && f.Type == "REQUIRES");
        Assert.Contains(requires.Span!, (await check.Chunks.SingleAsync(c => c.Id == requires.ChunkId)).Text, StringComparison.Ordinal);
    }

    private static Task<int> StaleAsync(Scraper.Data.ScraperDbContext db, Guid id) =>
        db.ExtractedFacts.CountAsync(f => f.DocumentId == id && f.IsCurrent && !db.Chunks.Any(c => c.Id == f.ChunkId && c.IsCurrent));

    [Fact]
    public async Task Output_that_is_not_json_is_rejected_whole_and_kept_for_audit()
    {
        var (id, _) = await SavePageAsync("Fundamentals of programming.");

        var result = await ExtractAsync(id, new ScriptedChat(_ => "Sure! Here are the prerequisites: CS 101."));

        Assert.Equal(0, result.Accepted);
        await using var db = fixture.CreateContext();
        var invalid = await db.GraphExtractions.Where(e => e.DocumentId == id && e.IsCurrent && e.Model == ScriptedChat.Name).ToListAsync();
        Assert.Equal(2, invalid.Count);
        Assert.All(invalid, e => Assert.Equal(("Invalid", 0), (e.Status, e.Accepted)));
        Assert.All(invalid, e => Assert.Contains("Not valid JSON", e.RejectionsJson, StringComparison.Ordinal));
        Assert.All(invalid, e => Assert.StartsWith("Sure!", e.Output, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_spending_cap_stops_model_calls_but_not_rule_facts()
    {
        var (id, _) = await SavePageAsync("Fundamentals of programming.");
        var chat = new ScriptedChat(_ => Output(string.Empty));

        var result = await ExtractAsync(id, chat, cap: 0m);

        Assert.Equal(("Budget", 0), (result.Outcome, chat.Calls));
        await using var db = fixture.CreateContext();
        Assert.True(await db.ExtractedFacts.AnyAsync(f => f.DocumentId == id && f.IsCurrent && f.Type == "Course"));
    }

    [Fact]
    public async Task A_sample_job_extracts_only_its_courses()
    {
        var (id, _) = await SavePageAsync("Fundamentals of programming.");
        var chat = new ScriptedChat(_ => Output(string.Empty));

        var result = await ExtractAsync(id, chat, courses: [$"csu:{_subject} 445"]);

        Assert.Equal((1, 1), (result.Records, chat.Calls));
    }

    [Fact]
    public async Task A_version_that_is_not_indexed_yet_is_retried_later()
    {
        var (id, _) = await SavePageAsync("Fundamentals of programming.", index: false);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ExtractAsync(id, new ScriptedChat(_ => Output(string.Empty))));
    }

    [Fact]
    public async Task Pages_outside_the_graph_and_removed_pages_are_handled()
    {
        var (id, _) = await IndexingHelpers.SaveAsync(fixture, "catalog", $"https://catalog.example/{Guid.NewGuid():N}", "<h1>Hi</h1><p>Not a catalog of the graph.</p>");

        Assert.Equal("Skipped", (await ExtractAsync(id, new ScriptedChat(_ => Output(string.Empty)))).Outcome);
    }

    private string PageUrl { get; } = $"https://catalog.colostate.edu/test/{Guid.NewGuid():N}";

    /// <summary>A CSU subject page with two course records; the second requires the first.</summary>
    private async Task<(Guid Id, int Version)> SavePageAsync(string firstDescription, bool index = true)
    {
        var html = $"""
            <h1>Testing ({_subject})</h1>
            <p>{_subject} 101 Programming Credits: 3 (3-0-0)</p>
            <p>Course Description: {firstDescription}Prerequisite: None.Term Offered: Fall.</p>
            <p>{_subject} 445 Machine Learning Credits: 4 (3-2-0)</p>
            <p>Course Description: Deep learning and pattern classification.Prerequisite: {_subject} 101 with a minimum grade of C.Terms Offered: Fall, Spring.</p>
            """;
        var saved = await IndexingHelpers.SaveAsync(fixture, Site, PageUrl, html);
        if (index)
        {
            await IndexAsync(saved.Id);
        }

        return saved;
    }

    private Task IndexAsync(Guid id) => IndexingHelpers.IndexAsync(fixture, Site, id, new CountingEmbedding());

    private async Task<ExtractResult> ExtractAsync(Guid id, ScriptedChat chat, decimal cap = 1_000_000m, IReadOnlyList<string>? courses = null)
    {
        await using var db = fixture.CreateContext();
        var extractor = new GraphExtractor(db, new TestModels(new CountingEmbedding(), chat),
            Options.Create(new ExtractionOptions { Enabled = true, MaxCostUsd = cap }), NullLogger<GraphExtractor>.Instance);
        return await extractor.ExtractAsync(new ExtractJob(id, 0, Guid.Empty, Site, PageUrl, Courses: courses), default);
    }

    private static string? Property(ExtractedFact fact, string name) =>
        JsonDocument.Parse(fact.PropertiesJson).RootElement.GetProperty(name).GetString();

    private static string Output(string requires) =>
        $$"""{"requires":[{{requires}}],"excludes":[],"crossListed":[],"replaces":[],"topics":[]}""";

    /// <summary>A model that answers from a script and counts its calls.</summary>
    internal sealed class ScriptedChat(Func<string, string> answer) : IChatModel
    {
        public const string Name = "scripted-model";

        public int Calls { get; private set; }

        public string Provider => "Test";

        public string Model => Name;

        public Task<ChatResponse> CompleteAsync(ChatRequest request, CancellationToken ct = default)
        {
            Calls++;
            Assert.Equal(GraphExtractor.Operation, request.Operation);
            Assert.NotNull(request.JsonSchema);
            return Task.FromResult(new ChatResponse(answer(request.Prompt), "end_turn", Name, new ModelUsage(100, 20)));
        }
    }
}
