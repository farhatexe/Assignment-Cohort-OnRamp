using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Images;
using Microsoft.EntityFrameworkCore;
using Scraper.Data;
using Scraper.Data.Search;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

namespace Scraper.IntegrationTests.Fixtures;

/// <summary>A real, migrated database in a throw-away container.</summary>
public abstract class DatabaseFixture : IAsyncLifetime
{
    public abstract DatabaseProvider Provider { get; }

    public string ConnectionString { get; protected set; } = string.Empty;

    public ScraperDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ScraperDbContext>();
        DatabaseSetup.Configure(options, Provider, ConnectionString);
        return new ScraperDbContext(options.Options);
    }

    public ISearchService CreateSearch(ScraperDbContext db) => Provider == DatabaseProvider.PostgreSql
        ? new PostgresSearchService(db)
        : new SqlServerSearchService(db);

    public async Task InitializeAsync()
    {
        ConnectionString = await StartAsync();
        await using var db = CreateContext();
        await db.Database.MigrateAsync();
    }

    public abstract Task DisposeAsync();

    protected abstract Task<string> StartAsync();
}

/// <summary>
/// Our database images, built from docker/ once per test run. Several fixtures start at the same
/// time (the shared one and the API's own); building the same tag twice in parallel can fail.
/// </summary>
internal static class TestImages
{
    private static readonly Lazy<Task<string>> Postgres = new(() => BuildAsync("docker/postgres", "scraper-postgres:test"));
    private static readonly Lazy<Task<string>> SqlServer = new(() => BuildAsync("docker/sqlserver", "scraper-sqlserver-fts:test"));

    /// <summary>PostgreSQL 17 (Alpine) + pgvector, as in docker-compose.</summary>
    public static Task<string> PostgresAsync() => Postgres.Value;

    /// <summary>SQL Server + Full-Text Search, as in docker-compose.</summary>
    public static Task<string> SqlServerAsync() => SqlServer.Value;

    private static async Task<string> BuildAsync(string directory, string name)
    {
        var image = new ImageFromDockerfileBuilder()
            .WithDockerfileDirectory(CommonDirectoryPath.GetGitDirectory(), directory)
            .WithName(name)
            .WithCleanUp(false)
            .Build();
        await image.CreateAsync();
        return image.FullName;
    }
}

public sealed class PostgresFixture : DatabaseFixture
{
    private PostgreSqlContainer? _container;

    public override DatabaseProvider Provider => DatabaseProvider.PostgreSql;

    public override async Task DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    protected override async Task<string> StartAsync()
    {
        _container = new PostgreSqlBuilder(await TestImages.PostgresAsync()).Build();
        await _container.StartAsync();
        return _container.GetConnectionString();
    }
}

public sealed class SqlServerFixture : DatabaseFixture
{
    private MsSqlContainer? _container;

    public override DatabaseProvider Provider => DatabaseProvider.SqlServer;

    public override async Task DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    protected override async Task<string> StartAsync()
    {
        _container = new MsSqlBuilder(await TestImages.SqlServerAsync()).Build();
        await _container.StartAsync();

        // The default connection string targets "master", where full-text search is not allowed.
        // Use our own database instead; EF migrations create it.
        return new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(_container.GetConnectionString())
        {
            InitialCatalog = "scraper",
        }.ConnectionString;
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}

[CollectionDefinition(Name)]
public sealed class SqlServerCollection : ICollectionFixture<SqlServerFixture>
{
    public const string Name = "sqlserver";
}
