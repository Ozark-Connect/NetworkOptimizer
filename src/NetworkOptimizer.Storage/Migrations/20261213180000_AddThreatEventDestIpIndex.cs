using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <summary>
    /// An index on the destination address, so an IP drill-down (source OR destination) seeks both
    /// indexes instead of walking every event in the range.
    /// </summary>
    public partial class AddThreatEventDestIpIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_ThreatEvents_DestIp_Timestamp",
                table: "ThreatEvents",
                columns: new[] { "DestIp", "Timestamp" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ThreatEvents_DestIp_Timestamp",
                table: "ThreatEvents");
        }
    }
}
