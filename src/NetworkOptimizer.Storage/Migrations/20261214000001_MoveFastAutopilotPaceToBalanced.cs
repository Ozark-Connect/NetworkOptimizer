using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <summary>
    /// The standing Autopilot configuration keeps its own copy of the pace in AutopilotSettingsJson,
    /// and Autopilot plans from that copy, so a Fast saved there moves to Balanced as the column did.
    /// Down is a no-op for the same reason as MoveFastRolloutPaceToBalanced.
    /// </summary>
    public partial class MoveFastAutopilotPaceToBalanced : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql(
                "UPDATE FirmwareRolloutSettings " +
                "SET AutopilotSettingsJson = json_set(AutopilotSettingsJson, '$.SpacingProfile', 1) " +
                "WHERE json_valid(AutopilotSettingsJson) AND json_extract(AutopilotSettingsJson, '$.SpacingProfile') = 2;");

        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}