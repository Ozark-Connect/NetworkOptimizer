using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Threats.Models;

namespace NetworkOptimizer.Threats.Blocking;

/// <summary>
/// A device on the site reaching an address on one of its public block lists: a likely infected device
/// calling a command server or a known-bad network. Allowed connections are the serious case; a blocked
/// attempt still says the device tried.
/// </summary>
public static class PublicListContact
{
    /// <summary>The event category that marks a public block list contact.</summary>
    public const string Category = "public-list";

    /// <summary>The list name of an address Automatic Blocking itself blocks outbound: the card that shows it.</summary>
    public const string OwnBlocks = "Blocked Sources";

    /// <summary>Id prefix of a connection the gateway itself opened, as its agent reported it.</summary>
    public const string GatewayOwnIdPrefix = "gateway-own:";

    /// <summary>Id prefix of a contact read from UniFi Network's flow records.</summary>
    public const string FlowIdPrefix = "flow-";

    /// <summary>How close a gateway agent's report and a flow record of the same connection are in time.</summary>
    public static readonly TimeSpan SameConnectionWindow = TimeSpan.FromMinutes(2);

    /// <summary>How close in time a CyberSecure (Suricata) event on the same pair counts as the same contact.</summary>
    public static readonly TimeSpan DuplicateWindow = TimeSpan.FromMinutes(10);

    /// <summary>
    /// A flow from a device on the site out to a public address. Judged by direction, not by a private
    /// source address: a LAN client on IPv6 uses a global one.
    /// </summary>
    public static bool IsCandidate(ThreatEvent e) =>
        e.EventSource == EventSource.TrafficFlow
        && string.Equals(e.Direction, "outgoing", StringComparison.OrdinalIgnoreCase)
        && NetworkUtilities.IsPublicIpAddress(e.DestIp);

    /// <summary>The list a tagged event names ("Reached an address on Feodo Tracker" gives "Feodo Tracker").</summary>
    public static string ListName(string signatureName) =>
        signatureName.Split(" on ", 2) is { Length: 2 } parts ? parts[1] : "a public block list";

    /// <summary>
    /// Whether <paramref name="e"/> got through by an outbound Blocking exception: traffic the user approved,
    /// so it raises no alert. A blocked attempt never qualifies.
    /// </summary>
    public static bool IsExcepted(ThreatEvent e, IEnumerable<BlockingException> exceptions) =>
        e.Action != ThreatAction.Blocked
        && exceptions.Any(x => x.Matches(ExceptionDirection.Outbound, e.SourceIp, e.DestIp, e.Protocol, e.DestPort));

    /// <summary>
    /// Marks <paramref name="e"/> as a contact with <paramref name="list"/> (null when the list is not known,
    /// as for a drop a gateway agent reported after the list changed). <paramref name="ownBlock"/>: the address is
    /// on no list, but Automatic Blocking blocks it outbound for a CyberSecure alert.
    /// </summary>
    public static void Tag(ThreatEvent e, PublicBlockList? list, bool ownBlock = false)
    {
        var name = list?.Name ?? (ownBlock ? OwnBlocks : "a public block list");
        e.Category = Category;
        e.SignatureName = e.Action == ThreatAction.Blocked
            ? $"Tried to reach an address on {name}"
            : $"Reached an address on {name}";
        e.KillChainStage = KillChainStage.PostExploitation;
        e.Severity = e.Action == ThreatAction.Blocked ? 4 : 5;
    }
}
