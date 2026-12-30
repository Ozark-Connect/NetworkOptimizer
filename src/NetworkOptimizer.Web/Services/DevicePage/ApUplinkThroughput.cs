using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.UniFi;
using static NetworkOptimizer.Storage.Services.MonitoringInfluxClient;

namespace NetworkOptimizer.Web.Services.DevicePage;

/// <summary>
/// Where an access point's throughput history is read: its uplink, as the 2D and 3D maps read it. Never the sum of
/// its interfaces: each SSID, VLAN, and mesh interface repeats traffic the uplink already carries.
/// </summary>
/// <param name="Mac">The access point.</param>
/// <param name="Mesh">Its uplink is a wireless backhaul.</param>
/// <param name="ParentMac">The upstream device whose port feeds a wired access point.</param>
/// <param name="ParentPorts">Every name that port's series are stored under.</param>
/// <param name="OwnPort">The access point's own end of a wired uplink, read when the upstream port has no history.</param>
public sealed record ApUplinkThroughput(string Mac, bool Mesh, string? ParentMac, IReadOnlyList<string> ParentPorts, string? OwnPort)
{
    /// <summary>Finds the uplink of <paramref name="ap"/> as the console reports it now.</summary>
    public static async Task<ApUplinkThroughput> ResolveAsync(NetworkOptimizerDbContext db, DiscoveredDevice ap, CancellationToken ct = default)
    {
        var mac = Normalize(ap.Mac);
        if (IsMesh(ap))
            return new(mac, true, null, [], null);

        List<string> ports = [];
        var parent = string.IsNullOrEmpty(ap.UplinkMac) ? null : Normalize(ap.UplinkMac);
        if (parent != null && ap.UplinkPort is > 0 and int port)
            // Every row on purpose, not the freshest: a renamed port keeps its older history under its older name.
            ports = await db.InterfaceNameMaps.AsNoTracking()
                .Where(m => m.DeviceMac.ToLower() == parent && m.PortNumber == port)
                .Select(m => m.IfName).Distinct().ToListAsync(ct);
        return new(mac, false, parent, ports.Where(n => !n.Contains('.')).ToList(), ap.UplinkInterface);
    }

    /// <summary>True for an access point whose uplink is a wireless backhaul.</summary>
    public static bool IsMesh(DiscoveredDevice ap) => string.Equals(ap.UplinkType, "wireless", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What the access point's radio does with the download and upload lines. Opposite on a mesh child on purpose: a wired
    /// one transmits downloads to its clients, a mesh child receives them from its parent.
    /// </summary>
    public static (string Down, string Up) RadioNames(bool mesh) => mesh ? ("RX", "TX") : ("TX", "RX");

    /// <summary>
    /// The history, from the clients' side as the maps' arrows are: DownloadBps goes toward the clients, UploadBps comes
    /// from them. <see cref="RadioNames"/> says which of them the radio transmits.
    /// </summary>
    public async Task<IReadOnlyList<WanRatePoint>> QueryAsync(MonitoringInfluxClient influx, DateTime from, DateTime to,
        TimeSpan? window = null, CancellationToken ct = default)
    {
        // Read at the access point's end, what comes in from upstream is what it passes on to its clients.
        if (Mesh) return await influx.QueryMeshUplinkThroughputAsync(Mac, from, to, window, ct);
        if (ParentMac != null && ParentPorts.Count > 0)
        {
            var upstream = await influx.QueryPortThroughputAsync(ParentMac, ParentPorts, from, to, window, ct);
            // The other end of the cable: what the upstream port sends is what the access point receives.
            if (upstream.Count > 0) return FromUpstreamPort(upstream);
        }
        return string.IsNullOrEmpty(OwnPort) ? [] : await influx.QueryPortThroughputAsync(Mac, [OwnPort], from, to, window, ct);
    }

    /// <summary>The upstream port's receive and send, turned to the access point's side.</summary>
    internal static List<WanRatePoint> FromUpstreamPort(IEnumerable<WanRatePoint> port) =>
        port.Select(p => p with { DownloadBps = p.UploadBps, UploadBps = p.DownloadBps }).ToList();

    /// <summary>Part of the sparkline cache key, where a list prints only its type.</summary>
    public override string ToString() => $"{Mac}/{Mesh}/{ParentMac}/{string.Join(",", ParentPorts)}/{OwnPort}";

    private static string Normalize(string mac) => mac.Trim().ToLowerInvariant().Replace('-', ':');
}
