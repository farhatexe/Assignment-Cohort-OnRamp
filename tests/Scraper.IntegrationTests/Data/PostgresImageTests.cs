using Microsoft.EntityFrameworkCore;
using Scraper.IntegrationTests.Fixtures;

namespace Scraper.IntegrationTests.Data;

/// <summary>Our PostgreSQL image (docker/postgres) has pgvector, which Phase 2 needs for embeddings.</summary>
[Collection(PostgresCollection.Name)]
public sealed class PostgresImageTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Pgvector_extension_is_available()
    {
        await using var db = fixture.CreateContext();
        await db.Database.ExecuteSqlRawAsync("CREATE EXTENSION IF NOT EXISTS vector");

        var distance = await db.Database
            .SqlQueryRaw<double>("SELECT '[1,2,3]'::vector <-> '[1,2,5]'::vector AS \"Value\"")
            .SingleAsync();

        Assert.Equal(2.0, distance, precision: 6);
    }
}
