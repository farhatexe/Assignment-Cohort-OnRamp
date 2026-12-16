using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Scraper.Data.Search;

namespace Scraper.Data;

public enum DatabaseProvider
{
    PostgreSql,
    SqlServer,
}

/// <summary>
/// Picks the database from configuration:
///   Database__Provider = PostgreSql | SqlServer
///   ConnectionStrings__Scraper = ...
/// Each provider has its own migrations assembly because the generated SQL differs.
/// </summary>
public static class DatabaseSetup
{
    public const string PostgresMigrations = "Scraper.Migrations.PostgreSql";
    public const string SqlServerMigrations = "Scraper.Migrations.SqlServer";

    public static DatabaseProvider GetProvider(IConfiguration config) =>
        Enum.TryParse<DatabaseProvider>(config["Database:Provider"], ignoreCase: true, out var provider)
            ? provider
            : DatabaseProvider.PostgreSql;

    public static IServiceCollection AddScraperDatabase(this IServiceCollection services, IConfiguration config)
    {
        var provider = GetProvider(config);
        var connectionString = config.GetConnectionString("Scraper")
            ?? throw new InvalidOperationException("ConnectionStrings:Scraper is not configured.");

        services.AddDbContext<ScraperDbContext>(options => Configure(options, provider, connectionString));

        if (provider == DatabaseProvider.PostgreSql)
        {
            services.AddScoped<ISearchService, PostgresSearchService>();
        }
        else
        {
            services.AddScoped<ISearchService, SqlServerSearchService>();
        }

        services.AddScoped<CrawlStore>();
        return services;
    }

    public static void Configure(DbContextOptionsBuilder options, DatabaseProvider provider, string connectionString)
    {
        switch (provider)
        {
            case DatabaseProvider.PostgreSql:
                options.UseNpgsql(connectionString, o => o.MigrationsAssembly(PostgresMigrations).EnableRetryOnFailure().UseVector());
                break;
            case DatabaseProvider.SqlServer:
                options.UseSqlServer(connectionString, o => o.MigrationsAssembly(SqlServerMigrations).EnableRetryOnFailure());
                break;
        }
    }

    /// <summary>True when an insert failed because the row already exists (idempotent re-runs).</summary>
    public static bool IsUniqueViolation(DbUpdateException ex) => ex.InnerException switch
    {
        Npgsql.PostgresException pg => pg.SqlState == "23505",
        Microsoft.Data.SqlClient.SqlException sql => sql.Number is 2601 or 2627,
        _ => false,
    };
}
