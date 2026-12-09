using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <summary>
    /// Per-WAN on/off for Adaptive SQM's morning and evening speedtests. The evening flag is nullable:
    /// null leaves it to the WAN's data cap.
    /// </summary>
    public partial class AddSqmSpeedtestEnabled : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "SpeedtestMorningEnabled",
                table: "SqmWanConfigurations",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "SpeedtestEveningEnabled",
                table: "SqmWanConfigurations",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SpeedtestMorningEnabled",
                table: "SqmWanConfigurations");

            migrationBuilder.DropColumn(
                name: "SpeedtestEveningEnabled",
                table: "SqmWanConfigurations");
        }
    }
}
