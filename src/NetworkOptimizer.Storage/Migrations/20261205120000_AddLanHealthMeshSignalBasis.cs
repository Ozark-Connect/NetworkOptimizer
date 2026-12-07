using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <summary>
    /// The known firmware change that moved a mesh backhaul's signal reading onto another basis in the hour.
    /// </summary>
    public partial class AddLanHealthMeshSignalBasis : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MeshSignalBasis",
                table: "LanHealthLinkHours",
                type: "TEXT",
                maxLength: 20,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MeshSignalBasis",
                table: "LanHealthLinkHours");
        }
    }
}
