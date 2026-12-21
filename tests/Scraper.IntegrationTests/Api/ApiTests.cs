using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Scraper.Api;
using Scraper.Core.Content;
using Scraper.Core.Urls;
using Scraper.Data;
using Scraper.Data.Entities;
using Scraper.Data.Search;

namespace Scraper.IntegrationTests.Api;

[Collection(ApiCollection.Name)]
public sealed class ApiTests(ApiFixture api)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    // ---------- Authentication and roles ----------

    [Fact]
    public async Task Health_is_public_and_reports_queue_and_workers()
    {
        var client = await api.ClientAsync();

        var health = await client.GetFromJsonAsync<HealthResponse>("/health", Json);

        Assert.Equal("healthy", health!.Status);
        Assert.True(health.Database);
        Assert.True(health.Redis);
        Assert.NotNull(health.QueueLength);
    }

    [Theory]
    [InlineData("GET", "/documents")]
    [InlineData("GET", "/search?q=x")]
    [InlineData("GET", "/dlq")]
    [InlineData("POST", "/crawls")]
    [InlineData("GET", "/stats")]
    [InlineData("GET", "/export?site=books")]
    public async Task Every_endpoint_except_health_requires_a_token(string method, string path)
    {
        var client = await api.ClientAsync();
        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path) { Content = JsonContent.Create(new { }) });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Wrong_password_is_rejected()
    {
        var client = await api.ClientAsync();
        var response = await client.PostAsJsonAsync("/auth/token", new LoginRequest("admin", "nope"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Viewer_can_read_but_not_manage()
    {
        var viewer = await api.ClientAsync("viewer");

        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/documents")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/crawls")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/crawls", new StartCrawlRequest("books"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/dlq")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/dlq/1/retry", null)).StatusCode);
    }

    [Fact]
    public async Task Admin_can_use_viewer_endpoints_too()
    {
        var admin = await api.ClientAsync("admin");
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/documents")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/dlq")).StatusCode);
    }

    // ---------- Crawls ----------

    [Fact]
    public async Task Admin_starts_a_crawl_and_sees_its_progress()
    {
        var admin = await api.ClientAsync("admin");

        var response = await admin.PostAsJsonAsync("/crawls", new StartCrawlRequest("books", MaxPages: 5), Json);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var crawl = await response.Content.ReadFromJsonAsync<CrawlSummary>(Json);

        var progress = await admin.GetFromJsonAsync<CrawlProgress>($"/crawls/{crawl!.Id}", Json);
        Assert.Equal("Running", progress!.Crawl.Status);
        Assert.Equal(1, progress.Total);
        Assert.Equal(1, progress.Counts["Queued"]);
        Assert.Equal(5, progress.Crawl.MaxPages);

        var health = await admin.GetFromJsonAsync<HealthResponse>("/health", Json);
        Assert.True(health!.QueueLength!.Ready >= 1); // the start URL is waiting in RabbitMQ
    }

    [Fact]
    public async Task Invalid_crawl_requests_get_a_validation_problem()
    {
        var admin = await api.ClientAsync("admin");

        var response = await admin.PostAsJsonAsync("/crawls", new StartCrawlRequest("nope", MaxPages: 0), Json);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(problem.GetProperty("errors").TryGetProperty("site", out _));
        Assert.True(problem.GetProperty("errors").TryGetProperty("maxPages", out _));
    }

    [Fact]
    public async Task Unknown_crawl_is_404()
    {
        var viewer = await api.ClientAsync("viewer");
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/crawls/{Guid.NewGuid()}")).StatusCode);
    }

    // ---------- Documents, versions, links, raw pages ----------

    [Fact]
    public async Task Document_detail_versions_links_and_raw_html()
    {
        var url = $"https://books.example/item/{Guid.NewGuid():N}";
        await SaveAsync(url, "<h1>Dune</h1><p>Price 10</p><table><tr><th>A</th><th>B</th></tr><tr><td>1</td><td>2</td></tr></table><a href='/next'>Next</a>");
        await SaveAsync(url, "<h1>Dune</h1><p>Price 12</p><a href='/next'>Next</a>");

        var viewer = await api.ClientAsync("viewer");
        var list = await viewer.GetFromJsonAsync<Paged<DocumentSummary>>("/documents?site=books&pageSize=100", Json);
        var summary = Assert.Single(list!.Items, d => d.Url == url);
        Assert.Equal(2, summary.Version);

        var detail = await viewer.GetFromJsonAsync<DocumentDetail>($"/documents/{summary.Id}", Json);
        Assert.Contains(detail!.Blocks, b => b.Text == "Price 12");

        var versions = await viewer.GetFromJsonAsync<List<VersionSummary>>($"/documents/{summary.Id}/versions", Json);
        Assert.Equal([2, 1], versions!.Select(v => v.Version));

        var v1 = await viewer.GetFromJsonAsync<VersionDetail>($"/documents/{summary.Id}/versions/1", Json);
        Assert.Contains(v1!.Blocks, b => b.Text == "Price 10");
        Assert.Contains(v1.Blocks, b => b.Type == BlockTypes.Table && b.Rows![0][1] == "2");

        var links = await viewer.GetFromJsonAsync<List<LinkInfo>>($"/documents/{summary.Id}/links", Json);
        Assert.Equal("https://books.example/next", Assert.Single(links!).TargetUrl);

        var raw = await viewer.GetFromJsonAsync<RawPage>($"/pages/{summary.PageId}/raw", Json);
        Assert.Contains("Price 12", raw!.RawHtml);
        Assert.Equal(200, raw.StatusCode);
    }

    [Fact]
    public async Task Export_streams_one_document_per_line_with_its_older_versions()
    {
        var url = $"https://books.example/export/{Guid.NewGuid():N}";
        await SaveAsync(url, "<h1>Emma</h1><p>Price 7</p>");
        await SaveAsync(url, "<h1>Emma</h1><p>Price 9</p>");
        var single = $"https://books.example/export/{Guid.NewGuid():N}";
        await SaveAsync(single, "<h1>Persuasion</h1><p>Price 5</p>");

        var viewer = await api.ClientAsync("viewer");
        var response = await viewer.GetAsync("/export?site=books");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/x-ndjson", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("books.jsonl", response.Content.Headers.ContentDisposition!.FileName);
        var lines = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var docs = lines.Select(l => JsonSerializer.Deserialize<ExportedDocument>(l, Json)!).ToList();
        Assert.All(docs, d => Assert.Equal("books", d.Site));
        Assert.Equal(docs.Select(d => d.Url).Order(StringComparer.Ordinal), docs.Select(d => d.Url)); // URL order, no duplicates
        Assert.Equal(docs.Count, docs.Select(d => d.Id).Distinct().Count());

        var twoVersions = Assert.Single(docs, d => d.Url == url);
        Assert.Equal(2, twoVersions.Version);
        Assert.Contains(twoVersions.Blocks, b => b.Text == "Price 9");
        var v1 = Assert.Single(twoVersions.PreviousVersions);
        Assert.Equal(1, v1.Version);
        Assert.Contains(v1.Blocks, b => b.Text == "Price 7");
        Assert.Matches("^[0-9a-f]{64}$", twoVersions.ContentHash);

        Assert.Empty(Assert.Single(docs, d => d.Url == single).PreviousVersions);
    }

    [Fact]
    public async Task Export_requires_a_configured_site()
    {
        var viewer = await api.ClientAsync("viewer");
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync("/export")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync("/export?site=nope")).StatusCode);
    }

    [Fact]
    public async Task Paging_limits_are_enforced()
    {
        var viewer = await api.ClientAsync("viewer");

        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync("/documents?pageSize=500")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync("/documents?page=0")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync("/search")).StatusCode);
    }

    // ---------- Search ----------

    [Fact]
    public async Task Search_uses_the_full_text_index_with_highlights_site_filter_and_paging()
    {
        var token = "quokka" + Guid.NewGuid().ToString("N")[..6];
        await SaveAsync($"https://books.example/{token}/1", $"<h1>The {token} book</h1><p>All about the {token}.</p>");
        await SaveAsync($"https://books.example/{token}/2", $"<h1>Other</h1><p>Mentions {token}.</p>");
        await SaveAsync($"https://docs.example/{token}/3", $"<h1>Docs</h1><p>{token} docs.</p>", site: "docs");

        var viewer = await api.ClientAsync("viewer");

        var all = await viewer.GetFromJsonAsync<SearchResult>($"/search?q={token}", Json);
        Assert.Equal(3, all!.Total);
        Assert.Contains("<mark>", all.Items[0].SnippetHtml);

        var books = await viewer.GetFromJsonAsync<SearchResult>($"/search?q={token}&site=books", Json);
        Assert.Equal(2, books!.Total);
        Assert.All(books.Items, i => Assert.Equal("books", i.SiteKey));

        var page2 = await viewer.GetFromJsonAsync<SearchResult>($"/search?q={token}&page=2&pageSize=2", Json);
        Assert.Single(page2!.Items);
    }

    // ---------- Dead-letter queue ----------

    [Fact]
    public async Task Admin_lists_and_retries_dead_letters()
    {
        var url = $"https://books.example/broken/{Guid.NewGuid():N}";
        var crawlId = await api.WithScopeAsync(async sp =>
        {
            var store = sp.GetRequiredService<CrawlStore>();
            var crawl = await store.StartCrawlAsync("books", "Full", 10, 1, "test", default);
            await store.TryAddTaskAsync(crawl.Id, url, UrlNormalizer.Hash(url), 0, default);
            await store.AddDeadLetterAsync(crawl.Id, "books", url, UrlNormalizer.Hash(url), 0, 4, "HTTP 500", default);
            return crawl.Id;
        });

        var admin = await api.ClientAsync("admin");
        var dlq = await admin.GetFromJsonAsync<Paged<DeadLetterInfo>>("/dlq?pageSize=100", Json);
        var entry = Assert.Single(dlq!.Items, d => d.Url == url);
        Assert.Equal(4, entry.Attempts);
        Assert.Equal("HTTP 500", entry.LastError);
        Assert.Equal("Crawl", entry.Kind);
        var indexOnly = await admin.GetFromJsonAsync<Paged<DeadLetterInfo>>("/dlq?kind=Index&pageSize=100", Json);
        Assert.DoesNotContain(indexOnly!.Items, d => d.Url == url);

        Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsync($"/dlq/{entry.Id}/retry", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync("/dlq/999999999/retry", null)).StatusCode);

        var (dead, task) = await api.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<ScraperDbContext>();
            return (await db.DeadLetters.SingleAsync(d => d.Id == entry.Id),
                    await db.CrawlTasks.SingleAsync(t => t.CrawlId == crawlId));
        });
        Assert.Equal(DeadLetterStatus.Retried, dead.Status);
        Assert.Equal(CrawlTaskStatus.Queued, task.Status);
    }

    // ---------- Phase 2: model usage ----------

    [Fact]
    public async Task Admin_sees_model_usage_and_cost_per_role_and_model()
    {
        var model = $"test-model-{Guid.NewGuid():N}"[..40];
        await api.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<ScraperDbContext>();
            db.ModelCalls.AddRange(
                new ModelCall { At = DateTimeOffset.UtcNow, Role = "Judge", Operation = "grade", Provider = "Claude", Model = model, InputTokens = 100, OutputTokens = 10, CostUsd = 0.25m, Succeeded = true },
                new ModelCall { At = DateTimeOffset.UtcNow, Role = "Judge", Operation = "grade", Provider = "Claude", Model = model, InputTokens = 50, CostUsd = 0.5m, Succeeded = false, Error = "timeout" });
            return await db.SaveChangesAsync();
        });

        var usage = await (await api.ClientAsync("admin")).GetFromJsonAsync<UsageResponse>("/ai/usage", Json);
        var row = Assert.Single(usage!.ByModel, r => r.Model == model);
        Assert.Equal(("Judge", 2, 1, 150L, 10L, 0.75m), (row.Role, row.Calls, row.Failed, row.InputTokens, row.OutputTokens, row.CostUsd));
        Assert.True(usage.TotalCostUsd >= 0.75m);

        Assert.Equal(HttpStatusCode.Forbidden, (await (await api.ClientAsync("viewer")).GetAsync("/ai/usage")).StatusCode);
    }

    [Fact]
    public async Task Rebuild_queues_documents_that_are_not_indexed_and_status_counts_them()
    {
        var url = $"https://docs.example/rebuild/{Guid.NewGuid():N}";
        await SaveAsync(url, "<h1>Rebuild me</h1><p>Some text to index.</p>", site: "docs");
        var admin = await api.ClientAsync("admin");

        var rebuild = await admin.PostAsync("/index/rebuild?site=docs", null);
        var status = await admin.GetFromJsonAsync<IndexStatusResponse>("/index/status", Json);

        Assert.Equal(HttpStatusCode.Accepted, rebuild.StatusCode);
        Assert.True((await rebuild.Content.ReadFromJsonAsync<RebuildResponse>(Json))!.Queued >= 1);
        Assert.True(status!.Enabled);
        Assert.Equal(["small", "large"], status.Settings);
        var row = Assert.Single(status.Sites, r => r.Site == "docs" && r.Setting == "small");
        Assert.True(row.Documents >= 1);
        Assert.Equal(0, row.IndexedDocuments); // no indexer runs in this test: the jobs wait in index.jobs

        Assert.Equal(HttpStatusCode.Forbidden, (await (await api.ClientAsync("viewer")).PostAsync("/index/rebuild", null)).StatusCode);
    }

    [Fact]
    public async Task Graph_extraction_is_queued_listed_and_validated()
    {
        var url = $"https://catalog.colostate.edu/api-test/{Guid.NewGuid():N}";
        var subject = new string([.. Guid.NewGuid().ToString("N").Where(char.IsLetter).Take(4).Select(char.ToUpperInvariant)]);
        var result = await SaveAsync(url, $"<h1>T</h1><p>{subject} 101 Basics Credits: 3 (3-0-0)</p><p>Course Description: Basics.Prerequisite: None.</p>", site: "csu-catalog");
        await api.WithScopeAsync(sp => sp.GetRequiredService<Scraper.Infrastructure.Indexing.DocumentIndexer>()
            .IndexAsync(new Scraper.Core.Indexing.IndexJob(result.DocumentId!.Value, result.Version, Guid.Empty, "csu-catalog", url), default));
        await api.WithScopeAsync(sp => sp.GetRequiredService<Scraper.Infrastructure.Graph.GraphExtractor>()
            .ExtractAsync(new Scraper.Core.Graph.ExtractJob(result.DocumentId!.Value, result.Version, Guid.Empty, "csu-catalog", url), default));
        var admin = await api.ClientAsync("admin");
        var viewer = await api.ClientAsync("viewer");

        var queued = await admin.PostAsync("/graph/extract?site=csu-catalog", null);
        var listed = await viewer.GetFromJsonAsync<ExtractionListResponse>($"/graph/extractions?course=csu:{subject}%20101", Json);
        var status = await admin.GetFromJsonAsync<ExtractStatusResponse>("/graph/extract/status", Json);

        Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
        Assert.True((await queued.Content.ReadFromJsonAsync<ExtractQueuedResponse>(Json))!.Queued >= 1);
        Assert.Equal(2, listed!.Count);
        Assert.Contains(listed.Items, i => i.Model.StartsWith("fake:", StringComparison.Ordinal) && i.Status == "Accepted"); // never a paid call
        var rules = listed.Items.Single(i => i.Model == "rules");
        Assert.Contains(rules.Facts, f => f.Type == "Course" && f.From == $"csu:{subject} 101" && f.ChunkId is not null);
        Assert.True(status!.Enabled);
        Assert.Contains(status.Sites, s => s.Site == "csu-catalog" && s.Model == "rules");

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/graph/extract?site=nowhere", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/graph/extract?sample=0", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/graph/extract/compare?a=x&b=x")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/graph/extract/compare?a=claude-haiku-5-5&b=claude-opus-5-5")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/graph/extract", null)).StatusCode);
    }

    [Fact]
    public async Task The_graph_is_built_searched_and_walked()
    {
        var url = $"https://catalog.colostate.edu/api-graph/{Guid.NewGuid():N}";
        var subject = new string([.. Guid.NewGuid().ToString("N").Where(char.IsLetter).Take(4).Select(char.ToUpperInvariant)]);
        var result = await SaveAsync(url, $"<h1>Graph ({subject})</h1><p>{subject} 101 Basics Credits: 3 (3-0-0)</p><p>Course Description: Basics.Prerequisite: None.</p>", site: "csu-catalog");
        await api.WithScopeAsync(sp => sp.GetRequiredService<Scraper.Infrastructure.Indexing.DocumentIndexer>()
            .IndexAsync(new Scraper.Core.Indexing.IndexJob(result.DocumentId!.Value, result.Version, Guid.Empty, "csu-catalog", url), default));
        await api.WithScopeAsync(sp => sp.GetRequiredService<Scraper.Infrastructure.Graph.GraphExtractor>()
            .ExtractAsync(new Scraper.Core.Graph.ExtractJob(result.DocumentId!.Value, result.Version, Guid.Empty, "csu-catalog", url), default));
        var admin = await api.ClientAsync("admin");
        var viewer = await api.ClientAsync("viewer");

        var built = await admin.PostAsync("/graph/build?force=true", null);
        var status = await viewer.GetFromJsonAsync<GraphStatusResponse>("/graph/status", Json);
        var found = await viewer.GetFromJsonAsync<GraphSearchResponse>($"/graph/nodes?q={subject}101", Json);
        var around = await viewer.GetFromJsonAsync<Scraper.Infrastructure.Graph.Subgraph>(
            $"/graph/nodes/{Uri.EscapeDataString($"csu:{subject} 101")}/neighbors?depth=2", Json);

        Assert.Equal(HttpStatusCode.OK, built.StatusCode);
        Assert.Equal("Built", (await built.Content.ReadFromJsonAsync<Scraper.Infrastructure.Graph.GraphBuildResult>(Json))!.Outcome);
        Assert.True(status!.Nodes["Course"] >= 1);
        Assert.Null(status.LastBuild!.Error);
        Assert.Equal($"csu:{subject} 101", found!.Nodes[0].Key);
        Assert.Equal(["Course", "Department", "Institution"], around!.Nodes.Select(n => n.Type));
        Assert.Contains(around.Edges, e => e.Type == "IN_DEPARTMENT" && e.Evidence.Single().Url == url);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/graph/merges?sample=20")).StatusCode);
        var retrieval = await viewer.GetFromJsonAsync<JsonElement>($"/search/graph?q={subject}%20101%20basics", Json);
        Assert.Equal($"csu:{subject} 101", retrieval.GetProperty("seeds")[0].GetProperty("key").GetString());
        Assert.Equal(url, retrieval.GetProperty("chunks")[0].GetProperty("url").GetString()); // its own record first

        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync("/graph/nodes/csu%3ANOPE%20000/neighbors")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"/graph/nodes/csu/neighbors?depth=9&types=LIKES&direction=up")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync("/graph/nodes?q=")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/graph/build", null)).StatusCode);
    }

    [Fact]
    public async Task Rebuild_with_force_queues_documents_that_are_already_indexed()
    {
        var site = "f" + Guid.NewGuid().ToString("N")[..8];
        var result = await SaveAsync($"https://{site}.example/page", "<h1>Indexed</h1><p>Already indexed text.</p>", site: site);
        await api.WithScopeAsync(sp => sp.GetRequiredService<Scraper.Infrastructure.Indexing.DocumentIndexer>()
            .IndexAsync(new Scraper.Core.Indexing.IndexJob(result.DocumentId!.Value, result.Version, Guid.Empty, site, "unused"), default));
        var admin = await api.ClientAsync("admin");

        var normal = await (await admin.PostAsync($"/index/rebuild?site={site}", null)).Content.ReadFromJsonAsync<RebuildResponse>(Json);
        var forced = await (await admin.PostAsync($"/index/rebuild?site={site}&force=true", null)).Content.ReadFromJsonAsync<RebuildResponse>(Json);

        Assert.Equal((0, 1), (normal!.Queued, forced!.Queued));
    }

    [Fact]
    public async Task Hybrid_search_returns_chunks_with_scores_and_validates_its_input()
    {
        var tag = "h" + Guid.NewGuid().ToString("N")[..8];
        var result = await SaveAsync($"https://books.example/hybrid/{tag}", $"<h1>Shelf {tag}</h1><p>A book about lighthouses {tag}.</p>");
        await api.WithScopeAsync(sp => sp.GetRequiredService<Scraper.Infrastructure.Indexing.DocumentIndexer>()
            .IndexAsync(new Scraper.Core.Indexing.IndexJob(result.DocumentId!.Value, result.Version, Guid.Empty, "books", "unused"), default));
        var viewer = await api.ClientAsync("viewer");

        var found = await viewer.GetFromJsonAsync<HybridSearchResponse>($"/search/hybrid?q=lighthouses%20{tag}&site=books&setting=large", Json);

        var hit = found!.Items[0]; // other tests' pages may share a word and come after it
        Assert.Equal(($"https://books.example/hybrid/{tag}", "large", 1, 1), (hit.Url, found.Setting, hit.KeywordRank, hit.VectorRank));
        Assert.Contains("lighthouses", hit.Text, StringComparison.Ordinal);
        Assert.Empty(found.Warnings);

        var bad = await viewer.GetAsync("/search/hybrid?q=&setting=huge&limit=500");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var problem = await bad.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(problem.GetProperty("errors").TryGetProperty("q", out _));
        Assert.True(problem.GetProperty("errors").TryGetProperty("setting", out _));
        Assert.True(problem.GetProperty("errors").TryGetProperty("limit", out _));

        Assert.Equal(HttpStatusCode.Unauthorized, (await (await api.ClientAsync()).GetAsync($"/search/hybrid?q={tag}")).StatusCode);
    }

    [Fact]
    public async Task Ask_answers_with_a_checked_citation_and_validates_its_input()
    {
        var tag = "k" + Guid.NewGuid().ToString("N")[..8];
        var result = await SaveAsync($"https://books.example/ask/{tag}", $"<h1>Lighthouse {tag}</h1><p>The lighthouse {tag} opens at nine.</p>");
        await api.WithScopeAsync(sp => sp.GetRequiredService<Scraper.Infrastructure.Indexing.DocumentIndexer>()
            .IndexAsync(new Scraper.Core.Indexing.IndexJob(result.DocumentId!.Value, result.Version, Guid.Empty, "books", "unused"), default));
        var viewer = await api.ClientAsync("viewer");

        var response = await viewer.PostAsJsonAsync("/ask", new { question = $"When does the lighthouse {tag} open?", site = "books" });

        response.EnsureSuccessStatusCode();
        var answer = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(answer.GetProperty("answerable").GetBoolean()); // the fake model quotes source 1
        Assert.Equal("rag", answer.GetProperty("mode").GetString());
        var citation = answer.GetProperty("citations")[0];
        Assert.Equal($"https://books.example/ask/{tag}", citation.GetProperty("url").GetString());
        Assert.Contains("opens at nine", citation.GetProperty("snippet").GetString(), StringComparison.Ordinal);
        Assert.EndsWith("[1]", answer.GetProperty("text").GetString(), StringComparison.Ordinal);

        var bad = await viewer.PostAsJsonAsync("/ask", new { question = "", mode = "vector", setting = "huge", topK = 99 });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var errors = (await bad.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        Assert.All(new[] { "question", "mode", "setting", "topK" }, key => Assert.True(errors.TryGetProperty(key, out _), key));

        var graph = await (await viewer.PostAsJsonAsync("/ask", new { question = "anything", mode = "graph", site = "books" })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(("graph", false), (graph.GetProperty("mode").GetString(), graph.GetProperty("answerable").GetBoolean()));
        Assert.Equal(JsonValueKind.Array, graph.GetProperty("graph").GetProperty("seeds").ValueKind); // the subgraph used (here: none)

        Assert.Equal(HttpStatusCode.Unauthorized, (await (await api.ClientAsync()).PostAsJsonAsync("/ask", new { question = "x" })).StatusCode);
    }

    [Fact]
    public async Task Swagger_document_is_served()
    {
        var client = await api.ClientAsync();
        var doc = await client.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        Assert.True(doc.GetProperty("paths").TryGetProperty("/search", out _));
        Assert.True(doc.GetProperty("components").GetProperty("securitySchemes").TryGetProperty("Bearer", out _));
    }

    private Task<SaveResult> SaveAsync(string url, string html, string site = "books") => api.WithScopeAsync(async sp =>
    {
        var store = sp.GetRequiredService<CrawlStore>();
        var crawl = await store.StartCrawlAsync(site, "Full", 10, 1, "test", default);
        return await store.SaveFetchAsync(new FetchOutcome(
            crawl.Id, site, url, UrlNormalizer.Hash(url), 200, false, "Http", DateTimeOffset.UtcNow, 3,
            new Dictionary<string, string> { ["content-type"] = "text/html" }, html, null, null, HtmlCleaner.Clean(html, url)), default);
    });
}
