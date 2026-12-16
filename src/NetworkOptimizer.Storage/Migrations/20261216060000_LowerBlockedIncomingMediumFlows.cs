using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <summary>
    /// Network 11.2 rates blocked internet scans as medium risk, which stored them as High. Those
    /// unsigned blocked incoming Traffic Flow events move to Low, as the normalizer now maps them.
    /// Down is a no-op: the rows the update touched cannot be told apart afterward.
    /// </summary>
    public partial class LowerBlockedIncomingMediumFlows : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql(
                "UPDATE ThreatEvents SET Severity = 2 " +
                "WHERE EventSource = 1 AND Action = 0 AND SignatureId = 0 AND Severity = 4 " +
                "AND RiskLevel = 'medium' AND Direction = 'incoming';");

        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
