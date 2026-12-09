using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <summary>
    /// Each MLO mesh link's band, channel, width, and peak PHY rate in the hour.
    /// </summary>
    public partial class AddLanHealthMloRates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MloRatesJson",
                table: "LanHealthLinkHours",
                type: "TEXT",
                maxLength: 400,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MloRatesJson",
                table: "LanHealthLinkHours");
        }
    }
}
