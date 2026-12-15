using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <inheritdoc />
    public partial class AddApSiblingSignals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ApSiblingSignals",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ObserverMac = table.Column<string>(type: "TEXT", maxLength: 17, nullable: false),
                    SourceMac = table.Column<string>(type: "TEXT", maxLength: 17, nullable: false),
                    Band = table.Column<string>(type: "TEXT", maxLength: 10, nullable: false),
                    BucketDate = table.Column<DateTime>(type: "TEXT", nullable: false),
                    SignalDbm = table.Column<int>(type: "INTEGER", nullable: false),
                    SampleCount = table.Column<int>(type: "INTEGER", nullable: false),
                    LastSeenUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ApSiblingSignals", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ApSiblingSignals_BucketDate",
                table: "ApSiblingSignals",
                column: "BucketDate");

            migrationBuilder.CreateIndex(
                name: "IX_ApSiblingSignals_ObserverMac_SourceMac_Band_BucketDate",
                table: "ApSiblingSignals",
                columns: new[] { "ObserverMac", "SourceMac", "Band", "BucketDate" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ApSiblingSignals");
        }
    }
}
