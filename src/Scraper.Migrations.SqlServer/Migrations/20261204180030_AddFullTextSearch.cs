using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Scraper.Migrations.SqlServer.Migrations
{
    /// <summary>
    /// Full-text search for SQL Server: a full-text catalog and a FULLTEXT INDEX on
    /// Documents(Title, PlainText). Requires the Full-Text Search feature (our SQL Server
    /// image installs mssql-server-fts). Full-text DDL cannot run inside a transaction.
    /// </summary>
    public partial class AddFullTextSearch : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "IF NOT EXISTS (SELECT 1 FROM sys.fulltext_catalogs WHERE name = 'ScraperCatalog') CREATE FULLTEXT CATALOG ScraperCatalog AS DEFAULT;",
                suppressTransaction: true);
            migrationBuilder.Sql(
                """
                CREATE FULLTEXT INDEX ON dbo.Documents (Title LANGUAGE 1033, PlainText LANGUAGE 1033)
                    KEY INDEX PK_Documents ON ScraperCatalog
                    WITH CHANGE_TRACKING AUTO;
                """,
                suppressTransaction: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FULLTEXT INDEX ON dbo.Documents;", suppressTransaction: true);
            migrationBuilder.Sql("DROP FULLTEXT CATALOG ScraperCatalog;", suppressTransaction: true);
        }
    }
}
