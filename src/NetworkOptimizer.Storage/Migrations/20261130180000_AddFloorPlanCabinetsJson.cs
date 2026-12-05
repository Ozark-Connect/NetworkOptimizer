using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <summary>
    /// Cabinets drawn on a floor plan (floor plan editor, 3D map), as JSON beside the walls. Null = no cabinets.
    /// </summary>
    public partial class AddFloorPlanCabinetsJson : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CabinetsJson",
                table: "FloorPlans",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CabinetsJson",
                table: "FloorPlans");
        }
    }
}
