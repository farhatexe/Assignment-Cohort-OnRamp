using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Scraper.Web.Api;

/// <summary>An API call failed. <see cref="Status"/> 401 means the session expired.</summary>
public sealed class ApiException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>
/// Typed client for Scraper.Api. The logged-in user's API token lives in their (encrypted)
/// auth cookie; it is attached as a Bearer header here and never sent to the browser.
/// </summary>
public sealed class ApiClient(HttpClient http, IHttpContextAccessor context)
{
    public const string TokenClaim = "access_token";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public async Task<LoginResponse?> LoginAsync(string userName, string password, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync("auth/token", new { userName, password }, Json, ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
        {
            return null;
        }

        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<LoginResponse>(Json, ct);
    }

    public Task<StatsResponse> GetStatsAsync(CancellationToken ct) => GetAsync<StatsResponse>("stats", ct);

    public Task<CrawlProgress> GetCrawlAsync(Guid id, CancellationToken ct) => GetAsync<CrawlProgress>($"crawls/{id}", ct);

    public Task<List<SiteInfo>> GetSitesAsync(CancellationToken ct) => GetAsync<List<SiteInfo>>("sites", ct);

    public Task<Paged<DeadLetterInfo>> GetDeadLettersAsync(CancellationToken ct) => GetAsync<Paged<DeadLetterInfo>>("dlq?pageSize=50", ct);

    public Task<SearchResult> SearchAsync(string q, string? site, int page, CancellationToken ct) =>
        GetAsync<SearchResult>($"search?q={Uri.EscapeDataString(q)}&site={Uri.EscapeDataString(site ?? string.Empty)}&page={page}&pageSize=10", ct);

    public Task<Paged<DocumentSummary>> GetDocumentsAsync(string? site, int page, CancellationToken ct) =>
        GetAsync<Paged<DocumentSummary>>($"documents?site={Uri.EscapeDataString(site ?? string.Empty)}&page={page}&pageSize=25", ct);

    public Task<DocumentDetail> GetDocumentAsync(Guid id, CancellationToken ct) => GetAsync<DocumentDetail>($"documents/{id}", ct);

    public Task<List<VersionSummary>> GetVersionsAsync(Guid id, CancellationToken ct) => GetAsync<List<VersionSummary>>($"documents/{id}/versions", ct);

    public Task<VersionDetail> GetVersionAsync(Guid id, int version, CancellationToken ct) =>
        GetAsync<VersionDetail>($"documents/{id}/versions/{version}", ct);

    public Task<List<LinkInfo>> GetLinksAsync(Guid id, CancellationToken ct) => GetAsync<List<LinkInfo>>($"documents/{id}/links", ct);

    /// <summary>One question: a paid answer-model call on the API side (rate-limited per user).</summary>
    public async Task<Answer> AskAsync(string question, string mode, string? site, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, "ask", new { question, mode, site = string.IsNullOrWhiteSpace(site) ? null : site }, ct);
        return (await response.Content.ReadFromJsonAsync<Answer>(Json, ct))!;
    }

    public Task<GraphSearchResponse> FindNodesAsync(string q, CancellationToken ct) =>
        GetAsync<GraphSearchResponse>($"graph/nodes?q={Uri.EscapeDataString(q)}&limit=20", ct);

    public Task<Subgraph> GetNeighborsAsync(string key, int depth, string? types, CancellationToken ct) =>
        GetAsync<Subgraph>($"graph/nodes/{Uri.EscapeDataString(key)}/neighbors?depth={depth}&limit=150&types={Uri.EscapeDataString(types ?? string.Empty)}", ct);

    public async Task<CrawlSummary> StartCrawlAsync(string site, string mode, int? maxPages, int? maxDepth, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, "crawls", new { site, mode, maxPages, maxDepth }, ct);
        return (await response.Content.ReadFromJsonAsync<CrawlSummary>(Json, ct))!;
    }

    public async Task RetryDeadLetterAsync(long id, CancellationToken ct)
    {
        using var _ = await SendAsync(HttpMethod.Post, $"dlq/{id}/retry", null, ct);
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, ct);
        return (await response.Content.ReadFromJsonAsync<T>(Json, ct))!;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        var token = context.HttpContext?.User.FindFirst(TokenClaim)?.Value;
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new ApiException(HttpStatusCode.ServiceUnavailable, "The API is not reachable: " + ex.Message);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            // HttpClient's own timeout, not the user leaving the page.
            throw new ApiException(HttpStatusCode.GatewayTimeout, "The API took too long to answer. Try again; a local model is slow when the PC is busy.");
        }

        await EnsureSuccessAsync(response, ct);
        return response;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var detail = await ReadProblemAsync(response, ct);
        response.Dispose();
        throw new ApiException(response.StatusCode, detail);
    }

    private static async Task<string> ReadProblemAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
            if (problem.TryGetProperty("errors", out var errors))
            {
                return string.Join(" ", errors.EnumerateObject().SelectMany(e => e.Value.EnumerateArray().Select(v => v.GetString())));
            }

            if (problem.TryGetProperty("detail", out var detail) && detail.GetString() is { Length: > 0 } text)
            {
                return text;
            }
        }
        catch (JsonException)
        {
            // not a problem+json body
        }

        return $"API returned {(int)response.StatusCode} {response.ReasonPhrase}";
    }
}
