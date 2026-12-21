using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Scraper.Api;
using Scraper.IntegrationTests.Fixtures;

namespace Scraper.IntegrationTests.Api;

/// <summary>The real API, hosted in memory, on real PostgreSQL + Redis + RabbitMQ containers.</summary>
public sealed class ApiFixture : IAsyncLifetime
{
    public const string AdminPassword = "admin-test-password";
    public const string ViewerPassword = "viewer-test-password";

    private readonly PostgresFixture _db = new();
    private readonly RedisFixture _redis = new();
    private readonly RabbitMqFixture _rabbit = new();
    private string _sitesFile = string.Empty;

    public WebApplicationFactory<Program> Factory { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_db.InitializeAsync(), _redis.InitializeAsync(), _rabbit.InitializeAsync());

        _sitesFile = Path.Combine(Path.GetTempPath(), $"sites-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(_sitesFile, """
            [
              { "key": "books", "name": "Books", "startUrls": ["https://books.example/"], "maxPages": 10, "maxDepth": 1 },
              { "key": "docs", "name": "Docs", "startUrls": ["https://docs.example/"], "fetchMode": "Browser" }
            ]
            """);

        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Database:Provider", "PostgreSql")
            .UseSetting("ConnectionStrings:Scraper", _db.ConnectionString)
            .UseSetting("ConnectionStrings:Redis", _redis.ConnectionString)
            .UseSetting("ConnectionStrings:RabbitMq", _rabbit.ConnectionString)
            .UseSetting("Crawler:SitesPath", _sitesFile)
            .UseSetting("Auth:JwtKey", "integration-tests-signing-key-0123456789")
            .UseSetting("Auth:AdminPassword", AdminPassword)
            .UseSetting("Auth:ViewerPassword", ViewerPassword)
            .UseSetting("Indexing:Enabled", "true")
            .UseSetting("Extraction:Enabled", "true") // jobs wait in extract.jobs: no worker runs in these tests
            .UseSetting("Ai:Embedding:Provider", "Fake") // no embedding server in the tests
            .UseSetting("Ai:Chat:Provider", "Fake")); // and never a paid model call

        _ = Factory.Server; // start the host (runs migrations + user seeding)
    }

    public async Task<HttpClient> ClientAsync(string? user = null)
    {
        var client = Factory.CreateClient();
        if (user is null)
        {
            return client;
        }

        var password = user == "admin" ? AdminPassword : ViewerPassword;
        var response = await client.PostAsJsonAsync("/auth/token", new LoginRequest(user, password));
        response.EnsureSuccessStatusCode();
        var login = await response.Content.ReadFromJsonAsync<LoginResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.AccessToken);
        return client;
    }

    public async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    public async Task DisposeAsync()
    {
        await Factory.DisposeAsync();
        await Task.WhenAll(_db.DisposeAsync(), _redis.DisposeAsync(), _rabbit.DisposeAsync());
        File.Delete(_sitesFile);
    }
}

[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<ApiFixture>
{
    public const string Name = "api";
}
