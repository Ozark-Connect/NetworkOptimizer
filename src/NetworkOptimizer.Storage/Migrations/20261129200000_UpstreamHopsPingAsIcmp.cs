using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <summary>
    /// Access and transit targets that a UDP traceroute found were saved as UDP, but ping has no UDP
    /// mode (every prober sends an ICMP echo), so they ping as ICMP. Stores them as ICMP, keeping the
    /// trace mode that found them in DiscoveredProbeMode. Data only; a TCP target is untouched.
    /// </summary>
    public partial class UpstreamHopsPingAsIcmp : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ProbeMode: Icmp = 0, Udp = 2. TargetType: AccessIsp = 2, Transit = 3.
            migrationBuilder.Sql(
                "UPDATE MonitoringTargets SET DiscoveredProbeMode = COALESCE(DiscoveredProbeMode, 2), ProbeMode = 0 " +
                "WHERE ProbeMode = 2 AND TargetType IN (2, 3);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The rows found by UDP keep that in DiscoveredProbeMode, so they can go back.
            migrationBuilder.Sql(
                "UPDATE MonitoringTargets SET ProbeMode = 2 " +
                "WHERE ProbeMode = 0 AND DiscoveredProbeMode = 2 AND TargetType IN (2, 3);");
        }
    }
}