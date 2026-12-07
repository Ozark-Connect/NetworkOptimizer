using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <summary>
    /// The access point high-temperature alert threshold, now that AP Agents report the AP's CPU temperature.
    /// </summary>
    public partial class AddApTempHighC : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "ApTempHighC",
                table: "MonitoringSettings",
                type: "REAL",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ApTempHighC",
                table: "MonitoringSettings");
        }
    }
}
