using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Web.Services.Monitoring.LanHealth;

/// <summary>
/// One site's LAN Health: rolls each finished hour up into link rows every 15 minutes (backfilling
/// two weeks a day at a time), and builds the report and link pages from those rows plus the
/// current hour computed live while someone is watching. Influx is read here only, in one-hour
/// windows.
/// </summary>
public sealed class LanHealthEngine
{
    /// <summary>Bump when the roll-up changes; older rows are recomputed on the next backfill pass.</summary>
    public const int Version = 42;

    internal static readonly TimeSpan RunEvery = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan Settle = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan Backfill = TimeSpan.FromDays(14);
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(90);
    private static readonly TimeSpan LiveCache = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan TopologyCache = TimeSpan.FromMinutes(2);
    private const int OfflineNameLookbackHours = 2160;
    private static readonly TimeSpan SlowRun = TimeSpan.FromSeconds(10);
    private const int HoursPerTick = 24;

    private readonly string _slug;
    private readonly Func<CancellationToken, Task<NetworkOptimizerDbContext>> _db;
    private readonly Func<MonitoringInfluxClient> _influx;
    private readonly Func<UniFiConnectionService> _connection;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTime _next = DateTime.MinValue;
    private bool _linkScoresFilled;
    private readonly DateTime _created = DateTime.UtcNow;

    private Topology? _topology;
    private DateTime _topologyAt = DateTime.MinValue;
    private readonly Dictionary<DateTime, (DateTime At, List<LanHealthLinkHour> Rows)> _liveHours = [];

    /// <summary>Wired clients changing switch port between topology reads, for MAC Flapping.</summary>
    internal MacMoveTracker MacMoves { get; } = new();
    private readonly Dictionary<string, (DateTime At, LanHealthReport Report)> _reports = new();

    /// <summary>Raised after a roll-up or a live refresh, so open pages and the alert evaluator can act.</summary>
    public event Action<LanHealthReport>? Refreshed;


    public LanHealthEngine(string slug, Func<CancellationToken, Task<NetworkOptimizerDbContext>> db, Func<MonitoringInfluxClient> influx,
        Func<UniFiConnectionService> connection, ILogger logger)
    {
        _slug = slug;
        _db = db;
        _influx = influx;
        _connection = connection;
        _logger = logger;
    }

    public string Slug => _slug;

    /// <summary>The notification clock and format, for text with no viewer (alerts).</summary>
    public NetworkOptimizer.Alerts.Interfaces.INotificationTimeZoneResolver? NotificationClock { get; set; }

    /// <summary>Firmware Rollout's console locator, so a step on the console's side of the path explains inform failures.</summary>
    public Firmware.IRolloutObserverLocator? ConsoleLocator { get; set; }

    /// <summary>The site's devices, clients and links as of the last console read.</summary>
    public sealed class Topology
    {
        public List<UniFiDeviceResponse> Devices { get; init; } = [];
        public List<UniFiClientResponse> Clients { get; init; } = [];
        /// <summary>Client names by MAC, online or offline, for findings that name one.</summary>
        public Dictionary<string, string> ClientNames { get; init; } = [];
        public List<LinkRecord> Links { get; init; } = [];
        public Dictionary<(string Mac, string IfName), int> NameMap { get; init; } = [];
        public Dictionary<string, string> TargetDevices { get; init; } = [];
        /// <summary>The fabric targets that are probing: a disabled one has no series to link to.</summary>
        public HashSet<string> EnabledTargets { get; init; } = [];
        public List<LanHealthExclusion> Exclusions { get; init; } = [];
        public bool ScoreFabricOnly { get; init; }
        public List<UniFiNetworkConfig> Networks { get; init; } = [];
        public List<UniFiPortProfile> PortProfiles { get; init; } = [];
        /// <summary>The console settings (Global Switch Settings), as Config Optimizer reads them.</summary>
        public System.Text.Json.JsonDocument? Settings { get; init; }
        public Dictionary<string, LinkRecord> DownstreamToLink { get; init; } = [];
        public Dictionary<string, HashSet<string>> SubtreeAps { get; init; } = [];
    }

    // ---------- Background roll-up ----------

    /// <summary>Runs from the site engine's tick; returns at once unless a run is due.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (now < _next) return;
        var connection = _connection();
        if (connection.HasNoConsole) return;
        if (!connection.IsConnected && now - _created < TimeSpan.FromMinutes(15)) return;
        _next = now + RunEvery;
        if (!await _gate.WaitAsync(0, ct)) return;
        try
        {
            var topology = await GetTopologyAsync(ct, force: true);
            if (topology == null || topology.Links.Count == 0) return;
            await PollPortInsightsAsync(ct);
            var latest = FloorHour(now - Settle).AddHours(-1);
            var oldest = FloorHour(now - Backfill);
            await using var db = await _db(ct);
            var have = (await db.LanHealthSiteHours.AsNoTracking()
                    .Where(h => h.HourStart >= oldest && h.HourStart <= latest && h.Version == Version)
                    .Select(h => h.HourStart).ToListAsync(ct))
                .Select(h => DateTime.SpecifyKind(h, DateTimeKind.Utc)).ToHashSet();
            var missing = new List<DateTime>();
            for (var h = latest; h >= oldest && missing.Count < HoursPerTick; h = h.AddHours(-1))
                if (!have.Contains(h)) missing.Add(h);
            var sw = Stopwatch.StartNew();
            // Each hour's trailing score reads its 48 hours and their 14-day baseline: loaded once for the whole pass.
            var stored = missing.Count == 0 ? new Dictionary<string, List<LanHealthLinkHour>>() : await LoadRowsAsync(db,
                missing.Min().AddHours(-47).AddDays(-LanHealthReportBuilder.BaselineDays), missing.Max().AddHours(1), ct);
            // Oldest first, so each hour's trailing score can read the hours before it.
            foreach (var hour in missing.OrderBy(h => h))
            {
                ct.ThrowIfCancellationRequested();
                var rows = await RollupHourAsync(hour, topology, ct);
                await SaveHourAsync(hour, rows, topology, stored, ct);
            }
            // Once per run of the app, and after the roll-up, whose own hours are scored already.
            if (!_linkScoresFilled)
            {
                await FillLinkScoresAsync(topology, latest, ct);
                _linkScoresFilled = true;
            }
            if (sw.Elapsed > SlowRun)
                _logger.LogInformation("LAN Health for {Site} rolled up {Hours} hour(s) in {Seconds:0.0} s", _slug, missing.Count, sw.Elapsed.TotalSeconds);
            await PruneAsync(ct);
            await using (var cutDb = await _db(ct))
                CutoverAt = await cutDb.LanHealthSiteHours.AsNoTracking().OrderBy(h => h.HourStart).Select(h => (DateTime?)h.HourStart).FirstOrDefaultAsync(ct) is DateTime c
                    ? DateTime.SpecifyKind(c, DateTimeKind.Utc) : null;
            lock (_reports) _reports.Clear();
            // Alert text has no viewer: it reads on the notification clock and format, as every alert does.
            var zone = NotificationClock != null ? await NotificationClock.ResolveAsync(_slug, ct) : TimeZoneInfo.Utc;
            var format = NotificationClock != null ? await NotificationClock.ResolveFormatAsync(_slug, ct) : DisplayFormat.Fallback;
            var report = await GetReportAsync(48, zone, format, ct, labelZone: true);
            Refreshed?.Invoke(report);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "LAN Health run failed for site {Site}", _slug);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> ConfigChangedSinceTopologyAsync(CancellationToken ct)
    {
        if (_topology == null) return false;
        try
        {
            await using var db = await _db(ct);
            var latest = await db.ConfigChanges.AsNoTracking().OrderByDescending(c => c.OccurredAt).Select(c => (DateTime?)c.OccurredAt).FirstOrDefaultAsync(ct);
            return latest is DateTime l && DateTime.SpecifyKind(l, DateTimeKind.Utc) > _topologyAt;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "LAN Health: change check failed for {Site}", _slug);
            return false;
        }
    }

    private string _portState = "";

    /// <summary>
    /// True when the console's device list (its own 15 s cache) shows a port's speed, negotiation or
    /// link state, or a device's uplink speed, other than the topology was built from.
    /// </summary>
    private async Task<bool> PortsChangedSinceTopologyAsync(CancellationToken ct)
    {
        if (_topology == null || _connection().Client is not { } client) return false;
        try
        {
            var devices = await client.GetDevicesAsync(ct);
            return devices is { Count: > 0 } && PortState(devices) != _portState;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "LAN Health: port check failed for {Site}", _slug);
            return false;
        }
    }

    /// <summary>Each device's port speed, autonegotiation and link state, and its uplink speed, as one comparable string.</summary>
    [NetworkOptimizer.Core.VendorSpecific("UniFi", "Reads port_table and uplink speed fields")]
    internal static string PortState(IEnumerable<UniFiDeviceResponse> devices) => string.Join(';',
        devices.Where(d => !string.IsNullOrEmpty(d.Mac)).OrderBy(d => LanLinkBuilder.Mac(d.Mac), StringComparer.Ordinal)
            .Select(d => $"{LanLinkBuilder.Mac(d.Mac)}^{d.Uplink?.Speed}|" + string.Join(',',
                (d.PortTable ?? []).OrderBy(p => p.PortIdx).Select(p => $"{p.PortIdx}:{p.Speed}:{(p.Autoneg ? 'a' : 'f')}:{(p.Up ? 'u' : 'd')}"))));

    /// <summary>Reads the console and the site database for the current topology, cached briefly.</summary>
    public async Task<Topology?> GetTopologyAsync(CancellationToken ct, bool force = false)
    {
        if (!force && _topology != null && DateTime.UtcNow - _topologyAt < TopologyCache) return _topology;
        var connection = _connection();
        if (connection.Client is not { } client) return _topology;
        List<UniFiDeviceResponse> devices;
        List<UniFiClientResponse> clients;
        try
        {
            devices = await client.GetDevicesAsync(ct) ?? [];
            clients = await client.GetClientsAsync(ct) ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "LAN Health: console read failed for {Site}", _slug);
            return _topology;
        }
        // A disconnected console answers with an empty device list. Never cache that: keep the last real
        // topology (or none) and read again on the next call, so data returns as soon as the console does.
        if (devices.Count == 0) return _topology;
        List<UniFiNetworkConfig> networks = [];
        List<UniFiPortProfile> profiles = [];
        System.Text.Json.JsonDocument? settings = null;
        try
        {
            networks = await client.GetNetworkConfigsAsync(ct) ?? [];
            profiles = await client.GetPortProfilesAsync(ct) ?? [];
            settings = await client.GetSettingsRawAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "LAN Health: network config read failed for {Site}", _slug);
        }
        var roles = new Dictionary<string, DeviceType>();
        foreach (var d in connection.CachedDevices ?? [])
            if (!string.IsNullOrEmpty(d.Mac)) roles[LanLinkBuilder.Mac(d.Mac)] = d.Type;

        // Names through the app's one naming path (ClientNames), with UniFi's display names and, for a
        // client that is offline now (a sleeping PC), its name from the console's client history.
        IReadOnlyDictionary<string, string> displayNames = new Dictionary<string, string>();
        List<UniFiClientDetailResponse> history = [];
        try
        {
            displayNames = await NetworkOptimizer.UniFi.ClientDisplayNameCache.GetAsync(client);
            // Offline clients are named from the console's client history through ClientNames, as Live
            // Traffic names them; 90 days, the LAN map's lookback.
            history = await client.GetClientHistoryAsync(OfflineNameLookbackHours, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "LAN Health: client names read failed for {Site}", _slug);
        }
        var offlineNames = history.Where(h => !string.IsNullOrEmpty(h.Mac))
            .GroupBy(h => LanLinkBuilder.Mac(h.Mac))
            .Select(g => (g.Key, Name: NetworkOptimizer.UniFi.ClientNames.For(g.First())))
            .Where(x => x.Name != null).ToDictionary(x => x.Key, x => x.Name!);
        var portClients = clients.Select(c => new LanLinkBuilder.PortClient(LanLinkBuilder.Mac(c.Mac),
            NetworkOptimizer.UniFi.ClientNames.Choose(displayNames.GetValueOrDefault(c.Mac.ToLowerInvariant()), c.Name, c.UnifiDeviceInfoFromUcore?.Name,
                c.Hostname, c.IsUniFiDevice) ?? offlineNames.GetValueOrDefault(LanLinkBuilder.Mac(c.Mac)) ?? LanLinkBuilder.Mac(c.Mac),
            c.SwMac, c.SwPort, c.ApMac, c.IsWired)).ToList();
        var clientNames = new Dictionary<string, string>(offlineNames);
        foreach (var c in portClients) clientNames[c.Mac] = c.Name;
        var links = LanLinkBuilder.Build(devices, portClients, roles, offlineNames,
            profiles.Where(p => !string.IsNullOrEmpty(p.Id)).GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First().Name ?? ""));

        // A server or NAS (a hypervisor's VMs) puts many MACs on one port by design: the audit's own
        // device classification marks those ports, so the unmanaged-switch check leaves them alone.
        var detection = new NetworkOptimizer.Audit.Services.DeviceTypeDetectionService();
        var historyByMac = history.Where(h => !string.IsNullOrEmpty(h.Mac)).GroupBy(h => LanLinkBuilder.Mac(h.Mac)).ToDictionary(g => g.Key, g => g.First());
        bool IsServer(NetworkOptimizer.Core.Enums.ClientDeviceCategory c) => c is NetworkOptimizer.Core.Enums.ClientDeviceCategory.Server or NetworkOptimizer.Core.Enums.ClientDeviceCategory.NAS;
        foreach (var l in links.Where(l => l.Kind == LinkKind.Access))
        {
            var onPort = clients.Where(c => c.IsWired && c.SwPort == l.Upstream.PortIdx && LanLinkBuilder.Mac(c.SwMac) == l.Upstream.DeviceMac).ToList();
            var categories = onPort.Select(c => detection.DetectDeviceType(c).Category).ToList();
            var ouis = onPort.Select(c => (string?)c.Oui).ToList();
            if (l.ClientMac is { } cm && historyByMac.TryGetValue(cm, out var h))
            {
                categories.Add(detection.DetectDeviceType(h).Category);
                ouis.Add(h.Oui);
            }
            if (l.ClientMac is { } mac)
                l.ClientIp = onPort.FirstOrDefault(c => LanLinkBuilder.Mac(c.Mac) == mac && !string.IsNullOrEmpty(c.Ip))?.Ip
                    ?? (historyByMac.TryGetValue(mac, out var last) ? last.LastIp ?? last.Ip : null);
            l.ServerOnPort = categories.Any(IsServer);
            l.AlwaysOnClient = categories.Any(LanHealthEvidenceBuilder.NeverSleeps) || ouis.Any(LanHealthEvidenceBuilder.IsUbiquitiOui)
                || l.UpstreamPort.PoePowerW is > 0.5;
        }

        await using var db = await _db(ct);
        var nameMap = (await db.InterfaceNameMaps.AsNoTracking().Where(m => m.PortNumber != null)
                .Select(m => new { m.DeviceMac, m.IfName, m.PortNumber }).ToListAsync(ct))
            .GroupBy(m => (LanLinkBuilder.Mac(m.DeviceMac), m.IfName))
            .ToDictionary(g => g.Key, g => g.First().PortNumber!.Value);
        var fabricTargets = await db.MonitoringTargets.AsNoTracking()
                .Where(t => t.TargetType == MonitoringTargetType.Fabric && t.DeviceMac != null)
                .Select(t => new { t.TargetId, t.DeviceMac, t.Enabled }).ToListAsync(ct);
        var targets = fabricTargets.GroupBy(t => t.TargetId).ToDictionary(g => g.Key, g => LanLinkBuilder.Mac(g.First().DeviceMac));
        var enabledTargets = fabricTargets.Where(t => t.Enabled).Select(t => t.TargetId).ToHashSet();
        var exclusions = await db.LanHealthExclusions.AsNoTracking().ToListAsync(ct);

        // Probed devices below each device: probes to switches never score, so a switch's link is judged by the devices under it.
        var byMac = devices.Where(d => !string.IsNullOrEmpty(d.Mac)).GroupBy(d => LanLinkBuilder.Mac(d.Mac)).ToDictionary(g => g.Key, g => g.First());
        var downstreamToLink = links.Where(l => l.IsFabric).GroupBy(l => l.Downstream.DeviceMac).ToDictionary(g => g.Key, g => g.First());
        var children = links.Where(l => l.IsFabric).GroupBy(l => l.Upstream.DeviceMac).ToDictionary(g => g.Key, g => g.Select(l => l.Downstream.DeviceMac).ToList());
        var probedMacs = targets.Values.ToHashSet();
        var subtreeAps = new Dictionary<string, HashSet<string>>();
        foreach (var mac in downstreamToLink.Keys)
        {
            var set = new HashSet<string>();
            var stack = new Stack<string>([mac]);
            var seen = new HashSet<string>();
            while (stack.Count > 0)
            {
                var m = stack.Pop();
                if (!seen.Add(m)) continue;
                var role = roles.TryGetValue(m, out var r) ? r : byMac.TryGetValue(m, out var d) ? d.DeviceType : DeviceType.Unknown;
                if (ProbeCounts(role) && probedMacs.Contains(m)) set.Add(m);
                foreach (var c in children.GetValueOrDefault(m) ?? []) stack.Push(c);
            }
            subtreeAps[mac] = set;
        }

        _topology = new Topology
        {
            Devices = devices,
            Clients = clients,
            ClientNames = clientNames,
            Links = links,
            NameMap = nameMap,
            TargetDevices = targets,
            EnabledTargets = enabledTargets,
            Exclusions = exclusions,
            ScoreFabricOnly = exclusions.Any(e => e.Scope == "access-all" && e.Level == (int)ExclusionLevel.ExcludeFromScore),
            Networks = networks,
            PortProfiles = profiles,
            Settings = settings,
            DownstreamToLink = downstreamToLink,
            SubtreeAps = subtreeAps,
        };
        _topologyAt = DateTime.UtcNow;
        _portState = PortState(devices);
        // Wired clients by the port they sit on, named as the links name it ("Switch A Port 3").
        var portName = devices.Where(d => !string.IsNullOrEmpty(d.Mac)).GroupBy(d => LanLinkBuilder.Mac(d.Mac)).ToDictionary(g => g.Key, g => g.First().Name ?? g.Key);
        string PortLabel(string mac, int port) => $"{portName.GetValueOrDefault(LanLinkBuilder.Mac(mac)) ?? mac} Port {port}";
        var uplinkPath = new Dictionary<string, IReadOnlyCollection<string>>();
        IReadOnlyCollection<string> UplinkPath(string switchMac)
        {
            var key = LanLinkBuilder.Mac(switchMac);
            return uplinkPath.TryGetValue(key, out var known) ? known : uplinkPath[key] = MacMoveTracker.UplinkPath(key, downstreamToLink, PortLabel);
        }
        MacMoves.Observe(_topologyAt, clients.Where(c => c.IsWired && c.SwPort is > 0 && !string.IsNullOrEmpty(c.SwMac))
            .Select(c => (c.Mac, NetworkOptimizer.UniFi.ClientNames.For(c) ?? c.Mac, PortLabel(c.SwMac!, c.SwPort!.Value), UplinkPath(c.SwMac!))));
        return _topology;
    }

    /// <summary>Reads one hour from Influx and builds every link's row.</summary>
    internal async Task<List<LanHealthLinkHour>> RollupHourAsync(DateTime hour, Topology topology, CancellationToken ct)
    {
        var influx = _influx();
        var to = hour.AddHours(1);
        var portsTask = influx.QueryLanPortStatsAsync(hour, to, TimeSpan.FromHours(1), LanHealthEvidenceBuilder.PortFields, ct);
        var eventsTask = influx.QueryLanEventsAsync(hour.AddMinutes(-15), to, LanHealthEvidenceBuilder.EventTypes, ct);
        var lossTask = influx.QueryFabricLossSamplesAsync(hour, to, ct);
        var probesTask = influx.QueryFabricProbeSummaryAsync(hour, to, ct);
        var devicesTask = influx.QueryLanDeviceFieldsAsync(hour, to, TimeSpan.FromHours(1), LanHealthEvidenceBuilder.DeviceFields, ct);
        // A day back, so the reboot-loop guard can count a device's earlier boots.
        var rebootsTask = influx.QueryDeviceRebootsInRangeAsync(hour - RebootLoopWindow, to, ct);
        var hasMlo = topology.Links.Any(l => l.Kind == LinkKind.FabricMeshMlo);
        var peaksTask = hasMlo
            ? influx.QueryLanDevicePeaksAsync(hour, to, TimeSpan.FromHours(1), LanHealthEvidenceBuilder.DevicePeakFields, ct)
            : Task.FromResult<IReadOnlyList<(DateTime, string, string, double)>>([]);
        var movedTask = hasMlo
            ? influx.QueryLanDeviceFieldChangesAsync(hour, to, TimeSpan.FromHours(1), LanHealthEvidenceBuilder.MloStateFields, ct)
            : Task.FromResult<IReadOnlyList<(DateTime, string, string)>>([]);
        await Task.WhenAll(portsTask, eventsTask, lossTask, probesTask, devicesTask, rebootsTask, peaksTask, movedTask);

        var explain = await ExplainWindowsAsync(hour, to, topology, eventsTask.Result, rebootsTask.Result, ct);
        explain.AddRange(await ClientChangeWindowsAsync(hour, topology, ct));
        // One boot can write several reboot points; one per device per ten minutes.
        var reboots = rebootsTask.Result
            .GroupBy(r => LanLinkBuilder.Mac(r.DeviceMac))
            .ToDictionary(g => g.Key, g => g.Select(r => r.BootedAt).OrderBy(t => t)
                .Aggregate(new List<DateTime>(), (acc, t) => { if (acc.Count == 0 || (t - acc[^1]).TotalMinutes > 10) acc.Add(t); return acc; })
                .Where(t => t >= hour && t < to).ToList());
        var inputs = new LanHealthEvidenceBuilder.HourInputs
        {
            Hour = hour,
            Ports = portsTask.Result,
            Events = eventsTask.Result.Where(e => e.Time >= hour && e.Time < to).ToList(),
            Loss = lossTask.Result,
            Probes = probesTask.Result,
            Devices = devicesTask.Result,
            DevicePeaks = peaksTask.Result,
            DeviceFieldChanges = movedTask.Result,
            TargetDevices = topology.TargetDevices,
            NameMap = topology.NameMap,
            Explain = explain,
            Reboots = reboots,
            PortInsightsAvailable = PortInsightsAvailable,
        };
        var hours = await LanHealthHourBuilder.BuildAsync(topology.Links, inputs, topology.DownstreamToLink, topology.SubtreeAps, Version,
            (mac, start, end, fields, keys) => influx.QueryLanPortRawAsync(mac, start, end, fields, ct, keys), _logger, ct);
        var rows = hours.Select(h => h.Row).ToList();
        await MarkMeshSignalBasisAsync(hour, to, topology, rows, rebootsTask.Result, ct);
        return rows;
    }

    /// <summary>How far back a booted device's previous firmware is looked up.</summary>
    internal static readonly TimeSpan PreviousFirmwareLookback = DeviceFirmwareHistory.PreviousLookback;

    /// <summary>
    /// Sets <see cref="LanHealthLinkHour.MeshSignalBasis"/> on the hour's mesh rows whose either end booted across a
    /// known basis change, from the boot's firmware against the device's previous boot. Reads further back only when
    /// a boot has no earlier one in the day already read.
    /// </summary>
    private async Task MarkMeshSignalBasisAsync(DateTime hour, DateTime to, Topology topology, List<LanHealthLinkHour> rows,
        IReadOnlyList<MonitoringInfluxClient.DeviceRebootPoint> recent, CancellationToken ct)
    {
        var ends = topology.Links.Where(l => l.IsMesh).SelectMany(l => new[] { l.Upstream.DeviceMac, l.Downstream.DeviceMac }).ToHashSet();
        var booted = recent.Count(r => r.BootedAt >= hour && r.BootedAt < to && ends.Contains(LanLinkBuilder.Mac(r.DeviceMac))
            && !string.IsNullOrWhiteSpace(r.FirmwareVersion));
        if (booted == 0) return;
        var history = recent;
        // A boot with no earlier one in the day read: its previous firmware is further back.
        if (FirmwareChanges(hour, to, ends, recent).Count < booted)
        {
            try { history = await _influx().QueryDeviceRebootsInRangeAsync(hour - PreviousFirmwareLookback, to, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "LAN Health: firmware history lookup failed for {Site}", _slug);
            }
        }
        var changes = FirmwareChanges(hour, to, ends, history);
        var links = topology.Links.Where(l => l.IsMesh).ToDictionary(l => l.Id);
        foreach (var row in rows)
            if (links.TryGetValue(row.LinkId, out var link))
                row.MeshSignalBasis = SignalBasisChange(link, row, changes);
    }

    /// <summary>
    /// Each boot in [<paramref name="from"/>, <paramref name="to"/>) on one of <paramref name="macs"/> that has an
    /// earlier boot to compare: the device's previous firmware and the one it booted. Points of one boot land within
    /// minutes of each other, so the previous boot is the latest point over ten minutes before.
    /// </summary>
    internal static List<(string Mac, string Previous, string Current)> FirmwareChanges(DateTime from, DateTime to,
        IReadOnlySet<string> macs, IEnumerable<MonitoringInfluxClient.DeviceRebootPoint> points) =>
        DeviceFirmwareHistory.Changes(from, to, macs, points).Select(c => (c.Mac, c.Previous, c.Current)).ToList();

    /// <summary>The known basis change either end of an MLO mesh backhaul booted across in the hour; null when none.</summary>
    internal static string? SignalBasisChange(LinkRecord link, LanHealthLinkHour row, IEnumerable<(string Mac, string Previous, string Current)> changes)
    {
        var mlo = link.Kind == LinkKind.FabricMeshMlo || row.MloMembers > 1;
        return changes.Where(c => c.Mac == link.Upstream.DeviceMac || c.Mac == link.Downstream.DeviceMac)
            .Select(c => MeshSignalBasis.Crossed(c.Previous, c.Current, mlo)).FirstOrDefault(b => b != null);
    }

    /// <summary>How far back an access port's previous client is looked up.</summary>
    internal static readonly TimeSpan ClientChangeLookback = TimeSpan.FromHours(24);

    /// <summary>
    /// The hour's <see cref="ClientChangeWindows"/>, from the stored hours: the hour's own row when it is being
    /// recomputed, else the live client, against the latest row before it.
    /// </summary>
    private async Task<List<ExplainWindow>> ClientChangeWindowsAsync(DateTime hour, Topology topology, CancellationToken ct)
    {
        try
        {
            await using var db = await _db(ct);
            var since = hour - ClientChangeLookback;
            var access = (int)LinkKind.Access;
            var rows = await db.LanHealthLinkHours.AsNoTracking()
                .Where(r => r.Kind == access && r.HourStart >= since && r.HourStart <= hour && r.ClientMac != null)
                .Select(r => new { r.LinkId, r.HourStart, r.ClientMac, r.ClientsBehind }).ToListAsync(ct);
            var before = rows.Where(r => r.HourStart < hour).GroupBy(r => r.LinkId)
                .ToDictionary(g => g.Key, g =>
                {
                    var last = g.MaxBy(r => r.HourStart)!;
                    return (Mac: last.ClientMac!, Clients: last.ClientsBehind);
                });
            var stored = rows.Where(r => r.HourStart == hour).GroupBy(r => r.LinkId).ToDictionary(g => g.Key, g => g.First().ClientMac!);
            return ClientChangeWindows(hour, topology.Links, before, stored).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "LAN Health: client change lookup failed for {Site}", _slug);
            return [];
        }
    }

    /// <summary>
    /// The whole hour on each access port whose client differs from the one its latest earlier hour names: the
    /// swap's unplug, plug-in, and the new client's boot all drop the link. Keyed on the port's client, so it covers
    /// that port only. Only after an hour with one client on the port: behind an unmanaged switch, or on a server
    /// or NAS port with VMs, the named client is whichever spoke last, so it changes with no swap.
    /// </summary>
    internal static IEnumerable<ExplainWindow> ClientChangeWindows(DateTime hour, IEnumerable<LinkRecord> links,
        IReadOnlyDictionary<string, (string Mac, int Clients)> clientBefore, IReadOnlyDictionary<string, string> storedClient)
    {
        foreach (var l in links.Where(l => l.Kind == LinkKind.Access && !l.ServerOnPort && l.Downstream.DeviceMac.Length > 0))
        {
            var now = storedClient.GetValueOrDefault(l.Id) ?? l.ClientMac;
            if (now == null || !clientBefore.TryGetValue(l.Id, out var before) || before.Clients > 1
                || string.Equals(before.Mac, now, StringComparison.OrdinalIgnoreCase)) continue;
            yield return new ExplainWindow(hour, hour.AddHours(1), l.Downstream.DeviceMac, ExplainReason.ClientChanged, before.Mac);
        }
    }

    /// <summary>How long one Re-pair Uplink run can keep an AP's uplink unsettled. The aligner adds its own two minutes.</summary>
    internal static readonly TimeSpan RepairUplinkRun = TimeSpan.FromMinutes(3);

    /// <summary>
    /// A Re-pair Uplink press explains what starts on that AP's links while the run lasts. Never
    /// the AP's own uplink-returned event: it follows every drop, so a failing backhaul explained itself.
    /// </summary>
    internal static IEnumerable<ExplainWindow> RepairWindows(IEnumerable<MonitoringInfluxClient.LanEventPoint> events) =>
        events.Where(e => e.EventType == MeshOptimizationService.RepairEventType)
            .Select(e => new ExplainWindow(e.Time, e.Time + RepairUplinkRun, LanLinkBuilder.Mac(e.DeviceMac), ExplainReason.RepairUplink));

    /// <summary>
    /// What explains a relink in the hour: a reboot, a device state window padded by a poll on each
    /// side, a Change Control change to the device or its port profile, and a Firmware Rollout wave
    /// on the device, anything above it, or the mesh parent it had during the step.
    /// </summary>
    private async Task<List<ExplainWindow>> ExplainWindowsAsync(DateTime from, DateTime to, Topology topology,
        IReadOnlyList<MonitoringInfluxClient.LanEventPoint> events, IReadOnlyList<MonitoringInfluxClient.DeviceRebootPoint> reboots, CancellationToken ct)
    {
        var windows = RebootWindows(reboots, from.AddMinutes(-10)).ToList();
        windows.AddRange(StateWindows(events, to));
        windows.AddRange(RepairWindows(events));

        try
        {
            await using var chDb = await _db(ct);
            var moves = await chDb.ApChannelChanges.AsNoTracking()
                .Where(c => c.ChangedAtUtc >= from.AddMinutes(-5) && c.ChangedAtUtc < to.AddMinutes(5)).ToListAsync(ct);
            windows.AddRange(BackhaulChannelWindows(moves, topology.Links));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "LAN Health: channel changes unavailable for {Site}", _slug);
        }

        try
        {
            await using var db = await _db(ct);
            var changes = await db.ConfigChanges.AsNoTracking().Where(c => c.OccurredAt >= from.AddMinutes(-5) && c.OccurredAt < to.AddMinutes(30)).ToListAsync(ct);
            if (changes.Count > 0)
            {
                // A Network app upgrade restarts the app: every AP's inform fails for a few minutes. Change
                // Control records it when it notices, so the window reaches back before that.
                foreach (var up in changes.Where(c => c.Kind == ConfigChangeKind.NetworkAppUpgrade))
                    windows.Add(new ExplainWindow(up.OccurredAt.AddMinutes(-30), up.OccurredAt.AddMinutes(10), "", ExplainReason.NetworkAppUpgrade));
                var ids = changes.Select(c => c.Id).ToList();
                var objects = await db.ConfigChangeObjects.AsNoTracking().Where(o => ids.Contains(o.ChangeId)).ToListAsync(ct);
                var deviceById = topology.Devices.Where(d => !string.IsNullOrEmpty(d.Id)).GroupBy(d => d.Id).ToDictionary(g => g.Key, g => LanLinkBuilder.Mac(g.First().Mac));
                foreach (var o in objects)
                {
                    var change = changes.First(c => c.Id == o.ChangeId);
                    var detail = ChangeDetail.Format(change.ActorName, change.Summary);
                    if (o.Collection == "device" && deviceById.TryGetValue(o.ObjectId, out var mac))
                        windows.Add(new ExplainWindow(change.OccurredAt, change.OccurredAt, mac, ExplainReason.PortProfileChanged, detail));
                    else if (o.Collection == "portconf")
                        foreach (var l in topology.Links.Where(l => l.UpstreamPort.PortProfileId == o.ObjectId))
                            windows.Add(new ExplainWindow(change.OccurredAt, change.OccurredAt, l.Upstream.DeviceMac, ExplainReason.PortProfileChanged, detail));
                    else if (ChangesApLock(o))
                        foreach (var ap in RadioDevices(topology.Devices, topology.Links))
                            windows.Add(new ExplainWindow(change.OccurredAt, change.OccurredAt, ap, ExplainReason.PortProfileChanged, detail));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "LAN Health: change lookup failed for {Site}", _slug);
        }

        // Firmware Rollout: the upgraded device and every device below it drop while it reboots.
        try
        {
            await using var db = await _db(ct);
            var steps = await NetworkOptimizer.Storage.Repositories.ChangeControlRepository.QueryRolloutDowntimeAsync(db, from.AddMinutes(-10), to, ct);
            // Firmware Rollout's own dark set: a step on the path between a device and the console (a
            // self-hosted console behind its own switch) cuts the device off without dropping its links.
            List<Firmware.RolloutDeviceObservation>? observed = null;
            Firmware.RolloutObserverPositions? positions = null;
            if (steps.Count > 0 && ConsoleLocator != null)
            {
                observed = topology.Devices.Where(d => !string.IsNullOrEmpty(d.Mac)).Select(d => new Firmware.RolloutDeviceObservation
                {
                    Mac = LanLinkBuilder.Mac(d.Mac),
                    UplinkMac = d.Uplink?.UplinkMac is { Length: > 0 } u ? LanLinkBuilder.Mac(u) : null,
                    LastUplinkMac = d.LastUplink?.UplinkMac is { Length: > 0 } lu ? LanLinkBuilder.Mac(lu) : null,
                    WirelessUplink = string.Equals(d.Uplink?.Type, "wireless", StringComparison.OrdinalIgnoreCase),
                    IsGateway = d.DeviceType == DeviceType.Gateway,
                }).ToList();
                try { positions = await ConsoleLocator.LocateAsync(observed, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "LAN Health: console locate failed for {Site}", _slug); }
            }
            foreach (var s in steps)
            {
                var start = s.WentDownAt!.Value.AddMinutes(-2);
                var end = (s.BackAt ?? to).AddMinutes(5);
                var stepMac = LanLinkBuilder.Mac(s.DeviceMac);
                IReadOnlyList<string> meshChildren = [];
                try { meshChildren = await _influx().QueryMeshChildrenOfAsync(stepMac, start, end, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "LAN Health: mesh child lookup failed for {Site}", _slug); }
                var below = RolloutAffected(stepMac, topology, meshChildren);
                foreach (var mac in below)
                    windows.Add(new ExplainWindow(start, end, mac, ExplainReason.FirmwareRolloutWave, s.ToVersion));
                if (observed != null && positions != null)
                {
                    var isAp = topology.Devices.Any(d => LanLinkBuilder.Mac(d.Mac) == stepMac && d.DeviceType == DeviceType.AccessPoint);
                    foreach (var mac in Firmware.RolloutDarkSet.DevicesDarkenedBy(stepMac, !isAp, observed, positions).Where(m => !below.Contains(m)))
                        windows.Add(new ExplainWindow(start, end, mac, ExplainReason.ConsoleCutOff, s.ToVersion));
                }
            }

            // A UniFi OS update has no step row: its downtime lives in the plan.
            var plans = await db.FirmwareRolloutPlans.AsNoTracking()
                .Where(p => p.StartedAt != null && p.StartedAt < to && (p.CompletedAt == null || p.CompletedAt >= from.AddMinutes(-10)))
                .ToListAsync(ct);
            foreach (var w in UniFiOsUpdateWindows(plans, topology, to))
                windows.Add(w);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "LAN Health: rollout lookup failed for {Site}", _slug);
        }

        // Device Restart: the restarted device and everything below it, from the first command until it is back.
        // A boot's own reboot point is only ±3 minutes, and only on the device itself.
        try
        {
            await using var db = await _db(ct);
            var restarts = await db.DeviceRestartRequests.AsNoTracking()
                .Where(r => r.StartedAt != null && r.StartedAt < to && (r.CompletedAt == null || r.CompletedAt >= from.AddMinutes(-10)))
                .ToListAsync(ct);
            foreach (var r in restarts)
            {
                var start = r.StartedAt!.Value.AddMinutes(-1);
                var end = (r.CompletedAt ?? to).AddMinutes(5);
                var detail = r.Method == DeviceRestartMethod.PoeCycle
                    ? nameof(Monitoring.RebootReason.RebootCategory.PowerCycle)
                    : nameof(Monitoring.RebootReason.RebootCategory.CommandedReboot);
                foreach (var mac in Below(LanLinkBuilder.Mac(r.DeviceMac), topology))
                    windows.Add(new ExplainWindow(start, end, mac, ExplainReason.DeviceRebooted, detail));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "LAN Health: device restart lookup failed for {Site}", _slug);
        }
        return windows;

    }

    /// <summary>A device's boot with no known cause stops explaining drops at this many such boots within <see cref="RebootLoopWindow"/>.</summary>
    internal const int RebootLoopBoots = 3;

    /// <summary>How far back <see cref="RebootLoopBoots"/> counts.</summary>
    internal static readonly TimeSpan RebootLoopWindow = TimeSpan.FromHours(24);

    /// <summary>
    /// A ±3 minute window per reboot point at or after <paramref name="from"/>, its detail the cause (RebootCategory)
    /// so PoE Power Cycling counts only power losses. A boot with no known cause explains nothing once it is the
    /// device's <see cref="RebootLoopBoots"/>th such boot within <see cref="RebootLoopWindow"/>: no alert fires for
    /// an Unknown reboot, so a device in a reboot loop must still leave its links Flapping.
    /// </summary>
    internal static IEnumerable<ExplainWindow> RebootWindows(IEnumerable<MonitoringInfluxClient.DeviceRebootPoint> reboots, DateTime from)
    {
        static bool NoCause(string? category) =>
            string.IsNullOrEmpty(category) || category == nameof(Monitoring.RebootReason.RebootCategory.Unknown);

        foreach (var device in reboots.GroupBy(r => LanLinkBuilder.Mac(r.DeviceMac)))
        {
            // One boot can write several points ten minutes apart at most; a boot has no cause only if none of its points name one.
            var boots = new List<List<MonitoringInfluxClient.DeviceRebootPoint>>();
            foreach (var r in device.OrderBy(r => r.BootedAt))
            {
                if (boots.Count > 0 && (r.BootedAt - boots[^1][^1].BootedAt).TotalMinutes <= 10) boots[^1].Add(r);
                else boots.Add([r]);
            }
            var noCauseAt = boots.Where(b => b.All(p => NoCause(p.Category))).Select(b => b[0].BootedAt).ToList();

            foreach (var boot in boots)
            {
                var at = boot[0].BootedAt;
                if (boot.All(p => NoCause(p.Category)) && noCauseAt.Count(t => t <= at && t > at - RebootLoopWindow) >= RebootLoopBoots)
                    continue;
                foreach (var r in boot.Where(r => r.BootedAt >= from))
                    yield return new ExplainWindow(r.BootedAt.AddMinutes(-3), r.BootedAt.AddMinutes(3), device.Key, ExplainReason.DeviceRebooted,
                        string.IsNullOrEmpty(r.Category) ? null : r.Category);
            }
        }
    }

    /// <summary>
    /// Whether a changed object adds, changes, or removes a client's AP lock. UniFi provisions every AP on that, and the
    /// console often shows no Provisioning state for it, so Change Control's row is the only record.
    /// </summary>
    internal static bool ChangesApLock(ConfigChangeObject o) =>
        o.Collection == "user" && o.FieldsJson.Contains("\"fixed_ap_", StringComparison.Ordinal);

    /// <summary>The site's devices with radios: every Access Point, and any device serving a mesh link (a gateway or switch with Wi-Fi).</summary>
    internal static HashSet<string> RadioDevices(IEnumerable<UniFiDeviceResponse> devices, IEnumerable<LinkRecord> links)
    {
        var macs = devices.Where(d => d.DeviceType == DeviceType.AccessPoint && !string.IsNullOrEmpty(d.Mac)).Select(d => LanLinkBuilder.Mac(d.Mac)).ToHashSet();
        foreach (var l in links.Where(l => l.IsMesh)) { macs.Add(l.Upstream.DeviceMac); macs.Add(l.Downstream.DeviceMac); }
        return macs;
    }

    /// <summary>Device states that explain a relink: the console is changing the device. Offline and error states never do.</summary>
    internal static readonly HashSet<string> ExplainingStates = ["Pending", "Upgrading", "Provisioning", "Adopting", "Deleting"];

    /// <summary>
    /// A window per stretch a device spent in an <see cref="ExplainingStates"/> state, from the recorder's state
    /// events. Any other state (Online, Offline, an error) closes the stretch: a device knocked offline by a
    /// flapping uplink must not have those drops explained away.
    /// </summary>
    internal static IEnumerable<ExplainWindow> StateWindows(IEnumerable<MonitoringInfluxClient.LanEventPoint> events, DateTime to)
    {
        var pad = TimeSpan.FromMinutes(1);
        foreach (var g in events.Where(e => e.EventType == LanPortSnapshotRecorder.StateEventType).GroupBy(e => LanLinkBuilder.Mac(e.DeviceMac)))
        {
            DateTime? start = null;
            string? state = null;
            foreach (var e in g.OrderBy(e => e.Time))
            {
                if (e.NewValue is { } v && ExplainingStates.Contains(v)) { start ??= e.Time; state = v; continue; }
                if (start is DateTime s) yield return new ExplainWindow(s - pad, e.Time + pad, g.Key, Reason(state), state);
                start = null;
            }
            if (start is DateTime open) yield return new ExplainWindow(open - pad, to + pad, g.Key, Reason(state), state);
        }

        static ExplainReason Reason(string? state) => state == "Upgrading" ? ExplainReason.DeviceUpgrading : ExplainReason.DeviceProvisioning;
    }

    private readonly HashSet<(string, int, string)> _anomaliesSeen = [];

    /// <summary>The anomalies Port Anomalies scored at the last poll.</summary>
    internal IReadOnlyList<LanHealthPortInsights.Anomaly> PortAnomalies { get; private set; } = [];

    /// <summary>Whether Port Anomalies answered at the last poll (it then counts as an observer, even with nothing to say).</summary>
    public bool PortInsightsAvailable { get; private set; }

    /// <summary>Reads the port anomaly scores once a run and stores anomalies not yet stored.</summary>
    private async Task PollPortInsightsAsync(CancellationToken ct)
    {
        if (_connection().Client is not { } client) return;
        try
        {
            using var doc = await client.GetPortAnomaliesRawAsync(ct);
            PortInsightsAvailable = doc != null;
            if (doc == null) return;
            var influx = _influx();
            var now = DateTime.UtcNow;
            // Scores are current state: an anomaly is written when it appears, and again if it clears and returns.
            var current = LanHealthPortInsights.Parse(doc.RootElement).ToList();
            PortAnomalies = current;
            var keys = current.Select(a => (a.DeviceMac, a.PortIdx, a.Kind)).ToHashSet();
            foreach (var a in current.Where(a => !_anomaliesSeen.Contains((a.DeviceMac, a.PortIdx, a.Kind))))
                _ = influx.WriteEventAsync(a.DeviceMac, LanHealthPortInsights.EventType, "info", a.Kind,
                    a.PortIdx.ToString(System.Globalization.CultureInfo.InvariantCulture), null,
                    a.Score?.ToString(System.Globalization.CultureInfo.InvariantCulture), now);
            _anomaliesSeen.Clear();
            _anomaliesSeen.UnionWith(keys);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "LAN Health: Port Anomalies read failed for {Site}", _slug);
        }
    }

    /// <summary>
    /// A parent AP's channel move explains its mesh children's drops around it: the child rescans and rejoins. The
    /// window covers the children only, so the parent's own wired link is not explained by it.
    /// </summary>
    internal static IEnumerable<ExplainWindow> BackhaulChannelWindows(IEnumerable<NetworkOptimizer.Storage.Models.ApChannelChange> moves, IReadOnlyList<LinkRecord> links)
    {
        foreach (var m in moves)
        {
            var parent = LanLinkBuilder.Mac(m.ApMac);
            var detail = $"{m.PreviousChannel?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?"}>{m.NewChannel.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            foreach (var l in links.Where(l => l.IsMesh && l.Upstream.DeviceMac == parent))
                yield return new ExplainWindow(m.ChangedAtUtc.AddMinutes(-1), m.ChangedAtUtc.AddMinutes(2), l.Downstream.DeviceMac, ExplainReason.BackhaulChannelChange, detail);
        }
    }

    /// <summary>A device and every UniFi device below it in the uplink tree.</summary>
    /// <summary>
    /// What an upgrade of <paramref name="mac"/> takes down: everything below it now, plus each mesh child that had it as
    /// parent during the step (<paramref name="meshChildren"/>, from the recorded parent) and everything below that child.
    /// A child that failed over to another AP while its parent rebooted is no longer below it in the live topology.
    /// </summary>
    /// <summary>
    /// A Firmware Rollout window per UniFi OS update the plans took down, on the gateway and every device below it.
    /// Only a gateway console: a UniFi OS Server host or a CloudKey reboots no link.
    /// </summary>
    internal static IEnumerable<ExplainWindow> UniFiOsUpdateWindows(IEnumerable<FirmwareRolloutPlan> plans, Topology topology, DateTime to)
    {
        var gateways = topology.Devices.Where(d => d.DeviceType == DeviceType.Gateway && !string.IsNullOrEmpty(d.Mac))
            .Select(d => LanLinkBuilder.Mac(d.Mac)).ToHashSet();
        foreach (var p in plans)
        {
            Firmware.RolloutPlanDocument? doc;
            try { doc = System.Text.Json.JsonSerializer.Deserialize<Firmware.RolloutPlanDocument>(p.PlanJson); }
            catch (System.Text.Json.JsonException) { continue; }
            if (doc is not { IncludesUniFiOsUpdate: true, UniFiOsUpdate.WentDownAt: { } down } || string.IsNullOrWhiteSpace(doc.ConsoleMac)) continue;
            var consoleMac = LanLinkBuilder.Mac(doc.ConsoleMac);
            if (!gateways.Contains(consoleMac)) continue;
            var start = down.AddMinutes(-2);
            var end = (doc.UniFiOsUpdate.BackAt ?? p.CompletedAt ?? to).AddMinutes(5);
            foreach (var mac in Below(consoleMac, topology))
                yield return new ExplainWindow(start, end, mac, ExplainReason.FirmwareRolloutWave, doc.UniFiOsUpdate.TargetVersion);
        }
    }

    internal static HashSet<string> RolloutAffected(string mac, Topology topology, IEnumerable<string> meshChildren)
    {
        var set = Below(mac, topology).ToHashSet();
        foreach (var child in meshChildren)
            set.UnionWith(Below(LanLinkBuilder.Mac(child), topology));
        return set;
    }

    internal static IEnumerable<string> Below(string mac, Topology topology)
    {
        var seen = new HashSet<string>();
        var stack = new Stack<string>([mac]);
        while (stack.Count > 0)
        {
            var m = stack.Pop();
            if (!seen.Add(m)) continue;
            yield return m;
            foreach (var l in topology.Links.Where(l => l.IsFabric && l.Upstream.DeviceMac == m)) stack.Push(l.Downstream.DeviceMac);
        }
    }

    /// <summary>
    /// Stores the hour's rows and its site hour. <paramref name="stored"/> holds the stored rows the hour's trailing
    /// score reads; the hour's own rows replace its entries there, so the next hour reads them.
    /// </summary>
    private async Task SaveHourAsync(DateTime hour, List<LanHealthLinkHour> rows, Topology topology,
        Dictionary<string, List<LanHealthLinkHour>> stored, CancellationToken ct)
    {
        await using var db = await _db(ct);
        var old = await db.LanHealthLinkHours.Where(r => r.HourStart == hour).ToListAsync(ct);
        KeepStoredIdentity(rows, old);
        db.LanHealthLinkHours.RemoveRange(old);
        db.LanHealthLinkHours.AddRange(rows);
        await db.SaveChangesAsync(ct);

        foreach (var list in stored.Values) list.RemoveAll(r => r.HourStart == hour);
        foreach (var r in rows)
        {
            if (!stored.TryGetValue(r.LinkId, out var list)) stored[r.LinkId] = list = [];
            list.Add(r);
        }
        var (report, impairment, worst) = ScoreStoredHour(hour, rows, stored, topology);
        // Each link keeps the hour's score as the site hour does: the device page's LAN Health tile draws it.
        SetLinkScores(rows, report);
        var site = await db.LanHealthSiteHours.FirstOrDefaultAsync(h => h.HourStart == hour, ct);
        if (site == null) { site = new LanHealthSiteHour { HourStart = hour }; db.LanHealthSiteHours.Add(site); }
        site.Score = report.Score;
        site.HourImpairment = Math.Round(impairment, 4);
        site.Incidents = (int)rows.Sum(r => r.Drops + r.Relinks + r.LossBursts + (r.ErrorBursts > 0 ? 1 : 0));
        site.Explained = (int)rows.Sum(r => r.DropsExplained);
        site.FabricLinks = topology.Links.Count(l => l.IsFabric);
        site.AccessPorts = topology.Links.Count(l => !l.IsFabric);
        site.Worst = worst is { Length: > 200 } w ? w[..200] : worst;
        site.Version = Version;
        site.ComputedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Scores the links on the last day's hours that were stored before links kept a score, or the device page's LAN
    /// Health line covers only the hours since the upgrade. From the stored rows: nothing is read from InfluxDB. An
    /// hour with any score is left alone, since a link gone from the site stays unscored.
    /// </summary>
    internal async Task FillLinkScoresAsync(Topology topology, DateTime latest, CancellationToken ct)
    {
        await using var db = await _db(ct);
        var from = latest.AddHours(-24);
        var hours = (await db.LanHealthLinkHours.Where(r => r.HourStart >= from && r.HourStart <= latest).ToListAsync(ct))
            .GroupBy(r => r.HourStart).Where(g => g.All(r => r.Score == null)).ToList();
        if (hours.Count == 0) return;
        var stored = await LoadRowsAsync(db, from.AddHours(-47).AddDays(-LanHealthReportBuilder.BaselineDays), latest.AddHours(1), ct);
        foreach (var hour in hours)
        {
            ct.ThrowIfCancellationRequested();
            var rows = hour.ToList();
            SetLinkScores(rows, ScoreStoredHour(DateTime.SpecifyKind(hour.Key, DateTimeKind.Utc), rows, stored, topology).Report);
        }
        await db.SaveChangesAsync(ct);
    }

    private static void SetLinkScores(IEnumerable<LanHealthLinkHour> rows, LanHealthReport report)
    {
        var scores = report.Links.GroupBy(l => l.Link.Id).ToDictionary(g => g.Key, g => g.First().Score);
        foreach (var r in rows)
            r.Score = scores.TryGetValue(r.LinkId, out var s) ? Math.Round(s, 1) : null;
    }

    /// <summary>
    /// A stored hour's trailing 48-hour report and its own impairment, from the stored rows: the window ending with the
    /// hour and its 14-day baseline before it, as the live report reads them.
    /// </summary>
    internal static (LanHealthReport Report, double Impairment, string? Worst) ScoreStoredHour(DateTime hour,
        IReadOnlyList<LanHealthLinkHour> hourRows, IReadOnlyDictionary<string, List<LanHealthLinkHour>> stored, Topology topology)
    {
        var from = hour.AddHours(-47);
        var to = hour.AddHours(1);
        Dictionary<string, List<LanHealthLinkHour>> Slice(DateTime a, DateTime b) => stored
            .Select(kv => (kv.Key, Rows: kv.Value.Where(r => r.HourStart >= a && r.HourStart < b).OrderBy(r => r.HourStart).ToList()))
            .Where(x => x.Rows.Count > 0).ToDictionary(x => x.Key, x => x.Rows);
        var report = LanHealthReportBuilder.Build(topology.Links, Slice(from, to), Slice(from.AddDays(-LanHealthReportBuilder.BaselineDays), from),
            topology.Exclusions, topology.ScoreFabricOnly, null, FindingText.Utc, from, to);
        var (impairment, worst) = LanHealthReportBuilder.HourImpairment(hourRows, topology.Links, topology.Exclusions, topology.ScoreFabricOnly, report.Findings, to);
        return (report, impairment, worst);
    }

    /// <summary>
    /// A recomputed access port hour keeps the name, client MAC, and client count its row was stored with: the
    /// topology now names today's occupant, and restamping old hours with it would hand the previous client's speeds
    /// to the new one, or misjudge a later hour's client change.
    /// </summary>
    internal static void KeepStoredIdentity(IEnumerable<LanHealthLinkHour> rows, IEnumerable<LanHealthLinkHour> stored)
    {
        var byLink = stored.GroupBy(r => r.LinkId).ToDictionary(g => g.Key, g => g.First());
        foreach (var r in rows.Where(r => r.Kind == (int)LinkKind.Access))
            if (byLink.TryGetValue(r.LinkId, out var s))
            {
                r.Name = s.Name;
                r.ClientMac = s.ClientMac;
                r.ClientsBehind = s.ClientsBehind;
            }
    }

    private async Task PruneAsync(CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow - Retention;
        await using var db = await _db(ct);
        await db.LanHealthLinkHours.Where(r => r.HourStart < cutoff).ExecuteDeleteAsync(ct);
        await db.LanHealthSiteHours.Where(r => r.HourStart < cutoff).ExecuteDeleteAsync(ct);
    }

    private static async Task<Dictionary<string, List<LanHealthLinkHour>>> LoadRowsAsync(NetworkOptimizerDbContext db, DateTime from, DateTime to, CancellationToken ct) =>
        (await db.LanHealthLinkHours.AsNoTracking().Where(r => r.HourStart >= from && r.HourStart < to).ToListAsync(ct))
            .Select(r => { r.HourStart = DateTime.SpecifyKind(r.HourStart, DateTimeKind.Utc); return r; })
            .GroupBy(r => r.LinkId).ToDictionary(g => g.Key, g => g.OrderBy(r => r.HourStart).ToList());

    // ---------- Report ----------

    /// <summary>
    /// The report over the last <paramref name="hours"/>, with the current hour computed live (cached
    /// a minute across viewers). Findings render times on the viewer's clock; <paramref name="labelZone"/> adds the
    /// zone to each, for alert text, which has no viewer.
    /// </summary>
    private string? _reportsTestStamp;

    /// <summary>The newest speed test results' stamp, so a reload can tell a test landed or changed.</summary>
    private async Task<string?> SpeedTestStampAsync(CancellationToken ct)
    {
        try
        {
            await using var db = await _db(ct);
            return await LanHealthSpeedTests.StampAsync(db, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "LAN Health: speed test stamp lookup failed for {Site}", _slug);
            return _reportsTestStamp;
        }
    }

    public async Task<LanHealthReport> GetReportAsync(int hours, TimeZoneInfo zone, DisplayFormat format, CancellationToken ct, bool labelZone = false,
        DateTime? end = null)
    {
        var window = new LanHealthWindow(hours, end);
        // A past window leaves out everything read as it is now (optics, radio rate, settings, test suggestions):
        // today's faults would show as that week's.
        var past = window.IsPast;
        var key = $"{hours}|{end?.Ticks}|{zone.Id}|{format}|{labelZone}";
        // A Change Control change, or a port speed, negotiation or link change made in the console, since
        // the topology was read drops both caches, so the next reload shows it instead of after the 2-minute cache.
        var changed = await ConfigChangedSinceTopologyAsync(ct) || await PortsChangedSinceTopologyAsync(ct);
        // A speed test that landed or changed since drops the report too, so it shows on its links on the next reload.
        var testStamp = await SpeedTestStampAsync(ct);
        if (changed || testStamp != _reportsTestStamp)
        {
            lock (_reports) _reports.Clear();
            _reportsTestStamp = testStamp;
        }
        lock (_reports)
            if (_reports.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.At < LiveCache) return cached.Report;

        var topology = await GetTopologyAsync(ct, force: changed);
        var now = DateTime.UtcNow;
        var from = window.StartAt(now);
        var to = window.EndAt(now);
        if (topology == null) return new LanHealthReport { From = from, To = to };

        await using var db = await _db(ct);
        var rows = await LoadRowsAsync(db, from, to, ct);
        // The last closed hour is computed live too until the tick stores it, up to RunEvery + Settle after it ends.
        var previous = FloorHour(now).AddHours(-1);
        var previousStored = await db.LanHealthSiteHours.AsNoTracking().AnyAsync(h => h.HourStart == previous && h.Version == Version, ct);
        // A window that ended an hour ago still needs the last closed hour until the tick stores it.
        var unstored = LiveHoursFor(now, previousStored);
        var live = unstored.Any(h => h < to) ? (await LiveHoursAsync(topology, unstored, ct)).Where(r => r.HourStart < to).ToList() : [];
        foreach (var r in live)
        {
            if (!rows.TryGetValue(r.LinkId, out var list)) rows[r.LinkId] = list = [];
            if (!list.Any(x => x.HourStart == r.HourStart)) list.Add(r);
        }
        var baseline = await LoadRowsAsync(db, from.AddDays(-LanHealthReportBuilder.BaselineDays), from, ct);
        var text = Text(zone, format, hours, labelZone) with { ClientName = mac => topology.ClientNames.GetValueOrDefault(LanLinkBuilder.Mac(mac)) };
        var tests = await SpeedTestsAsync(db, ct);
        var attributed = LanHealthSpeedTests.Attribute(tests, topology.Links, from, to);
        // WAN tests go through the same error check, then come out of the list the norms, scoring, and Speed Tests card read.
        foreach (var (linkId, wan) in LanHealthSpeedTests.Attribute(_wanTests, topology.Links, from, to))
            if (attributed.TryGetValue(linkId, out var list)) list.AddRange(wan); else attributed[linkId] = wan;
        await MarkErrorsDuringTestsAsync(attributed, rows, topology, ct);
        var wanAttributed = LanHealthSpeedTests.SplitWan(attributed);
        var forwarding = LanHealthSpeedTests.GatewayForwarding(tests, from, to);
        var radioRate = past ? null : await RadioRateAsync(topology, ct);
        var informFailures = rows.Values.SelectMany(r => r).Where(r => r.InformFailures > 0)
            .GroupBy(r => (Mac: topology.Links.FirstOrDefault(l => l.Id == r.LinkId)?.Downstream.DeviceMac ?? "", r.HourStart))
            .Where(g => g.Key.Mac.Length > 0).Select(g => (g.Key.Mac, g.Key.HourStart, g.Sum(r => r.InformFailures))).ToList();
        var stpBaseline = baseline.Values.SelectMany(r => r).Where(r => r.StpChanges != null)
            .GroupBy(r => topology.Links.FirstOrDefault(l => l.Id == r.LinkId)?.Upstream.DeviceMac ?? "")
            .ToDictionary(g => g.Key, g => g.Sum(r => r.StpChanges ?? 0) / Math.Max(1, LanHealthReportBuilder.BaselineDays * 24));
        var report = LanHealthReportBuilder.Build(topology.Links, rows, baseline, topology.Exclusions, topology.ScoreFabricOnly,
            (links, evidence) => SiteEvidenceFor(topology, links, evidence, text, hours, forwarding, informFailures, stpBaseline, past ? null : MacMoves.Since(from), past), text, from, to, attributed,
            // Optics reads the modules now: the live report only, since a stored past hour has no reading of its own.
            past ? null : await SfpAsync(topology, ct), past ? null : await SpeedHistoryAsync(db, topology, ct), past ? null : await SfpEndsAsync(db, topology, ct),
            await LinkChangesAsync(db, topology, from, to, ct), radioRate, wanAttributed, await LinkRepairsAsync(db, from, to, ct), past);
        if (!past)
        {
            report.RadioFindings.AddRange(UnlinkedRadioFindings(radioRate, topology, text, now));
            AddTestSuggestions(report, topology, tests);
            var untestedInWindow = report.Links.Where(l => l.SpeedTests.Count == 0).Select(l => l.Link.Id).ToHashSet();
            var newest = LanHealthSpeedTests.NewestSince(tests, topology.Links, untestedInWindow, now - LanHealthSpeedTests.TestedWithin);
            foreach (var l in report.Links) l.NewestEarlierTest = newest.GetValueOrDefault(l.Link.Id);
            await SuggestLinkTestsAsync(report, topology, db, ct);
        }
        try
        {
            var since = (past ? to : DateTime.UtcNow) - LanHealthReportBuilder.UpgradeSuspectWindow - TimeSpan.FromDays(2);
            var steps = await db.FirmwareRolloutSteps.AsNoTracking().Where(s => s.BackAt != null && s.BackAt >= since).ToListAsync(ct);
            if (steps.Count > 0)
                foreach (var l in report.Links) l.UpgradeSuspect = LanHealthReportBuilder.UpgradeSuspectFor(l, steps);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "LAN Health: rollout steps unavailable for {Site}", _slug);
        }
        foreach (var note in past ? [] : LanHealthPortInsights.Notes(report.Links, PortAnomalies, topology.Devices))
        {
            report.Links.First(l => l.Link.Id == note.LinkId).Findings.Add(note);
            report.Findings.Add(note);
        }
        foreach (var l in report.Links)
            l.ProbeTargetId = topology.TargetDevices.FirstOrDefault(kv => topology.EnabledTargets.Contains(kv.Key)
                && string.Equals(kv.Value, l.Link.Downstream.DeviceMac, StringComparison.OrdinalIgnoreCase)).Key;
        var history = await db.LanHealthSiteHours.AsNoTracking().Where(h => h.HourStart >= from && h.HourStart < to && h.Score != null)
            .OrderBy(h => h.HourStart).Select(h => new { h.HourStart, h.Score }).ToListAsync(ct);
        report.History.AddRange(history.Select(h => (DateTime.SpecifyKind(h.HourStart, DateTimeKind.Utc), h.Score!.Value)));
        if (!past && report.Score is double s) report.History.Add((FloorHour(now), s));
        report.CutoverAt = await db.LanHealthSiteHours.AsNoTracking().OrderBy(h => h.HourStart).Select(h => (DateTime?)h.HourStart).FirstOrDefaultAsync(ct);
        report.NotScored.AddRange(NotScored(topology));
        report.Ready = history.Count > 0 || live.Count > 0;
        if (topology.Links.Count > 0)
            lock (_reports)
            {
                // Each step of the window is its own key, so expired ones go as new ones land.
                foreach (var old in _reports.Where(r => DateTime.UtcNow - r.Value.At >= LiveCache).Select(r => r.Key).ToList()) _reports.Remove(old);
                _reports[key] = (DateTime.UtcNow, report);
            }
        return report;
    }

    /// <summary>Each link's Change Control changes in [from, to), for the live report; empty when they cannot be read.</summary>
    private async Task<Dictionary<string, List<LinkChange>>> LinkChangesAsync(NetworkOptimizerDbContext db, Topology topology,
        DateTime from, DateTime to, CancellationToken ct)
    {
        try
        {
            var changes = await db.ConfigChanges.AsNoTracking().Where(c => c.OccurredAt >= from && c.OccurredAt < to).ToListAsync(ct);
            if (changes.Count == 0) return [];
            var ids = changes.Select(c => c.Id).ToList();
            var objects = await db.ConfigChangeObjects.AsNoTracking().Where(o => ids.Contains(o.ChangeId)).ToListAsync(ct);
            var macById = topology.Devices.Where(d => !string.IsNullOrEmpty(d.Id)).GroupBy(d => d.Id)
                .ToDictionary(g => g.Key, g => LanLinkBuilder.Mac(g.First().Mac));
            return topology.Links.GroupBy(l => l.Id).ToDictionary(g => g.Key, g => LinkChanges(g.First(), changes, objects, macById));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "LAN Health: config changes unavailable for {Site}", _slug);
            return [];
        }
    }

    /// <summary>
    /// Each link's repairs in [from, to), for the live report: its Link Errors and Link Flapping alerts resolved one at a
    /// time (the Resolve marks them <see cref="RepairedByKey"/>). Empty when the alerts cannot be read.
    /// </summary>
    private async Task<Dictionary<string, List<LinkRepair>>> LinkRepairsAsync(NetworkOptimizerDbContext db, DateTime from, DateTime to, CancellationToken ct)
    {
        try
        {
            string[] types = [LanHealthAlertEvaluator.Flapping, LanHealthAlertEvaluator.Errors];
            var alerts = await db.AlertHistory.AsNoTracking()
                .Where(a => types.Contains(a.EventType) && a.ResolvedAt >= from && a.ResolvedAt < to && a.ContextJson != null && a.ContextJson.Contains(RepairedByKey))
                .ToListAsync(ct);
            var repairs = LinkRepairs(alerts);
            var marked = await db.SystemSettings.AsNoTracking().Where(s => s.Key.StartsWith(RepairKeyPrefix)).ToListAsync(ct);
            foreach (var row in marked)
            {
                var link = row.Key[RepairKeyPrefix.Length..];
                var list = repairs.TryGetValue(link, out var l) ? l : repairs[link] = [];
                list.AddRange(ReadRepairMarks(row.Value).Where(m => m.At >= from && m.At < to).Select(m => new LinkRepair(m.At, m.By, null)));
                list.Sort((a, b) => a.At.CompareTo(b.At));
            }
            return repairs;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "LAN Health: repairs unavailable for {Site}", _slug);
            return [];
        }
    }

    /// <summary>
    /// Whether a fabric probe to a device of this role is link evidence. Never a switch's or gateway's: they answer ICMP
    /// from a busy control plane and show loss the link never had. Access Points, bridges, and modems answer it reliably.
    /// </summary>
    internal static bool ProbeCounts(DeviceType role) => role is not (DeviceType.Switch or DeviceType.Gateway or DeviceType.Unknown);

    /// <summary>The settings key, plus the link id, holding repairs marked with Mark Repaired on a finding.</summary>
    public const string RepairKeyPrefix = "lanhealth.repair:";

    /// <summary>A repair marked with Mark Repaired: when (UTC) and by whom.</summary>
    public sealed record RepairMark(DateTime At, string By);

    /// <summary>The stored marks for one link; an unreadable value reads as none.</summary>
    public static List<RepairMark> ReadRepairMarks(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return (System.Text.Json.JsonSerializer.Deserialize<List<RepairMark>>(json) ?? [])
                .Select(m => m with { At = DateTime.SpecifyKind(m.At, DateTimeKind.Utc) }).ToList();
        }
        catch (System.Text.Json.JsonException) { return []; }
    }

    /// <summary>The context key a single Resolve of a link alert writes, naming who marked the repair.</summary>
    public const string RepairedByKey = "repaired_by";

    /// <summary>Repairs by link id, oldest first, from resolved alerts that carry <see cref="RepairedByKey"/>.</summary>
    internal static Dictionary<string, List<LinkRepair>> LinkRepairs(IEnumerable<NetworkOptimizer.Alerts.Models.AlertHistoryEntry> alerts) =>
        alerts.Where(a => a.ResolvedAt != null)
            .Select(a => (Link: OpenAlertSeed.Context(a, "link_id"), By: OpenAlertSeed.Context(a, RepairedByKey), a))
            .Where(x => x.Link != null && x.By != null)
            .GroupBy(x => x.Link!)
            .ToDictionary(g => g.Key, g => g.OrderBy(x => x.a.ResolvedAt)
                .Select(x => new LinkRepair(DateTime.SpecifyKind(x.a.ResolvedAt!.Value, DateTimeKind.Utc), x.By!, x.a.EventType)).ToList());

    /// <summary>
    /// The changes that touch a link, oldest first: a device change with a field on either end's port, or a change to
    /// the port profile on its upstream port. A device change elsewhere on the same switch is not this link's.
    /// </summary>
    internal static List<LinkChange> LinkChanges(LinkRecord link, IReadOnlyList<ConfigChange> changes,
        IReadOnlyList<ConfigChangeObject> objects, IReadOnlyDictionary<string, string> macById)
    {
        bool OnPort(ConfigChangeObject o, string mac, int? port) => port is int p
            && macById.TryGetValue(o.ObjectId, out var m) && string.Equals(m, mac, StringComparison.OrdinalIgnoreCase)
            && o.FieldsJson.Contains($"port_overrides[port_idx={p}]", StringComparison.Ordinal);
        var touching = objects.Where(o => o.Collection == "device"
                ? OnPort(o, link.Upstream.DeviceMac, link.Upstream.PortIdx) || OnPort(o, link.Downstream.DeviceMac, link.Downstream.PortIdx)
                : o.Collection == "portconf" && !string.IsNullOrEmpty(link.UpstreamPort.PortProfileId) && o.ObjectId == link.UpstreamPort.PortProfileId)
            .Select(o => o.ChangeId).ToHashSet();
        return changes.Where(c => touching.Contains(c.Id)).OrderBy(c => c.OccurredAt)
            .Select(c => new LinkChange(DateTime.SpecifyKind(c.OccurredAt, DateTimeKind.Utc), ChangeDetail.Format(c.ActorName, c.Summary))).ToList();
    }

    /// <summary>When each wired link's speed setting changed since <paramref name="since"/>, from Change Control's records.</summary>
    private async Task<Dictionary<string, List<DateTime>>> SpeedSettingChangesAsync(NetworkOptimizerDbContext db, Topology topology,
        DateTime since, CancellationToken ct)
    {
        try
        {
            var rows = await (from o in db.ConfigChangeObjects.AsNoTracking()
                              join c in db.ConfigChanges.AsNoTracking() on o.ChangeId equals c.Id
                              where c.OccurredAt >= since && (o.Collection == "device" || o.Collection == "portconf")
                                  && (o.FieldsJson.Contains("speed") || o.FieldsJson.Contains("autoneg") || o.FieldsJson.Contains("portconf_id"))
                              select new { Object = o, c.OccurredAt }).ToListAsync(ct);
            if (rows.Count == 0) return [];
            var objects = rows.Select(r => r.Object).ToList();
            var at = rows.GroupBy(r => r.Object.ChangeId).ToDictionary(g => g.Key, g => DateTime.SpecifyKind(g.First().OccurredAt, DateTimeKind.Utc));
            var macById = topology.Devices.Where(d => !string.IsNullOrEmpty(d.Id)).GroupBy(d => d.Id)
                .ToDictionary(g => g.Key, g => LanLinkBuilder.Mac(g.First().Mac));
            return topology.Links.Where(l => l.Kind == LinkKind.FabricWired).GroupBy(l => l.Id)
                .ToDictionary(g => g.Key, g => SpeedSettingChanges(g.First(), at, objects, macById));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Without the records the history counts every drop, as it did before they were read.
            _logger.LogDebug(ex, "LAN Health: speed setting changes unavailable for {Site}", _slug);
            return [];
        }
    }

    /// <summary>
    /// When a link's speed setting changed: speed, autonegotiation, or profile on either port, or speed or
    /// autonegotiation in either port's profile. A row that does not parse is skipped.
    /// </summary>
    internal static List<DateTime> SpeedSettingChanges(LinkRecord link, IReadOnlyDictionary<int, DateTime> changeAt,
        IReadOnlyList<ConfigChangeObject> objects, IReadOnlyDictionary<string, string> macById)
    {
        var ends = new[] { (link.Upstream.DeviceMac, link.Upstream.PortIdx), (link.Downstream.DeviceMac, link.Downstream.PortIdx) }
            .Where(e => e.PortIdx != null).ToList();
        var profiles = new[] { link.UpstreamPort.PortProfileId, link.DownstreamPort?.PortProfileId }.Where(p => !string.IsNullOrEmpty(p)).ToHashSet();
        var result = new List<DateTime>();
        foreach (var o in objects)
        {
            if (!changeAt.TryGetValue(o.ChangeId, out var when)) continue;
            HashSet<string> paths;
            if (o.Collection == "portconf" && profiles.Contains(o.ObjectId)) paths = ["speed", "autoneg"];
            else if (o.Collection == "device" && macById.TryGetValue(o.ObjectId, out var mac)
                && ends.FirstOrDefault(e => string.Equals(e.DeviceMac, mac, StringComparison.OrdinalIgnoreCase)) is { PortIdx: int p })
                paths = [$"port_overrides[port_idx={p}].speed", $"port_overrides[port_idx={p}].autoneg", $"port_overrides[port_idx={p}].portconf_id"];
            else continue;
            List<NetworkOptimizer.Web.Services.ChangeControl.StoredField>? fields;
            try { fields = System.Text.Json.JsonSerializer.Deserialize<List<NetworkOptimizer.Web.Services.ChangeControl.StoredField>>(o.FieldsJson); }
            catch (System.Text.Json.JsonException) { continue; }
            if (fields?.Any(f => paths.Contains(f.Path)) == true) result.Add(when);
        }
        result.Sort();
        return result;
    }
    /// <summary>The hours a report computes live: the current one, and the last closed one until the tick stores it.</summary>
    internal static List<DateTime> LiveHoursFor(DateTime now, bool previousStored) =>
        previousStored ? [FloorHour(now)] : [FloorHour(now).AddHours(-1), FloorHour(now)];

    private static readonly TimeSpan RadioRateCacheFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RadioRateQueryTimeout = TimeSpan.FromSeconds(15);
    /// <summary>How long a failed or timed-out read waits before the next try; the last good results serve meanwhile.</summary>
    private static readonly TimeSpan RadioRateRetryAfter = TimeSpan.FromMinutes(2);
    private sealed record RadioRateCache(DateTime NextAt, List<RadioRateFinding>? Findings);
    private volatile RadioRateCache? _radioRate;

    /// <summary>
    /// The site's radio rate results with client evidence: the rate-at-signal rollup, each mesh link's hourly mean
    /// uplink rates, and firmware from the reboot records, refreshed every 10 minutes (the rollup moves hourly).
    /// Null when the client history cannot be read, which leaves the mesh links judging their backhaul alone.
    /// </summary>
    private async Task<List<RadioRateFinding>?> RadioRateAsync(Topology topology, CancellationToken ct)
    {
        if (_radioRate is { } c && DateTime.UtcNow < c.NextAt) return c.Findings;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(RadioRateQueryTimeout);
            var now = DateTime.UtcNow;
            var from = now - RadioRateDetector.Lookback;
            var influx = _influx();
            var clients = (await influx.QueryWifiClientPhyHoursAsync(from, now, timeout.Token))
                .Select(h => new RadioClientHour(h.Hour, h.ApMac, NetworkOptimizer.WiFi.Helpers.SignalClassification.ParseBand(h.Band), h.ClientMac,
                    h.WidthMhz, h.Channel, h.Buckets.ToDictionary(b => b.Key, b => (b.Value.MedianKbps, b.Value.Samples))))
                .ToList();

            var mesh = topology.Links.Where(l => l.IsMesh).ToList();
            var meshRates = await influx.QueryMeshUplinkRateHoursAsync(
                mesh.Select(l => LanLinkBuilder.Mac(l.Downstream.DeviceMac)).Distinct().ToList(), from, now, timeout.Token);
            var uplink = mesh.SelectMany(l => LanHealthDetectors.BackhaulRateHours(l, meshRates)).ToList();

            var aps = clients.Select(h => LanLinkBuilder.Mac(h.ApMac)).Concat(uplink.Select(u => u.ApMac)).ToHashSet();
            var since = from - RadioRateDetector.FirmwareWindow;
            var boots = await influx.QueryDeviceRebootsInRangeAsync(since - DeviceFirmwareHistory.PreviousLookback, now, timeout.Token);
            var firmware = DeviceFirmwareHistory.Changes(since, now, aps, boots)
                .Select(f => new RadioFirmwareChange(f.Mac, f.At, f.Previous, f.Current)).ToList();

            var findings = RadioRateDetector.Detect(clients, uplink, firmware, now);
            _radioRate = new RadioRateCache(DateTime.UtcNow + RadioRateCacheFor, findings);
            return findings;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "LAN Health: radio rate history unavailable for {Site}; mesh links judge their backhaul alone", _slug);
            var last = _radioRate?.Findings;
            _radioRate = new RadioRateCache(DateTime.UtcNow + RadioRateRetryAfter, last);
            return last;
        }
    }

    /// <summary>AP Rate Drop on APs with no mesh link (wired APs), titled by the AP: Wi-Fi Optimizer lists them.</summary>
    internal static List<LinkFinding> UnlinkedRadioFindings(IReadOnlyList<RadioRateFinding>? results, Topology topology, FindingText text, DateTime now)
    {
        if (results == null) return [];
        var meshChildren = topology.Links.Where(l => l.IsMesh).Select(l => LanLinkBuilder.Mac(l.Downstream.DeviceMac)).ToHashSet();
        var names = topology.Devices.Where(d => !string.IsNullOrEmpty(d.Mac)).GroupBy(d => LanLinkBuilder.Mac(d.Mac))
            .ToDictionary(g => g.Key, g => g.First().Name);
        return results.Where(r => !meshChildren.Contains(r.ApMac)).Select(r => new LinkFinding
        {
            Detector = Detectors.MeshUplink,
            Severity = r.ClearedAt == null ? FindingSeverity.Warning : FindingSeverity.Info,
            Class = RadioRateText.ApClass,
            Title = $"{RadioRateText.ApClass}: {(names.GetValueOrDefault(r.ApMac) is { Length: > 0 } n ? n : r.ApMac)}",
            Body = RadioRateText.Body(r, text, now),
            Onset = r.Start,
            ClearedAt = r.ClearedAt,
            Radio = (r.ApMac, r.Band),
        }).ToList();
    }

    private (DateTime At, Dictionary<string, NetworkOptimizer.Diagnostics.Models.WanLinkSpeedHistory> ByLink)? _speedHistory;

    /// <summary>Each wired fabric link's 30-day speed history from its stored hours, refreshed hourly.</summary>
    private async Task<Dictionary<string, NetworkOptimizer.Diagnostics.Models.WanLinkSpeedHistory>> SpeedHistoryAsync(
        NetworkOptimizerDbContext db, Topology topology, CancellationToken ct)
    {
        if (_speedHistory is { } c && DateTime.UtcNow - c.At < TimeSpan.FromHours(1)) return c.ByLink;
        var since = DateTime.UtcNow - LanHealthReportBuilder.SpeedHistoryLookback;
        var rows = await db.LanHealthLinkHours.AsNoTracking()
            .Where(r => r.HourStart >= since && r.Kind == (int)LinkKind.FabricWired && r.SpeedMinMbps > 0)
            .Select(r => new { r.LinkId, r.HourStart, r.SpeedMinMbps }).ToListAsync(ct);
        var byLink = LanHealthReportBuilder.SpeedHistories(topology.Links,
            rows.Select(r => (r.LinkId, DateTime.SpecifyKind(r.HourStart, DateTimeKind.Utc), r.SpeedMinMbps!.Value)),
            await SpeedSettingChangesAsync(db, topology, since, ct));
        _speedHistory = (DateTime.UtcNow, byLink);
        return byLink;
    }

    private (DateTime At, IReadOnlyDictionary<(string DeviceMac, string Port), double> Best)? _sfpBest;

    /// <summary>Each link's SFP reading now, with the module's best this week (that half refreshed hourly).</summary>
    private async Task<Dictionary<string, LanHealthReportBuilder.SfpReading>> SfpAsync(Topology topology, CancellationToken ct)
    {
        if (_sfpBest is not { } cached || DateTime.UtcNow - cached.At > TimeSpan.FromHours(1))
        {
            try { _sfpBest = (DateTime.UtcNow, await _influx().QuerySfpRxBestAsync(DateTime.UtcNow.AddDays(-7), ct)); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "LAN Health: SFP history unavailable for {Site}", _slug);
                _sfpBest ??= (DateTime.UtcNow, new Dictionary<(string, string), double>());
            }
        }
        return LanHealthReportBuilder.SfpReadings(topology.Links, topology.Devices, _sfpBest!.Value.Best);
    }

    /// <summary>The module at each link end now, with which ones are marked Monitored on SFP Stats.</summary>
    private static async Task<Dictionary<string, (SfpEnd Up, SfpEnd Down)>> SfpEndsAsync(NetworkOptimizerDbContext db, Topology topology, CancellationToken ct)
    {
        var monitored = (await db.MonitoredSfps.AsNoTracking().Where(s => s.IsMonitoredOnt).Select(s => new { s.DeviceMac, s.PortName }).ToListAsync(ct))
            .Select(s => LanHealthReportBuilder.SfpModuleKey(s.DeviceMac, s.PortName)).ToHashSet();
        return LanHealthReportBuilder.SfpEnds(topology.Links, topology.Devices, monitored);
    }

    /// <summary>Rows for hours not yet stored, each computed live and cached for LiveCache.</summary>
    private async Task<List<LanHealthLinkHour>> LiveHoursAsync(Topology topology, IReadOnlyList<DateTime> hours, CancellationToken ct)
    {
        var all = new List<LanHealthLinkHour>();
        lock (_liveHours)
            foreach (var stale in _liveHours.Keys.Where(k => !hours.Contains(k)).ToList()) _liveHours.Remove(stale);
        foreach (var hour in hours)
        {
            (DateTime At, List<LanHealthLinkHour> Rows) cached;
            bool hit;
            lock (_liveHours) hit = _liveHours.TryGetValue(hour, out cached);
            if (hit && DateTime.UtcNow - cached.At < LiveCache) { all.AddRange(cached.Rows); continue; }
            try
            {
                var rows = await RollupHourAsync(hour, topology, ct);
                lock (_liveHours) _liveHours[hour] = (DateTime.UtcNow, rows);
                all.AddRange(rows);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "LAN Health: live hour failed for {Site}", _slug);
                if (hit) all.AddRange(cached.Rows);
            }
        }
        return all;
    }

    private List<LanHealthSpeedTests.Test>? _tests;
    private DateTime _testsAt = DateTime.MinValue;
    private string? _testsStamp;

    /// <summary>
    /// LAN speed tests over 90 days (the norms need history), cached a quarter hour unless a result has landed or
    /// changed, so a test just run shows on its links at once.
    /// </summary>
    private async Task<List<LanHealthSpeedTests.Test>> SpeedTestsAsync(NetworkOptimizerDbContext db, CancellationToken ct)
    {
        var stamp = await LanHealthSpeedTests.StampAsync(db, ct);
        if (_tests != null && DateTime.UtcNow - _testsAt < RunEvery && stamp == _testsStamp) return _tests;
        var since = DateTime.UtcNow.AddDays(-90);
        var lan = LanHealthSpeedTests.LanDirections;
        // Without the raw iperf3 JSON: nothing here reads it, and it is most of each row.
        var rows = await NetworkOptimizer.Storage.Helpers.Iperf3ResultQueries.WithoutRawJson(db.Iperf3Results.AsNoTracking()
                .Where(r => r.Success && r.TestTime >= since && r.PathAnalysisJson != null && lan.Contains(r.Direction))
                .OrderByDescending(r => r.TestTime).Take(5000), db)
            .ToListAsync(ct);
        _tests = LanHealthSpeedTests.FromResults(rows);
        // WAN tests only mark incidents in the report window, which can reach back as far as the stored hours.
        var wanSince = DateTime.UtcNow - Retention;
        var wanRows = await NetworkOptimizer.Storage.Helpers.Iperf3ResultQueries.WithoutRawJson(db.Iperf3Results.AsNoTracking()
                .Where(r => r.Success && r.TestTime >= wanSince && r.PathAnalysisJson != null && !lan.Contains(r.Direction))
                .OrderByDescending(r => r.TestTime).Take(2000), db)
            .ToListAsync(ct);
        _wanTests = LanHealthSpeedTests.FromWanResults(wanRows);
        // The server the LAN Speed Test runs from: its address on the newest test it ran to a device.
        _serverIp = rows.FirstOrDefault(r => r.Direction == SpeedTestDirection.ServerToDevice && !string.IsNullOrEmpty(r.LocalIp))?.LocalIp ?? _serverIp;
        _testsAt = DateTime.UtcNow;
        _testsStamp = stamp;
        return _tests;
    }

    private string? _serverIp;
    private List<LanHealthSpeedTests.Test> _wanTests = [];

    /// <summary>For each link no test crossed in the window, the test that would (the link page's Speed Tests card).</summary>
    private async Task SuggestLinkTestsAsync(LanHealthReport report, Topology t, NetworkOptimizerDbContext db, CancellationToken ct)
    {
        var untested = report.Links.Where(l => l.SpeedTests.Count == 0).ToList();
        if (untested.Count == 0) return;
        List<(string Ip, string Name)> saved = [];
        try
        {
            saved = (await db.DeviceSshConfigurations.AsNoTracking().Where(d => d.Enabled).Select(d => new { d.Host, d.Name }).ToListAsync(ct))
                .Select(d => (d.Host, d.Name)).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "LAN Health: saved devices unavailable for {Site}", _slug);
        }
        var devices = t.Devices.Where(d => !string.IsNullOrEmpty(d.Mac))
            .Select(d => new LanHealthSpeedTests.DeviceCandidate(LanLinkBuilder.Mac(d.Mac), d.Ip, d.Name ?? d.Mac, d.DeviceType != DeviceType.Gateway && d.CanRunIperf3))
            .ToList();
        var clients = t.Clients.Where(c => !string.IsNullOrEmpty(c.Mac))
            .Select(c => new LanHealthSpeedTests.ClientCandidate(c.Mac, c.Ip, c.IsWired ? c.SwMac : c.ApMac)).ToList();
        foreach (var l in untested)
            l.TestSuggestion = LanHealthSpeedTests.SuggestTest(l.Link, t.Links, devices, saved, clients, _serverIp);
    }

    /// <summary>Untested-link and cross-VLAN suggestions: findings at 0 pts that never run a test.</summary>
    private static void AddTestSuggestions(LanHealthReport report, Topology t, IReadOnlyList<LanHealthSpeedTests.Test> tests)
    {
        var models = t.Devices.Where(d => !string.IsNullOrEmpty(d.Mac)).GroupBy(d => LanLinkBuilder.Mac(d.Mac)).ToDictionary(g => g.Key, g => g.First());
        foreach (var f in LanHealthSpeedTests.Suggestions(tests, t.Links, DateTime.UtcNow, mac => models.TryGetValue(mac, out var d) && d.CanRunIperf3))
        {
            var owner = report.Links.FirstOrDefault(l => l.Link.Id == f.LinkId);
            owner?.Findings.Add(f);
            report.Findings.Add(f);
        }
        var serverNetwork = t.Networks.FirstOrDefault(n => n.Purpose == "corporate" && n.Vlan is null or 1)?.Name;
        var wired = t.Links.Where(l => l.Kind == LinkKind.Access && l.ClientMac != null)
            .Select(l => (Mac: l.ClientMac!, Name: l.Downstream.DeviceName,
                Network: t.Clients.FirstOrDefault(c => LanLinkBuilder.Mac(c.Mac) == l.ClientMac)?.Network, l.SpeedMbps, SwitchMac: (string?)l.Upstream.DeviceMac))
            .ToList();
        if (LanHealthSpeedTests.CrossVlanCandidate(tests, t.Links, wired, serverNetwork, DateTime.UtcNow) is { } cross)
            report.Findings.Add(cross);
    }

    private static SiteEvidence SiteEvidenceFor(Topology t, IReadOnlyList<LinkHealth> links, IReadOnlyDictionary<string, LinkEvidence> evidence,
        FindingText text, int hours, (int Tests, double RatioToNorm)? forwarding,
        IReadOnlyList<(string Mac, DateTime Hour, int Count)> informFailures, IReadOnlyDictionary<string, double> stpBaseline,
        IReadOnlyList<(string Mac, string Name, int Moves, IReadOnlyList<string> Ports)>? macMoves = null, bool past = false) => new()
        {
            Past = past,
            MacMoves = macMoves ?? [],
            GatewayForwarding = forwarding,
            InformFailureHours = informFailures,
            DeviceHealth = t.Devices.Where(d => !string.IsNullOrEmpty(d.Mac)).GroupBy(d => LanLinkBuilder.Mac(d.Mac))
            .ToDictionary(g => g.Key, g => (Percent(g.First().SystemStats?.Cpu), Percent(g.First().SystemStats?.Mem), g.First().GeneralTemperature)),
            Devices = t.Devices,
            Networks = t.Networks,
            PortProfiles = t.PortProfiles,
            Settings = t.Settings,
            Clients = t.Clients,
            Links = links,
            Evidence = evidence,
            StpChanges = links.Where(l => l.Link.IsFabric).GroupBy(l => l.Link.Upstream.DeviceMac)
            .ToDictionary(g => g.Key, g =>
            {
                var window = g.Sum(l => evidence.TryGetValue(l.Link.Id, out var e) ? e.Upstream.StpChanges ?? 0 : 0);
                return (window, stpBaseline.GetValueOrDefault(g.Key));
            }),
            DuplicateIps = t.Clients.Where(c => !string.IsNullOrEmpty(c.Ip)).GroupBy(c => c.Ip)
            .Where(g => g.Select(c => c.Mac.ToLowerInvariant()).Distinct().Count() > 1)
            .Select(g => (g.Key, (IReadOnlyList<string>)g.Select(c => c.Mac.ToLowerInvariant()).Distinct().ToList())).ToList(),
            Text = text,
            WindowHours = hours,
        };

    private static IEnumerable<string> NotScored(Topology t)
    {
        var classes = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var d in t.Devices)
            foreach (var p in d.PortTable ?? [])
                if (NetworkOptimizer.UniFi.LanHealthPorts.IsWanPort(p, d.DeviceType == DeviceType.Gateway)) classes.Add("WAN ports");
        classes.Add("bridges");
        classes.Add("VPN tunnels");
        classes.Add("VLAN sub-interfaces");
        classes.Add("Wi-Fi radios");
        return classes;
    }

    private static double? Percent(string? s) =>
        double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>How findings write times: the viewer's clock on the page; labeled with the zone for alert text.</summary>
    internal static FindingText Text(TimeZoneInfo zone, DisplayFormat format, int hours, bool labelZone) =>
        new(t => labelZone ? TimeFormatHelper.FormatLabeledDateTime(t, zone, format) : TimeFormatHelper.FormatLocalDateTime(t, zone, format),
            RangeLabel(hours));

    internal static string RangeLabel(int hours) => hours <= 48 || (hours < 96 && hours % 24 != 0) ? $"{hours}h" : $"{Math.Round(hours / 24.0)}d";

    /// <summary>Drops cached reports and re-reads the topology, after an exclusion changes.</summary>
    public async Task InvalidateAsync(CancellationToken ct)
    {
        lock (_reports) _reports.Clear();
        await GetTopologyAsync(ct, force: true);
    }

    // ---------- Link page ----------

    /// <summary>One link's page: its evaluation and the incidents behind it.</summary>
    public async Task<LinkHealth?> GetLinkAsync(string linkId, int hours, TimeZoneInfo zone, DisplayFormat format, CancellationToken ct)
    {
        var report = await GetReportAsync(hours, zone, format, ct);
        return report.Links.FirstOrDefault(l => l.Link.Id == linkId);
    }

    /// <summary>The link each port is on, by device MAC and port index; empty until the topology is known.</summary>
    public async Task<Dictionary<string, string>> GetPortLinksAsync(CancellationToken ct) =>
        await GetTopologyAsync(ct) is { } topology ? LanHealthReportBuilder.PortLinks(topology.Links) : [];

    /// <summary>The ids of the site's mesh links; empty until the topology is known.</summary>
    public async Task<HashSet<string>> GetMeshLinkIdsAsync(CancellationToken ct) =>
        await GetTopologyAsync(ct) is { } topology ? topology.Links.Where(l => l.IsMesh).Select(l => l.Id).ToHashSet() : [];

    private static readonly TimeSpan MeshBackhaulTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MeshBackhaulKeep = TimeSpan.FromMinutes(10);
    private readonly SemaphoreSlim _meshBackhaulGate = new(1, 1);

    /// <summary>One read of a mesh link's history: From and To on the grid of Every, so a live range keeps its key for a whole step.</summary>
    private readonly record struct MeshKey(string LinkId, DateTime From, DateTime To, TimeSpan Every);
    private readonly Dictionary<MeshKey, (DateTime NextAt, IReadOnlyList<MeshBackhaulLine> Lines)> _meshBackhaul = [];

    /// <summary>
    /// A mesh link's link speed and signal over the last hours, for its charts. Cached across viewers for a minute, or
    /// ten on the long ranges, whose points move slowly and read far more samples. A failed read serves the last result.
    /// </summary>
    public async Task<IReadOnlyList<MeshBackhaulLine>> GetMeshBackhaulAsync(string linkId, int hours, CancellationToken ct, DateTime? end = null)
    {
        if ((await GetTopologyAsync(ct))?.Links.FirstOrDefault(l => l.Id == linkId) is not { IsMesh: true } link) return [];
        var to = end ?? DateTime.UtcNow;
        return await ReadMeshAsync(link, to.AddHours(-hours), to, MeshBackhaulSeries.Window(hours), ct);
    }

    /// <summary>A device's mesh links over [from, to), its uplink first, each averaged to suit the window's length.</summary>
    public async Task<IReadOnlyList<DeviceMeshHistory>> GetDeviceMeshAsync(string mac, DateTime from, DateTime to, CancellationToken ct)
    {
        if (to <= from || await GetTopologyAsync(ct) is not { } topology) return [];
        var device = NetworkOptimizer.Core.Helpers.MacAddressUtilities.Normalize(mac);
        bool Is(string end) => NetworkOptimizer.Core.Helpers.MacAddressUtilities.Normalize(end) == device;
        var every = MeshBackhaulSeries.Window(to - from);
        var result = new List<DeviceMeshHistory>();
        // In turn on purpose: the gate below lets one read run at a time, so a parent of several APs never sends them all at once.
        foreach (var link in topology.Links.Where(l => l.IsMesh && (Is(l.Downstream.DeviceMac) || Is(l.Upstream.DeviceMac)))
                     .OrderByDescending(l => Is(l.Downstream.DeviceMac)).ThenBy(l => l.Downstream.DeviceName, StringComparer.OrdinalIgnoreCase))
            result.Add(new DeviceMeshHistory(link, Is(link.Downstream.DeviceMac), await ReadMeshAsync(link, from, to, every, ct)));
        return result;
    }

    private async Task<IReadOnlyList<MeshBackhaulLine>> ReadMeshAsync(LinkRecord link, DateTime start, DateTime end, TimeSpan every, CancellationToken ct)
    {
        // One read at a time on purpose: viewers of the same link then share it instead of each querying InfluxDB.
        await _meshBackhaulGate.WaitAsync(ct);
        try
        {
            var now = DateTime.UtcNow;
            // On the window grid InfluxDB uses, so the first point is a whole window.
            DateTime OnGrid(DateTime at) => new(at.Ticks - at.Ticks % every.Ticks, DateTimeKind.Utc);
            var from = OnGrid(start);
            var key = new MeshKey(link.Id, from, OnGrid(end), every);
            if (_meshBackhaul.TryGetValue(key, out var cached) && now < cached.NextAt) return cached.Lines;
            foreach (var old in _meshBackhaul.Where(c => now - c.Value.NextAt > MeshBackhaulKeep).Select(c => c.Key).ToList()) _meshBackhaul.Remove(old);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(MeshBackhaulTimeout);
                var windows = await _influx().QueryMeshUplinkWindowsAsync(link.Downstream.DeviceMac, from, end, every, timeout.Token);
                var lines = MeshBackhaulSeries.Build(link, windows, from, end, every);
                _meshBackhaul[key] = (now + (end - start <= TimeSpan.FromHours(48) ? LiveCache : TimeSpan.FromMinutes(10)), lines);
                return lines;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "LAN Health: mesh backhaul history unavailable for {Site}", _slug);
                // The same range as it read up to an hour ago: a live range has a new key every step.
                var last = cached.Lines ?? _meshBackhaul.Where(c => c.Key.LinkId == key.LinkId && c.Key.Every == every
                        && c.Key.To - c.Key.From == key.To - key.From && (key.To - c.Key.To).Duration() <= TimeSpan.FromHours(1))
                    .OrderByDescending(c => c.Key.To).Select(c => c.Value.Lines).FirstOrDefault() ?? [];
                _meshBackhaul[key] = (now + RadioRateRetryAfter, last);
                return last;
            }
        }
        finally { _meshBackhaulGate.Release(); }
    }

    /// <summary>The first hour LAN Health rolled up (the Site Health cutover), once known; read without waiting.</summary>
    public DateTime? CutoverAt { get; private set; }

    /// <summary>The stored site hours in [from, to): each hour's own impairment and worst link, for Site Health.</summary>
    /// <summary>Each stored hour's LAN impairment, its worst link's name, and that link's id (from the same hour's link rows).</summary>
    public async Task<IReadOnlyDictionary<DateTime, (double Impairment, string? Worst, string? WorstLinkId)>> GetSiteHoursAsync(DateTime from, DateTime to, CancellationToken ct)
    {
        await using var db = await _db(ct);
        var hours = await db.LanHealthSiteHours.AsNoTracking()
            .Where(h => h.HourStart >= from && h.HourStart < to && h.HourImpairment != null)
            .Select(h => new { h.HourStart, h.HourImpairment, h.Worst }).ToListAsync(ct);
        var names = hours.Where(h => h.Worst != null).Select(h => h.Worst!).Distinct().ToList();
        var ids = names.Count == 0 ? [] : await db.LanHealthLinkHours.AsNoTracking()
            .Where(r => r.HourStart >= from && r.HourStart < to && r.Name != null && names.Contains(r.Name))
            .Select(r => new { r.HourStart, r.Name, r.LinkId }).ToListAsync(ct);
        var idOf = ids.GroupBy(r => (r.HourStart, r.Name)).ToDictionary(g => g.Key, g => g.First().LinkId);
        var result = hours.ToDictionary(h => DateTime.SpecifyKind(h.HourStart, DateTimeKind.Utc),
            h => (h.HourImpairment!.Value, h.Worst, h.Worst != null ? idOf.GetValueOrDefault((h.HourStart, (string?)h.Worst)) : null));

        // Hours not stored yet (the one in progress, and the last closed one until the tick stores it) are
        // computed live, as the LAN Health page shows them: Site Health's provisional hour would otherwise
        // read no LAN impairment at all.
        var now = DateTime.UtcNow;
        var live = LiveHoursFor(now, result.ContainsKey(FloorHour(now).AddHours(-1))).Where(h => h >= from && h < to && !result.ContainsKey(h)).ToList();
        if (live.Count > 0 && await GetTopologyAsync(ct) is { Links.Count: > 0 } topology)
        {
            try
            {
                var report = await GetReportAsync(48, TimeZoneInfo.Utc, DisplayFormat.Fallback, ct);
                var rows = await LiveHoursAsync(topology, live, ct);
                foreach (var h in live)
                {
                    var (impairment, worst) = LanHealthReportBuilder.HourImpairment(rows.Where(r => r.HourStart == h).ToList(), topology.Links,
                        topology.Exclusions, topology.ScoreFabricOnly, report.Findings, h.AddHours(1));
                    result[h] = (Math.Round(impairment, 4), worst, worst == null ? null : topology.Links.FirstOrDefault(l => l.Name == worst)?.Id);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "LAN Health: live hours for Site Health failed for {Site}", _slug);
            }
        }
        return result;
    }

    /// <summary>A link's stored hourly scores in [from, to), oldest first: empty for hours stored before links kept one.</summary>
    public async Task<List<(DateTime Hour, double Score)>> GetLinkScoreHoursAsync(string linkId, DateTime from, DateTime to, CancellationToken ct)
    {
        await using var db = await _db(ct);
        return (await db.LanHealthLinkHours.AsNoTracking()
                .Where(r => r.LinkId == linkId && r.HourStart >= from && r.HourStart < to && r.Score != null)
                .OrderBy(r => r.HourStart)
                .Select(r => new { r.HourStart, r.Score }).ToListAsync(ct))
            .Select(r => (DateTime.SpecifyKind(r.HourStart, DateTimeKind.Utc), r.Score!.Value)).ToList();
    }

    /// <summary>When each stored LAN Health hour in [from, to) was last computed, so Site Health can redo hours scored before it.</summary>
    public async Task<IReadOnlyDictionary<DateTime, DateTime>> GetSiteHourTimesAsync(DateTime from, DateTime to, CancellationToken ct)
    {
        await using var db = await _db(ct);
        return (await db.LanHealthSiteHours.AsNoTracking()
                .Where(h => h.HourStart >= from && h.HourStart < to && h.HourImpairment != null)
                .Select(h => new { h.HourStart, h.ComputedAt }).ToListAsync(ct))
            .ToDictionary(h => DateTime.SpecifyKind(h.HourStart, DateTimeKind.Utc), h => DateTime.SpecifyKind(h.ComputedAt, DateTimeKind.Utc));
    }

    /// <summary>
    /// Fabric links that are unhealthy now and out of character: well below the score the same link
    /// had over the same 48 hours a week ago. A link that always looks like this never holds a rollout.
    /// </summary>
    public async Task<List<LinkHealth>> GetOutOfCharacterFabricLinksAsync(CancellationToken ct)
    {
        var topology = await GetTopologyAsync(ct);
        if (topology == null) return [];
        var now = await GetReportAsync(48, TimeZoneInfo.Utc, DisplayFormat.Fallback, ct);
        await using var db = await _db(ct);
        var end = FloorHour(DateTime.UtcNow).AddDays(-7);
        var rows = await LoadRowsAsync(db, end.AddHours(-48), end, ct);
        var before = LanHealthReportBuilder.Build(topology.Links, rows, new Dictionary<string, List<LanHealthLinkHour>>(),
            topology.Exclusions, topology.ScoreFabricOnly, null, FindingText.Utc, end.AddHours(-48), end);
        return now.Links.Where(l => l.Link.IsFabric && l.Score < 70
                && (before.Links.FirstOrDefault(b => b.Link.Id == l.Link.Id)?.Score ?? 100) - l.Score >= 20)
            .ToList();
    }

    /// <summary>How many speed tests one report times against their link's raw error counters; the rest keep the hour's Error burst.</summary>
    internal const int ErrorTimingMaxTests = 50;

    /// <summary>
    /// Sets <see cref="LinkSpeedTest.ErrorsDuring"/> on each test whose link had an unexplained Error burst in an hour the
    /// test touches, from the raw receive error counters over the test's own span. The burst spans its whole hour, so
    /// without this one error anywhere in the hour would mark every test in it.
    /// </summary>
    private async Task MarkErrorsDuringTestsAsync(Dictionary<string, List<LinkSpeedTest>> attributed,
        IReadOnlyDictionary<string, List<LanHealthLinkHour>> rows, Topology topology, CancellationToken ct)
    {
        var checks = 0;
        var influx = _influx();
        foreach (var (linkId, tests) in attributed)
        {
            var errorHours = rows.GetValueOrDefault(linkId)?.Where(r => r.ErrorBursts > 0)
                .Select(r => DateTime.SpecifyKind(r.HourStart, DateTimeKind.Utc)).ToHashSet() ?? [];
            if (errorHours.Count == 0) continue;
            var link = topology.Links.FirstOrDefault(l => l.Id == linkId);
            if (link == null) continue;
            // The ends ReceiveErrorsRose reads: the downstream end only on a wired fabric link.
            var macs = new[] { link.Upstream, link.Kind == LinkKind.FabricWired ? link.Downstream : null }
                .Where(e => e is { IsUniFi: true, DeviceMac.Length: > 0 }).Select(e => e!.DeviceMac).Distinct().ToList();
            for (var k = 0; k < tests.Count; k++)
            {
                var (start, end) = tests[k].Span;
                if (!errorHours.Contains(FloorHour(start)) && !errorHours.Contains(FloorHour(end))) continue;
                // Past the cap a LAN test keeps the hour's Error burst, as before this check; a WAN test, only context, does not.
                if (++checks > ErrorTimingMaxTests) { tests[k] = tests[k] with { ErrorsDuring = !tests[k].IsWan }; continue; }
                try
                {
                    var ports = new List<MonitoringInfluxClient.PortFieldStats>();
                    foreach (var mac in macs)
                    {
                        var raw = await influx.QueryLanPortRawAsync(mac, start, end, LanHealthEvidenceBuilder.ReceiveErrorFields, ct);
                        ports.AddRange(raw.GroupBy(r => (r.IfName, r.PortId, r.Field)).Select(g => new MonitoringInfluxClient.PortFieldStats(start, mac, g.Key.IfName, g.Key.PortId,
                            g.Key.Field, g.First().Value, g.Last().Value, g.Min(r => r.Value), g.Max(r => r.Value), null)));
                    }
                    tests[k] = tests[k] with { ErrorsDuring = LanHealthEvidenceBuilder.ReceiveErrorsRose(link, ports, topology.NameMap) };
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "LAN Health: error counters for a speed test on {Link} failed", linkId);
                    tests[k] = tests[k] with { ErrorsDuring = !tests[k].IsWan };
                }
            }
        }
    }

    internal static DateTime FloorHour(DateTime t) => new(t.Year, t.Month, t.Day, t.Hour, 0, 0, DateTimeKind.Utc);
}

/// <summary>Site Health's read of LAN Health's hours.</summary>
public static class LanHealthSiteHours
{
    public static Task<IReadOnlyDictionary<DateTime, (double Impairment, string? Worst, string? WorstLinkId)>> ReadAsync(LanHealthEngine engine, DateTime from, DateTime to, CancellationToken ct) =>
        engine.GetSiteHoursAsync(from, to, ct);

    public static Task<IReadOnlyDictionary<DateTime, DateTime>> ReadTimesAsync(LanHealthEngine engine, DateTime from, DateTime to, CancellationToken ct) =>
        engine.GetSiteHourTimesAsync(from, to, ct);
}
