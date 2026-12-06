using System.Text.Json.Serialization;

namespace NetworkOptimizer.UniFi.Models;

/// <summary>
/// Represents the network path between the iperf3 server and a target device.
/// Used to calculate theoretical maximum throughput and identify bottlenecks.
/// </summary>
public class NetworkPath
{
    /// <summary>Source endpoint (the iperf3 server/container)</summary>
    public string SourceHost { get; set; } = "";

    /// <summary>MAC address of the source</summary>
    public string SourceMac { get; set; } = "";

    /// <summary>VLAN ID of the source network</summary>
    public int? SourceVlanId { get; set; }

    /// <summary>Name of the source network/VLAN</summary>
    public string? SourceNetworkName { get; set; }

    /// <summary>Destination endpoint (the device being tested)</summary>
    public string DestinationHost { get; set; } = "";

    /// <summary>MAC address of the destination</summary>
    public string DestinationMac { get; set; } = "";

    /// <summary>VLAN ID of the destination network</summary>
    public int? DestinationVlanId { get; set; }

    /// <summary>Name of the destination network/VLAN</summary>
    public string? DestinationNetworkName { get; set; }

    /// <summary>Ordered list of hops from source to destination</summary>
    public List<NetworkHop> Hops { get; set; } = new();

    /// <summary>Whether traffic must traverse the gateway for L3 routing (inter-VLAN)</summary>
    public bool RequiresRouting { get; set; }

    /// <summary>
    /// Whether the test was routed through the gateway. Read this, not <see cref="RequiresRouting"/>:
    /// results stored before the analyzer learned about gateway-resident servers set the flag there too.
    /// </summary>
    [JsonIgnore]
    public bool IsRouted => RequiresRouting && !ServerIsGateway;

    /// <summary>
    /// Whether the iperf3 server is the gateway itself (an agent-on-gateway install): the source is the
    /// gateway hop's own device, so the traffic ends there instead of being routed through it.
    /// </summary>
    [JsonIgnore]
    public bool ServerIsGateway => !string.IsNullOrEmpty(SourceMac) &&
        Hops.Any(h => h.Type == HopType.Gateway && string.Equals(h.DeviceMac, SourceMac, StringComparison.OrdinalIgnoreCase));

    /// <summary>Gateway device name if routing is required</summary>
    public string? GatewayDevice { get; set; }

    /// <summary>Gateway model for reference</summary>
    public string? GatewayModel { get; set; }

    /// <summary>
    /// Theoretical maximum throughput in Mbps.
    /// This is the minimum link speed found along the path.
    /// </summary>
    public int TheoreticalMaxMbps { get; set; }

    /// <summary>
    /// Realistic maximum throughput in Mbps.
    /// Accounts for protocol overhead (~6% for Ethernet/TCP).
    /// </summary>
    public int RealisticMaxMbps { get; set; }

    /// <summary>
    /// Human-readable description of the bottleneck.
    /// E.g., "100M link on Port 5 of Switch-Closet"
    /// </summary>
    public string? BottleneckDescription { get; set; }

    /// <summary>When this path was calculated</summary>
    public DateTime CalculatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Whether the path calculation succeeded</summary>
    public bool IsValid { get; set; } = true;

    /// <summary>Error message if path calculation failed</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// <see cref="ErrorMessage"/> value when the server endpoint couldn't be located
    /// on the site's topology. Callers with an alternate server address (e.g. the
    /// site agent's reported LAN IP) key their retry on this.
    /// </summary>
    public const string ServerPositionNotFoundError = "Could not determine server position in network";

    /// <summary>
    /// Number of switch hops in the path
    /// </summary>
    public int SwitchHopCount => Hops.Count(h => h.Type == HopType.Switch);

    /// <summary>
    /// Whether the path includes wireless segments (any AP)
    /// </summary>
    public bool HasWirelessSegment => Hops.Any(h => h.Type == HopType.AccessPoint);

    /// <summary>
    /// Whether the path includes an actual wireless connection.
    /// Checks the IsWirelessIngress/Egress properties which are set based on
    /// the actual UplinkType from UniFi, not just hop types.
    /// This correctly handles wired AP-to-AP backhaul (e.g., MoCA, Ethernet).
    /// Also includes backwards compatibility for old stored results where
    /// wireless clients were stored as HopType.Client.
    /// </summary>
    public bool HasWirelessConnection
    {
        get
        {
            // Check for explicit wireless indicators (new data format)
            if (Hops.Any(h => h.IsWirelessIngress || h.IsWirelessEgress || h.Type == HopType.WirelessClient))
                return true;

            // Backwards compatibility: Client -> AP pattern indicates wireless client
            // (old data stored wireless clients as HopType.Client without IsWireless flags)
            for (int i = 0; i < Hops.Count - 1; i++)
            {
                if (Hops[i].Type == HopType.Client && Hops[i + 1].Type == HopType.AccessPoint)
                    return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Whether there's a real bottleneck (a link slower than others in the path)
    /// </summary>
    public bool HasRealBottleneck { get; set; }

    /// <summary>
    /// Whether the target is a gateway device.
    /// Gateway tests have inherent CPU overhead and will show lower efficiency.
    /// </summary>
    public bool TargetIsGateway { get; set; }

    /// <summary>
    /// Whether the target is an access point.
    /// AP tests are CPU-limited; speeds above ~4.5 Gbps are considered good.
    /// </summary>
    public bool TargetIsAccessPoint { get; set; }

    /// <summary>
    /// Whether the target is a cellular modem (e.g., U-LTE, U-LTE-Pro).
    /// These devices are CPU-bound similar to APs.
    /// </summary>
    public bool TargetIsCellularModem { get; set; }

    /// <summary>
    /// Whether the path originates from outside the local network (VPN or WAN).
    /// External paths don't use inter-VLAN routing and shouldn't show gateway warnings.
    /// </summary>
    public bool IsExternalPath { get; set; }
}
