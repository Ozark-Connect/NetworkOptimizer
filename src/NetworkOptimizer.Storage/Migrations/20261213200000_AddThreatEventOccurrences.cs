using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <summary>
    /// Occurrences and LastSeen on threat events, so compaction can fold repeated Traffic Flow events
    /// of one hour into one row. Every existing row is a raw row: one occurrence, no LastSeen.
    /// </summary>
    public partial class AddThreatEventOccurrences : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Occurrences",
                table: "ThreatEvents",
                type: "INTEGER",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastSeen",
                table: "ThreatEvents",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Occurrences",
                table: "ThreatEvents");

            migrationBuilder.DropColumn(
                name: "LastSeen",
                table: "ThreatEvents");
        }
    }
}
