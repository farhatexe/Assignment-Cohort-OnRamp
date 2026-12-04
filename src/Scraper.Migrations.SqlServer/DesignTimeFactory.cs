using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Scraper.Data;

namespace Scraper.Migrations.SqlServer;

/// <summary>Used only by "dotnet ef migrations add" to build the model for SqlServer.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<ScraperDbContext>
{
    public ScraperDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<ScraperDbContext>();
        DatabaseSetup.Configure(options, DatabaseProvider.SqlServer, "Server=localhost;Database=scraper_design;TrustServerCertificate=true");
        return new ScraperDbContext(options.Options);
    }
}
