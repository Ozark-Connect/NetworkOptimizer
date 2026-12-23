namespace NetworkOptimizer.Audit.Models;

/// <summary>
/// Fits a port recommendation to what UniFi lets the user change on that device's ports.
/// </summary>
public static class PortManagementNote
{
    public const string MobileOnly =
        "Make this change in the UniFi mobile app: Port Manager does not list the ports of a UX7 in AP mode.";

    public const string FixedVlansPort =
        "This port carries every VLAN, and UniFi can only enable or disable it. " +
        "Set it to Disabled, or connect a managed switch and set the VLANs on the switch's ports.";

    public const string FixedVlansDevice =
        "UniFi can't set a VLAN on this port, so connect the device through a managed switch.";

    /// <summary>
    /// The recommendation for a finding, adjusted when its port is configurable only in the mobile app
    /// or has no VLAN settings at all.
    /// </summary>
    public static string Apply(string recommendation, AuditIssue issue, IEnumerable<SwitchInfo> switches)
    {
        // A subnet mismatch is fixed on the client, not on the port
        if (issue.IsWireless || string.IsNullOrEmpty(issue.Port) || string.IsNullOrEmpty(issue.DeviceMac) ||
            issue.Type is IssueTypes.VlanSubnetMismatch or IssueTypes.WiredSubnetMismatch)
            return recommendation;

        var device = switches.FirstOrDefault(s =>
            string.Equals(s.MacAddress, issue.DeviceMac, StringComparison.OrdinalIgnoreCase));

        if (device?.HasMobileOnlyPorts == true)
            return Join(recommendation, MobileOnly);

        if (device?.HasFixedPortVlans == true)
        {
            return issue.Type switch
            {
                IssueTypes.AccessPortVlan => FixedVlansPort,
                IssueTypes.IotVlan or IssueTypes.CameraVlan => Join(recommendation, FixedVlansDevice),
                _ => recommendation
            };
        }

        return recommendation;
    }

    private static string Join(string recommendation, string note)
    {
        var text = recommendation.TrimEnd();
        if (text.Length == 0) return note;
        return text[^1] is '.' or '!' or '?' ? $"{text} {note}" : $"{text}. {note}";
    }
}
