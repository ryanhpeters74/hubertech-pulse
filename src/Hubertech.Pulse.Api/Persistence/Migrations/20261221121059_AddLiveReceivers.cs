using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hubertech.Pulse.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddLiveReceivers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "rf_live_receivers",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ExternalKey = table.Column<string>(type: "TEXT", maxLength: 261, nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Url = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    Hostname = table.Column<string>(type: "TEXT", maxLength: 253, nullable: false),
                    Port = table.Column<int>(type: "INTEGER", nullable: false),
                    GridLocator = table.Column<string>(type: "TEXT", maxLength: 6, nullable: true),
                    Latitude = table.Column<double>(type: "REAL", nullable: true),
                    Longitude = table.Column<double>(type: "REAL", nullable: true),
                    CenterFrequencyHz = table.Column<long>(type: "INTEGER", nullable: true),
                    BandwidthHz = table.Column<long>(type: "INTEGER", nullable: true),
                    RangeStartHz = table.Column<long>(type: "INTEGER", nullable: true),
                    RangeEndHz = table.Column<long>(type: "INTEGER", nullable: true),
                    Users = table.Column<int>(type: "INTEGER", nullable: false),
                    MaxUsers = table.Column<int>(type: "INTEGER", nullable: false),
                    Software = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Backend = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Version = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Antenna = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    Source = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    IsOnline = table.Column<bool>(type: "INTEGER", nullable: false),
                    LatencyMs = table.Column<int>(type: "INTEGER", nullable: true),
                    LastCheckedUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    LastSeenUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    LastPushUtc = table.Column<long>(type: "INTEGER", nullable: true),
                    SuccessfulProbes24h = table.Column<int>(type: "INTEGER", nullable: false),
                    TotalProbes24h = table.Column<int>(type: "INTEGER", nullable: false),
                    ConsecutiveProbeFailures = table.Column<int>(type: "INTEGER", nullable: false),
                    UptimeWindowStartUtc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_rf_live_receivers", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_rf_live_receivers_ExternalKey",
                table: "rf_live_receivers",
                column: "ExternalKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_rf_live_receivers_IsOnline",
                table: "rf_live_receivers",
                column: "IsOnline");

            migrationBuilder.CreateIndex(
                name: "IX_rf_live_receivers_LastSeenUtc",
                table: "rf_live_receivers",
                column: "LastSeenUtc");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "rf_live_receivers");
        }
    }
}
