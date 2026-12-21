using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Scraper.Migrations.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class AddGraphExtractions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "GraphExtractions",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentVersion = table.Column<int>(type: "integer", nullable: false),
                    SiteKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    CourseKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ChunkId = table.Column<long>(type: "bigint", nullable: true),
                    InputHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Model = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    PromptVersion = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Accepted = table.Column<int>(type: "integer", nullable: false),
                    Rejected = table.Column<int>(type: "integer", nullable: false),
                    RejectionsJson = table.Column<string>(type: "jsonb", nullable: true),
                    Output = table.Column<string>(type: "text", nullable: true),
                    FromCache = table.Column<bool>(type: "boolean", nullable: false),
                    IsCurrent = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RetiredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GraphExtractions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ExtractedFacts",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ExtractionId = table.Column<long>(type: "bigint", nullable: false),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentVersion = table.Column<int>(type: "integer", nullable: false),
                    Url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    ChunkId = table.Column<long>(type: "bigint", nullable: true),
                    Kind = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    Type = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    FromKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ToKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    PropertiesJson = table.Column<string>(type: "jsonb", nullable: false),
                    Span = table.Column<string>(type: "text", nullable: true),
                    Source = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    Model = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    IsCurrent = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExtractedFacts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ExtractedFacts_GraphExtractions_ExtractionId",
                        column: x => x.ExtractionId,
                        principalTable: "GraphExtractions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ExtractedFacts_DocumentId_IsCurrent",
                table: "ExtractedFacts",
                columns: new[] { "DocumentId", "IsCurrent" });

            migrationBuilder.CreateIndex(
                name: "IX_ExtractedFacts_ExtractionId",
                table: "ExtractedFacts",
                column: "ExtractionId");

            migrationBuilder.CreateIndex(
                name: "IX_ExtractedFacts_ToKey",
                table: "ExtractedFacts",
                column: "ToKey",
                filter: "\"IsCurrent\"");

            migrationBuilder.CreateIndex(
                name: "IX_ExtractedFacts_Type_FromKey",
                table: "ExtractedFacts",
                columns: new[] { "Type", "FromKey" },
                filter: "\"IsCurrent\"");

            migrationBuilder.CreateIndex(
                name: "IX_GraphExtractions_CourseKey_Model",
                table: "GraphExtractions",
                columns: new[] { "CourseKey", "Model" },
                filter: "\"IsCurrent\"");

            migrationBuilder.CreateIndex(
                name: "IX_GraphExtractions_DocumentId_Model_IsCurrent",
                table: "GraphExtractions",
                columns: new[] { "DocumentId", "Model", "IsCurrent" });

            migrationBuilder.CreateIndex(
                name: "IX_GraphExtractions_InputHash_Model_PromptVersion",
                table: "GraphExtractions",
                columns: new[] { "InputHash", "Model", "PromptVersion" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ExtractedFacts");

            migrationBuilder.DropTable(
                name: "GraphExtractions");
        }
    }
}
