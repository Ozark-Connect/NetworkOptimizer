using NetworkOptimizer.Core.Enums;

namespace NetworkOptimizer.Web.Services.Monitoring.LanHealth;

/// <summary>
/// What a link joins. A fabric link joins two UniFi devices (a wired uplink or a mesh backhaul); an
/// access port faces an end device. Not the STP Edge / Infrastructure port mode: that is a setting,
/// this is topology, and the STP checks flag where the two disagree.
/// </summary>
public enum LinkKind
{
    FabricWired,
    FabricMesh,
    FabricMeshMlo,
    Access,
}

/// <summary>Which end of a link an observation is about.</summary>
public enum LinkSide
{
    Upstream,
    Downstream,
}

/// <summary>Where an observation came from. Coverage is counted per source.</summary>
public enum LinkSource
{
    /// <summary>The AP Agent's kernel PHY line, exact to the second.</summary>
    ApKernelLog,
    /// <summary>The AP Agent's carrier_changes counter.</summary>
    ApCarrierCounter,
    /// <summary>The AP Agent's receive CRC counter (ethtool -S).</summary>
    ApCrcCounter,
    /// <summary>The On-Site Agent reading a gateway's switch chip.</summary>
    GatewaySwitchChip,
    /// <summary>The switch's own link_down_count in the UniFi port table.</summary>
    SwitchLinkDownCount,
    /// <summary>SNMP ifLastChange.</summary>
    SnmpLastChange,
    /// <summary>SNMP ifOperStatus.</summary>
    SnmpOperStatus,
    /// <summary>SNMP error and discard counters.</summary>
    SnmpCounters,
    /// <summary>The UniFi port table's error, drop, and packet counters.</summary>
    PortTableCounters,
    /// <summary>The UniFi port table's speed, duplex, and connected_at.</summary>
    PortTableState,
    /// <summary>Fabric probes (ICMP every 5 s) to a device below the link.</summary>
    FabricProbe,
    /// <summary>The parent's association uptime for a mesh child (UniFi downlink_table): a reset is a re-association.</summary>
    MeshAssociation,
    /// <summary>UniFi Port Anomalies.</summary>
    PortInsights,
    /// <summary>The gateway's kernel log.</summary>
    GatewayKernelLog,
    /// <summary>Context: a Change Control change, a reboot, a device state, a Firmware Rollout wave.</summary>
    Context,
}

/// <summary>What one observation says happened.</summary>
public enum LinkEventType
{
    LinkDown,
    LinkUp,
    /// <summary>A counter (link_down_count, carrier_changes, ifLastChange) says the link went down and up somewhere in the window.</summary>
    Relink,
    SpeedChange,
    DuplexChange,
    ErrorBurst,
    DiscardBurst,
    LossBurst,
    CounterReset,
}

/// <summary>
/// One observation from one source, with a window sized to its precision: a kernel line +-1 s, a
/// probe burst its span, a counter delta the interval between its two samples.
/// </summary>
public sealed record LinkEvent(
    DateTime Start,
    DateTime End,
    LinkEventType Type,
    LinkSource Source,
    LinkSide Side,
    double Count = 1,
    int? SpeedMbps = null,
    string? Note = null)
{
    /// <summary>True for a source that pins the time to a few seconds.</summary>
    public bool Precise => (End - Start) <= TimeSpan.FromSeconds(10);

    /// <summary>The best single time for the event.</summary>
    public DateTime At => Start + (End - Start) / 2;
}

/// <summary>Why an incident is not a fault, as the timeline says it (lanh-38).</summary>
public enum ExplainReason
{
    PortProfileChanged,
    /// <summary>No longer produced. Kept for its stored value: hours rolled before version 29 can carry it.</summary>
    ManualLinkReset,
    DeviceUpgrading,
    DeviceRebooted,
    FirmwareRolloutWave,
    DeviceAsleep,
    /// <summary>The device was provisioning or adopting (a state window).</summary>
    DeviceProvisioning,
    /// <summary>The UniFi Network app was upgrading (Change Control's upgrade row): informs answer "Server Busy".</summary>
    NetworkAppUpgrade,
    /// <summary>A rollout step cut the device off from the console without touching its own links: explains inform failures only.</summary>
    ConsoleCutOff,
    /// <summary>The mesh parent moved a radio's channel (DFS or auto channel): its mesh children rejoin. Detail "116>36".</summary>
    BackhaulChannelChange,
    /// <summary>A Re-pair Uplink run on the AP: its scan makes the AP re-associate, and a roam can drop it for minutes.</summary>
    RepairUplink,
    /// <summary>A different client took the access port: unplugging one and plugging in the next drops the link.</summary>
    ClientChanged,
}

/// <summary>A rollout step a link's trouble started after: the upgraded device, its versions, and when it came back.</summary>
public sealed record UpgradeSuspect(int StepId, string DeviceName, string? FromVersion, string? ToVersion, DateTime BackAt, string? DeviceMac = null);

/// <summary>A span that explains link events on the devices it covers.</summary>
public sealed record ExplainWindow(DateTime Start, DateTime End, string DeviceMac, ExplainReason Reason, string? Detail = null)
{
    public bool Covers(DateTime start, DateTime end) => start <= End && end >= Start;
}

/// <summary>What kind of occurrence an incident is.</summary>
public enum IncidentKind
{
    /// <summary>The link went down and came back within 60 s.</summary>
    Drop,
    /// <summary>A counter says the link relinked; the time is only known to the poll window.</summary>
    Relink,
    /// <summary>The link went down and did not come back within 60 s (the device-offline path owns it).</summary>
    Outage,
    ErrorBurst,
    DiscardBurst,
    /// <summary>Probe loss with no link evidence on this link.</summary>
    LossBurst,
    SpeedChange,
}

/// <summary>
/// One reading at which an access port's drops showed: how many, the speed the link settled at after it, and the errors
/// beside it.
/// </summary>
public sealed record DropStep(DateTime At, double Count, int? SettledMbps, double Errors);

/// <summary>Events on one link merged into one occurrence, with every source that saw it and those that should have.</summary>
public sealed class LinkIncident
{
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public IncidentKind Kind { get; set; }
    public List<LinkEvent> Events { get; } = [];
    public HashSet<LinkSource> SeenBy { get; } = [];
    public HashSet<LinkSource> MissedBy { get; } = [];
    /// <summary>Why this is not a fault; null when it is one.</summary>
    public ExplainReason? Explained { get; set; }
    public string? ExplainedDetail { get; set; }
    /// <summary>Errors that arrived with a drop, attached to it rather than scored again.</summary>
    public double AttachedErrors { get; set; }
    /// <summary>How many occurrences this incident stands for (a counter delta of 3 with no precise source is one incident of 3).</summary>
    public double Count { get; set; } = 1;
    public int? SpeedAfterMbps { get; set; }
    /// <summary>When each of its drops happened, on an access port whose raw readings place them; null when unknown.</summary>
    public List<DropStep>? Steps { get; set; }
    /// <summary>An Error burst's first counter reading that rose: the burst itself spans its hour.</summary>
    public DateTime? ErrorsAt { get; set; }
    /// <summary>
    /// The link's peak load in each direction just before an Error burst's counters rose (down is upstream toward
    /// downstream), in bps. Context only: a burst under load is still a fault, never explained by it.
    /// </summary>
    public double? LoadDownBps { get; set; }
    public double? LoadUpBps { get; set; }

    public bool IsExplained => Explained != null;

    /// <summary>Seconds the link was down, for a drop with both edges; null otherwise.</summary>
    public double? DownSeconds
    {
        get
        {
            var down = Events.Where(e => e.Type == LinkEventType.LinkDown && e.Precise).Select(e => e.At).DefaultIfEmpty().Min();
            var up = Events.Where(e => e.Type == LinkEventType.LinkUp && e.Precise).Select(e => e.At).DefaultIfEmpty().Max();
            return down != default && up != default && up > down ? (up - down).TotalSeconds : null;
        }
    }

    /// <summary>The most precise time for the incident.</summary>
    public DateTime At => Events.Where(e => e.Precise).OrderBy(e => e.End - e.Start).Select(e => (DateTime?)e.At).FirstOrDefault()
        ?? Start + (End - Start) / 2;
}

/// <summary>One end of a link.</summary>
public sealed class LinkEnd
{
    public string DeviceMac { get; init; } = "";
    public string DeviceName { get; init; } = "";
    public DeviceType DeviceType { get; init; }
    public string Model { get; init; } = "";
    /// <summary>The port on this device, or null for a mesh radio or an end device.</summary>
    public int? PortIdx { get; init; }
    public string? IfName { get; init; }
    public string? PortName { get; init; }
    /// <summary>"Port 3": by number, since a port renamed after its device would repeat the device's name.</summary>
    public string Label => PortIdx is int p ? $"Port {p}" : DeviceName;
    /// <summary>False for an end device: it reports nothing.</summary>
    public bool IsUniFi { get; init; } = true;
    /// <summary>The device reports a jumbo frame setting (jumboframe_enabled); APs do not today.</summary>
    public bool HasJumboSetting { get; init; }
    public bool IsGateway => DeviceType == DeviceType.Gateway;
    public bool IsSwitch => DeviceType == DeviceType.Switch;
    public bool IsAccessPoint => DeviceType == DeviceType.AccessPoint;
}

/// <summary>One member of an MLO mesh backhaul.</summary>
public sealed record MloMember(string Radio, int? Channel, int? SignalDbm, long TxRateKbps, long RxRateKbps, int? WidthMhz = null);

/// <summary>A port's configuration, read for the config checks and shown on drop findings.</summary>
public sealed class PortConfig
{
    public bool? FlowControlRx { get; init; }
    public bool? FlowControlTx { get; init; }
    public bool? Jumbo { get; init; }
    public bool? StormControlBroadcast { get; init; }
    public bool? StormControlMulticast { get; init; }
    public bool Autoneg { get; init; } = true;
    public string? PortProfileId { get; init; }
    /// <summary>The port profile's name as UniFi Network shows it, when the profile list was read.</summary>
    public string? PortProfileName { get; init; }
    public string? NativeNetworkId { get; init; }
    public string? Forward { get; init; }
    public List<string> ExcludedNetworkIds { get; init; } = [];
    public string? StpState { get; init; }
    public bool? StpEnabled { get; init; }
    public int? MacTableCount { get; init; }
    public string? PoeMode { get; init; }
    public double? PoePowerW { get; init; }
    public string? PoeClass { get; init; }
    public long? LinkDownCount { get; init; }
    public int? Anomalies { get; init; }
    public string? Media { get; init; }
    public bool IsLagMember { get; init; }
    /// <summary>Link Debounce as UniFi Network shows it: "Off", "Auto", or "Manual"; null when the port does not report it.</summary>
    public string? LinkDebounce { get; init; }
    /// <summary>Energy Efficient Ethernet (EEE) on the port.</summary>
    public bool? Eee { get; init; }
    public int? LagIdx { get; init; }
}

/// <summary>
/// One link: identity, kind, both ends, the resolved speed, and the clients it carries. Identity is
/// (upstream mac, upstream port) - (downstream mac, downstream port), or the upstream port alone for
/// an access port.
/// </summary>
/// <summary>A Change Control change as an explain detail: who made it and Change Control's own summary.</summary>
public static class ChangeDetail
{
    /// <summary>Packs the actor and the summary into one stored detail string.</summary>
    public static string Format(string? actor, string summary) => $"{actor ?? ""}\t{summary}";

    /// <summary>The actor, the changed object, and its changed fields, from a packed detail.</summary>
    public static (string? Actor, string What, string? Fields) Parts(string? detail)
    {
        if (string.IsNullOrEmpty(detail)) return (null, "A configuration change", null);
        var tab = detail.IndexOf('\t');
        var actor = tab >= 0 ? detail[..tab] : null;
        var summary = tab >= 0 ? detail[(tab + 1)..] : detail;
        var colon = summary.IndexOf(": ", StringComparison.Ordinal);
        return (string.IsNullOrEmpty(actor) ? null : actor,
            colon > 0 ? summary[..colon] : summary,
            colon > 0 ? summary[(colon + 2)..] : null);
    }

    /// <summary>"Change by TJ: Port Profile X (Link Speed, and 5 more)", from a packed detail.</summary>
    public static string Describe(string? detail)
    {
        if (string.IsNullOrEmpty(detail)) return "a configuration change";
        var tab = detail.IndexOf('\t');
        var actor = tab >= 0 ? detail[..tab] : "";
        var summary = tab >= 0 ? detail[(tab + 1)..] : detail;
        // Change Control summaries read "<object>: <fields>"; the fields go in parentheses.
        var colon = summary.IndexOf(": ", StringComparison.Ordinal);
        var what = colon > 0 ? $"{summary[..colon]} ({summary[(colon + 2)..]})" : summary;
        return string.IsNullOrEmpty(actor) ? $"Change: {what}" : $"Change by {actor}: {what}";
    }
}

public sealed class LinkRecord
{
    public string Id { get; init; } = "";
    public LinkKind Kind { get; init; }
    public LinkEnd Upstream { get; init; } = new();
    public LinkEnd Downstream { get; init; } = new();
    /// <summary>Negotiated speed through the shared resolver; null when unknown.</summary>
    public int? SpeedMbps { get; init; }
    public bool? FullDuplex { get; init; }
    /// <summary>Speed set manually on the upstream port.</summary>
    public bool Forced { get; init; }
    /// <summary>The fastest speed both ends support (UniFi speed_caps only), when both report caps.</summary>
    public int? CapabilityMbps { get; init; }
    /// <summary>Clients behind the link (the whole uplink subtree for fabric, the one client for access).</summary>
    public int ClientsBehind { get; init; }
    /// <summary>UniFi devices behind the link, itself included.</summary>
    public int DevicesBehind { get; init; }
    public PortConfig UpstreamPort { get; init; } = new();
    public PortConfig? DownstreamPort { get; init; }
    public List<MloMember> Mlo { get; init; } = [];
    /// <summary>The mesh child's firmware version: it reads the backhaul signal, and 8.9.x reads MLO links on another basis.</summary>
    public string? MeshFirmware { get; init; }
    public int? MeshSignalDbm { get; init; }
    public long? MeshTxRateKbps { get; init; }
    /// <summary>The mesh uplink's radio (ng, na, 6e), for the band's signal levels.</summary>
    public string? MeshRadio { get; init; }
    /// <summary>The mesh uplink's channel, and its rate parent toward child (TX is child toward parent).</summary>
    public int? MeshChannel { get; init; }
    /// <summary>The mesh uplink's channel width in MHz, off the parent's radio for its band; null when unreported.</summary>
    public int? MeshChannelWidthMhz { get; init; }
    /// <summary>The parent's end of a mesh backhaul: its signal for the child by radio (ng, na, 6e), from its downlink_table.</summary>
    public Dictionary<string, int> MeshParentSignals { get; init; } = [];
    public long? MeshRxRateKbps { get; init; }
    public int? UplinkDepth { get; init; }
    /// <summary>The device on the neighbouring port the swap step names, when that port is in use.</summary>
    public string? SwapNeighbor { get; set; }
    /// <summary>An access port whose client the audit's classification calls a server or NAS (VMs share its port).</summary>
    public bool ServerOnPort { get; set; }
    /// <summary>
    /// An access port whose client never sleeps: a server, NAS, camera, security system or hub by the audit's
    /// classification, or one the port powers over PoE. Its link drops are never explained as sleep.
    /// </summary>
    public bool AlwaysOnClient { get; set; }
    /// <summary>The end-device client MAC on an access port, when known.</summary>
    public string? ClientMac { get; init; }
    /// <summary>Every wired client on an access port (a hypervisor's VMs share one), so each finds its port.</summary>
    public IReadOnlyList<string> OccupantMacs { get; init; } = [];
    /// <summary>That client's IP, online or its last one, which opens it on Client Performance.</summary>
    public string? ClientIp { get; set; }

    public bool IsFabric => Kind != LinkKind.Access;
    public bool IsMesh => Kind is LinkKind.FabricMesh or LinkKind.FabricMeshMlo;

    /// <summary>"Gateway A Port 3 to AP 1": the upstream device and port number, then the device on the far side.</summary>
    public string Name => $"{UpstreamName} to {Downstream.DeviceName}";

    /// <summary>"Gateway A Port 3", or the device alone where there is no port (a mesh radio), so the name never repeats.</summary>
    public string UpstreamName => IsMesh || Upstream.PortIdx == null
        ? Upstream.DeviceName
        : $"{Upstream.DeviceName} {Upstream.Label}";

    /// <summary>
    /// An access port's own name ("Project Server"), to show beside the clients on it. Null on a fabric link, for UniFi's
    /// default name ("Port 10"), and when it only repeats the client's name.
    /// </summary>
    public string? PortAlias => Kind == LinkKind.Access
        && !string.IsNullOrWhiteSpace(Upstream.PortName)
        && !NetworkOptimizer.UniFi.InterfaceLabelResolver.IsDefaultPortName(Upstream.PortName)
        && !string.Equals(Upstream.PortName.Trim(), Downstream.DeviceName, StringComparison.OrdinalIgnoreCase)
            ? Upstream.PortName.Trim() : null;

    /// <summary>The end-device side or downstream UniFi device's MAC, used to tie probes and agent events to the link.</summary>
    public string DownstreamMac => Downstream.DeviceMac;
}

/// <summary>A finding's weight on the page (the ISP Health severity pills).</summary>
public enum FindingSeverity
{
    Info,
    Warning,
    Critical,
}

/// <summary>Detector ids, numbered as the spec numbers them.</summary>
public static class Detectors
{
    public const int LinkDrops = 1, SpeedDownshift = 2, DuplexMismatch = 3, StableLinkErrors = 4, ErrorAsymmetry = 5,
        LossWithoutEvidence = 6, Discards = 7, PowerEvents = 8, L2Instability = 9, LacpMemberDrop = 10, Optics = 11,
        MeshUplink = 12, UnusualUtilization = 13, BelowCapability = 14, BottleneckUplink = 15, AccessDegraded = 16,
        HiddenSwitch = 17, MacMoves = 18, StpChurn = 19, LacpHealth = 20, NativeVlanMismatch = 21, MtuMismatch = 22,
        MulticastHygiene = 23, HairpinLoad = 24, Microbursts = 25, PoeHealth = 26, ManagementPlane = 27, MeshDepth = 28,
        FabricDeviceHealth = 29, DuplicateIp = 30, CapacityTrend = 31, GatewayForwarding = 32, SlowSpeedTests = 33,
        UntestedLink = 34, CrossVlanTest = 35, FlowControl = 36, PortInsights = 37, SpeedKeepsDropping = 38, StpConfig = 40, ChurnByDesign = 41;

    /// <summary>Detectors whose findings cost points: faults on the link. Everything else is load, config, or capacity, at 0 pts.</summary>
    public static bool Scores(int detector) => detector is LinkDrops or SpeedDownshift or DuplexMismatch or StableLinkErrors
        or ErrorAsymmetry or LossWithoutEvidence or L2Instability or LacpMemberDrop or Optics or MeshUplink or BelowCapability
        or AccessDegraded or PoeHealth or GatewayForwarding;
}

/// <summary>
/// One finding on a link, in the ISP Health findings pattern: severity, "Class: Port to device"
/// title, what happened, signature chips, and the points it cost.
/// </summary>
public sealed class LinkFinding
{
    public int Detector { get; init; }
    public string LinkId { get; init; } = "";
    public FindingSeverity Severity { get; init; }
    /// <summary>The finding class ("Link Flapping"); the title is "{Class}: {link name}".</summary>
    public string Class { get; init; } = "";
    public string Title { get; init; } = "";
    public string Body { get; init; } = "";
    public List<string> Chips { get; init; } = [];
    /// <summary>Points off the link score; 0 for load, config and capacity findings.</summary>
    public double Points { get; set; }
    /// <summary>
    /// Points before the decay since the latest incident, when <see cref="Points"/> carries one: Site Health's
    /// condition cost reads these and applies the decay itself.
    /// </summary>
    public double? FullPoints { get; init; }
    /// <summary>What this finding takes off the LAN Health Score: the score's rise if it were gone.</summary>
    public double ScoreImpact { get; set; }
    public DateTime? Onset { get; init; }
    /// <summary>The end of the latest unexplained incident behind the finding: Site Health's condition cost decays from it.</summary>
    public DateTime? LastIncidentAt { get; init; }
    /// <summary>The status pill this finding sets on the link (lanh-21), when it sets one.</summary>
    public LinkStatus? Status { get; init; }
    /// <summary>Next steps to show on the link page.</summary>
    public List<string> NextSteps { get; init; } = [];
    /// <summary>Link drops with EEE on at either end: test with it off. <see cref="IdleDrops"/>: most drops came while the link was idle.</summary>
    public bool EeeTest { get; init; }
    public bool IdleDrops { get; init; }
    /// <summary>Shows on the page and counts in the score, but opens no alert.</summary>
    public bool Quiet { get; init; }
    /// <summary>When the condition cleared, for a finding listed as Resolved; null while it lasts.</summary>
    public DateTime? ClearedAt { get; init; }
    /// <summary>A marked repair the finding's incidents came after, when one did: only such a finding reopens its alert.</summary>
    public DateTime? RepairOutlivedAt { get; init; }
    /// <summary>The marked repair after the finding's last incident, when there is one.</summary>
    public DateTime? RepairedAt { get; init; }
    /// <summary>The AP radio a rate finding is about (normalized MAC, band).</summary>
    public (string ApMac, NetworkOptimizer.WiFi.Models.RadioBand Band)? Radio { get; init; }
}

/// <summary>The Links table's status pill (lanh-21).</summary>
public enum LinkStatus
{
    Healthy,
    Flapping,
    Errors,
    SpeedDegraded,
    /// <summary>A scored finding that sets no status of its own, such as a mesh backhaul's signal or loss.</summary>
    Degraded,
    Storm,
    Busy,
    Muted,
    Excluded,
}

/// <summary>How an exclusion treats a link (lanh-44).</summary>
public enum ExclusionLevel
{
    /// <summary>Keep scoring and history; no alerts.</summary>
    MuteAlerts = 0,
    /// <summary>No score and no alerts; still shown greyed with its data.</summary>
    ExcludeFromScore = 1,
}

/// <summary>Per source, for one link: how many incidents it caught of those it should have.</summary>
public sealed record SourceCoverage(LinkSource Source, int Caught, int Total, bool Observing, DateTime? Since);

/// <summary>A Change Control change on a link: when, and its packed <see cref="ChangeDetail"/>.</summary>
public sealed record LinkChange(DateTime At, string Detail);

/// <summary>
/// A repair marked on a link: a Link Errors or Link Flapping alert (<paramref name="AlertType"/>) resolved by hand one at a
/// time, or Mark Repaired on its finding (<paramref name="AlertType"/> null), when, and by whom. The alert's message says
/// resolving it does this; a bulk Resolve All never marks one.
/// </summary>
public sealed record LinkRepair(DateTime At, string Actor, string? AlertType);

/// <summary>One link's evaluation over a window.</summary>
public sealed class LinkHealth
{
    public LinkRecord Link { get; init; } = new();
    public double Score { get; set; } = 100;
    public List<LinkIncident> Incidents { get; init; } = [];
    public List<LinkFinding> Findings { get; init; } = [];
    public List<SourceCoverage> Coverage { get; init; } = [];
    /// <summary>A Firmware Rollout upgrade of a device on this link that the link's current run of trouble started after.</summary>
    public UpgradeSuspect? UpgradeSuspect { get; set; }
    /// <summary>The fabric probe target for the link's downstream device, for the jump to Network Performance.</summary>
    public string? ProbeTargetId { get; set; }
    /// <summary>
    /// Change Control changes to this link's ports or its port profile in the window, oldest first, whether or not a
    /// drop came with them: a fix that caused no relink still shows on the link page.
    /// </summary>
    public List<LinkChange> Changes { get; set; } = [];
    /// <summary>Repairs marked on this link in the window, oldest first (live report only).</summary>
    public List<LinkRepair> Repairs { get; set; } = [];

    /// <summary>
    /// <see cref="Changes"/> plus any change that explained a drop here without touching this port (a device-wide
    /// setting), oldest first. An explained drop dates its change by the drop, so one within minutes of a listed change
    /// with the same detail is that change.
    /// </summary>
    public List<LinkChange> AllChanges() => Changes
        .Concat(Incidents.Where(i => i.Explained == ExplainReason.PortProfileChanged && !string.IsNullOrEmpty(i.ExplainedDetail)
                && !Changes.Any(c => c.Detail == i.ExplainedDetail && Math.Abs((i.Start - c.At).TotalMinutes) <= 10))
            .Select(i => new LinkChange(i.Start, i.ExplainedDetail!)))
        .GroupBy(c => (c.At, c.Detail)).Select(g => g.First()).OrderBy(c => c.At).ToList();
    public int Drops => (int)Incidents.Where(i => !i.IsExplained && i.Kind is IncidentKind.Drop or IncidentKind.Relink).Sum(i => i.Count);
    public int DropsExplained => (int)Incidents.Where(i => i.IsExplained && i.Kind is IncidentKind.Drop or IncidentKind.Relink).Sum(i => i.Count);
    public double ErrorsUpstreamRx { get; set; }
    public double ErrorsDownstreamRx { get; set; }
    public double DiscardsUpstreamTx { get; set; }
    public double DiscardsDownstreamTx { get; set; }
    public double? ProbeLossPct { get; set; }
    public ExclusionLevel? Exclusion { get; set; }
    public LinkStatus Status { get; set; } = LinkStatus.Healthy;
    public DateTime? Onset { get; set; }
    /// <summary>Days of clean history before the onset, when the history reaches that far.</summary>
    public int? CleanDaysBefore { get; set; }

    // The latest since-boot counters each end keeps (null: it keeps none), for the Both Ends card.
    public double? UpLinkDownCount { get; set; }
    public double? DownLinkDownCount { get; set; }
    public double? DownCarrierChanges { get; set; }
    /// <summary>The port's PoE draw now, as UniFi Network shows it; the latest hour's peak when the port table has none.</summary>
    public double? PoeWatts { get; set; }
    /// <summary>The highest draw sampled in the latest hour with a reading (a boot draws more).</summary>
    public double? PoePeakWatts { get; set; }

    // A mesh backhaul over the window, for the Mesh Backhaul card: parent toward child, then child toward parent.
    public double? MeshRetryPct { get; set; }
    public double? MeshChildRetryPct { get; set; }
    public double? MeshTxDropped { get; set; }
    public double? MeshChildTxDropped { get; set; }
    public int? MeshReassociations { get; set; }
    /// <summary>The window's weakest typical signal, its radio, and whether the parent measured it.</summary>
    public int? MeshWorstSignalDbm { get; set; }
    public string? MeshWorstSignalRadio { get; set; }
    public bool MeshWorstSignalAtParent { get; set; }

    /// <summary>The speed tests that crossed the link in the window, latest first, for the Speed Tests card.</summary>
    public List<LinkSpeedTest> SpeedTests { get; set; } = [];

    /// <summary>WAN Speed Tests that crossed the link during one of its incidents, each with <see cref="LinkSpeedTest.MarkedBy"/> set: Timeline context only.</summary>
    public List<LinkSpeedTest> WanTestsDuring { get; set; } = [];
    /// <summary>When no test crossed the link in the window, the newest that did in 30 days: shown only, never scored.</summary>
    public LinkSpeedTest? NewestEarlierTest { get; set; }
    /// <summary>The test that would cross the link, for the Speed Tests card when none did.</summary>
    public LanHealthSpeedTests.Suggestion? TestSuggestion { get; set; }

    /// <summary>The module in each end's port now, for the Both Ends card's SFP row. Null when neither end has one.</summary>
    public (SfpEnd Up, SfpEnd Down)? Sfp { get; set; }
}

/// <summary>What a link end's port holds: no module, an optical module, or a copper one (no optics).</summary>
public enum SfpEndKind { None, Optical, Copper }

/// <summary>
/// A link end's module now: its receive power (optical only) and temperature where it reports them, its SFP Stats key
/// (device MAC and port index), and whether it is marked Monitored there, which is what gives it charts.
/// </summary>
public sealed record SfpEnd(SfpEndKind Kind, double? RxDbm = null, double? TempC = null, string? ModuleKey = null, bool Monitored = false)
{
    /// <summary>An end with no module.</summary>
    public static readonly SfpEnd None = new(SfpEndKind.None);
}

/// <summary>The site's LAN Health over a window: the score card, the findings, and every link.</summary>
public sealed class LanHealthReport
{
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public double? Score { get; set; }
    public int FabricLinks { get; set; }
    public int AccessPorts { get; set; }
    public int Incidents { get; set; }
    public int Explained { get; set; }
    public List<LinkHealth> Links { get; init; } = [];
    public List<LinkFinding> Findings { get; init; } = [];
    /// <summary>Hourly site scores for the Score History card.</summary>
    public List<(DateTime Hour, double Score)> History { get; init; } = [];
    /// <summary>The first hour LAN Health replaced Site Health's LAN inputs, for the cutover mark.</summary>
    public DateTime? CutoverAt { get; set; }
    /// <summary>Interface classes left out of scoring, for the Links footer (lanh-22).</summary>
    public List<string> NotScored { get; init; } = [];
    public DateTime ComputedAt { get; set; } = DateTime.UtcNow;
    /// <summary>False until the first roll-up has run for the site.</summary>
    public bool Ready { get; set; }
    /// <summary>
    /// AP Rate Drop on APs with no mesh link to show it on (wired APs): listed in Wi-Fi Optimizer only, never scored.
    /// </summary>
    public List<LinkFinding> RadioFindings { get; init; } = [];
}
