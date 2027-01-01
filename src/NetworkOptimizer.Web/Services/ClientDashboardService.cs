using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NetworkOptimizer.Storage.Helpers;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Models;
using NetworkOptimizer.Web.Services.ApAgent;
using NetworkOptimizer.Web.Services.Ssh;
using NetworkOptimizer.WiFi;
using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Service for the Client Dashboard - identifies clients, polls signal quality,
/// manages signal logs, and provides history data.
/// Scoped per site: the injected UniFiConnectionService and ClientSpeedTestService forward to
/// (or are resolved for) the current site, and all signal/speed history reads and writes go
/// through that site's own database.
/// </summary>
public class ClientDashboardService
{
    private readonly ILogger<ClientDashboardService> _logger;
    private readonly NetworkOptimizer.Storage.Services.SiteDbContextFactory _siteDbFactory;
    private readonly SiteContextService _siteContext;
    private readonly UniFiConnectionService _connectionService;
    private readonly INetworkPathAnalyzer _pathAnalyzer;
    private readonly ClientSpeedTestService _speedTestService;
    private readonly IConfiguration _configuration;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly WiredPortPresence.IWiredPortPresenceService? _portPresence;
    private readonly GatewayNeighborTable _neighborTable;
    private readonly IDisplayTimeZone? _displayTime;
    private readonly Tailscale.TailscaleDirectoryRegistry? _tailscale;

    // For an IPv6 source, the IPv4 address UniFi Network lists the device under. WiFiman is
    // looked up by that address, including on the 1-second poll, which has no identity to read.
    private readonly ConcurrentDictionary<string, string> _consoleIpFor = new();

    // Track last trace hash per client MAC to detect changes
    private readonly ConcurrentDictionary<string, string> _lastTraceHashes = new();
    private bool _traceHashesSeeded;

    // Cleanup tracking
    private DateTime _lastCleanup = DateTime.MinValue;

    // Cache offline identities to avoid hitting the history API every poll
    private readonly ConcurrentDictionary<string, ClientIdentity> _offlineIdentityCache = new();
    // The ClientDisplayNameCache generation the offline identities were named under; a rename moves it.
    private long _namesGeneration;

    // Cache IP->MAC mapping after first identification so subsequent polls use GetClientAsync(mac)
    private readonly ConcurrentDictionary<string, string> _ipToMacCache = new();

    // Which interfaces carry a device's console port number, resolved once per watched port.
    private readonly ConcurrentDictionary<(string Mac, int Port), List<string>> _portIfNames = new();
    private readonly ConcurrentDictionary<(string Mac, int Port), int?> _portLinkSpeeds = new();

    // AP Agent live polling. Optional accelerator: absent on every site without AP Agents, and the
    // WiFiman and stat/sta paths below are untouched and remain what everything falls back to.
    private readonly ApAgentClientLiveService? _apAgentLive;
    private readonly ApAgentTelemetryRegistry? _apAgentTelemetry;
    private readonly MonitoringLiveStatsRegistry _liveStats;

    /// <summary>Roam-follow state per client. One page follows one client, so the cap is a guard.</summary>
    private const int MaxTrackedFollowers = 8;
    private readonly Dictionary<string, ApAgentRoamFollower> _followers = new(StringComparer.OrdinalIgnoreCase);

    // Where each client was last known to be, so a roam is recognized as a change of access point.
    private readonly ConcurrentDictionary<string, string> _lastApMacByClient = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public ClientDashboardService(
        ILogger<ClientDashboardService> logger,
        NetworkOptimizer.Storage.Services.SiteDbContextFactory siteDbFactory,
        UniFiConnectionService connectionService,
        SpeedTestServiceRegistry speedTestRegistry,
        IConfiguration configuration,
        IServiceScopeFactory scopeFactory,
        SiteContextService siteContext,
        MonitoringLiveStatsRegistry liveStats,
        GatewayNeighborTable neighborTable,
        ApAgentClientLiveService? apAgentLive = null,
        ApAgentTelemetryRegistry? apAgentTelemetry = null,
        Microsoft.Extensions.Caching.Memory.IMemoryCache? cache = null,
        WiredPortPresence.IWiredPortPresenceService? portPresence = null,
        IDisplayTimeZone? displayTime = null,
        Tailscale.TailscaleDirectoryRegistry? tailscale = null)
    {
        _tailscale = tailscale;
        _logger = logger;
        _displayTime = displayTime;
        _cache = cache;
        _portPresence = portPresence;
        _siteDbFactory = siteDbFactory;
        _siteContext = siteContext;
        _liveStats = liveStats;
        _connectionService = connectionService;
        // The path analyzer must be this site's, not the main-pinned singleton, so L2 traces
        // resolve against the current site's topology.
        var siteServices = speedTestRegistry.GetFor(_siteContext.Slug);
        _pathAnalyzer = siteServices.PathAnalyzer;
        _speedTestService = siteServices.ClientSpeedTest;
        _configuration = configuration;
        _scopeFactory = scopeFactory;
        _apAgentLive = apAgentLive;
        _apAgentTelemetry = apAgentTelemetry;
        _neighborTable = neighborTable;
    }

    /// <summary>Context for the database holding this instance's site data.</summary>
    private NetworkOptimizerDbContext CreateSiteDb() => _siteDbFactory.CreateForSite(_siteContext.Slug, _siteContext.IsDefault);

    /// <summary>
    /// A device choice for the Client Performance page's manual picker. <paramref name="Vpn"/> is set for a client that
    /// arrives over a tunnel, which has no MAC and is neither wired nor on Wi-Fi; <paramref name="VpnProtocol"/> names
    /// the protocol of a VPN server client, as UniFi writes it, when it is known.
    /// </summary>
    public sealed record SelectableClient(string Ip, string Name, bool IsWired, string? Mac = null, bool IsOnline = true, HopType? Vpn = null,
        string? VpnProtocol = null);

    /// <summary>
    /// This site's online clients as picker choices for the Client Performance page. Used on
    /// managed (non-default) sites when the viewer's LAN address can't be discovered - the
    /// browser reaches this central server over the WAN, and the on-site agent's whoami probe
    /// may be unavailable (agent offline, or its certificate untrusted by the browser).
    /// <paramref name="everyClient"/> is All Clients' list, one entry per client; <paramref name="offlineHours"/> is
    /// how far back it takes departed clients, 0 for as far as the console remembers.
    /// </summary>
    public async Task<List<SelectableClient>> GetSelectableClientsAsync(bool everyClient = false, int offlineHours = 48)
    {
        if (!_connectionService.IsConnected || _connectionService.Client == null)
            return new List<SelectableClient>();
        try
        {
            var online = await GetOnlineSelectableAsync();
            if (everyClient) online.AddRange(await GetOnlineVpnAsync() ?? []);

            // Two days of departed clients too, so a device that dropped yesterday is still pickable.
            // Not Client Stats' thirty days: in a picker that is noise. All Clients has its own time slider.
            var seen = new HashSet<string>(online.Select(c => ListKey(c.Ip, c.Mac, everyClient)), StringComparer.OrdinalIgnoreCase);
            try
            {
                var history = await _connectionService.Client.GetClientHistoryAsync(withinHours: offlineHours == 0 ? AllHistoryHours : offlineHours);
                var byPort = await PresentByPortMacsAsync();
                foreach (var h in history ?? new List<UniFiClientDetailResponse>())
                {
                    if (string.IsNullOrEmpty(h.BestIp) || !seen.Add(ListKey(h.BestIp, h.Mac, everyClient))) continue;
                    online.Add(new SelectableClient(
                        h.BestIp!,
                        ClientNames.For(h) ?? h.BestIp!,
                        h.IsWired,
                        h.Mac,
                        IsOnline: h.Mac != null && byPort.Contains(h.Mac),
                        Vpn: VpnKind(h),
                        VpnProtocol: VpnProtocolName(h)));
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Client history unavailable for the picker; showing connected clients only");
            }
            // Only here, never in the refresh: a peer in hand stays listed as offline, like any departed client.
            if (everyClient) await AddWireGuardPeersAsync(online);
            if (everyClient) await AddTailscaleAsync(online);

            return SortSelectable(online);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to load selectable clients for the device picker");
            return new List<SelectableClient>();
        }
    }

    /// <summary>
    /// Re-reads the connected clients and merges them over a list already in hand, so an open
    /// picker's online dots keep up with the network. The history is deliberately not
    /// re-fetched: the departed clients it supplies are already in <paramref name="known"/>, and
    /// this runs on a timer for as long as the page is open. Returns <paramref name="known"/>
    /// unchanged when the console has nothing to say, rather than emptying the list under the user.
    /// </summary>
    public async Task<List<SelectableClient>> RefreshSelectableClientsAsync(IReadOnlyList<SelectableClient> known, bool everyClient = false)
    {
        var fallback = known.ToList();
        if (!_connectionService.IsConnected || _connectionService.Client == null)
            return fallback;
        try
        {
            var online = await GetOnlineSelectableAsync();
            if (online.Count == 0)
                return fallback;

            var vpn = everyClient ? await GetOnlineVpnAsync() : null;
            online.AddRange(vpn ?? []);

            var seen = new HashSet<string>(online.Select(c => ListKey(c.Ip, c.Mac, everyClient)), StringComparer.OrdinalIgnoreCase);
            var byPort = await PresentByPortMacsAsync();
            // Tailscale devices come from the tailnet each time, so one removed there leaves the list.
            foreach (var k in known.Where(k => k.Vpn != HopType.Tailscale))
            {
                if (!seen.Add(ListKey(k.Ip, k.Mac, everyClient))) continue;
                // A failed VPN read says nothing about who left.
                var keep = everyClient && k.Vpn != null && vpn == null;
                online.Add(keep ? k : k with { IsOnline = k.Mac != null && byPort.Contains(k.Mac) });
            }
            if (everyClient) await AddTailscaleAsync(online);

            return SortSelectable(online);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not refresh the device picker's client list");
            return fallback;
        }
    }

    /// <summary>Ten years: older than any console's client history, which has no way to ask for all of it.</summary>
    private const int AllHistoryHours = 87_600;

    /// <summary>
    /// What makes two entries the same choice. A picker chooses an address; All Clients lists clients, where an
    /// address since leased to another client must not hide the one that had it.
    /// </summary>
    internal static string ListKey(string ip, string? mac, bool everyClient) =>
        everyClient && !string.IsNullOrEmpty(mac) ? mac : ip;

    /// <summary>
    /// The console drops a wired client while its port stays up. Its own last placement plus the
    /// live link says the client is there, so it is online. True when the identity was marked so.
    /// </summary>
    private async Task<bool> TryVouchByPortAsync(ClientIdentity identity, string clientIp)
    {
        if (_portPresence == null || !identity.IsWired || string.IsNullOrEmpty(identity.Mac)) return false;
        WiredPortPresence.WiredPortPresence? present;
        try { present = await _portPresence.ResolveAsync(identity.Mac); }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Wired port presence unavailable for {Mac}", identity.Mac);
            return false;
        }
        if (present == null) return false;
        identity.IsOffline = false;
        identity.SwitchMac = present.SwitchMac;
        identity.SwitchPort = present.Port;
        _ipToMacCache[clientIp] = identity.Mac;
        await EnrichWithSwitchNameAsync(identity);
        return true;
    }

    /// <summary>Puts a wired client the console lists on a port it only passes through back on its own switch.</summary>
    private async Task CorrectPassThroughPortAsync(ClientIdentity identity)
    {
        if (_portPresence == null || !identity.IsWired || string.IsNullOrEmpty(identity.SwitchMac)
            || identity.SwitchPort is not int port) return;
        try
        {
            if (await _portPresence.ResolveOwnPortAsync(identity.Mac, identity.SwitchMac, port) is not { } own) return;
            identity.SwitchMac = own.SwitchMac;
            identity.SwitchPort = own.Port;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Own port unavailable for {Mac}; the console's stands", identity.Mac);
        }
    }

    /// <summary>Listed wired clients whose port is down by the switch's own sample; empty where nothing monitors.</summary>
    private async Task<IReadOnlySet<string>> LinkDownMacsAsync()
    {
        if (_portPresence == null) return new HashSet<string>();
        try { return await _portPresence.ListLinkDownAsync(); }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Wired port link state unavailable");
            return new HashSet<string>();
        }
    }

    /// <summary>Wired clients the console does not list but whose port link says are online; empty where nothing vouches.</summary>
    private async Task<HashSet<string>> PresentByPortMacsAsync()
    {
        var macs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_portPresence == null) return macs;
        try
        {
            foreach (var p in await _portPresence.ListAsync()) macs.Add(p.ClientMac);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Wired port presence unavailable for the picker");
        }
        return macs;
    }

    /// <summary>This site's currently connected clients, as picker choices.</summary>
    private async Task<List<SelectableClient>> GetOnlineSelectableAsync()
    {
        var clients = await _connectionService.Client!.GetClientsAsync();
        // Overlay UniFi's friendly display name (v2 active-clients, cached 5 min) so the
        // picker matches the name shown on the page and in Client Stats.
        var displayNames = await ClientDisplayNameCache.GetAsync(_connectionService.Client);
        var linkDown = await LinkDownMacsAsync();
        return (clients ?? new List<UniFiClientResponse>())
            .Where(c => !string.IsNullOrEmpty(c.BestIp))
            .Select(c => new SelectableClient(
                c.BestIp!,
                ClientNames.Choose(displayNames.GetValueOrDefault(c.Mac.ToLowerInvariant()), c.Name,
                    c.UnifiDeviceInfoFromUcore?.Name, c.Hostname, c.IsUniFiDevice) ?? c.BestIp!,
                c.IsWired,
                c.Mac,
                IsOnline: !(c.IsWired && linkDown.Contains(c.Mac))))
            .ToList();
    }

    /// <summary>
    /// Teleport and VPN server clients connected now; null when they could not be read. Both lists on purpose:
    /// clients/active has Teleport, and VPN clients before Network 11, which moved those to vpn/users.
    /// Never through <see cref="ClientDisplayNameCache"/>: it keeps only clients with a MAC, and these have none.
    /// </summary>
    private async Task<List<SelectableClient>?> GetOnlineVpnAsync()
    {
        try
        {
            var active = await _connectionService.Client!.GetActiveClientsAsync() ?? [];
            if (await _connectionService.Client.GetVpnUsersAsync() is not { } vpnUsers) return null;
            return active.Concat(vpnUsers)
                .Where(c => VpnKind(c) != null && !string.IsNullOrEmpty(c.BestIp)
                    && !string.Equals(c.Status, "offline", StringComparison.OrdinalIgnoreCase))
                .Select(c => new SelectableClient(c.BestIp!, ClientNames.For(c) ?? c.BestIp!, IsWired: false, Vpn: VpnKind(c), VpnProtocol: VpnProtocolName(c)))
                .DistinctBy(c => c.Ip)
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Active VPN clients unavailable for All Clients");
            return null;
        }
    }

    [NetworkOptimizer.Core.VendorSpecific("UniFi", "v2 clients/active, clients/history, and vpn/users: type TELEPORT, and VPN for a VPN server's clients; neither has a mac")]
    private static HopType? VpnKind(UniFiClientDetailResponse client) => client.Type?.ToUpperInvariant() switch
    {
        "TELEPORT" => HopType.Teleport,
        "VPN" => HopType.Vpn,
        _ => null,
    };

    [NetworkOptimizer.Core.VendorSpecific("UniFi", "vpn_type of a VPN server's client")]
    private static string? VpnProtocolName(UniFiClientDetailResponse client) => client.VpnType?.ToLowerInvariant() switch
    {
        "wireguard-server" => "WireGuard",
        "openvpn-server" => "OpenVPN",
        "l2tp-server" => "L2TP",
        "pptp-server" => "PPTP",
        _ => null,
    };

    /// <summary>
    /// Adds the WireGuard servers' clients that are not connected, whatever the time range: the console does not say
    /// when one was last on. The other VPN servers' clients are user accounts, with no address of their own to list.
    /// </summary>
    [NetworkOptimizer.Core.VendorSpecific("UniFi", "networkconf vpn_type wireguard-server, and v2 wireguard/{network}/users")]
    private async Task AddWireGuardPeersAsync(List<SelectableClient> clients)
    {
        try
        {
            var listed = clients.Select(c => c.Ip).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var servers = (await _connectionService.Client!.GetNetworkConfigsAsync()).Where(n => n.VpnType == "wireguard-server");
            foreach (var server in servers)
                foreach (var peer in await _connectionService.Client.GetWireGuardPeersAsync(server.Id))
                    if (peer.InterfaceIp?.Split('/')[0] is { Length: > 0 } ip && listed.Add(ip))
                        clients.Add(new SelectableClient(ip, string.IsNullOrWhiteSpace(peer.Name) ? ip : peer.Name, IsWired: false,
                            IsOnline: false, Vpn: HopType.Vpn, VpnProtocol: "WireGuard"));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WireGuard clients unavailable for All Clients; showing the connected ones only");
        }
    }

    private async Task AddTailscaleAsync(List<SelectableClient> clients)
    {
        if (_tailscale == null) return;
        try { AddTailscale(clients, (await _tailscale.GetReadyAsync(_siteContext.Slug)).Clients); }
        catch (Exception ex) { _logger.LogDebug(ex, "Tailscale devices unavailable for All Clients"); }
    }

    /// <summary>Adds the tailnet's client devices, as the client selector lists them: offline ones too, and none whose address is listed.</summary>
    internal static void AddTailscale(List<SelectableClient> clients, IEnumerable<Tailscale.TailnetPeer> peers)
    {
        var listed = clients.Select(c => c.Ip).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var peer in peers)
            if (peer.ListedAddress is { } ip && listed.Add(ip))
                clients.Add(new SelectableClient(ip, peer.Name, IsWired: false, IsOnline: peer.Online ?? false, Vpn: HopType.Tailscale));
    }

    /// <summary>
    /// Wireless first: the page is about Wi-Fi performance, so those are what a viewer came to
    /// pick. Connected before departed within each group, then alphabetical.
    /// </summary>
    private static List<SelectableClient> SortSelectable(List<SelectableClient> clients) =>
        clients
            .OrderBy(c => c.IsWired)
            .ThenByDescending(c => c.IsOnline)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Identify a client by its IP address using UniFi controller data.
    /// After first identification, uses the single-client endpoint (stat/sta/{mac})
    /// instead of fetching all clients. Falls back to client history for offline devices.
    /// </summary>
    /// <param name="pinnedMac">The client a <c>?mac=</c> link opened. When the address now belongs to another
    /// client (an old lease reassigned), the pinned client answers by its MAC instead.</param>
    public async Task<ClientIdentity?> IdentifyClientAsync(string clientIp, string? pinnedMac = null)
    {
        var identity = await IdentifyListedClientAsync(clientIp);
        if (!string.IsNullOrEmpty(pinnedMac) && !MacEquals(identity?.Mac, pinnedMac))
            identity = await IdentifyClientByMacAsync(pinnedMac, clientIp);
        // A LAN host that is the tailnet's exit node or subnet router says so beside its name.
        if (identity != null && _tailscale != null)
            identity.TailnetRouterBadge = _tailscale.Get(_siteContext.Slug).RouterAtLanAddress(identity.Ip)?.RouterBadge;
        return identity;
    }

    private async Task<ClientIdentity?> IdentifyListedClientAsync(string clientIp)
    {
        if (!_connectionService.IsConnected || _connectionService.Client == null)
            return null;

        // Normalize mapped IPv4 and equivalent IPv6 spellings before matching or caching.
        // A request's textual spelling is not a separate address or a separate cache entry.
        if (!TryParseClientIp(clientIp, out var requestedAddress))
            return null;
        clientIp = requestedAddress!.ToString();

        var namesGeneration = ClientDisplayNameCache.Generation(_connectionService.Client);
        if (Interlocked.Exchange(ref _namesGeneration, namesGeneration) != namesGeneration)
        {
            _offlineIdentityCache.Clear();
            _offlineByMacCache.Clear();
        }

        try
        {
            // Only a current stat/sta address can validate the fast-path cache. Historical
            // addresses must compete with the live lists again after DHCP reassignment.
            if (_ipToMacCache.TryGetValue(clientIp, out var knownMac))
            {
                var knownClient = await _connectionService.Client.GetClientAsync(knownMac);
                if (knownClient != null && IpEquals(knownClient.Ip, clientIp))
                    return await IdentifyLegacyClientAsync(knownClient, clientIp);
                _ipToMacCache.TryRemove(clientIp, out _);
            }

            var clients = await _connectionService.Client.GetClientsAsync();
            var client = clients.FirstOrDefault(c => IpEquals(c.Ip, clientIp));
            if (client != null)
                return await IdentifyLegacyClientAsync(client, clientIp);

            // Preserve the AP's measured answer before consulting older console fallbacks.
            var fromAgent = await IdentifyFromApAgentAsync(clientIp);
            if (fromAgent != null)
                return fromAgent;

            List<UniFiClientDetailResponse> activeDetails;
            try
            {
                activeDetails = await _connectionService.Client.GetActiveClientsAsync() ?? new();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Active client details unavailable while identifying {Ip}", clientIp);
                activeDetails = new();
            }
            activeDetails = activeDetails.Where(c => !string.IsNullOrWhiteSpace(c.Mac)
                && !string.Equals(c.Status, "offline", StringComparison.OrdinalIgnoreCase)).ToList();

            // A current v2 address beats a last_ip/fixed_ip (or history) belonging to a different
            // device. A conflicting current stat/sta address still takes precedence for that MAC.
            var activeDetail = activeDetails.FirstOrDefault(c => IpEquals(c.Ip, clientIp)
                && !HasConflictingCurrentIp(c.Mac, clientIp, clients, Array.Empty<UniFiClientDetailResponse>()));
            if (activeDetail == null)
            {
                var activeLookup = activeDetails
                    .Where(c => FirstUsableIp(c.Ip, c.LastIp, c.FixedIp) != null)
                    .GroupBy(c => c.Mac, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => FirstUsableIp(g.First().Ip, g.First().LastIp, g.First().FixedIp)!,
                        StringComparer.OrdinalIgnoreCase);
                client = clients.FirstOrDefault(c => ClientMatchesIp(c, clientIp, activeLookup));
                if (client != null)
                {
                    var detail = activeDetails.FirstOrDefault(c => MacEquals(c.Mac, client.Mac));
                    return await IdentifyLegacyClientAsync(client, clientIp, detail?.DisplayName);
                }
                activeDetail = activeDetails.FirstOrDefault(c => ClientDetailMatchesIp(c, clientIp)
                    && !HasConflictingCurrentIp(c.Mac, clientIp, clients, Array.Empty<UniFiClientDetailResponse>()));
            }

            if (activeDetail == null && activeDetails.Count > 0)
            {
                var clientMac = await _neighborTable.ResolveMacAsync(clientIp);
                if (clientMac != null)
                    activeDetail = activeDetails.FirstOrDefault(c => MacEquals(c.Mac, clientMac));
            }

            if (activeDetail != null)
            {
                // Retain signal, AP and switch placement from stat/sta even when its IP was absent.
                client = clients.FirstOrDefault(c => MacEquals(c.Mac, activeDetail.Mac));
                if (client != null)
                    return await IdentifyLegacyClientAsync(client, clientIp, activeDetail.DisplayName);
                return await EnrichIdentifiedClientAsync(MapClientDetailToIdentity(activeDetail, clientIp), clientIp, activeDetail.Ip);
            }

            // Do not resurrect an old identity when either live source places that MAC elsewhere.
            if (_offlineIdentityCache.TryGetValue(clientIp, out var oldIdentity)
                && HasConflictingCurrentIp(oldIdentity.Mac, clientIp, clients, activeDetails))
                _offlineIdentityCache.TryRemove(clientIp, out _);

            // Device not in active list - check offline cache
            if (_offlineIdentityCache.TryGetValue(clientIp, out var cached))
            {
                if (cached.IsOffline) await TryVouchByPortAsync(cached, clientIp);
                return cached;
            }

            // Try client history API (includes offline devices)
            var historyClients = await _connectionService.Client.GetClientHistoryAsync(withinHours: 720) ?? new();
            var histClient = historyClients.FirstOrDefault(c =>
                ClientDetailMatchesIp(c, clientIp)
                && !HasConflictingCurrentIp(c.Mac, clientIp, clients, activeDetails));

            if (histClient != null)
            {
                client = clients.FirstOrDefault(c => MacEquals(c.Mac, histClient.Mac));
                if (client != null)
                    return await IdentifyLegacyClientAsync(client, clientIp, histClient.DisplayName);

                var offlineIdentity = new ClientIdentity
                {
                    Mac = histClient.Mac,
                    Name = ClientNames.For(histClient, hostnameFallback: false),
                    Hostname = histClient.Hostname,
                    Ip = clientIp,
                    FixedIp = histClient.UseFixedIp && !string.IsNullOrEmpty(histClient.FixedIp) ? histClient.FixedIp : null,
                    IsWired = histClient.IsWired,
                    Oui = histClient.Oui,
                    IsOffline = true
                };

                if (offlineIdentity.IsWired && !string.IsNullOrEmpty(offlineIdentity.Mac))
                {
                    if (await TryVouchByPortAsync(offlineIdentity, clientIp))
                        return offlineIdentity;

                    // The history list carries no switch or port, and a wired client's LAN usage
                    // is its port's counters: without the port, Data Usage reads zero for a client
                    // that was busy all day. Its own port-tagged samples say where it sat.
                    var port = await LastKnownPortAsync(offlineIdentity.Mac);
                    if (port is { } known)
                    {
                        offlineIdentity.SwitchMac = known.DeviceMac;
                        offlineIdentity.SwitchPort = known.Port;
                    }
                }

                _offlineIdentityCache[clientIp] = offlineIdentity;
                _logger.LogDebug("Identified offline client {Ip} as {Name} ({Mac})",
                    clientIp, offlineIdentity.DisplayName, offlineIdentity.Mac);
                return offlineIdentity;
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to identify client {Ip}", clientIp);
            return null;
        }
    }

    // LAN Health's and the LAN map's lookback, so every client they link opens here.
    private const int MacLookbackHours = 2160;

    // Offline identities found by MAC, kept apart from the address-keyed cache: their last address may be
    // another client's now, and must never answer an address lookup.
    private readonly ConcurrentDictionary<string, ClientIdentity> _offlineByMacCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The client with this MAC, online or not: what a <c>?mac=</c> link opens. A listed client answers with
    /// its current address; one the console no longer lists answers from client history as offline, with its
    /// last address, and comes back online when its port vouches for it. Null when nothing knows the MAC.
    /// </summary>
    /// <param name="clientIp">The address the page holds, used only when the client has none of its own.</param>
    public async Task<ClientIdentity?> IdentifyClientByMacAsync(string mac, string? clientIp = null)
    {
        if (!_connectionService.IsConnected || _connectionService.Client == null || string.IsNullOrWhiteSpace(mac))
            return null;
        mac = mac.Trim().ToLowerInvariant().Replace('-', ':');
        try
        {
            var clients = await _connectionService.Client.GetClientsAsync() ?? new List<UniFiClientResponse>();
            var listed = clients.FirstOrDefault(c => MacEquals(c.Mac, mac));
            if (listed != null)
            {
                _offlineByMacCache.TryRemove(mac, out _);
                // Its last or fixed address counts only while no other listed client holds it: otherwise WiFiman,
                // the live poll and the path trace would all read that other client.
                var listedIp = TryNormalizeIp(listed.Ip)
                    ?? (TryNormalizeIp(listed.BestIp) is { } last
                        && !clients.Any(c => !MacEquals(c.Mac, mac) && IpEquals(c.Ip, last)) ? last : null);
                if (listedIp != null)
                    return await IdentifyLegacyClientAsync(listed, listedIp);
                var addressless = MapClientToIdentity(listed);
                addressless.Ip = "";
                await CorrectPassThroughPortAsync(addressless);
                return addressless;
            }

            if (_offlineByMacCache.TryGetValue(mac, out var cached))
            {
                if (cached.IsOffline && cached.Ip is { Length: > 0 } cachedIp) await TryVouchByPortAsync(cached, cachedIp);
                return cached;
            }

            var history = await _connectionService.Client.GetClientHistoryAsync(withinHours: MacLookbackHours) ?? new();
            var hist = history.FirstOrDefault(c => MacEquals(c.Mac, mac));
            if (hist == null) return null;

            var identity = new ClientIdentity
            {
                Mac = mac,
                Name = ClientNames.For(hist, hostnameFallback: false),
                Hostname = hist.Hostname,
                Ip = TryNormalizeIp(hist.BestIp ?? clientIp) ?? "",
                FixedIp = hist.UseFixedIp && !string.IsNullOrEmpty(hist.FixedIp) ? hist.FixedIp : null,
                IsWired = hist.IsWired,
                Oui = hist.Oui,
                IsOffline = true,
            };
            if (identity.IsWired)
            {
                if (identity.Ip.Length > 0 && await TryVouchByPortAsync(identity, identity.Ip))
                    return identity;
                if (await LastKnownPortAsync(mac) is { } port)
                {
                    identity.SwitchMac = port.DeviceMac;
                    identity.SwitchPort = port.Port;
                }
            }
            _offlineByMacCache[mac] = identity;
            _logger.LogDebug("Identified offline client {Mac} as {Name} by its MAC", mac, identity.DisplayName);
            return identity;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to identify client {Mac}", mac);
            return null;
        }
    }

    private static string? TryNormalizeIp(string? ip) =>
        TryParseClientIp(ip, out var address) ? address!.ToString() : null;

    private async Task<ClientIdentity> IdentifyLegacyClientAsync(
        UniFiClientResponse client, string requestedIp, string? displayName = null)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            try
            {
                var names = await ClientDisplayNameCache.GetAsync(_connectionService.Client!);
                names.TryGetValue(client.Mac, out displayName);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Client display name unavailable for {Mac}", client.Mac);
            }
        }
        return await EnrichIdentifiedClientAsync(MapClientToIdentity(client, displayName), requestedIp, client.Ip);
    }

    /// <param name="consoleIp">The address UniFi Network lists the client under. Used for WiFiman
    /// when <paramref name="clientIp"/> is IPv6, since WiFiman knows the client by that address.</param>
    private async Task<ClientIdentity> EnrichIdentifiedClientAsync(ClientIdentity identity, string clientIp, string? consoleIp = null)
    {
        identity.Ip = clientIp;
        _offlineIdentityCache.TryRemove(clientIp, out _);
        _ipToMacCache[clientIp] = identity.Mac;

        var wifiManIp = WiFiManIpFor(clientIp, consoleIp);
        if (wifiManIp != clientIp)
            _consoleIpFor[clientIp] = wifiManIp;

        await CorrectPassThroughPortAsync(identity);

        // The console keeps a wired client listed for minutes after its link drops. The
        // switch's own sample says the port is down, and a down port has nobody on it.
        if (identity.IsWired && (await LinkDownMacsAsync()).Contains(identity.Mac))
        {
            identity.IsOffline = true;
            _offlineIdentityCache[clientIp] = identity;
            return identity;
        }

        // The access point's own agent first: it measured the client rather than reporting on it.
        await OverlayApAgentDataAsync(identity);

        // WiFiman only when no agent answered, never as well: each call makes UniFi Network pull fast
        // informs from the client's access point, and every field it carries the agent already wrote.
        if (!identity.HasApAgentData)
            await OverlayWiFiManDataAsync(identity, wifiManIp);

        // The AP is read off the identity, not the console record, so a client the agent
        // followed through a roam is enriched from where it is now.
        await EnrichWithApInfoAsync(identity, identity.ApMac);

        await EnrichWithSwitchNameAsync(identity);

        // The console keeps a departed WIRELESS client in its active list for minutes.
        // Where an agent covers the access point its verdict is the fresher answer, so the
        // page shows offline now rather than when the console catches up. Wired clients are
        // exempt: an agent only ever lists stations, so its silence about one says nothing.
        if (!identity.IsWired
            && _apAgentTelemetry?.GetFor(_siteContext.Slug)
                .PresenceFor(identity.ApMac, identity.Mac)
            == NetworkOptimizer.Core.Helpers.AgentClientPresence.Absent)
        {
            identity.IsOffline = true;
        }

        return identity;
    }

    /// <summary>
    /// The address to ask WiFiman about: the client's own address, or for an IPv6 source the IPv4
    /// address UniFi Network lists it under. IPv4 sources are returned unchanged.
    /// </summary>
    internal static string WiFiManIpFor(string clientIp, string? consoleIp) =>
        GatewayNeighborTable.IsResolvable(clientIp)
        && IPAddress.TryParse(consoleIp, out var listed) && listed.AddressFamily == AddressFamily.InterNetwork
            ? consoleIp!
            : clientIp;

    /// <summary>
    /// Builds an online identity for a client an agent-covered access point currently holds but
    /// the console does not yet list as active. Null everywhere the agent path cannot vouch, which
    /// leaves the offline-history and VPN fallbacks exactly as they were.
    /// </summary>
    private async Task<ClientIdentity?> IdentifyFromApAgentAsync(string clientIp)
    {
        var telemetry = _apAgentTelemetry?.GetFor(_siteContext.Slug);
        if (telemetry == null) return null;

        // Agents report stations by IPv4, so an IPv6 source is matched by its MAC instead
        var known = telemetry.FindClientByIp(clientIp);
        if (known == null && GatewayNeighborTable.IsResolvable(clientIp))
        {
            var mac = await _neighborTable.ResolveMacAsync(clientIp);
            if (mac != null) known = telemetry.FindClientByMac(mac);
        }
        if (known == null) return null;

        var identity = new ClientIdentity
        {
            Mac = known.ClientMac,
            Name = await KnownNameAsync(known.ClientMac) ?? known.Hostname,
            Hostname = known.Hostname,
            Ip = clientIp,
            IsWired = false,
            ApMac = known.ApMac,
        };

        _offlineIdentityCache.TryRemove(clientIp, out _);
        _ipToMacCache[clientIp] = known.ClientMac;
        _logger.LogDebug("Identified client {Ip} as {Mac} from its access point's agent", clientIp, known.ClientMac);

        // The same enrichment shape as the console path, so the page renders identically.
        await OverlayApAgentDataAsync(identity);
        await EnrichWithApInfoAsync(identity, identity.ApMac);
        return identity;
    }

    /// <summary>
    /// The name UniFi Network shows for a client the console does not list yet: its cached display
    /// name, else the name last logged for it. Null when neither has one, leaving the hostname.
    /// </summary>
    private async Task<string?> KnownNameAsync(string mac)
    {
        try
        {
            if (_connectionService.Client != null)
            {
                var names = await ClientDisplayNameCache.GetAsync(_connectionService.Client);
                if (names.TryGetValue(mac, out var name)) return name;
            }

            await using var db = CreateSiteDb();
            return await db.ClientSignalLogs
                .Where(l => l.ClientMac == mac && l.DeviceName != null && l.DeviceName != "")
                .OrderByDescending(l => l.Timestamp)
                .Select(l => l.DeviceName)
                .FirstOrDefaultAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "No stored name for {Mac}; using its hostname", mac);
            return null;
        }
    }

    /// <summary>
    /// Identify a client that reaches the dashboard through a VPN (Tailscale, Teleport,
    /// or a UniFi remote-user VPN). These clients never appear in the UniFi client list,
    /// so <see cref="IdentifyClientAsync"/> returns null for them. Returns a synthetic
    /// identity carrying the VPN type and IP for the simplified dashboard view, or null
    /// when the IP is not VPN-sourced (or the console is unreachable).
    /// </summary>
    public async Task<ClientIdentity?> IdentifyVpnClientAsync(string clientIp)
    {
        if (!_connectionService.IsConnected || _connectionService.Client == null)
            return null;

        try
        {
            var vpnType = await _pathAnalyzer.ClassifyVpnClientAsync(clientIp);
            if (vpnType == null)
                return null;

            // The tailnet's own name for the device, where its device list or local status is read.
            var peer = vpnType == HopType.Tailscale && _tailscale != null ? (await _tailscale.GetReadyAsync(_siteContext.Slug)).Peer(clientIp) : null;
            var name = vpnType switch
            {
                HopType.Tailscale => peer?.Name ?? "Tailscale Client",
                HopType.Teleport => "Teleport Client",
                _ => "VPN Client"
            };

            _logger.LogDebug("Identified VPN client {Ip} as {VpnType}", clientIp, vpnType);
            return new ClientIdentity
            {
                Mac = "",
                Name = name,
                Ip = clientIp,
                IsWired = false,
                VpnType = vpnType,
                Tailnet = peer
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to classify VPN client {Ip}", clientIp);
            return null;
        }
    }


    /// <summary>
    /// Poll current signal quality for a client, run a trace, store the result, and return live data.
    /// </summary>
    public async Task<SignalPollResult?> PollSignalAsync(
        string clientIp,
        double? gpsLat = null,
        double? gpsLng = null,
        int? gpsAccuracy = null,
        bool persist = true,
        string? pinnedMac = null)
    {
        var pollSw = System.Diagnostics.Stopwatch.StartNew();

        // Seed trace hashes from DB on first use (survives restarts)
        if (!_traceHashesSeeded)
        {
            await SeedTraceHashesAsync();
        }

        var identity = await IdentifyClientAsync(clientIp, pinnedMac);
        var identifyMs = pollSw.ElapsedMilliseconds;
        if (identity == null)
            return null;
        // A pinned client is traced and stored at its own address, and not at all while it has none: the
        // address the page holds may be another client's.
        if (!string.IsNullOrEmpty(pinnedMac))
        {
            if (string.IsNullOrEmpty(identity.Ip))
                return new SignalPollResult { Client = identity, Timestamp = DateTime.UtcNow };
            clientIp = identity.Ip;
        }

        var result = new SignalPollResult
        {
            Client = identity,
            Timestamp = DateTime.UtcNow
        };

        // Offline devices: no trace or signal to poll, just return identity
        if (identity.IsOffline)
        {
            _logger.LogTrace("Poll for {Ip}: offline, identify={IdentifyMs}ms", clientIp, identifyMs);
            return result;
        }

        // Run L2 trace
        try
        {
            var path = await _pathAnalyzer.CalculatePathToGatewayAsync(clientIp);

            if (path.IsValid)
            {
                var analysis = _pathAnalyzer.AnalyzeSpeedTest(path, 0, 0);
                result.PathAnalysis = analysis;

                // For wired clients, populate ApName/ApModel from the first hop (switch/gateway)
                if (identity.IsWired && string.IsNullOrEmpty(identity.ApName) && path.Hops.Count > 0)
                {
                    var firstHop = path.Hops[0];
                    if (!string.IsNullOrEmpty(firstHop.DeviceName))
                        identity.ApName = firstHop.DeviceName;
                    if (!string.IsNullOrEmpty(firstHop.DeviceModel))
                        identity.ApModel = firstHop.DeviceModel;
                }

                // Compute trace hash for dedup (structural path only, not dynamic data)
                result.TraceHash = ComputeTraceHash(path);

                // Check if trace changed
                if (_lastTraceHashes.TryGetValue(identity.Mac, out var lastHash))
                    result.TraceChanged = lastHash != result.TraceHash;
                else
                    result.TraceChanged = true; // First poll for this client
                _lastTraceHashes[identity.Mac] = result.TraceHash;

                // The path is what a port resolution was read against, so a changed one retires it.
                if (result.TraceChanged)
                    _portIfNames.Clear();
                _portLinkSpeeds.Clear();

                // Trace changes always store immediately (with full trace data).
                // Regular polls buffer signal values and flush the mean every 5 seconds.
                if (result.TraceChanged)
                {
                    await StoreSignalLogAsync(identity, result, gpsLat, gpsLng, gpsAccuracy);
                }
                else if (persist)
                {
                    await StoreSignalLogAsync(identity, result, gpsLat, gpsLng, gpsAccuracy);
                }
            }
            else
            {
                // Store without trace
                result.TraceChanged = false;
                if (persist)
                    await StoreSignalLogAsync(identity, result, gpsLat, gpsLng, gpsAccuracy);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Trace failed for {Ip}, storing signal-only log", clientIp);
            if (persist)
                await StoreSignalLogAsync(identity, result, gpsLat, gpsLng, gpsAccuracy);
        }

        _logger.LogTrace("Poll for {Ip}: identify={IdentifyMs}ms, total={TotalMs}ms",
            clientIp, identifyMs, pollSw.ElapsedMilliseconds);

        return result;
    }

    /// <summary>
    /// Get signal history for a client within a time range.
    /// Fills forward TraceJson for entries that didn't store it (dedup optimization).
    /// </summary>
    public async Task<List<SignalHistoryEntry>> GetSignalHistoryAsync(
        string mac, DateTime from, DateTime to, int skip = 0, int take = 500)
    {
        await using var db = CreateSiteDb();

        var query = db.ClientSignalLogs
            .Where(l => l.ClientMac == mac && l.Timestamp >= from && l.Timestamp <= to)
            .OrderBy(l => l.Timestamp);

        var logs = await query
            .Skip(skip)
            .Take(take)
            .ToListAsync();
        var apNames = await CurrentDeviceNamesAsync();

        return logs.Select(l => new SignalHistoryEntry
        {
            Timestamp = l.Timestamp,
            SignalDbm = l.SignalDbm,
            NoiseDbm = l.NoiseDbm,
            Channel = l.Channel,
            ChannelWidth = l.ChannelWidth,
            Band = l.Band,
            Protocol = l.Protocol,
            TxRateKbps = l.TxRateKbps,
            RxRateKbps = l.RxRateKbps,
            ApMac = l.ApMac,
            ApName = CurrentName(apNames, l.ApMac) ?? l.ApName,
            HopCount = l.HopCount,
            BottleneckLinkSpeedMbps = l.BottleneckLinkSpeedMbps,
            Latitude = l.Latitude,
            Longitude = l.Longitude,
            DataSource = SignalDataSource.Local
        }).ToList();
    }

    /// <summary>
    /// Get GPS-located signal measurements as map points, deduplicating consecutive
    /// entries where AP, band, channel, signal, and position are unchanged.
    /// If mac is null, returns points for all clients.
    /// </summary>
    public async Task<List<SignalMapPoint>> GetSignalMapPointsAsync(
        string? mac, DateTime from, DateTime to)
    {
        await using var db = CreateSiteDb();

        var query = db.ClientSignalLogs
            .Where(l => l.Timestamp >= from && l.Timestamp < to
                     && l.Latitude != null && l.Longitude != null
                     && l.SignalDbm != null);

        if (!string.IsNullOrEmpty(mac))
            query = query.Where(l => l.ClientMac == mac);

        // Sort by client then timestamp so dedup works per-client
        var logs = await query
            .OrderBy(l => l.ClientMac)
            .ThenBy(l => l.Timestamp)
            .ToListAsync();
        var apNames = await CurrentDeviceNamesAsync();

        // Deduplicate consecutive entries with same AP/band/channel/signal/position
        var result = new List<SignalMapPoint>();
        SignalMapPoint? prev = null;
        string? prevMac = null;

        foreach (var l in logs)
        {
            var point = new SignalMapPoint
            {
                Latitude = l.Latitude!.Value,
                Longitude = l.Longitude!.Value,
                SignalDbm = l.SignalDbm!.Value,
                Timestamp = l.Timestamp,
                Band = l.Band,
                Channel = l.Channel,
                ApMac = l.ApMac,
                ApName = CurrentName(apNames, l.ApMac) ?? l.ApName,
                ClientMac = l.ClientMac,
                ClientIp = l.ClientIp,
                DeviceName = l.DeviceName
            };

            // Reset dedup when switching to a different client
            if (l.ClientMac != prevMac)
            {
                prev = null;
                prevMac = l.ClientMac;
            }

            if (prev != null
                && prev.ApName == point.ApName
                && prev.Band == point.Band
                && prev.Channel == point.Channel
                && prev.SignalDbm == point.SignalDbm
                && prev.Latitude == point.Latitude
                && prev.Longitude == point.Longitude)
            {
                continue; // identical to previous, skip
            }

            result.Add(point);
            prev = point;
        }

        return result;
    }

    /// <summary>
    /// Get trace change events for a client (entries where TraceJson is stored).
    /// </summary>
    public async Task<List<TraceChangeEntry>> GetTraceHistoryAsync(
        string mac, DateTime from, DateTime to)
    {
        await using var db = CreateSiteDb();

        var logs = await db.ClientSignalLogs
            .Where(l => l.ClientMac == mac
                     && l.Timestamp >= from
                     && l.Timestamp <= to
                     && l.TraceJson != null)
            .OrderByDescending(l => l.Timestamp)
            .ToListAsync();

        return logs.Select(l =>
        {
            PathAnalysisResult? analysis = null;
            if (!string.IsNullOrEmpty(l.TraceJson))
            {
                try
                {
                    analysis = JsonSerializer.Deserialize<PathAnalysisResult>(l.TraceJson, JsonOptions);
                }
                catch { /* ignore deserialization errors */ }
            }

            return new TraceChangeEntry
            {
                Timestamp = l.Timestamp,
                TraceHash = l.TraceHash,
                TraceJson = l.TraceJson,
                HopCount = l.HopCount,
                BottleneckLinkSpeedMbps = l.BottleneckLinkSpeedMbps,
                PathAnalysis = analysis
            };
        }).ToList();
    }

    /// <summary>
    /// Get speed test results for a client by MAC, within a time range. The raw iperf3 output stays
    /// behind unless <paramref name="includeRawJson"/>: Client Performance re-reads these every few
    /// seconds and never shows it.
    /// </summary>
    public async Task<List<Iperf3Result>> GetSpeedResultsAsync(
        string mac, DateTime from, DateTime to, bool includeRawJson = false)
    {
        await using var db = CreateSiteDb();

        // Include every LAN test direction for this device: server-initiated
        // (we SSH to the device and run iperf3), client-initiated, and browser-based.
        // WAN directions (Cloudflare / UWN / OpenSpeedTest WAN) are excluded - this is
        // the client's LAN throughput history, not its internet speed.
        var results = db.Iperf3Results
            .Where(r => (r.Direction == SpeedTestDirection.ServerToDevice
                       || r.Direction == SpeedTestDirection.ClientToServer
                       || r.Direction == SpeedTestDirection.BrowserToServer)
                      && r.ClientMac == mac
                      && r.TestTime >= from
                      && r.TestTime <= to)
            .OrderByDescending(r => r.TestTime);
        return await (includeRawJson ? results : results.WithoutRawJson(db)).ToListAsync();
    }

    /// <summary>
    /// Get a client's browser WAN speed tests (Client WAN Test, or Client Performance's WAN Test) by
    /// MAC, within a time range. Kept apart from <see cref="GetSpeedResultsAsync"/>: they measure the
    /// internet, so they join the Speed tab's results table but not its charts or map.
    /// </summary>
    public async Task<List<Iperf3Result>> GetWanSpeedResultsAsync(string mac, DateTime from, DateTime to)
    {
        await using var db = CreateSiteDb();
        return await db.Iperf3Results
            .Where(r => r.Direction == SpeedTestDirection.OpenSpeedTestWan
                      && r.ClientMac == mac
                      && r.TestTime >= from
                      && r.TestTime <= to)
            .OrderByDescending(r => r.TestTime)
            .WithoutRawJson(db)
            .ToListAsync();
    }

    /// <summary>
    /// A VPN client's browser WAN speed tests by its source host/IP, within a time range: the host-keyed
    /// <see cref="GetWanSpeedResultsAsync"/>, since a VPN client has no UniFi MAC.
    /// </summary>
    public async Task<List<Iperf3Result>> GetWanSpeedResultsByHostAsync(string host, DateTime from, DateTime to)
    {
        await using var db = CreateSiteDb();
        return await WanResultsByHost(db.Iperf3Results, host, from, to).WithoutRawJson(db).ToListAsync();
    }

    /// <summary>The query behind <see cref="GetWanSpeedResultsByHostAsync"/>, newest first.</summary>
    internal static IQueryable<Iperf3Result> WanResultsByHost(IQueryable<Iperf3Result> results, string host, DateTime from, DateTime to) =>
        results
            .Where(r => r.Direction == SpeedTestDirection.OpenSpeedTestWan
                      && r.DeviceHost == host
                      && r.TestTime >= from
                      && r.TestTime <= to)
            .OrderByDescending(r => r.TestTime);

    /// <summary>
    /// Get speed test results for a client by its source host/IP, within a time range.
    /// Used for VPN clients (Tailscale/Teleport/remote-user VPN), which have no UniFi MAC:
    /// their browser/iperf3 results store <c>DeviceHost</c> = the VPN IP and a null MAC,
    /// so the MAC-keyed <see cref="GetSpeedResultsAsync"/> can't find them.
    /// </summary>
    public async Task<List<Iperf3Result>> GetSpeedResultsByHostAsync(
        string host, DateTime from, DateTime to)
    {
        await using var db = CreateSiteDb();

        // Same LAN directions as the MAC-keyed query - the client's LAN throughput
        // history, not its internet speed.
        return await db.Iperf3Results
            .Where(r => (r.Direction == SpeedTestDirection.ServerToDevice
                       || r.Direction == SpeedTestDirection.ClientToServer
                       || r.Direction == SpeedTestDirection.BrowserToServer)
                      && r.DeviceHost == host
                      && r.TestTime >= from
                      && r.TestTime <= to)
            .OrderByDescending(r => r.TestTime)
            .WithoutRawJson(db)
            .ToListAsync();
    }

    /// <summary>
    /// Get merged signal history: local high-res data augmented with UniFi controller metrics
    /// for time ranges where local data is sparse.
    /// </summary>
    public async Task<List<SignalHistoryEntry>> GetMergedSignalHistoryAsync(
        string mac, DateTime from, DateTime to)
    {
        // Scale the fetch limit to the time range. At 1s poll intervals:
        // 1h=3600, 6h=21600, 24h=86400. Cap at 90k to cover 24h of 1s polling;
        // the UI downsamples for display anyway.
        var spanHours = (to - from).TotalHours;
        var take = Math.Min((int)(spanHours * 3600) + 100, 90_000);

        // Get local data first (high resolution, 5s intervals)
        var localEntries = await GetSignalHistoryAsync(mac, from, to, take: take);

        // Try to augment with UniFi controller metrics (5-minute resolution)
        try
        {
            var unifiMetrics = await GetControllerClientMetricsAsync(mac, from, to);

            if (unifiMetrics.Count == 0)
                return localEntries;

            // Build a set of local timestamps (rounded to minute) for dedup
            var localTimestamps = new HashSet<long>(
                localEntries.Select(e => e.Timestamp.Ticks / TimeSpan.TicksPerMinute));

            var apNameCache = await CurrentDeviceNamesAsync();

            // The local log stores no retries: its rows take the figure of the point they fall in. Never a
            // daily point's, which is the whole day's.
            SignalHistoryChart.CarryRetries(localEntries, unifiMetrics.Where(m => !m.IsDailyFill).Select(m => new SignalHistoryEntry
            {
                Timestamp = m.Timestamp.UtcDateTime,
                Band = RadioCode(m.Band),
                ApMac = m.ApMac,
                TxRetryPct = m.TxRetryPct
            }), spanHours > 48 ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(5));

            // Add UniFi entries that don't overlap with local data
            foreach (var m in unifiMetrics)
            {
                var ts = m.Timestamp.UtcDateTime;
                var minuteKey = ts.Ticks / TimeSpan.TicksPerMinute;

                if (!localTimestamps.Contains(minuteKey) && m.Signal.HasValue)
                {
                    var bandStr = RadioCode(m.Band);

                    var apName = CurrentName(apNameCache, m.ApMac);

                    localEntries.Add(new SignalHistoryEntry
                    {
                        Timestamp = ts,
                        SignalDbm = m.Signal,
                        Channel = m.Channel,
                        // Never the console's: its history returns the AP's width, not the client's negotiated width.
                        ChannelWidth = m.IsMeasured ? m.ChannelWidth : null,
                        Band = bandStr,
                        Protocol = m.Protocol,
                        TxRateKbps = m.TxRateKbps,
                        RxRateKbps = m.RxRateKbps,
                        TxRetryPct = m.TxRetryPct,
                        ApMac = m.ApMac,
                        ApName = apName,
                        IsDaily = m.IsDailyFill,
                        DataSource = m.IsMeasured ? SignalDataSource.Local : SignalDataSource.UniFiController
                    });
                }
            }

            // Re-sort by timestamp
            localEntries.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to augment signal history with UniFi data for {Mac}", mac);
        }

        return localEntries;
    }

    /// <summary>
    /// The band a wireless client was on over time, from the same two sources as the merged signal
    /// history: the local log and the console's metrics. Connection History splits its bars with it,
    /// because the console logs no event when a client changes band on the same AP. Only the console's
    /// metrics carry PHY rates here: the local log is denser while a page is open, which would weigh an
    /// average toward those minutes.
    /// </summary>
    public async Task<List<ClientConnectionTimeline.BandSample>> GetBandHistoryAsync(
        string mac, DateTime from, DateTime to)
    {
        await using var db = CreateSiteDb();
        var local = await db.ClientSignalLogs
            .Where(l => l.ClientMac == mac && l.Timestamp >= from && l.Timestamp <= to && l.Band != null)
            .Select(l => new { l.Timestamp, l.ApMac, l.Band })
            .ToListAsync();
        var samples = local.Select(l => new ClientConnectionTimeline.BandSample(l.Timestamp, l.ApMac, l.Band!)).ToList();

        IReadOnlyDictionary<string, string> names = new Dictionary<string, string>();
        try
        {
            names = await CurrentDeviceNamesAsync();
            // Two reads past 48 hours, on purpose: an hourly point is stamped at the top of its hour, so a stay
            // that began inside the hour would have no reading, and the newest stays are the ones looked at.
            var fineFrom = to - FineMetricsSpan;
            if (from < fineFrom)
            {
                var hourly = GetControllerClientMetricsAsync(mac, from, to);
                var fine = GetControllerClientMetricsAsync(mac, fineFrom, to);
                await Task.WhenAll(hourly, fine);
                Add(hourly.Result.Where(m => m.Timestamp.UtcDateTime.AddHours(1) <= fineFrom), 60);
                Add(fine.Result, 5);
            }
            else Add(await GetControllerClientMetricsAsync(mac, from, to), 5);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Band history has only the local log for {Mac}", mac);
        }
        return samples;

        // Never a daily point: it names the day's band, not the one at its timestamp.
        void Add(IEnumerable<ClientWiFiMetrics> metrics, int minutes) => samples.AddRange(metrics
            .Where(m => !m.IsDailyFill && RadioCode(m.Band) != null)
            .Select(m => new ClientConnectionTimeline.BandSample(
                m.Timestamp.UtcDateTime, m.ApMac, RadioCode(m.Band)!, m.TxRateKbps, m.RxRateKbps, minutes, CurrentName(names, m.ApMac))));
    }

    /// <summary>Most switch ports one client's link speed is read for, so a client that moves a lot stays cheap.</summary>
    private const int MaxLinkSpeedPorts = 4;

    /// <summary>How far back link speed is read: every reading in the range is, at about one a minute per port.</summary>
    private static readonly TimeSpan LinkSpeedReach = TimeSpan.FromDays(30);

    private static readonly TimeSpan LinkSpeedTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// A wired client's switch ports and negotiated link speed over a range. Empty where Monitoring does not
    /// collect its switch. The ports are read for a week at least, as long as the console keeps the events
    /// they correct: in a short range the console may have listed the client only upstream.
    /// </summary>
    /// <param name="connects">The client's connects (UTC), which date a move to another port.</param>
    public async Task<ClientConnectionTimeline.WiredHistory> GetWiredHistoryAsync(
        ClientIdentity client, DateTime from, DateTime to, IReadOnlyCollection<(DateTime At, string? SwitchMac)> connects)
    {
        if (!client.IsWired || string.IsNullOrEmpty(client.Mac)) return ClientConnectionTimeline.WiredHistory.None;
        try
        {
            if (to - from > LinkSpeedReach) from = to - LinkSpeedReach;
            await using var scope = _scopeFactory.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(_siteContext.Slug);
            var influx = scope.ServiceProvider.GetRequiredService<NetworkOptimizer.Storage.Services.MonitoringInfluxClient>();

            // Without the devices there is no telling a client's own port from one it only passes through.
            if (_connectionService.Client is not { } console || await console.GetDevicesAsync() is not { Count: > 0 } devices)
                return ClientConnectionTimeline.WiredHistory.None;

            using var timeout = new CancellationTokenSource(LinkSpeedTimeout);
            var portsFrom = to.AddDays(-7) is var week && week < from ? week : from;
            var window = to - portsFrom <= TimeSpan.FromDays(14) ? TimeSpan.FromHours(1) : TimeSpan.FromHours(6);
            var placed = await influx.QueryWiredClientPlacementsAsync(client.Mac, portsFrom, to, window, timeout.Token);
            var notClients = WiredPortPresence.WiredPortPresenceService.NonClientPorts(devices);
            var own = placed.Where(p => !notClients.Contains((p.SwitchMac, p.Port))).ToList();
            var ownMacs = own.Select(p => p.SwitchMac).ToHashSet();
            var passThrough = placed.Select(p => p.SwitchMac).Where(m => !ownMacs.Contains(m)).ToHashSet();

            var names = await CurrentDeviceNamesAsync();
            var stays = ClientConnectionTimeline.PortStays(
                    own.Select(p => (p.WindowStart, p.SwitchMac, p.Port, p.Rows)), portsFrom, window, connects)
                .Select(s => s with { SwitchName = CurrentName(names, s.SwitchMac) }).ToList();
            if (stays.Count == 0 && !string.IsNullOrEmpty(client.SwitchMac) && client.SwitchPort is int current
                && !notClients.Contains((client.SwitchMac.ToLowerInvariant(), current)))
                stays = [new ClientConnectionTimeline.PortStay(portsFrom, client.SwitchMac.ToLowerInvariant(), current, client.SwitchName)];

            // The newest ports first: those are the ones the client is most likely asked about.
            var ports = stays.AsEnumerable().Reverse().Select(s => (s.SwitchMac, s.Port)).Distinct().Take(MaxLinkSpeedPorts).ToList();
            var speeds = new Dictionary<(string, int), IReadOnlyList<(DateTime, int)>>();
            foreach (var (mac, port) in ports)
                speeds[(mac, port)] = (await influx.QueryPortLinkSpeedStepsAsync(mac, port, await PortIfNamesAsync(mac, port), from, to, timeout.Token))
                    .Select(s => (s.At, s.Mbps)).ToList();
            return new ClientConnectionTimeline.WiredHistory(stays,
                ClientConnectionTimeline.LinkSteps(stays, s => speeds.GetValueOrDefault((s.SwitchMac, s.Port)) ?? []), passThrough);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Link speed history unavailable for {Mac}", client.Mac);
            return ClientConnectionTimeline.WiredHistory.None;
        }
    }

    /// <summary>The longest range the console's metrics are read in 5-minute points.</summary>
    private static readonly TimeSpan FineMetricsSpan = TimeSpan.FromHours(48);

    /// <summary>The console's per-client metrics: 5-minute points, or hourly past 48 hours with daily ones before the first hour.</summary>
    private async Task<List<ClientWiFiMetrics>> GetControllerClientMetricsAsync(string mac, DateTime from, DateTime to)
    {
        // Pin the fresh scope to this service's already-resolved site rather than
        // re-resolving from the ambient HTTP context, which is not guaranteed here.
        using var scope = _scopeFactory.CreateScope();
        scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(_siteContext.Slug);
        var wifiService = scope.ServiceProvider.GetRequiredService<WiFiOptimizerService>();

        var granularity = to - from > FineMetricsSpan
            ? MetricGranularity.Hourly
            : MetricGranularity.FiveMinutes;

        return await wifiService.GetClientMetricsAsync(
            mac,
            new DateTimeOffset(from, TimeSpan.Zero),
            new DateTimeOffset(to, TimeSpan.Zero),
            granularity);
    }

    private static string? RadioCode(RadioBand? band) =>
        band?.ToUniFiCode() is { Length: > 0 } code ? code : null;

    /// <summary>
    /// Device name by MAC from the current device list, so history shows a renamed access point
    /// by its name now. Empty when the list cannot be read; callers then keep the stored name.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>> CurrentDeviceNamesAsync()
    {
        if (!_connectionService.IsConnected) return new Dictionary<string, string>();
        try
        {
            var devices = await _connectionService.GetDiscoveredDevicesAsync();
            return devices
                .Where(d => !string.IsNullOrEmpty(d.Name) && !string.IsNullOrEmpty(d.Mac))
                .GroupBy(d => d.Mac, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Name, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Device names unavailable; history keeps its stored access point names");
            return new Dictionary<string, string>();
        }
    }

    private static string? CurrentName(IReadOnlyDictionary<string, string> names, string? mac) =>
        mac != null && names.TryGetValue(mac, out var name) ? name : null;

    /// <summary>
    /// Get client connection events (connects, disconnects, roams) from UniFi controller.
    /// </summary>
    public async Task<List<ClientConnectionEvent>> GetConnectionEventsAsync(
        string mac, int limit = 200)
    {
        try
        {
            // Pinned like GetSignalHistoryWithUniFiAsync: don't re-resolve the site
            // from the ambient HTTP context in a fresh scope.
            using var scope = _scopeFactory.CreateScope();
            scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(_siteContext.Slug);
            var wifiService = scope.ServiceProvider.GetRequiredService<WiFiOptimizerService>();
            return await wifiService.GetClientConnectionEventsAsync(mac, limit);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to get connection events for {Mac}", mac);
            return new List<ClientConnectionEvent>();
        }
    }

    /// <summary>
    /// Run daily cleanup if needed (called from polling timer).
    /// </summary>
    public async Task TryCleanupAsync()
    {
        if ((DateTime.UtcNow - _lastCleanup).TotalHours < 24)
            return;

        _lastCleanup = DateTime.UtcNow;
        await CleanupOldLogsAsync();
    }

    /// <summary>
    /// Update the most recent signal log entry with GPS coordinates.
    /// </summary>
    public async Task SubmitGpsAsync(string clientMac, double lat, double lng, int? accuracy)
    {
        await using var db = CreateSiteDb();

        var recent = await db.ClientSignalLogs
            .Where(l => l.ClientMac == clientMac && l.Latitude == null)
            .OrderByDescending(l => l.Timestamp)
            .FirstOrDefaultAsync();

        if (recent != null)
        {
            recent.Latitude = lat;
            recent.Longitude = lng;
            recent.LocationAccuracyMeters = accuracy;
            await db.SaveChangesAsync();
        }
    }

    /// <summary>
    /// Clean up old signal log entries beyond the retention period.
    /// </summary>
    public async Task CleanupOldLogsAsync(int retentionDays = 90)
    {
        await using var db = CreateSiteDb();

        var cutoff = DateTime.UtcNow.AddDays(-retentionDays);

        // Delete in batches to avoid long-running transactions
        int totalDeleted = 0;
        int deleted;
        do
        {
            deleted = await db.ClientSignalLogs
                .Where(l => l.Timestamp < cutoff)
                .Take(1000)
                .ExecuteDeleteAsync();
            totalDeleted += deleted;
        } while (deleted == 1000);

        if (totalDeleted > 0)
        {
            _logger.LogInformation("Cleaned up {Count} old signal log entries", totalDeleted);
        }

        // Downsample entries older than 24h to ~1/minute
        var downsampleCutoff = DateTime.UtcNow.AddHours(-24);
        var oldEntries = await db.ClientSignalLogs
            .Where(l => l.Timestamp < downsampleCutoff && l.Timestamp >= cutoff)
            .OrderBy(l => l.ClientMac)
            .ThenBy(l => l.Timestamp)
            .ToListAsync();

        if (oldEntries.Count == 0)
            return;

        var toDelete = new List<ClientSignalLog>();
        string? currentMac = null;
        DateTime lastKept = DateTime.MinValue;

        foreach (var entry in oldEntries)
        {
            if (entry.ClientMac != currentMac)
            {
                currentMac = entry.ClientMac;
                lastKept = entry.Timestamp;
                continue; // Keep first entry per MAC
            }

            // Keep entries with trace changes (TraceJson != null)
            if (entry.TraceJson != null)
            {
                lastKept = entry.Timestamp;
                continue;
            }

            // Keep at most one per minute
            if ((entry.Timestamp - lastKept).TotalSeconds < 55)
            {
                toDelete.Add(entry);
            }
            else
            {
                lastKept = entry.Timestamp;
            }
        }

        if (toDelete.Count > 0)
        {
            db.ClientSignalLogs.RemoveRange(toDelete);
            await db.SaveChangesAsync();
            _logger.LogInformation("Downsampled {Count} signal log entries older than 24h", toDelete.Count);
        }

        // Deduplicate trace JSON: keep only the first entry per consecutive TraceHash group
        await DeduplicateTraceJsonAsync(db);
    }

    /// <summary>
    /// Remove duplicate TraceJson entries where consecutive polls have the same TraceHash.
    /// Keeps only the first entry per consecutive hash group.
    /// </summary>
    private async Task DeduplicateTraceJsonAsync(NetworkOptimizerDbContext db)
    {
        var traceEntries = await db.ClientSignalLogs
            .Where(l => l.TraceJson != null)
            .OrderBy(l => l.ClientMac)
            .ThenBy(l => l.Timestamp)
            .Select(l => new { l.Id, l.ClientMac, l.TraceHash })
            .ToListAsync();

        if (traceEntries.Count == 0) return;

        var idsToNullify = new List<int>();
        string? prevMac = null;
        string? prevHash = null;

        foreach (var entry in traceEntries)
        {
            if (entry.ClientMac != prevMac)
            {
                // New client - keep this entry as the first trace
                prevMac = entry.ClientMac;
                prevHash = entry.TraceHash;
                continue;
            }

            if (entry.TraceHash == prevHash)
            {
                // Same hash as previous - this is a duplicate
                idsToNullify.Add(entry.Id);
            }
            else
            {
                // Hash changed - keep this entry
                prevHash = entry.TraceHash;
            }
        }

        if (idsToNullify.Count > 0)
        {
            // Null out TraceJson in batches
            foreach (var batch in idsToNullify.Chunk(500))
            {
                await db.ClientSignalLogs
                    .Where(l => batch.Contains(l.Id))
                    .ExecuteUpdateAsync(s => s.SetProperty(l => l.TraceJson, (string?)null));
            }
            _logger.LogInformation("Deduplicated {Count} trace entries with same consecutive hash", idsToNullify.Count);
        }
    }

    private async Task StoreSignalLogAsync(
        ClientIdentity identity,
        SignalPollResult poll,
        double? gpsLat,
        double? gpsLng,
        int? gpsAccuracy)
    {
        // Skip wired clients unless the trace changed (no Wi-Fi signal to record)
        if (identity.IsWired && !poll.TraceChanged) return;

        try
        {
            await using var db = CreateSiteDb();

            var log = new ClientSignalLog
            {
                Timestamp = poll.Timestamp,
                ClientMac = identity.Mac,
                ClientIp = identity.Ip,
                DeviceName = identity.DisplayName,
                SignalDbm = identity.SignalDbm,
                NoiseDbm = identity.NoiseDbm,
                Channel = identity.Channel,
                ChannelWidth = identity.ChannelWidth,
                Band = identity.Band,
                Protocol = identity.Protocol,
                TxRateKbps = identity.TxRateKbps,
                RxRateKbps = identity.RxRateKbps,
                IsMlo = identity.IsMlo,
                MloLinksJson = identity.MloLinks != null
                    ? JsonSerializer.Serialize(identity.MloLinks, JsonOptions) : null,
                ApMac = identity.ApMac,
                ApName = identity.ApName,
                ApModel = identity.ApModel,
                ApChannel = identity.ApChannel,
                ApTxPower = identity.ApTxPower,
                ApClientCount = identity.ApClientCount,
                ApRadioBand = identity.ApRadioBand,
                Latitude = gpsLat,
                Longitude = gpsLng,
                LocationAccuracyMeters = gpsAccuracy,
                TraceHash = poll.TraceHash,
                // Only store full trace JSON when the trace changed
                TraceJson = poll.TraceChanged && poll.PathAnalysis != null
                    ? JsonSerializer.Serialize(poll.PathAnalysis, JsonOptions) : null,
                HopCount = poll.PathAnalysis?.Path?.Hops?.Count,
                BottleneckLinkSpeedMbps = poll.PathAnalysis?.Path?.RealisticMaxMbps
            };

            db.ClientSignalLogs.Add(log);
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to store signal log for {Mac}", identity.Mac);
        }
    }

    /// <summary>
    /// Live poll for the page's fast tick. Prefers the access point's own AP Agent, which keeps
    /// reporting across a roam because the access point that just took the client is the authority
    /// on holding it, and falls back to <see cref="PollWiFiManOnlyAsync"/> - today's path, byte for
    /// byte - whenever no agent can answer. Returns null when neither source has anything.
    /// </summary>
    /// <param name="pinnedMac">The client a <c>?mac=</c> link opened: nothing live is read for an address that now
    /// belongs to another client.</param>
    public async Task<ClientIdentity?> PollLiveClientAsync(string clientIp, string? pinnedMac = null)
    {
        if (!string.IsNullOrEmpty(pinnedMac)
            && (!_ipToMacCache.TryGetValue(clientIp, out var owner) || !MacEquals(owner, pinnedMac)))
            return null;
        var fromAgent = await PollApAgentAsync(clientIp);
        return fromAgent ?? await PollWiFiManOnlyAsync(clientIp);
    }

    /// <summary>
    /// Whether any agent-covered access point holds this client right now. Reads the membership the
    /// collector already refreshes site-wide, so it is a lookup and polls nothing.
    /// </summary>
    public bool AgentHoldsClient(string clientIp, string? pinnedMac = null)
    {
        if (_apAgentTelemetry == null) return false;
        clientIp = NetworkUtilities.NormalizeToIPv4String(clientIp) ?? clientIp;
        var mac = pinnedMac;
        if (string.IsNullOrEmpty(mac) && !_ipToMacCache.TryGetValue(clientIp, out mac)) return false;

        return _apAgentTelemetry.GetFor(_siteContext.Slug).PresenceFor(null, mac)
            == NetworkOptimizer.Core.Helpers.AgentClientPresence.Present;
    }

    /// <summary>
    /// One AP Agent poll for the client at this IP, or null when the agent path cannot answer:
    /// no agents on the site, this access point not enrolled, the agent unreachable, or a roam
    /// still in flight. Every one of those is a fall-through to the console path, never an error.
    /// </summary>
    private async Task<ClientIdentity?> PollApAgentAsync(string clientIp)
    {
        if (_apAgentLive == null) return null;
        if (!_ipToMacCache.TryGetValue(clientIp, out var mac)) return null;
        if (_offlineIdentityCache.ContainsKey(clientIp)) return null;

        try
        {
            _lastApMacByClient.TryGetValue(mac, out var lastAp);
            var live = await _apAgentLive.PollAsync(
                _siteContext.Slug, mac, lastAp, FollowerFor(mac), DateTime.UtcNow, AgentApFor(mac));
            if (live == null) return null;

            var update = ApAgentClientIdentityMapper.ToLiveIdentity(live.Client, live.ApMac);
            if (update == null) return null;

            update.Ip = clientIp;
            // Only a roam needs the access point resolved again, so the steady state costs one
            // request to one access point and nothing else.
            if (!string.Equals(lastAp, live.ApMac, StringComparison.OrdinalIgnoreCase))
            {
                await EnrichWithApInfoAsync(update, live.ApMac);
                _lastApMacByClient[mac] = live.ApMac;
            }
            return update;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "AP Agent live poll failed for {Ip}, using the console path", clientIp);
            return null;
        }
    }

    /// <summary>
    /// Overlays AP Agent data onto a full-poll identity. Only fields the access point reported are
    /// replaced, so a value it does not carry keeps its console-sourced reading.
    /// </summary>
    private async Task OverlayApAgentDataAsync(ClientIdentity identity)
    {
        if (_apAgentLive == null || identity.IsWired || identity.IsOffline) return;
        if (string.IsNullOrEmpty(identity.Mac)) return;

        if (!string.IsNullOrEmpty(identity.ApMac))
            _lastApMacByClient.TryAdd(identity.Mac, identity.ApMac);

        try
        {
            _lastApMacByClient.TryGetValue(identity.Mac, out var lastAp);
            var live = await _apAgentLive.PollAsync(
                _siteContext.Slug, identity.Mac, lastAp ?? identity.ApMac, FollowerFor(identity.Mac), DateTime.UtcNow,
                AgentApFor(identity.Mac));
            if (live == null) return;

            var update = ApAgentClientIdentityMapper.ToLiveIdentity(live.Client, live.ApMac);
            if (update == null) return;

            ApplyLiveFields(identity, update);
            _lastApMacByClient[identity.Mac] = live.ApMac;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "AP Agent overlay failed for {Mac}, using the console path", identity.Mac);
        }
    }

    /// <summary>
    /// Copies the live fields an AP Agent reported onto an identity, leaving absent ones alone.
    /// Shared by the full poll and the page's merge so both agree on what the agent owns.
    /// </summary>
    public static void ApplyLiveFields(ClientIdentity target, ClientIdentity update)
    {
        if (update.SignalDbm.HasValue) target.SignalDbm = update.SignalDbm;
        if (update.NoiseDbm.HasValue) target.NoiseDbm = update.NoiseDbm;
        if (update.Channel.HasValue) target.Channel = update.Channel;
        if (update.ChannelWidth.HasValue) target.ChannelWidth = update.ChannelWidth;
        if (!string.IsNullOrEmpty(update.Band)) target.Band = update.Band;
        if (!string.IsNullOrEmpty(update.Protocol)) target.Protocol = update.Protocol;
        if (update.TxRateKbps.HasValue) target.TxRateKbps = update.TxRateKbps;
        if (update.RxRateKbps.HasValue) target.RxRateKbps = update.RxRateKbps;
        if (update.Satisfaction.HasValue) target.Satisfaction = update.Satisfaction;

        target.IsMlo = update.IsMlo;
        if (update.MloLinks is { Count: > 0 }) target.MloLinks = update.MloLinks;
        else if (!update.IsMlo) target.MloLinks = null;

        if (!string.IsNullOrEmpty(update.ApMac)) target.ApMac = update.ApMac;
        if (!string.IsNullOrEmpty(update.ApName)) target.ApName = update.ApName;
        if (!string.IsNullOrEmpty(update.ApModel)) target.ApModel = update.ApModel;
        if (update.ApChannel.HasValue) target.ApChannel = update.ApChannel;
        if (update.ApTxPower.HasValue) target.ApTxPower = update.ApTxPower;
        if (update.ApEirp.HasValue) target.ApEirp = update.ApEirp;
        if (update.ApClientCount.HasValue) target.ApClientCount = update.ApClientCount;
        if (!string.IsNullOrEmpty(update.ApRadioBand)) target.ApRadioBand = update.ApRadioBand;

        target.HasApAgentData = true;
    }

    /// <summary>The agent-covered access point the site's AP Agent membership holds this client on, or null.</summary>
    private string? AgentApFor(string clientMac) =>
        _apAgentTelemetry?.GetFor(_siteContext.Slug).FindClientByMac(clientMac)?.ApMac;

    /// <summary>This client's roam-follow state, capped so a long-lived circuit cannot grow it.</summary>
    private ApAgentRoamFollower FollowerFor(string clientMac)
    {
        lock (_followers)
        {
            if (_followers.TryGetValue(clientMac, out var existing)) return existing;
            if (_followers.Count >= MaxTrackedFollowers) _followers.Clear();
            var follower = new ApAgentRoamFollower();
            _followers[clientMac] = follower;
            return follower;
        }
    }

    /// <summary>
    /// Lightweight 1s poll: only hits the WiFiman endpoint to refresh signal/channel/band/rates
    /// on an existing identity. No stat/sta, no trace, no storage. Returns null if WiFiman
    /// is unavailable or identity is unknown.
    /// </summary>
    public async Task<ClientIdentity?> PollWiFiManOnlyAsync(string clientIp)
    {
        if (!_connectionService.IsConnected || _connectionService.Client == null)
            return null;

        // Need a known MAC to have an existing identity
        if (!_ipToMacCache.TryGetValue(clientIp, out var clientMac))
            return null;

        // Fetch WiFiman data only
        try
        {
            var wifiman = await _connectionService.Client.GetWiFiManClientAsync(
                _consoleIpFor.TryGetValue(clientIp, out var consoleIp) ? consoleIp : clientIp);
            if (wifiman?.Signal == null)
                return null;

            // Get the last known identity from the offline cache or return a minimal one
            // We don't call stat/sta here — just overlay WiFiman onto whatever we last knew
            if (_offlineIdentityCache.TryGetValue(clientIp, out var cached) && cached.IsOffline)
                return null;

            // Anything asking about this client between console polls should see the walk test's
            // numbers, not a value up to 30 seconds old.
            PublishWiFiManLive(clientMac, wifiman);

            // Build a lightweight update (caller merges into their existing _client)
            return new ClientIdentity
            {
                SignalDbm = wifiman.Signal,
                NoiseDbm = wifiman.Noise,
                Channel = wifiman.Channel,
                ChannelWidth = wifiman.ChannelWidth,
                Band = wifiman.RadioCode,
                Protocol = wifiman.RadioProtocol,
                TxRateKbps = wifiman.LinkUploadRateKbps,
                RxRateKbps = wifiman.LinkDownloadRateKbps,
                Satisfaction = wifiman.WiFiExperience,
                HasWiFiManData = true
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Publishes a WiFiman reading into the site's live client cache. WiFiman is the 1 Hz source on
    /// a site with no AP Agent; the AP Agent replaces it where it runs, so the two never race.
    /// </summary>
    private void PublishWiFiManLive(string clientMac, WiFiManClientResponse wifiman)
    {
        try
        {
            var live = _liveStats.GetFor(_siteContext.Slug);
            var prior = live.GetWifiClient(clientMac);

            // WiFiman reports the link, not who is serving it and not how much it is carrying.
            // Those come from whichever poller last knew, so publishing must not claim them as zero.
            live.RecordWifiClient(new WifiClientLiveSnapshot
            {
                ClientMac = clientMac,
                ApMac = _lastApMacByClient.TryGetValue(clientMac, out var ap) ? ap : prior?.ApMac ?? string.Empty,
                Band = wifiman.RadioCode ?? prior?.Band ?? string.Empty,
                Channel = wifiman.Channel ?? prior?.Channel,
                ChannelWidth = wifiman.ChannelWidth ?? prior?.ChannelWidth,
                SignalDbm = wifiman.Signal,
                NoiseDbm = wifiman.Noise,
                TxRateKbps = wifiman.LinkUploadRateKbps,
                RxRateKbps = wifiman.LinkDownloadRateKbps,
                TxThroughputBps = prior?.TxThroughputBps,
                RxThroughputBps = prior?.RxThroughputBps,
                Satisfaction = wifiman.WiFiExperience ?? prior?.Satisfaction,
                Rssi = prior?.Rssi,
                IsMlo = prior?.IsMlo ?? false,
                Source = WifiClientSource.WiFiMan,
                LastUpdate = DateTime.UtcNow,
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not publish WiFiman reading to the live cache");
        }
    }

    private ClientIdentity MapClientToIdentity(UniFiClientResponse client, string? displayName = null)
    {
        // Bridged UniFi ecosystem devices (e.g. a Protect camera on a UniFi Device Bridge) have
        // no user Name/display_name but expose a friendly ucore name like "[Camera] Front Door".
        var ucoreName = client.UnifiDeviceInfoFromUcore?.Name;
        return new ClientIdentity
        {
            Mac = client.Mac,
            // UniFi's display name (v2 active-clients, e.g. a fingerprint-derived "Apple TV"), then
            // the alias, then the ucore device name, matching Client Stats and the map; a UniFi
            // device's own app name wins unless UniFi OS passed it in hostname form.
            Name = ClientNames.Choose(displayName, client.Name, ucoreName, client.Hostname, client.IsUniFiDevice,
                hostnameFallback: false),
            Hostname = !string.IsNullOrEmpty(client.Hostname) ? client.Hostname : null,
            Ip = ResolveClientIp(client),
            FixedIp = client.UseFixedIp && !string.IsNullOrEmpty(client.FixedIp) ? client.FixedIp : null,
            IsWired = client.IsWired,
            IsProtectDevice = client.IsProtectDevice,
            SignalDbm = client.Signal,
            NoiseDbm = client.Noise,
            Channel = client.Channel,
            ChannelWidth = client.ChannelWidth,
            Band = client.Radio,
            Protocol = client.RadioProto,
            TxRateKbps = client.TxRate,
            RxRateKbps = client.RxRate,
            IsMlo = client.IsMlo ?? false,
            MloLinks = client.MloDetails,
            ApMac = client.ApMac,
            FixedApEnabled = client.FixedApEnabled == true,
            FixedApMac = client.FixedApMac,
            Oui = client.Oui,
            MobileOs = ClientMobileOs.From(client.DevCat, client.DevFamily, client.OsName, client.OsClass, client.Oui),
            NetworkName = client.Network,
            Essid = client.Essid,
            Satisfaction = client.Satisfaction,
            SwitchMac = client.SwMac,
            SwitchPort = client.SwPort
        };
    }

    private static bool TryParseClientIp(string? value, out IPAddress? address)
    {
        if (!IPAddress.TryParse(value, out address)) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any);
    }

    private static string? FirstUsableIp(params string?[] addresses) =>
        addresses.FirstOrDefault(value => TryParseClientIp(value, out _));

    private static bool IpEquals(string? left, string? right) =>
        TryParseClientIp(left, out var a) && TryParseClientIp(right, out var b) && a!.Equals(b);

    private static bool HasConflictingCurrentIp(string mac, string requestedIp,
        IEnumerable<UniFiClientResponse> clients, IEnumerable<UniFiClientDetailResponse> activeDetails)
    {
        if (!TryParseClientIp(requestedIp, out var requested)) return true;
        return clients.Where(c => MacEquals(c.Mac, mac)).Select(c => c.Ip)
            .Concat(activeDetails.Where(c => MacEquals(c.Mac, mac)).Select(c => c.Ip))
            .Any(ip => TryParseClientIp(ip, out var current)
                && current!.AddressFamily == requested!.AddressFamily && !current.Equals(requested));
    }

    internal static bool ClientDetailMatchesIp(UniFiClientDetailResponse client, string clientIp) =>
        !string.IsNullOrWhiteSpace(client.Mac)
        && IpEquals(FirstUsableIp(client.Ip, client.LastIp, client.FixedIp), clientIp);

    internal static bool MacEquals(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right)
        && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    internal static ClientIdentity MapClientDetailToIdentity(
        UniFiClientDetailResponse client,
        string requestedIp)
    {
        return new ClientIdentity
        {
            Mac = client.Mac,
            Name = ClientNames.For(client, hostnameFallback: false),
            Hostname = client.Hostname,
            Ip = requestedIp,
            FixedIp = client.UseFixedIp && !string.IsNullOrEmpty(client.FixedIp) ? client.FixedIp : null,
            IsWired = client.IsWired
                || string.Equals(client.Type, "WIRED", StringComparison.OrdinalIgnoreCase),
            Oui = client.Oui,
            MobileOs = ClientMobileOs.From(client.Fingerprint?.DevCat, client.Fingerprint?.DevFamily,
                client.Fingerprint?.OsName, client.Fingerprint?.OsClass, client.Oui),
            NetworkName = client.NetworkName ?? client.LastConnectionNetworkName,
            IsOffline = string.Equals(client.Status, "offline", StringComparison.OrdinalIgnoreCase),
            FixedApEnabled = client.FixedApEnabled == true,
            FixedApMac = client.FixedApMac
        };
    }

    internal static bool ClientMatchesIp(
        UniFiClientResponse client,
        string clientIp,
        IReadOnlyDictionary<string, string>? macToIpLookup = null)
    {
        return !string.IsNullOrWhiteSpace(client.Mac)
            && IpEquals(ResolveClientIp(client, macToIpLookup), clientIp);
    }

    internal static string? ResolveClientIp(
        UniFiClientResponse client,
        IReadOnlyDictionary<string, string>? macToIpLookup = null)
    {
        if (TryParseClientIp(client.Ip, out _))
            return client.Ip;

        if (!string.IsNullOrEmpty(client.Mac)
            && macToIpLookup?.TryGetValue(client.Mac, out var enrichedIp) == true
            && TryParseClientIp(enrichedIp, out _))
            return enrichedIp;

        return FirstUsableIp(client.LastIp, client.FixedIp);
    }

    /// <summary>
    /// The latest counters for the port a wired client is plugged into. Null whenever the answer
    /// would be a guess: a wireless client, an unknown port, monitoring or InfluxDB not configured,
    /// or nothing polled that port. The page then shows what it always did.
    /// </summary>
    public async Task<WiredPortStats?> GetWiredPortStatsAsync(ClientIdentity? client)
    {
        if (client is not { IsWired: true } || string.IsNullOrEmpty(client.SwitchMac) || client.SwitchPort is not int port)
            return null;

        var live = _liveStats.GetFor(_siteContext.Slug);

        try
        {
            // The console's port number reaches the counters through InterfaceNameMaps, exactly as
            // the Port Statistics table resolves it. The port_id tag is the SNMP side's own id and
            // is not this number.
            //
            // Held because this runs on the live tick. Retired when the path trace changes, which is
            // what a client moving ports or switches shows up as.
            var ifNames = await PortIfNamesAsync(client.SwitchMac, port);

            if (ifNames.Count == 0)
            {
                _logger.LogDebug("No interface mapped to port {Port} on {Mac}", port, client.SwitchMac);
                return null;
            }

            // The live cache holds the same per-port snapshot the collector last wrote, so the page
            // and Live View agree and neither waits on a query. InfluxDB is the fallback for a site
            // whose collection runs elsewhere and publishes nothing here.
            var row = Match(live.GetPortStatsSnapshot(new[] { client.SwitchMac }));
            if (row == null)
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(_siteContext.Slug);
                var influx = scope.ServiceProvider.GetRequiredService<NetworkOptimizer.Storage.Services.MonitoringInfluxClient>();
                row = Match(await influx.QueryPortStatsAsync(new[] { client.SwitchMac }, at: null));
            }

            if (row == null)
            {
                _logger.LogDebug("No counters for {Mac} port {Port} ({IfNames})",
                    client.SwitchMac, port, string.Join(",", ifNames));
                return null;
            }

            return ToWiredPortStats(row, client, port, live, await PortLinkSpeedMbpsAsync(client.SwitchMac, port));

            // The physical port, never a VLAN sub-interface sitting on it.
            NetworkOptimizer.Storage.Services.MonitoringInfluxClient.PortStatsPoint? Match(
                IReadOnlyList<NetworkOptimizer.Storage.Services.MonitoringInfluxClient.PortStatsPoint> rows) =>
                rows.FirstOrDefault(r => ifNames.Contains(r.IfName, StringComparer.OrdinalIgnoreCase)
                                         && !r.IfName.Contains('.'));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Port stats unavailable for {Mac} port {Port}", client.SwitchMac, port);
            return null;
        }
    }

    /// <summary>
    /// One port reading in the client's terms: the port's inbound is what the client sent, so each
    /// pair is flipped. The port's SNMP rate leads, because the client-level figure standing in
    /// behind it only moves on the console poll.
    /// </summary>
    private static WiredPortStats ToWiredPortStats(
        NetworkOptimizer.Storage.Services.MonitoringInfluxClient.PortStatsPoint row,
        ClientIdentity client,
        int port,
        MonitoringLiveStats live,
        int? consoleLinkSpeedMbps)
    {
        var own = live.GetWiredClient(client.Mac);
        return new WiredPortStats
        {
            SwitchName = client.SwitchName,
            Port = port,
            LinkUp = row.OperStatus.HasValue ? row.OperStatus == 1 : null,
            // The console's negotiated speed, as the Port Statistics table shows it. A gateway
            // reports its copper ports' capability over SNMP, 10 Gbps for a link running at 100.
            LinkSpeedBps = consoleLinkSpeedMbps is > 0 ? consoleLinkSpeedMbps.Value * 1_000_000L : row.SpeedBps,
            DownloadBps = row.RateOutBps ?? own?.TxThroughputBps,
            UploadBps = row.RateInBps ?? own?.RxThroughputBps,
            ErrorsToClient = row.ErrorsOut,
            ErrorsFromClient = row.ErrorsIn,
            DropsToClient = row.DiscardsOut,
            DropsFromClient = row.DiscardsIn,
            PacketsToClient = row.UcastPktsOut,
            PacketsFromClient = row.UcastPktsIn,
            At = row.Time,
        };
    }

    /// <summary>
    /// Where a wired client last sat, from its own port-tagged samples over the past week: the
    /// port it held most, so a sample or two the console misreported onto an uplink port does not
    /// win. Null when it has none.
    /// </summary>
    private async Task<(string DeviceMac, int Port)?> LastKnownPortAsync(string clientMac)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(_siteContext.Slug);
            var influx = scope.ServiceProvider.GetRequiredService<NetworkOptimizer.Storage.Services.MonitoringInfluxClient>();
            var now = DateTime.UtcNow;
            return await influx.QueryWiredClientPortAsync(clientMac, now.AddDays(-7), now);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Last known port unavailable for {Mac}", clientMac);
            return null;
        }
    }

    /// <summary>The SNMP interface names behind a console port number, cached per port.</summary>
    // Every row for the port, deliberately: a port can carry its label and the raw name a failed
    // alias walk once wrote, and the series sit under both.
    private async Task<List<string>> PortIfNamesAsync(string switchMac, int port)
    {
        var mac = switchMac.ToLowerInvariant();
        if (_portIfNames.TryGetValue((mac, port), out var ifNames)) return ifNames;
        await using var db = CreateSiteDb();
        ifNames = await db.InterfaceNameMaps.AsNoTracking()
            .Where(m => m.DeviceMac.ToLower() == mac && m.PortNumber == port)
            .Select(m => m.IfName)
            .ToListAsync();
        _portIfNames[(mac, port)] = ifNames;
        return ifNames;
    }

    /// <summary>The console's negotiated link speed for a port, from its freshest name-map row, cached per port.</summary>
    private async Task<int?> PortLinkSpeedMbpsAsync(string switchMac, int port)
    {
        var mac = switchMac.ToLowerInvariant();
        if (_portLinkSpeeds.TryGetValue((mac, port), out var speed)) return speed;
        await using var db = CreateSiteDb();
        // A renamed port keeps its old row for history; the freshest row is the port as it is now.
        speed = await db.InterfaceNameMaps.AsNoTracking()
            .Where(m => m.DeviceMac.ToLower() == mac && m.PortNumber == port && m.SpeedMbps > 0)
            .OrderByDescending(m => m.LastUpdated)
            .Select(m => m.SpeedMbps)
            .FirstOrDefaultAsync();
        _portLinkSpeeds[(mac, port)] = speed;
        return speed;
    }

    /// <summary>
    /// The client's throughput over a window, in the same terms and from the same counters as the
    /// live figure: the port's stored rates for a wired client (its own series when the port has
    /// none), the client's own points for a wireless one. A point with no rate is an idle client,
    /// not a gap.
    /// </summary>
    public async Task<IReadOnlyList<ThroughputSample>> GetThroughputHistoryAsync(ClientIdentity client, DateTime from, DateTime to)
    {
        if (string.IsNullOrEmpty(client.Mac)) return Array.Empty<ThroughputSample>();
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(_siteContext.Slug);
            var influx = scope.ServiceProvider.GetRequiredService<NetworkOptimizer.Storage.Services.MonitoringInfluxClient>();

            if (client.IsWired)
            {
                if (!string.IsNullOrEmpty(client.SwitchMac) && client.SwitchPort is int port)
                {
                    var ifNames = await PortIfNamesAsync(client.SwitchMac, port);
                    if (ifNames.Count > 0)
                    {
                        var rows = await influx.QueryInterfaceRatesRawAsync(client.SwitchMac, from, to);
                        var portRows = rows
                            .Where(r => ifNames.Contains(r.IfName, StringComparer.OrdinalIgnoreCase) && !r.IfName.Contains('.'))
                            .Select(r => new ThroughputSample(r.Time, r.RateOutBps, r.RateInBps))
                            .ToList();
                        if (portRows.Count > 0) return portRows;
                    }
                }
                var own = await influx.QueryClientThroughputAsync("wired_client", client.Mac, from, to);
                return own.Select(r => new ThroughputSample(r.Time, r.TxThroughputBps ?? 0, r.RxThroughputBps ?? 0)).ToList();
            }

            var wifi = await influx.QueryClientThroughputAsync("wifi_client", client.Mac, from, to);
            return wifi.Select(r => new ThroughputSample(r.Time, r.TxThroughputBps ?? 0, r.RxThroughputBps ?? 0)).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Throughput history unavailable for {Mac}", client.Mac);
            return Array.Empty<ThroughputSample>();
        }
    }

    /// <summary>How far back the Throughput card reads the live samples, with a peak per window;
    /// past it, the hourly usage rollup. Never a week: a roaming client's is millions of samples, seconds
    /// on a fast host and past the query timeout on a small one.</summary>
    private static readonly TimeSpan RawThroughputHistoryReach = TimeSpan.FromHours(24);

    /// <summary>Whether the Throughput card has peaks for a range: the hourly rollup keeps bytes alone.</summary>
    public static bool ThroughputHistoryHasPeaks(TimeSpan span) => span <= RawThroughputHistoryReach;

    /// <summary>The Throughput card's window for a range: roughly 120 to 170 points across it.</summary>
    public static TimeSpan ThroughputHistoryWindow(TimeSpan span) =>
        span <= TimeSpan.FromHours(1) ? TimeSpan.FromSeconds(30)
        : span <= TimeSpan.FromHours(6) ? TimeSpan.FromMinutes(2)
        : span <= TimeSpan.FromHours(24) ? TimeSpan.FromMinutes(10)
        : TimeSpan.FromHours(1);

    /// <summary>
    /// The client's throughput over the last <paramref name="span"/>, one sample per window, for the
    /// Throughput card's history view. Same sources and frame as <see cref="GetThroughputHistoryAsync"/>,
    /// aggregated in the query. Past <see cref="RawThroughputHistoryReach"/> it reads the hourly rollup,
    /// which keeps bytes alone, so those samples are hourly averages without a peak.
    /// </summary>
    public async Task<ThroughputHistory> GetThroughputWindowsAsync(ClientIdentity client, TimeSpan span)
    {
        var to = DateTime.UtcNow;
        var from = to - span;
        var window = ThroughputHistoryWindow(span);
        var raw = ThroughputHistoryHasPeaks(span);
        var history = new ThroughputHistory { From = from, To = to, WindowMs = window.TotalMilliseconds, HasPeaks = raw };
        if (string.IsNullOrEmpty(client.Mac)) return history;
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(_siteContext.Slug);
            var influx = scope.ServiceProvider.GetRequiredService<NetworkOptimizer.Storage.Services.MonitoringInfluxClient>();

            List<string>? ifNames = null;
            if (client.IsWired && !string.IsNullOrEmpty(client.SwitchMac) && client.SwitchPort is int port)
                ifNames = (await PortIfNamesAsync(client.SwitchMac, port)).Where(n => !n.Contains('.')).ToList();

            IReadOnlyList<NetworkOptimizer.Storage.Services.MonitoringInfluxClient.ThroughputWindowPoint> rows;
            if (raw)
            {
                rows = ifNames is { Count: > 0 }
                    ? await influx.QueryInterfaceRateWindowsAsync(client.SwitchMac!, ifNames, from, to, window)
                    : Array.Empty<NetworkOptimizer.Storage.Services.MonitoringInfluxClient.ThroughputWindowPoint>();
                if (rows.Count == 0)
                    rows = await influx.QueryClientThroughputWindowsAsync(client.IsWired ? "wired_client" : "wifi_client", client.Mac, from, to, window);
            }
            else
            {
                // Bytes over the time the bucket covers: the hour in progress is not a whole hour yet.
                var bytes = await LanUsageFromRollupAsync(influx, client, ifNames, from, to);
                rows = bytes.Select(b =>
                {
                    var seconds = Math.Clamp((to - b.Time).TotalSeconds, 1, 3600);
                    return new NetworkOptimizer.Storage.Services.MonitoringInfluxClient.ThroughputWindowPoint(
                        b.Time, b.ToClientBytes * 8 / seconds, b.FromClientBytes * 8 / seconds, 0, 0);
                }).ToList();
                // The rollup has no hours for a client on a port without counters. Its own points
                // still answer, up to a week.
                if (rows.Count == 0 && client.IsWired && span <= TimeSpan.FromDays(7))
                    rows = await influx.QueryClientThroughputWindowsAsync("wired_client", client.Mac, from, to, window);
            }

            // The WAN share, bucketed on the same epoch-aligned windows. Between the first and last
            // measured window a missing one is a covered idle client, so it reads zero, not a gap.
            DateTime? rawFrom = null;
            if (!raw && await influx.QueryLastClientWanRollupHourAsync() is { } lastRolled)
                rawFrom = lastRolled.AddHours(1);
            var wanPoints = raw
                ? await influx.QueryClientWanUsageAsync(client.Mac, from, to, window)
                : await MeasuredWanUsageAsync(influx, client.Mac, from, to, TimeSpan.FromHours(1), rawFrom);
            long Key(DateTime t) => t.Ticks / window.Ticks;
            var wan = wanPoints.GroupBy(w => Key(w.Time))
                .ToDictionary(g => g.Key, g => (Down: g.Sum(w => w.DownBytes), Up: g.Sum(w => w.UpBytes)));
            long? firstWan = wan.Count > 0 ? wan.Keys.Min() : null, lastWan = wan.Count > 0 ? wan.Keys.Max() : null;

            foreach (var r in rows)
            {
                var key = Key(r.Time);
                double? wanDown = null, wanUp = null;
                if (wan.TryGetValue(key, out var w))
                {
                    // Over the part of the window the bytes cover: the raw read starts at from, and
                    // both reads stop at now. A rolled hour is whole.
                    var start = new DateTime(key * window.Ticks, DateTimeKind.Utc);
                    if (raw && start < from) start = from;
                    var end = new DateTime(key * window.Ticks, DateTimeKind.Utc) + window;
                    if (end > to) end = to;
                    var seconds = Math.Max(1, (end - start).TotalSeconds);
                    wanDown = w.Down * 8 / seconds;
                    wanUp = w.Up * 8 / seconds;
                }
                else if (key > firstWan && key < lastWan)
                {
                    wanDown = wanUp = 0;
                }
                history.Points.Add(new ThroughputWindowSample(r.Time, r.TxMeanBps, r.RxMeanBps,
                    raw ? r.TxPeakBps : null, raw ? r.RxPeakBps : null, wanDown, wanUp));
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Throughput windows unavailable for {Mac}", client.Mac);
        }
        return history;
    }

    /// <summary>
    /// The client's conntrack-measured WAN rate windows over a short span, for the live chart's
    /// WAN overlay history. Empty when the gateway feed has not covered the span.
    /// </summary>
    public async Task<IReadOnlyList<NetworkOptimizer.Storage.Services.MonitoringInfluxClient.ClientWanRateSample>> GetWanRateWindowsAsync(
        ClientIdentity client, DateTime from, DateTime to)
    {
        if (string.IsNullOrEmpty(client.Mac)) return Array.Empty<NetworkOptimizer.Storage.Services.MonitoringInfluxClient.ClientWanRateSample>();
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(_siteContext.Slug);
            var influx = scope.ServiceProvider.GetRequiredService<NetworkOptimizer.Storage.Services.MonitoringInfluxClient>();
            return await influx.QueryClientWanRateWindowsAsync(client.Mac, from, to);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WAN rate windows unavailable for {Mac}", client.Mac);
            return Array.Empty<NetworkOptimizer.Storage.Services.MonitoringInfluxClient.ClientWanRateSample>();
        }
    }

    /// <summary>How far back usage is read when the page asks for everything.</summary>
    private static readonly TimeSpan MaxUsageWindow = TimeSpan.FromDays(30);

    private readonly Microsoft.Extensions.Caching.Memory.IMemoryCache? _cache;

    /// <summary>
    /// The site-wide DPI response is one call for every client on the site, and its totals move
    /// by the minute at most - so one fetch serves every Client Performance page and Bandwidth
    /// Hogs card for this long. Graded by window length: a short window refreshes every minute,
    /// but a week or month of DPI is a multi-second console call, and an open long-window view
    /// re-asking it every minute is the console hammering this cache exists to prevent.
    /// </summary>
    private static TimeSpan TrafficCacheLife(TimeSpan window) =>
        window <= TimeSpan.FromHours(6) ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(5);

    /// <summary>The DPI category UniFi Network files traffic it could not identify under.</summary>
    private const int DpiUnidentifiedCategory = 255;

    /// <summary>The least time between two DPI fetches for one site, whoever asks.</summary>
    private static readonly TimeSpan TrafficFetchSpacing = TimeSpan.FromSeconds(2);

    private sealed class SiteTrafficGate
    {
        public readonly SemaphoreSlim Lock = new(1, 1);
        public DateTime LastFetch = DateTime.MinValue;
    }

    // Static because the service is scoped: every circuit on a site must share one gate.
    private static readonly ConcurrentDictionary<string, SiteTrafficGate> TrafficGates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A client's data usage over a window, WAN and LAN side by side. WAN comes from UniFi Network's
    /// DPI tally (gateway-side, so WAN-only for wired and Wi-Fi alike) summed into the window's
    /// bucket; LAN from our own counters at the same bucket - the switch port's for a wired client
    /// (its own series when the port is unmapped), the access point's for wireless - so the two
    /// charts line up bar for bar.
    /// </summary>
    public async Task<ClientDataUsage> GetDataUsageAsync(ClientIdentity client, DateTime from, DateTime to)
    {
        if (from < to - MaxUsageWindow) from = to - MaxUsageWindow;
        var span = to - from;
        // Raw counters (and their 5-minute buckets) only up to the rollup top-up's own reach: a
        // counter query reads every point in the window (client identity is a field, not a tag),
        // so longer windows read the hourly rollup and chart hourly.
        var bucket = span <= TimeSpan.FromHours(2) ? TimeSpan.FromMinutes(5)
            : span <= TimeSpan.FromHours(48) ? TimeSpan.FromHours(1)
            : TimeSpan.FromDays(1);
        // Day bars start at the viewer's midnight, the clock the chart draws in.
        var dayZone = _displayTime?.Zone ?? TimeZoneInfo.Local;
        var usage = new ClientDataUsage { From = from, To = to, Bucket = bucket, LanIsPortTotal = client.IsWired };
        if (string.IsNullOrEmpty(client.Mac)) return usage;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long dpiMs = 0, measuredMs = 0;

        try
        {
            // The DPI tally, the same one the Applications list below is drawn from, so the two
            // agree. stat/report/*.user is not usable here: for a Wi-Fi client it is the access
            // point's count, LAN + WAN, which put a NAS speed test in the WAN column.
            if (_connectionService.IsConnected && _connectionService.Client != null)
            {
                var rate = await _connectionService.Client.GetClientTrafficRateAsync(client.Mac, from, to);
                usage.Wan = BucketTrafficRate(rate, bucket, dayZone);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WAN usage unavailable for {Mac}", client.Mac);
        }
        dpiMs = sw.ElapsedMilliseconds;

        // Where the gateway agent's conntrack feed covers, the measured client_wan series
        // replaces the DPI report's bucket - picked per bucket, never blended, and pre-agent
        // history stays DPI forever (conntrack cannot be backfilled). Runs before the LAN read
        // so the daily edge alignment below sees the final WAN list.
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(_siteContext.Slug);
            var influx = scope.ServiceProvider.GetRequiredService<NetworkOptimizer.Storage.Services.MonitoringInfluxClient>();
            // Hour buckets read the conntrack rollup as far as it has reached and raw windows
            // from there to now, coverage and bytes alike. The raw stretch is not capped: an hour
            // the rollup has not written yet still reads as covered from the raw heartbeat, and
            // only the raw windows keep it from showing as measured-idle zero. A 5-minute chart
            // cannot be served by hours and reads raw over its whole (short) window.
            DateTime? rawFrom = null;
            if (bucket >= TimeSpan.FromHours(1) && await influx.QueryLastClientWanRollupHourAsync() is { } lastRolled)
                rawFrom = lastRolled.AddHours(1);
            var coverage = await influx.QueryClientWanCoverageHoursAsync(from, to, rawFrom);
            if (coverage.Count > 0)
            {
                var measured = await MeasuredWanUsageAsync(influx, client.Mac, from, to, bucket, rawFrom);
                usage.Wan = InterleaveWanBuckets(usage.Wan, measured, coverage, bucket, to, dayZone);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Measured WAN usage unavailable for {Mac}", client.Mac);
        }
        measuredMs = sw.ElapsedMilliseconds - dpiMs;

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(_siteContext.Slug);
            var influx = scope.ServiceProvider.GetRequiredService<NetworkOptimizer.Storage.Services.MonitoringInfluxClient>();
            List<string>? ifNames = null;
            if (client.IsWired && !string.IsNullOrEmpty(client.SwitchMac) && client.SwitchPort is int port)
                ifNames = (await PortIfNamesAsync(client.SwitchMac, port)).Where(n => !n.Contains('.')).ToList();

            var points = bucket < TimeSpan.FromHours(1)
                ? await LanUsageFromCountersAsync(influx, client, ifNames, from, to, bucket)
                : await LanUsageFromRollupAsync(influx, client, ifNames, from, to);
            // No rollup yet, or one that does not reach the window's start (a rebuild rolls
            // newest first, and partial coverage reads silently low): the counters still answer,
            // up to a week. Past a week the rollup is the only answer, and it fills in behind on
            // its own. Judged by how far back the SITE's rollup reaches, never by this client's
            // first point: a client idle at the window's start has no rows there from either
            // source, and the counter scan reads the whole measurement (client_mac is a field).
            if (bucket >= TimeSpan.FromHours(1) && span <= TimeSpan.FromDays(7))
            {
                if (!await influx.UsageRollupReachesAsync(from))
                    points = await LanUsageFromCountersAsync(influx, client, ifNames, from, to, TimeSpan.FromHours(1));
            }

            var lan = points.Select(p => new UsageBucket(p.Time, p.ToClientBytes, p.FromClientBytes)).ToList();
            usage.Lan = bucket >= TimeSpan.FromDays(1) ? SumToDays(lan, usage.Wan, dayZone) : lan;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "LAN usage unavailable for {Mac}", client.Mac);
        }
        _logger.LogDebug("Data usage for {Mac} over {Hours} h: DPI rate {Dpi} ms, measured WAN {Measured} ms, LAN {Lan} ms",
            client.Mac, (int)span.TotalHours, dpiMs, measuredMs, sw.ElapsedMilliseconds - dpiMs - measuredMs);

        return usage;
    }

    /// <summary>
    /// The client's measured WAN bytes: rolled hours before <paramref name="rawFrom"/>, raw
    /// windows from there to now; all raw when there is no rolled edge to split on.
    /// </summary>
    private static async Task<IReadOnlyList<NetworkOptimizer.Storage.Services.MonitoringInfluxClient.ClientWanPoint>> MeasuredWanUsageAsync(
        NetworkOptimizer.Storage.Services.MonitoringInfluxClient influx, string mac, DateTime from, DateTime to, TimeSpan bucket, DateTime? rawFrom)
    {
        if (bucket < TimeSpan.FromHours(1) || rawFrom is not { } split || split <= from)
            return await influx.QueryClientWanUsageAsync(mac, from, to, bucket < TimeSpan.FromHours(1) ? bucket : TimeSpan.FromHours(1));

        // Hours, whatever the chart bucket: Flux truncates days to UTC, the interleave sums local ones.
        var rolled = await influx.QueryClientWanUsageRollupAsync(mac, from, split);
        if (split >= to) return rolled;
        var raw = await influx.QueryClientWanUsageAsync(mac, split, to, TimeSpan.FromHours(1));
        return rolled.Concat(raw).ToList();
    }

    /// <summary>The live counters, differenced on read; fine for hours, expensive for days.</summary>
    private static Task<IReadOnlyList<NetworkOptimizer.Storage.Services.MonitoringInfluxClient.ByteUsagePoint>> LanUsageFromCountersAsync(
        NetworkOptimizer.Storage.Services.MonitoringInfluxClient influx, ClientIdentity client, List<string>? ifNames,
        DateTime from, DateTime to, TimeSpan bucket)
    {
        if (client.IsWired)
        {
            return ifNames is { Count: > 0 }
                ? influx.QueryPortByteUsageAsync(client.SwitchMac!, ifNames, from, to, bucket)
                : Task.FromResult<IReadOnlyList<NetworkOptimizer.Storage.Services.MonitoringInfluxClient.ByteUsagePoint>>(
                    Array.Empty<NetworkOptimizer.Storage.Services.MonitoringInfluxClient.ByteUsagePoint>());
        }
        return influx.QueryWifiClientByteUsageAsync(client.Mac, from, to, bucket);
    }

    /// <summary>
    /// The hourly rollup for the complete hours, topped up from the live counters for the hour in
    /// progress so the newest bar is never empty.
    /// </summary>
    private static async Task<IReadOnlyList<NetworkOptimizer.Storage.Services.MonitoringInfluxClient.ByteUsagePoint>> LanUsageFromRollupAsync(
        NetworkOptimizer.Storage.Services.MonitoringInfluxClient influx, ClientIdentity client, List<string>? ifNames,
        DateTime from, DateTime to)
    {
        var hourStart = new DateTime(to.Year, to.Month, to.Day, to.Hour, 0, 0, DateTimeKind.Utc);
        var rolled = client.IsWired
            ? (ifNames is { Count: > 0 }
                ? await influx.QueryPortUsageRollupAsync(client.SwitchMac!, ifNames, from, hourStart)
                : Array.Empty<NetworkOptimizer.Storage.Services.MonitoringInfluxClient.ByteUsagePoint>())
            : await influx.QueryWifiClientUsageRollupAsync(client.Mac, from, hourStart);
        // From the first hour the rollup has not written, so the hour just ended is not a gap for
        // the minutes until its rollup lands - never more than two hours back, which is the scan
        // the rollup exists to avoid. A client with no rolled hour yet just joined: same reach.
        var topUpFrom = hourStart.AddHours(-2);
        if (rolled.Count > 0 && rolled[^1].Time.AddHours(1) > topUpFrom) topUpFrom = rolled[^1].Time.AddHours(1);
        var tail = await LanUsageFromCountersAsync(influx, client, ifNames, topUpFrom, to, TimeSpan.FromHours(1));
        return rolled.Concat(tail).ToList();
    }

    /// <summary>
    /// Hourly buckets summed into days on the WAN series' own day edges, so the two charts line
    /// up bar for bar; <see cref="BucketStart"/> days when there is no WAN series to follow.
    /// </summary>
    private static List<UsageBucket> SumToDays(List<UsageBucket> hourly, IReadOnlyList<UsageBucket> wanDays, TimeZoneInfo dayZone)
    {
        var edges = wanDays.Select(w => w.Time).OrderBy(t => t).ToList();
        DateTime EdgeFor(DateTime t)
        {
            if (edges.Count == 0) return BucketStart(t, TimeSpan.FromDays(1), dayZone);
            var idx = edges.FindLastIndex(e => e <= t);
            if (idx >= 0) return edges[idx];
            // Before the report's first day: the same day boundary, a day earlier.
            var first = edges[0];
            while (first > t) first = first.AddDays(-1);
            return first;
        }
        return hourly
            .GroupBy(h => EdgeFor(h.Time))
            .Select(g => new UsageBucket(g.Key, g.Sum(h => h.DownloadBytes), g.Sum(h => h.UploadBytes)))
            .OrderBy(b => b.Time)
            .ToList();
    }

    /// <summary>
    /// The DPI report for a window if a reader has already fetched it and it is still cached; never
    /// asks the console. For callers on a latency-sensitive path (the map's topology rebuild) that
    /// can do without the answer this once.
    /// </summary>
    public UniFiClientTrafficResponse? PeekSiteTraffic(DateTime from, DateTime to)
    {
        if (from < to - MaxUsageWindow) from = to - MaxUsageWindow;
        return _cache != null && _cache.TryGetValue(TrafficCacheKey(from, to), out UniFiClientTrafficResponse? cached) ? cached : null;
    }

    // Keyed on the window rounded to the cache life, so a page reloading every 30 s reuses the
    // same response until the window itself has moved on.
    private string TrafficCacheKey(DateTime from, DateTime to)
    {
        var slot = (long)(to - DateTime.UnixEpoch).TotalMinutes / (long)TrafficCacheLife(to - from).TotalMinutes;
        return $"client-traffic:{_siteContext.Slug}:{(long)(to - from).TotalMinutes}:{slot}";
    }

    /// <summary>
    /// UniFi Network's DPI report for every client on the site over a window: one console call,
    /// shared by every reader for <see cref="TrafficCacheFor"/>. Null when the console cannot answer.
    /// </summary>
    public async Task<UniFiClientTrafficResponse?> GetSiteTrafficAsync(DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!_connectionService.IsConnected || _connectionService.Client == null) return null;
        if (from < to - MaxUsageWindow) from = to - MaxUsageWindow;
        var key = TrafficCacheKey(from, to);
        if (_cache != null && _cache.TryGetValue(key, out UniFiClientTrafficResponse? cached) && cached != null)
            return cached;

        // One fetch at a time per site, at most one every TrafficFetchSpacing: the callers are
        // every open Client Performance page and Bandwidth Hogs card, and a burst of misses (a
        // playhead crossing several windows) must not become a burst of console calls.
        var gate = TrafficGates.GetOrAdd(_siteContext.Slug, _ => new SiteTrafficGate());
        await gate.Lock.WaitAsync(ct);
        try
        {
            if (_cache != null && _cache.TryGetValue(key, out cached) && cached != null)
                return cached;
            var wait = gate.LastFetch + TrafficFetchSpacing - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            gate.LastFetch = DateTime.UtcNow;
            var traffic = await _connectionService.Client.GetClientTrafficByAppAsync(from, to, ct);
            // A window that ended a while ago will not change; playback re-asks for it far more
            // often than a live page asks for the present.
            var life = to < DateTime.UtcNow - TimeSpan.FromMinutes(10) ? TimeSpan.FromHours(1) : TrafficCacheLife(to - from);
            if (traffic != null && _cache != null) _cache.Set(key, traffic, life);
            return traffic;
        }
        finally
        {
            gate.Lock.Release();
        }
    }

    /// <summary>
    /// The client's WAN traffic by application over a window, from UniFi Network's DPI, named through
    /// the embedded catalog. Largest first. Two rows are not applications and say so: what UniFi
    /// Network could not identify at all (category 255, its own "Unidentified"), and an application
    /// it did identify but our catalog has no name for, shown by id so the gap reads as ours.
    /// </summary>
    public async Task<IReadOnlyList<AppUsageRow>> GetAppUsageAsync(ClientIdentity client, DateTime from, DateTime to)
    {
        if (string.IsNullOrEmpty(client.Mac)) return Array.Empty<AppUsageRow>();
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var traffic = await GetSiteTrafficAsync(from, to);
            _logger.LogDebug("App usage for {Mac} over {Hours} h: site DPI report {Ms} ms", client.Mac, (int)(to - from).TotalHours, sw.ElapsedMilliseconds);
            var mine = traffic?.ClientUsageByApp.FirstOrDefault(c => string.Equals(c.Client?.Mac, client.Mac, StringComparison.OrdinalIgnoreCase));
            if (mine == null) return Array.Empty<AppUsageRow>();
            return BuildAppRows(mine.UsageByApp);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "App usage unavailable for {Mac}", client.Mac);
            return Array.Empty<AppUsageRow>();
        }
    }

    /// <summary>The Applications rows for one client's DPI usage, largest first; see <see cref="GetAppUsageAsync"/>.</summary>
    public static List<AppUsageRow> BuildAppRows(IEnumerable<UniFiAppUsage> usage) => usage
        .Where(u => u.BytesReceived > 0 || u.BytesTransmitted > 0)
        .Select(u => u.Category == DpiUnidentifiedCategory
            ? new AppUsageRow("Unidentified", "", null, DpiCatalog.IconClass(u.Category, u.Application),
                u.BytesReceived, u.BytesTransmitted, u.ActivitySeconds,
                Note: "UniFi Network could not identify this traffic")
            : DpiCatalog.AppName(u.Category, u.Application) is { } name
                ? new AppUsageRow(name, DpiCatalog.CategoryName(u.Category) ?? "",
                    DpiCatalog.IconDomain(u.Category, u.Application), DpiCatalog.IconClass(u.Category, u.Application),
                    u.BytesReceived, u.BytesTransmitted, u.ActivitySeconds)
                : new AppUsageRow($"Application {u.Application}", DpiCatalog.CategoryName(u.Category) ?? "",
                    null, DpiCatalog.IconClass(u.Category, u.Application),
                    u.BytesReceived, u.BytesTransmitted, u.ActivitySeconds,
                    Note: "UniFi Network knows this application; our catalog has no name for it yet"))
        // Two ids can share a name ("Apple" and the catalog's "Apple.com"): one row, its bytes summed. The
        // largest row's category and icon stand; activity takes the longest, since the two overlap in time.
        .GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
        .Select(g => g.Count() == 1 ? g.First() : g.OrderByDescending(r => r.TotalBytes).First() with
        {
            DownloadBytes = g.Sum(r => r.DownloadBytes),
            UploadBytes = g.Sum(r => r.UploadBytes),
            ActivitySeconds = g.Max(r => r.ActivitySeconds),
        })
        .OrderByDescending(r => r.TotalBytes)
        .ToList();

    /// <summary>
    /// The console's 5-minute WAN buckets summed into the buckets the window is drawn in, in time
    /// order. The console stamps a bucket with its END (a 12:28 test lands in the one labeled
    /// 12:30), while our LAN buckets are stamped with their start, so each is filed by its start
    /// to line the two charts up. A bucket's bytes are its rate times its length.
    /// </summary>
    /// <summary>How much of a bucket the conntrack feed must have covered before its measurement
    /// replaces the DPI report's figure for that bucket. Same coverage-rule shape as the usage
    /// rollup's FirstHour check: partial coverage is worse than none, so a mostly-dark bucket
    /// keeps the DPI answer.</summary>
    public const double ConntrackBucketCoverageFraction = 0.7;

    /// <summary>
    /// Picks ONE WAN source per bucket: the conntrack-measured figure where the feed covered the
    /// bucket - a covered bucket with nothing measured is measured-idle, shown as zero, never
    /// backfilled from DPI - and the DPI report's everywhere else. The two are never summed
    /// inside a bucket. Both sides bucket through <see cref="BucketStart"/>, so the lists align.
    /// </summary>
    internal static List<UsageBucket> InterleaveWanBuckets(
        IReadOnlyList<UsageBucket> dpi,
        IReadOnlyList<NetworkOptimizer.Storage.Services.MonitoringInfluxClient.ClientWanPoint> measured,
        IReadOnlyDictionary<DateTime, long> coverageHours,
        TimeSpan bucket,
        DateTime to,
        TimeZoneInfo dayZone)
    {
        DateTime BucketOf(DateTime t) => BucketStart(t, bucket, dayZone);

        bool Covered(DateTime bucketStart)
        {
            // A sub-hour bucket is judged by whether its CONTAINING HOUR is covered for the part
            // of it that has elapsed. Scaling the hour's seconds by bucket/hour instead assumed
            // the coverage spread across the whole hour, which read every recent bucket of an
            // in-progress hour as uncovered for its first ~40 minutes - and handed the chart's
            // tail to the DPI report's 15-minute lag.
            if (bucket < TimeSpan.FromHours(1))
            {
                var hour = new DateTime(bucketStart.Ticks - bucketStart.Ticks % TimeSpan.TicksPerHour, DateTimeKind.Utc);
                var hourExpected = Math.Min(3600, Math.Max(0, (to - hour).TotalSeconds));
                return hourExpected > 0
                    && coverageHours.GetValueOrDefault(hour) >= ConntrackBucketCoverageFraction * hourExpected;
            }
            long seconds = 0;
            var end = bucketStart + bucket;
            // Coverage is keyed by UTC hour; a local day in a half-hour zone starts between two.
            var firstHour = new DateTime(bucketStart.Ticks - bucketStart.Ticks % TimeSpan.TicksPerHour, DateTimeKind.Utc);
            for (var h = firstHour; h < end; h = h.AddHours(1))
                seconds += coverageHours.GetValueOrDefault(h);
            var expected = Math.Min(bucket.TotalSeconds, Math.Max(0, (to - bucketStart).TotalSeconds));
            return expected > 0 && seconds >= ConntrackBucketCoverageFraction * expected;
        }

        var measuredByBucket = new Dictionary<DateTime, (long Down, long Up)>();
        foreach (var p in measured)
        {
            var b = BucketOf(p.Time);
            var sum = measuredByBucket.TryGetValue(b, out var m) ? m : (0L, 0L);
            measuredByBucket[b] = (sum.Item1 + p.DownBytes, sum.Item2 + p.UpBytes);
        }

        var times = new SortedSet<DateTime>(measuredByBucket.Keys);
        foreach (var b in dpi) times.Add(BucketOf(b.Time));
        var dpiByBucket = dpi.GroupBy(b => BucketOf(b.Time))
            .ToDictionary(g => g.Key, g => (Down: g.Sum(x => x.DownloadBytes), Up: g.Sum(x => x.UploadBytes)));

        var result = new List<UsageBucket>(times.Count);
        foreach (var t in times)
        {
            if (Covered(t))
            {
                var m = measuredByBucket.TryGetValue(t, out var v) ? v : (0L, 0L);
                result.Add(new UsageBucket(t, m.Item1, m.Item2));
            }
            else if (dpiByBucket.TryGetValue(t, out var d))
            {
                result.Add(new UsageBucket(t, d.Down, d.Up));
            }
            else if (measuredByBucket.TryGetValue(t, out var m))
            {
                // An uncovered bucket with measured bytes anyway (the feed ran for part of it,
                // under the coverage bar): the measurement is real traffic and DPI has nothing.
                result.Add(new UsageBucket(t, m.Down, m.Up));
            }
        }
        return result;
    }

    public static List<UsageBucket> BucketTrafficRate(IEnumerable<UniFiTrafficRateBucket> rate, TimeSpan bucket, TimeZoneInfo dayZone)
    {
        return rate
            .Select(b => (Start: b.Time.AddSeconds(-b.IntervalSeconds), Bucket: b))
            .GroupBy(x => BucketStart(x.Start, bucket, dayZone), x => x.Bucket)
            .Select(g => new UsageBucket(g.Key, g.Sum(b => b.DownloadBytes), g.Sum(b => b.UploadBytes)))
            .OrderBy(b => b.Time)
            .ToList();
    }

    /// <summary>
    /// The start of the bucket holding an instant. Sub-day buckets truncate on the UTC clock, which
    /// every whole-hour zone shares. A day starts at midnight in <paramref name="dayZone"/>, the
    /// viewer's clock: a UTC day drawn in a local clock lands its bars at 19:00.
    /// </summary>
    internal static DateTime BucketStart(DateTime utc, TimeSpan bucket, TimeZoneInfo dayZone)
    {
        if (bucket < TimeSpan.FromDays(1))
            return new DateTime(utc.Ticks - utc.Ticks % bucket.Ticks, DateTimeKind.Utc);
        var midnight = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), dayZone).Date;
        // GetUtcOffset never throws on a skipped or repeated midnight, so one date is one key.
        return new DateTimeOffset(midnight, dayZone.GetUtcOffset(midnight)).UtcDateTime;
    }

    /// <summary>
    /// Throughput for a wireless client, as download and upload from the client's point of view.
    ///
    /// The live cache first: that reading is resolved from the client's own byte counters on the
    /// same poll that produced the PHY rates beside it, so the two move together. InfluxDB only
    /// when nothing has published one, where the newest stored sample can be a write interval old.
    /// </summary>
    public async Task<(double? DownloadBps, double? UploadBps, DateTime At)?> GetWifiThroughputAsync(ClientIdentity? client)
    {
        if (client is not { IsWired: false, IsOffline: false } || string.IsNullOrEmpty(client.Mac))
            return null;

        // The access point transmits what the client downloads, so each pair is flipped on the way out.
        var snapshot = _liveStats.GetFor(_siteContext.Slug).GetWifiClient(client.Mac);
        if (snapshot is { } s && (s.TxThroughputBps.HasValue || s.RxThroughputBps.HasValue))
            return (s.TxThroughputBps, s.RxThroughputBps, s.LastUpdate);

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(_siteContext.Slug);
            var influx = scope.ServiceProvider.GetRequiredService<NetworkOptimizer.Storage.Services.MonitoringInfluxClient>();

            var now = DateTime.UtcNow;
            var rows = await influx.QueryClientThroughputAsync("wifi_client", client.Mac, now.AddMinutes(-3), now);
            var last = rows.LastOrDefault(r => r.TxThroughputBps.HasValue || r.RxThroughputBps.HasValue);
            if (last == null)
                return null;

            return (last.TxThroughputBps, last.RxThroughputBps, last.Time);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Wi-Fi throughput unavailable for {Mac}", client.Mac);
            return null;
        }
    }

    /// <summary>Names the switch or gateway a wired client is plugged into.</summary>
    private async Task EnrichWithSwitchNameAsync(ClientIdentity identity)
    {
        if (!identity.IsWired || string.IsNullOrEmpty(identity.SwitchMac))
            return;

        try
        {
            var devices = await _connectionService.GetDiscoveredDevicesAsync();
            var sw = devices.FirstOrDefault(d =>
                string.Equals(d.Mac, identity.SwitchMac, StringComparison.OrdinalIgnoreCase));
            identity.SwitchName = !string.IsNullOrWhiteSpace(sw?.Name) ? sw!.Name : sw?.Model;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not name the switch for {Mac}", identity.SwitchMac);
        }
    }

    /// <summary>
    /// Overlay WiFiman realtime data onto an existing ClientIdentity.
    /// WiFiman provides more-realtime signal/channel/band/rate data than stat/sta.
    /// Falls back silently if the endpoint is unavailable (wired clients, older firmware, etc.).
    /// </summary>
    private async Task OverlayWiFiManDataAsync(ClientIdentity identity, string clientIp)
    {
        if (identity.IsWired || _connectionService.Client == null)
            return;

        try
        {
            var wifiman = await _connectionService.Client.GetWiFiManClientAsync(clientIp);
            if (wifiman == null)
                return;

            // Overlay signal fields - WiFiman values take priority over stat/sta
            if (wifiman.Signal.HasValue)
                identity.SignalDbm = wifiman.Signal;
            if (wifiman.Noise.HasValue)
                identity.NoiseDbm = wifiman.Noise;
            if (wifiman.Channel.HasValue)
                identity.Channel = wifiman.Channel;
            if (wifiman.ChannelWidth.HasValue)
                identity.ChannelWidth = wifiman.ChannelWidth;
            if (!string.IsNullOrEmpty(wifiman.RadioCode))
                identity.Band = wifiman.RadioCode;
            if (!string.IsNullOrEmpty(wifiman.RadioProtocol))
                identity.Protocol = wifiman.RadioProtocol;
            if (wifiman.WiFiExperience.HasValue)
                identity.Satisfaction = wifiman.WiFiExperience;

            // WiFiman reports from client perspective: download = client RX, upload = client TX
            // Our TxRateKbps/RxRateKbps are from AP perspective: Tx = AP→client, Rx = client→AP
            if (wifiman.LinkUploadRateKbps.HasValue)
                identity.TxRateKbps = wifiman.LinkUploadRateKbps;
            if (wifiman.LinkDownloadRateKbps.HasValue)
                identity.RxRateKbps = wifiman.LinkDownloadRateKbps;

            identity.HasWiFiManData = true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WiFiman overlay failed for {Ip}, using stat/sta data", clientIp);
        }
    }

    private async Task EnrichWithApInfoAsync(ClientIdentity identity, string? apMac)
    {
        if (string.IsNullOrEmpty(apMac) || !_connectionService.IsConnected)
            return;

        try
        {
            var devices = await _connectionService.GetDiscoveredDevicesAsync();
            var ap = devices.FirstOrDefault(d =>
                d.Mac.Equals(apMac, StringComparison.OrdinalIgnoreCase));

            if (ap == null)
                return;

            identity.ApName = ap.Name;
            identity.ApModel = ap.FriendlyModelName;

            // Find the radio matching the client's band
            if (ap.RadioTable != null && !string.IsNullOrEmpty(identity.Band))
            {
                var radio = ap.RadioTable.FirstOrDefault(r =>
                    r.Radio.Equals(identity.Band, StringComparison.OrdinalIgnoreCase));

                if (radio != null)
                {
                    identity.ApRadioBand = radio.Radio;
                    if (radio.Channel is int ch)
                        identity.ApChannel = ch;
                    else if (radio.Channel is long chL)
                        identity.ApChannel = (int)chL;

                    // Compute EIRP from radio config antenna gain + stats TX power
                    if (radio.AntennaGain.HasValue)
                    {
                        var radioStats = ap.RadioTableStats?.FirstOrDefault(r =>
                            r.Radio != null && r.Radio.Equals(identity.Band, StringComparison.OrdinalIgnoreCase));
                        if (radioStats?.TxPower != null)
                            identity.ApEirp = radioStats.TxPower.Value + radio.AntennaGain.Value;
                    }
                }
            }

            // Resolve fixed AP name
            if (identity.FixedApEnabled && !string.IsNullOrEmpty(identity.FixedApMac))
            {
                var fixedAp = devices.FirstOrDefault(d =>
                    d.Mac.Equals(identity.FixedApMac, StringComparison.OrdinalIgnoreCase));
                identity.FixedApName = fixedAp?.Name;
            }

            // Get TX power and client count from radio stats
            if (ap.RadioTableStats != null && !string.IsNullOrEmpty(identity.Band))
            {
                var radioStats = ap.RadioTableStats.FirstOrDefault(r =>
                    r.Radio != null && r.Radio.Equals(identity.Band, StringComparison.OrdinalIgnoreCase));

                if (radioStats != null)
                {
                    identity.ApTxPower = radioStats.TxPower;
                    identity.ApClientCount = radioStats.NumSta;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to enrich AP info for {ApMac}", apMac);
        }
    }

    /// <summary>
    /// Seed the in-memory trace hash dictionary from the DB so restarts don't
    /// cause false "path changed" entries.
    /// </summary>
    private async Task SeedTraceHashesAsync()
    {
        try
        {
            await using var db = CreateSiteDb();
            // Seed from entries that have TraceJson stored (not just a hash).
            // Entries with a hash but no TraceJson were written without a snapshot,
            // so seeding from them would prevent the next poll from storing one.
            var latestHashes = await db.ClientSignalLogs
                .Where(l => l.TraceHash != null && l.TraceJson != null)
                .GroupBy(l => l.ClientMac)
                .Select(g => new
                {
                    Mac = g.Key,
                    TraceHash = g.OrderByDescending(l => l.Timestamp).First().TraceHash
                })
                .ToListAsync();

            foreach (var entry in latestHashes)
            {
                if (entry.TraceHash != null)
                    _lastTraceHashes.TryAdd(entry.Mac, entry.TraceHash);
            }
            _traceHashesSeeded = true;

            _logger.LogDebug("Seeded trace hashes for {Count} clients from DB", latestHashes.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to seed trace hashes from DB");
            _traceHashesSeeded = true; // Don't retry on failure
        }
    }

    /// <summary>
    /// Compute a hash of the structural path identity (device order, MACs, types, ports).
    /// Excludes dynamic data like signal strength, TX/RX rates, timestamps, and firmware.
    /// </summary>
    private static string ComputeTraceHash(NetworkPath path)
    {
        var sb = new StringBuilder();
        sb.Append(path.SourceMac).Append('|').Append(path.DestinationMac).Append('|');
        sb.Append(path.IsRouted).Append('|');
        foreach (var hop in path.Hops)
        {
            sb.Append(hop.Order).Append(',');
            sb.Append(hop.Type).Append(',');
            sb.Append(hop.DeviceMac).Append(',');
            sb.Append(hop.IngressPort).Append(',');
            sb.Append(hop.EgressPort).Append(',');
            sb.Append(hop.IsWirelessIngress).Append(',');
            sb.Append(hop.IsWirelessEgress).Append('|');
        }
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexStringLower(bytes);
    }
}
