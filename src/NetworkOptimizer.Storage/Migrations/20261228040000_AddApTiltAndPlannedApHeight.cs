using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <inheritdoc />
    public partial class AddApTiltAndPlannedApHeight : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "TiltDeg",
                table: "ApLocations",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "TiltDeg",
                table: "PlannedAps",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<double>(
                name: "HeightM",
                table: "PlannedAps",
                type: "REAL",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TiltDeg",
                table: "ApLocations");

            migrationBuilder.DropColumn(
                name: "TiltDeg",
                table: "PlannedAps");

            migrationBuilder.DropColumn(
                name: "HeightM",
                table: "PlannedAps");
        }
    }
}
