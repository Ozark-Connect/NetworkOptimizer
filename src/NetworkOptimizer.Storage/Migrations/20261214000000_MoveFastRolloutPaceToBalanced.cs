using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <summary>
    /// Every Firmware Rollout pace got faster, and Fast dropped the coverage rules. A site saved as
    /// Fast moves to Balanced, so none lands on a pace that can take all its Wi-Fi down at once
    /// without choosing it. Down is a no-op: a moved row cannot be told from one saved as Balanced.
    /// </summary>
    public partial class MoveFastRolloutPaceToBalanced : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("UPDATE FirmwareRolloutSettings SET SpacingProfile = 1 WHERE SpacingProfile = 2;");

        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}