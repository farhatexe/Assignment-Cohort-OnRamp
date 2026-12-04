using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Scraper.Migrations.PostgreSql.Migrations
{
    /// <summary>
    /// Full-text search for PostgreSQL: a generated tsvector column (title weighted A, body B)
    /// kept up to date by the database itself, plus a GIN index on it.
    /// </summary>
    public partial class AddFullTextSearch : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE "Documents" ADD COLUMN "SearchVector" tsvector
                    GENERATED ALWAYS AS (
                        setweight(to_tsvector('english', coalesce("Title", '')), 'A') ||
                        setweight(to_tsvector('english', coalesce("PlainText", '')), 'B')
                    ) STORED;
                """);
            migrationBuilder.Sql("""CREATE INDEX "IX_Documents_SearchVector" ON "Documents" USING GIN ("SearchVector");""");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_Documents_SearchVector";""");
            migrationBuilder.Sql("""ALTER TABLE "Documents" DROP COLUMN IF EXISTS "SearchVector";""");
        }
    }
}
