using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <summary>
    /// A building's elevation in meters above the site datum: its floor 1 sits that high on the 3D map and in the
    /// heatmap. Null = 0.
    /// </summary>
    public partial class AddBuildingElevation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "ElevationM",
                table: "Buildings",
                type: "REAL",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ElevationM",
                table: "Buildings");
        }
    }
}
