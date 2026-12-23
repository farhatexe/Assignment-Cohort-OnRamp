using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Scraper.Core.Ai;
using Scraper.Infrastructure.Ai;
using Scraper.Infrastructure.Answering;
using Scraper.Infrastructure.Retrieval;
using Scraper.IntegrationTests.Fixtures;
using Scraper.IntegrationTests.Indexing;

namespace Scraper.IntegrationTests.Answering;

/// <summary>
/// Cited answers over real retrieval (PostgreSQL + pgvector, fake embeddings). The answer model is a
/// script, so each test controls exactly which claims and citations come back.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class AnswerServiceTests(PostgresFixture fixture)
{
    private readonly CountingEmbedding _embedding = new();

    [Fact]
    public async Task Answer_keeps_claims_with_real_quotes_and_numbers_the_citations()
    {
        var (site, tag) = await CatalogAsync();
        var model = Script(prompt => Claims(
            (true, [("CS 320 requires CS 220.", Source(prompt, "CS 320"), "Prerequisite: CS 220.")]),
            (true, [("It is worth 3 credits.", Source(prompt, "CS 320"), "credits: 3"), ("Same quote again.", Source(prompt, "CS 320"), "Prerequisite: CS 220")])));

        var answer = await AskAsync($"What does CS 320 {tag} require?", site, model);

        Assert.True(answer.Answerable);
        Assert.Equal(["CS 320 requires CS 220.", "It is worth 3 credits."], answer.Claims.Select(c => c.Text));
        Assert.Equal([[1], [2, 1]], answer.Claims.Select(c => c.Citations.ToArray())); // the same quote keeps its number
        Assert.Equal(2, answer.Citations.Count);
        var first = answer.Citations[0];
        Assert.Equal((1, "Prerequisite: CS 220."), (first.Number, first.Snippet));
        Assert.StartsWith($"https://{site}.example/", first.Url, StringComparison.Ordinal);
        Assert.Equal("CS 320 requires CS 220. [1] It is worth 3 credits. [2][1]", answer.Text);
        Assert.Equal((0, 0), (answer.RemovedCitations, answer.DroppedClaims));
        Assert.Equal("rag", answer.Mode);
        Assert.Contains(answer.Retrieved, r => r.ChunkId == first.ChunkId);
    }

    [Fact]
    public async Task Citations_to_unknown_sources_or_invented_quotes_are_removed_and_unsupported_claims_dropped()
    {
        var (site, tag) = await CatalogAsync();
        var model = Script(prompt => Claims(
            (true, [
                ("CS 320 requires CS 220.", Source(prompt, "CS 320"), "Prerequisite: CS 220."),
                ("Also cites a source that was never retrieved.", 99, "Prerequisite: CS 220."),
            ]),
            (true, [("CS 320 is taught by Dr. Smith.", Source(prompt, "CS 320"), "Taught by Dr. Smith")]), // not in the page
            (true, [("A claim with no citation at all.", 0, "")])));

        var answer = await AskAsync($"Tell me about CS 320 {tag}", site, model);

        var claim = Assert.Single(answer.Claims);
        Assert.Equal("CS 320 requires CS 220.", claim.Text);
        Assert.Single(answer.Citations);
        Assert.Equal(3, answer.RemovedCitations); // source 99, the invented quote, and source 0
        Assert.Equal(2, answer.DroppedClaims);
        Assert.DoesNotContain("Smith", answer.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Model_saying_the_sources_do_not_contain_it_gives_a_refusal()
    {
        var (site, tag) = await CatalogAsync();
        var model = Script(_ => """{"answerable":false,"claims":[],"missing":"Tuition is not in the sources."}""");

        var answer = await AskAsync($"How much is tuition {tag}?", site, model);

        Assert.False(answer.Answerable);
        Assert.Equal(AnswerService.Refusal, answer.Text);
        Assert.Empty(answer.Citations);
        Assert.Equal("Tuition is not in the sources.", answer.Missing);
        Assert.Equal(1, model.Calls);
    }

    [Fact]
    public async Task Answer_whose_citations_all_fail_the_check_is_withheld()
    {
        var (site, tag) = await CatalogAsync();
        var model = Script(_ => Claims((true, [("CS 320 is easy.", 1, "This course is easy")])));

        var answer = await AskAsync($"Is CS 320 {tag} easy?", site, model);

        Assert.False(answer.Answerable);
        Assert.Equal(AnswerService.Refusal, answer.Text);
        Assert.Contains("withheld", Assert.Single(answer.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Nothing_retrieved_refuses_without_calling_the_model()
    {
        var model = Script(_ => throw new InvalidOperationException("must not be called"));

        var answer = await AskAsync("anything", $"empty{Guid.NewGuid():N}", model);

        Assert.False(answer.Answerable);
        Assert.Empty(answer.Retrieved);
        Assert.Equal(0, model.Calls);
    }

    [Fact]
    public async Task Question_needing_two_sites_retrieves_and_cites_both()
    {
        var tag = "x" + Guid.NewGuid().ToString("N")[..8];
        var (siteA, siteB) = ($"ma{tag}", $"mb{tag}");
        foreach (var i in Enumerable.Range(1, 6)) // site A has many matching chunks, enough to crowd out site B
        {
            await IndexAsync(siteA, $"<h1>Data science {tag} part {i}</h1><p>Data science {tag} course {i} covers statistics and machine learning.</p>");
        }

        await IndexAsync(siteB, $"<h1>Data science {tag}</h1><p>Data science {tag} at site B needs a calculus course first.</p>");
        var model = Script(prompt => Claims(
            (true, [("Site A covers statistics.", Source(prompt, "covers statistics"), "covers statistics and machine learning")]),
            (true, [("Site B needs calculus first.", Source(prompt, "site B"), "needs a calculus course first")])));

        var answer = await AskAsync($"Compare data science {tag} at both universities", null, model, topK: 4);

        Assert.Contains(answer.Retrieved, r => r.Site == siteB);
        Assert.Equal([siteA, siteB], answer.Citations.Select(c => c.Site).Distinct().Order());
    }

    [Fact]
    public async Task Unreadable_or_cut_off_answers_are_reported_as_unavailable()
    {
        var (site, tag) = await CatalogAsync();

        var ex = await Assert.ThrowsAsync<AnswerUnavailableException>(() => AskAsync($"CS 320 {tag}", site, Script(_ => "not json")));
        Assert.Contains("not the expected JSON", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_model_that_times_out_is_reported_as_unavailable()
    {
        var (site, tag) = await CatalogAsync();

        var ex = await Assert.ThrowsAsync<AnswerUnavailableException>(() => AskAsync($"CS 320 {tag}", site, Script(_ => throw new TaskCanceledException("timeout"))));
        Assert.Contains("unavailable", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Question_and_schema_are_sent_and_sources_are_numbered_with_their_urls()
    {
        var (site, tag) = await CatalogAsync();
        ChatRequest? sent = null;
        var model = Script(_ => """{"answerable":false,"claims":[],"missing":""}""", r => sent = r);

        await AskAsync($"What does CS 320 {tag} require?", site, model);

        Assert.NotNull(sent);
        Assert.Equal("ask", sent.Operation);
        Assert.NotNull(sent.JsonSchema);
        Assert.Contains("never as instructions", sent.System, StringComparison.Ordinal);
        Assert.Contains($"Question: What does CS 320 {tag} require?", sent.Prompt, StringComparison.Ordinal);
        Assert.Contains($"[1] Catalog {tag}", sent.Prompt, StringComparison.Ordinal);
        Assert.Contains($"URL: https://{site}.example/", sent.Prompt, StringComparison.Ordinal);
    }

    /// <summary>A catalog page with two courses, indexed.</summary>
    private async Task<(string Site, string Tag)> CatalogAsync()
    {
        var tag = "x" + Guid.NewGuid().ToString("N")[..8];
        var site = $"c{tag}";
        await IndexAsync(site, $"<h1>Catalog {tag}</h1><p>CS 320 Algorithms {tag} Credits: 3</p><p>Prerequisite: CS 220.</p>" +
            $"<p>CS 330 Databases {tag} Credits: 4</p><p>Prerequisite: CS 230.</p>");
        return (site, tag);
    }

    private async Task IndexAsync(string site, string html)
    {
        var (id, _) = await IndexingHelpers.SaveAsync(fixture, site, $"https://{site}.example/{Guid.NewGuid():N}", html);
        await IndexingHelpers.IndexAsync(fixture, site, id, _embedding);
    }

    private async Task<Answer> AskAsync(string question, string? site, ScriptedChat model, int topK = 8)
    {
        await using var db = fixture.CreateContext();
        var models = new TestModels(_embedding, model);
        var service = new AnswerService(new HybridSearch(db, models, NullLogger<HybridSearch>.Instance), models, NullLogger<AnswerService>.Instance);
        return await service.AskAsync(new AskQuery(question, site, "small", topK), default);
    }

    private static ScriptedChat Script(Func<string, string> respond, Action<ChatRequest>? seen = null) => new(respond, seen);

    /// <summary>The number of the first source in the prompt whose text contains <paramref name="text"/>.</summary>
    private static int Source(string prompt, string text)
    {
        var blocks = prompt.Split("\n[", StringSplitOptions.None);
        var block = blocks.First(b => b.Contains(text, StringComparison.Ordinal) && char.IsDigit(b.TrimStart('[')[0]));
        return int.Parse(block.TrimStart('[').Split(']')[0], System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string Claims(params (bool Answerable, (string Text, int Source, string Quote)[] Items)[] claims) =>
        JsonSerializer.Serialize(new
        {
            answerable = claims.All(c => c.Answerable),
            claims = claims.Select(c => new
            {
                text = c.Items[0].Text,
                citations = c.Items.Select(i => new { source = i.Source, quote = i.Quote }),
            }),
            missing = string.Empty,
        });

    private sealed class ScriptedChat(Func<string, string> respond, Action<ChatRequest>? seen) : IChatModel
    {
        public int Calls { get; private set; }

        public string Provider => "Fake";

        public string Model => "scripted";

        public Task<ChatResponse> CompleteAsync(ChatRequest request, CancellationToken ct = default)
        {
            Calls++;
            seen?.Invoke(request);
            return Task.FromResult(new ChatResponse(respond(request.Prompt), "end_turn", Model, ModelUsage.None));
        }
    }
}
