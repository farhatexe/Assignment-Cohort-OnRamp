using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Scraper.Migrations.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class DeadLettersForAllJobKinds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_DeadLetters_CrawlId_UrlHash",
                table: "DeadLetters");

            migrationBuilder.AddColumn<string>(
                name: "Kind",
                table: "DeadLetters",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Crawl"); // every existing dead letter is a crawl job

            migrationBuilder.AddColumn<string>(
                name: "Payload",
                table: "DeadLetters",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_DeadLetters_Kind_CrawlId_UrlHash",
                table: "DeadLetters",
                columns: new[] { "Kind", "CrawlId", "UrlHash" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_DeadLetters_Kind_CrawlId_UrlHash",
                table: "DeadLetters");

            migrationBuilder.DropColumn(
                name: "Kind",
                table: "DeadLetters");

            migrationBuilder.DropColumn(
                name: "Payload",
                table: "DeadLetters");

            migrationBuilder.CreateIndex(
                name: "IX_DeadLetters_CrawlId_UrlHash",
                table: "DeadLetters",
                columns: new[] { "CrawlId", "UrlHash" },
                unique: true);
        }
    }
}
