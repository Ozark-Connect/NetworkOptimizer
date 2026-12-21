using System.Text;
using System.Text.RegularExpressions;
using NetworkOptimizer.Diagnostics.Models;

namespace NetworkOptimizer.Web.Services.Ssh;

/// <summary>
/// Builds and reads the gateway readout behind the Fast Roaming check: the switch chip's rule table and
/// any traffic control filter that already forwards 802.11r key frames. Pure string work with no I/O.
/// </summary>
public static partial class GatewayFastRoamingProbe
{
    private const string AclMarker = "###ACL";

    /// <summary>
    /// The read-only command for one round trip. Interfaces come from the check's own port layouts,
    /// and are still validated before they reach the command line.
    /// </summary>
    public static string BuildCommand(IEnumerable<string> interfaces)
    {
        var command = new StringBuilder($"echo '{AclMarker}'; swconfig dev switch0 get acl_table 2>&1; ");
        foreach (var name in interfaces.Where(GatewayShaperProbe.IsValidInterfaceName))
            command.Append($"echo '{GatewayShaperProbe.Marker} {name}'; tc filter show dev {name} ingress 2>&1; ");
        return command.Append("true").ToString();
    }

    /// <summary>
    /// Null unless the table lists at least one EtherType rule in the known format: an error, an empty
    /// table, or another switch chip's format says nothing about the rule, and must not clear the finding.
    /// </summary>
    public static FastRoamingGatewayState? Parse(string? output)
    {
        var sections = (output ?? string.Empty).Replace("\r", "").Split("###", StringSplitOptions.RemoveEmptyEntries);
        var acl = sections.FirstOrDefault(s => s.StartsWith("ACL\n", StringComparison.Ordinal));
        if (acl == null || !AclTablePattern().IsMatch(acl))
            return null;

        var forwarded = new HashSet<(string, string)>();
        foreach (var section in sections.Where(s => s.StartsWith("TC ", StringComparison.Ordinal)))
        {
            var from = section[3..].Split('\n')[0].Trim();
            foreach (var filter in section.Split("filter parent").Where(f => KeyFrameMatchPattern().IsMatch(f)))
            {
                if (RedirectPattern().Match(filter) is { Success: true } redirect)
                    forwarded.Add((from, redirect.Groups[1].Value));
            }
        }

        return new FastRoamingGatewayState
        {
            RulePresent = KeyFrameRulePattern().IsMatch(acl),
            ForwardedPairs = forwarded,
        };
    }

    [GeneratedRegex(@"^ETHER_TYPE:\s*0x[0-9A-F]{4}\b", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex AclTablePattern();

    [GeneratedRegex(@"ETHER_TYPE:\s*0x88B7", RegexOptions.IgnoreCase)]
    private static partial Regex KeyFrameRulePattern();

    /// <summary>u32's print of the EtherType match in a VLAN-tagged frame.</summary>
    [GeneratedRegex(@"match\s+000088b7/0000ffff\s+at\s+-4", RegexOptions.IgnoreCase)]
    private static partial Regex KeyFrameMatchPattern();

    [GeneratedRegex(@"Egress (?:Redirect|Mirror) to device ([\w.-]+)\)")]
    private static partial Regex RedirectPattern();
}
