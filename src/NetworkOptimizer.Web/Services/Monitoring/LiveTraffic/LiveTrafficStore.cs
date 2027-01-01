using System.Collections.Concurrent;
using System.Net;
using NetworkOptimizer.AgentProtocol;
using NetworkOptimizer.Audit.Dns;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.Tailscale;

namespace NetworkOptimizer.Web.Services.Monitoring.LiveTraffic;

/// <summary>A site client as Live Traffic names it.</summary>
/// <param name="IsDevice">A UniFi device (an AP, a switch), not a client: it links to Device Stats, not Client Performance.</param>
public sealed record LiveClientInfo(string Mac, string Name, string Ip, string? Via, string? Network,
    string? SwitchMac = null, int? SwitchPort = null, string? Vendor = null, bool IsDevice = false);

/// <summary>A route a flow can leave by, with the console's expected speeds when it is a WAN.</summary>
/// <param name="TraceFrom">The Network Tools vantage key that probes this WAN (<see cref="ProbeVantages.KeyFor"/>), or null.</param>
public sealed record LiveRouteInfo(string Name, LiveRouteKind Kind, double? CapacityDownBps, double? CapacityUpBps,
    string? TraceFrom = null);

/// <summary>
/// One site's Live Traffic state, in memory only: the agent's latest flows with two minutes of
/// rate history each, recently ended flows, ten minutes of DNS lookups, the names DNS answers gave
/// remote addresses, and the console data that labels it all. Nothing here is persisted: once the
/// last viewer leaves, the lease runs out, the agent stops sending, and this ages out.
/// </summary>
public sealed class LiveTrafficStore
{
    public static readonly TimeSpan LeaseLength = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan LeaseRenewEvery = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ViewerTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan IdleFlowKept = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan EndedKept = TimeSpan.FromMinutes(10);
    /// <summary>
    /// A flow that moved at least <see cref="HeavyFlowBytes"/> (a download, a speed test, a backup) stays in Ended
    /// this long, in its own cap, so the many small flows that end every minute cannot push it out.
    /// </summary>
    internal static readonly TimeSpan HeavyEndedKept = TimeSpan.FromMinutes(60);
    internal const long HeavyFlowBytes = 10L * 1024 * 1024;
    internal const int MaxHeavyEnded = 200;
    private static readonly TimeSpan DnsKept = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan EnrichEvery = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan UniFiMatchKept = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan UniFiBackfill = TimeSpan.FromMinutes(30);
    private const int HistoryPoints = 60;
    internal const int MaxEnded = 300;
    private const int MaxDns = 2000;
    private const int MaxNames = 20000;
    private const int MaxUniFiFlows = 20000;

    private sealed class FlowState
    {
        public required LiveFlow Last;
        public DateTime LastSeen;
        public double DownBps, UpBps;
        public readonly Queue<(double Down, double Up)> History = new();
        public readonly RecentBytes Recent = new();
        /// <summary>The name this flow goes by, kept for its life: a later lookup of the address is another connection's.</summary>
        public DnsLookup? Dns;
        /// <summary><see cref="Dns"/> is the client's own lookup, not the only name others gave the address.</summary>
        public bool DnsOwn;
    }

    private sealed record EndedFlow(DateTime EndedAt, LiveFlow Flow, long RecentDown, long RecentUp, DnsLookup? Dns, bool DnsOwn)
    {
        public bool Heavy => IsHeavy(Flow.TotalDownBytes + Flow.TotalUpBytes);
    }

    internal static bool IsHeavy(long bytes) => bytes >= HeavyFlowBytes;

    private sealed record DnsEntry(DateTime At, LiveDnsEvent Event);

    /// <summary>The response time in ms: microseconds when the agent sends them, else its whole milliseconds.</summary>
    private static double LatencyOf(LiveDnsEvent e) => e.LatencyUs > 0 ? e.LatencyUs / 1000.0 : e.LatencyMs;

    private sealed record UniFiMatch(
        string? App, string? Category, string? PolicyName, string? PolicyId, string? PolicyType,
        string? OutNetwork, DateTime? Started, string? Domain, string? Service, string? InNetwork, DateTime Seen);

    private readonly object _gate = new();
    private readonly Dictionary<string, FlowState> _flows = new();
    private readonly LinkedList<EndedFlow> _ended = new();
    private readonly LinkedList<DnsEntry> _dns = new();
    /// <summary>Site addresses other clients send DNS to, by when that was last seen.</summary>
    private readonly Dictionary<string, DateTime> _siteResolvers = new();
    private static readonly TimeSpan SiteResolverKept = TimeSpan.FromMinutes(30);
    /// <summary>The organization that owns each public remote address (GeoLite2 ASN); null when unknown.</summary>
    private readonly Dictionary<string, string?> _orgs = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>PTR name per public remote address with no DNS name; null when it has none.</summary>
    private readonly Dictionary<string, string?> _ptr = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// The policy our own evaluation names for a live flow UniFi Network has not reported, by 5-tuple; a null
    /// name marks one that could not be decided, so it is not tried again every refresh.
    /// </summary>
    private readonly Dictionary<(string, int, string, int, string), (string? Name, DateTime At)> _evaluated = new();
    private static readonly TimeSpan EvaluatedKept = TimeSpan.FromMinutes(2);
    /// <summary>The site each known site public address belongs to (Trusted Sources' address books).</summary>
    private Dictionary<string, string> _siteByAddress = new(StringComparer.OrdinalIgnoreCase);
    private List<(string Prefix, string Site)> _siteByPrefix = new();
    private List<string> _siteSubnets = new();
    private readonly ConcurrentDictionary<string, DateTime> _localNames = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan LocalNameKept = TimeSpan.FromHours(1);
    private DateTime _siteAddressesAt = DateTime.MinValue;
    private static readonly TimeSpan SiteAddressesEvery = TimeSpan.FromMinutes(5);
    private readonly FlowDnsNames _names = new(MaxNames);
    /// <summary>Console records by 5-tuple: the client port tells two connections to one server apart.</summary>
    private readonly Dictionary<(string Client, int ClientPort, string Remote, int Port, string Proto), UniFiMatch> _uniFiFlows = new();
    private readonly Dictionary<string, string> _learnedRoutes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _viewers = new();

    private Dictionary<string, LiveClientInfo> _clientsByMac = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _macByIp = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyCollection<LiveClientInfo> _onlineClients = Array.Empty<LiveClientInfo>();
    private IReadOnlyCollection<LiveClientInfo> _recentClients = Array.Empty<LiveClientInfo>();
    private DateTime _lastRecentClientsAt = DateTime.MinValue;
    private static readonly TimeSpan RecentClientsEvery = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long an offline client's last address still names it. Past that the lease may have moved to
    /// another device; LAN Flow Map and the Client Performance picker make the same bet.
    /// </summary>
    internal static readonly TimeSpan RecentClientIpMaxAge = TimeSpan.FromHours(48);
    private Dictionary<string, LiveRouteInfo> _routesByIfname = new(StringComparer.OrdinalIgnoreCase);
    private LiveRouteInfo? _defaultRoute;
    private HashSet<string> _gatewayIps = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>This install's own host names and address: a flow to one is Network Optimizer's own traffic.</summary>
    private IReadOnlySet<string> _serverHosts = new HashSet<string>();
    private string _gatewayName = "Gateway";
    private string? _gatewayMac;
    private IReadOnlyList<CustomAppRule> _customApps = Array.Empty<CustomAppRule>();

    private DateTime _lastBatchAt = DateTime.MinValue;
    /// <summary>Batches received back to back; a gap of several windows starts it again.</summary>
    private int _streak;
    private int _windowSeconds = 2;
    private int _totalFlows;
    private bool _dnsActive;
    private bool _flowLatencyActive;
    private bool _flowLatencyCapable;
    private DateTime _lastPushAt = DateTime.MinValue;
    private DateTime _lastEnrichAt = DateTime.MinValue;
    private DateTime _lastClientsAt = DateTime.MinValue;
    private DateTime? _uniFiNewest;
    private bool _turnedOff;

    /// <summary>Live Traffic is turned off for the site: no lease is granted and no batch is kept.</summary>
    public bool TurnedOff
    {
        get { lock (_gate) return _turnedOff; }
    }

    /// <summary>Turns capture off or back on. Off forgets every viewer, flow, and DNS lookup held.</summary>
    public void SetTurnedOff(bool off)
    {
        lock (_gate)
        {
            _turnedOff = off;
            if (!off) return;
            _viewers.Clear();
            _lastPushAt = DateTime.MinValue;
            _streak = 0;
            _flows.Clear();
            _ended.Clear();
            _dns.Clear();
            _names.Clear();
            _roundTrips.Clear();
        }
    }

    // ---------------------------------------------------------------- agent side

    /// <summary>Takes one batch from the gateway agent.</summary>
    public void Ingest(LiveTrafficBatch batch) => Ingest(batch, DateTime.UtcNow);

    internal void Ingest(LiveTrafficBatch batch, DateTime now)
    {
        var window = Math.Max(1, batch.WindowSeconds);
        lock (_gate)
        {
            // A batch already in flight when capture was turned off.
            if (_turnedOff) return;
            _streak = now - _lastBatchAt <= TimeSpan.FromSeconds(Math.Max(10, window * 4)) ? _streak + 1 : 1;
            // A new stream: rows from the last one carry rates from before the gap.
            if (_streak == 1) _flows.Clear();
            _lastBatchAt = now;
            _windowSeconds = window;
            _totalFlows = batch.TotalFlows;
            _dnsActive = batch.DnsActive;
            _flowLatencyActive = batch.FlowLatencyActive;

            // Before the flows: a flow takes its name from the lookup that came with it.
            foreach (var e in batch.Dns)
            {
                var at = DateTimeOffset.FromUnixTimeMilliseconds(e.AtUnixMs).UtcDateTime;
                _dns.AddFirst(new DnsEntry(at, e));
                while (_dns.Count > MaxDns) _dns.RemoveLast();
                if (!_gatewayIps.Contains(e.ServerIp) && IsSiteAddress(e.ServerIp))
                    _siteResolvers[e.ServerIp] = now;
                if (!e.Answered) continue;
                foreach (var a in e.Answers)
                {
                    if (a.Type is not ("A" or "AAAA")) continue;
                    var ttl = TimeSpan.FromSeconds(Math.Clamp(a.Ttl, 60, 3600));
                    // Seen on the server's clock, as a flow's start is: the agent's may be off by minutes.
                    _names.Note(e.ClientIp, NormalizeMac(e.ClientMac), a.Data, new DnsLookup(e.Name, e.Qtype, e.ServerIp, LatencyOf(e), now, now + ttl));
                    NoteCacheBlock(a.Data, DomainAppCatalog.CacheApp(e.Name, null), now);
                }
            }

            foreach (var flow in batch.Flows)
            {
                if (!_flows.TryGetValue(flow.Key, out var state))
                {
                    _flows[flow.Key] = state = new FlowState { Last = flow };
                    // The agent ends a flow its reads missed twice; one that comes back is not ended, and
                    // keeps the start it had.
                    if (RemoveEnded(flow.Key) is { } ended)
                    {
                        Resume(flow, ended.Flow, ended.EndedAt, now);
                        if (!IsNewConnection(flow, ended.Flow)) (state.Dns, state.DnsOwn) = (ended.Dns, ended.DnsOwn);
                    }
                }
                else if (IsNewConnection(flow, state.Last)) (state.Dns, state.DnsOwn) = (null, false);
                KeepRoundTrip(flow, now);
                state.Last = flow;
                state.LastSeen = now;
                state.DownBps = flow.DownBytes * 8.0 / window;
                state.UpBps = flow.UpBytes * 8.0 / window;
                state.History.Enqueue((state.DownBps, state.UpBps));
                while (state.History.Count > HistoryPoints) state.History.Dequeue();
                state.Recent.Add(now, flow.DownBytes, flow.UpBytes);
            }
            // A flow the batch did not carry moved nothing this window.
            foreach (var state in _flows.Values)
            {
                state.Recent.Prune(now);
                // Every batch until its own lookup is found: the lookup can arrive a batch after the flow.
                if (!state.DnsOwn) (state.Dns, state.DnsOwn) = NameFor(state.Last, state.LastSeen, state.Dns, now);
                if (state.LastSeen == now) continue;
                state.DownBps = state.UpBps = 0;
                state.History.Enqueue((0, 0));
                while (state.History.Count > HistoryPoints) state.History.Dequeue();
            }

            foreach (var flow in batch.Ended)
            {
                _flows.Remove(flow.Key, out var last);
                KeepRoundTrip(flow, now);
                // One row per tuple: the Ended table keys its rows by it.
                RemoveEnded(flow.Key);
                var (name, own) = last is { DnsOwn: true } ? (last.Dns, true) : NameFor(flow, now, last?.Dns, now);
                _ended.AddFirst(new EndedFlow(now, flow, last?.Recent.Down ?? 0, last?.Recent.Up ?? 0, name, own));
            }
            CapEnded();

            Prune(now);
        }
    }

    /// <summary>
    /// The name a flow goes by: its client's own lookup, else, off the LAN, the only name the site has for the address.
    /// Never another client's lookup on the LAN: one opening Network Optimizer renamed every stream to the same reverse
    /// proxy. Callers hold <c>_gate</c>.
    /// </summary>
    private (DnsLookup? Name, bool Own) NameFor(LiveFlow f, DateTime seenAt, DnsLookup? kept, DateTime now)
    {
        DateTime? started = f.AgeIsLowerBound ? null : seenAt - TimeSpan.FromSeconds(Math.Max(0, f.AgeSeconds));
        if (_names.Own(f.ClientIp, NormalizeMac(f.ClientMac), f.RemoteIp, started, now) is { } own) return (own, true);
        return (kept ?? (f.Lan ? null : _names.Only(f.RemoteIp, now)), false);
    }

    /// <summary>Counters that went backward are a new connection on the same tuple.</summary>
    private static bool IsNewConnection(LiveFlow flow, LiveFlow before) =>
        flow.TotalDownBytes < before.TotalDownBytes || flow.TotalUpBytes < before.TotalUpBytes;

    /// <summary>Drops the oldest ended rows past each cap: heavy and light flows count separately. Callers hold <c>_gate</c>.</summary>
    private void CapEnded()
    {
        int light = 0, heavy = 0;
        for (var node = _ended.First; node != null;)
        {
            var next = node.Next;
            var over = node.Value.Heavy ? ++heavy > MaxHeavyEnded : ++light > MaxEnded;
            if (over) _ended.Remove(node);
            node = next;
        }
    }

    /// <summary>Drops the ended row for this tuple, if any, and returns it. Callers hold <c>_gate</c>.</summary>
    private EndedFlow? RemoveEnded(string key)
    {
        for (var node = _ended.First; node != null; node = node.Next)
        {
            if (node.Value.Flow.Key != key) continue;
            _ended.Remove(node);
            return node.Value;
        }
        return null;
    }

    /// <summary>How long after the agent ended a flow its return still counts as the same connection: the
    /// agent keeps a gone flow's counters for 60 s to resume it.</summary>
    internal static readonly TimeSpan ResumeWindow = TimeSpan.FromMinutes(2);

    /// <summary>
    /// A flow the agent ended because two table reads in a row missed it, back with counters that only grew,
    /// is the same connection: it keeps the age it had (the agent dates it from its return, which made an hours-old
    /// connection read "Just now" when the kernel keeps no start time). Counters that went backward are a new
    /// connection on the same tuple, and keep their own age.
    /// </summary>
    internal static void Resume(LiveFlow flow, LiveFlow ended, DateTime endedAt, DateTime now)
    {
        if (now - endedAt > ResumeWindow) return;
        if (IsNewConnection(flow, ended)) return;
        var age = ended.AgeSeconds + (long)(now - endedAt).TotalSeconds;
        if (age <= flow.AgeSeconds) return;
        flow.AgeSeconds = age;
        flow.AgeIsLowerBound = ended.AgeIsLowerBound;
    }

    private void Prune(DateTime now)
    {
        List<string>? idle = null;
        // A heavy flow gone quiet stays listed while its Recent bytes last, so a finished download can still be found.
        foreach (var (key, state) in _flows)
            if (now - state.LastSeen > IdleFlowKept && !IsHeavy(state.Recent.Down + state.Recent.Up))
                (idle ??= new List<string>()).Add(key);
        if (idle != null)
            foreach (var key in idle) _flows.Remove(key);
        for (var node = _ended.Last; node != null;)
        {
            var older = node.Previous;
            if (now - node.Value.EndedAt > (node.Value.Heavy ? HeavyEndedKept : EndedKept)) _ended.Remove(node);
            node = older;
        }
        while (_dns.Last is { } oldestDns && now - oldestDns.Value.At > DnsKept) _dns.RemoveLast();
        foreach (var stale in _siteResolvers.Where(kv => now - kv.Value > SiteResolverKept).Select(kv => kv.Key).ToList())
            _siteResolvers.Remove(stale);
        _names.Prune(now);
    }

    // ---------------------------------------------------------------- viewers and leases

    /// <summary>
    /// Marks a viewer as present. True when the agent's lease is due to be granted or renewed;
    /// the caller sends it and calls <see cref="NoteLeasePushed"/>.
    /// </summary>
    public bool TouchViewer(string viewerId, DateTime now)
    {
        lock (_gate)
        {
            if (_turnedOff) return false;
            // A lease that ran out reset the agent's tracker, so its next batch only seeds. Forget the old
            // stream and its rows, or a return reads them as live and the seed batch blanks them. The
            // estimate counts from the push, so it lapses no later than the agent's own.
            if (now >= _lastPushAt + LeaseLength) ForgetStream();
            var first = !_viewers.Keys.Any(k => now - _viewers[k] <= ViewerTimeout);
            _viewers[viewerId] = now;
            return first || now - _lastPushAt >= LeaseRenewEvery;
        }
    }

    public void NoteLeasePushed(DateTime now)
    {
        lock (_gate) _lastPushAt = now;
    }

    /// <summary>
    /// This install's own host names (and HOST_IP): a flow whose destination's DNS name, or address,
    /// is one of them is named Network Optimizer, such as an On-Site Agent's tunnel or a browser on the app.
    /// </summary>
    public void SetServerHosts(IReadOnlySet<string> hosts)
    {
        lock (_gate) _serverHosts = hosts;
    }

    /// <summary>
    /// Drops a viewer. True when nobody is left. The lease is not ended: it runs out on its own, so a
    /// return within it finds the stream still live (TouchViewer forgets it once it has lapsed).
    /// </summary>
    public bool ReleaseViewer(string viewerId, DateTime now)
    {
        lock (_gate)
        {
            _viewers.Remove(viewerId);
            foreach (var stale in _viewers.Where(kv => now - kv.Value > ViewerTimeout).Select(kv => kv.Key).ToList())
                _viewers.Remove(stale);
            return _viewers.Count == 0;
        }
    }

    /// <summary>The caller ended the agent's lease itself (LeaseSeconds 0): its tracker resets, so the stream goes too.</summary>
    public void EndLease()
    {
        lock (_gate)
        {
            _lastPushAt = DateTime.MinValue;
            ForgetStream();
        }
    }

    /// <summary>Forgets the stream and its rows. Ended flows and DNS are kept. Callers hold <c>_gate</c>.</summary>
    private void ForgetStream()
    {
        _streak = 0;
        _flows.Clear();
    }

    // ---------------------------------------------------------------- enrichment

    public bool EnrichmentDue(DateTime now)
    {
        lock (_gate)
        {
            if (now - _lastEnrichAt < EnrichEvery) return false;
            _lastEnrichAt = now;
            return true;
        }
    }

    public bool ClientsDue(DateTime now)
    {
        lock (_gate)
        {
            if (now - _lastClientsAt < ClientsEvery) return false;
            _lastClientsAt = now;
            return true;
        }
    }

    private static readonly TimeSpan ClientsEvery = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A client refresh that could not run (no console yet, as while a site's agent reconnects after a
    /// restart) is due again in 5 s, not a full interval later: until it runs, names read as addresses.
    /// </summary>
    public void ClientsNotRead(DateTime now)
    {
        lock (_gate) _lastClientsAt = now - ClientsEvery + TimeSpan.FromSeconds(5);
    }

    /// <summary>The console's client list, the gateway's own addresses, name and MAC, and the WAN routes.</summary>
    public void SetSiteData(
        IReadOnlyCollection<LiveClientInfo>? clients,
        IReadOnlyCollection<string>? gatewayIps,
        string? gatewayName,
        IReadOnlyDictionary<string, LiveRouteInfo>? routesByIfname,
        LiveRouteInfo? defaultRoute,
        string? gatewayMac = null)
    {
        lock (_gate)
        {
            if (clients != null)
            {
                _onlineClients = clients;
                RebuildClientMaps();
            }
            if (gatewayIps != null) _gatewayIps = new HashSet<string>(gatewayIps, StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(gatewayName)) _gatewayName = gatewayName!;
            if (!string.IsNullOrEmpty(gatewayMac)) _gatewayMac = NormalizeMac(gatewayMac);
            if (routesByIfname != null)
                _routesByIfname = new Dictionary<string, LiveRouteInfo>(routesByIfname, StringComparer.OrdinalIgnoreCase);
            if (defaultRoute != null) _defaultRoute = defaultRoute;
        }
    }

    /// <summary>Whether the offline clients are due a refresh: they change slowly, and client history is a heavy read.</summary>
    public bool RecentClientsDue(DateTime now)
    {
        lock (_gate)
        {
            if (now - _lastRecentClientsAt < RecentClientsEvery) return false;
            _lastRecentClientsAt = now;
            return true;
        }
    }

    /// <summary>
    /// Clients not connected now, newest sighting first, so a flow to one (a LAN device that dropped
    /// off) still shows its name. They fill in only where no connected client has that MAC or address.
    /// </summary>
    public void SetRecentClients(IReadOnlyCollection<LiveClientInfo> recent)
    {
        lock (_gate)
        {
            _recentClients = recent;
            RebuildClientMaps();
        }
    }

    /// <summary>
    /// Offline clients from the console's client history, newest sighting first: named as the console
    /// names them, with an address only when seen within <see cref="RecentClientIpMaxAge"/>.
    /// </summary>
    [NetworkOptimizer.Core.VendorSpecific("UniFi", "v2 clients/history name, display_name, hostname, oui, last_ip, last_seen")]
    internal static IReadOnlyList<LiveClientInfo> RecentClients(IEnumerable<UniFiClientDetailResponse> history, DateTime now)
    {
        var cutoff = now - RecentClientIpMaxAge;
        return history
            .Where(c => !string.IsNullOrEmpty(c.Mac) && !string.IsNullOrEmpty(c.BestIp)
                && c.LastSeen > 0 && DateTimeOffset.FromUnixTimeSeconds(c.LastSeen).UtcDateTime >= cutoff)
            .OrderByDescending(c => c.LastSeen)
            .Select(c => new LiveClientInfo(NormalizeMac(c.Mac),
                ClientNames.Choose(c.DisplayName, c.Name, null, c.Hostname, c.UnifiDevice) ?? c.BestIp!,
                c.BestIp!, null, null, Vendor: string.IsNullOrWhiteSpace(c.Oui) ? null : c.Oui))
            .ToList();
    }

    // Connected clients first; an offline one only fills a MAC and an address no connected client holds.
    private void RebuildClientMaps()
    {
        var byMac = _onlineClients
            .Where(c => !string.IsNullOrEmpty(c.Mac))
            .GroupBy(c => c.Mac, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var macByIp = _onlineClients
            .Where(c => !string.IsNullOrEmpty(c.Ip) && !string.IsNullOrEmpty(c.Mac))
            .GroupBy(c => c.Ip, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Mac, StringComparer.OrdinalIgnoreCase);
        foreach (var c in _recentClients)
        {
            if (string.IsNullOrEmpty(c.Mac)) continue;
            var added = byMac.TryAdd(c.Mac, c);
            if (string.IsNullOrEmpty(c.Ip)) continue;
            // A connected client that came back with no address still takes its last one from history.
            if (added || string.IsNullOrEmpty(byMac[c.Mac].Ip))
                macByIp.TryAdd(c.Ip, c.Mac);
        }
        _clientsByMac = byMac;
        _macByIp = macByIp;
    }

    /// <summary>A client's or UniFi device's name as Live names it now, by MAC; null when it is not listed.</summary>
    public string? ClientNameFor(string? mac) =>
        !string.IsNullOrEmpty(mac) && _clientsByMac.TryGetValue(mac, out var c) && !string.IsNullOrWhiteSpace(c.Name) ? c.Name : null;

    /// <summary>
    /// Where the next label read starts: just behind the newest record merged, at most two minutes back.
    /// The first read goes back <see cref="UniFiBackfill"/>: a flow already running when the page opens
    /// has its record from when it started, which a two-minute window never reaches.
    /// </summary>
    public DateTime UniFiFetchFrom(DateTime now)
    {
        lock (_gate)
        {
            if (_uniFiNewest == null) return now - UniFiBackfill;
            var floor = now - TimeSpan.FromMinutes(2);
            return _uniFiNewest.Value - TimeSpan.FromSeconds(30) > floor ? _uniFiNewest.Value - TimeSpan.FromSeconds(30) : floor;
        }
    }

    /// <summary>True until the first console records are merged: the read that backfills.</summary>
    public bool UniFiBackfilling
    {
        get { lock (_gate) return _uniFiNewest == null; }
    }

    /// <summary>How far back the console records have been read: the oldest window start so far.</summary>
    private DateTime? _backfilledTo;
    private static readonly TimeSpan BackfillStep = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan BackfillLimit = TimeSpan.FromHours(24);

    /// <summary>The first read is running. It can take a slow console longer than the time to the next refresh.</summary>
    private bool _firstReading;

    /// <summary>Claims the first read, one at a time. No older window is handed out until <see cref="EndFirstRead"/>.</summary>
    public bool BeginFirstRead()
    {
        lock (_gate)
        {
            if (_firstReading || _uniFiNewest != null) return false;
            return _firstReading = true;
        }
    }

    /// <summary>The first read ended, having read back to <paramref name="oldest"/>: older windows go on from there.</summary>
    public void EndFirstRead(DateTime oldest)
    {
        lock (_gate)
        {
            _firstReading = false;
            _backfilledTo = oldest;
        }
    }

    /// <summary>Has the next window end at <paramref name="oldest"/>: a read that stopped at its page limit got no further back.</summary>
    public void ContinueBackfillFrom(DateTime oldest)
    {
        lock (_gate) _backfilledTo = oldest;
    }

    /// <summary>
    /// The next older window of console records to read, or null when every unmatched live flow's start
    /// is covered. A long-running flow (a VPN tunnel, a persistent connection) has its record from when
    /// it started, hours back, so each refresh reads one more step toward the oldest unmatched start,
    /// at most a day back. Claims the window, so a failed read just moves on.
    /// </summary>
    public (DateTime From, DateTime To)? NextBackfillWindow(DateTime now)
    {
        lock (_gate)
        {
            if (_uniFiNewest == null || _firstReading) return null;
            _backfilledTo ??= now - UniFiBackfill;
            var limit = now - BackfillLimit;
            DateTime? target = null;
            foreach (var s in _flows.Values)
            {
                var f = s.Last;
                if (f.Lan || f.Gateway) continue;
                if (_uniFiFlows.ContainsKey((f.ClientIp, f.ClientPort, f.RemoteIp, f.RemotePort, (f.Proto ?? "").ToLowerInvariant()))) continue;
                // A flow older than the agent has no known start. Never walk back for one: chasing it sent
                // every page open a day back, ten minutes per refresh, as load on the console (often the gateway).
                if (f.AgeIsLowerBound) continue;
                var start = now - TimeSpan.FromSeconds(f.AgeSeconds) - TimeSpan.FromMinutes(1);
                if (target == null || start < target) target = start;
            }
            if (target == null || _backfilledTo <= target || _backfilledTo <= limit) return null;
            var to = _backfilledTo.Value;
            var from = new[] { to - BackfillStep, target.Value, limit }.Max();
            _backfilledTo = from;
            return (from, to);
        }
    }

    /// <summary>
    /// What the console's records, any client's, said about each destination (address, port, protocol):
    /// the app UniFi Network's DPI gave it (null once two records disagree) and a domain. A long flow the
    /// DPI never named (UniFi Network names a stream's small side connection, not the stream) takes them:
    /// a CDN address serves one service, and a multi-service front end shows up as a disagreement.
    /// Kept apart from the per-flow records, which go ten minutes after their flow ends: the side
    /// connection that was named is usually long gone while the stream runs.
    /// </summary>
    private sealed record DestinationInfo(string? App, string? Category, bool AppConflict, string? Domain, DateTime Seen);
    private readonly Dictionary<(string Remote, int Port, string Proto), DestinationInfo> _destinations = new();
    private static readonly TimeSpan DestinationKept = TimeSpan.FromHours(1);

    /// <summary>
    /// IPv4 /24s where a cache owner's name pointed (a googlevideo.com answer or record), and the app it
    /// serves. An ISP's cache block serves only that owner on 443, so a node the client resolved out of
    /// view takes the app its neighbors were named with. Read only for an address outside the owner's ASN.
    /// </summary>
    private readonly Dictionary<string, (string App, DateTime Seen)> _cacheBlocks = new();

    private void NoteCacheBlock(string ip, string? app, DateTime now)
    {
        if (app != null && Block24(ip) is { } block) _cacheBlocks[block] = (app, now);
    }

    private static string? Block24(string ip) =>
        IPAddress.TryParse(ip, out var a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? ip[..ip.LastIndexOf('.')]
            : null;

    /// <summary>The app an unnamed 443 flow takes from its /24's cache owner, when its ASN is not the owner's.</summary>
    private string? CacheBlockApp(LiveFlow f, string proto, int? asn, string? org, DateTime now)
    {
        if (f.Lan || f.RemotePort != 443 || proto is not ("tcp" or "udp")) return null;
        if (Block24(f.RemoteIp) is not { } block || !_cacheBlocks.TryGetValue(block, out var hit)) return null;
        if (now - hit.Seen > DestinationKept) return null;
        return DomainAppCatalog.EmbeddedCache(null, asn, org, hit.App) != null ? hit.App : null;
    }

    private void NoteDestination((string Remote, int Port, string Proto) dest, string? app, string? category, string? domain, DateTime now)
    {
        if (app == null && domain == null) return;
        if (dest.Port == 443) NoteCacheBlock(dest.Remote, DomainAppCatalog.CacheApp(domain, app), now);
        if (!_destinations.TryGetValue(dest, out var d)) d = new DestinationInfo(null, null, false, null, now);
        var conflict = d.AppConflict || (app != null && d.App != null && d.App != app);
        _destinations[dest] = new DestinationInfo(conflict ? null : app ?? d.App, conflict ? null : category ?? d.Category, conflict,
            domain ?? d.Domain, now);
    }

    private void PruneDestinations(DateTime now)
    {
        foreach (var stale in _destinations.Where(kv => now - kv.Value.Seen > DestinationKept).Select(kv => kv.Key).ToList())
            _destinations.Remove(stale);
        foreach (var stale in _cacheBlocks.Where(kv => now - kv.Value.Seen > DestinationKept).Select(kv => kv.Key).ToList())
            _cacheBlocks.Remove(stale);
        if (_destinations.Count > MaxUniFiFlows)
            foreach (var key in _destinations.OrderBy(kv => kv.Value.Seen).Take(_destinations.Count - MaxUniFiFlows / 2).Select(kv => kv.Key).ToList())
                _destinations.Remove(key);
    }

    /// <summary>Takes backfilled console records, keeping only those that match a live flow.</summary>
    public void MergeBackfill(IEnumerable<UniFiTrafficFlow> flows)
    {
        HashSet<(string, int, string, int, string)> live;
        lock (_gate)
        {
            live = _flows.Values
                .Select(s => (s.Last.ClientIp, s.Last.ClientPort, s.Last.RemoteIp, s.Last.RemotePort, (s.Last.Proto ?? "").ToLowerInvariant()))
                .ToHashSet();
        }
        MergeUniFiFlows(flows.Where(f => f.Source?.Ip is { } c && f.Destination?.Ip is { } r
            && live.Contains((c, f.Source.Port ?? 0, r, f.Destination.Port ?? 0, (f.Protocol ?? "").ToLowerInvariant()))));
    }

    /// <summary>
    /// The console's blocked records from the reads Live already makes, by record, with when each was
    /// blocked: the Active flows tile counts the last <see cref="BlockedWindow"/>, which conntrack never sees.
    /// </summary>
    private readonly Dictionary<string, DateTime> _blocked = new();

    /// <summary>How far back the blocked count reaches; the tile's link opens History over the same span.</summary>
    public static readonly TimeSpan BlockedWindow = TimeSpan.FromMinutes(10);

    /// <summary>Takes a page of the console's flow history: application, policy, egress, and start time per flow.</summary>
    public void MergeUniFiFlows(IEnumerable<UniFiTrafficFlow> flows)
    {
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            foreach (var f in flows)
            {
                if (f.Time > 0 && DateTimeOffset.FromUnixTimeMilliseconds(f.Time).UtcDateTime is var seen && (_uniFiNewest == null || seen > _uniFiNewest))
                    _uniFiNewest = seen;
                var client = f.Source?.Ip;
                var remote = f.Destination?.Ip;
                if (string.IsNullOrEmpty(client) || string.IsNullOrEmpty(remote)) continue;
                var key = (client!, f.Source?.Port ?? 0, remote!, f.Destination?.Port ?? 0, (f.Protocol ?? "").ToLowerInvariant());
                // Your own Clients' blocked connections only: inbound blocks are the internet's scanners, and
                // thousands of them would bury the number.
                if (string.Equals(f.Action, "blocked", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(f.Direction, "incoming", StringComparison.OrdinalIgnoreCase)
                    && _blocked.Count < MaxUniFiFlows)
                {
                    var blockedMs = f.Time > 0 ? f.Time : f.FlowEndTime > 0 ? f.FlowEndTime : f.FlowStartTime;
                    if (blockedMs > 0)
                        _blocked[f.Id ?? $"{key}|{f.FlowStartTime}"] = DateTimeOffset.FromUnixTimeMilliseconds(blockedMs).UtcDateTime;
                }
                string? app = null, category = null;
                if (f.Application is { App: { } a, Category: { } c })
                {
                    app = DpiCatalog.AppName(c, a);
                    category = DpiCatalog.CategoryName(c);
                }
                var policy = f.Policies?.FirstOrDefault(p => !string.IsNullOrEmpty(p.Name));
                var started = f.FlowStartTime > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(f.FlowStartTime).UtcDateTime : (DateTime?)null;
                if (_uniFiFlows.TryGetValue(key, out var existing) && existing.Started is { } s && started is { } s2 && s < s2)
                    started = s;
                _uniFiFlows[key] = new UniFiMatch(app, category, policy?.Name, policy?.Id, policy?.Type,
                    f.Out?.NetworkName, started, f.Destination?.Domains?.FirstOrDefault(), FlowNaming.ConsoleService(f.Service), f.In?.NetworkName, now);
                NoteDestination((key.Item3, key.Item4, key.Item5), app, category, f.Destination?.Domains?.FirstOrDefault(), now);
            }
            PruneDestinations(now);
            foreach (var old in _blocked.Where(kv => now - kv.Value > BlockedWindow).Select(kv => kv.Key).ToList())
                _blocked.Remove(old);
            // A record whose flow is still live stays however long ago it was read: the console may not
            // write that flow again for as long as it runs.
            var live = _flows.Values
                .Select(s => (s.Last.ClientIp, s.Last.ClientPort, s.Last.RemoteIp, s.Last.RemotePort, (s.Last.Proto ?? "").ToLowerInvariant()))
                .ToHashSet();
            foreach (var stale in _uniFiFlows.Where(kv => now - kv.Value.Seen > UniFiMatchKept && !live.Contains(kv.Key)).Select(kv => kv.Key).ToList())
                _uniFiFlows.Remove(stale);
            if (_uniFiFlows.Count > MaxUniFiFlows)
            {
                foreach (var key in _uniFiFlows.Where(kv => !live.Contains(kv.Key)).OrderBy(kv => kv.Value.Seen)
                    .Take(_uniFiFlows.Count - MaxUniFiFlows / 2).Select(kv => kv.Key).ToList())
                    _uniFiFlows.Remove(key);
            }
        }
    }

    private DateTime _lastSummaryAt = DateTime.MinValue;

    /// <summary>True once a minute: when the match summary is due in the log.</summary>
    public bool MatchSummaryDue(DateTime now)
    {
        lock (_gate)
        {
            if (now - _lastSummaryAt < TimeSpan.FromMinutes(1)) return false;
            _lastSummaryAt = now;
            return true;
        }
    }

    /// <summary>
    /// How the active WAN flows got their App: matched to a console record (the gateway's DPI), by
    /// flow age, or which fallback named them. For the log, to see where the DPI match falls short.
    /// </summary>
    public string MatchSummary()
    {
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            int total = 0, matched = 0, young = 0, youngMatched = 0, old = 0, oldMatched = 0, dpi = 0, dns = 0, owner = 0, bare = 0;
            foreach (var s in _flows.Values)
            {
                var f = s.Last;
                if (f.Lan || f.Gateway) continue;
                total++;
                var proto = (f.Proto ?? "").ToLowerInvariant();
                var hit = _uniFiFlows.TryGetValue((f.ClientIp, f.ClientPort, f.RemoteIp, f.RemotePort, proto), out var m);
                if (hit) matched++;
                if (hit && m!.App != null) dpi++;
                if (f.AgeSeconds < 120) { young++; if (hit) youngMatched++; }
                else { old++; if (hit) oldMatched++; }
                if (s.Dns != null) dns++;
                if (_orgs.TryGetValue(f.RemoteIp, out var o) && o != null) owner++;
                if (!(hit && m!.App != null) && NetworkUtilities.GetPortServiceName(f.RemotePort) == null) bare++;
            }
            return $"{total} WAN flows: {matched} matched a console record ({dpi} with a DPI app); " +
                $"under 2 min {youngMatched}/{young}, older {oldMatched}/{old}; " +
                $"DNS name {dns}, owner {owner}, no DPI app or known port {bare}; " +
                $"{_uniFiFlows.Count} console records held";
        }
    }

    // ---------------------------------------------------------------- reading

    /// <summary>Whether the agent has sent anything recently.</summary>
    /// <summary>
    /// Receiving, and for at least two batches in a row: a lease's first batch has no earlier
    /// snapshot to difference against, so every rate in it reads zero.
    /// </summary>
    public bool HasRates(DateTime now)
    {
        lock (_gate) return _streak >= 2 && now - _lastBatchAt <= TimeSpan.FromSeconds(Math.Max(10, _windowSeconds * 4));
    }

    /// <summary>The active flows as rows, before the site's custom apps rename any. Callers hold <c>_gate</c>.</summary>
    private List<LiveFlowRow> ActiveRows(DateTime now)
    {
        var rows = InheritSiblingApps(_flows.Values.Select(s => ToRow(s.Last, s.Dns, s.DownBps, s.UpBps, s.History.ToList(), false, now)
            with { RecentDownBytes = s.Recent.Down, RecentUpBytes = s.Recent.Up }).ToList());
        return MarkTailnetPaths(NameUniFiWebRtc(rows, rows, IsUniFiHost));
    }

    /// <summary>The active Tailscale flows (a device's endpoints, DERP, STUN), for reading a device's path off the gateway.</summary>
    public IReadOnlyList<LiveFlowRow> TailnetFlows()
    {
        lock (_gate)
            return ActiveRows(DateTime.UtcNow).Where(r => r.TailnetEndpointPeer != null || r.TailnetRole != null).ToList();
    }

    /// <summary>The tailnet device whose WireGuard endpoint the flow goes to, or null.</summary>
    private TailnetPeer? EndpointPeer(LiveFlow f, string proto, bool wireGuard) =>
        proto == "udp" && _tailnet.Peer(f.RemoteIp) == null
            ? _tailnet.PeerAtEndpoint(f.RemoteIp, f.RemotePort, addressAlone: wireGuard) : null;

    /// <summary>
    /// What each tunnel client is moving now, by the address it was asked for: a VPN server's client by its own
    /// flows, a Tailscale device by its flows or by the WireGuard flows that carry them. An address no flow names
    /// is left out: idle, or relayed over DERP, where the Gateway cannot tell whose traffic it is.
    /// </summary>
    public IReadOnlyDictionary<string, TunnelClientRates> TunnelRates(IReadOnlyCollection<string> addresses)
    {
        lock (_gate)
        {
            // A Tailscale device's flows may use any of its addresses; it is asked for by one.
            var askedAs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var asked in addresses)
            {
                askedAs[asked] = asked;
                foreach (var other in _tailnet.Peer(asked)?.Addresses ?? []) askedAs[other] = asked;
            }

            var own = new Dictionary<string, TunnelClientRates>(StringComparer.OrdinalIgnoreCase);
            var carried = new Dictionary<string, TunnelClientRates>(StringComparer.OrdinalIgnoreCase);
            // The router a device's own flows leave by, else the busiest one it holds a WireGuard flow with.
            var routers = new Dictionary<string, (TailnetPeer Router, string Ip, bool Routed, long Bytes)>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in _flows.Values)
            {
                var f = s.Last;
                var proto = (f.Proto ?? "").ToLowerInvariant();
                var routed = f.Gateway ? null : _tailnet.SnatSource(proto, f.ClientIp, f.ClientPort, f.RemoteIp, f.RemotePort);
                if (!f.Gateway && askedAs.TryGetValue(routed ?? f.ClientIp, out var client))
                {
                    Add(own, client, s.DownBps, s.UpBps, wan: !f.Lan);
                    if (routed != null) NoteRouter(client, f, routed: true);
                }
                // At the far end, the flow's client sends what the tunnel client downloads.
                if (askedAs.TryGetValue(f.RemoteIp, out var far))
                    Add(own, far, s.UpBps, s.DownBps, wan: false);
                else if (EndpointPeer(f, proto, DomainAppCatalog.TailscaleApp(proto, f.ClientPort, f.RemotePort) != null) is { } peer
                    && peer.Addresses.FirstOrDefault(askedAs.ContainsKey) is { } address)
                {
                    Add(carried, askedAs[address], s.UpBps, s.DownBps, wan: false);
                    NoteRouter(askedAs[address], f, routed: false);
                }
            }

            // Never the sum: the WireGuard flows carry the device's own flows, so adding them counts it twice.
            foreach (var (client, tunnel) in carried)
                own[client] = own.TryGetValue(client, out var inner)
                    ? inner with { DownBps = Math.Max(inner.DownBps, tunnel.DownBps), UpBps = Math.Max(inner.UpBps, tunnel.UpBps) }
                    : tunnel;
            foreach (var (client, via) in routers)
                own[client] = own[client] with { Via = via.Router.Name, ViaIp = via.Ip };
            return own;

            void NoteRouter(string client, LiveFlow f, bool routed)
            {
                if (_tailnet.RouterAtLanAddress(f.ClientIp) is not { } router) return;
                var bytes = f.TotalDownBytes + f.TotalUpBytes;
                if (!routers.TryGetValue(client, out var held) || (routed, bytes).CompareTo((held.Routed, held.Bytes)) > 0)
                    routers[client] = (router, f.ClientIp, routed, bytes);
            }
        }

        static void Add(Dictionary<string, TunnelClientRates> to, string client, double down, double up, bool wan)
        {
            var r = to.GetValueOrDefault(client) ?? new TunnelClientRates(0, 0, null, null);
            to[client] = new(r.DownBps + down, r.UpBps + up, wan ? (r.WanDownBps ?? 0) + down : r.WanDownBps, wan ? (r.WanUpBps ?? 0) + up : r.WanUpBps);
        }
    }

    /// <summary>A device's endpoint flow carries its traffic only past this many bytes; probes stay far below.</summary>
    internal const long TailnetDirectMinBytes = 64 * 1024;

    /// <summary>
    /// tailscaled probes every endpoint a device has, so one device shows as several flows. The busiest of
    /// them carries its traffic: "Direct". The rest are "Path probe". None is marked when none has carried
    /// real traffic, rather than calling a probe the path.
    /// </summary>
    internal static List<LiveFlowRow> MarkTailnetPaths(List<LiveFlowRow> rows)
    {
        var byPeer = rows.Select((r, i) => (Row: r, Index: i)).Where(x => x.Row.TailnetEndpointPeer != null)
            .GroupBy(x => (x.Row.ClientIp, x.Row.TailnetEndpointPeer));
        foreach (var flows in byPeer)
        {
            var busiest = flows.MaxBy(x => x.Row.TotalDownBytes + x.Row.TotalUpBytes);
            if (busiest.Row.TotalDownBytes + busiest.Row.TotalUpBytes < TailnetDirectMinBytes) continue;
            foreach (var (row, index) in flows)
            {
                var role = index == busiest.Index ? "Direct" : "Path probe";
                rows[index] = row with { TailnetRole = role, DestinationSub = role };
            }
        }
        return rows;
    }

    /// <summary>The OUI vendor the console reports for Ubiquiti hardware; adopted devices carry it too.</summary>
    internal const string UbiquitiVendor = "Ubiquiti Inc";

    /// <summary>The name of a UniFi app's WebRTC session to a UniFi Console (live video and the app's data).</summary>
    internal const string UniFiWebRtcApp = "UniFi WebRTC";

    /// <summary>
    /// Adaptive SQM's TC monitor on the Gateway (TCP, <see cref="TcMonitorClient.DefaultPort"/>), which Network
    /// Optimizer polls for live shaper rates. Only to the Gateway itself: 8088 elsewhere is often a web proxy.
    /// </summary>
    internal static bool AdaptiveSqmMonitor(string proto, int remotePort, bool toGateway) =>
        toGateway && remotePort == TcMonitorClient.DefaultPort && proto.Equals("tcp", StringComparison.OrdinalIgnoreCase);

    /// <summary>A gateway, or a site client or device whose MAC vendor is Ubiquiti. Callers hold <c>_gate</c>.</summary>
    private bool IsUniFiHost(string ip) =>
        _gatewayIps.Contains(ip)
        || (_macByIp.TryGetValue(ip, out var mac) && _clientsByMac.TryGetValue(mac, out var c)
            && c.Vendor?.StartsWith("Ubiquiti", StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>
    /// A UniFi app's WebRTC session: LAN UDP on an ephemeral port between a client and a UniFi host, while
    /// that same client holds HTTPS to that host (the session's signaling). The port alone names nothing:
    /// ICE picks a new one every session. Either end may originate the UDP flow, so both orientations count.
    /// <paramref name="signaling"/> is where the HTTPS sessions are looked up: the active rows, also for ended ones.
    /// </summary>
    internal static List<LiveFlowRow> NameUniFiWebRtc(List<LiveFlowRow> rows, IEnumerable<LiveFlowRow> signaling, Func<string, bool> isUniFiHost)
    {
        var sessions = signaling
            .Where(r => r.RouteKind == LiveRouteKind.Lan && r.RemotePort == 443
                && r.Proto.Equals("TCP", StringComparison.OrdinalIgnoreCase) && isUniFiHost(r.DestinationIp))
            .Select(r => (r.ClientIp, r.DestinationIp))
            .ToHashSet();
        if (sessions.Count == 0) return rows;
        var (iconDomain, iconClass) = DpiCatalog.IconsForName(UniFiWebRtcApp);
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (!r.AppIsFallback || r.RouteKind != LiveRouteKind.Lan || r.RemotePort < FlowNaming.EphemeralFloor
                || !r.Proto.Equals("UDP", StringComparison.OrdinalIgnoreCase)) continue;
            if (!sessions.Contains((r.ClientIp, r.DestinationIp)) && !sessions.Contains((r.DestinationIp, r.ClientIp))) continue;
            rows[i] = r with { App = UniFiWebRtcApp, AppIconDomain = iconDomain, AppIconClass = iconClass, AppIsFallback = false };
        }
        return rows;
    }

    /// <summary>The site's custom app definitions, in list order: they rename matching rows on every view.</summary>
    public void SetCustomApps(IReadOnlyList<CustomAppRule> rules)
    {
        lock (_gate) _customApps = rules;
    }

    /// <summary>
    /// How an unsaved definition would land on the active flows: how many it matches, and the first
    /// saved definition above it that names those flows first. <paramref name="editingId"/> is the
    /// definition being edited (its own place in the list); null for a new one, which goes last.
    /// </summary>
    public CustomAppPreview Preview(CustomAppRule draft, int? editingId)
    {
        lock (_gate)
        {
            var matched = ActiveRows(DateTime.UtcNow).Where(r => CustomAppMatcher.Matches(draft, r)).ToList();
            var above = editingId is { } id ? _customApps.TakeWhile(r => r.Id != id) : _customApps;
            var shadow = matched.Count == 0 ? null
                : above.FirstOrDefault(rule => rule.Id != editingId && matched.Any(m => CustomAppMatcher.Matches(rule, m)));
            return new CustomAppPreview(matched.Count, shadow?.Name);
        }
    }

    /// <summary>Live flows each saved definition names now, by definition id.</summary>
    public IReadOnlyDictionary<int, int> LiveCounts()
    {
        lock (_gate)
        {
            return CustomAppMatcher.Apply(ActiveRows(DateTime.UtcNow), _customApps)
                .Where(r => r.CustomAppId != null)
                .GroupBy(r => r.CustomAppId!.Value)
                .ToDictionary(g => g.Key, g => g.Count());
        }
    }

    public LiveTrafficView BuildView(LiveTrafficQuery query, LiveTrafficState state)
    {
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            var active = CustomAppMatcher.Apply(ActiveRows(now), _customApps);
            var all = active;
            if (query.Ended)
            {
                var ended = InheritSiblingApps(_ended.Select(e => ToRow(e.Flow, e.Dns, 0, 0, Array.Empty<(double, double)>(), true, now, e.EndedAt)
                    with { RecentDownBytes = e.RecentDown, RecentUpBytes = e.RecentUp }).ToList());
                all = CustomAppMatcher.Apply(NameUniFiWebRtc(ended, active.Concat(ended).ToList(), IsUniFiHost), _customApps);
            }
            // Medians over every flow held, before any filter: a hover card says the same thing in every view.
            all = WithRoundTrips(all, query.Ended ? active.Concat(all) : active, LatencyAvailability());
            if (query.WanOnly) all = all.Where(r => r.RouteKind is LiveRouteKind.Wan or LiveRouteKind.Vpn).ToList();
            if (query.Client is { } scope) all = all.Where(r => InScope(r, scope)).ToList();

            var matching = all.Where(r => Matches(r, query)).ToList();
            // Ended flows carry no rate: a rate sort keeps them most recently ended first.
            var sorted = query.Ended && query.Sort is LiveFlowSort.Download or LiveFlowSort.Upload
                ? matching
                : SortFlows(matching, query.Sort, query.Descending);

            var dnsRows = query.IncludeDns ? BuildDns(query, active, now) : new List<LiveDnsRow>();
            var recentDns = _dns.Where(d => now - d.At <= TimeSpan.FromSeconds(60)).ToList();
            // By the name a Client chip carries, so the tile's click can filter to exactly these.
            var bypassers = _dns
                .Where(d => d.Event.RedirectedTo.Length == 0 && IsBypassResolver(d.Event.ServerIp))
                .Select(d => ClientNameFor(d.Event.ClientMac, d.Event.ClientIp))
                .Concat(active.Where(r => r.DnsBypass).Select(r => r.ClientName))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new LiveTrafficView
            {
                State = state,
                At = _lastBatchAt == DateTime.MinValue ? null : _lastBatchAt,
                Flows = (query.Ended ? sorted : SortFlows(Bundle(matching), query.Sort, query.Descending))
                    .Take(Math.Max(1, query.MaxRows)).ToList(),
                Groups = query.GroupBy == LiveTrafficGroupBy.Flows ? Array.Empty<LiveGroupRow>()
                    : Group(sorted, query.GroupBy, query.GroupSort, query.Descending),
                MatchingFlows = matching.Count,
                MatchingDownBps = matching.Sum(r => r.DownBps),
                MatchingUpBps = matching.Sum(r => r.UpBps),
                TotalFlows = _totalFlows,
                Clients = active.Where(r => !r.IsGateway)
                    .Select(r => r.ClientMac.Length > 0 ? r.ClientMac : r.ClientIp).Distinct().Count(),
                NewLastMinute = active.Count(r => r.Started is { } s && now - s <= TimeSpan.FromMinutes(1) && !r.StartedIsUpperBound),
                Routes = RouteStats(active),
                Dns = dnsRows,
                DnsPerSecond = recentDns.Count / 60.0,
                NxdomainPercent = recentDns.Count == 0 ? 0 : 100.0 * recentDns.Count(d => IsBlocked(d.Event)) / recentDns.Count,
                BypassingClients = bypassers.Count,
                BlockedRecently = _blocked.Count(kv => now - kv.Value <= BlockedWindow),
                BypassingClientNames = bypassers,
                DnsActive = _dnsActive,
                FlowLatency = LatencyAvailability(),
                Sankey = query.IncludeSankey ? BuildSankey(matching, query.SankeyByFlows, query.SankeyHold, byRecentBytes: query.Ended) : null,
                TailnetConnected = _tailnetConnected,
                Facets = query.FacetField is { } facet ? Facets(facet, all, query, active, now) : Array.Empty<LiveFacetValue>(),
            };
        }
    }

    /// <summary>How many values a chip editor lists; typing still reaches any other.</summary>
    internal const int MaxFacetValues = 200;

    /// <summary>
    /// The open chip editor's values under every other filter, most rows first; then the values those
    /// filters hide (muted in the editor); Resolver comes from Live DNS. Client also lists the site's known
    /// clients that are not moving now. Callers hold <c>_gate</c>.
    /// </summary>
    private IReadOnlyList<LiveFacetValue> Facets(LiveTrafficField field, IReadOnlyList<LiveFlowRow> rows, LiveTrafficQuery query,
        IReadOnlyList<LiveFlowRow> active, DateTime now)
    {
        var others = query.Filters.Where(f => f.Field != field).ToList();
        IEnumerable<string?> Values(IReadOnlyList<LiveTrafficFilter> filters, string? search) => field == LiveTrafficField.Resolver
            ? BuildDns(query with { Filters = filters, Search = search }, active, now).Select(d => d.Resolver)
            : rows.Where(r => Matches(r, filters, search)).Select(r => FacetValueOf(r, field));
        var counted = CountFacets(Values(others, query.Search));
        var result = WithHidden(counted, Values(Array.Empty<LiveTrafficFilter>(), null));
        var seen = result.Select(v => v.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> Unseen(IEnumerable<string?> names, bool sorted = true)
        {
            var unseen = names.Where(n => !string.IsNullOrWhiteSpace(n) && seen.Add(n!)).Select(n => n!);
            return (sorted ? unseen.Order(StringComparer.OrdinalIgnoreCase) : unseen).ToList();
        }
        // The two quiet sections (ranks 2 and 3), by field. Client: online with no traffic, then recently
        // offline. App: named by UniFi Network's records in the last ten minutes, then the site's Custom Apps.
        var (quiet, quieter) = field switch
        {
            LiveTrafficField.Client => (Unseen(_onlineClients.Select(c => c.Name)), Unseen(_recentClients.Select(c => c.Name))),
            LiveTrafficField.App => (Unseen(_uniFiFlows.Values.Where(m => now - m.Seen <= UniFiMatchKept).Select(m => m.App)),
                Unseen(_customApps.Select(r => r.Name))),
            // Route: the site's WANs and VPN routes, and LAN, that carry nothing right now.
            LiveTrafficField.Route => (Unseen(_routesByIfname.Values.Append(_defaultRoute).Select(r => r?.Name).Append("LAN")),
                Enumerable.Empty<string>()),
            // Protocol and Port: the common ones with no traffic now; ports in number order.
            LiveTrafficField.Protocol => (Unseen(QuietProtocols), Enumerable.Empty<string>()),
            LiveTrafficField.Port => (Unseen(NetworkUtilities.WellKnownPorts.Select(p => p.Port).Distinct().Order()
                .Select(p => p.ToString()), sorted: false), Enumerable.Empty<string>()),
            _ => (Enumerable.Empty<string>(), Enumerable.Empty<string>()),
        };
        return result
            .Concat(quiet.Select(n => new LiveFacetValue(n, 0, Idle: true)))
            .Concat(quieter.Select(n => new LiveFacetValue(n, 0, Idle: true, Offline: true)))
            .Take(MaxFacetValues)
            .ToList();
    }

    /// <summary>The protocols a Protocol chip offers when they carry nothing, spelled as rows carry them.</summary>
    private static readonly string[] QuietProtocols = ["TCP", "UDP", "ICMP"];

    /// <summary>The counted values, then every other value in <paramref name="all"/> as Hidden, within the cap.</summary>
    internal static List<LiveFacetValue> WithHidden(List<LiveFacetValue> counted, IEnumerable<string?> all, int max = MaxFacetValues)
    {
        var seen = counted.Select(v => v.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hidden = all.Where(v => !string.IsNullOrEmpty(v) && seen.Add(v!))
            .Order(StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(0, max - counted.Count))
            .Select(v => new LiveFacetValue(v!, 0, Hidden: true));
        return counted.Concat(hidden).ToList();
    }

    /// <summary>Distinct values, most frequent first, capped at <paramref name="max"/>.</summary>
    internal static List<LiveFacetValue> CountFacets(IEnumerable<string?> values, int max = MaxFacetValues) =>
        values.Where(v => !string.IsNullOrEmpty(v))
            .GroupBy(v => v!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new LiveFacetValue(g.Key, g.Count()))
            .OrderByDescending(v => v.Count).ThenBy(v => v.Value, StringComparer.OrdinalIgnoreCase)
            .Take(max)
            .ToList();

    /// <summary>The value a chip on <paramref name="field"/> carries for this row: what its pill in the table shows.</summary>
    public static string? FacetValueOf(LiveFlowRow r, LiveTrafficField field) => field switch
    {
        LiveTrafficField.Client => r.ClientName,
        LiveTrafficField.Destination => r.Destination,
        LiveTrafficField.App => r.App,
        LiveTrafficField.Route => r.Route,
        LiveTrafficField.Protocol => r.Proto,
        LiveTrafficField.Port => r.RemotePort > 0 ? r.RemotePort.ToString() : null,
        LiveTrafficField.Action => r.Action,
        _ => null,
    };

    // ---------------------------------------------------------------- row building

    private LiveFlowRow ToRow(LiveFlow f, DnsLookup? lookup, double down, double up, IReadOnlyList<(double, double)> history, bool ended, DateTime now, DateTime? endedAt = null)
    {
        var proto = f.Proto.ToLowerInvariant();
        _uniFiFlows.TryGetValue((f.ClientIp, f.ClientPort, f.RemoteIp, f.RemotePort, proto), out var match);
        var evaluatedPolicy = match == null && _evaluated.TryGetValue((f.ClientIp, f.ClientPort, f.RemoteIp, f.RemotePort, proto), out var ev)
            ? ev.Name : null;

        var (route, kind) = ResolveRoute(f, match);

        // Client: the agent's MAC, else the console's IP map, else the gateway itself.
        var mac = f.ClientMac.Length > 0 ? NormalizeMac(f.ClientMac)
            : _macByIp.TryGetValue(f.ClientIp, out var m) ? m : "";
        _clientsByMac.TryGetValue(mac, out var client);
        var clientName = f.Gateway || _gatewayIps.Contains(f.ClientIp) ? _gatewayName
            : client?.Name ?? UnlistedClientName(f.ClientIp);
        var clientIp = f.ClientIp;
        var clientVia = f.Gateway ? null : client?.Via ?? client?.Network;
        var clientTailnet = false;
        // A subnet router or exit node source-NATs its peers to its own address: its conntrack names the peer.
        if (!f.Gateway && _tailnet.SnatSource(proto, f.ClientIp, f.ClientPort, f.RemoteIp, f.RemotePort) is { } tailnetSource)
        {
            clientTailnet = true;
            clientVia = $"Tailscale through {clientName}";
            clientName = UnlistedClientName(tailnetSource);
            clientIp = tailnetSource;
            mac = "";
            client = null;
        }
        else if (client == null && _tailnet.IsPeer(f.ClientIp))
            (clientVia, clientTailnet) = ("Tailscale", true);

        // Destination: the name DNS answered with, the console's domain, a site client, the address's
        // owner, or the address.
        _orgs.TryGetValue(f.RemoteIp, out var org);
        var remoteSite = f.Lan ? null : SiteFor(f.RemoteIp);
        // A site client or UniFi device at the far end (inter-VLAN traffic): its UniFi name wins over
        // whatever local DNS calls it, as it does for the client column.
        LiveClientInfo? peer = _macByIp.TryGetValue(f.RemoteIp, out var peerMac) && _clientsByMac.TryGetValue(peerMac, out var p) ? p : null;
        string destination;
        string? dnsDetail = null;
        if (lookup != null)
            dnsDetail = $"{lookup.QType} via {ResolverName(lookup.ServerIp)}" + (lookup.LatencyMs >= 0 ? $", answered in {DisplayFormatters.FormatResponseMs(lookup.LatencyMs)}" : "");
        // What the console's records said about this address and port, any client's: a domain and the
        // DPI's app, for a flow with no lookup seen and no record of its own (a long stream).
        var destInfo = !f.Lan && _destinations.TryGetValue((f.RemoteIp, f.RemotePort, proto), out var di) ? di : null;
        var consoleDomain = !string.IsNullOrEmpty(match?.Domain) ? match!.Domain : destInfo?.Domain;
        // A tailnet address at the far end, or, for WireGuard traffic between public endpoints, the peer
        // holding that endpoint: a direct path to it. The address alone matches only on Tailscale's port.
        var wireGuard = DomainAppCatalog.TailscaleApp(proto, f.ClientPort, f.RemotePort) != null;
        var endpointPeer = peer == null ? EndpointPeer(f, proto, wireGuard) : null;
        var tailnetPeer = peer == null ? _tailnet.Peer(f.RemoteIp) ?? endpointPeer : null;
        // A Tailscale relay server, named by its region from Tailscale's DERP map rather than its host's ASN.
        var derpRegion = peer == null && tailnetPeer == null ? _tailnet.DerpAt(f.RemoteIp) : null;
        if (peer != null) destination = peer.Name;
        else if (tailnetPeer != null) destination = tailnetPeer.Name;
        else if (derpRegion != null) destination = $"Tailscale DERP ({derpRegion.Name})";
        else if (lookup != null) destination = lookup.Name;
        else if (!string.IsNullOrEmpty(consoleDomain)) destination = consoleDomain!;
        else if (remoteSite != null) destination = f.RemoteIp;
        else if (_ptr.TryGetValue(f.RemoteIp, out var ptr) && ptr != null) destination = ptr;
        else if (org != null) destination = org;
        else destination = f.RemoteIp;

        // An inbound connection (a port forward) has the known port on the client's side.
        var remotePortName = NetworkUtilities.GetPortServiceName(f.RemotePort);
        var portName = remotePortName
            ?? (f.RemotePort >= 1024 ? NetworkUtilities.GetPortServiceName(f.ClientPort) : null);
        var service = match?.Service ?? portName;
        var protoLabel = proto.ToUpperInvariant();
        var destSub = service != null && proto == "tcp" ? service
            : service != null ? (proto == "udp" && service is "HTTPS" ? "QUIC" : service)
            : FlowNaming.BarePort(protoLabel, f.ClientPort, f.RemotePort);
        // The gateway's DPI first, then the domain the flow went to, then the port, then the site or
        // who owns the address.
        var hostName = lookup?.Name ?? consoleDomain
            ?? (_ptr.TryGetValue(f.RemoteIp, out var ptrName) ? ptrName : null);
        // Tailscale's DERP servers, by name or by the address Tailscale's DERP map lists: TCP 443 relays
        // traffic between peers without a direct path; UDP 3478 is STUN, which only finds the public endpoint.
        string? tailnetRole = null;
        if (IsDerpHost(hostName) || _tailnet.DerpAt(f.RemoteIp) != null)
            tailnetRole = proto == "tcp" ? "DERP relay" : proto == "udp" && f.RemotePort == 3478 ? "STUN" : null;
        if (tailnetRole != null) destSub = tailnetRole;
        var toServer = (hostName != null && _serverHosts.Contains(hostName.TrimEnd('.'))) || _serverHosts.Contains(f.RemoteIp);
        // A flow the DPI never named takes what it named the other flows to the same address and port.
        var destinationApp = match?.App == null ? destInfo?.App : null;
        // A content owner's hostname on an address from someone else's ASN: a CDN cache inside the ISP.
        int? remoteAsn = _asns.TryGetValue(f.RemoteIp, out var knownAsn) ? knownAsn : null;
        var neighborApp = match?.App == null && destinationApp == null && DomainAppCatalog.AppFor(hostName) == null
            ? CacheBlockApp(f, proto, remoteAsn, org, now) : null;
        var cache = f.Lan ? null : DomainAppCatalog.EmbeddedCache(hostName, remoteAsn, org, match?.App ?? destinationApp ?? neighborApp);
        var ispCache = cache == null ? null
            : remoteAsn is { } asnNumber ? $"{cache} inside {org ?? "your ISP"} (AS{asnNumber})" : $"{cache} inside your ISP's network";
        // A device's own protocol by port and vendor beats the DPI's guess for it.
        var deviceApp = f.Lan ? DomainAppCatalog.LanDeviceApp(proto, f.RemotePort, peer?.Vendor) : null;
        // Tailscale first: WireGuard to the host this server runs on is still Tailscale, not Network Optimizer.
        var app = DomainAppCatalog.ProtocolApp(proto)
            ?? DomainAppCatalog.TailscaleApp(proto, f.ClientPort, f.RemotePort)
            // A DERP relay or STUN flow is Tailscale's, not its hosting company's (NetActuate, Vultr).
            ?? (tailnetRole != null ? "Tailscale" : null)
            // A peer's own WireGuard endpoint, on whatever ports tailscaled and the NAT picked.
            ?? (endpointPeer != null ? "Tailscale" : null)
            ?? (toServer ? "Network Optimizer" : null)
            // Network Optimizer reading the Gateway's shaper rates: ahead of DPI, which calls it HTTP.
            ?? (AdaptiveSqmMonitor(proto, f.RemotePort, _gatewayIps.Contains(f.RemoteIp)) ? "Adaptive SQM" : null)
            ?? deviceApp ?? match?.App ?? DomainAppCatalog.AppFor(hostName)
            ?? destinationApp ?? neighborApp
            ?? DomainAppCatalog.SpeedtestApp(hostName, proto, f.RemotePort)
            ?? (f.Lan ? DomainAppCatalog.LanApp(proto, f.RemotePort, peer?.Vendor) : DomainAppCatalog.WifiCalling(proto, f.RemotePort, org) ?? DomainAppCatalog.OwnerApp(org)
                ?? (FlowNaming.IsGenericService(service) ? DomainAppCatalog.HostingApp(hostName) : null))
            // The client end may be the server (an iperf3 server answering a test): its port names it then.
            ?? DomainAppCatalog.PortApp(proto, f.RemotePort) ?? (f.RemotePort >= 1024 ? DomainAppCatalog.PortApp(proto, f.ClientPort) : null)
            ?? portName ?? remoteSite ?? (org != null && !f.Lan ? org : null)
            ?? FlowNaming.BarePort(protoLabel, f.ClientPort, f.RemotePort);
        app = FlowNaming.TlsAsService(app, service)!;
        if (!f.Lan && FlowNaming.IsGenericApp(app))
            app = DomainAppCatalog.AppFor(hostName)
                ?? (FlowNaming.IsGenericService(service) ? DomainAppCatalog.HostingApp(hostName) : null)
                ?? app;
        var appIsFallback = app == portName || (org != null && app == org)
            || app == FlowNaming.BarePort(protoLabel, f.ClientPort, f.RemotePort);

        // A site resolver's own encrypted upstream, the gateway's included, is the site's DNS working as
        // intended, not a bypass. Its plain-DNS upstream still counts: that shows as a lookup to a public resolver.
        // A provider's resolver by address first, then by its host name (NextDNS's unicast PoPs).
        var encryptedDns = f.RemotePort == 853
            || (f.RemotePort == 443 && !f.Lan && (DohProviderRegistry.IdentifyProviderFromIp(f.RemoteIp) != null
                || DohProviderRegistry.IdentifyProviderFromResolverHost(hostName) != null));
        // Named before the icon, or the row keeps the mark of the HTTPS it replaces.
        if (encryptedDns && match?.App == null)
            app = f.RemotePort == 853 ? (proto == "udp" ? "DNS over QUIC" : "DNS over TLS") : "DNS over HTTPS";
        var (appIconDomain, appIconClass) = remoteSite != null && app == remoteSite
            ? (null, "fa-solid fa-building")   // one of your sites, not an app: a site mark, not its initial
            : DpiCatalog.IconsForName(app);
        var resolverUpstream = encryptedDns
            && (f.Gateway || _gatewayIps.Contains(f.ClientIp) || IsSiteResolver(f.ClientIp, mac));

        DateTime? started;
        var upperBound = false;
        // The kernel's own age is exact; the console's start time only fills in where the kernel has none.
        // An ended flow's age was taken when it ended, so it counts back from then.
        if (f.AgeIsLowerBound && match?.Started is { } s) started = s;
        else
        {
            started = (endedAt ?? now) - TimeSpan.FromSeconds(Math.Max(0, f.AgeSeconds));
            upperBound = f.AgeIsLowerBound;
        }

        return new LiveFlowRow
        {
            Key = f.Key,
            ClientMac = mac,
            ClientName = clientName,
            ClientIp = clientIp,
            ClientVia = clientVia,
            ClientIsTailnet = clientTailnet,
            Destination = destination,
            DestinationIp = f.RemoteIp,
            DestinationSub = destSub,
            TailnetEndpointPeer = endpointPeer?.Name,
            TailnetRole = tailnetRole,
            App = app,
            Category = deviceApp != null ? null : match?.Category ?? (destinationApp != null ? destInfo?.Category : null),
            Route = route,
            RouteKind = kind,
            RouteTraceFrom = kind == LiveRouteKind.Wan ? RouteTraceFrom(route) : null,
            IsGateway = f.Gateway || _gatewayIps.Contains(f.ClientIp),
            // A tailnet peer behind the gateway's NAT is the client, not the gateway.
            ClientDeviceMac = clientTailnet ? null : DeviceMacFor(f.Gateway || _gatewayIps.Contains(f.ClientIp), mac),
            DownBps = down,
            UpBps = up,
            TotalDownBytes = f.TotalDownBytes,
            TotalUpBytes = f.TotalUpBytes,
            TotalDownPackets = f.TotalDownPackets,
            TotalUpPackets = f.TotalUpPackets,
            Started = started,
            StartedIsUpperBound = upperBound,
            Proto = protoLabel,
            ClientPort = f.ClientPort,
            RemotePort = f.RemotePort,
            PolicyName = match?.PolicyName ?? evaluatedPolicy,
            ConsoleReported = match != null,
            PolicyEvaluated = match == null && evaluatedPolicy != null,
            PolicyId = match?.PolicyId,
            PolicyType = match?.PolicyType,
            Network = match?.InNetwork ?? client?.Network,
            DnsDetail = dnsDetail,
            EncryptedDns = encryptedDns,
            AppIconDomain = appIconDomain,
            AppIconClass = appIconClass,
            AppIsFallback = appIsFallback,
            IspCache = ispCache,
            RemoteSite = remoteSite,
            RemoteTrusted = !f.Lan && remoteSite == null && IsTrusted(f.RemoteIp),
            RemoteClientMac = peer?.Mac,
            RemoteDeviceMac = DeviceMacFor(_gatewayIps.Contains(f.RemoteIp), peer?.Mac ?? ""),
            RemoteClientVia = peer == null ? (tailnetPeer != null ? "Tailscale" : null) : peer.Via ?? peer.Network,
            RemoteNetwork = peer?.Network ?? (kind == LiveRouteKind.Lan ? NetworkFor(f.RemoteIp) : null),
            RemoteOrg = f.Lan ? null : org,
            RemoteAsn = f.Lan ? null : remoteAsn,
            DnsBypass = encryptedDns && !resolverUpstream,
            RemoteRttMs = f.RemoteRttUs > 0 ? f.RemoteRttUs / 1000.0 : null,
            ClientRttMs = f.ClientRttUs > 0 ? f.ClientRttUs / 1000.0 : null,
            RttQueued = f.RttQueued,
            History = history,
            Ended = ended,
            EndedAt = endedAt,
        };
    }

    private (string Name, LiveRouteKind Kind) ResolveRoute(LiveFlow f, UniFiMatch? match)
    {
        if (f.Lan) return ("LAN", LiveRouteKind.Lan);
        var ifname = f.WanIfname;
        if (ifname.Length > 0 && _routesByIfname.TryGetValue(ifname, out var wan)) return (wan.Name, wan.Kind);
        if (ifname.Length > 0 && _tunnelNames.TryGetValue(ifname, out var tunnel)) return (tunnel, LiveRouteKind.Vpn);
        if (ifname.Length > 0 && match?.OutNetwork is { Length: > 0 } outName)
        {
            // One matched flow names the interface for every flow that leaves by it.
            _learnedRoutes[ifname] = outName;
        }
        if (ifname.Length > 0 && _learnedRoutes.TryGetValue(ifname, out var learned))
            return (learned, IsTunnel(ifname) ? LiveRouteKind.Vpn : LiveRouteKind.Wan);
        if (ifname.Length == 0) return (_defaultRoute?.Name ?? "WAN", LiveRouteKind.Wan);
        return (ifname, IsTunnel(ifname) ? LiveRouteKind.Vpn : LiveRouteKind.Wan);
    }

    /// <summary>The Network Tools origin for a WAN route by its name, or null when none is known.</summary>
    private string? RouteTraceFrom(string route) =>
        _routesByIfname.Values.Append(_defaultRoute).OfType<LiveRouteInfo>()
            .FirstOrDefault(r => r.Kind == LiveRouteKind.Wan && Eq(r.Name, route))?.TraceFrom;

    // Kind only; the name comes from the console's network names, so Live and History agree. The
    // prefixes match InterfaceLabelResolver's tunnel rules (wgclt, tun, ovpn, vtun) plus IPsec.
    private static bool IsTunnel(string ifname) =>
        ifname.StartsWith("wg", StringComparison.OrdinalIgnoreCase)
        || ifname.StartsWith("tun", StringComparison.OrdinalIgnoreCase)
        || ifname.StartsWith("ovpn", StringComparison.OrdinalIgnoreCase)
        || ifname.StartsWith("vtun", StringComparison.OrdinalIgnoreCase)
        || ifname.StartsWith("vti", StringComparison.OrdinalIgnoreCase)
        || ifname.StartsWith("tap", StringComparison.OrdinalIgnoreCase)
        || ifname.StartsWith("ipsec", StringComparison.OrdinalIgnoreCase);

    internal static string NormalizeMac(string mac) => mac.Replace('-', ':').ToLowerInvariant();

    // ---------------------------------------------------------------- filters

    private static bool Matches(LiveFlowRow r, LiveTrafficQuery q) => Matches(r, q.Filters, q.Search);

    /// <summary>Whether a row is the scoped client's. The gateway's own traffic never is.</summary>
    internal static bool InScope(LiveFlowRow r, LiveClientScope scope) => !r.IsGateway && scope.Contains(r.ClientMac, r.ClientIp);

    /// <summary>Whether a row passes every chip and the search box. Live and History share it.</summary>
    internal static bool Matches(LiveFlowRow r, IReadOnlyList<LiveTrafficFilter> filters, string? search)
    {
        if (!PassesFilters(r, filters, static (row, field, value) =>
                field == LiveTrafficField.Resolver ? null : FieldMatches(row, field, value)))
            return false;
        if (string.IsNullOrWhiteSpace(search)) return true;
        var s = search.Trim();
        return Contains(r.ClientName, s) || Contains(r.ClientIp, s) || Contains(r.Destination, s)
            || Contains(r.DestinationIp, s) || Contains(r.App, s) || Contains(r.Route, s)
            || Contains(r.DestinationSub, s) || AppOrService(r, s) || Eq(r.Proto, s) || Eq(r.Action, s)
            || (r.IspCache != null && (Contains("ISP cache", s) || Contains(r.IspCache, s)))
            || r.RemotePort.ToString() == s || r.ClientPort.ToString() == s;
    }

    /// <summary>
    /// The filter chips' rule: include chips on one field OR together (Client A or Client B), fields
    /// AND, and any exclude chip that hits drops the row. <paramref name="hit"/> returns null for a
    /// field that does not apply to the row kind, which then neither keeps nor drops it.
    /// </summary>
    internal static bool PassesFilters<T>(T row, IReadOnlyList<LiveTrafficFilter> filters, Func<T, LiveTrafficField, string, bool?> hit)
    {
        HashSet<LiveTrafficField>? wanted = null, met = null;
        foreach (var f in filters)
        {
            if (hit(row, f.Field, f.Value) is not { } on) continue;
            if (f.Exclude)
            {
                if (on) return false;
                continue;
            }
            (wanted ??= new()).Add(f.Field);
            if (on) (met ??= new()).Add(f.Field);
        }
        return wanted == null || (met != null && wanted.IsSubsetOf(met));
    }

    /// <summary>Whether a row carries the value in that field; the chip and the click share this.</summary>
    public static bool FieldMatches(LiveFlowRow r, LiveTrafficField field, string value) => field switch
    {
        LiveTrafficField.Client => Eq(r.ClientName, value) || Eq(r.ClientMac, value) || Eq(r.ClientIp, value),
        LiveTrafficField.Destination => Eq(r.Destination, value) || Eq(r.DestinationIp, value),
        LiveTrafficField.App => AppOrService(r, value) || (IsTailscaleApp(value) && IsTailnetTraffic(r)),
        LiveTrafficField.Route => Eq(r.Route, value),
        LiveTrafficField.Protocol => Eq(r.Proto, value),
        LiveTrafficField.Port => r.RemotePort > 0 && r.RemotePort.ToString() == value.Trim(),
        LiveTrafficField.Action => Eq(r.Action, value),
        _ => false,
    };

    /// <summary>
    /// A service is a layer under the app: App = HTTPS keeps the HTTPS flows named Apple or Netflix too.
    /// HTTPS takes in QUIC (HTTP/3 on UDP 443); QUIC stays QUIC alone, so it still tells the two apart.
    /// </summary>
    private static bool AppOrService(LiveFlowRow r, string value) =>
        Eq(r.App, value) || Eq(r.DestinationSub, value)
        || (Eq(value.Trim(), "HTTPS") && (Eq(r.App, "QUIC") || Eq(r.DestinationSub, "QUIC")));

    /// <summary>The App chip that means all Tailscale traffic, not only flows whose app is Tailscale.</summary>
    public static bool IsTailscaleApp(string value) => Eq(value.Trim(), "Tailscale");

    /// <summary>
    /// A flow Tailscale is part of: its tunnel (a device's endpoint, DERP, STUN), or traffic from or to a
    /// Tailscale device, which carries its own app (HTTPS, QUIC).
    /// </summary>
    private static bool IsTailnetTraffic(LiveFlowRow r) =>
        r.ClientIsTailnet || r.TailnetEndpointPeer != null || r.TailnetRole != null || Eq(r.RemoteClientVia, "Tailscale");

    private static bool Eq(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool Contains(string? a, string b) => a?.Contains(b, StringComparison.OrdinalIgnoreCase) == true;

    // ---------------------------------------------------------------- groups, routes, sankey

    /// <summary>Rolls rows up by client, app, destination, or route, busiest first unless a sort is picked. Live and History share it.</summary>
    internal static IReadOnlyList<LiveGroupRow> Group(IReadOnlyList<LiveFlowRow> rows, LiveTrafficGroupBy by,
        LiveFlowSort? sort = null, bool descending = true)
    {
        var field = by switch
        {
            LiveTrafficGroupBy.Client => LiveTrafficField.Client,
            LiveTrafficGroupBy.App => LiveTrafficField.App,
            LiveTrafficGroupBy.Destination => LiveTrafficField.Destination,
            _ => LiveTrafficField.Route,
        };
        var groups = rows
            .GroupBy(r => field switch
            {
                LiveTrafficField.Client => r.ClientName,
                LiveTrafficField.App => r.App,
                LiveTrafficField.Destination => r.Destination,
                _ => r.Route,
            }, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var first = g.First();
                string? sub = field switch
                {
                    LiveTrafficField.Client => first.ClientVia,
                    LiveTrafficField.App => first.Category,
                    LiveTrafficField.Destination => first.Destination != first.DestinationIp ? first.DestinationIp : null,
                    _ => g.Select(r => r.ClientName).Distinct().Count() is var n ? $"{n} client{(n == 1 ? "" : "s")}" : null,
                };
                return new LiveGroupRow(g.Key, sub, field,
                    g.Sum(r => r.DownBps), g.Sum(r => r.UpBps), g.Sum(r => r.TotalBytes), g.Count(),
                    field == LiveTrafficField.Route ? first.RouteKind : null,
                    field == LiveTrafficField.Client ? first.ClientMac : null,
                    field == LiveTrafficField.App ? UnnamedSeed(g) : null,
                    g.Sum(r => r.RecentDownBytes), g.Sum(r => r.RecentUpBytes));
            })
            .OrderByDescending(g => g.DownBps).ThenByDescending(g => g.UpBps).ThenByDescending(g => g.TotalBytes);
        // Stable sorts over the busiest-first order, so equal rows keep it.
        IOrderedEnumerable<LiveGroupRow> By(Func<LiveGroupRow, double> value) => descending ? groups.OrderByDescending(value) : groups.OrderBy(value);
        return (sort switch
        {
            LiveFlowSort.Download => By(g => g.DownBps),
            LiveFlowSort.Upload => By(g => g.UpBps),
            LiveFlowSort.Total => By(g => g.TotalBytes),
            LiveFlowSort.RecentDown => By(g => g.RecentDownBytes),
            LiveFlowSort.RecentUp => By(g => g.RecentUpBytes),
            LiveFlowSort.Flows => By(g => g.Flows),
            LiveFlowSort.Name => descending ? groups.OrderByDescending(g => g.Name, StringComparer.OrdinalIgnoreCase)
                : groups.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase),
            _ => groups,
        }).ToList();
    }

    /// <summary>Name This App's seed for rows that share one bare "UDP 21324" App, scoped to where they went; null otherwise.</summary>
    private static CustomAppSeed? UnnamedSeed(IEnumerable<LiveFlowRow> rows)
    {
        var list = rows as IReadOnlyList<LiveFlowRow> ?? rows.ToList();
        return list.Count > 0 && list[0].UnnamedPort is { } seed ? seed with { Scope = CustomAppMatcher.ScopeOf(list) } : null;
    }

    private IReadOnlyList<LiveRouteStat> RouteStats(IReadOnlyList<LiveFlowRow> active)
    {
        var stats = active
            .Where(r => r.RouteKind is LiveRouteKind.Wan or LiveRouteKind.Vpn or LiveRouteKind.Gateway)
            .GroupBy(r => r.Route, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var info = _routesByIfname.Values.FirstOrDefault(v => Eq(v.Name, g.Key))
                    ?? (_defaultRoute is { } d && Eq(d.Name, g.Key) ? d : null);
                var kind = g.First().RouteKind == LiveRouteKind.Gateway ? LiveRouteKind.Wan : g.First().RouteKind;
                return new LiveRouteStat(g.Key, kind, g.Sum(r => r.DownBps), g.Sum(r => r.UpBps),
                    info?.CapacityDownBps, info?.CapacityUpBps,
                    g.Where(r => !r.IsGateway).Select(r => r.ClientMac.Length > 0 ? r.ClientMac : r.ClientIp).Distinct().Count());
            })
            .ToList();
        // Every known WAN gets a tile, moving or not.
        foreach (var info in _routesByIfname.Values.Append(_defaultRoute).OfType<LiveRouteInfo>().DistinctBy(i => i.Name))
            if (!stats.Any(s => Eq(s.Name, info.Name)))
                stats.Add(new LiveRouteStat(info.Name, info.Kind, 0, 0, info.CapacityDownBps, info.CapacityUpBps, 0));
        return stats.OrderBy(s => s.Kind).ThenByDescending(s => s.DownBps + s.UpBps).ToList();
    }

    private const int SankeyNodesPerColumn = 6;

    /// <summary>Destinations a route node's hover card lists before "N more".</summary>
    private const int SankeyRouteDestinations = 6;

    /// <summary>
    /// The gateway's own WireGuard or OpenVPN flow out a WAN: the outer tunnel whose bytes are the
    /// client flows routed through it, already shown under those clients.
    /// </summary>
    internal static bool IsTunnelCarrier(LiveFlowRow r) =>
        r.IsGateway && r.RouteKind == LiveRouteKind.Wan
        && (r.App.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) || r.App.Contains("OpenVPN", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The Where It's Going diagram, sized by rate, by flow count, or (<paramref name="byRecentBytes"/>, for Ended
    /// flows, which carry no rate) by each flow's Recent bytes.
    /// </summary>
    private static LiveSankey? BuildSankey(IReadOnlyList<LiveFlowRow> rows, bool byFlows, LiveSankeyHold? hold = null,
        bool byRecentBytes = false)
    {
        var bytes = byRecentBytes && !byFlows;
        double DownOf(LiveFlowRow r) => bytes ? r.RecentDownBytes : r.DownBps;
        double UpOf(LiveFlowRow r) => bytes ? r.RecentUpBytes : r.UpBps;

        // The tunnel itself would count its clients' traffic a second time. The Flows table and the
        // WAN tile still include it: those bytes do cross the WAN.
        rows = rows.Where(r => !IsTunnelCarrier(r)).ToList();
        var moving = byFlows ? rows.ToList() : rows.Where(r => DownOf(r) + UpOf(r) > 0).ToList();
        if (hold?.Node.IsOther == true) hold = null;

        // A held column keeps exactly its nodes; see LiveSankeyHold.
        var held = hold?.Column.Where(n => !n.IsOther).Append(hold.Node).DistinctBy(n => n.Name).ToList();
        var heldNames = held?.Select(n => n.Name).ToHashSet();
        Func<LiveFlowRow, string>? heldKey = hold?.Node.Column switch
        {
            0 => r => r.ClientName,
            1 => r => r.App,
            2 => r => r.Route,
            _ => null,
        };
        if (heldKey != null && (!hold!.HasOther || hold.Node.Column == 2))
            moving = moving.Where(r => heldNames!.Contains(heldKey(r))).ToList();
        if (moving.Count == 0 && hold == null) return null;

        double V(LiveFlowRow r) => byFlows ? 1 : DownOf(r) + UpOf(r);
        var topClients = hold?.Node.Column == 0 ? heldNames!
            : moving.GroupBy(r => r.ClientName).OrderByDescending(g => g.Sum(V)).Take(SankeyNodesPerColumn).Select(g => g.Key).ToHashSet();
        var topApps = hold?.Node.Column == 1 ? heldNames!
            : moving.GroupBy(r => r.App).OrderByDescending(g => g.Sum(V)).Take(SankeyNodesPerColumn).Select(g => g.Key).ToHashSet();
        var otherClients = moving.Select(r => r.ClientName).Distinct().Count(n => !topClients.Contains(n));
        var otherClientName = $"{otherClients} other{(otherClients == 1 ? "" : "s")}";
        const string otherApp = "Other";

        string ClientNode(LiveFlowRow r) => topClients.Contains(r.ClientName) ? r.ClientName : otherClientName;
        string AppNode(LiveFlowRow r) => topApps.Contains(r.App) ? r.App : otherApp;

        // Download and upload ride along so bands split by direction and nodes say both; a flow count has none.
        double Down(IEnumerable<LiveFlowRow> g) => byFlows ? 0 : g.Sum(DownOf);
        double Up(IEnumerable<LiveFlowRow> g) => byFlows ? 0 : g.Sum(UpOf);

        var nodes = new List<LiveSankeyNode>();
        nodes.AddRange(moving.GroupBy(ClientNode).Select(g => new LiveSankeyNode(0, g.Key, g.Sum(V), LiveTrafficField.Client, null, !topClients.Contains(g.Key),
            DownBps: Down(g), UpBps: Up(g), ClientIp: topClients.Contains(g.Key) ? g.First().ClientIp : null,
            Tailnet: topClients.Contains(g.Key) && g.First().ClientIsTailnet,
            ClientDeviceMac: topClients.Contains(g.Key) ? g.First().ClientDeviceMac : null)));
        nodes.AddRange(moving.GroupBy(AppNode).Select(g => new LiveSankeyNode(1, g.Key, g.Sum(V), LiveTrafficField.App, null, !topApps.Contains(g.Key),
            g.First().AppIconDomain, g.First().AppIconClass, Down(g), Up(g), Unnamed: topApps.Contains(g.Key) ? UnnamedSeed(g) : null)));
        nodes.AddRange(moving.GroupBy(r => r.Route).Select(g =>
        {
            // Route is the last column: its hover card says where the traffic ends up (on the LAN, which host).
            // The Flows table's Destination, with its site and ISP cache badges.
            var dests = g.GroupBy(r => r.Destination).OrderByDescending(d => d.Sum(V)).ToList();
            var top = dests.Take(SankeyRouteDestinations).Select(d =>
            {
                var ips = d.Select(r => r.DestinationIp).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                return new LiveSankeyDestination(d.Key, ips.Count == 1 ? ips[0] : null, d.Sum(V), Down(d), Up(d),
                    d.Select(r => r.RemoteSite ?? (r.RemoteTrusted ? "Trusted" : null)).FirstOrDefault(s => s != null),
                    d.Select(r => r.IspCache).FirstOrDefault(c => c != null));
            }).ToList();
            return new LiveSankeyNode(2, g.Key, g.Sum(V), LiveTrafficField.Route, g.First().RouteKind, false,
                DownBps: Down(g), UpBps: Up(g), Destinations: top, MoreDestinations: dests.Count - top.Count);
        }));
        // A held node with nothing moving through it now: shown idle, with no bands.
        foreach (var n in held ?? [])
            if (!nodes.Any(x => x.Column == n.Column && x.Name == n.Name))
                nodes.Add(n with { Value = 0, DownBps = 0, UpBps = 0, Destinations = null, MoreDestinations = 0 });

        var links = new List<LiveSankeyLink>();
        links.AddRange(moving.GroupBy(r => (ClientNode(r), AppNode(r), r.RouteKind))
            .Select(g => new LiveSankeyLink(0, g.Key.Item1, g.Key.Item2, g.Sum(V), g.Key.RouteKind, Down(g), Up(g))));
        links.AddRange(moving.GroupBy(r => (AppNode(r), r.Route, r.RouteKind))
            .Select(g => new LiveSankeyLink(1, g.Key.Item1, g.Key.Route, g.Sum(V), g.Key.RouteKind, Down(g), Up(g))));
        return new LiveSankey(nodes, links, byFlows, ValueIsBytes: bytes);
    }

    // ---------------------------------------------------------------- DNS

    private List<LiveDnsRow> BuildDns(LiveTrafficQuery query, IReadOnlyList<LiveFlowRow> active, DateTime now)
    {
        var rows = new List<LiveDnsRow>();
        foreach (var (name, seen) in _localNames)
            if (now - seen >= LocalNameKept) _localNames.TryRemove(name, out _);
        // Address answers first, so an AAAA with none ahead of its name's A in the window still counts as local.
        foreach (var d in _dns.Where(d => d.Event.Answers.Any(a => a.Type is "A" or "AAAA")))
            IsLocalLookup(d.Event, d.At);
        foreach (var d in _dns)
        {
            var e = d.Event;
            // A lookup the Gateway redirected to a site resolver tried to bypass it and did not.
            var redirected = e.RedirectedTo.Length > 0;
            var bypass = !redirected && IsBypassResolver(e.ServerIp);
            var clientMac = ClientMacFor(e.ClientMac, e.ClientIp);
            rows.Add(new LiveDnsRow(d.At, ClientNameFor(e.ClientMac, e.ClientIp), e.ClientIp, e.Name, e.Qtype,
                ResolverName(e.ServerIp), e.ServerIp, bypass, false, e.Rcode, LatencyOf(e), e.Answered, IsBlocked(e),
                clientMac, IsLocalLookup(e, d.At), redirected ? ResolverName(e.RedirectedTo) : null,
                DeviceMacFor(_gatewayIps.Contains(e.ClientIp), clientMac)));
        }
        // Encrypted DNS is a flow, not a lookup we can read: listed as a bypass with its provider.
        // A site resolver's own upstream is listed too, just not as a bypass.
        foreach (var r in active.Where(r => r.EncryptedDns))
        {
            var provider = (DohProviderRegistry.IdentifyProviderFromIp(r.DestinationIp)
                ?? DohProviderRegistry.IdentifyProviderFromResolverHost(r.Destination))?.Name;
            rows.Add(new LiveDnsRow(r.Started ?? now, r.ClientName, r.ClientIp, provider ?? r.Destination,
                r.RemotePort == 853 ? "DoT" : "DoH", r.DestinationIp, r.DestinationIp, r.DnsBypass, true, "", 0, true,
                ClientMac: r.ClientMac, ClientDeviceMac: r.ClientDeviceMac));
        }

        IEnumerable<LiveDnsRow> filtered = rows;
        if (query.Client is { } scope) filtered = filtered.Where(r => scope.Contains(r.ClientMac, r.ClientIp));
        if (query.HideLocalDns) filtered = filtered.Where(r => !r.Local);
        filtered = query.DnsMode switch
        {
            LiveDnsMode.Bypass => filtered.Where(r => r.Bypass || r.RedirectedTo != null),
            LiveDnsMode.Nxdomain => filtered.Where(r => r.Blocked),
            _ => filtered,
        };
        if (query.Filters.Count > 0)
            filtered = filtered.Where(r => PassesFilters(r, query.Filters, static (row, field, value) => field switch
            {
                LiveTrafficField.Client => Eq(row.ClientName, value) || Eq(row.ClientMac, value) || Eq(row.ClientIp, value),
                LiveTrafficField.Resolver => Eq(row.Resolver, value) || Eq(row.ResolverIp, value),
                LiveTrafficField.Destination => Eq(row.Name, value),
                _ => (bool?)null,
            }));
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var s = query.Search.Trim();
            filtered = filtered.Where(r => Contains(r.ClientName, s) || Contains(r.Name, s) || Contains(r.Resolver, s) || Contains(r.ClientIp, s));
        }
        return CombineTypes(filtered.OrderByDescending(r => r.At)).Take(100).ToList();
    }

    private static readonly TimeSpan SameLookup = TimeSpan.FromSeconds(2);
    private static readonly string[] TypeOrder = ["A", "AAAA", "HTTPS"];

    /// <summary>
    /// One row per name a client asked its resolver for: the A, AAAA, and HTTPS lookups a client sends
    /// together (within <see cref="SameLookup"/> of each other) are one row typed "A · AAAA · HTTPS".
    /// The row is blocked when any of them was, and takes the slowest response. Expects newest first.
    /// </summary>
    internal static List<LiveDnsRow> CombineTypes(IEnumerable<LiveDnsRow> newestFirst)
    {
        // Groups stay in the order of their newest lookup, so the list stays newest first.
        var groups = new List<(LiveDnsRow Row, DateTime Oldest, List<string> Types)>();
        var latest = new Dictionary<(string, string, string, bool), int>();
        foreach (var r in newestFirst)
        {
            var key = (r.ClientMac.Length > 0 ? r.ClientMac : r.ClientIp, r.Name.ToLowerInvariant(), r.ResolverIp, r.Encrypted);
            if (latest.TryGetValue(key, out var i) && groups[i].Oldest - r.At <= SameLookup)
            {
                var g = groups[i];
                if (!g.Types.Contains(r.QType, StringComparer.OrdinalIgnoreCase)) g.Types.Add(r.QType);
                groups[i] = (g.Row with
                {
                    LatencyMs = Math.Max(g.Row.LatencyMs, r.LatencyMs),
                    Answered = g.Row.Answered || r.Answered,
                    Blocked = g.Row.Blocked || r.Blocked,
                    RCode = r.RCode == "NXDOMAIN" ? r.RCode : g.Row.RCode,
                }, r.At, g.Types);
                continue;
            }
            latest[key] = groups.Count;
            groups.Add((r, r.At, [r.QType]));
        }
        return groups.Select(g => Typed(g.Row, g.Types)).ToList();
    }

    private static LiveDnsRow Typed(LiveDnsRow row, List<string> types) => types.Count < 2 ? row : row with
    {
        QType = string.Join(" · ", types.OrderBy(t => Array.IndexOf(TypeOrder, t.ToUpperInvariant()) is var i && i >= 0 ? i : TypeOrder.Length)
            .ThenBy(t => t, StringComparer.OrdinalIgnoreCase)),
    };

    /// <summary>The lookup's MAC: the agent's, else the console's IP map, else empty.</summary>
    private string ClientMacFor(string mac, string ip) =>
        mac.Length > 0 ? NormalizeMac(mac) : _macByIp.TryGetValue(ip, out var m) ? m : "";

    /// <summary>
    /// The MAC Device Stats opens on when the client is a network device (the gateway or a UniFi
    /// device), else null. Empty for the gateway before its MAC is read: Device Stats still applies.
    /// </summary>
    private string? DeviceMacFor(bool gateway, string resolvedMac) =>
        gateway ? _gatewayMac ?? ""
        : resolvedMac.Length > 0 && _clientsByMac.TryGetValue(resolvedMac, out var c) && c.IsDevice ? resolvedMac
        : null;

    private string ClientNameFor(string mac, string ip)
    {
        if (mac.Length > 0 && _clientsByMac.TryGetValue(NormalizeMac(mac), out var c)) return c.Name;
        if (_macByIp.TryGetValue(ip, out var m) && _clientsByMac.TryGetValue(m, out var c2)) return c2.Name;
        return UnlistedClientName(ip);
    }

    /// <summary>
    /// A client UniFi Network does not list: "VPN Client (192.0.2.7)" or "Tailscale (100.64.1.2)" when it
    /// connects that way, else its address. The address stays in the name, so two never merge. A device the
    /// site's tailnet lists takes its tailnet name instead, which the tailnet keeps unique.
    /// </summary>
    private string UnlistedClientName(string ip) =>
        _tailnet.NameFor(ip) ?? (VpnKind(ip) is { } kind ? $"{kind} ({ip})" : ip);

    private TailnetSnapshot _tailnet = TailnetSnapshot.Empty;
    private bool _tailnetConnected;

    /// <summary>A Tailscale DERP server's name ("derp9e.tailscale.com").</summary>
    internal static bool IsDerpHost(string? host)
    {
        if (string.IsNullOrEmpty(host)) return false;
        var h = host.TrimEnd('.');
        return h.StartsWith("derp", StringComparison.OrdinalIgnoreCase)
            && h.EndsWith(".tailscale.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The site's tailnet: names for Tailscale clients and destinations, and the conntrack entries that
    /// attribute a subnet router's or exit node's traffic to its peer. <paramref name="connected"/> is
    /// whether the site reads its tailnet at all, which decides the Tailscale app's setup offer.
    /// </summary>
    public void SetTailnet(TailnetSnapshot snapshot, bool connected)
    {
        lock (_gate)
        {
            _tailnet = snapshot;
            _tailnetConnected = connected;
        }
    }

    // Round trips by flow key, kept past the batches that carried them: the agent times a flow once, at its
    // handshake, and forgets it after a while, and a new stream (a viewer back after a gap) starts with no rows.
    private readonly Dictionary<string, (int Remote, int Client, bool Queued, long Age, DateTime At)> _roundTrips = new();
    private const int MaxRoundTrips = 20_000;
    private static readonly TimeSpan RoundTripLife = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Remembers a flow's round trip when the batch carries one, and fills it back in when it does not. A
    /// flow younger than the remembered one would be by now is a new flow on the same tuple, and gets nothing.
    /// Callers hold <c>_gate</c>.
    /// </summary>
    private void KeepRoundTrip(LiveFlow flow, DateTime now)
    {
        if (flow.RemoteRttUs > 0 || flow.ClientRttUs > 0)
        {
            if (!_roundTrips.ContainsKey(flow.Key) && _roundTrips.Count >= MaxRoundTrips) PruneRoundTrips(now);
            _roundTrips[flow.Key] = (flow.RemoteRttUs, flow.ClientRttUs, flow.RttQueued, flow.AgeSeconds, now);
            return;
        }
        if (!_roundTrips.TryGetValue(flow.Key, out var kept)) return;
        // A few seconds of slack: ages are whole seconds and batches arrive every two.
        if (flow.AgeSeconds + 5 < kept.Age + (now - kept.At).TotalSeconds)
        {
            _roundTrips.Remove(flow.Key);
            return;
        }
        (flow.RemoteRttUs, flow.ClientRttUs, flow.RttQueued) = (kept.Remote, kept.Client, kept.Queued);
    }

    private void PruneRoundTrips(DateTime now)
    {
        foreach (var key in _roundTrips.Where(kv => now - kv.Value.At > RoundTripLife).Select(kv => kv.Key).ToList())
            _roundTrips.Remove(key);
        if (_roundTrips.Count < MaxRoundTrips) return;
        foreach (var key in _roundTrips.OrderBy(kv => kv.Value.At).Take(MaxRoundTrips / 10).Select(kv => kv.Key).ToList())
            _roundTrips.Remove(key);
    }

    /// <summary>Whether the site's Gateway agent can time round trips (it announces "flow-latency").</summary>
    public void SetFlowLatencyCapable(bool capable)
    {
        lock (_gate) _flowLatencyCapable = capable;
    }

    /// <summary>
    /// An agent that times round trips says whether it runs for this lease: false is a kernel without
    /// conntrack events. An agent that predates round trips says nothing, and nothing is shown.
    /// </summary>
    private FlowLatencyAvailability LatencyAvailability() =>
        !_flowLatencyCapable ? FlowLatencyAvailability.Hidden
        : _flowLatencyActive ? FlowLatencyAvailability.Measuring
        : _lastBatchAt == DateTime.MinValue ? FlowLatencyAvailability.Hidden
        : FlowLatencyAvailability.Unavailable;

    /// <summary>Fresh samples (not read from a backlog) a median prefers once it has this many.</summary>
    internal const int MinFreshRoundTrips = 3;

    /// <summary>
    /// Sets each row's destination and client medians, taken over <paramref name="samples"/>: per destination
    /// address for the remote round trip, per client for the client round trip. Backlog reads can run high
    /// under load, so a median uses only fresh samples once there are enough of them.
    /// </summary>
    internal static List<LiveFlowRow> WithRoundTrips(List<LiveFlowRow> rows, IEnumerable<LiveFlowRow> samples, FlowLatencyAvailability availability)
    {
        if (availability == FlowLatencyAvailability.Hidden) return rows;
        var byDestination = new Dictionary<string, List<(double Ms, bool Queued)>>(StringComparer.OrdinalIgnoreCase);
        var byClient = new Dictionary<string, List<(double Ms, bool Queued)>>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>();
        foreach (var s in samples)
        {
            // Ended rows repeat active ones only by accident of timing; each flow counts once.
            if (!seen.Add(s.Key)) continue;
            if (s.RemoteRttMs is { } remote && s.DestinationIp.Length > 0)
                Add(byDestination, s.DestinationIp, remote, s.RttQueued);
            if (s.ClientRttMs is { } client && !s.IsGateway)
                Add(byClient, ClientKey(s), client, s.RttQueued);
        }
        var destinations = byDestination.ToDictionary(kv => kv.Key, kv => Median(kv.Value), StringComparer.OrdinalIgnoreCase);
        var clients = byClient.ToDictionary(kv => kv.Key, kv => Median(kv.Value), StringComparer.OrdinalIgnoreCase);
        return rows.Select(r => r with
        {
            Latency = availability,
            DestinationRoundTrip = destinations.GetValueOrDefault(r.DestinationIp),
            ClientRoundTrip = r.IsGateway ? null : clients.GetValueOrDefault(ClientKey(r)),
        }).ToList();

        static string ClientKey(LiveFlowRow r) => r.ClientMac.Length > 0 ? r.ClientMac : r.ClientIp;

        static void Add(Dictionary<string, List<(double, bool)>> into, string key, double ms, bool queued)
        {
            if (!into.TryGetValue(key, out var list)) into[key] = list = new();
            list.Add((ms, queued));
        }
    }

    /// <summary>The median of the fresh samples when there are enough of them, else of all; null for none.</summary>
    internal static RoundTripSummary? Median(IReadOnlyList<(double Ms, bool Queued)> samples)
    {
        if (samples.Count == 0) return null;
        var fresh = samples.Where(s => !s.Queued).Select(s => s.Ms).ToList();
        var use = fresh.Count >= MinFreshRoundTrips ? fresh : samples.Select(s => s.Ms).ToList();
        use.Sort();
        var mid = use.Count / 2;
        var median = use.Count % 2 == 1 ? use[mid] : (use[mid - 1] + use[mid]) / 2;
        return new RoundTripSummary(median, use.Count);
    }

    private string ResolverName(string ip)
    {
        if (_gatewayIps.Contains(ip)) return "Gateway";
        if (_macByIp.TryGetValue(ip, out var mac) && _clientsByMac.TryGetValue(mac, out var c)) return c.Name;
        return ip;
    }

    /// <summary>
    /// Parallel streams (one client, one destination address, port, and protocol, as a multi-connection
    /// download opens) become one row: rates, totals, and trend summed, the earliest start, and a stream
    /// count. A single flow passes through unchanged.
    /// </summary>
    /// <summary>Ports that carry many apps at once from one client: a sibling's name says nothing about the rest.</summary>
    private static readonly HashSet<int> SharedPorts = [80, 443, 53, 853, 123, 3478, 1900, 5353];

    /// <summary>
    /// Names that hold only for one far end (this install, an AP's agent, the Gateway's SQM monitor): a
    /// flow on the same port to another host is not that, so these never lead a sibling group.
    /// </summary>
    private static readonly HashSet<string> AddressBoundApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "Network Optimizer", "AP Agent", "Adaptive SQM",
    };

    /// <summary>
    /// Sibling streams: flows from one client on the same protocol and destination port, where some are
    /// named (an Ookla test's server by its speed* name) and the rest only fall back to the port or the
    /// owner (its other servers, no name seen). When every named sibling agrees, the rest take that name.
    /// Never on a shared port (443, 80, DNS...), where one client runs many apps at once.
    /// </summary>
    internal static List<LiveFlowRow> InheritSiblingApps(List<LiveFlowRow> rows)
    {
        Dictionary<(string, string, int), LiveFlowRow>? named = null;
        foreach (var g in rows.Where(r => !r.AppIsFallback && r.RemotePort > 0 && !SharedPorts.Contains(r.RemotePort)
                         && !AddressBoundApps.Contains(r.App))
                     .GroupBy(r => (r.ClientIp, r.Proto, r.RemotePort)))
        {
            var lead = g.First();
            if (g.All(r => r.App == lead.App)) (named ??= new())[g.Key] = lead;
        }
        if (named == null) return rows;
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (r.AppIsFallback && named.TryGetValue((r.ClientIp, r.Proto, r.RemotePort), out var lead))
                rows[i] = r with { App = lead.App, AppIconDomain = lead.AppIconDomain, AppIconClass = lead.AppIconClass, AppIsFallback = false };
        }
        return rows;
    }

    internal static List<LiveFlowRow> Bundle(IReadOnlyList<LiveFlowRow> rows)
    {
        var bundled = new List<LiveFlowRow>(rows.Count);
        foreach (var g in rows.GroupBy(r => (r.ClientIp, r.DestinationIp, r.RemotePort, r.Proto)))
        {
            var streams = g.ToList();
            var bundleKey = $"streams|{g.Key.ClientIp}|{g.Key.DestinationIp}|{g.Key.RemotePort}|{g.Key.Proto}";
            // One row identity whether it holds one stream or several: see LiveFlowRow.RowKey.
            if (streams.Count == 1)
            {
                bundled.Add(streams[0] with { RowKey = bundleKey });
                continue;
            }
            var lead = streams.OrderByDescending(r => r.DownBps + r.UpBps).First();
            var length = streams.Max(r => r.History.Count);
            // Trends line up at their newest point; a stream that started later has fewer points.
            var history = Enumerable.Range(0, length).Select(i => (
                Down: streams.Sum(r => r.History.Count - length + i is var j && j >= 0 ? r.History[j].Down : 0),
                Up: streams.Sum(r => r.History.Count - length + i is var j && j >= 0 ? r.History[j].Up : 0))).ToList();
            var starts = streams.Where(r => r.Started != null).ToList();
            var earliest = starts.OrderBy(r => r.Started).FirstOrDefault();
            bundled.Add(lead with
            {
                Key = bundleKey,
                RowKey = bundleKey,
                Streams = streams.Count,
                ClientPort = 0,
                DownBps = streams.Sum(r => r.DownBps),
                UpBps = streams.Sum(r => r.UpBps),
                TotalDownBytes = streams.Sum(r => r.TotalDownBytes),
                TotalUpBytes = streams.Sum(r => r.TotalUpBytes),
                TotalDownPackets = streams.Sum(r => r.TotalDownPackets),
                TotalUpPackets = streams.Sum(r => r.TotalUpPackets),
                RecentDownBytes = streams.Sum(r => r.RecentDownBytes),
                RecentUpBytes = streams.Sum(r => r.RecentUpBytes),
                Started = earliest?.Started,
                StartedIsUpperBound = earliest?.StartedIsUpperBound ?? false,
                History = history,
                // The streams' own round trips, not the lead's: one stream opened later or on a backlog.
                RemoteRttMs = Median(streams.Where(r => r.RemoteRttMs != null).Select(r => (r.RemoteRttMs!.Value, r.RttQueued)).ToList())?.MedianMs,
                ClientRttMs = Median(streams.Where(r => r.ClientRttMs != null).Select(r => (r.ClientRttMs!.Value, r.RttQueued)).ToList())?.MedianMs,
                RttQueued = streams.Any(r => r.RttQueued),
            });
        }
        return bundled;
    }

    /// <summary>Orders the Flows table by one column; ties fall back to download rate, then total bytes.</summary>
    internal static List<LiveFlowRow> SortFlows(List<LiveFlowRow> rows, LiveFlowSort sort, bool descending)
    {
        IOrderedEnumerable<LiveFlowRow> ordered = sort switch
        {
            LiveFlowSort.Upload => Order(rows, r => r.UpBps),
            LiveFlowSort.Total => Order(rows, r => r.TotalBytes),
            LiveFlowSort.RecentDown => Order(rows, r => r.RecentDownBytes),
            LiveFlowSort.RecentUp => Order(rows, r => r.RecentUpBytes),
            // Descending is newest first; an ended flow sorts by when it ended, as its label reads.
            LiveFlowSort.Started => Order(rows, r => (r.EndedAt ?? r.Started ?? DateTime.MinValue).Ticks),
            LiveFlowSort.Client => OrderText(rows, r => r.ClientName),
            LiveFlowSort.Destination => OrderText(rows, r => r.Destination),
            LiveFlowSort.App => OrderText(rows, r => r.App),
            LiveFlowSort.Route => OrderText(rows, r => r.Route),
            // By the value the column shows. A row with none sorts last either way: it was not measured, not fast.
            LiveFlowSort.RoundTrip => rows.OrderBy(r => r.RttShownMs == null)
                .ThenBy(r => descending ? -(r.RttShownMs ?? 0) : r.RttShownMs ?? 0),
            _ => Order(rows, r => r.DownBps),
        };
        return ordered.ThenByDescending(r => r.DownBps).ThenByDescending(r => r.TotalBytes).ToList();

        IOrderedEnumerable<LiveFlowRow> Order(IEnumerable<LiveFlowRow> src, Func<LiveFlowRow, double> key) =>
            descending ? src.OrderByDescending(key) : src.OrderBy(key);
        IOrderedEnumerable<LiveFlowRow> OrderText(IEnumerable<LiveFlowRow> src, Func<LiveFlowRow, string> key) =>
            descending ? src.OrderByDescending(key, StringComparer.OrdinalIgnoreCase) : src.OrderBy(key, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A lookup a blocker refused: NXDOMAIN, or the null-address answer Pi-hole, AdGuard Home, and
    /// most blocklists give instead (every A / AAAA answer 0.0.0.0 or ::).
    /// </summary>
    internal static bool IsBlocked(LiveDnsEvent e)
    {
        if (e.Rcode == "NXDOMAIN") return true;
        var addresses = e.Answers.Where(a => a.Type is "A" or "AAAA").ToList();
        return addresses.Count > 0 && addresses.All(a =>
            IPAddress.TryParse(a.Data, out var ip) && (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)));
    }

    /// <summary>A resolver outside the site: the client is not using the site's DNS.</summary>
    private bool IsBypassResolver(string ip) => !_gatewayIps.Contains(ip) && !IsSiteAddress(ip);

    /// <summary>A private address or a known site client: inside the site, whatever its range.</summary>
    private bool IsSiteAddress(string ip) =>
        _macByIp.ContainsKey(ip) || (IPAddress.TryParse(ip, out var addr) && !NetworkUtilities.IsPublicIpAddress(addr));

    /// <summary>
    /// A site address other clients send DNS to, or another address on the same switch port as one:
    /// a resolver on several VLANs (a macvlan Pi-hole) goes upstream from an address it never answers
    /// on, and no MAC ties the two together.
    /// </summary>
    private bool IsSiteResolver(string ip, string mac)
    {
        if (_siteResolvers.ContainsKey(ip)) return true;
        if (!_clientsByMac.TryGetValue(mac, out var self) || self.SwitchMac == null || self.SwitchPort == null) return false;
        foreach (var resolverIp in _siteResolvers.Keys)
        {
            if (_macByIp.TryGetValue(resolverIp, out var rMac) && _clientsByMac.TryGetValue(rMac, out var r)
                && string.Equals(r.SwitchMac, self.SwitchMac, StringComparison.OrdinalIgnoreCase) && r.SwitchPort == self.SwitchPort)
                return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- address owners

    /// <summary>Public remote addresses of active flows that have no owner looked up yet (at most <paramref name="max"/>).</summary>
    public IReadOnlyList<string> AddressesWithoutOwner(int max)
    {
        lock (_gate)
        {
            return _flows.Values.Select(s => s.Last.RemoteIp)
                .Where(ip => !_orgs.ContainsKey(ip) && !_macByIp.ContainsKey(ip)
                    && IPAddress.TryParse(ip, out var a) && NetworkUtilities.IsPublicIpAddress(a))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(max).ToList();
        }
    }

    /// <summary>
    /// Records who owns each address (the ASN's organization; null marks one with no answer), and the
    /// origin ASN where known, which tells an ISP-embedded CDN cache from the content owner's own network.
    /// </summary>
    public void SetOwners(IReadOnlyDictionary<string, string?> owners, IReadOnlyDictionary<string, int>? asns = null)
    {
        lock (_gate)
        {
            if (_orgs.Count > MaxNames)
            {
                _orgs.Clear();
                _asns.Clear();
            }
            foreach (var (ip, org) in owners) _orgs[ip] = org;
            if (asns != null)
                foreach (var (ip, asn) in asns) _asns[ip] = asn;
        }
    }

    private readonly Dictionary<string, int> _asns = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Public remote addresses of active flows with no DNS name, console domain, or PTR tried yet.</summary>
    /// <summary>
    /// Live client flows UniFi Network has not reported and our evaluation has not tried yet (at most
    /// <paramref name="max"/>, busiest first), as the connection the firewall saw: from the LAN end, unless the
    /// LAN end answers on a known service port from an ephemeral one outside (a port forward), which came in.
    /// A LAN-to-LAN flow does not say which end opened it, so it carries the reverse as well. Flows out a VPN
    /// client are left out: they leave through a VPN zone the address mapping does not place.
    /// </summary>
    public IReadOnlyList<((string, int, string, int, string) Key, LiveTrafficPolicyResolver.FlowQuery Query, LiveTrafficPolicyResolver.FlowQuery? Reverse)> FlowsToEvaluate(int max)
    {
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            foreach (var stale in _evaluated.Where(kv => now - kv.Value.At > EvaluatedKept).Select(kv => kv.Key).ToList())
                _evaluated.Remove(stale);
            var list = new List<((string, int, string, int, string), LiveTrafficPolicyResolver.FlowQuery, LiveTrafficPolicyResolver.FlowQuery?)>();
            foreach (var s in _flows.Values.OrderByDescending(s => s.DownBps + s.UpBps))
            {
                var f = s.Last;
                if (f.Gateway || _gatewayIps.Contains(f.ClientIp) || IsTunnel(f.WanIfname)) continue;
                var proto = (f.Proto ?? "").ToLowerInvariant();
                var key = (f.ClientIp, f.ClientPort, f.RemoteIp, f.RemotePort, proto);
                if (_uniFiFlows.ContainsKey(key) || _evaluated.ContainsKey(key)) continue;
                var mac = f.ClientMac.Length > 0 ? NormalizeMac(f.ClientMac) : _macByIp.GetValueOrDefault(f.ClientIp);
                var remoteMac = _macByIp.GetValueOrDefault(f.RemoteIp);
                // The name the client asked for (a PTR name is not one, so it is not used).
                var name = s.Dns?.Name;
                var outbound = new LiveTrafficPolicyResolver.FlowQuery(f.ClientIp, mac, f.ClientPort, f.RemoteIp, f.RemotePort, proto, name);
                var reverse = new LiveTrafficPolicyResolver.FlowQuery(f.RemoteIp, remoteMac, f.RemotePort, f.ClientIp, f.ClientPort, proto);
                var inbound = !f.Lan && f.RemotePort >= 1024 && NetworkUtilities.GetPortServiceName(f.ClientPort) != null
                    && NetworkUtilities.GetPortServiceName(f.RemotePort) == null;
                list.Add(f.Lan ? (key, outbound, reverse) : (key, inbound ? reverse : outbound, null));
                if (list.Count >= max) break;
            }
            return list;
        }
    }

    /// <summary>Records what our evaluation named for each flow; a null name marks one it could not decide.</summary>
    public void SetEvaluatedPolicies(IEnumerable<((string, int, string, int, string) Key, string? Name)> verdicts)
    {
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            foreach (var (key, name) in verdicts) _evaluated[key] = (name, now);
        }
    }

    public IReadOnlyList<string> AddressesWithoutPtr(int max)
    {
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            return _flows.Values.Where(s => s.Dns == null).Select(s => s.Last)
                .Where(f => !_ptr.ContainsKey(f.RemoteIp) && !_macByIp.ContainsKey(f.RemoteIp)
                    && SiteFor(f.RemoteIp) == null
                    && IPAddress.TryParse(f.RemoteIp, out var a) && NetworkUtilities.IsPublicIpAddress(a))
                .OrderByDescending(f => f.DownBytes + f.UpBytes)
                .Select(f => f.RemoteIp)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(max).ToList();
        }
    }

    /// <summary>Records PTR answers; null marks an address with none.</summary>
    public void SetPtrNames(IReadOnlyDictionary<string, string?> names)
    {
        lock (_gate)
        {
            if (_ptr.Count > MaxNames) _ptr.Clear();
            foreach (var (ip, name) in names) _ptr[ip] = name;
        }
    }

    /// <summary>True when the site address books are due a reload; marks them loading.</summary>
    public bool SiteAddressesDue(DateTime now)
    {
        lock (_gate)
        {
            if (now - _siteAddressesAt < SiteAddressesEvery) return false;
            _siteAddressesAt = now;
            return true;
        }
    }

    /// <summary>
    /// The public addresses each visible site has been seen at: single addresses and LAN IPv6 prefixes,
    /// keyed by the site's name.
    /// </summary>
    public void SetSiteAddresses(IEnumerable<(string Address, string Site)> addresses)
    {
        var exact = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var prefixes = new List<(string, string)>();
        foreach (var (address, site) in addresses)
        {
            if (address.Contains('/')) prefixes.Add((address, site));
            else exact.TryAdd(address, site);
        }
        lock (_gate)
        {
            _siteByAddress = exact;
            _siteByPrefix = prefixes;
        }
    }

    /// <summary>Trusted Sources' Extra Trusted Addresses: single addresses and CIDR ranges, IPv4 or IPv6.</summary>
    public void SetTrustedAddresses(IEnumerable<string> addresses)
    {
        var exact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prefixes = new List<string>();
        foreach (var address in addresses)
        {
            if (address.Contains('/')) prefixes.Add(address);
            else exact.Add(address);
        }
        lock (_gate)
        {
            _trustedAddresses = exact;
            _trustedPrefixes = prefixes;
        }
    }

    private HashSet<string> _trustedAddresses = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _trustedPrefixes = new();

    private bool IsTrusted(string ip) =>
        _trustedAddresses.Contains(ip) || _trustedPrefixes.Any(p => NetworkUtilities.IsIpInSubnet(ip, p));

    /// <summary>The subnets of the site's own Networks (UniFi network configs), IPv4 and IPv6.</summary>
    public void SetSiteNetworks(IEnumerable<string> subnets)
    {
        var list = subnets.Where(s => !string.IsNullOrWhiteSpace(s) && s.Contains('/')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        lock (_gate) _siteSubnets = list;
    }

    /// <summary>The site's Networks by subnet, naming the Network of a LAN address no client record names (a UniFi device, an unlisted host).</summary>
    public void SetNetworkNames(IReadOnlyCollection<(string Subnet, string Name)> networks)
    {
        lock (_gate) _networkNames = networks.Where(n => n.Subnet.Contains('/')).ToList();
    }

    private IReadOnlyList<(string Subnet, string Name)> _networkNames = [];

    private string? NetworkFor(string ip)
    {
        foreach (var (subnet, name) in _networkNames)
            if (NetworkUtilities.IsIpInSubnet(ip, subnet)) return name;
        return null;
    }

    /// <summary>
    /// The site's networks with their purpose, for naming a client UniFi Network does not list: a
    /// remote-user VPN, Tailscale, or Teleport client, classified as Client Performance does.
    /// </summary>
    public void SetNetworkPurposes(IReadOnlyCollection<(string? IpSubnet, string? Purpose)> networks)
    {
        lock (_gate) _networkPurposes = networks;
    }

    private IReadOnlyCollection<(string? IpSubnet, string? Purpose)>? _networkPurposes;

    /// <summary>
    /// Tunnel ifname to the site's VPN Client network name ("wgclt1" to its WireGuard client), from the
    /// network config. Without it a tunnel is named only once a Console flow record for it matches.
    /// </summary>
    public void SetTunnelNames(IReadOnlyDictionary<string, string> namesByIfname)
    {
        lock (_gate) _tunnelNames = new Dictionary<string, string>(namesByIfname, StringComparer.OrdinalIgnoreCase);
    }

    private Dictionary<string, string> _tunnelNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// "VPN Client" (inside a remote-user VPN network) or "Tailscale" for a VPN-sourced address; null for
    /// anything else. No Teleport guess: a site-to-site peer's clients would read as Teleport here.
    /// </summary>
    private string? VpnKind(string ip) => NetworkPathAnalyzer.ClassifyVpnClient(ip, _networkPurposes, teleportByElimination: false,
        tailnetPeer: _tailnet.IsPeer) switch
    {
        HopType.Tailscale => "Tailscale",
        HopType.Vpn => "VPN Client",
        _ => null,
    };

    /// <summary>
    /// A lookup answered only with addresses on the site's Networks, or one with no address answer for a name
    /// that resolved to the site within the hour (a LAN-only name has an A record and no AAAA). A refused
    /// lookup is not local.
    /// </summary>
    private bool IsLocalLookup(LiveDnsEvent e, DateTime at)
    {
        var subnets = _siteSubnets;
        if (subnets.Count == 0 || IsBlocked(e)) return false;
        var addresses = e.Answers.Where(a => a.Type is "A" or "AAAA").Select(a => a.Data).ToList();
        if (addresses.Count == 0)
            return _localNames.TryGetValue(e.Name, out var seen) && at - seen < LocalNameKept;
        if (!addresses.All(ip => subnets.Any(s => NetworkUtilities.IsIpInSubnet(ip, s)))) return false;
        if (!_localNames.TryGetValue(e.Name, out var last) || last < at) _localNames[e.Name] = at;
        return true;
    }

    /// <summary>The site a public address belongs to, or null.</summary>
    private string? SiteFor(string ip)
    {
        if (_siteByAddress.TryGetValue(ip, out var site)) return site;
        foreach (var (prefix, name) in _siteByPrefix)
            if (NetworkUtilities.IsIpInSubnet(ip, prefix)) return name;
        return null;
    }
}
