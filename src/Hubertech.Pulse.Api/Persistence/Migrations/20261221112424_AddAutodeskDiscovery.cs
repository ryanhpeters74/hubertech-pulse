using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hubertech.Pulse.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAutodeskDiscovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "State",
                table: "autodesk_feed_sources",
                newName: "LifecycleState");

            migrationBuilder.RenameIndex(
                name: "IX_autodesk_feed_sources_State",
                table: "autodesk_feed_sources",
                newName: "IX_autodesk_feed_sources_LifecycleState");

            migrationBuilder.AddColumn<int>(
                name: "AnswerCount",
                table: "autodesk_pulse_items",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsAnswered",
                table: "autodesk_pulse_items",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ScoreOrVotes",
                table: "autodesk_pulse_items",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HealedFromUrl",
                table: "autodesk_feed_sources",
                type: "TEXT",
                maxLength: 2048,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "HealedUtc",
                table: "autodesk_feed_sources",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OriginChannel",
                table: "autodesk_feed_sources",
                type: "TEXT",
                maxLength: 24,
                nullable: false,
                defaultValue: "RssAtom");

            migrationBuilder.AddColumn<string>(
                name: "SiteRootUrl",
                table: "autodesk_feed_sources",
                type: "TEXT",
                maxLength: 2048,
                nullable: true);

            // Additive backfill only: existing sources, items and snippets are kept as they are.
            migrationBuilder.Sql(
                """
                UPDATE autodesk_feed_sources SET OriginChannel = 'GitHubReleasesAtom'
                WHERE Kind = 'GitHubReleases'
                   OR (lower(FeedUrl) LIKE 'https://github.com/%' AND lower(FeedUrl) LIKE '%/releases.atom');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AnswerCount",
                table: "autodesk_pulse_items");

            migrationBuilder.DropColumn(
                name: "IsAnswered",
                table: "autodesk_pulse_items");

            migrationBuilder.DropColumn(
                name: "ScoreOrVotes",
                table: "autodesk_pulse_items");

            migrationBuilder.DropColumn(
                name: "HealedFromUrl",
                table: "autodesk_feed_sources");

            migrationBuilder.DropColumn(
                name: "HealedUtc",
                table: "autodesk_feed_sources");

            migrationBuilder.DropColumn(
                name: "OriginChannel",
                table: "autodesk_feed_sources");

            migrationBuilder.DropColumn(
                name: "SiteRootUrl",
                table: "autodesk_feed_sources");

            migrationBuilder.RenameColumn(
                name: "LifecycleState",
                table: "autodesk_feed_sources",
                newName: "State");

            migrationBuilder.RenameIndex(
                name: "IX_autodesk_feed_sources_LifecycleState",
                table: "autodesk_feed_sources",
                newName: "IX_autodesk_feed_sources_State");
        }
    }
}
