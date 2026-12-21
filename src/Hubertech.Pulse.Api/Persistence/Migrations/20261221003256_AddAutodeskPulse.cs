using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hubertech.Pulse.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAutodeskPulse : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "autodesk_feed_sources",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    FeedUrl = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    DefaultProductsCsv = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    DefaultTagsCsv = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    ETag = table.Column<string>(type: "TEXT", maxLength: 512, nullable: true),
                    LastModifiedUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    LastSyncedUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    LastError = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    ItemCount = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_autodesk_feed_sources", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "autodesk_pulse_items",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    FeedSourceId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ExternalId = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                    Title = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    Url = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    Author = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    PublishedUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    FetchedUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    SummaryText = table.Column<string>(type: "TEXT", maxLength: 4000, nullable: false),
                    DetectedProductsCsv = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    DetectedVersionsCsv = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    TagsCsv = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false),
                    ContentHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    IsRead = table.Column<bool>(type: "INTEGER", nullable: false),
                    IsBookmarked = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_autodesk_pulse_items", x => x.Id);
                    table.ForeignKey(
                        name: "FK_autodesk_pulse_items_autodesk_feed_sources_FeedSourceId",
                        column: x => x.FeedSourceId,
                        principalTable: "autodesk_feed_sources",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "autodesk_snippets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    PulseItemId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Title = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Language = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Code = table.Column<string>(type: "TEXT", maxLength: 100000, nullable: false),
                    ProductsCsv = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    VersionsCsv = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Notes = table.Column<string>(type: "TEXT", maxLength: 4000, nullable: false),
                    CreatedUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_autodesk_snippets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_autodesk_snippets_autodesk_pulse_items_PulseItemId",
                        column: x => x.PulseItemId,
                        principalTable: "autodesk_pulse_items",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_autodesk_feed_sources_FeedUrl",
                table: "autodesk_feed_sources",
                column: "FeedUrl",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_autodesk_pulse_items_FeedSourceId_ExternalId",
                table: "autodesk_pulse_items",
                columns: new[] { "FeedSourceId", "ExternalId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_autodesk_pulse_items_IsRead",
                table: "autodesk_pulse_items",
                column: "IsRead");

            migrationBuilder.CreateIndex(
                name: "IX_autodesk_pulse_items_PublishedUtc",
                table: "autodesk_pulse_items",
                column: "PublishedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_autodesk_snippets_PulseItemId",
                table: "autodesk_snippets",
                column: "PulseItemId");

            // Full-text index over items. Rows are maintained explicitly by AutodeskFts inside the same
            // transaction as item writes. item_id holds the item Guid in EF Core's uppercase TEXT form.
            // tokenchars '#' keeps identifiers such as C# intact as a single token.
            migrationBuilder.Sql(
                """
                CREATE VIRTUAL TABLE autodesk_pulse_items_fts USING fts5(
                    item_id UNINDEXED,
                    title,
                    summary_text,
                    products,
                    tags,
                    author,
                    tokenize = "unicode61 remove_diacritics 2 tokenchars '#'"
                );
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TABLE IF EXISTS autodesk_pulse_items_fts;");

            migrationBuilder.DropTable(
                name: "autodesk_snippets");

            migrationBuilder.DropTable(
                name: "autodesk_pulse_items");

            migrationBuilder.DropTable(
                name: "autodesk_feed_sources");
        }
    }
}
