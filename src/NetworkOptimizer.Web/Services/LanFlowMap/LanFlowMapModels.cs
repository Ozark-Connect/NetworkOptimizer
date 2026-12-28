namespace NetworkOptimizer.Web.Services.LanFlowMap;

/// <summary>
/// One-shot snapshot the JS layer pulls when the map mounts. Contains everything
/// needed to render the topology, and seeds the initial live rates. Subsequent
/// updates come from the /live and /history endpoints.
/// </summary>
public class LanFlowMapSnapshot
{
    /// <summary>
    /// MAC -> display name for every client the console has seen recently, not just the connected
    /// ones. Lives on the snapshot rather than on the service because the service is scoped: the
    /// request that serves a historic instant is a different instance from the one that built the
    /// snapshot, so instance state would read empty there.
    /// </summary>
    public Dictionary<string, string> RecentClientNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// MAC -> last known address for recently seen clients, so a leaf the console is not currently
    /// listing still opens on double-click. Same reason it lives on the snapshot. Server-side only:
    /// the addresses reach the browser on the nodes that need them, not as a roster of everything
    /// the console has seen.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<string, string> RecentClientIps { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public DateTime GeneratedAt { get; set; }
    public List<LanNode> Nodes { get; set; } = new();
    public List<LanLink> Links { get; set; } = new();
    public List<LanCloud> Clouds { get; set; } = new();
    public Dictionary<string, LinkLiveRates> LiveRates { get; set; } = new();
    public List<SpeedTestOverlayItem> SpeedTests { get; set; } = new();
    public LanFlowMapBounds Bounds { get; set; } = new();
    public List<LanBuilding> Buildings { get; set; } = new();
    public Dictionary<string, string> MaterialColors { get; set; } = new();

    /// <summary>
    /// Band ("2.4", "5", "6") -> its signal ramp (SignalClassification.GetSignalGradient), strongest first. The Wi-Fi
    /// heatmap colors each Wi-Fi client by its own band's ramp at its signal.
    /// </summary>
    public Dictionary<string, List<WiFi.Models.HeatmapStop>> SignalStops { get; set; } = new[] { "2.4", "5", "6" }
        .ToDictionary(b => b, b => WiFi.Helpers.SignalClassification.GetSignalGradient(b)
            .Select(s => new WiFi.Models.HeatmapStop { Dbm = s.Dbm, Hex = s.Hex }).ToList());

    /// <summary>Interface name of the primary WAN (e.g. "wan"). The JS layer
    /// uses this to route speed test results that don't carry a WanNetworkGroup.</summary>
    public string? PrimaryWanInterface { get; set; }

    /// <summary>Linux interface names of gateway WAN ports (e.g. ["eth6"]).
    /// Server-side only; used by the historic endpoint to query InfluxDB.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> WanIfNames { get; set; } = new();

    /// <summary>
    /// Saved placements by MAC, already projected into scene coordinates. Server-side only: the
    /// historic pass rebuilds clients that are not connected now, and without this they would be
    /// laid out by the force engine even when the user has placed them - the projection depends on
    /// a centre and scale computed during this build, so it cannot be redone later.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<string, LanPlacement> AnchorsByMac { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Saved WAN globe positions by <see cref="LanFlowMapService.WanGlobeKey"/>, projected like <see cref="AnchorsByMac"/>.
    /// Server-side only: each access cloud takes its own as <see cref="LanCloud.Placement"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<string, LanPlacement> GlobeAnchors { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Interface name map per (device MAC, port number). Server-side only: a wired client rebuilt
    /// for a historic instant has no snapshot link, so this is how it finds its port's rate series,
    /// label, and speed.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<(string mac, int port), NetworkOptimizer.Storage.Models.InterfaceNameMap> PortNameMaps { get; set; } = new();
}

public enum LanNodeKind
{
    Gateway = 0,
    Switch = 1,
    AccessPoint = 2,
    WiredClient = 3,
    WifiClient = 4,
    Cloud = 5,
    /// <summary>Synthetic grouping node inserted when multiple wired clients share
    /// one physical switch port (e.g. a server exposing many VLAN sub-interfaces,
    /// each with its own MAC). The hub absorbs the port link from the parent
    /// switch (so the port's rate flows through it) and the member clients hang
    /// off it as zero-rate logical leaves.</summary>
    VirtualHub = 6,
}

/// <summary>One link of a multi-link backhaul: its band ("2.4", "5", "6") and signal in dBm.</summary>
public record LanLinkSignal(string Band, int SignalDbm);

public enum LanPlacementSource
{
    /// <summary>No placement hint - layout engine decides.</summary>
    Layout = 0,
    /// <summary>Anchored to a real coordinate from ApMapService (AP placement is ours, not UniFi).</summary>
    Anchor = 1,
    /// <summary>Interpolated from neighbours (spec 3.4 "marked as inferred").</summary>
    Interpolated = 2,
}

public class LanNode
{
    public required string Id { get; set; }
    public required LanNodeKind Kind { get; set; }

    public string? Mac { get; set; }
    public string? Ip { get; set; }
    public string? Name { get; set; }
    public string? Model { get; set; }
    public string? ParentId { get; set; }

    public LanPlacement? Placement { get; set; }

    /// <summary>Access cloud only: the key its position saves and resets under (<see cref="LanFlowMapService.WanGlobeKey"/>).</summary>
    public string? PlacementKey { get; set; }

    /// <summary>Mount type ("ceiling", "wall", "desktop") of an AP or a Wi-Fi gateway: its height and pose.</summary>
    public string? MountType { get; set; }

    /// <summary>
    /// Compass bearing (0 = north, clockwise) a placed AP's orientation arrow points to, away from
    /// the face of the AP. A placed Wi-Fi gateway has one too. Null for one not placed on the map and for every other node.
    /// </summary>
    public int? OrientationDeg { get; set; }

    /// <summary>Degrees a placed AP's face points below level on a wall or pole (negative: above). 0 for every other node.</summary>
    public int TiltDeg { get; set; }

    /// <summary>A client body's longest side on the 3D map at closest zoom, in metres (<see cref="ClientIcons.ClientBody"/>). Null for every other node.</summary>
    public double? BodySizeM { get; set; }

    /// <summary>A client's depth class on the 3D map (<see cref="ClientIcons.ClientBodyDepth"/>). Null as <see cref="BodySizeM"/>.</summary>
    public int? BodyDepth { get; set; }

    /// <summary>Whether a client stands or hangs against a wall (a TV, a sound bar, a big appliance): the 3D map turns it parallel to the nearest one.</summary>
    public bool WallFlat { get; set; }

    /// <summary>Whether the device responded to our last poll (for dimming offline nodes).</summary>
    public bool Online { get; set; } = true;

    /// <summary>When the console saw a wired client connect, so a link sample from before it is not held against it.</summary>
    public DateTime? ConnectedAt { get; set; }

    /// <summary>WiFi client band ("2.4", "5", "6") if Kind = WifiClient.</summary>
    public string? Band { get; set; }
    public int? SignalDbm { get; set; }

    /// <summary>
    /// Signal class for coloring and how many of five bars are lit, from the shared per-band
    /// curves. Computed here so the map cannot drift from every other surface that shows signal -
    /// the thresholds never reach the browser.
    /// </summary>
    public string? SignalClass => CellularSignalQuality is int q
        ? NetworkOptimizer.Monitoring.Models.CellularModemStats.QualityClass(q)
        : SignalDbm.HasValue && Band != null
            ? NetworkOptimizer.WiFi.Helpers.SignalClassification.GetSignalClass(SignalDbm.Value, Band)
            : null;

    /// <inheritdoc cref="SignalClass"/>
    public int? SignalBars => CellularSignalQuality is int q
        ? NetworkOptimizer.Monitoring.Models.CellularModemStats.QualityBars(q)
        : MloAverage() is { } mlo ? mlo.Bars
        : SignalDbm.HasValue && Band != null
            ? NetworkOptimizer.WiFi.Helpers.SignalClassification.GetSignalBars(SignalDbm.Value, Band)
            : null;

    /// <summary>The blended color for this reading, so the map bars shade like every other gauge.</summary>
    public string? SignalColor => CellularSignalQuality is int q
        ? NetworkOptimizer.Monitoring.Models.CellularModemStats.QualityColor(q)
        : MloAverage() is { } mlo ? mlo.Color
        : SignalDbm.HasValue && Band != null
            ? NetworkOptimizer.WiFi.Helpers.SignalClassification.GetSignalColor(SignalDbm.Value, Band)
            : null;

    /// <summary>
    /// A monitored cellular modem's Signal Quality (0-100), as Cellular Stats shows it. Set on the
    /// device node whose IP the modem's Host names; when set it drives the signal fields above.
    /// </summary>
    public int? CellularSignalQuality { get; set; }

    /// <summary>
    /// "5G" or "LTE": what the monitored modem is connected on now (NR in its latest reading, NSA or
    /// SA, is 5G). The badge of the WAN it carries follows it. Null when unmonitored or stale.
    /// </summary>
    public string? CellularMode { get; set; }

    /// <summary>The Cellular Stats modem this device is, so a double-click opens its series there.</summary>
    public int? CellularModemId { get; set; }

    /// <summary>
    /// Each link of an MLO mesh backhaul with its signal, for the tooltip. The 5 and 6 GHz links
    /// together drive the signal fields above, averaged; null on a single-link uplink.
    /// </summary>
    public List<LanLinkSignal>? MloLinks { get; set; }

    private (int Bars, string Color)? MloAverage()
    {
        var links = MloLinks?.Where(l => l.Band is "5" or "6").Select(l => (l.SignalDbm, (string?)l.Band)).ToList();
        return links is { Count: > 0 } ? NetworkOptimizer.WiFi.Helpers.SignalClassification.GetAverageSignal(links) : null;
    }
    public long? PhyTxKbps { get; set; }
    public long? PhyRxKbps { get; set; }

    /// <summary>A client's UniFi Network icon, set when the snapshot is served; null draws the plain dot.</summary>
    public string? IconUrl { get; set; }

    /// <summary>Mesh AP whose backhaul is an MLO pairing; the Phy rates above are the
    /// aggregate across links. Drives the "(MLO)" tag on the map tooltips.</summary>
    public bool IsMloMesh { get; set; }

    public string? Ssid { get; set; }

    /// <summary>VLAN for client filtering ("Main", "IoT", "Guest", ...).</summary>
    public string? Network { get; set; }
    public bool IsGuest { get; set; }

    /// <summary>For wired clients: the switch port label ("Port 7", "Studio Drop", etc.)
    /// from the parent switch's UniFi port_table. Lets the tooltip show "via Port 7"
    /// without the user having to cross-reference the topology.</summary>
    public string? SwitchPortName { get; set; }

    /// <summary>For wired clients: the port's number on the parent switch. Server-side only, for lists that name
    /// the port by number.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int? SwitchPort { get; set; }

    /// <summary>For wired clients: the parent switch port's negotiated link speed
    /// in Mbps. Surfaces as "1000 Mbps" / "2.5 Gbps" in the tooltip.</summary>
    public int? WiredLinkSpeedMbps { get; set; }

    /// <summary>SNMP ifName of this device's own uplink port (e.g., "Port 9").
    /// Server-side only; used by the historic endpoint as a fallback when the
    /// parent doesn't expose SNMP data (mesh AP → switch case).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? UplinkIfName { get; set; }

    /// <summary>The collector writes this client every pass, so an instant with no point means it
    /// was not connected. Server-side only, for the historic endpoint.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool WritesTelemetry { get; set; }
}

public class LanPlacement
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Z { get; set; }
    public LanPlacementSource Source { get; set; }

    /// <summary>Precise height in metres above the floor's base elevation (Z), from 3D
    /// repositioning. Null = the JS layout applies its MountType / device-kind offset.</summary>
    public double? HeightM { get; set; }
}

public enum LanLinkKind
{
    /// <summary>Switch/AP up to its parent device. Wired.</summary>
    Uplink = 0,
    /// <summary>Wired client to its switch port.</summary>
    WiredClient = 1,
    /// <summary>WiFi client to its AP.</summary>
    WifiClient = 2,
    /// <summary>Gateway WAN port out to its access ISP cloud.</summary>
    Wan = 3,
    /// <summary>Hop between access cloud and a transit ASN cloud (primary WAN only).</summary>
    Transit = 4,
    /// <summary>Mesh AP wireless backhaul to its parent AP.</summary>
    MeshBackhaul = 5,
}

public class LanLink
{
    public required string Id { get; set; }
    public required string FromNodeId { get; set; }
    public required string ToNodeId { get; set; }
    public required LanLinkKind Kind { get; set; }

    /// <summary>Capacity (PHY/negotiated/port speed) in bps. Backdrop pipe radius scales from this.</summary>
    public long? CapacityBps { get; set; }

    /// <summary>Downstream (toward the leaf/device) capacity in bps for asymmetric links
    /// (WiFi PHY, ISP-provisioned WAN). Null for symmetric links - use CapacityBps.</summary>
    public long? CapacityDownBps { get; set; }

    /// <summary>Upstream (toward the gateway/ISP) capacity in bps for asymmetric links.</summary>
    public long? CapacityUpBps { get; set; }

    /// <summary>Mesh backhaul that is an MLO pairing; the capacities above are the aggregate
    /// across links. Drives the "(MLO)" tag on the 3D map's link hover.</summary>
    public bool IsMloMesh { get; set; }

    /// <summary>
    /// WAN links only: the device node this WAN physically leaves through when it is not the
    /// gateway's own port (a cellular modem). The maps draw the globe's link from it; FromNodeId and
    /// ToNodeId stay cloud and gateway, so rates and playback key on the link as before.
    /// </summary>
    public string? ViaNodeId { get; set; }

    /// <summary>The <see cref="ViaNodeId"/> device carries the WAN as a tunnel over the LAN (GRE),
    /// so the link is drawn dashed. False for a modem on a gateway WAN port.</summary>
    public bool ViaTunnel { get; set; }

    /// <summary>
    /// A wired-client link that is really over the air: a member of a shared port whose devices mesh among
    /// themselves (Sonos: one speaker on the cable, the rest on SonosNet). The port and its hub stay wired;
    /// the maps draw this leaf as a Wi-Fi link.
    /// </summary>
    public bool Radio { get; set; }

    /// <summary>Wireless band ("2.4"/"5"/"6") for wifi-client and mesh links.</summary>
    public string? Band { get; set; }

    /// <summary>Stable correlation key for wired throughput chain: device MAC + ifName (spec 3.7).
    /// Also the lookup key for MonitoringLiveStats.GetPortRate per-port live tick refreshes.</summary>
    public string? PortKey { get; set; }

    /// <summary>Server-side only. Set to the parent's device MAC ONLY for a wired-client link whose
    /// parent is a single-port UniFi Device Bridge (UDB). The live-rate pass sources this leaf's
    /// rate from the bridge's device aggregate, because the bridged client's own wired byte
    /// counters are always zero. Null for every other link, so no existing case is affected.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? BridgeParentMac { get; set; }
}

public enum LanCloudKind
{
    AccessIsp = 0,
    Transit = 1,
}

public enum LanCloudTier
{
    /// <summary>DirectRouter / UserProvided - render solid cloud, full live stats.</summary>
    Solid = 0,
    /// <summary>PathProxy - render dashed cloud with "via path" badge (spec 5.7).</summary>
    PathProxy = 1,
    /// <summary>Unresolved - neutral cloud, no live stats yet (discovery pending).</summary>
    Unresolved = 2,
}

public class LanCloud
{
    public required string Id { get; set; }
    public required LanCloudKind Kind { get; set; }

    public string? Name { get; set; }
    public int? Asn { get; set; }
    public string? AsnName { get; set; }

    public double? RttAvgMs { get; set; }
    public double? LossPercent { get; set; }

    /// <summary>Spec 5.7: cloud monitored via path-proxy fallback renders more tentative
    /// (dashed/"via path" tag). MonitoringPathView's DiscoveryMethod is the tier signal.</summary>
    public LanCloudTier Tier { get; set; } = LanCloudTier.Solid;

    /// <summary>Display ordering along the WAN chain: 0 = access cloud, 1 = first transit, ...</summary>
    public int Order { get; set; }

    /// <summary>The WAN interface this cloud belongs to (e.g. "wan" / "wan2").</summary>
    public string? WanInterface { get; set; }

    // ---- Access ISP cloud only fields ----

    /// <summary>"Gpon" / "XgsPon" / "Docsis" / "Pppoe" / etc. from MonitoringPathView.AccessIspCloud.</summary>
    public string? AccessTechnology { get; set; }

    /// <summary>Vendor name from the L2 neighbour's OUI ("Calix", "Arris", ...).</summary>
    public string? L2NeighborOui { get; set; }

    /// <summary>True when the WAN sits behind CGNAT (no public IPv4).</summary>
    public bool IsCgnat { get; set; }

    /// <summary>"5G" or "LTE" for a cellular WAN; null otherwise. The globe carries it as a badge. It is
    /// the carrying modem's live mode when Cellular Stats monitors it, else the WAN's type on the gateway.</summary>
    public string? CellularKind { get; set; }

    /// <summary>The device node of the monitored modem carrying this WAN (the gateway, for a built-in
    /// modem). During playback the badge reads that node's mode at the scrub instant.</summary>
    public string? CellularNodeId { get; set; }

    /// <summary>The ISP's logo by <see cref="Asn"/>, the one UniFi Network shows, served from the icon
    /// cache; the maps draw it in place of the globe. Null when the ISP has none (or it is not cached yet).</summary>
    public string? LogoUrl { get; set; }

    /// <summary>Discovery pending state - the access cloud frame is real but
    /// upstream Hops haven't been resolved yet (tracer wizard not run / in progress).</summary>
    public bool IsDiscoveryPending { get; set; }

    /// <summary>Access cloud only: where the user placed this globe (Reposition), or null for the automatic
    /// placement. Keyed by WAN and ISP, so a new ISP on the WAN starts from the automatic spot again.</summary>
    public LanPlacement? Placement { get; set; }

    /// <summary>Access cloud only: the key its position saves and resets under (<see cref="LanFlowMapService.WanGlobeKey"/>).</summary>
    public string? PlacementKey { get; set; }

    /// <summary>ISP expected download speed in Mbps (from UniFi WAN provider capabilities).</summary>
    public int? IspDownloadMbps { get; set; }

    /// <summary>ISP expected upload speed in Mbps (from UniFi WAN provider capabilities).</summary>
    public int? IspUploadMbps { get; set; }

    /// <summary>Monitoring target IDs for all access hops on this WAN.
    /// Server-side only; the live tick picks the lowest RTT across all of them.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> RttTargetIds { get; set; } = new();
}

public class LinkLiveRates
{
    // Direction convention locked per spec 5.7.1 (review 2026-05-21):
    //   Downstream particles flow gateway -> device, rendered blue (--speed-download-color).
    //   Upstream particles flow device -> gateway, rendered green (--speed-upload-color).
    // Per-link mapping the server pre-resolves:
    //   - Wired infra/client (SNMP):   DownstreamBps = bytes_out from upstream port (switch -> device).
    //                                  UpstreamBps   = bytes_in  on upstream port (device -> switch).
    //   - WiFi client (UniFi API):     DownstreamBps = AP TX (to client).
    //                                  UpstreamBps   = AP RX (from client).
    //   - WAN (gateway port):          DownstreamBps = gateway download (internet -> gateway).
    //                                  UpstreamBps   = gateway upload   (gateway -> internet).

    /// <summary>Bits-per-second flowing toward the device (gateway -> device).
    /// Rendered with the blue (--speed-download-color) particle stream.</summary>
    public double DownstreamBps { get; set; }

    /// <summary>Bits-per-second flowing away from the device (device -> gateway).
    /// Rendered with the green (--speed-upload-color) particle stream.</summary>
    public double UpstreamBps { get; set; }

    public long? ErrorsIn { get; set; }
    public long? ErrorsOut { get; set; }

    public DateTime AsOf { get; set; }
}

public class SpeedTestOverlayItem
{
    public int Id { get; set; }
    public DateTime TestTime { get; set; }

    /// <summary>"wan" or "lan" - controls which path the overlay decorates.</summary>
    public required string TestType { get; set; }

    /// <summary>WAN network group ("wan" / "wan2") for WAN tests when known. Null tags
    /// the test as "applies to the primary WAN" (fallback default).</summary>
    public string? WanNetworkGroup { get; set; }

    public double? DownloadMbps { get; set; }
    public double? UploadMbps { get; set; }

    /// <summary>Ordered hops with directional throughput, ready to paint per spec 5.7.2.
    /// Direction values are pre-resolved on the server so the JS layer never has to
    /// remember which property maps to which direction on which hop type.</summary>
    public List<SpeedTestHop> Hops { get; set; } = new();
}

public class SpeedTestHop
{
    public string? DeviceMac { get; set; }
    public string? HopType { get; set; }

    /// <summary>Pre-resolved bits-per-second toward the device (blue, From Device).
    /// Server already applied the CLAUDE.md "Speed Test Directional Concepts" mapping:
    /// wireless hop -> EgressSpeedMbps, WAN/VPN hop -> IngressSpeedMbps, wired -> symmetric.</summary>
    public double? FromDeviceBps { get; set; }

    /// <summary>Pre-resolved bits-per-second away from the device (green, To Device).
    /// wireless hop -> IngressSpeedMbps, WAN/VPN hop -> EgressSpeedMbps, wired -> symmetric.</summary>
    public double? ToDeviceBps { get; set; }
}

public class LanFlowMapBounds
{
    /// <summary>Maximum extent of anchor coordinates so the JS layout can normalise.</summary>
    public double Radius { get; set; } = 1.0;
    public int AnchorCount { get; set; }

    /// <summary>Projection centroid latitude (degrees). JS uses this to reverse-project
    /// 3D scene coordinates back to geo for persistent device placement.</summary>
    public double? CenterLat { get; set; }

    /// <summary>Projection centroid longitude (degrees).</summary>
    public double? CenterLng { get; set; }

    /// <summary>Longitude cosine scale factor at centroid latitude.</summary>
    public double? LngScale { get; set; }
}

/// <summary>
/// Delta payload returned by the /live endpoint. JS layer merges into its local state.
/// </summary>
public class LanFlowMapLiveUpdate
{
    public DateTime AsOf { get; set; }

    /// <summary>
    /// Generation of the snapshot this update was computed against. The client add/remove patch
    /// only means something relative to that snapshot: applied to an older one it resurrects
    /// clients the rebuild dropped, so the JS layer applies it only when the generations match
    /// and re-fetches the snapshot when they do not. Null on historic ticks, which patch by
    /// telemetry rather than by presence.
    /// </summary>
    public DateTime? SnapshotGeneratedAt { get; set; }
    public Dictionary<string, LinkLiveRates> LinkRates { get; set; } = new();
    public Dictionary<string, NodeLiveBadge> NodeBadges { get; set; } = new();
    public Dictionary<string, CloudLiveStats> CloudStats { get; set; } = new();

    /// <summary>Clients the live cache knows about that the cached snapshot does not carry yet.
    /// The snapshot rebuild is expensive and runs on its own slow interval, so without these a
    /// client that reconnects waits for it. Same shape the historic path emits, and the data layer
    /// merges both the same way.</summary>
    public List<LanNode> AddedClientNodes { get; set; } = new();

    /// <summary>Links for <see cref="AddedClientNodes"/>.</summary>
    public List<LanLink> AddedClientLinks { get; set; } = new();

    /// <summary>Client node ids the snapshot still lists but the access point serving them reports
    /// are gone. The console can lag a departure by a good while; an AP Agent sees the
    /// disassociation on the control socket.</summary>
    public List<string> RemovedClientIds { get; set; } = new();

    /// <summary>Per-client connection stats (band/signal/PHY rate) keyed by client node id.
    /// Lets the maps override the snapshot-frozen values. Populated for historic playback, and on
    /// a live tick for any client whose live-cache entry came from a source faster than the console
    /// (an AP Agent, or Client Performance watching it), which the slow snapshot rebuild cannot
    /// keep up with.</summary>
    public Dictionary<string, NodeClientStats> ClientStats { get; set; } = new();
}

/// <summary>Point-in-time wireless connection stats for a single client. Mirrors the
/// snapshot's client node fields so the renderers can prefer these during playback.</summary>
public class NodeClientStats
{
    public string? Band { get; set; }
    public int? SignalDbm { get; set; }
    public long? PhyTxKbps { get; set; }
    public long? PhyRxKbps { get; set; }

    /// <summary>A wired client's negotiated port speed at the instant, from its switch port sample.</summary>
    public int? WiredLinkSpeedMbps { get; set; }

    /// <summary>
    /// The same per-band class and bar count the snapshot node carries. A client's signal often
    /// arrives on the live tick before the snapshot rebuild catches up, and reading the class off
    /// the node then colors the bars after a different, staler reading than the label shows.
    /// </summary>
    public string? SignalClass => CellularSignalQuality is int q
        ? NetworkOptimizer.Monitoring.Models.CellularModemStats.QualityClass(q)
        : SignalDbm.HasValue && Band != null
            ? NetworkOptimizer.WiFi.Helpers.SignalClassification.GetSignalClass(SignalDbm.Value, Band)
            : null;

    /// <inheritdoc cref="SignalClass"/>
    public int? SignalBars => CellularSignalQuality is int q
        ? NetworkOptimizer.Monitoring.Models.CellularModemStats.QualityBars(q)
        : SignalDbm.HasValue && Band != null
            ? NetworkOptimizer.WiFi.Helpers.SignalClassification.GetSignalBars(SignalDbm.Value, Band)
            : null;

    /// <summary>The blended color for this reading, so the map bars shade like every other gauge.</summary>
    public string? SignalColor => CellularSignalQuality is int q
        ? NetworkOptimizer.Monitoring.Models.CellularModemStats.QualityColor(q)
        : SignalDbm.HasValue && Band != null
            ? NetworkOptimizer.WiFi.Helpers.SignalClassification.GetSignalColor(SignalDbm.Value, Band)
            : null;

    /// <summary>A cellular modem's Signal Quality at the scrub instant; see <see cref="LanNode.CellularSignalQuality"/>.</summary>
    public int? CellularSignalQuality { get; set; }

    /// <summary>A cellular modem's mode at the scrub instant; see <see cref="LanNode.CellularMode"/>.</summary>
    public string? CellularMode { get; set; }

    /// <summary>Node id ("dev-{mac}") of the AP the client was associated with at the
    /// scrub instant, so the maps can re-attach the client to its historic AP (roam).
    /// Null when unknown.</summary>
    public string? ApNodeId { get; set; }
}

public class NodeLiveBadge
{
    public double? AggregateInBps { get; set; }
    public double? AggregateOutBps { get; set; }
    /// <summary>Switch fabric sum(rx)/sum(tx) across every port_table entry.
    /// Populated only for switches; the 3D map's node label prefers these
    /// over the trunk-only Aggregate{In,Out}Bps so multi-trunk switches
    /// don't under-count egress.</summary>
    public double? FabricIngressBps { get; set; }
    public double? FabricEgressBps { get; set; }
    public bool Online { get; set; }
    public double? CpuPercent { get; set; }
    public double? MemoryUsedPercent { get; set; }
    public double? TemperatureC { get; set; }
    public long? UptimeSeconds { get; set; }
}

public class CloudLiveStats
{
    public double? RttAvgMs { get; set; }
    public double? LossPercent { get; set; }
    public bool Success { get; set; }
}

/// <summary>
/// Historic snapshot at a point in time, used by the timeline scrubber.
/// Same shape as a live update but at the requested timestamp.
/// </summary>
public class LanFlowMapHistoricUpdate
{
    public DateTime At { get; set; }
    public Dictionary<string, LinkLiveRates> LinkRates { get; set; } = new();
    public Dictionary<string, NodeLiveBadge> NodeBadges { get; set; } = new();
    public Dictionary<string, CloudLiveStats> CloudStats { get; set; } = new();

    /// <summary>Per-client connection stats (band/signal/PHY rate) at the scrub instant,
    /// keyed by client node id. Lets the maps show the client's real wireless state then
    /// instead of the current snapshot's frozen values.</summary>
    public Dictionary<string, NodeClientStats> ClientStats { get; set; } = new();

    /// <summary>Speed tests whose TestTime falls within the scrub window (or just before it).</summary>
    public List<SpeedTestOverlayItem> SpeedTests { get; set; } = new();

    /// <summary>
    /// Clients that were connected at the scrub instant but are not in the live snapshot, so the
    /// maps can render them for this instant. The snapshot is built from the currently-connected
    /// client list, so without these a client that has since disconnected is invisible at every
    /// instant even though its telemetry is right there. Empty in live mode.
    /// </summary>
    public List<LanNode> AddedClientNodes { get; set; } = new();

    /// <summary>Leaf links for <see cref="AddedClientNodes"/>, same shape as the snapshot's.</summary>
    public List<LanLink> AddedClientLinks { get; set; } = new();

    /// <summary>
    /// Client node ids carrying telemetry at the scrub instant - who was connected then, including
    /// the ones still connected now. The snapshot only knows who is connected NOW, so without this
    /// a client that is up today is drawn at every past instant, whether it was there or not.
    /// Empty in live mode, where the snapshot is the truth.
    /// </summary>
    public List<string> PresentClientIds { get; set; } = new();

    /// <summary>
    /// Client node ids playback can speak to at all: written every pass
    /// (<see cref="LanNode.WritesTelemetry"/>), or with a point in the fetched window. Any other
    /// (a bridged camera writes nothing) is unknowable rather than absent, and stays drawn.
    /// </summary>
    public List<string> MeasuredClientIds { get; set; } = new();
}

public class LanBuilding
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    /// <summary>Roof shape (RoofShapes) and covering; null = Auto (lan-flow-buildings.js decides).</summary>
    public string? RoofShape { get; set; }
    public string? RoofCovering { get; set; }
    /// <summary>Gutters and downspouts (RoofShapes.Gutters): on or off; null = Auto (on a residential exterior).</summary>
    public string? Gutters { get; set; }
    /// <summary>Meters above the site datum (Building.ElevationM); every floor's Z already includes it.</summary>
    public double ElevationM { get; set; }
    public List<LanBuildingFloor> Floors { get; set; } = new();
}

public class LanBuildingFloor
{
    public int FloorNumber { get; set; }
    public string FloorMaterial { get; set; } = "floor_wood";
    public double SwX { get; set; }
    public double SwY { get; set; }
    public double NeX { get; set; }
    public double NeY { get; set; }
    public double Z { get; set; }
    /// <summary>Floor to ceiling in meters: the stored height, else the standard (WallHeights.CeilingM).</summary>
    public double CeilingM { get; set; } = NetworkOptimizer.WiFi.Data.WallHeights.StandardWallHeightM;
    /// <summary>How tall the floor's walls stand in meters; wall bands are fractions of it (WallHeights.Resolve).</summary>
    public double WallHeightM { get; set; } = NetworkOptimizer.WiFi.Data.WallHeights.StandardStoreyHeightM;
    public List<LanWall> Walls { get; set; } = new();
    public List<LanStair> Stairs { get; set; } = new();
    public List<LanCabinet> Cabinets { get; set; } = new();
}

/// <summary>A stair on a floor, its points projected like wall points (PropagationStair).</summary>
public class LanStair
{
    public List<LanWallPoint> Points { get; set; } = new();
    public double WidthM { get; set; } = 0.91;
    public int FloorEnd { get; set; }
    public string To { get; set; } = "up";
    public string Shape { get; set; } = "straight";
    public string Turn { get; set; } = "right";
    /// <summary>False for a stair with no handrails (one enclosed by walls).</summary>
    public bool Rails { get; set; } = true;
    /// <summary>The stair's material (StairMaterials); null = Auto (lan-flow-openings.js stairAutoMaterial).</summary>
    public string? Material { get; set; }
}

public class LanWall
{
    public List<LanWallPoint> Points { get; set; } = new();
    public string Material { get; set; } = "drywall";
    public List<string?>? Materials { get; set; }

    /// <summary>Bands[i] = [bottom, top] of segment i as fractions of the wall height, resolved by WallHeights.</summary>
    public List<double[]> Bands { get; set; } = new();

    /// <summary>Colors[i] = [a, b] of segment i (#rrggbb or null per side). Null when no segment has a color.</summary>
    public List<string?[]>? Colors { get; set; }

    /// <summary>Styles[i] = the wood door style of segment i (DoorStyles), null = Auto. Null when no segment has one.</summary>
    public List<string?>? Styles { get; set; }

    /// <summary>An attached run's roof (ExtensionKinds.Roofs); null = Auto (lan-flow-openings.js extensionRuns decides).</summary>
    public string? Roof { get; set; }

    /// <summary>An attached run's floor surface (ExtensionKinds.Surfaces); null = Auto (lan-flow-openings.js extensionRuns decides).</summary>
    public string? Surface { get; set; }

    /// <summary>An attached run's height above its floor in meters; null = at the floor's level.</summary>
    public double? OffsetM { get; set; }

    /// <summary>A railing's side open to the floor below ("a", "b", "none"); null = found from the floor (floorOpenings).</summary>
    public string? OpenBelow { get; set; }
}

/// <summary>A cabinet run for the 3D map: the rectangle in scene meters and what to build there.</summary>
public class LanCabinet
{
    public List<LanWallPoint> Points { get; set; } = new();
    public string Kind { get; set; } = "base";
    public string? Style { get; set; }
    public string? Color { get; set; }
    public string? Counter { get; set; }
    /// <summary>The front edge index; null = Auto (lan-flow-openings.js cabinetFront).</summary>
    public int? Front { get; set; }
}

public class LanWallPoint
{
    public double X { get; set; }
    public double Y { get; set; }
}
