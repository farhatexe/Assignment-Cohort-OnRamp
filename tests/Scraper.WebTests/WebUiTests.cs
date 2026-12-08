using System.Net;
using Scraper.Core.Content;
using Scraper.Web.Api;

namespace Scraper.WebTests;

public sealed class WebUiTests : IDisposable
{
    private readonly WebApp _app = new();

    public void Dispose() => _app.Dispose();

    // ---------- Login ----------

    [Fact]
    public async Task Anonymous_user_is_sent_to_login()
    {
        var response = await _app.Client().GetAsync("/");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/login", response.Headers.Location!.PathAndQuery);
    }

    [Fact]
    public async Task Wrong_password_shows_an_error()
    {
        _app.Api.Status("POST /auth/token", HttpStatusCode.Unauthorized);

        var response = await WebApp.PostFormAsync(_app.Client(), "/login", new() { ["UserName"] = "admin", ["Password"] = "bad" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Invalid user name or password", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Api_token_is_used_for_api_calls_but_not_exposed_to_the_browser()
    {
        var client = await _app.LoginAsync("viewer");

        var html = await client.GetStringAsync("/");

        Assert.DoesNotContain("viewer-token", html);
        Assert.Contains(_app.Api.Requests, r => r.Route == "GET /stats" && r.Token == "viewer-token");
    }

    [Fact]
    public async Task Logout_clears_the_session()
    {
        var client = await _app.LoginAsync("viewer");

        var response = await WebApp.PostFormAsync(client, "/", [], "/login?handler=Logout");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/")).StatusCode);
    }

    // ---------- Dashboard: viewer vs admin ----------

    [Fact]
    public async Task Viewer_sees_progress_queue_workers_and_errors_but_no_admin_controls()
    {
        var client = await _app.LoginAsync("viewer");

        var html = await client.GetStringAsync("/");

        Assert.Contains("jobs in queue", html);
        Assert.Contains("worker-abc123", html);             // active workers
        Assert.Contains("30 / 40", html);                   // crawl progress
        Assert.Contains("HTTP 503", html);                  // recent errors
        Assert.DoesNotContain("Start a crawl", html);
        Assert.DoesNotContain("Dead-letter queue", html);
        Assert.DoesNotContain(_app.Api.Requests, r => r.Route == "GET /dlq");
    }

    [Fact]
    public async Task Viewer_cannot_post_admin_actions()
    {
        var client = await _app.LoginAsync("viewer");

        var response = await WebApp.PostFormAsync(client, "/", new() { ["Start.Site"] = "books" }, "/?handler=Start");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/access-denied", response.Headers.Location!.PathAndQuery);
        Assert.DoesNotContain(_app.Api.Requests, r => r.Route == "POST /crawls");
    }

    [Fact]
    public async Task Admin_sees_start_form_and_dead_letters()
    {
        var client = await _app.LoginAsync("admin");

        var html = await client.GetStringAsync("/");

        Assert.Contains("Start a crawl", html);
        Assert.Contains("Books to Scrape", html);
        Assert.Contains("https://books.example/broken", html);
        Assert.Contains("Retry", html);
    }

    [Fact]
    public async Task Admin_starts_a_crawl()
    {
        _app.Api.Json("POST /crawls", Sample.Crawl, HttpStatusCode.Accepted);
        var client = await _app.LoginAsync("admin");

        var response = await WebApp.PostFormAsync(client, "/", new()
        {
            ["Start.Site"] = "books",
            ["Start.Mode"] = "Incremental",
            ["Start.MaxPages"] = "50",
        }, "/?handler=Start");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var call = Assert.Single(_app.Api.Requests, r => r.Route == "POST /crawls");
        Assert.Contains("\"site\":\"books\"", call.Body);
        Assert.Contains("\"mode\":\"Incremental\"", call.Body);
        Assert.Contains("\"maxPages\":50", call.Body);
        Assert.Contains("Started", await client.GetStringAsync("/"));
    }

    [Fact]
    public async Task Admin_retries_a_dead_letter()
    {
        _app.Api.Status("POST /dlq/77/retry", HttpStatusCode.Accepted);
        var client = await _app.LoginAsync("admin");

        var response = await WebApp.PostFormAsync(client, "/", [], "/?handler=Retry&id=77");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains(_app.Api.Requests, r => r.Route == "POST /dlq/77/retry");
    }

    [Fact]
    public async Task Live_handler_returns_only_the_refreshable_fragment()
    {
        var client = await _app.LoginAsync("viewer");

        var html = await client.GetStringAsync("/?handler=Live");

        Assert.DoesNotContain("<html", html);
        Assert.Contains("active workers", html);
    }

    // ---------- Error states ----------

    [Fact]
    public async Task Expired_api_token_logs_the_user_out()
    {
        var client = await _app.LoginAsync("viewer");
        _app.Api.Status("GET /stats", HttpStatusCode.Unauthorized);

        var response = await client.GetAsync("/");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("expired=True", response.Headers.Location!.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/search")).StatusCode); // cookie is gone
    }

    [Fact]
    public async Task Api_down_shows_an_error_instead_of_crashing()
    {
        var client = await _app.LoginAsync("viewer");
        _app.Api.Throw("GET /stats");

        var response = await client.GetAsync("/");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("The API is not reachable", await response.Content.ReadAsStringAsync());
    }

    // ---------- Search ----------

    [Fact]
    public async Task Search_shows_highlighted_snippets_and_passes_the_site_filter()
    {
        _app.Api.Json("GET /search", new SearchResult(
            [new SearchHit(Sample.DocId, "https://books.example/attic", "books", "A Light in the Attic & more",
                "a <mark>light</mark> in the &lt;attic&gt;", 0.9, 1, DateTimeOffset.UtcNow)],
            1, 1, 10));
        var client = await _app.LoginAsync("viewer");

        var html = await client.GetStringAsync("/search?q=light&site=books");

        Assert.Contains("<mark>light</mark>", html);                 // highlight kept
        Assert.Contains("&lt;attic&gt;", html);                       // page text stays encoded
        Assert.Contains("A Light in the Attic &amp; more", html);     // titles are encoded by Razor
        Assert.Contains($"/documents/{Sample.DocId}", html);
        var call = Assert.Single(_app.Api.Requests, r => r.Route == "GET /search");
        Assert.Contains("q=light", call.Query);
        Assert.Contains("site=books", call.Query);
    }

    [Fact]
    public async Task Search_with_no_results_says_so()
    {
        _app.Api.Json("GET /search", new SearchResult([], 0, 1, 10));
        var client = await _app.LoginAsync("viewer");

        Assert.Contains("No documents match", await client.GetStringAsync("/search?q=zzz"));
    }

    // ---------- Document page ----------

    [Fact]
    public async Task Document_page_shows_structure_source_and_version_history()
    {
        SetUpDocument();
        var client = await _app.LoginAsync("viewer");

        var html = await client.GetStringAsync($"/documents/{Sample.DocId}");

        Assert.Contains("https://books.example/attic", html);   // source URL
        Assert.Contains("<h3>Description</h3>", html);           // heading block (h1 of page -> h3 under title)
        Assert.Contains("<li>Poetry</li>", html);                // list block
        Assert.Contains("<td>a897fe39</td>", html);             // table block
        Assert.Contains("51.77", html);                          // site-specific field
        Assert.Contains("v2", html);
        Assert.Contains("v1", html);
        Assert.Contains("Next page", html);                      // links
    }

    [Fact]
    public async Task Old_version_can_be_viewed()
    {
        SetUpDocument();
        _app.Api.Json($"GET /documents/{Sample.DocId}/versions/1", new VersionDetail(
            1, "Old title", new string('b', 64), Sample.CrawlId, DateTimeOffset.UtcNow.AddDays(-1),
            [ContentBlock.ParagraphBlock("Price was 40")], new Dictionary<string, string>()));
        var client = await _app.LoginAsync("viewer");

        var html = await client.GetStringAsync($"/documents/{Sample.DocId}?version=1");

        Assert.Contains("Price was 40", html);
        Assert.Contains("older version", html);
    }

    [Fact]
    public async Task Title_is_shown_once_when_the_content_starts_with_it()
    {
        SetUpDocument();
        _app.Api.Json($"GET /documents/{Sample.DocId}", new DocumentDetail(
            Sample.DocId, Guid.NewGuid(), "books", "https://books.example/attic", "A Light in the Attic", 2, new string('a', 64),
            DateTimeOffset.UtcNow, false,
            [ContentBlock.HeadingBlock(1, "A  Light in the attic"), ContentBlock.ParagraphBlock("Poems.")],
            new Dictionary<string, string>()));
        var client = await _app.LoginAsync("viewer");

        var html = await client.GetStringAsync($"/documents/{Sample.DocId}");

        Assert.Contains("<h1>A Light in the Attic</h1>", html);
        Assert.DoesNotContain("<h2>A  Light in the attic</h2>", html); // the repeated heading block
        Assert.Contains("<p>Poems.</p>", html);
    }

    [Fact]
    public async Task Unknown_document_is_404()
    {
        var client = await _app.LoginAsync("viewer");
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/documents/{Guid.NewGuid()}")).StatusCode);
    }

    private void SetUpDocument()
    {
        _app.Api.Json($"GET /documents/{Sample.DocId}", new DocumentDetail(
            Sample.DocId, Guid.NewGuid(), "books", "https://books.example/attic", "A Light in the Attic", 2, new string('a', 64),
            DateTimeOffset.UtcNow, false,
            [
                ContentBlock.HeadingBlock(2, "Description"),
                ContentBlock.ListBlock(false, ["Poetry", "Shel Silverstein"]),
                ContentBlock.TableBlock(["UPC", "Value"], [["UPC", "a897fe39"]]),
            ],
            new Dictionary<string, string> { ["price"] = "£51.77" }));
        _app.Api.Json($"GET /documents/{Sample.DocId}/versions",
            new List<VersionSummary>
            {
                new(2, "A Light in the Attic", new string('a', 64), Sample.CrawlId, DateTimeOffset.UtcNow),
                new(1, "Old title", new string('b', 64), Sample.CrawlId, DateTimeOffset.UtcNow.AddDays(-1)),
            });
        _app.Api.Json($"GET /documents/{Sample.DocId}/links", new List<LinkInfo> { new("https://books.example/p2", "Next page", null) });
    }
}
