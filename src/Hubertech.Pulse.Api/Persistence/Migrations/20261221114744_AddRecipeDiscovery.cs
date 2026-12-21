using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hubertech.Pulse.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRecipeDiscovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "AvgAntiSeoScore",
                table: "recipe_seeds",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<int>(
                name: "ConsecutiveFailures",
                table: "recipe_seeds",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "DiscoveredVia",
                table: "recipe_seeds",
                type: "TEXT",
                maxLength: 16,
                nullable: false,
                defaultValue: "Manual");

            migrationBuilder.AddColumn<string>(
                name: "DomainHost",
                table: "recipe_seeds",
                type: "TEXT",
                maxLength: 253,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LastHttpStatus",
                table: "recipe_seeds",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "LastSuccessUtc",
                table: "recipe_seeds",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LifecycleState",
                table: "recipe_seeds",
                type: "TEXT",
                maxLength: 16,
                nullable: false,
                defaultValue: "Active");

            migrationBuilder.AddColumn<long>(
                name: "NextRetryUtc",
                table: "recipe_seeds",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RecipesYielded",
                table: "recipe_seeds",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "StateChangedUtc",
                table: "recipe_seeds",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "UserPinned",
                table: "recipe_seeds",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "recipe_discovery_queries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    QueryText = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    LastPageFetched = table.Column<int>(type: "INTEGER", nullable: false),
                    LastRunUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    LastError = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    RecipesFound = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_recipe_discovery_queries", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_recipe_seeds_DomainHost",
                table: "recipe_seeds",
                column: "DomainHost");

            migrationBuilder.CreateIndex(
                name: "IX_recipe_seeds_LifecycleState",
                table: "recipe_seeds",
                column: "LifecycleState");

            migrationBuilder.CreateIndex(
                name: "IX_recipe_discovery_queries_QueryText",
                table: "recipe_discovery_queries",
                column: "QueryText",
                unique: true);

            // Existing seeds keep every recipe; their yield and average come from what is already stored.
            // DomainHost is filled from each URL at the start of the next discovery run (RecipeDiscoveryOrchestrator).
            migrationBuilder.Sql(
                """
                UPDATE recipe_seeds SET
                    RecipesYielded = (SELECT COUNT(*) FROM recipe_documents d WHERE d.SeedId = recipe_seeds.Id),
                    AvgAntiSeoScore = COALESCE((SELECT ROUND(AVG(d.AntiSeoScore), 1) FROM recipe_documents d WHERE d.SeedId = recipe_seeds.Id), 0);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "recipe_discovery_queries");

            migrationBuilder.DropIndex(
                name: "IX_recipe_seeds_DomainHost",
                table: "recipe_seeds");

            migrationBuilder.DropIndex(
                name: "IX_recipe_seeds_LifecycleState",
                table: "recipe_seeds");

            migrationBuilder.DropColumn(
                name: "AvgAntiSeoScore",
                table: "recipe_seeds");

            migrationBuilder.DropColumn(
                name: "ConsecutiveFailures",
                table: "recipe_seeds");

            migrationBuilder.DropColumn(
                name: "DiscoveredVia",
                table: "recipe_seeds");

            migrationBuilder.DropColumn(
                name: "DomainHost",
                table: "recipe_seeds");

            migrationBuilder.DropColumn(
                name: "LastHttpStatus",
                table: "recipe_seeds");

            migrationBuilder.DropColumn(
                name: "LastSuccessUtc",
                table: "recipe_seeds");

            migrationBuilder.DropColumn(
                name: "LifecycleState",
                table: "recipe_seeds");

            migrationBuilder.DropColumn(
                name: "NextRetryUtc",
                table: "recipe_seeds");

            migrationBuilder.DropColumn(
                name: "RecipesYielded",
                table: "recipe_seeds");

            migrationBuilder.DropColumn(
                name: "StateChangedUtc",
                table: "recipe_seeds");

            migrationBuilder.DropColumn(
                name: "UserPinned",
                table: "recipe_seeds");
        }
    }
}
