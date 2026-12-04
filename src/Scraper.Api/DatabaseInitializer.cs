using Microsoft.EntityFrameworkCore;
using Scraper.Api.Auth;
using Scraper.Data;

namespace Scraper.Api;

/// <summary>
/// On start-up the API brings the database schema up to date (EF migrations of the configured
/// provider) and creates the admin/viewer users. It retries while the database container is still
/// booting. Workers wait for the API to be healthy, so they never see an empty schema.
/// </summary>
public static class DatabaseInitializer
{
    public static async Task InitializeAsync(IServiceProvider services, CancellationToken ct = default)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DatabaseInitializer));
        var config = services.GetRequiredService<IConfiguration>();
        if (!config.GetValue("Database:MigrateOnStartup", true))
        {
            return;
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var scope = services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<ScraperDbContext>();
                await db.Database.MigrateAsync(ct);
                await scope.ServiceProvider.GetRequiredService<UserService>().SeedAsync(ct);
                logger.LogInformation("Database ready ({Provider})", DatabaseSetup.GetProvider(config));
                return;
            }
            catch (Exception ex) when (attempt < 60 && !ct.IsCancellationRequested)
            {
                logger.LogWarning("Database not ready (attempt {Attempt}): {Message}", attempt, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
    }
}
