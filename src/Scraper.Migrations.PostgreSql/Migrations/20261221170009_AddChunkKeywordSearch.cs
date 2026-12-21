using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Scraper.Migrations.PostgreSql.Migrations
{
    /// <summary>
    /// Keyword search on chunks (Phase 2 hybrid search), built like Phase 1's search on documents:
    /// an english tsvector with a GIN index. A trigger fills it, because it needs the page title
    /// (from the chunk's document version), which a generated column cannot read: title weighted A,
    /// heading path and text weighted B. Existing chunks are filled by the UPDATE at the end.
    /// </summary>
    public partial class AddChunkKeywordSearch : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE "Chunks" ADD COLUMN "SearchVector" tsvector;

                CREATE FUNCTION chunks_search_vector() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    NEW."SearchVector" :=
                        setweight(to_tsvector('english', coalesce((
                            SELECT v."Title" FROM "DocumentVersions" v
                            WHERE v."DocumentId" = NEW."DocumentId" AND v."Version" = NEW."DocumentVersion"), '')), 'A') ||
                        setweight(to_tsvector('english', array_to_string(NEW."HeadingPath", ' ')), 'B') ||
                        setweight(to_tsvector('english', NEW."Text"), 'B');
                    RETURN NEW;
                END
                $$;

                CREATE TRIGGER "TR_Chunks_SearchVector"
                    BEFORE INSERT OR UPDATE OF "Text", "HeadingPath" ON "Chunks"
                    FOR EACH ROW EXECUTE FUNCTION chunks_search_vector();

                UPDATE "Chunks" SET "Text" = "Text";

                CREATE INDEX "IX_Chunks_SearchVector_Current" ON "Chunks" USING GIN ("SearchVector") WHERE "IsCurrent";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP INDEX IF EXISTS "IX_Chunks_SearchVector_Current";
                DROP TRIGGER IF EXISTS "TR_Chunks_SearchVector" ON "Chunks";
                DROP FUNCTION IF EXISTS chunks_search_vector();
                ALTER TABLE "Chunks" DROP COLUMN IF EXISTS "SearchVector";
                """);
        }
    }
}
