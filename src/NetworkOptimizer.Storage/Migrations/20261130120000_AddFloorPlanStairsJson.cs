using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <summary>
    /// Stairs drawn on a floor plan (floor plan editor, 3D map), as JSON beside the walls. Null = no stairs.
    /// </summary>
    public partial class AddFloorPlanStairsJson : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "StairsJson",
                table: "FloorPlans",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "StairsJson",
                table: "FloorPlans");
        }
    }
}