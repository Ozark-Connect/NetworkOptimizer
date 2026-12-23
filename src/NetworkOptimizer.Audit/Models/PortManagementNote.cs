namespace NetworkOptimizer.Audit.Models;

/// <summary>
/// Says where to change a port that UniFi's Port Manager does not list.
/// </summary>
public static class PortManagementNote
{
    public const string MobileOnly =
        "Make this change in the UniFi mobile app: Port Manager does not list the ports of a UX7 in AP mode.";

    /// <summary>
    /// Adds the note to a recommendation when the finding is fixed on a port only the mobile app can configure.
    /// </summary>
    public static string Append(string recommendation, AuditIssue issue, IEnumerable<SwitchInfo> switches)
    {
        // A subnet mismatch is fixed on the client, not on the port
        if (issue.IsWireless || string.IsNullOrEmpty(issue.Port) || string.IsNullOrEmpty(issue.DeviceMac) ||
            issue.Type is IssueTypes.VlanSubnetMismatch or IssueTypes.WiredSubnetMismatch)
            return recommendation;

        var mobileOnly = switches.Any(s => s.HasMobileOnlyPorts &&
            string.Equals(s.MacAddress, issue.DeviceMac, StringComparison.OrdinalIgnoreCase));
        return mobileOnly ? $"{recommendation} {MobileOnly}".TrimStart() : recommendation;
    }
}
