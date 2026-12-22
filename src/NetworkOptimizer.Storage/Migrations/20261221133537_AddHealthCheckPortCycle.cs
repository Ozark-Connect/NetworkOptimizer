using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <inheritdoc />
    public partial class AddHealthCheckPortCycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Kind",
                table: "HealthCheckDefinitions",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "PortCycleOverrideJson",
                table: "HealthCheckDefinitions",
                type: "TEXT",
                maxLength: 8000,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PortCyclePortIdx",
                table: "HealthCheckDefinitions",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PortCycleStartedAt",
                table: "HealthCheckDefinitions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PortCycleSwitchMac",
                table: "HealthCheckDefinitions",
                type: "TEXT",
                maxLength: 50,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Kind",
                table: "HealthCheckDefinitions");

            migrationBuilder.DropColumn(
                name: "PortCycleOverrideJson",
                table: "HealthCheckDefinitions");

            migrationBuilder.DropColumn(
                name: "PortCyclePortIdx",
                table: "HealthCheckDefinitions");

            migrationBuilder.DropColumn(
                name: "PortCycleStartedAt",
                table: "HealthCheckDefinitions");

            migrationBuilder.DropColumn(
                name: "PortCycleSwitchMac",
                table: "HealthCheckDefinitions");
        }
    }
}
