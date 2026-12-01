using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <summary>
    /// A building's roof on the 3D map: its shape and covering. Null = Auto.
    /// </summary>
    public partial class AddBuildingRoof : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RoofCovering",
                table: "Buildings",
                type: "TEXT",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RoofShape",
                table: "Buildings",
                type: "TEXT",
                maxLength: 20,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RoofCovering",
                table: "Buildings");

            migrationBuilder.DropColumn(
                name: "RoofShape",
                table: "Buildings");
        }
    }
}
