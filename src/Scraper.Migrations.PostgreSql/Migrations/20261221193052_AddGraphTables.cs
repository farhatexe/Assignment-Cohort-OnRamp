using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Scraper.Migrations.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class AddGraphTables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "GraphBuilds",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Watermark = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Model = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Facts = table.Column<int>(type: "integer", nullable: false),
                    Nodes = table.Column<int>(type: "integer", nullable: false),
                    Edges = table.Column<int>(type: "integer", nullable: false),
                    Merges = table.Column<int>(type: "integer", nullable: false),
                    Problems = table.Column<int>(type: "integer", nullable: false),
                    Error = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GraphBuilds", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "GraphMerges",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    NodeKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Rule = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    FormsJson = table.Column<string>(type: "jsonb", nullable: false),
                    PagesJson = table.Column<string>(type: "jsonb", nullable: false),
                    SpansJson = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GraphMerges", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "GraphNodes",
                columns: table => new
                {
                    Key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Type = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Institution = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: true),
                    Name = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    PropertiesJson = table.Column<string>(type: "jsonb", nullable: false),
                    Crawled = table.Column<bool>(type: "boolean", nullable: false),
                    Pages = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GraphNodes", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "GraphAliases",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    NodeKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Alias = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Normalized = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GraphAliases", x => x.Id);
                    table.ForeignKey(
                        name: "FK_GraphAliases_GraphNodes_NodeKey",
                        column: x => x.NodeKey,
                        principalTable: "GraphNodes",
                        principalColumn: "Key",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "GraphEdges",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Type = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    FromKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ToKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    PropertiesJson = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GraphEdges", x => x.Id);
                    table.ForeignKey(
                        name: "FK_GraphEdges_GraphNodes_FromKey",
                        column: x => x.FromKey,
                        principalTable: "GraphNodes",
                        principalColumn: "Key",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_GraphEdges_GraphNodes_ToKey",
                        column: x => x.ToKey,
                        principalTable: "GraphNodes",
                        principalColumn: "Key",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "GraphEvidence",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    EdgeId = table.Column<long>(type: "bigint", nullable: false),
                    FactId = table.Column<long>(type: "bigint", nullable: false),
                    Url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    ChunkId = table.Column<long>(type: "bigint", nullable: true),
                    Span = table.Column<string>(type: "text", nullable: true),
                    Source = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GraphEvidence", x => x.Id);
                    table.ForeignKey(
                        name: "FK_GraphEvidence_GraphEdges_EdgeId",
                        column: x => x.EdgeId,
                        principalTable: "GraphEdges",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GraphAliases_NodeKey_Normalized",
                table: "GraphAliases",
                columns: new[] { "NodeKey", "Normalized" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_GraphAliases_Normalized",
                table: "GraphAliases",
                column: "Normalized");

            migrationBuilder.CreateIndex(
                name: "IX_GraphEdges_FromKey_Type",
                table: "GraphEdges",
                columns: new[] { "FromKey", "Type" });

            migrationBuilder.CreateIndex(
                name: "IX_GraphEdges_ToKey_Type",
                table: "GraphEdges",
                columns: new[] { "ToKey", "Type" });

            migrationBuilder.CreateIndex(
                name: "IX_GraphEvidence_EdgeId",
                table: "GraphEvidence",
                column: "EdgeId");

            migrationBuilder.CreateIndex(
                name: "IX_GraphMerges_Rule",
                table: "GraphMerges",
                column: "Rule");

            migrationBuilder.CreateIndex(
                name: "IX_GraphNodes_Type_Institution",
                table: "GraphNodes",
                columns: new[] { "Type", "Institution" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GraphAliases");

            migrationBuilder.DropTable(
                name: "GraphBuilds");

            migrationBuilder.DropTable(
                name: "GraphEvidence");

            migrationBuilder.DropTable(
                name: "GraphMerges");

            migrationBuilder.DropTable(
                name: "GraphEdges");

            migrationBuilder.DropTable(
                name: "GraphNodes");
        }
    }
}
