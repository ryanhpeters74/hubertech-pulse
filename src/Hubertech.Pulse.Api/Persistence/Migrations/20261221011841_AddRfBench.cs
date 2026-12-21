using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hubertech.Pulse.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRfBench : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "rf_band_allocations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ModuleName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Label = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    StartHz = table.Column<long>(type: "INTEGER", nullable: false),
                    EndHz = table.Column<long>(type: "INTEGER", nullable: false),
                    Modulation = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    DipoleSuitability = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Notes = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_rf_band_allocations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "rf_log_entries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    CapturedUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    ModuleName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    FrequencyHz = table.Column<long>(type: "INTEGER", nullable: false),
                    Mode = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    GridLocator = table.Column<string>(type: "TEXT", maxLength: 6, nullable: true),
                    Latitude = table.Column<double>(type: "REAL", nullable: true),
                    Longitude = table.Column<double>(type: "REAL", nullable: true),
                    DistanceKm = table.Column<double>(type: "REAL", nullable: true),
                    BearingDeg = table.Column<double>(type: "REAL", nullable: true),
                    SnrDb = table.Column<double>(type: "REAL", nullable: true),
                    CallsignOrId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Notes = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    SourceFileName = table.Column<string>(type: "TEXT", maxLength: 260, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_rf_log_entries", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "rf_station_bookmarks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Url = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    FrequencyHz = table.Column<long>(type: "INTEGER", nullable: true),
                    Mode = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    GridLocator = table.Column<string>(type: "TEXT", maxLength: 6, nullable: true),
                    Notes = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    CreatedUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_rf_station_bookmarks", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_rf_band_allocations_ModuleName_Label",
                table: "rf_band_allocations",
                columns: new[] { "ModuleName", "Label" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_rf_band_allocations_StartHz",
                table: "rf_band_allocations",
                column: "StartHz");

            migrationBuilder.CreateIndex(
                name: "IX_rf_log_entries_CapturedUtc",
                table: "rf_log_entries",
                column: "CapturedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_rf_log_entries_FrequencyHz",
                table: "rf_log_entries",
                column: "FrequencyHz");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "rf_band_allocations");

            migrationBuilder.DropTable(
                name: "rf_log_entries");

            migrationBuilder.DropTable(
                name: "rf_station_bookmarks");
        }
    }
}
