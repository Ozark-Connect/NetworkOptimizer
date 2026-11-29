using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <inheritdoc />
    public partial class AddTargetPauseOrigin : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PauseOrigin",
                table: "MonitoringTargets",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PauseReason",
                table: "MonitoringTargets",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PausedAt",
                table: "MonitoringTargets",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PausedBy",
                table: "MonitoringTargets",
                type: "TEXT",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ResumedOverOrigin",
                table: "MonitoringTargets",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PauseOrigin",
                table: "MonitoringTargets");

            migrationBuilder.DropColumn(
                name: "PauseReason",
                table: "MonitoringTargets");

            migrationBuilder.DropColumn(
                name: "PausedAt",
                table: "MonitoringTargets");

            migrationBuilder.DropColumn(
                name: "PausedBy",
                table: "MonitoringTargets");

            migrationBuilder.DropColumn(
                name: "ResumedOverOrigin",
                table: "MonitoringTargets");
        }
    }
}
