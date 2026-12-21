using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hubertech.Pulse.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDeepRecipes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "recipe_seeds",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Url = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    MaxPagesPerCrawl = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 25),
                    LastCrawledUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    LastError = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_recipe_seeds", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "recipe_documents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    SeedId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CanonicalUrl = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    SourceDomain = table.Column<string>(type: "TEXT", maxLength: 253, nullable: false),
                    Title = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    Author = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    PublishedUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    CrawledUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    PrepMinutes = table.Column<int>(type: "INTEGER", nullable: true),
                    CookMinutes = table.Column<int>(type: "INTEGER", nullable: true),
                    TotalMinutes = table.Column<int>(type: "INTEGER", nullable: true),
                    YieldText = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    IngredientsJson = table.Column<string>(type: "TEXT", nullable: false),
                    InstructionsJson = table.Column<string>(type: "TEXT", nullable: false),
                    NotesText = table.Column<string>(type: "TEXT", maxLength: 4000, nullable: true),
                    HasStructuredJsonLd = table.Column<bool>(type: "INTEGER", nullable: false),
                    PreambleWordCount = table.Column<int>(type: "INTEGER", nullable: false),
                    TextToHtmlRatio = table.Column<double>(type: "REAL", nullable: false),
                    ScriptTagCount = table.Column<int>(type: "INTEGER", nullable: false),
                    ExternalLinkCount = table.Column<int>(type: "INTEGER", nullable: false),
                    TrackerHeuristicHits = table.Column<int>(type: "INTEGER", nullable: false),
                    AntiSeoScore = table.Column<double>(type: "REAL", nullable: false),
                    ScoreBreakdownJson = table.Column<string>(type: "TEXT", maxLength: 8000, nullable: false),
                    IsSaved = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_recipe_documents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_recipe_documents_recipe_seeds_SeedId",
                        column: x => x.SeedId,
                        principalTable: "recipe_seeds",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_recipe_documents_AntiSeoScore",
                table: "recipe_documents",
                column: "AntiSeoScore");

            migrationBuilder.CreateIndex(
                name: "IX_recipe_documents_CanonicalUrl",
                table: "recipe_documents",
                column: "CanonicalUrl",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_recipe_documents_SeedId",
                table: "recipe_documents",
                column: "SeedId");

            migrationBuilder.CreateIndex(
                name: "IX_recipe_documents_SourceDomain",
                table: "recipe_documents",
                column: "SourceDomain");

            migrationBuilder.CreateIndex(
                name: "IX_recipe_seeds_Url",
                table: "recipe_seeds",
                column: "Url",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "recipe_documents");

            migrationBuilder.DropTable(
                name: "recipe_seeds");
        }
    }
}
