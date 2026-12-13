using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <summary>
    /// The cable modem downstream power alert range, so a site whose ISP runs downstream hot can set its own.
    /// </summary>
    public partial class AddCmDsPowerThresholds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "CmDsPowerHighDbmv",
                table: "MonitoringSettings",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "CmDsPowerLowDbmv",
                table: "MonitoringSettings",
                type: "REAL",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CmDsPowerHighDbmv",
                table: "MonitoringSettings");

            migrationBuilder.DropColumn(
                name: "CmDsPowerLowDbmv",
                table: "MonitoringSettings");
        }
    }
}