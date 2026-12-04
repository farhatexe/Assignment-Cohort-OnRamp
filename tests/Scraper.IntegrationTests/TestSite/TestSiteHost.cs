extern alias testsite;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Scraper.Core.Sites;
using Scraper.Infrastructure.Sites;
using testsite::Scraper.TestSite;

namespace Scraper.IntegrationTests.TestSite;

/// <summary>The real test site, hosted in memory (no port, no latency).</summary>
public sealed class TestSiteHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private TestSiteHost(WebApplication app) => _app = app;

    /// <summary>The site definitions we ship in config/sites.json.</summary>
    public static SiteDefinition ShippedSite(string key) =>
        SiteCatalog.Load("config/sites.json").Single(s => s.Key == key);

    public static async Task<TestSiteHost> StartAsync(string? pagesPath = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing",
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TestSite:LatencyMs"] = "0",
            ["TestSite:PagesPath"] = pagesPath ?? Path.Combine(AppContext.BaseDirectory, "pages"),
        });
        builder.Services.AddTestSite(builder.Configuration);

        var app = builder.Build();
        app.MapTestSite();
        await app.StartAsync();
        return new TestSiteHost(app);
    }

    public HttpMessageHandler Handler => _app.GetTestServer().CreateHandler();

    public RequestLog Log => _app.Services.GetRequiredService<RequestLog>();

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
