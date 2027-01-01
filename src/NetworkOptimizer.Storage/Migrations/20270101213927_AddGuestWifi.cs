using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <inheritdoc />
    public partial class AddGuestWifi : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "GuestWifiConnections",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    EventId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    At = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ClientMac = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    ClientName = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    ClientIp = table.Column<string>(type: "TEXT", maxLength: 45, nullable: true),
                    WlanId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ApMac = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true),
                    ApName = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    Status = table.Column<string>(type: "TEXT", maxLength: 48, nullable: false),
                    Success = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GuestWifiConnections", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "GuestWifiSignIns",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SignInId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ClientMac = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    ClientName = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    WlanId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    ApMac = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true),
                    StartedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    EndsAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    Bytes = table.Column<long>(type: "INTEGER", nullable: false),
                    IsReturning = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GuestWifiSignIns", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GuestWifiConnections_At",
                table: "GuestWifiConnections",
                column: "At");

            migrationBuilder.CreateIndex(
                name: "IX_GuestWifiConnections_ClientMac_At",
                table: "GuestWifiConnections",
                columns: new[] { "ClientMac", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_GuestWifiConnections_EventId",
                table: "GuestWifiConnections",
                column: "EventId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_GuestWifiSignIns_EndsAt",
                table: "GuestWifiSignIns",
                column: "EndsAt");

            migrationBuilder.CreateIndex(
                name: "IX_GuestWifiSignIns_SignInId",
                table: "GuestWifiSignIns",
                column: "SignInId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_GuestWifiSignIns_StartedAt",
                table: "GuestWifiSignIns",
                column: "StartedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GuestWifiConnections");

            migrationBuilder.DropTable(
                name: "GuestWifiSignIns");
        }
    }
}
