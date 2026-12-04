using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Scraper.Data;

namespace Scraper.Migrations.PostgreSql;

/// <summary>Used only by "dotnet ef migrations add" to build the model for PostgreSql.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<ScraperDbContext>
{
    public ScraperDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<ScraperDbContext>();
        DatabaseSetup.Configure(options, DatabaseProvider.PostgreSql, "Host=localhost;Database=scraper_design");
        return new ScraperDbContext(options.Options);
    }
}
