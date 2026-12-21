using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hubertech.Pulse.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSourceHealth : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ConsecutiveFailures",
                table: "autodesk_feed_sources",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "DiscoveredVia",
                table: "autodesk_feed_sources",
                type: "TEXT",
                maxLength: 16,
                nullable: false,
                defaultValue: "Manual");

            migrationBuilder.AddColumn<int>(
                name: "LastHttpStatus",
                table: "autodesk_feed_sources",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "LastPublishedUtc",
                table: "autodesk_feed_sources",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "LastSuccessUtc",
                table: "autodesk_feed_sources",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "NextRetryUtc",
                table: "autodesk_feed_sources",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "QualityScore",
                table: "autodesk_feed_sources",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "State",
                table: "autodesk_feed_sources",
                type: "TEXT",
                maxLength: 16,
                nullable: false,
                defaultValue: "Active");

            migrationBuilder.AddColumn<long>(
                name: "StateChangedUtc",
                table: "autodesk_feed_sources",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "UserPinned",
                table: "autodesk_feed_sources",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            // Existing feeds keep their data: they start Active, and a past successful sync counts as the last success.
            migrationBuilder.Sql("UPDATE autodesk_feed_sources SET LastSuccessUtc = LastSyncedUtc WHERE LastSyncedUtc IS NOT NULL;");

            migrationBuilder.CreateIndex(
                name: "IX_autodesk_feed_sources_State",
                table: "autodesk_feed_sources",
                column: "State");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_autodesk_feed_sources_State",
                table: "autodesk_feed_sources");

            migrationBuilder.DropColumn(
                name: "ConsecutiveFailures",
                table: "autodesk_feed_sources");

            migrationBuilder.DropColumn(
                name: "DiscoveredVia",
                table: "autodesk_feed_sources");

            migrationBuilder.DropColumn(
                name: "LastHttpStatus",
                table: "autodesk_feed_sources");

            migrationBuilder.DropColumn(
                name: "LastPublishedUtc",
                table: "autodesk_feed_sources");

            migrationBuilder.DropColumn(
                name: "LastSuccessUtc",
                table: "autodesk_feed_sources");

            migrationBuilder.DropColumn(
                name: "NextRetryUtc",
                table: "autodesk_feed_sources");

            migrationBuilder.DropColumn(
                name: "QualityScore",
                table: "autodesk_feed_sources");

            migrationBuilder.DropColumn(
                name: "State",
                table: "autodesk_feed_sources");

            migrationBuilder.DropColumn(
                name: "StateChangedUtc",
                table: "autodesk_feed_sources");

            migrationBuilder.DropColumn(
                name: "UserPinned",
                table: "autodesk_feed_sources");
        }
    }
}
