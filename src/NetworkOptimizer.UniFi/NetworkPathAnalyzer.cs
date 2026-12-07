using System.Net.Sockets;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.UniFi.Helpers;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.UniFi;

/// <summary>
/// Interface for providing access to the UniFi API client.
/// Implemented by UniFiConnectionService in the Web project.
/// </summary>
public interface IUniFiClientProvider
{
    bool IsConnected { get; }
    UniFiApiClient? Client { get; }
}

/// <summary>
/// Interface for network path analysis operations
/// </summary>
public interface INetworkPathAnalyzer
{
    void InvalidateTopologyCache();
    /// <summary>The site's devices, clients and networks, from the analyzer's short-lived cache.</summary>
    Task<NetworkTopology?> GetTopologyAsync(CancellationToken cancellationToken = default);
    Task<ServerPosition?> DiscoverServerPositionAsync(string? sourceIp = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Calculates the network path from the server to a target device or client.
    /// If retryOnFailure is true and target not found or data stale, invalidates cache and retries once.
    /// </summary>
    Task<NetworkPath> CalculatePathAsync(string targetHost, string? sourceIp = null, bool retryOnFailure = true, string? wanIp = null, string? resolvedWanGroup = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Calculates the network path from the server to a target device or client.
    /// Uses the provided snapshot to compare wireless rates and pick the highest values.
    /// </summary>
    Task<NetworkPath> CalculatePathAsync(string targetHost, string? sourceIp, bool retryOnFailure, WirelessRateSnapshot? priorSnapshot, string? wanIp = null, string? resolvedWanGroup = null, CancellationToken cancellationToken = default, string? forceApMac = null);

    PathAnalysisResult AnalyzeSpeedTest(NetworkPath path, double fromDeviceMbps, double toDeviceMbps, int fromDeviceRetransmits = 0, int toDeviceRetransmits = 0, long fromDeviceBytes = 0, long toDeviceBytes = 0);

    /// <summary>
    /// Calculates the network path for a gateway-direct speed test.
    /// The path is Cloudflare → WAN → Gateway (no LAN hops since the test runs on the gateway).
    /// </summary>
    Task<NetworkPath> CalculateGatewayDirectPathAsync(string? resolvedWanGroup = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Calculates the network path from a client to the gateway.
    /// Unlike CalculatePathAsync (which traces client → server), this traces client → gateway,
    /// showing the client's route to the internet regardless of where the speed test server sits.
    /// </summary>
    Task<NetworkPath> CalculatePathToGatewayAsync(string clientIp, CancellationToken cancellationToken = default);

    /// <summary>
    /// Calculates the network path for a WAN client speed test (OpenSpeedTestWan).
    /// The path is WAN → Gateway → switches → (AP →) Client, showing the full route
    /// from the external speed test server through WAN to the client device.
    /// </summary>
    Task<NetworkPath> CalculateWanClientPathAsync(string clientIp, string? sourceIp = null, WirelessRateSnapshot? priorSnapshot = null, string? resolvedWanGroup = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Identifies which WAN connection was used based on the Cloudflare-reported external IP.
    /// Returns the WAN network group (e.g. "WAN", "WAN2") and friendly name (e.g. "Starlink").
    /// When measured speeds are provided and no direct IP match is found (e.g. CGNAT),
    /// falls back to matching the WAN whose configured ISP speeds are closest to the measured result.
    /// </summary>
    Task<(string? NetworkGroup, string? Name)> IdentifyWanConnectionAsync(
        string externalIp, double measuredDownloadMbps = 0, double measuredUploadMbps = 0,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Classifies a client IP as a VPN client type (Tailscale, Teleport, or a UniFi
    /// remote-user VPN), or null when the IP is not VPN-sourced. Shares the same logic
    /// used to prepend VPN hops to speed-test path traces.
    /// </summary>
    Task<HopType?> ClassifyVpnClientAsync(string clientIp, CancellationToken cancellationToken = default);
}

/// <summary>
/// Analyzes network paths between the iperf3 server and target devices.
/// Discovers L2/L3 paths, calculates theoretical bottlenecks, and grades speed test results.
/// </summary>
public class NetworkPathAnalyzer : INetworkPathAnalyzer
{
    private readonly IUniFiClientProvider _clientProvider;
    private readonly IMemoryCache _cache;
    private readonly ILogger<NetworkPathAnalyzer> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly bool _isRemoteSite;
    private readonly Func<string, CancellationToken, Task<System.Net.IPAddress[]>>? _hostnameResolver;

    // Cache keys
    private const string TopologyCacheKey = "NetworkTopology";
    private const string ServerPositionCacheKey = "ServerPosition";
    private const string RawDevicesCacheKey = "RawDevices";
    private const string GlobalSwitchSettingsCacheKey = "GlobalSwitchSettings";

    // Cache duration
    private static readonly TimeSpan TopologyCacheDuration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ServerPositionCacheDuration = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RawDevicesCacheDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan GlobalSwitchSettingsCacheDuration = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Empirical realistic maximum throughput by link speed (Mbps).
    /// Based on real-world testing with iperf3.
    /// </summary>
    private static readonly Dictionary<int, int> RealisticMaxByLinkSpeed = new()
    {
        { 10000, 9910 },   // 10 GbE copper: ~9.91 Gbps practical max
        { 5000, 4850 },    // 5 GbE: ~97% (estimated, between 2.5G and 10G)
        { 2500, 2390 },    // 2.5 GbE: ~2.39 Gbps practical max
        { 1000, 960 },     // 1 GbE: ~960 Mbps practical max
        { 100, 94 },       // 100 Mbps: ~94% typical
    };

    // Fallback overhead factor for unknown link speeds (6% overhead)
    private const double FallbackOverheadFactor = 0.94;

    // Client Wi-Fi overhead factor - ~25% overhead for direct client connections
    private const double ClientWifiOverheadFactor = 0.75;

    /// <summary>
    /// Wi-Fi idle mode link rate in Kbps. When a wireless link has no active
    /// traffic, APs report the management frame rate (exactly 6 Mbps) as the link rate.
    /// This is not a real throughput rate and should be treated as "unknown".
    /// </summary>
    private const long WifiIdle6MbpsKbps = 6000;
    private const long WifiIdle8MbpsKbps = 8000;

    /// <summary>
    /// Returns the rate if it's not an idle management frame rate, otherwise 0.
    /// Wi-Fi radios report exactly 6 or 8 Mbps when idle (management frame rates),
    /// which aren't useful for throughput analysis.
    /// </summary>
    private static long FilterIdleRate(long rateKbps) =>
        rateKbps is WifiIdle6MbpsKbps or WifiIdle8MbpsKbps ? 0 : rateKbps;

    // Mesh backhaul overhead factor - ~45% overhead due to half-duplex, retransmits, etc.
    private const double MeshBackhaulOverheadFactor = 0.55;

    // WAN overhead factor - same as wired (6% overhead)
    private const double WanOverheadFactor = 0.94;

    /// <summary>
    /// Known gateway inter-VLAN routing throughput limits (Mbps).
    /// These are empirical values from real-world testing.
    /// </summary>
    private static readonly Dictionary<string, int> GatewayRoutingLimits = new(StringComparer.OrdinalIgnoreCase)
    {
        // USG series
        { "USG-3P", 850 },
        { "USG", 850 },
        { "UniFi Security Gateway", 850 },
        { "USG-Pro-4", 2400 },
        { "UniFi Security Gateway Pro", 2400 },

        // UDM series
        { "UDM", 960 },
        { "UniFi Dream Machine", 960 },
        { "UDM-Pro", 9500 },
        { "UniFi Dream Machine Pro", 9500 },
        { "UDM-SE", 9500 },
        { "UniFi Dream Machine SE", 9500 },

        // UCG series
        { "UCG-Ultra", 2400 },
        { "UniFi Cloud Gateway Ultra", 2400 },
        { "UCG-Max", 2400 },
        { "UniFi Cloud Gateway Max", 2400 },
        { "UCG-Fiber", 9800 },
        { "UniFi Cloud Gateway Fiber", 9800 },
    };

    /// <param name="isRemoteSite">
    /// True when this analyzer serves a site other than the one this process runs on.
    /// A remote site's analyzer must never fall back to this host's identity (HOST_IP
    /// or local interface addresses) for server position discovery - those addresses
    /// belong to the central server's network, never the remote site's, and can
    /// coincidentally match an unrelated client there.
    /// </param>
    /// <param name="hostnameResolver">
    /// Resolves a target hostname from the site's own vantage. Null asks this host's resolver,
    /// which is the wrong view of a LAN name when the site is reached through its agent.
    /// </param>
    public NetworkPathAnalyzer(
        IUniFiClientProvider clientProvider,
        IMemoryCache cache,
        ILoggerFactory loggerFactory,
        bool isRemoteSite = false,
        Func<string, CancellationToken, Task<System.Net.IPAddress[]>>? hostnameResolver = null,
        Func<string, bool>? tailnetPeer = null)
    {
        _clientProvider = clientProvider;
        _cache = cache;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<NetworkPathAnalyzer>();
        _isRemoteSite = isRemoteSite;
        _hostnameResolver = hostnameResolver;
        _tailnetPeer = tailnetPeer;
    }

    /// <summary>Whether the site's tailnet device list holds an address; null when none is configured.</summary>
    private readonly Func<string, bool>? _tailnetPeer;

    /// <summary>
    /// Invalidates the cached topology so the next call fetches fresh data from the API.
    /// </summary>
    public void InvalidateTopologyCache()
    {
        _cache.Remove(TopologyCacheKey);
        _cache.Remove(ServerPositionCacheKey);
        _cache.Remove(RawDevicesCacheKey);
        _cache.Remove(GlobalSwitchSettingsCacheKey);
        _logger.LogDebug("Topology cache invalidated");
    }

    /// <summary>
    /// Discovers the server's position in the network topology.
    /// The server is the machine running this application (the iperf3 server).
    /// </summary>
    /// <param name="sourceIp">Optional source IP (from iperf3 output). If provided, uses this directly.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task<ServerPosition?> DiscoverServerPositionAsync(
        string? sourceIp = null,
        CancellationToken cancellationToken = default)
    {
        // If sourceIp is provided, don't use cache (it's specific to this test)
        // Otherwise check cache
        if (string.IsNullOrEmpty(sourceIp) && _cache.TryGetValue(ServerPositionCacheKey, out ServerPosition? cached))
        {
            return cached;
        }

        _logger.LogInformation("Discovering server position in network topology");

        // Determine which IP(s) to search for
        // Priority: HOST_IP env var > sourceIp from iperf3 > interface enumeration
        // HOST_IP takes priority because on Docker port-mapping mode (macOS), the iperf3
        // sourceIp will be the container's internal IP which isn't visible to UniFi.
        // A remote site's analyzer skips both HOST_IP and interface enumeration: they
        // identify THIS host, which is never on the remote site's network, and can
        // coincidentally match an unrelated client there. Callers pass the on-site
        // endpoint (the agent's LAN IP) as sourceIp instead.
        List<string> localIps;
        var hostIpOverride = _isRemoteSite ? null : Environment.GetEnvironmentVariable("HOST_IP");
        if (!string.IsNullOrWhiteSpace(hostIpOverride))
        {
            // Admin has explicitly configured the server IP - use it
            localIps = new List<string> { hostIpOverride.Trim() };
            _logger.LogDebug("Using HOST_IP override: {Ip}", hostIpOverride);
        }
        else if (!string.IsNullOrEmpty(sourceIp))
        {
            // Use the specific source IP from iperf3 output - this is the actual IP used
            localIps = new List<string> { sourceIp };
            _logger.LogDebug("Using source IP from iperf3: {Ip}", sourceIp);
        }
        else if (_isRemoteSite)
        {
            _logger.LogWarning("No source IP provided for remote-site server position discovery");
            return null;
        }
        else
        {
            // Fall back to interface enumeration (shared utility handles HOST_IP check internally)
            localIps = NetworkUtilities.GetAllLocalIpAddresses();
            if (localIps.Count == 0)
            {
                _logger.LogWarning("Could not determine local IP addresses");
                return null;
            }
            _logger.LogDebug("Auto-detected local IP addresses: {Ips}", string.Join(", ", localIps));
        }

        // Get topology
        var topology = await GetTopologyAsync(cancellationToken);
        if (topology == null)
        {
            _logger.LogWarning("Could not retrieve network topology");
            return null;
        }

        // Find this server in the client list - search in priority order
        DiscoveredClient? serverClient = null;
        foreach (var ip in localIps)
        {
            serverClient = topology.Clients.FirstOrDefault(c =>
                c.IpAddress.Equals(ip, StringComparison.OrdinalIgnoreCase));
            if (serverClient != null)
                break;
        }

        if (serverClient == null)
        {
            // Not a client - the iperf3 endpoint may be the gateway itself (an
            // agent-on-gateway install), and the gateway never appears in the
            // client list. Match the searched IPs against the gateway device's
            // reported IP (UniFi puts its WAN address there) and each LAN
            // network's gateway address (ip_subnet is "<gateway-ip>/<prefix>"),
            // and anchor the position at the gateway device when they line up:
            // SwitchMac stays null because the gateway is the topology root, so
            // BuildHopList walks target -> switches -> gateway and stops there.
            // Only for an explicit sourceIp (a measured test endpoint): the
            // interface-enumeration fallback can contain local bridge gateways
            // (e.g. Docker's 172.17.0.1) that could coincide with a site subnet,
            // and a transient client-list miss must stay a retryable error there,
            // never a cached gateway anchor.
            var gatewayDevice = topology.Devices.FirstOrDefault(d => d.Type == DeviceType.Gateway);
            if (gatewayDevice != null && !string.IsNullOrEmpty(sourceIp))
            {
                var lanGatewayIps = topology.Networks
                    .Where(n => !n.IsWan && !string.IsNullOrEmpty(n.IpSubnet))
                    .Select(n => n.IpSubnet!.Split('/')[0])
                    .ToList();
                var matchedLanIp = localIps.FirstOrDefault(ip => lanGatewayIps.Contains(ip, StringComparer.OrdinalIgnoreCase));
                var matchesGateway = matchedLanIp != null
                    || localIps.Any(ip => ip.Equals(gatewayDevice.IpAddress, StringComparison.OrdinalIgnoreCase));
                if (matchesGateway)
                {
                    // Prefer a LAN-side address for display - the WAN IP is
                    // meaningless as a LAN path source.
                    var displayIp = matchedLanIp ?? lanGatewayIps.FirstOrDefault() ?? gatewayDevice.IpAddress;
                    var gatewayNetwork = FindNetworkByIp(topology.Networks, displayIp);
                    var gatewayPosition = new ServerPosition
                    {
                        IpAddress = displayIp,
                        Mac = gatewayDevice.Mac,
                        Name = gatewayDevice.Name,
                        SwitchMac = null,
                        NetworkId = gatewayNetwork?.Id,
                        NetworkName = gatewayNetwork?.Name,
                        VlanId = gatewayNetwork?.VlanId,
                        IsWired = true,
                        IsGateway = true,
                        DiscoveredAt = DateTime.UtcNow
                    };
                    _logger.LogInformation("Server position: the gateway itself ({Name}, {Ip}) - gateway-resident server",
                        gatewayDevice.Name, displayIp);
                    return gatewayPosition;
                }
            }

            _logger.LogWarning("Server not found in UniFi client list. Local IPs: {Ips}", string.Join(", ", localIps));
            return null;
        }

        // Find the switch it's connected to
        DiscoveredDevice? connectedSwitch = null;
        if (!string.IsNullOrEmpty(serverClient.ConnectedToDeviceMac))
        {
            connectedSwitch = topology.Devices.FirstOrDefault(d =>
                d.Mac.Equals(serverClient.ConnectedToDeviceMac, StringComparison.OrdinalIgnoreCase));
        }

        // Get network info (use effective network ID which considers virtual network override)
        var network = topology.Networks.FirstOrDefault(n =>
            n.Id == serverClient.EffectiveNetworkId || n.Name == serverClient.Network);

        // If network not found by ID but we have a VLAN number, try matching by VLAN
        if (network == null && serverClient.Vlan.HasValue)
        {
            network = topology.Networks.FirstOrDefault(n => n.VlanId == serverClient.Vlan.Value);
        }

        var position = new ServerPosition
        {
            IpAddress = serverClient.IpAddress,
            Mac = serverClient.Mac,
            Name = serverClient.Name,
            Hostname = serverClient.Hostname,
            SwitchMac = serverClient.ConnectedToDeviceMac,
            SwitchName = connectedSwitch?.Name,
            SwitchModel = connectedSwitch?.FriendlyModelName,
            SwitchPort = serverClient.SwitchPort,
            NetworkId = serverClient.EffectiveNetworkId,
            NetworkName = network?.Name ?? serverClient.Network,
            VlanId = network?.VlanId,
            IsWired = serverClient.IsWired,
            DiscoveredAt = DateTime.UtcNow
        };

        _logger.LogInformation("Server position: {Ip} on {Switch} port {Port} ({Network})",
            position.IpAddress, position.SwitchName ?? "unknown", position.SwitchPort, position.NetworkName);

        // Only cache if we auto-detected (sourceIp was null) - specific IPs are per-test
        if (string.IsNullOrEmpty(sourceIp))
        {
            _cache.Set(ServerPositionCacheKey, position, ServerPositionCacheDuration);
        }

        return position;
    }

    /// <summary>
    /// Calculates the network path from the server to a target device or client.
    /// If retryOnFailure is true and target not found or data stale, invalidates cache and retries once.
    /// </summary>
    /// <param name="targetHost">Target hostname or IP</param>
    /// <param name="sourceIp">Optional source IP (from iperf3 output). If null, auto-detects.</param>
    /// <param name="retryOnFailure">If true, retry once with fresh topology when target not found</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public Task<NetworkPath> CalculatePathAsync(
        string targetHost,
        string? sourceIp = null,
        bool retryOnFailure = true,
        string? wanIp = null,
        string? resolvedWanGroup = null,
        CancellationToken cancellationToken = default)
        => CalculatePathAsync(targetHost, sourceIp, retryOnFailure, priorSnapshot: null, wanIp: wanIp, resolvedWanGroup: resolvedWanGroup, cancellationToken);

    /// <summary>
    /// Calculates the network path from the server to a target device or client.
    /// Uses the provided snapshot to compare wireless rates and pick the highest values.
    /// </summary>
    /// <param name="targetHost">Target hostname or IP</param>
    /// <param name="sourceIp">Optional source IP (from iperf3 output). If null, auto-detects.</param>
    /// <param name="retryOnFailure">If true, retry once with fresh topology when target not found</param>
    /// <param name="priorSnapshot">Optional snapshot of wireless rates captured earlier in the test</param>
    /// <param name="wanIp">Optional WAN IP to match against gateway WAN ports for speed selection</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task<NetworkPath> CalculatePathAsync(
        string targetHost,
        string? sourceIp,
        bool retryOnFailure,
        WirelessRateSnapshot? priorSnapshot,
        string? wanIp = null,
        string? resolvedWanGroup = null,
        CancellationToken cancellationToken = default,
        string? forceApMac = null)
    {
        var path = new NetworkPath
        {
            DestinationHost = targetHost
        };

        try
        {
            // Get server position - use provided sourceIp if available
            var serverPosition = await DiscoverServerPositionAsync(sourceIp, cancellationToken);
            if (serverPosition == null)
            {
                path.IsValid = false;
                path.ErrorMessage = NetworkPath.ServerPositionNotFoundError;
                return path;
            }

            path.SourceHost = serverPosition.IpAddress;
            path.SourceMac = serverPosition.Mac;
            path.SourceVlanId = serverPosition.VlanId;
            path.SourceNetworkName = serverPosition.NetworkName;

            // Get topology
            var topology = await GetTopologyAsync(cancellationToken);
            if (topology == null)
            {
                path.IsValid = false;
                path.ErrorMessage = "Could not retrieve network topology";
                return path;
            }

            // Find target - could be a UniFi device or a client
            var targetDevice = FindDevice(topology, targetHost);
            var targetClient = targetDevice == null ? FindClient(topology, targetHost) : null;

            // If not found, try DNS resolution and search by IP
            string? resolvedIp = null;
            if (targetDevice == null && targetClient == null)
            {
                resolvedIp = await ResolveHostnameAsync(targetHost);
                if (!string.IsNullOrEmpty(resolvedIp) && resolvedIp != targetHost)
                {
                    _logger.LogDebug("Resolved {Host} to {Ip}, searching topology by IP", targetHost, resolvedIp);
                    targetDevice = FindDevice(topology, resolvedIp);
                    targetClient = targetDevice == null ? FindClient(topology, resolvedIp) : null;
                }
            }

            if (targetDevice == null && targetClient == null)
            {
                // Check if it's an external IP (VPN or public internet)
                // If so, use the gateway as the target device.
                // Use the resolved IP when target was a hostname (IsExternalIp requires a valid IP).
                var ipToCheck = resolvedIp ?? targetHost;
                if (IsExternalIp(ipToCheck, topology))
                {
                    targetDevice = topology.Devices.FirstOrDefault(d => d.Type == DeviceType.Gateway);
                    path.IsExternalPath = true;
                    // Update DestinationHost to the resolved IP so DetectAndCreateVpnHop()
                    // can parse it (it requires a valid IP address, not a hostname)
                    if (!string.IsNullOrEmpty(resolvedIp))
                        path.DestinationHost = resolvedIp;
                    _logger.LogDebug("External IP {Ip} - using gateway as target", ipToCheck);
                }

                if (targetDevice == null)
                {
                    _logger.LogDebug("Target {Host} not found in topology ({ClientCount} clients, {DeviceCount} devices)",
                        targetHost, topology.Clients.Count, topology.Devices.Count);

                    path.IsValid = false;
                    path.ErrorMessage = $"Target '{targetHost}' not found in network topology";

                    // Retry with fresh topology if enabled
                    if (retryOnFailure)
                    {
                        _logger.LogDebug("Target not found, invalidating topology cache and retrying");
                        InvalidateTopologyCache();
                        return await CalculatePathAsync(targetHost, sourceIp, retryOnFailure: false, wanIp: wanIp, resolvedWanGroup: resolvedWanGroup, cancellationToken: cancellationToken);
                    }

                    return path;
                }
            }

            // Set destination info
            if (targetDevice != null)
            {
                path.DestinationMac = targetDevice.Mac;
                // Try to find network by device IP
                var deviceNetwork = FindNetworkByIp(topology.Networks, targetDevice.IpAddress);
                if (deviceNetwork != null)
                {
                    path.DestinationVlanId = deviceNetwork.VlanId;
                    path.DestinationNetworkName = deviceNetwork.Name;
                }
            }
            else if (targetClient != null)
            {
                path.DestinationMac = targetClient.Mac;
                // Use effective network ID which considers virtual network override
                var clientNetwork = topology.Networks.FirstOrDefault(n =>
                    n.Id == targetClient.EffectiveNetworkId || n.Name == targetClient.Network);
                // If not found by ID, try matching by VLAN number
                if (clientNetwork == null && targetClient.Vlan.HasValue)
                {
                    clientNetwork = topology.Networks.FirstOrDefault(n => n.VlanId == targetClient.Vlan.Value);
                }
                path.DestinationVlanId = clientNetwork?.VlanId ?? targetClient.Vlan;
                path.DestinationNetworkName = clientNetwork?.Name ?? targetClient.Network;
            }

            if (RequiresRouting(path, serverPosition.IsGateway))
            {
                path.RequiresRouting = true;
                var gateway = topology.Devices.FirstOrDefault(d => d.Type == DeviceType.Gateway);
                if (gateway != null)
                {
                    path.GatewayDevice = gateway.Name;
                    path.GatewayModel = gateway.FriendlyModelName;
                }

                _logger.LogInformation("Inter-VLAN routing detected: {SrcNetwork} (VLAN {SrcVlan}) -> {DstNetwork} (VLAN {DstVlan})",
                    path.SourceNetworkName, path.SourceVlanId, path.DestinationNetworkName, path.DestinationVlanId);
            }

            // Mark target device type (affects insight generation)
            path.TargetIsGateway = targetDevice?.Type == DeviceType.Gateway;
            path.TargetIsAccessPoint = targetDevice?.Type == DeviceType.AccessPoint;
            path.TargetIsCellularModem = targetDevice?.Type == DeviceType.CellularModem;

            // Get raw devices for port speed lookup
            var rawDevices = await GetRawDevicesAsync(cancellationToken);

            // Build the hop list
            BuildHopList(path, serverPosition, targetDevice, targetClient, topology, rawDevices, priorSnapshot, wanIp, resolvedWanGroup, forceApMac);

            // Check if BuildHopList marked the path invalid due to stale data (retry if enabled)
            if (!path.IsValid && retryOnFailure &&
                path.ErrorMessage?.Contains("not yet available", StringComparison.OrdinalIgnoreCase) == true)
            {
                _logger.LogDebug("Stale client data detected, invalidating topology cache and retrying");
                InvalidateTopologyCache();
                return await CalculatePathAsync(targetHost, sourceIp, retryOnFailure: false, priorSnapshot, wanIp, resolvedWanGroup, cancellationToken);
            }

            // Set MLO status on AP hops based on which WLANs each AP broadcasts
            await SetApMloStatusAsync(path.Hops, cancellationToken);

            // Enrich hops with device settings (jumbo frames, flow control, HW accel)
            await EnrichDeviceSettingsAsync(path.Hops, rawDevices, cancellationToken);

            // Annotate LAG membership on hop ports
            AnnotateLagMembership(path.Hops, rawDevices);

            // Calculate bottleneck
            CalculateBottleneck(path);

            _logger.LogInformation("Path calculated: {Source} -> {Dest}, {HopCount} hops, max {MaxMbps} Mbps, routing: {Routing}",
                path.SourceHost, path.DestinationHost, path.Hops.Count,
                path.TheoreticalMaxMbps, path.RequiresRouting);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error calculating path to {Target}", targetHost);
            path.IsValid = false;
            path.ErrorMessage = $"Error calculating path: {ex.Message}";
        }

        return path;
    }

    /// <summary>
    /// Calculates the network path for a gateway-direct speed test.
    /// The path is Cloudflare → WAN → Gateway (no LAN hops since the test runs on the gateway).
    /// </summary>
    public async Task<NetworkPath> CalculateGatewayDirectPathAsync(
        string? resolvedWanGroup = null,
        CancellationToken cancellationToken = default)
    {
        var path = new NetworkPath
        {
            DestinationHost = "speed.cloudflare.com",
            IsExternalPath = true,
            TargetIsGateway = true,
        };

        try
        {
            var topology = await GetTopologyAsync(cancellationToken);
            if (topology == null)
            {
                path.IsValid = false;
                path.ErrorMessage = "Could not retrieve network topology";
                return path;
            }

            var gateway = topology.Devices.FirstOrDefault(d => d.Type == DeviceType.Gateway);
            if (gateway == null)
            {
                path.IsValid = false;
                path.ErrorMessage = "Gateway not found in topology";
                return path;
            }

            path.SourceHost = gateway.IpAddress;
            path.SourceMac = gateway.Mac;

            var rawDevices = await GetRawDevicesAsync(cancellationToken);
            var (wanDownloadMbps, wanUploadMbps) = GetWanSpeed(topology, rawDevices, resolvedWanGroup: resolvedWanGroup);
            var wanNetwork = topology.Networks.FirstOrDefault(n =>
                n.IsWan && n.WanNetworkgroup != null &&
                n.WanNetworkgroup.Equals(resolvedWanGroup ?? "WAN", StringComparison.OrdinalIgnoreCase));

            var wanHop = new NetworkHop
            {
                Order = 0,
                Type = HopType.Wan,
                DeviceName = !string.IsNullOrEmpty(wanNetwork?.Name) ? wanNetwork.Name : "WAN",
                IngressSpeedMbps = wanDownloadMbps > 0 ? wanDownloadMbps : Math.Max(wanDownloadMbps, wanUploadMbps),
                EgressSpeedMbps = wanUploadMbps > 0 ? wanUploadMbps : Math.Max(wanDownloadMbps, wanUploadMbps),
                IngressPortName = "WAN",
                EgressPortName = "WAN",
                SmartQueueEnabled = wanNetwork?.WanSmartqEnabled,
                Notes = wanUploadMbps > 0
                    ? $"Gateway direct (WAN: {wanDownloadMbps}/{wanUploadMbps} Mbps)"
                    : "Gateway direct"
            };

            var gatewayModel = UniFiProductDatabase.GetBestProductName(gateway.Model, gateway.Shortname);
            var gatewayHop = new NetworkHop
            {
                Order = 1,
                Type = HopType.Gateway,
                DeviceMac = gateway.Mac,
                DeviceName = gateway.Name,
                DeviceModel = gatewayModel,
                DeviceFirmware = gateway.Firmware,
                DeviceIp = gateway.IpAddress,
                Notes = "Speed test source"
            };

            path.Hops = new List<NetworkHop> { wanHop, gatewayHop };

            // Enrich hops with device settings (jumbo frames, flow control, HW accel)
            await EnrichDeviceSettingsAsync(path.Hops, rawDevices, cancellationToken);

            // Annotate LAG membership on hop ports
            AnnotateLagMembership(path.Hops, rawDevices);

            CalculateBottleneck(path);

            _logger.LogInformation("Gateway direct path: WAN {Down}/{Up} Mbps", wanDownloadMbps, wanUploadMbps);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error calculating gateway direct path");
            path.IsValid = false;
            path.ErrorMessage = $"Error calculating path: {ex.Message}";
        }

        return path;
    }

    // TODO: Consolidate shared topology-walking logic between CalculatePathToGatewayAsync
    // and CalculatePathAsync (client hop building, uplink traversal, VPN detection, enrichment).
    /// <summary>
    /// Calculates the network path from a client to the gateway.
    /// Simplified version of CalculatePathAsync that always traces to the gateway,
    /// with no server chain, common ancestor, or same-switch shortcut logic.
    /// </summary>
    public async Task<NetworkPath> CalculatePathToGatewayAsync(
        string clientIp,
        CancellationToken cancellationToken = default)
    {
        var path = await CalculatePathToGatewayOnceAsync(clientIp, cancellationToken);
        if (path.IsValid || !IsStaleClientMiss(path) || !TryClaimClientMissRefetch())
            return path;
        // A snapshot taken while the client was away misses it for the cache's whole minute after it
        // returns; one fresh topology finds it.
        InvalidateTopologyCache();
        return await CalculatePathToGatewayOnceAsync(clientIp, cancellationToken);
    }

    // One refetch per window across every caller: a client that is really missing must not turn each
    // Client Performance poll into a console round trip.
    private static readonly TimeSpan ClientMissRefetchMinInterval = TimeSpan.FromSeconds(10);
    private long _lastClientMissRefetchTicks;

    private bool TryClaimClientMissRefetch()
    {
        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _lastClientMissRefetchTicks);
        return now - last >= ClientMissRefetchMinInterval.Ticks
            && Interlocked.CompareExchange(ref _lastClientMissRefetchTicks, now, last) == last;
    }

    private static bool IsStaleClientMiss(NetworkPath path) =>
        path.ErrorMessage is { } e
        && (e.Contains("not found in network topology", StringComparison.Ordinal)
            || e.Contains("not yet available", StringComparison.OrdinalIgnoreCase));

    private async Task<NetworkPath> CalculatePathToGatewayOnceAsync(
        string clientIp,
        CancellationToken cancellationToken)
    {
        var path = new NetworkPath
        {
            DestinationHost = clientIp
        };

        try
        {
            var topology = await GetTopologyAsync(cancellationToken);
            if (topology == null)
            {
                path.IsValid = false;
                path.ErrorMessage = "Could not retrieve network topology";
                return path;
            }

            // Find the client
            var targetClient = FindClient(topology, clientIp);
            var targetDevice = targetClient == null ? FindDevice(topology, clientIp) : null;

            if (targetClient == null && targetDevice == null)
            {
                path.IsValid = false;
                path.ErrorMessage = $"Client '{clientIp}' not found in network topology";
                return path;
            }

            // Find gateway
            var gateway = topology.Devices.FirstOrDefault(d => d.Type == DeviceType.Gateway);
            if (gateway == null)
            {
                path.IsValid = false;
                path.ErrorMessage = "Gateway not found in topology";
                return path;
            }

            // Set destination info (the client)
            if (targetClient != null)
            {
                path.DestinationMac = targetClient.Mac;
                var clientNetwork = topology.Networks.FirstOrDefault(n =>
                    n.Id == targetClient.EffectiveNetworkId || n.Name == targetClient.Network);
                if (clientNetwork == null && targetClient.Vlan.HasValue)
                    clientNetwork = topology.Networks.FirstOrDefault(n => n.VlanId == targetClient.Vlan.Value);
                path.DestinationVlanId = clientNetwork?.VlanId ?? targetClient.Vlan;
                path.DestinationNetworkName = clientNetwork?.Name ?? targetClient.Network;
            }
            else if (targetDevice != null)
            {
                path.DestinationMac = targetDevice.Mac;
                var deviceNetwork = FindNetworkByIp(topology.Networks, targetDevice.IpAddress);
                if (deviceNetwork != null)
                {
                    path.DestinationVlanId = deviceNetwork.VlanId;
                    path.DestinationNetworkName = deviceNetwork.Name;
                }
            }

            // Source is the gateway
            path.SourceHost = gateway.IpAddress;
            path.SourceMac = gateway.Mac;

            var rawDevices = await GetRawDevicesAsync(cancellationToken);
            var deviceDict = topology.Devices.ToDictionary(d => d.Mac, d => d, StringComparer.OrdinalIgnoreCase);
            var meshParents = UniFiDiscovery.BuildMeshParentByChild(topology.Devices);
            var hops = new List<NetworkHop>();

            // --- Build client hop (hop 0) ---
            string? currentMac;
            int? currentPort;

            if (targetClient != null)
            {
                currentMac = targetClient.ConnectedToDeviceMac;
                currentPort = targetClient.SwitchPort;

                if (!targetClient.IsWired && string.IsNullOrEmpty(currentMac))
                {
                    _logger.LogWarning("Wireless client {Name} ({Ip}) has no AP MAC - data may be stale",
                        targetClient.Name ?? targetClient.Hostname, targetClient.IpAddress);
                    path.IsValid = false;
                    path.ErrorMessage = "Wireless client connection data not yet available from UniFi";
                    return path;
                }

                var hop = new NetworkHop
                {
                    Order = 0,
                    Type = targetClient.IsWired ? HopType.Client : HopType.WirelessClient,
                    DeviceMac = targetClient.Mac,
                    DeviceName = targetClient.Label,
                    DeviceIp = targetClient.IpAddress,
                    Notes = targetClient.IsWired ? "Client (wired)" : $"Client ({targetClient.ConnectionType})"
                };

                if (!targetClient.IsWired)
                {
                    long currentTxKbps, currentRxKbps;

                    if (targetClient.IsMlo && targetClient.MloLinks?.Count > 0)
                    {
                        currentTxKbps = targetClient.MloLinks.Sum(l => l.TxRateKbps ?? 0);
                        currentRxKbps = targetClient.MloLinks.Sum(l => l.RxRateKbps ?? 0);
                    }
                    else
                    {
                        currentTxKbps = targetClient.TxRate;
                        currentRxKbps = targetClient.RxRate;
                    }

                    var txMbps = (int)(currentTxKbps / 1000);
                    var rxMbps = (int)(currentRxKbps / 1000);

                    hop.IngressSpeedMbps = txMbps;
                    hop.EgressSpeedMbps = rxMbps;
                    hop.IsWirelessEgress = true;
                    hop.IsWirelessIngress = true;
                    hop.WirelessEgressBand = targetClient.Radio;
                    hop.WirelessIngressBand = targetClient.Radio;
                }
                else if (!string.IsNullOrEmpty(currentMac) && currentPort.HasValue)
                {
                    int portSpeed = GetPortSpeedFromRawDevices(rawDevices, currentMac, currentPort);
                    hop.EgressSpeedMbps = portSpeed;
                    hop.IngressSpeedMbps = portSpeed;
                    hop.EgressPort = currentPort;
                    hop.IngressPort = currentPort;
                }

                hops.Add(hop);
            }
            else
            {
                // Target is a device (e.g. an AP) - use its uplink
                var targetDerived = TryGetContradictedClaim(targetDevice!, meshParents, out var targetClaim);
                currentMac = EffectiveUplinkMac(targetDevice!, meshParents);
                currentPort = targetDerived ? null : targetDevice!.UplinkPort;

                var deviceModel = UniFiProductDatabase.GetBestProductName(targetDevice!.Model, targetDevice.Shortname);
                var deviceHop = new NetworkHop
                {
                    Order = 0,
                    Type = GetHopType(targetDevice.Type),
                    DeviceMac = targetDevice.Mac,
                    DeviceName = targetDevice.Name,
                    DeviceModel = deviceModel,
                    DeviceFirmware = targetDevice.Firmware,
                    DeviceIp = targetDevice.IpAddress,
                    IngressPort = currentPort,
                    EgressPort = currentPort,
                    Notes = "Target device"
                };

                if (targetDerived)
                {
                    // The hop's only link is the mesh backhaul the parent described; mirror its
                    // egress mapping onto ingress (same radio link both ways for the target hop).
                    ApplyDerivedMeshEgress(deviceHop, targetClaim);
                    deviceHop.IngressPortName = "wireless mesh";
                    deviceHop.IsWirelessIngress = true;
                    deviceHop.IngressSpeedMbps = deviceHop.EgressSpeedMbps;
                }
                else if (targetDevice.UplinkType?.Equals("wireless", StringComparison.OrdinalIgnoreCase) == true
                    && targetDevice.UplinkSpeedMbps > 0)
                {
                    deviceHop.IngressSpeedMbps = targetDevice.UplinkSpeedMbps;
                    deviceHop.EgressSpeedMbps = targetDevice.UplinkSpeedMbps;
                    deviceHop.IngressPortName = "wireless mesh";
                    deviceHop.EgressPortName = "wireless mesh";
                    deviceHop.IsWirelessIngress = true;
                    deviceHop.IsWirelessEgress = true;
                    deviceHop.WirelessIngressBand = targetDevice.UplinkRadioBand;
                    deviceHop.WirelessEgressBand = targetDevice.UplinkRadioBand;
                    deviceHop.WirelessChannel = targetDevice.UplinkChannel;
                    deviceHop.WirelessSignalDbm = targetDevice.UplinkSignalDbm;
                    deviceHop.WirelessNoiseDbm = targetDevice.UplinkNoiseDbm;
                    var txKbps = FilterIdleRate(targetDevice.UplinkTxRateKbps);
                    var rxKbps = FilterIdleRate(targetDevice.UplinkRxRateKbps);
                    deviceHop.WirelessTxRateMbps = txKbps > 0 ? (int)(txKbps / 1000) : null;
                    deviceHop.WirelessRxRateMbps = rxKbps > 0 ? (int)(rxKbps / 1000) : null;
                    var mloAggregate = ApplySelfReportedMloOverlay(deviceHop, targetDevice, meshParents);
                    if (mloAggregate.HasValue)
                    {
                        deviceHop.IngressSpeedMbps = mloAggregate.Value;
                        deviceHop.EgressSpeedMbps = mloAggregate.Value;
                    }
                }
                else if (!string.IsNullOrEmpty(currentMac) && currentPort.HasValue)
                {
                    deviceHop.IngressSpeedMbps = GetPortSpeedFromRawDevices(rawDevices, currentMac, currentPort);
                    // Skip for gateways: their LocalUplinkPort is the WAN port, not a LAN-side link.
                    if (deviceHop.IngressSpeedMbps == 0 && targetDevice.LocalUplinkPort.HasValue
                        && targetDevice.Type != DeviceType.Gateway)
                    {
                        deviceHop.IngressSpeedMbps = GetPortSpeedFromRawDevices(rawDevices, targetDevice.Mac, targetDevice.LocalUplinkPort);
                    }
                    deviceHop.EgressSpeedMbps = deviceHop.IngressSpeedMbps;
                }

                // Ingress/egress ports belong to the upstream device
                if (!string.IsNullOrEmpty(currentMac) && deviceDict.TryGetValue(currentMac, out var uplinkDev))
                {
                    deviceHop.IngressPortDeviceName = uplinkDev.Name;
                    deviceHop.EgressPortDeviceName = uplinkDev.Name;
                }

                hops.Add(deviceHop);
            }

            // --- Follow uplinks to gateway ---
            int hopOrder = 1;
            int maxHops = 10;
            // A device whose reported uplink points back down its own branch turns the walk into a
            // loop, and the hop cap turns that into a path that repeats the same two devices until
            // it runs out. Stop at the repeat instead: the path so far is the true part of it.
            var walked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            while (!string.IsNullOrEmpty(currentMac) && hopOrder < maxHops)
            {
                if (!walked.Add(currentMac))
                {
                    _logger.LogDebug(
                        "Path walk looped at {Mac}; stopping - its reported uplink points back into the path", currentMac);
                    break;
                }
                if (!deviceDict.TryGetValue(currentMac, out var device))
                    break;

                bool isGateway = device.Type == DeviceType.Gateway;
                bool isWirelessUplink = device.UplinkType?.Equals("wireless", StringComparison.OrdinalIgnoreCase) == true
                    && device.UplinkSpeedMbps > 0;

                int ingressSpeed = GetPortSpeedFromRawDevices(rawDevices, currentMac, currentPort);
                // If this device has no port table (e.g., AP with empty port_table),
                // use the previous hop's egress speed (same physical link, same negotiated speed).
                // Never borrow from a wireless client hop: that egress is a Wi-Fi rate, not a port
                // speed, and it is read before the snapshot pass raises the client hop's rates, so
                // a stale copy lands here with no wireless flags, wins bottleneck selection, and
                // reports a ceiling the test itself can beat. The Wi-Fi link is the client hop's.
                if (ingressSpeed == 0 && hops.Count > 0 && hops[^1].EgressSpeedMbps > 0
                    && hops[^1].Type != HopType.WirelessClient)
                {
                    ingressSpeed = hops[^1].EgressSpeedMbps;
                }
                string? ingressPortName = GetPortName(rawDevices, currentMac, currentPort);

                var hop = new NetworkHop
                {
                    Order = hopOrder,
                    Type = GetHopType(device.Type),
                    DeviceMac = device.Mac,
                    DeviceName = device.Name,
                    DeviceModel = UniFiProductDatabase.GetBestProductName(device.Model, device.Shortname),
                    DeviceFirmware = device.Firmware,
                    DeviceIp = device.IpAddress,
                    IngressPort = currentPort,
                    IngressPortName = ingressPortName,
                    IngressSpeedMbps = ingressSpeed
                };

                var hasDerivedClaim = TryGetContradictedClaim(device, meshParents, out var derivedClaim);

                if (isGateway)
                {
                    // Gateway is the end of the path - no egress needed
                    hop.Notes = "Gateway";
                }
                else if (hasDerivedClaim)
                {
                    ApplyDerivedMeshEgress(hop, derivedClaim);
                }
                else if (!string.IsNullOrEmpty(device.UplinkMac))
                {
                    if (isWirelessUplink)
                    {
                        hop.EgressPort = device.UplinkPort;
                        hop.EgressSpeedMbps = device.UplinkSpeedMbps;
                        hop.EgressPortName = "wireless mesh";
                        hop.IsWirelessEgress = true;
                        hop.WirelessEgressBand = device.UplinkRadioBand;
                        hop.WirelessChannel = device.UplinkChannel;
                        hop.WirelessSignalDbm = device.UplinkSignalDbm;
                        hop.WirelessNoiseDbm = device.UplinkNoiseDbm;
                        var uplinkTx = FilterIdleRate(device.UplinkTxRateKbps);
                        var uplinkRx = FilterIdleRate(device.UplinkRxRateKbps);
                        hop.WirelessTxRateMbps = uplinkTx > 0 ? (int)(uplinkTx / 1000) : null;
                        hop.WirelessRxRateMbps = uplinkRx > 0 ? (int)(uplinkRx / 1000) : null;
                        var mloAggregate = ApplySelfReportedMloOverlay(hop, device, meshParents);
                        if (mloAggregate.HasValue)
                        {
                            hop.EgressSpeedMbps = mloAggregate.Value;
                        }
                    }
                    else
                    {
                        hop.EgressPort = device.UplinkPort;
                        hop.EgressSpeedMbps = GetPortSpeedFromRawDevices(rawDevices, device.UplinkMac, device.UplinkPort);
                        // If upstream device has no port table (e.g., AP with empty port_table),
                        // fall back to local device's uplink port speed (same physical link, same negotiated speed).
                        // Skip for gateways: their LocalUplinkPort is the WAN port, not a LAN-side link.
                        if (hop.EgressSpeedMbps == 0 && device.LocalUplinkPort.HasValue && !isGateway)
                        {
                            hop.EgressSpeedMbps = GetPortSpeedFromRawDevices(rawDevices, device.Mac, device.LocalUplinkPort);
                        }
                        hop.EgressPortName = GetPortName(rawDevices, device.UplinkMac, device.UplinkPort);

                        // Egress port is on the upstream device
                        if (deviceDict.TryGetValue(device.UplinkMac, out var egressOwner))
                            hop.EgressPortDeviceName = egressOwner.Name;
                    }
                }

                hops.Add(hop);

                if (isGateway)
                    break;

                currentMac = EffectiveUplinkMac(device, meshParents);
                // A contradicted uplink's port is on the wrong link; the mesh parent has no port.
                currentPort = hasDerivedClaim ? null : device.UplinkPort;
                hopOrder++;
            }

            // Check for VPN hops
            var vpnHop = DetectAndCreateVpnHop(clientIp, topology, rawDevices);
            if (vpnHop != null)
            {
                vpnHop.Order = -1;
                hops.Add(vpnHop);
                path.IsExternalPath = true;
            }

            path.Hops = hops.OrderBy(h => h.Order).ToList();

            // Set MLO status on AP hops
            await SetApMloStatusAsync(path.Hops, cancellationToken);

            // Enrich hops with device settings
            await EnrichDeviceSettingsAsync(path.Hops, rawDevices, cancellationToken);

            // Annotate LAG membership on hop ports
            AnnotateLagMembership(path.Hops, rawDevices);

            // Calculate bottleneck
            CalculateBottleneck(path);

            _logger.LogInformation("Path to gateway calculated: {Client} -> gateway, {HopCount} hops, max {MaxMbps} Mbps",
                clientIp, path.Hops.Count, path.TheoreticalMaxMbps);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error calculating path to gateway for {Client}", clientIp);
            path.IsValid = false;
            path.ErrorMessage = $"Error calculating path: {ex.Message}";
        }

        return path;
    }

    /// <summary>
    /// Calculates the network path for a WAN client speed test (OpenSpeedTestWan).
    /// Builds: WAN → Gateway → switches → (AP →) Client by combining a WAN hop
    /// with the CalculatePathToGatewayAsync result.
    /// </summary>
    public async Task<NetworkPath> CalculateWanClientPathAsync(
        string clientIp,
        string? sourceIp = null,
        WirelessRateSnapshot? priorSnapshot = null,
        string? resolvedWanGroup = null,
        CancellationToken cancellationToken = default)
    {
        // A remote client on a gateway-terminated VPN is in no client list: its test runs in over the WAN, through
        // the gateway, and back out. Tailscale is left alone: whether its test crossed this site is not recorded.
        var remote = await TryCalculateRemoteWanClientPathAsync(clientIp, resolvedWanGroup, cancellationToken);
        if (remote != null)
            return remote;

        // Get the LAN path (client → gateway) and apply snapshot for stable WiFi rates
        var path = await CalculatePathToGatewayAsync(clientIp, cancellationToken);

        // Apply snapshot rates to wireless hops (CalculatePathToGatewayAsync doesn't support snapshots natively)
        // Covers both WiFi client hops and wireless mesh backhaul hops
        if (priorSnapshot != null && path.IsValid)
        {
            foreach (var hop in path.Hops)
            {
                if (hop.Type == HopType.WirelessClient && !string.IsNullOrEmpty(hop.DeviceMac))
                {
                    if (priorSnapshot.ClientRates.TryGetValue(hop.DeviceMac, out var clientRates))
                    {
                        var snapshotTxMbps = (int)(clientRates.TxKbps / 1000);
                        var snapshotRxMbps = (int)(clientRates.RxKbps / 1000);
                        if (snapshotTxMbps > hop.IngressSpeedMbps)
                            hop.IngressSpeedMbps = snapshotTxMbps;
                        if (snapshotRxMbps > hop.EgressSpeedMbps)
                            hop.EgressSpeedMbps = snapshotRxMbps;
                    }

                    // Apply WiFiman band/channel if available (more realtime than stat/sta)
                    if (priorSnapshot.WiFiManData.TryGetValue(clientIp, out var wifimanInfo))
                    {
                        if (!string.IsNullOrEmpty(wifimanInfo.Band))
                        {
                            hop.WirelessIngressBand = wifimanInfo.Band;
                            hop.WirelessEgressBand = wifimanInfo.Band;
                        }
                        if (wifimanInfo.Channel.HasValue)
                            hop.WirelessChannel = wifimanInfo.Channel;
                    }
                }

                // Mesh backhaul hops (wireless AP uplinks) - rates are in WirelessTxRateMbps/WirelessRxRateMbps
                // Matches BuildHopList pattern: FilterIdleRate, then max(current, snapshot)
                if (hop.IsWirelessEgress && hop.Type != HopType.WirelessClient && !string.IsNullOrEmpty(hop.DeviceMac))
                {
                    if (priorSnapshot.MeshUplinkRates.TryGetValue(hop.DeviceMac, out var meshRates))
                    {
                        var snapshotTxKbps = FilterIdleRate(meshRates.TxKbps);
                        var snapshotRxKbps = FilterIdleRate(meshRates.RxKbps);
                        var snapshotTxMbps = snapshotTxKbps > 0 ? (int)(snapshotTxKbps / 1000) : 0;
                        var snapshotRxMbps = snapshotRxKbps > 0 ? (int)(snapshotRxKbps / 1000) : 0;
                        if (snapshotTxMbps > (hop.WirelessTxRateMbps ?? 0))
                            hop.WirelessTxRateMbps = snapshotTxMbps;
                        if (snapshotRxMbps > (hop.WirelessRxRateMbps ?? 0))
                            hop.WirelessRxRateMbps = snapshotRxMbps;
                    }
                }
            }
        }
        if (!path.IsValid || path.Hops.Count == 0)
            return path;

        // Build WAN hop from topology
        try
        {
            var topology = await GetTopologyAsync(cancellationToken);
            if (topology == null)
                return path;

            var rawDevices = await GetRawDevicesAsync(cancellationToken);
            var (wanDownloadMbps, wanUploadMbps) = GetWanSpeed(topology, rawDevices, resolvedWanGroup: resolvedWanGroup);

            var wanNetwork = topology.Networks.FirstOrDefault(n =>
                n.IsWan && n.WanNetworkgroup != null &&
                n.WanNetworkgroup.Equals(resolvedWanGroup ?? "WAN", StringComparison.OrdinalIgnoreCase))
                ?? topology.Networks.FirstOrDefault(n => n.IsPrimaryWan);

            var wanHop = new NetworkHop
            {
                Order = -1,
                Type = HopType.Wan,
                DeviceName = !string.IsNullOrEmpty(wanNetwork?.Name) ? wanNetwork.Name : "WAN",
                IngressSpeedMbps = wanDownloadMbps > 0 ? wanDownloadMbps : Math.Max(wanDownloadMbps, wanUploadMbps),
                EgressSpeedMbps = wanUploadMbps > 0 ? wanUploadMbps : Math.Max(wanDownloadMbps, wanUploadMbps),
                IngressPortName = "WAN",
                EgressPortName = "WAN",
                SmartQueueEnabled = wanNetwork?.WanSmartqEnabled,
                Notes = wanUploadMbps > 0
                    ? $"External speed test (WAN: {wanDownloadMbps}/{wanUploadMbps} Mbps)"
                    : "External speed test server"
            };

            // Reverse the LAN hops (Client → ... → Gateway becomes Gateway → ... → Client)
            // then prepend WAN hop so final order is: WAN → Gateway → ... → Client.
            // Swap ingress/egress on WIRED hops since traffic direction is reversed.
            // Wireless hops keep TX/RX as-is - they are physical properties of the radio link.
            path.Hops.Reverse();
            for (int i = 0; i < path.Hops.Count; i++)
            {
                var hop = path.Hops[i];
                hop.Order = i + 1;

                if (hop.Type == HopType.WirelessClient)
                {
                    // WiFi client: TX/RX rates are physical link properties, don't swap
                    // Just swap the port numbers/names for display order consistency
                    (hop.IngressPort, hop.EgressPort) = (hop.EgressPort, hop.IngressPort);
                    (hop.IngressPortName, hop.EgressPortName) = (hop.EgressPortName, hop.IngressPortName);
                    (hop.IngressPortDeviceName, hop.EgressPortDeviceName) = (hop.EgressPortDeviceName, hop.IngressPortDeviceName);
                }
                else
                {
                    // Wired hops: swap ingress <-> egress (ports, speeds, wireless flags, bands)
                    (hop.IngressPort, hop.EgressPort) = (hop.EgressPort, hop.IngressPort);
                    (hop.IngressPortName, hop.EgressPortName) = (hop.EgressPortName, hop.IngressPortName);
                    (hop.IngressSpeedMbps, hop.EgressSpeedMbps) = (hop.EgressSpeedMbps, hop.IngressSpeedMbps);
                    (hop.IsWirelessIngress, hop.IsWirelessEgress) = (hop.IsWirelessEgress, hop.IsWirelessIngress);
                    (hop.WirelessIngressBand, hop.WirelessEgressBand) = (hop.WirelessEgressBand, hop.WirelessIngressBand);
                    (hop.IngressPortDeviceName, hop.EgressPortDeviceName) = (hop.EgressPortDeviceName, hop.IngressPortDeviceName);
                }
            }

            wanHop.Order = 0;
            path.Hops.Insert(0, wanHop);
            path.IsExternalPath = true;

            // Reset bottleneck flags from CalculatePathToGatewayAsync's initial calculation,
            // then recalculate with the WAN hop included
            foreach (var hop in path.Hops)
                hop.IsBottleneck = false;
            CalculateBottleneck(path);

            _logger.LogInformation("WAN client path calculated: WAN -> {Client}, {HopCount} hops, WAN {Down}/{Up} Mbps",
                clientIp, path.Hops.Count, wanDownloadMbps, wanUploadMbps);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to add WAN hop to client path, returning LAN-only path");
        }

        return path;
    }

    private async Task<NetworkPath?> TryCalculateRemoteWanClientPathAsync(
        string clientIp, string? resolvedWanGroup, CancellationToken cancellationToken)
    {
        try
        {
            var topology = await GetTopologyAsync(cancellationToken);
            if (topology == null || FindClient(topology, clientIp) != null || FindDevice(topology, clientIp) != null)
                return null;
            var rawDevices = await GetRawDevicesAsync(cancellationToken);
            var path = BuildRemoteWanClientPath(clientIp, topology, rawDevices, resolvedWanGroup);
            if (path == null)
                return null;

            await EnrichDeviceSettingsAsync(path.Hops, rawDevices, cancellationToken);
            AnnotateLagMembership(path.Hops, rawDevices);
            CalculateBottleneck(path);
            _logger.LogInformation("WAN client path calculated for remote {Type} client {Client}: WAN -> gateway -> VPN",
                path.Hops[^1].Type, clientIp);
            return path;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Remote WAN client path failed for {Client}; falling back to the LAN path", clientIp);
            return null;
        }
    }

    /// <summary>
    /// The path of a Client WAN Test from a Teleport or remote-user VPN client: WAN, then the gateway that terminates
    /// the tunnel, then the VPN hop for the client. Null for any other client, Tailscale included.
    /// </summary>
    internal NetworkPath? BuildRemoteWanClientPath(
        string clientIp, NetworkTopology topology, Dictionary<string, UniFiDeviceResponse> rawDevices, string? resolvedWanGroup)
    {
        if (ClassifyVpnClient(clientIp, topology, _tailnetPeer) is not (HopType.Teleport or HopType.Vpn))
            return null;
        var gateway = topology.Devices.FirstOrDefault(d => d.Type == DeviceType.Gateway);
        var vpnHop = DetectAndCreateVpnHop(clientIp, topology, rawDevices, resolvedWanGroup: resolvedWanGroup);
        if (gateway == null || vpnHop == null)
            return null;

        var (wanDownloadMbps, wanUploadMbps) = GetWanSpeed(topology, rawDevices, resolvedWanGroup: resolvedWanGroup);
        var wanNetwork = topology.Networks.FirstOrDefault(n =>
                n.IsWan && n.WanNetworkgroup != null &&
                n.WanNetworkgroup.Equals(resolvedWanGroup ?? "WAN", StringComparison.OrdinalIgnoreCase))
            ?? topology.Networks.FirstOrDefault(n => n.IsPrimaryWan);

        var wanHop = new NetworkHop
        {
            Order = 0,
            Type = HopType.Wan,
            DeviceName = !string.IsNullOrEmpty(wanNetwork?.Name) ? wanNetwork.Name : "WAN",
            IngressSpeedMbps = wanDownloadMbps > 0 ? wanDownloadMbps : Math.Max(wanDownloadMbps, wanUploadMbps),
            EgressSpeedMbps = wanUploadMbps > 0 ? wanUploadMbps : Math.Max(wanDownloadMbps, wanUploadMbps),
            IngressPortName = "WAN",
            EgressPortName = "WAN",
            SmartQueueEnabled = wanNetwork?.WanSmartqEnabled,
            Notes = wanUploadMbps > 0
                ? $"External speed test (WAN: {wanDownloadMbps}/{wanUploadMbps} Mbps)"
                : "External speed test server"
        };
        var gatewayHop = new NetworkHop
        {
            Order = 1,
            Type = HopType.Gateway,
            DeviceMac = gateway.Mac,
            DeviceName = gateway.Name,
            DeviceModel = UniFiProductDatabase.GetBestProductName(gateway.Model, gateway.Shortname),
            DeviceFirmware = gateway.Firmware,
            DeviceIp = gateway.IpAddress,
            Notes = "Terminates the VPN tunnel"
        };
        vpnHop.Order = 2;

        return new NetworkPath
        {
            DestinationHost = clientIp,
            SourceHost = gateway.IpAddress,
            SourceMac = gateway.Mac,
            IsExternalPath = true,
            Hops = [wanHop, gatewayHop, vpnHop]
        };
    }

    /// <summary>
    /// Analyzes a speed test result against the calculated network path.
    /// </summary>
    /// <param name="path">The network path to the target device</param>
    /// <param name="fromDeviceMbps">Measured upload speed (device to server) in Mbps</param>
    /// <param name="toDeviceMbps">Measured download speed (server to device) in Mbps</param>
    /// <param name="fromDeviceRetransmits">TCP retransmits in upload direction (optional)</param>
    /// <param name="toDeviceRetransmits">TCP retransmits in download direction (optional)</param>
    /// <param name="fromDeviceBytes">Bytes transferred from device (optional, for retransmit %)</param>
    /// <param name="toDeviceBytes">Bytes transferred to device (optional, for retransmit %)</param>
    public PathAnalysisResult AnalyzeSpeedTest(
        NetworkPath path,
        double fromDeviceMbps,
        double toDeviceMbps,
        int fromDeviceRetransmits = 0,
        int toDeviceRetransmits = 0,
        long fromDeviceBytes = 0,
        long toDeviceBytes = 0)
    {
        var result = new PathAnalysisResult
        {
            Path = path,
            MeasuredFromDeviceMbps = fromDeviceMbps,
            MeasuredToDeviceMbps = toDeviceMbps,
            FromDeviceRetransmits = fromDeviceRetransmits,
            ToDeviceRetransmits = toDeviceRetransmits,
            FromDeviceBytes = fromDeviceBytes,
            ToDeviceBytes = toDeviceBytes
        };

        if (path.IsValid && path.RealisticMaxMbps > 0)
        {
            result.CalculateEfficiency();
            result.GenerateInsights();
        }
        else
        {
            result.Insights.Add("Path analysis unavailable - cannot grade performance");
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<NetworkTopology?> GetTopologyAsync(CancellationToken cancellationToken = default)
    {
        if (_cache.TryGetValue(TopologyCacheKey, out NetworkTopology? cached))
        {
            return cached;
        }

        // Check if we have a connected client
        if (!_clientProvider.IsConnected || _clientProvider.Client == null)
        {
            _logger.LogWarning("Cannot get topology - not connected to UniFi controller");
            return null;
        }

        // Create a discovery instance with the current client
        var discovery = new UniFiDiscovery(
            _clientProvider.Client,
            _loggerFactory.CreateLogger<UniFiDiscovery>());

        var topology = await discovery.DiscoverTopologyAsync(cancellationToken, useCache: false);

        if (topology != null)
        {
            _cache.Set(TopologyCacheKey, topology, TopologyCacheDuration);
        }

        return topology;
    }

    /// <summary>
    /// Gets raw UniFi device responses with port table data.
    /// </summary>
    private async Task<Dictionary<string, UniFiDeviceResponse>> GetRawDevicesAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(RawDevicesCacheKey, out Dictionary<string, UniFiDeviceResponse>? cached))
        {
            return cached ?? new Dictionary<string, UniFiDeviceResponse>();
        }

        if (!_clientProvider.IsConnected || _clientProvider.Client == null)
        {
            return new Dictionary<string, UniFiDeviceResponse>();
        }

        var devices = await _clientProvider.Client.GetDevicesAsync(cancellationToken);
        var deviceDict = devices?
            .Where(d => !string.IsNullOrEmpty(d.Mac))
            .ToDictionary(d => d.Mac, d => d, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, UniFiDeviceResponse>();

        _cache.Set(RawDevicesCacheKey, deviceDict, RawDevicesCacheDuration);

        return deviceDict;
    }

    /// <summary>
    /// Sets MLO status on AP hops based on which WLANs each AP broadcasts.
    /// </summary>
    private async Task SetApMloStatusAsync(List<NetworkHop> hops, CancellationToken cancellationToken)
    {
        var apHops = hops.Where(h => h.Type == HopType.AccessPoint && !string.IsNullOrEmpty(h.DeviceMac)).ToList();
        if (apHops.Count == 0)
            return;

        if (!_clientProvider.IsConnected || _clientProvider.Client == null)
            return;

        try
        {
            // Get WLAN configs and devices
            var wlanConfigs = await _clientProvider.Client.GetWlanConfigurationsAsync(cancellationToken);
            var devices = await _clientProvider.Client.GetDevicesAsync(cancellationToken);

            // Build lookup of MLO-enabled WLAN names
            var mloEnabledSsids = wlanConfigs
                .Where(w => w.Enabled && w.MloEnabled)
                .Select(w => w.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (mloEnabledSsids.Count == 0)
            {
                // No MLO-enabled WLANs, all APs are false
                foreach (var hop in apHops)
                    hop.MloEnabled = false;
                return;
            }

            // Check each AP's vap_table and Wi-Fi 7 capability
            foreach (var hop in apHops)
            {
                var device = devices.FirstOrDefault(d =>
                    string.Equals(d.Mac, hop.DeviceMac, StringComparison.OrdinalIgnoreCase));

                if (device?.VapTable == null || device.VapTable.Count == 0)
                {
                    hop.MloEnabled = false;
                    continue;
                }

                // AP must be Wi-Fi 7 capable (have at least one radio with is_11be=true) for MLO
                var isWifi7Capable = device.RadioTable?.Any(r => r.Is11Be) == true;
                if (!isWifi7Capable)
                {
                    hop.MloEnabled = false;
                    continue;
                }

                // Check if any broadcast SSID has MLO enabled
                hop.MloEnabled = device.VapTable.Any(vap =>
                    mloEnabledSsids.Contains(vap.Essid));
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to check MLO status for AP hops");
            foreach (var hop in apHops)
                hop.MloEnabled = false;
        }
    }

    /// <summary>
    /// Enriches hops with device-level settings (jumbo frames, flow control, hardware acceleration).
    /// Uses global switch settings with exclusion-aware resolution per device.
    /// </summary>
    private async Task EnrichDeviceSettingsAsync(
        List<NetworkHop> hops,
        Dictionary<string, UniFiDeviceResponse> rawDevices,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!_clientProvider.IsConnected || _clientProvider.Client == null)
                return;

            var deviceHops = hops.Where(h =>
                (h.Type == HopType.Switch || h.Type == HopType.Gateway) &&
                !string.IsNullOrEmpty(h.DeviceMac)).ToList();

            if (deviceHops.Count == 0)
                return;

            if (!_cache.TryGetValue(GlobalSwitchSettingsCacheKey, out GlobalSwitchSettings? settings))
            {
                using var settingsDoc = await _clientProvider.Client.GetSettingsRawAsync(cancellationToken);
                settings = GlobalSwitchSettings.FromSettingsJson(settingsDoc);
                if (settings != null)
                    _cache.Set(GlobalSwitchSettingsCacheKey, settings, GlobalSwitchSettingsCacheDuration);
            }

            foreach (var hop in deviceHops)
            {
                if (!rawDevices.TryGetValue(hop.DeviceMac, out var device))
                    continue;

                if (settings != null)
                {
                    // Jumbo frames and flow control are switch/gateway features.
                    // APs don't have these properties in the API and don't participate
                    // in global switch settings - skip them to avoid false positives.
                    if (hop.Type == HopType.Switch || hop.Type == HopType.Gateway)
                    {
                        hop.JumboFramesEnabled = settings.GetEffectiveJumboFrames(device);
                    }

                    // Flow control is switch-only - gateways and APs don't support it
                    if (hop.Type == HopType.Switch)
                    {
                        hop.FlowControlEnabled = settings.GetEffectiveFlowControl(device);
                    }
                }

                if (hop.Type == HopType.Gateway)
                {
                    hop.HardwareAccelerationEnabled = device.HardwareOffload;
                }
            }

            _logger.LogDebug("Enriched {Count} hops with device settings", deviceHops.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enrich hops with device settings");
        }
    }

    /// <summary>
    /// Annotate hops with LAG membership info by checking each hop's ingress/egress ports
    /// against the device port tables. Purely additive - only sets new LAG fields, never
    /// modifies existing hop data.
    /// </summary>
    private void AnnotateLagMembership(List<NetworkHop> hops, Dictionary<string, UniFiDeviceResponse> rawDevices)
    {
        foreach (var hop in hops)
        {
            if (string.IsNullOrEmpty(hop.DeviceMac) || !rawDevices.TryGetValue(hop.DeviceMac, out var device))
                continue;

            if (device.PortTable == null || device.PortTable.Count == 0)
                continue;

            // Check ingress port for LAG
            if (hop.IngressPort.HasValue)
            {
                var lagInfo = GetLagMemberInfo(device.PortTable, hop.IngressPort.Value);
                if (lagInfo.HasValue)
                {
                    hop.IsLagIngress = true;
                    hop.LagIngressMemberCount = lagInfo.Value.MemberCount;
                    hop.LagIngressMemberSpeedMbps = lagInfo.Value.MemberSpeedMbps;
                }
            }

            // Check egress port for LAG
            if (hop.EgressPort.HasValue)
            {
                var lagInfo = GetLagMemberInfo(device.PortTable, hop.EgressPort.Value);
                if (lagInfo.HasValue)
                {
                    hop.IsLagEgress = true;
                    hop.LagEgressMemberCount = lagInfo.Value.MemberCount;
                    hop.LagEgressMemberSpeedMbps = lagInfo.Value.MemberSpeedMbps;
                }
            }
        }
    }

    /// <summary>
    /// Returns LAG member info for a port if it's part of a LAG group.
    /// </summary>
    private static (int MemberCount, int MemberSpeedMbps)? GetLagMemberInfo(List<SwitchPort> portTable, int portIdx)
    {
        var port = portTable.FirstOrDefault(p => p.PortIdx == portIdx);
        if (port == null)
            return null;

        // Port is a LAG child
        if (port.AggregatedBy.HasValue)
        {
            var parent = portTable.FirstOrDefault(p => p.PortIdx == port.AggregatedBy.Value);
            var siblings = portTable.Where(p => p.AggregatedBy == port.AggregatedBy.Value).ToList();
            var memberCount = siblings.Count + (parent != null ? 1 : 0);
            var memberSpeed = parent?.Speed ?? siblings.FirstOrDefault(s => s.Up)?.Speed ?? 0;
            return memberCount > 1 ? (memberCount, memberSpeed) : null;
        }

        // Port is a LAG parent
        var children = portTable.Where(p => p.AggregatedBy == portIdx).ToList();
        if (children.Count > 0)
        {
            var memberCount = children.Count + 1; // parent + children
            var memberSpeed = port.Speed;
            return (memberCount, memberSpeed);
        }

        return null;
    }

    /// <summary>
    /// The uplink to follow out of a device. A parent naming it in the parent's downlink_table
    /// outranks the device's own uplink field, which can be stale after a reboot - it has been
    /// seen naming a switch that actually hangs off the device, which walks the path back down
    /// its own branch and repeats a pair of hops until the budget runs out.
    /// </summary>
    /// <param name="device">Device being left.</param>
    /// <param name="meshParents">Parent claims for the site, by child MAC.</param>
    private static string? EffectiveUplinkMac(
        DiscoveredDevice device,
        IReadOnlyDictionary<string, UniFiDiscovery.MeshParentClaim> meshParents) =>
        meshParents.TryGetValue(device.Mac, out var claim) ? claim.ParentMac : device.UplinkMac;

    /// <summary>
    /// The parent claim to substitute for a stale uplink block: present only when a parent's
    /// downlink_table names this device AND the device's own uplink disagrees (empty or a
    /// different device). The hop out of the device is then a mesh backhaul whose only rate
    /// source is the claim - every Uplink* field on the device describes the link it was wrong
    /// about and must not be shown as this hop's.
    /// </summary>
    private static bool TryGetContradictedClaim(
        DiscoveredDevice device,
        IReadOnlyDictionary<string, UniFiDiscovery.MeshParentClaim> meshParents,
        out UniFiDiscovery.MeshParentClaim claim) =>
        meshParents.TryGetValue(device.Mac, out claim) && claim.Contradicts(device.UplinkMac);

    /// <summary>
    /// Marks a hop's egress as the mesh backhaul described by a parent claim. The claim is the
    /// parent's perspective, so its rates map inverted (parent RX = this device transmitting);
    /// band, channel and signal live on the missing half and stay unknown.
    /// </summary>
    private static void ApplyDerivedMeshEgress(NetworkHop hop, UniFiDiscovery.MeshParentClaim claim)
    {
        hop.EgressPort = null;
        hop.EgressPortName = "wireless mesh";
        hop.IsWirelessEgress = true;
        var txKbps = FilterIdleRate(claim.RxRateKbps);
        var rxKbps = FilterIdleRate(claim.TxRateKbps);
        hop.EgressSpeedMbps = txKbps > 0 ? (int)(txKbps / 1000) : 0;
        hop.WirelessTxRateMbps = txKbps > 0 ? (int)(txKbps / 1000) : null;
        hop.WirelessRxRateMbps = rxKbps > 0 ? (int)(rxKbps / 1000) : null;
        ApplyMloBackhaulDetail(hop, claim);
    }

    /// <summary>
    /// Attaches the per-link MLO breakdown of a parent claim to a hop, flipped to the child's
    /// perspective (the parent transmitting is the child receiving). Signal stays the parent's
    /// reading. Rates on the hop itself are the caller's concern; this only records the flag
    /// and the links for display.
    /// </summary>
    private static void ApplyMloBackhaulDetail(NetworkHop hop, UniFiDiscovery.MeshParentClaim claim)
    {
        if (!claim.IsMlo || claim.Links.Count == 0) return;
        hop.IsMloMeshBackhaul = true;
        hop.MeshMloLinks = claim.Links.Select(l => new MeshBackhaulLink
        {
            Band = l.Radio,
            Channel = l.Channel,
            WidthMhz = l.WidthMhz,
            SignalDbm = l.Signal,
            TxRateMbps = l.RxRateKbps > 0 ? (int)(l.RxRateKbps / 1000) : null,
            RxRateMbps = l.TxRateKbps > 0 ? (int)(l.TxRateKbps / 1000) : null,
        }).ToList();
    }

    /// <summary>
    /// Marks a mesh hop the child described itself as MLO and attaches its per-link breakdown.
    /// The child's own uplink.mlo_links is the source: each link with the signal as the child
    /// measures it, and the hop's rates (the uplink's top-level tx/rx) already sum those links.
    /// A child that reports no links falls back to the agreeing parent's claim: its links,
    /// flipped, and its per-link sum overlaid without lowering a rate already on the hop.
    /// Returns the aggregate child-toward-parent Mbps (the hop's egress), or null when the hop
    /// is not MLO.
    /// </summary>
    private static int? ApplySelfReportedMloOverlay(
        NetworkHop hop,
        DiscoveredDevice device,
        IReadOnlyDictionary<string, UniFiDiscovery.MeshParentClaim> meshParents)
    {
        var claimIsMlo = meshParents.TryGetValue(device.Mac, out var claim)
            && !claim.Contradicts(device.UplinkMac)
            && claim.IsMlo && claim.Links.Count > 0;

        if (device.UplinkMloLinks.Count > 0 && (device.UplinkIsMlo || claimIsMlo))
        {
            hop.IsMloMeshBackhaul = true;
            hop.MeshMloLinks = device.UplinkMloLinks.Select(l => new MeshBackhaulLink
            {
                Band = l.Band,
                Channel = l.Channel,
                WidthMhz = l.WidthMhz,
                SignalDbm = l.SignalDbm,
                TxRateMbps = l.TxRateMbps,
                RxRateMbps = l.RxRateMbps,
            }).ToList();
            return hop.WirelessTxRateMbps;
        }

        if (!claimIsMlo) return null;

        ApplyMloBackhaulDetail(hop, claim);
        // The child measures its own STA link, so its signal outranks the parent's for
        // that link; the other links are only reported by the parent.
        if (hop.MeshMloLinks != null && device.UplinkSignalDbm.HasValue)
        {
            var ownLink = hop.MeshMloLinks.FirstOrDefault(l =>
                string.Equals(l.Band, device.UplinkRadioBand, StringComparison.OrdinalIgnoreCase));
            if (ownLink != null) ownLink.SignalDbm = device.UplinkSignalDbm;
        }
        // Never lower a rate already on the hop: a load-time snapshot may have caught a link
        // negotiated higher than the parent's table shows.
        var txKbps = FilterIdleRate(claim.RxRateKbps);
        var rxKbps = FilterIdleRate(claim.TxRateKbps);
        if (txKbps > 0) hop.WirelessTxRateMbps = Math.Max(hop.WirelessTxRateMbps ?? 0, (int)(txKbps / 1000));
        if (rxKbps > 0) hop.WirelessRxRateMbps = Math.Max(hop.WirelessRxRateMbps ?? 0, (int)(rxKbps / 1000));
        return txKbps > 0 ? hop.WirelessTxRateMbps : null;
    }

    /// <summary>
    /// Gets the port speed for a specific port on a device.
    /// Returns the LAG aggregate speed when the port is part of a Link Aggregation Group.
    /// </summary>
    private int GetPortSpeedFromRawDevices(
        Dictionary<string, UniFiDeviceResponse> rawDevices,
        string? deviceMac,
        int? portIndex)
    {
        if (string.IsNullOrEmpty(deviceMac) || !portIndex.HasValue)
        {
            return 0;
        }

        if (!rawDevices.TryGetValue(deviceMac, out var device))
        {
            return 0;
        }

        if (device.PortTable == null || device.PortTable.Count == 0)
        {
            return 0;
        }

        var port = device.PortTable.FirstOrDefault(p => p.PortIdx == portIndex.Value);
        if (port == null)
        {
            _logger.LogDebug("Port {Port} not found in port table for {Device}", portIndex.Value, device.Name);
            return 0;
        }

        int speed = GetLagAggregateSpeed(device.PortTable, portIndex.Value);

        // Log LAG membership details for debugging (guarded to avoid allocations in hot path)
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            if (port.AggregatedBy.HasValue)
            {
                var parent = device.PortTable.FirstOrDefault(p => p.PortIdx == port.AggregatedBy.Value);
                var siblings = device.PortTable.Where(p => p.AggregatedBy == port.AggregatedBy.Value).ToList();
                _logger.LogDebug("Port {Port} on {Device}: LAG child (aggregated_by={Parent}, lag_idx={LagIdx}), " +
                    "members: {Members} = {Speed} Mbps aggregate",
                    portIndex.Value, device.Name, port.AggregatedBy.Value, port.LagIdx,
                    FormatLagMembers(parent, siblings),
                    speed);
            }
            else
            {
                var children = device.PortTable.Where(p => p.AggregatedBy == portIndex.Value).ToList();
                if (children.Count > 0)
                {
                    _logger.LogDebug("Port {Port} on {Device}: LAG parent (lag_idx={LagIdx}), " +
                        "members: {Members} = {Speed} Mbps aggregate",
                        portIndex.Value, device.Name, children[0].LagIdx,
                        FormatLagMembers(port, children),
                        speed);
                }
                else
                {
                    _logger.LogDebug("Port {Port} on {Device}: no LAG membership, speed {Speed} Mbps",
                        portIndex.Value, device.Name, speed);
                }
            }
        }

        return speed;
    }

    private static string FormatLagMembers(SwitchPort? parent, List<SwitchPort> children)
    {
        var parts = new List<string>();
        if (parent != null)
            parts.Add($"port {parent.PortIdx} ({parent.Speed} Mbps, {(parent.Up ? "Up" : "Down")})");
        foreach (var child in children)
            parts.Add($"port {child.PortIdx} ({child.Speed} Mbps, {(child.Up ? "Up" : "Down")})");
        return string.Join(" + ", parts);
    }

    /// <summary>
    /// Gets the effective speed for a port, accounting for LAG (Link Aggregation Group) membership.
    /// If the port is part of a LAG, returns the sum of all Up member port speeds.
    /// Otherwise returns the individual port speed.
    /// </summary>
    internal static int GetLagAggregateSpeed(List<SwitchPort> portTable, int portIdx)
    {
        var port = portTable.FirstOrDefault(p => p.PortIdx == portIdx);
        if (port == null)
        {
            return 0;
        }

        // Check if this port is a LAG child (aggregated by another port)
        if (port.AggregatedBy.HasValue)
        {
            return SumLagMemberSpeeds(portTable, port.AggregatedBy.Value);
        }

        // Check if this port is a LAG parent (other ports are aggregated by it)
        var children = portTable.Where(p => p.AggregatedBy == portIdx).ToList();
        if (children.Count > 0)
        {
            return SumLagMemberSpeeds(portTable, portIdx);
        }

        // Not part of any LAG - return individual port speed
        return port.Speed;
    }

    /// <summary>
    /// Sums the speeds of all Up members in a LAG group identified by the parent port index.
    /// Includes the parent port itself plus all child ports with matching AggregatedBy.
    /// </summary>
    private static int SumLagMemberSpeeds(List<SwitchPort> portTable, int parentPortIdx)
    {
        var parent = portTable.FirstOrDefault(p => p.PortIdx == parentPortIdx);
        var children = portTable.Where(p => p.AggregatedBy == parentPortIdx);

        int total = 0;

        if (parent is { Up: true })
        {
            total += parent.Speed;
        }

        foreach (var child in children)
        {
            if (child.Up)
            {
                total += child.Speed;
            }
        }

        return total;
    }

    /// <summary>
    /// Resolves a hostname to an IP address via DNS.
    /// Tries bare hostname first, then with common local domain suffixes.
    /// </summary>
    private async Task<string?> ResolveHostnameAsync(string hostname)
    {
        // Skip if it's already an IP address
        if (System.Net.IPAddress.TryParse(hostname, out _))
        {
            return hostname;
        }

        // Try the hostname as-is first, then with common local domain suffixes
        var namesToTry = new List<string> { hostname };
        if (!hostname.Contains('.'))
        {
            // Add common local domain suffixes for bare hostnames
            namesToTry.Add($"{hostname}.local");
            namesToTry.Add($"{hostname}.lan");
            namesToTry.Add($"{hostname}.home");
            namesToTry.Add($"{hostname}.localdomain");
        }

        foreach (var name in namesToTry)
        {
            try
            {
                var addresses = _hostnameResolver != null
                    ? await _hostnameResolver(name, CancellationToken.None)
                    : await System.Net.Dns.GetHostAddressesAsync(name);
                var ipv4 = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (ipv4 != null)
                {
                    _logger.LogDebug("DNS resolved {Hostname} to {Ip}", name, ipv4);
                    return ipv4.ToString();
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug("DNS resolution failed for {Hostname}: {Error}", name, ex.Message);
            }
        }

        _logger.LogWarning("Could not resolve hostname {Hostname} via DNS", hostname);
        return null;
    }

    private static DiscoveredDevice? FindDevice(NetworkTopology topology, string hostOrIp)
    {
        // Direct match on IP, name, or MAC
        var device = topology.Devices.FirstOrDefault(d =>
            d.IpAddress.Equals(hostOrIp, StringComparison.OrdinalIgnoreCase) ||
            d.Name.Equals(hostOrIp, StringComparison.OrdinalIgnoreCase) ||
            d.Mac.Equals(hostOrIp, StringComparison.OrdinalIgnoreCase));

        if (device != null)
            return device;

        // Special case: Gateway devices often have their LAN gateway IPs (192.168.x.1, 10.x.x.1)
        // as DNS entries, but the UniFi API reports a different management IP.
        // If the IP looks like a gateway address, check if there's a gateway device.
        if (System.Net.IPAddress.TryParse(hostOrIp, out var ip))
        {
            var bytes = ip.GetAddressBytes();
            // Check for common gateway patterns: x.x.x.1 (last octet = 1)
            if (bytes.Length == 4 && bytes[3] == 1)
            {
                var gateway = topology.Devices.FirstOrDefault(d => d.Type == DeviceType.Gateway);
                if (gateway != null)
                    return gateway;
            }
        }

        return null;
    }

    private static DiscoveredClient? FindClient(NetworkTopology topology, string hostOrIp)
    {
        return topology.Clients.FirstOrDefault(c =>
            c.IpAddress.Equals(hostOrIp, StringComparison.OrdinalIgnoreCase) ||
            c.Name.Equals(hostOrIp, StringComparison.OrdinalIgnoreCase) ||
            c.Hostname.Equals(hostOrIp, StringComparison.OrdinalIgnoreCase) ||
            c.Mac.Equals(hostOrIp, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Finds which network contains the given IP address based on subnet.
    /// </summary>
    private static NetworkInfo? FindNetworkByIp(List<NetworkInfo> networks, string ipAddress)
    {
        if (string.IsNullOrEmpty(ipAddress) || !System.Net.IPAddress.TryParse(ipAddress, out var ip))
            return null;

        foreach (var network in networks)
        {
            if (string.IsNullOrEmpty(network.IpSubnet))
                continue;

            if (NetworkUtilities.IsIpInSubnet(ip, network.IpSubnet))
                return network;
        }

        return null;
    }

    /// <summary>
    /// Whether the path crosses the gateway for L3 routing: the endpoints differ by VLAN ID,
    /// network name, or /24 subnet. A gateway-resident server terminates the traffic itself,
    /// so the gateway address it answers on can sit in another VLAN without any routing.
    /// </summary>
    internal static bool RequiresRouting(NetworkPath path, bool serverIsGateway)
    {
        if (serverIsGateway)
            return false;

        bool differentVlans = path.SourceVlanId.HasValue && path.DestinationVlanId.HasValue &&
                              path.SourceVlanId != path.DestinationVlanId;
        bool differentNetworks = !string.IsNullOrEmpty(path.SourceNetworkName) &&
                                 !string.IsNullOrEmpty(path.DestinationNetworkName) &&
                                 !path.SourceNetworkName.Equals(path.DestinationNetworkName, StringComparison.OrdinalIgnoreCase);
        return differentVlans || differentNetworks || AreDifferentSubnets(path.SourceHost, path.DestinationHost);
    }

    /// <summary>
    /// Checks if two IP addresses are on different /24 subnets.
    /// This is a fallback for detecting inter-VLAN routing when network metadata isn't available.
    /// </summary>
    private static bool AreDifferentSubnets(string ip1, string ip2)
    {
        if (!System.Net.IPAddress.TryParse(ip1, out var addr1) ||
            !System.Net.IPAddress.TryParse(ip2, out var addr2))
            return false;

        var bytes1 = addr1.GetAddressBytes();
        var bytes2 = addr2.GetAddressBytes();

        // Compare first 3 octets (assumes /24 networks, which is typical for home/SMB)
        if (bytes1.Length != 4 || bytes2.Length != 4)
            return false;

        return bytes1[0] != bytes2[0] || bytes1[1] != bytes2[1] || bytes1[2] != bytes2[2];
    }

    internal void BuildHopList(
        NetworkPath path,
        ServerPosition serverPosition,
        DiscoveredDevice? targetDevice,
        DiscoveredClient? targetClient,
        NetworkTopology topology,
        Dictionary<string, UniFiDeviceResponse> rawDevices,
        WirelessRateSnapshot? priorSnapshot = null,
        string? wanIp = null,
        string? resolvedWanGroup = null,
        string? forceApMac = null)
    {
        var hops = new List<NetworkHop>();
        var deviceDict = topology.Devices.ToDictionary(d => d.Mac, d => d, StringComparer.OrdinalIgnoreCase);
        var meshParents = UniFiDiscovery.BuildMeshParentByChild(topology.Devices);

        // Stands in for what topology reported the client was on. The walk uses it exactly as it
        // would the real value, so the whole path above the access point is built normally.
        // Ignored unless it names a wireless client's access point this topology actually knows,
        // so a stale or unknown override can only fall back to today's behavior.
        var targetApMac = targetClient?.ConnectedToDeviceMac;
        if (!string.IsNullOrEmpty(forceApMac)
            && targetClient is { IsWired: false }
            && deviceDict.ContainsKey(forceApMac)
            && !string.Equals(forceApMac, targetApMac, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("Tracing {Name} through {Forced} instead of {Topology}",
                targetClient.Name ?? targetClient.IpAddress, forceApMac, targetApMac ?? "(none)");
            targetApMac = forceApMac;
        }

        // Start from target and trace back to server's switch
        string? currentMac;
        int? currentPort;

        if (targetDevice != null)
        {
            // Target is a UniFi device - use its uplink
            var targetDerived = TryGetContradictedClaim(targetDevice, meshParents, out var targetClaim);
            currentMac = EffectiveUplinkMac(targetDevice, meshParents);
            currentPort = targetDerived ? null : targetDevice.UplinkPort;

            // Add target device as first hop
            var deviceModel = UniFiProductDatabase.GetBestProductName(targetDevice.Model, targetDevice.Shortname);
            _logger.LogDebug("Target device model resolution: Model={Model}, Shortname={Shortname} => DeviceModel={DeviceModel}",
                targetDevice.Model, targetDevice.Shortname, deviceModel);
            var deviceHop = new NetworkHop
            {
                Order = 0,
                Type = GetHopType(targetDevice.Type),
                DeviceMac = targetDevice.Mac,
                DeviceName = targetDevice.Name,
                DeviceModel = deviceModel,
                DeviceFirmware = targetDevice.Firmware,
                DeviceIp = targetDevice.IpAddress,
                IngressPort = currentPort,
                EgressPort = currentPort,
                Notes = "Target device"
            };

            // Get uplink speed - use device's uplink speed for wireless mesh, otherwise port speed
            if (targetDerived)
            {
                // The hop's only link is the mesh backhaul the parent described; mirror its
                // egress mapping onto ingress (same radio link both ways for the target hop).
                ApplyDerivedMeshEgress(deviceHop, targetClaim);
                deviceHop.IngressPortName = "wireless mesh";
                deviceHop.IsWirelessIngress = true;
                deviceHop.IngressSpeedMbps = deviceHop.EgressSpeedMbps;
            }
            else if (targetDevice.UplinkType?.Equals("wireless", StringComparison.OrdinalIgnoreCase) == true
                && targetDevice.UplinkSpeedMbps > 0)
            {
                // Wireless mesh uplink - use the reported uplink speed
                deviceHop.IngressSpeedMbps = targetDevice.UplinkSpeedMbps;
                deviceHop.EgressSpeedMbps = targetDevice.UplinkSpeedMbps;
                deviceHop.IngressPortName = "wireless mesh";
                deviceHop.EgressPortName = "wireless mesh";
                deviceHop.IsWirelessIngress = true;
                deviceHop.IsWirelessEgress = true;
                deviceHop.WirelessIngressBand = targetDevice.UplinkRadioBand;
                deviceHop.WirelessEgressBand = targetDevice.UplinkRadioBand;
                deviceHop.WirelessChannel = targetDevice.UplinkChannel;
                deviceHop.WirelessSignalDbm = targetDevice.UplinkSignalDbm;
                deviceHop.WirelessNoiseDbm = targetDevice.UplinkNoiseDbm;
                // Get current rates (Kbps), filtering out idle mode (6 Mbps management frame rate)
                var currentTxKbps = FilterIdleRate(targetDevice.UplinkTxRateKbps);
                var currentRxKbps = FilterIdleRate(targetDevice.UplinkRxRateKbps);

                // Compare with snapshot and use max rates (both are from child AP's perspective)
                if (priorSnapshot?.MeshUplinkRates.TryGetValue(targetDevice.Mac, out var snapshotRates) == true)
                {
                    var origTxKbps = currentTxKbps;
                    var origRxKbps = currentRxKbps;
                    currentTxKbps = Math.Max(currentTxKbps, FilterIdleRate(snapshotRates.TxKbps));
                    currentRxKbps = Math.Max(currentRxKbps, FilterIdleRate(snapshotRates.RxKbps));
                    _logger.LogDebug("Mesh device {Name}: Using max rates - Tx={Tx}Kbps (current={CurTx}, snapshot={SnapTx}), Rx={Rx}Kbps (current={CurRx}, snapshot={SnapRx})",
                        targetDevice.Name, currentTxKbps, origTxKbps, snapshotRates.TxKbps, currentRxKbps, origRxKbps, snapshotRates.RxKbps);
                }

                deviceHop.WirelessTxRateMbps = currentTxKbps > 0 ? (int)(currentTxKbps / 1000) : null;
                deviceHop.WirelessRxRateMbps = currentRxKbps > 0 ? (int)(currentRxKbps / 1000) : null;

                var mloAggregate = ApplySelfReportedMloOverlay(deviceHop, targetDevice, meshParents);
                if (mloAggregate.HasValue)
                {
                    deviceHop.IngressSpeedMbps = mloAggregate.Value;
                    deviceHop.EgressSpeedMbps = mloAggregate.Value;
                }

                _logger.LogDebug("Wireless mesh device {Name}: UplinkType={UplinkType}, TxRate={Tx}Mbps, RxRate={Rx}Mbps, Band={Band}, Ch={Ch}, Signal={Sig}dBm",
                    targetDevice.Name, targetDevice.UplinkType,
                    deviceHop.WirelessTxRateMbps, deviceHop.WirelessRxRateMbps,
                    targetDevice.UplinkRadioBand ?? "null", targetDevice.UplinkChannel, targetDevice.UplinkSignalDbm);
            }
            else if (!string.IsNullOrEmpty(currentMac) && currentPort.HasValue)
            {
                // Wired uplink - get port speed from upstream switch
                deviceHop.IngressSpeedMbps = GetPortSpeedFromRawDevices(rawDevices, currentMac, currentPort);
                // If upstream device has no port table (e.g., AP with empty port_table),
                // fall back to local device's uplink port speed (same physical link, same negotiated speed).
                // Skip for gateways: their LocalUplinkPort is the WAN port, not a LAN-side link.
                if (deviceHop.IngressSpeedMbps == 0 && targetDevice.LocalUplinkPort.HasValue
                    && targetDevice.Type != DeviceType.Gateway)
                {
                    deviceHop.IngressSpeedMbps = GetPortSpeedFromRawDevices(rawDevices, targetDevice.Mac, targetDevice.LocalUplinkPort);
                }
                deviceHop.EgressSpeedMbps = deviceHop.IngressSpeedMbps;
            }

            // Ingress/egress ports belong to the upstream device, not this target device
            if (!string.IsNullOrEmpty(currentMac) && deviceDict.TryGetValue(currentMac, out var uplinkDevice))
            {
                deviceHop.IngressPortDeviceName = uplinkDevice.Name;
                deviceHop.EgressPortDeviceName = uplinkDevice.Name;
            }

            hops.Add(deviceHop);
        }
        else if (targetClient != null)
        {
            // Target is a client - start from its connected device
            currentMac = targetApMac;
            currentPort = targetClient.SwitchPort;

            // Warn if wireless client has no AP MAC - indicates stale data from UniFi API
            if (!targetClient.IsWired && string.IsNullOrEmpty(currentMac))
            {
                _logger.LogWarning("Wireless client {Name} ({Ip}) has no AP MAC - UniFi API data may be stale. Path will be incomplete.",
                    targetClient.Name ?? targetClient.Hostname, targetClient.IpAddress);
                path.IsValid = false;
                path.ErrorMessage = "Wireless client connection data not yet available from UniFi";
                return; // Don't build incomplete path - caller should retry
            }

            var hop = new NetworkHop
            {
                Order = 0,
                Type = targetClient.IsWired ? HopType.Client : HopType.WirelessClient,
                DeviceMac = targetClient.Mac,
                DeviceName = targetClient.Label,
                DeviceIp = targetClient.IpAddress,
                Notes = targetClient.IsWired ? "Target client (wired)" : $"Target client ({targetClient.ConnectionType})"
            };

            if (!targetClient.IsWired)
            {
                long currentTxKbps, currentRxKbps;

                // For MLO clients, sum speeds from all links
                if (targetClient.IsMlo && targetClient.MloLinks?.Count > 0)
                {
                    currentTxKbps = targetClient.MloLinks.Sum(l => l.TxRateKbps ?? 0);
                    currentRxKbps = targetClient.MloLinks.Sum(l => l.RxRateKbps ?? 0);
                    _logger.LogDebug("MLO client {Name}: Summed TxRate={Tx}Kbps, RxRate={Rx}Kbps from {Links} links",
                        targetClient.Name ?? targetClient.IpAddress, currentTxKbps, currentRxKbps, targetClient.MloLinks.Count);
                }
                else
                {
                    // Single-link wireless - use reported rates
                    currentTxKbps = targetClient.TxRate;
                    currentRxKbps = targetClient.RxRate;
                }

                // Compare with snapshot and use max rates (both are from client's perspective)
                // Only use snapshot if client is still connected to the same AP (no roaming)
                if (priorSnapshot?.ClientRates.TryGetValue(targetClient.Mac, out var snapshotRates) == true)
                {
                    // Check if client roamed to a different AP between snapshot and now.
                    // If roamed, skip the snapshot entirely - rates from the old AP aren't comparable
                    // to the new AP (different signal, channel, interference conditions).
                    // For site surveys, the current AP is where the user IS, so current rates
                    // are the accurate representation of their actual position.
                    if (!string.IsNullOrEmpty(snapshotRates.ApMac) &&
                        !string.Equals(snapshotRates.ApMac, targetApMac, StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogDebug("Wireless client {Name}: Skipping snapshot - client roamed from {SnapAp} to {CurAp}",
                            targetClient.Name ?? targetClient.IpAddress, snapshotRates.ApMac, targetApMac);
                    }
                    else
                    {
                        var origTxKbps = currentTxKbps;
                        var origRxKbps = currentRxKbps;
                        currentTxKbps = Math.Max(currentTxKbps, snapshotRates.TxKbps);
                        currentRxKbps = Math.Max(currentRxKbps, snapshotRates.RxKbps);
                        _logger.LogDebug("Wireless client {Name}: Using max rates - Tx={Tx}Kbps (current={CurTx}, snapshot={SnapTx}), Rx={Rx}Kbps (current={CurRx}, snapshot={SnapRx})",
                            targetClient.Name ?? targetClient.IpAddress, currentTxKbps, origTxKbps, snapshotRates.TxKbps, currentRxKbps, origRxKbps, snapshotRates.RxKbps);
                    }
                }

                var txMbps = (int)(currentTxKbps / 1000);
                var rxMbps = (int)(currentRxKbps / 1000);

                // Preserve directional rates for asymmetric Wi-Fi links:
                // - IngressSpeedMbps = TX rate (AP transmits to client) = limits ToDevice (↑) direction
                // - EgressSpeedMbps = RX rate (AP receives from client) = limits FromDevice (↓) direction
                // Note: Full Wi-Fi data (signal, noise, channel) is stored in Iperf3Result during enrichment
                hop.IngressSpeedMbps = txMbps;
                hop.EgressSpeedMbps = rxMbps;
                hop.IsWirelessEgress = true;
                hop.IsWirelessIngress = true;

                // Use WiFiman band/channel if available (more realtime), otherwise fall back to stat/sta
                var clientIpForWiFiMan = targetClient.IpAddress;
                if (!string.IsNullOrEmpty(clientIpForWiFiMan) &&
                    priorSnapshot?.WiFiManData.TryGetValue(clientIpForWiFiMan, out var wifimanInfo) == true &&
                    !string.IsNullOrEmpty(wifimanInfo.Band))
                {
                    hop.WirelessEgressBand = wifimanInfo.Band;
                    hop.WirelessIngressBand = wifimanInfo.Band;
                    if (wifimanInfo.Channel.HasValue)
                        hop.WirelessChannel = wifimanInfo.Channel;
                }
                else
                {
                    hop.WirelessEgressBand = targetClient.Radio;
                    hop.WirelessIngressBand = targetClient.Radio;
                }
                _logger.LogDebug("Wireless client {Name}: TxRate={Tx}Mbps (ToDevice), RxRate={Rx}Mbps (FromDevice), Radio={Radio}, MLO={IsMlo}",
                    targetClient.Name ?? targetClient.IpAddress, txMbps, rxMbps, hop.WirelessIngressBand ?? "null", targetClient.IsMlo);
            }
            else if (!string.IsNullOrEmpty(currentMac) && currentPort.HasValue)
            {
                // Wired client - get port speed from switch
                // Only set port number, not name, so bottleneck shows "port X" consistently
                int portSpeed = GetPortSpeedFromRawDevices(rawDevices, currentMac, currentPort);
                hop.EgressSpeedMbps = portSpeed;
                hop.IngressSpeedMbps = portSpeed;
                hop.EgressPort = currentPort;
                hop.IngressPort = currentPort;
            }

            hops.Add(hop);
        }
        else
        {
            return; // No target found
        }

        // Build server's uplink chain (for finding path from gateway to server)
        var serverChain = new List<(DiscoveredDevice device, int? port)>();
        if (!string.IsNullOrEmpty(serverPosition.SwitchMac))
        {
            string? chainMac = serverPosition.SwitchMac;
            int? chainPort = serverPosition.SwitchPort;
            int chainHops = 0;

            while (!string.IsNullOrEmpty(chainMac) && chainHops < 10)
            {
                if (deviceDict.TryGetValue(chainMac, out var chainDevice))
                {
                    serverChain.Add((chainDevice, chainPort));
                    chainMac = EffectiveUplinkMac(chainDevice, meshParents);
                    // A contradicted uplink's port is on the wrong link; the mesh parent has no port.
                    chainPort = TryGetContradictedClaim(chainDevice, meshParents, out _) ? null : chainDevice.UplinkPort;
                    chainHops++;
                }
                else
                {
                    break;
                }
            }
        }

        // Special case: target IS the gateway - add server chain directly
        bool targetIsGateway = targetDevice?.Type == DeviceType.Gateway;
        if (targetIsGateway)
        {
            // Gateway is the target, add path from gateway to server
            int hopOrder = 1;
            if (serverChain.Count > 0)
            {
                for (int i = serverChain.Count - 1; i >= 0; i--)
                {
                    var (chainDevice, chainPort) = serverChain[i];

                    // Skip if it's the gateway (already added as target)
                    if (chainDevice.Type == DeviceType.Gateway)
                        continue;

                    // Ingress = upstream-facing port (toward gateway), not downstream chainPort
                    // chainPort is the downstream-facing port (toward server) stored during chain building.
                    // For LAG setups, the upstream port may have different aggregate speed than downstream.
                    int? ingressPort = chainDevice.LocalUplinkPort ?? chainPort;

                    var hop = new NetworkHop
                    {
                        Order = hopOrder++,
                        Type = GetHopType(chainDevice.Type),
                        DeviceMac = chainDevice.Mac,
                        DeviceName = chainDevice.Name,
                        DeviceModel = UniFiProductDatabase.GetBestProductName(chainDevice.Model, chainDevice.Shortname),
                        DeviceFirmware = chainDevice.Firmware,
                        DeviceIp = chainDevice.IpAddress,
                        IngressSpeedMbps = GetPortSpeedFromRawDevices(rawDevices, chainDevice.Mac, ingressPort),
                        IngressPort = ingressPort,
                        IngressPortName = GetPortName(rawDevices, chainDevice.Mac, ingressPort),
                        // Egress = downstream-facing port (toward server)
                        EgressPort = chainPort,
                        EgressSpeedMbps = GetPortSpeedFromRawDevices(rawDevices, chainDevice.Mac, chainPort),
                        EgressPortName = GetPortName(rawDevices, chainDevice.Mac, chainPort),
                        Notes = "Path from gateway"
                    };

                    // Override egress for server's switch (egress to server's specific port)
                    if (chainDevice.Mac.Equals(serverPosition.SwitchMac, StringComparison.OrdinalIgnoreCase))
                    {
                        hop.EgressPort = serverPosition.SwitchPort;
                        hop.EgressSpeedMbps = GetPortSpeedFromRawDevices(rawDevices, chainDevice.Mac, serverPosition.SwitchPort);
                        hop.EgressPortName = GetPortName(rawDevices, chainDevice.Mac, serverPosition.SwitchPort);
                    }

                    hops.Add(hop);
                }
            }
        }
        // Check if both server and target are on the same switch AND same VLAN
        // Inter-VLAN traffic must go through gateway even if on same physical switch
        else if (!string.IsNullOrEmpty(currentMac) &&
                 currentMac.Equals(serverPosition.SwitchMac, StringComparison.OrdinalIgnoreCase) &&
                 !path.RequiresRouting)
        {
            // Both endpoints on same switch - just add the switch as a single hop
            if (deviceDict.TryGetValue(currentMac!, out var switchDevice))
            {
                // Get server's port speed
                int serverPortSpeed = GetPortSpeedFromRawDevices(rawDevices, currentMac, serverPosition.SwitchPort);

                var switchHop = new NetworkHop
                {
                    Order = 1,
                    Type = HopType.Switch,
                    DeviceMac = switchDevice.Mac,
                    DeviceName = switchDevice.Name,
                    DeviceModel = UniFiProductDatabase.GetBestProductName(switchDevice.Model, switchDevice.Shortname),
                    DeviceFirmware = switchDevice.Firmware,
                    DeviceIp = switchDevice.IpAddress,
                    IngressPort = currentPort,
                    IngressPortName = GetPortName(rawDevices, currentMac, currentPort),
                    IngressSpeedMbps = GetPortSpeedFromRawDevices(rawDevices, currentMac, currentPort),
                    EgressPort = serverPosition.SwitchPort,
                    EgressPortName = GetPortName(rawDevices, currentMac, serverPosition.SwitchPort),
                    EgressSpeedMbps = serverPortSpeed,
                    Notes = "Same switch (direct L2 path)"
                };

                hops.Add(switchHop);
            }
        }
        else
        {
            // Trace uplinks from target
            int hopOrder = 1;
            int maxHops = 10;
            // Same loop guard as the client walk above: a self-referencing uplink otherwise
            // repeats a pair of devices for the whole hop budget.
            var walked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool reachedGateway = false;
            int commonAncestorIndex = -1; // Index in serverChain where we found the common ancestor

            // Build a set of server chain MACs for O(1) lookup
            var serverChainMacs = new HashSet<string>(
                serverChain.Select(s => s.device.Mac),
                StringComparer.OrdinalIgnoreCase);

            while (!string.IsNullOrEmpty(currentMac) && hopOrder < maxHops)
            {
                if (!walked.Add(currentMac))
                {
                    _logger.LogDebug(
                        "Path walk looped at {Mac}; stopping - its reported uplink points back into the path", currentMac);
                    break;
                }
                if (!deviceDict.TryGetValue(currentMac, out var device))
                    break;

                // Check if we've reached the server's switch or gateway
                bool isServerSwitch = currentMac.Equals(serverPosition.SwitchMac, StringComparison.OrdinalIgnoreCase);
                bool isGateway = device.Type == DeviceType.Gateway;

                // Check if this device is anywhere in the server's uplink chain (common ancestor)
                // This handles the daisy-chain scenario where server is downstream from client's switch
                bool isInServerChain = serverChainMacs.Contains(currentMac);
                if (isInServerChain && !isServerSwitch)
                {
                    // Find the index in the server chain
                    commonAncestorIndex = serverChain.FindIndex(s =>
                        s.device.Mac.Equals(currentMac, StringComparison.OrdinalIgnoreCase));
                }

                // For inter-VLAN routing: don't stop at server's switch or common ancestor, continue to gateway
                // Traffic must go to gateway for L3 routing even if it passes through server's switch
                bool stopAtServerSwitch = isServerSwitch && !path.RequiresRouting;
                bool stopAtCommonAncestor = commonAncestorIndex >= 0 && !path.RequiresRouting;

                // Check if this device has a wireless uplink (for egress, not ingress)
                bool isWirelessUplink = device.UplinkType?.Equals("wireless", StringComparison.OrdinalIgnoreCase) == true
                    && device.UplinkSpeedMbps > 0;
                var hasDerivedClaim = TryGetContradictedClaim(device, meshParents, out var derivedClaim);

                // Ingress speed comes from the port/connection from the PREVIOUS hop, not this device's uplink
                // For APs after a wireless client, ingress is the client's wireless connection (handled by client hop's egress)
                int ingressSpeed = GetPortSpeedFromRawDevices(rawDevices, currentMac, currentPort);
                // If this device has no port table (e.g., AP with empty port_table),
                // use the previous hop's egress speed (same physical link, same negotiated speed).
                // Never borrow from a wireless client hop: that egress is a Wi-Fi rate, not a port
                // speed, and it is read before the snapshot pass raises the client hop's rates, so
                // a stale copy lands here with no wireless flags, wins bottleneck selection, and
                // reports a ceiling the test itself can beat. The Wi-Fi link is the client hop's.
                if (ingressSpeed == 0 && hops.Count > 0 && hops[^1].EgressSpeedMbps > 0
                    && hops[^1].Type != HopType.WirelessClient)
                {
                    ingressSpeed = hops[^1].EgressSpeedMbps;
                }
                string? ingressPortName = GetPortName(rawDevices, currentMac, currentPort);

                var hop = new NetworkHop
                {
                    Order = hopOrder,
                    Type = GetHopType(device.Type),
                    DeviceMac = device.Mac,
                    DeviceName = device.Name,
                    DeviceModel = UniFiProductDatabase.GetBestProductName(device.Model, device.Shortname),
                    DeviceFirmware = device.Firmware,
                    DeviceIp = device.IpAddress,
                    IngressPort = currentPort,
                    IngressPortName = ingressPortName,
                    IngressSpeedMbps = ingressSpeed
                    // Note: IsWirelessIngress is set by the PREVIOUS hop's egress, not this device's uplink
                };

                if (stopAtServerSwitch)
                {
                    // Same VLAN: traffic exits to server from this switch
                    hop.EgressPort = serverPosition.SwitchPort;
                    hop.EgressSpeedMbps = GetPortSpeedFromRawDevices(rawDevices, currentMac, serverPosition.SwitchPort);
                    hop.EgressPortName = GetPortName(rawDevices, currentMac, serverPosition.SwitchPort);
                }
                else if (stopAtCommonAncestor)
                {
                    // Common ancestor in daisy-chain: traffic goes down to server's switch
                    // Find the next device in the server chain (which uplinks to this device)
                    if (commonAncestorIndex > 0)
                    {
                        var nextInChain = serverChain[commonAncestorIndex - 1];
                        hop.EgressPort = nextInChain.device.UplinkPort;
                        hop.EgressSpeedMbps = GetPortSpeedFromRawDevices(rawDevices, currentMac, nextInChain.device.UplinkPort);
                        hop.EgressPortName = GetPortName(rawDevices, currentMac, nextInChain.device.UplinkPort);
                    }
                }
                else if (hasDerivedClaim)
                {
                    ApplyDerivedMeshEgress(hop, derivedClaim);
                }
                else if (!string.IsNullOrEmpty(device.UplinkMac))
                {
                    // Continue up the chain - check if THIS device has a wireless uplink to its uplink device
                    if (isWirelessUplink)
                    {
                        // This device connects to its uplink via wireless mesh
                        hop.EgressPort = device.UplinkPort;
                        hop.EgressSpeedMbps = device.UplinkSpeedMbps;
                        hop.EgressPortName = "wireless mesh";
                        hop.IsWirelessEgress = true;
                        hop.WirelessEgressBand = device.UplinkRadioBand;
                        // Signal stats come from the device with the wireless uplink
                        hop.WirelessChannel = device.UplinkChannel;
                        hop.WirelessSignalDbm = device.UplinkSignalDbm;
                        hop.WirelessNoiseDbm = device.UplinkNoiseDbm;
                        // Get current rates and compare with snapshot, filtering idle rates
                        var hopTxKbps = FilterIdleRate(device.UplinkTxRateKbps);
                        var hopRxKbps = FilterIdleRate(device.UplinkRxRateKbps);
                        if (priorSnapshot?.MeshUplinkRates.TryGetValue(device.Mac, out var hopSnapshotRates) == true)
                        {
                            hopTxKbps = Math.Max(hopTxKbps, FilterIdleRate(hopSnapshotRates.TxKbps));
                            hopRxKbps = Math.Max(hopRxKbps, FilterIdleRate(hopSnapshotRates.RxKbps));
                        }
                        hop.WirelessTxRateMbps = hopTxKbps > 0 ? (int)(hopTxKbps / 1000) : null;
                        hop.WirelessRxRateMbps = hopRxKbps > 0 ? (int)(hopRxKbps / 1000) : null;
                        var hopMloAggregate = ApplySelfReportedMloOverlay(hop, device, meshParents);
                        if (hopMloAggregate.HasValue)
                        {
                            hop.EgressSpeedMbps = hopMloAggregate.Value;
                        }
                    }
                    else
                    {
                        hop.EgressPort = device.UplinkPort;
                        hop.EgressSpeedMbps = GetPortSpeedFromRawDevices(rawDevices, device.UplinkMac, device.UplinkPort);
                        // If upstream device has no port table (e.g., AP with empty port_table),
                        // fall back to local device's uplink port speed (same physical link, same negotiated speed).
                        // Skip for gateways: their LocalUplinkPort is the WAN port, not a LAN-side link.
                        if (hop.EgressSpeedMbps == 0 && device.LocalUplinkPort.HasValue && !isGateway)
                        {
                            hop.EgressSpeedMbps = GetPortSpeedFromRawDevices(rawDevices, device.Mac, device.LocalUplinkPort);
                        }
                        hop.EgressPortName = GetPortName(rawDevices, device.UplinkMac, device.UplinkPort);

                        // Egress port is on the upstream device
                        if (deviceDict.TryGetValue(device.UplinkMac, out var egressOwner))
                            hop.EgressPortDeviceName = egressOwner.Name;
                    }
                }

                hops.Add(hop);

                // Debug: log hop wireless info
                if (hop.IsWirelessIngress || hop.IsWirelessEgress)
                {
                    _logger.LogDebug("Hop {Name}: IsWirelessIngress={WI}, IngressBand={IB}, IsWirelessEgress={WE}, EgressBand={EB}",
                        hop.DeviceName, hop.IsWirelessIngress, hop.WirelessIngressBand ?? "null",
                        hop.IsWirelessEgress, hop.WirelessEgressBand ?? "null");
                }

                if (stopAtServerSwitch)
                    break;

                // Stop at common ancestor for L2 traffic (same VLAN, daisy-chain topology)
                if (stopAtCommonAncestor)
                    break;

                if (isGateway)
                {
                    reachedGateway = true;
                    // Add known gateway routing limits as informational note (don't overwrite link speeds)
                    if (path.RequiresRouting)
                    {
                        if (GatewayRoutingLimits.TryGetValue(device.FriendlyModelName, out int limit) ||
                            GatewayRoutingLimits.TryGetValue(device.Model ?? "", out limit))
                        {
                            hop.Notes = $"L3 routing (inter-VLAN) - {limit / 1000.0:F1} Gbps capacity";
                        }
                        else
                        {
                            hop.Notes = "L3 routing (inter-VLAN)";
                        }
                    }
                    break;
                }

                // Move to next hop
                currentMac = EffectiveUplinkMac(device, meshParents);
                // A contradicted uplink's port is on the wrong link; the mesh parent has no port.
                currentPort = hasDerivedClaim ? null : device.UplinkPort;
                hopOrder++;
            }

            // For L2 daisy-chain: after stopping at common ancestor, add path down to server's switch
            if (commonAncestorIndex >= 0 && !path.RequiresRouting && serverChain.Count > 0)
            {
                // Add server chain from common ancestor down to server's switch
                // Start from commonAncestorIndex - 1 (common ancestor already added) down to 0
                for (int i = commonAncestorIndex - 1; i >= 0; i--)
                {
                    var (chainDevice, chainPort) = serverChain[i];
                    hopOrder++;

                    // Ingress = upstream-facing port (toward common ancestor), not downstream chainPort
                    int? ingressPort = chainDevice.LocalUplinkPort ?? chainPort;

                    var hop = new NetworkHop
                    {
                        Order = hopOrder,
                        Type = GetHopType(chainDevice.Type),
                        DeviceMac = chainDevice.Mac,
                        DeviceName = chainDevice.Name,
                        DeviceModel = UniFiProductDatabase.GetBestProductName(chainDevice.Model, chainDevice.Shortname),
                        DeviceFirmware = chainDevice.Firmware,
                        DeviceIp = chainDevice.IpAddress,
                        IngressPort = ingressPort,
                        IngressPortName = GetPortName(rawDevices, chainDevice.Mac, ingressPort),
                        IngressSpeedMbps = GetPortSpeedFromRawDevices(rawDevices, chainDevice.Mac, ingressPort)
                    };

                    // Set egress based on position in chain
                    if (chainDevice.Mac.Equals(serverPosition.SwitchMac, StringComparison.OrdinalIgnoreCase))
                    {
                        // This is server's switch - egress to server
                        hop.EgressPort = serverPosition.SwitchPort;
                        hop.EgressSpeedMbps = GetPortSpeedFromRawDevices(rawDevices, chainDevice.Mac, serverPosition.SwitchPort);
                        hop.EgressPortName = GetPortName(rawDevices, chainDevice.Mac, serverPosition.SwitchPort);
                    }
                    else if (i > 0)
                    {
                        // There's another switch below - egress to next in chain
                        var nextInChain = serverChain[i - 1];
                        hop.EgressPort = nextInChain.device.UplinkPort;
                        hop.EgressSpeedMbps = GetPortSpeedFromRawDevices(rawDevices, chainDevice.Mac, nextInChain.device.UplinkPort);
                        hop.EgressPortName = GetPortName(rawDevices, chainDevice.Mac, nextInChain.device.UplinkPort);
                    }

                    hops.Add(hop);
                }
            }

            // For inter-VLAN: after reaching gateway, add path from gateway to server
            if (reachedGateway && path.RequiresRouting && serverChain.Count > 0)
            {
                // Add server chain in reverse (from gateway down to server's switch)
                // Note: We DON'T skip devices that appear in target path (except gateway)
                // because traffic actually traverses them twice in inter-VLAN routing
                for (int i = serverChain.Count - 1; i >= 0; i--)
                {
                    var (chainDevice, chainPort) = serverChain[i];

                    // Only skip the gateway (already added)
                    if (chainDevice.Type == DeviceType.Gateway)
                        continue;

                    hopOrder++;

                    // Ingress = upstream-facing port (toward gateway), not downstream chainPort.
                    // LocalUplinkPort correctly identifies the port facing upstream, which may be
                    // part of a LAG (e.g., 2x10G aggregate) vs chainPort which faces downstream.
                    int? ingressPort = chainDevice.LocalUplinkPort ?? chainPort;
                    int ingressSpeed = GetPortSpeedFromRawDevices(rawDevices, chainDevice.Mac, ingressPort);
                    string? ingressPortName = GetPortName(rawDevices, chainDevice.Mac, ingressPort);

                    var hop = new NetworkHop
                    {
                        Order = hopOrder,
                        Type = GetHopType(chainDevice.Type),
                        DeviceMac = chainDevice.Mac,
                        DeviceName = chainDevice.Name,
                        DeviceModel = UniFiProductDatabase.GetBestProductName(chainDevice.Model, chainDevice.Shortname),
                        DeviceFirmware = chainDevice.Firmware,
                        DeviceIp = chainDevice.IpAddress,
                        IngressSpeedMbps = ingressSpeed,
                        IngressPort = ingressPort,
                        IngressPortName = ingressPortName,
                        // Egress = downstream-facing port (toward server)
                        EgressPort = chainPort,
                        EgressSpeedMbps = GetPortSpeedFromRawDevices(rawDevices, chainDevice.Mac, chainPort),
                        EgressPortName = GetPortName(rawDevices, chainDevice.Mac, chainPort),
                        Notes = "Return path from gateway"
                    };

                    // Override egress for server's switch (egress to server's specific port)
                    if (chainDevice.Mac.Equals(serverPosition.SwitchMac, StringComparison.OrdinalIgnoreCase))
                    {
                        hop.EgressPort = serverPosition.SwitchPort;
                        hop.EgressSpeedMbps = GetPortSpeedFromRawDevices(rawDevices, chainDevice.Mac, serverPosition.SwitchPort);
                        hop.EgressPortName = GetPortName(rawDevices, chainDevice.Mac, serverPosition.SwitchPort);
                    }

                    hops.Add(hop);
                }
            }
        }

        // Add server as final endpoint
        // Use name from UniFi, fall back to hostname, then "This Server"
        // When the server position IS the last hop (a gateway-resident agent:
        // the walker already terminated on the gateway device), appending an
        // endpoint would render the same box twice - annotate the terminal hop
        // instead. A client-list server can never share a MAC with a device hop,
        // so this only fires for the gateway-anchored position.
        var lastHop = hops.Count > 0 ? hops[^1] : null;
        if (lastHop != null && !string.IsNullOrEmpty(serverPosition.Mac)
            && serverPosition.Mac.Equals(lastHop.DeviceMac, StringComparison.OrdinalIgnoreCase))
        {
            lastHop.Notes = string.IsNullOrEmpty(lastHop.Notes)
                ? "Speed test server runs on this gateway"
                : $"{lastHop.Notes}; speed test server runs on this gateway";
        }
        else
        {
            var serverName = !string.IsNullOrEmpty(serverPosition.Name) ? serverPosition.Name
                           : !string.IsNullOrEmpty(serverPosition.Hostname) ? serverPosition.Hostname
                           : "This Server";
            var serverHop = new NetworkHop
            {
                Order = hops.Count,
                Type = HopType.Server,
                DeviceMac = serverPosition.Mac,
                DeviceName = serverName,
                DeviceIp = serverPosition.IpAddress,
                IngressPort = serverPosition.SwitchPort,
                IngressPortName = GetPortName(rawDevices, serverPosition.SwitchMac, serverPosition.SwitchPort),
                IngressSpeedMbps = GetPortSpeedFromRawDevices(rawDevices, serverPosition.SwitchMac, serverPosition.SwitchPort),
                Notes = "Speed test server"
            };
            hops.Add(serverHop);
        }

        // Check if we need to prepend a VPN hop (Teleport or Tailscale)
        var vpnHop = DetectAndCreateVpnHop(path.DestinationHost, topology, rawDevices, wanIp, resolvedWanGroup);
        if (vpnHop != null)
        {
            // VPN hop becomes first (order -1 sorts before 0)
            vpnHop.Order = -1;
            hops.Add(vpnHop);
            path.IsExternalPath = true;
            _logger.LogDebug("Prepended {VpnType} hop for client {ClientIp}",
                vpnHop.Type, path.DestinationHost);
        }

        // Sort hops by order
        path.Hops = hops.OrderBy(h => h.Order).ToList();
    }

    /// <summary>
    /// Detects if the client IP is coming through a VPN (Teleport or Tailscale)
    /// and creates an appropriate hop to prepend to the path.
    /// </summary>
    private NetworkHop? DetectAndCreateVpnHop(
        string clientIp,
        NetworkTopology topology,
        Dictionary<string, UniFiDeviceResponse> rawDevices,
        string? wanIp = null,
        string? resolvedWanGroup = null)
    {
        if (string.IsNullOrEmpty(clientIp) || !System.Net.IPAddress.TryParse(clientIp, out _))
            return null;

        // Get WAN speeds for VPN/WAN bottleneck calculation
        // When resolvedWanGroup is provided (Cloudflare tests), uses it directly.
        // When only wanIp is provided, matches the specific WAN interface by IP.
        var (wanDownloadMbps, wanUploadMbps) = GetWanSpeed(topology, rawDevices, wanIp, resolvedWanGroup);

        // The network this IP falls inside, if any (used for both VPN and external classification).
        var matchingNetwork = topology.Networks.FirstOrDefault(n =>
            !string.IsNullOrEmpty(n.IpSubnet) && NetworkUtilities.IsIpInSubnet(clientIp, n.IpSubnet));

        // Classify the VPN type (Tailscale / Teleport / remote-user VPN) via shared logic.
        var vpnType = ClassifyVpnClient(clientIp, topology, _tailnetPeer);
        if (vpnType == HopType.Tailscale)
        {
            // Store directional WAN speeds: Ingress=download (FromDevice), Egress=upload (ToDevice)
            return new NetworkHop
            {
                Type = HopType.Tailscale,
                DeviceName = "Tailscale",
                DeviceIp = clientIp,
                IngressSpeedMbps = wanDownloadMbps > 0 ? wanDownloadMbps : Math.Max(wanDownloadMbps, wanUploadMbps),
                EgressSpeedMbps = wanUploadMbps > 0 ? wanUploadMbps : Math.Max(wanDownloadMbps, wanUploadMbps),
                IngressPortName = "WAN",
                EgressPortName = "WAN",
                Notes = wanUploadMbps > 0
                    ? $"Tailscale VPN (WAN: {wanDownloadMbps}/{wanUploadMbps} Mbps)"
                    : "Tailscale VPN mesh"
            };
        }

        if (vpnType == HopType.Teleport)
        {
            // Store directional WAN speeds: Ingress=download (FromDevice), Egress=upload (ToDevice)
            return new NetworkHop
            {
                Type = HopType.Teleport,
                DeviceName = "Teleport",
                DeviceIp = clientIp,
                IngressSpeedMbps = wanDownloadMbps > 0 ? wanDownloadMbps : Math.Max(wanDownloadMbps, wanUploadMbps),
                EgressSpeedMbps = wanUploadMbps > 0 ? wanUploadMbps : Math.Max(wanDownloadMbps, wanUploadMbps),
                IngressPortName = "WAN",
                EgressPortName = "WAN",
                Notes = wanUploadMbps > 0
                    ? $"Teleport VPN (WAN: {wanDownloadMbps}/{wanUploadMbps} Mbps)"
                    : "Teleport VPN gateway"
            };
        }

        if (vpnType == HopType.Vpn)
        {
            // Store directional WAN speeds: Ingress=download (FromDevice), Egress=upload (ToDevice)
            return new NetworkHop
            {
                Type = HopType.Vpn,
                DeviceName = "VPN",
                DeviceIp = clientIp,
                IngressSpeedMbps = wanDownloadMbps > 0 ? wanDownloadMbps : Math.Max(wanDownloadMbps, wanUploadMbps),
                EgressSpeedMbps = wanUploadMbps > 0 ? wanUploadMbps : Math.Max(wanDownloadMbps, wanUploadMbps),
                IngressPortName = "WAN",
                EgressPortName = "WAN",
                Notes = wanUploadMbps > 0
                    ? $"VPN ({matchingNetwork?.Name}, WAN: {wanDownloadMbps}/{wanUploadMbps} Mbps)"
                    : $"VPN ({matchingNetwork?.Name})"
            };
        }

        // Check if it's any other external IP (not in any known network)
        var isExternalIp = matchingNetwork == null;

        if (isExternalIp)
        {
            var wanNetwork = topology.Networks.FirstOrDefault(n =>
                n.IsWan && n.WanNetworkgroup != null &&
                n.WanNetworkgroup.Equals(resolvedWanGroup ?? "WAN", StringComparison.OrdinalIgnoreCase));

            // Store directional WAN speeds: Ingress=download (FromDevice), Egress=upload (ToDevice)
            return new NetworkHop
            {
                Type = HopType.Wan,
                DeviceName = !string.IsNullOrEmpty(wanNetwork?.Name) ? wanNetwork.Name : "WAN",
                DeviceIp = clientIp,
                IngressSpeedMbps = wanDownloadMbps > 0 ? wanDownloadMbps : Math.Max(wanDownloadMbps, wanUploadMbps),
                EgressSpeedMbps = wanUploadMbps > 0 ? wanUploadMbps : Math.Max(wanDownloadMbps, wanUploadMbps),
                IngressPortName = "WAN",
                EgressPortName = "WAN",
                SmartQueueEnabled = wanNetwork?.WanSmartqEnabled,
                Notes = wanUploadMbps > 0
                    ? $"External (WAN: {wanDownloadMbps}/{wanUploadMbps} Mbps)"
                    : "External connection"
            };
        }

        return null;
    }

    /// <summary>
    /// Checks if an IP is external (not in any known local network).
    /// This includes VPN ranges (Tailscale, Teleport), VPN network clients, and public internet IPs.
    /// VPN network IPs are considered external because VPN clients don't appear as devices/clients in UniFi.
    /// </summary>
    internal static bool IsExternalIp(string ip, NetworkTopology topology)
    {
        if (string.IsNullOrEmpty(ip) || !System.Net.IPAddress.TryParse(ip, out var parsed))
            return false;

        // Tailnet IPv6 (fd7a:115c:a1e0::/48) arrives over the Tailscale tunnel. It is unique-local, so the
        // check below would read it as on the LAN. Tailnet IPv4 is decided by the networks, as before.
        if (parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && !parsed.IsIPv4MappedToIPv6
            && NetworkUtilities.IsTailscaleAddress(parsed))
            return true;

        // Networks carry IPv4 subnets only, so an IPv6 unique-local or link-local address matches
        // none of them. It is still never an internet address.
        if (parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            && !parsed.IsIPv4MappedToIPv6 && NetworkUtilities.IsPrivateIpAddress(parsed))
            return false;

        // Check if in any known network
        var matchingNetwork = topology.Networks.FirstOrDefault(n =>
            !string.IsNullOrEmpty(n.IpSubnet) && NetworkUtilities.IsIpInSubnet(ip, n.IpSubnet));

        // If not in any known network, it's external
        if (matchingNetwork == null)
            return true;

        // If in a VPN network (remote-user-vpn), treat as external because VPN clients
        // don't appear as devices/clients in UniFi controller
        if (matchingNetwork.Purpose == "remote-user-vpn")
            return true;

        return false;
    }

    /// <summary>
    /// Classifies a client IP as a VPN client type (Tailscale, Teleport, or a UniFi
    /// remote-user VPN), or null when the IP is not VPN-sourced. This is the single
    /// source of truth shared by speed-test hop creation (<see cref="DetectAndCreateVpnHop"/>)
    /// and the Client Dashboard's simplified VPN view.
    /// </summary>
    /// <remarks>
    /// The Tailscale check is pure-IP (100.64.0.0/10 and fd7a:115c:a1e0::/48) and works with a null
    /// topology. Teleport and remote-user-VPN classification need the topology's
    /// networks; when topology is null only Tailscale can be identified.
    /// </remarks>
    public static HopType? ClassifyVpnClient(string clientIp, NetworkTopology? topology) =>
        ClassifyVpnClient(clientIp, topology, tailnetPeer: null);

    /// <inheritdoc cref="ClassifyVpnClient(string, NetworkTopology?)"/>
    /// <param name="tailnetPeer">Whether the site's tailnet device list holds an address, for a custom IP pool.</param>
    public static HopType? ClassifyVpnClient(string clientIp, NetworkTopology? topology, Func<string, bool>? tailnetPeer) =>
        ClassifyVpnClient(clientIp, topology?.Networks.Select(n => ((string?)n.IpSubnet, (string?)n.Purpose)).ToList(),
            tailnetPeer: tailnetPeer);

    /// <summary>
    /// <see cref="ClassifyVpnClient(string, NetworkTopology?, Func{string, bool}?)"/> from the site's networks alone (subnet and
    /// purpose), for a caller that holds the network configs rather than a topology (Live Traffic).
    /// <paramref name="teleportByElimination"/> off skips the "192.168 on no known network" Teleport guess,
    /// which also catches a site-to-site peer's clients: a caller that sees other sites' traffic turns it off.
    /// <paramref name="tailnetPeer"/> answers whether the site's tailnet device list holds an address.
    /// </summary>
    public static HopType? ClassifyVpnClient(string clientIp, IReadOnlyCollection<(string? IpSubnet, string? Purpose)>? networks,
        bool teleportByElimination = true, Func<string, bool>? tailnetPeer = null)
    {
        if (string.IsNullOrEmpty(clientIp) || !System.Net.IPAddress.TryParse(clientIp, out _))
            return null;

        // Tailscale's default ranges (100.64.0.0/10, fd7a:115c:a1e0::/48), or a device the tailnet's
        // own list names at an address outside them (a custom IP pool).
        if (NetworkUtilities.IsTailscaleAddress(clientIp) || tailnetPeer?.Invoke(clientIp) == true)
            return HopType.Tailscale;

        if (networks == null)
            return null;

        // Teleport: 192.168.x.x that's NOT in any known UniFi network
        if (teleportByElimination && clientIp.StartsWith("192.168."))
        {
            var isInKnownNetwork = networks.Any(n =>
                !string.IsNullOrEmpty(n.IpSubnet) && NetworkUtilities.IsIpInSubnet(clientIp, n.IpSubnet));

            if (!isInKnownNetwork)
                return HopType.Teleport;
        }

        // UniFi remote-user-vpn network (e.g., L2TP, OpenVPN server on gateway)
        var matchingNetwork = networks.FirstOrDefault(n =>
            !string.IsNullOrEmpty(n.IpSubnet) && NetworkUtilities.IsIpInSubnet(clientIp, n.IpSubnet));

        if (matchingNetwork.Purpose == "remote-user-vpn")
            return HopType.Vpn;

        return null;
    }

    /// <inheritdoc />
    public async Task<HopType?> ClassifyVpnClientAsync(string clientIp, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(clientIp))
            return null;

        var topology = await GetTopologyAsync(cancellationToken);
        return ClassifyVpnClient(clientIp, topology, _tailnetPeer);
    }

    /// <inheritdoc />
    public async Task<(string? NetworkGroup, string? Name)> IdentifyWanConnectionAsync(
        string externalIp, double measuredDownloadMbps = 0, double measuredUploadMbps = 0,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(externalIp))
            return (null, null);

        var topology = await GetTopologyAsync(cancellationToken);
        if (topology == null)
            return (null, null);

        var rawDevices = await GetRawDevicesAsync(cancellationToken);

        var gateway = topology.Devices.FirstOrDefault(d => d.Type == DeviceType.Gateway);
        UniFiDeviceResponse? gatewayDevice = null;
        if (gateway != null && !string.IsNullOrEmpty(gateway.Mac))
            rawDevices.TryGetValue(gateway.Mac, out gatewayDevice);

        if (gatewayDevice?.PortTable == null)
            return (null, null);

        // Step 1: Try exact IP match against gateway WAN ports
        var matchingPort = gatewayDevice.PortTable
            .FirstOrDefault(p => p.Up && !string.IsNullOrEmpty(p.Ip) &&
                p.Ip.Equals(externalIp, StringComparison.OrdinalIgnoreCase));

        if (matchingPort != null && !string.IsNullOrEmpty(matchingPort.NetworkName))
            return ResolvePortToNetwork(matchingPort, topology);

        // Step 2: No direct IP match (CGNAT, double-NAT, etc.)
        // Find WAN ports whose local IP is non-public (behind NAT).
        // Use topology WAN networks to identify WAN ports - is_uplink is only true on the primary.
        var wanNetworkGroups = new HashSet<string>(
            topology.Networks.Where(n => n.IsWan && n.WanNetworkgroup != null)
                .Select(n => n.WanNetworkgroup!),
            StringComparer.OrdinalIgnoreCase);

        var natWanPorts = gatewayDevice.PortTable
            .Where(p => p.Up && !string.IsNullOrEmpty(p.NetworkName) &&
                wanNetworkGroups.Contains(p.NetworkName) &&
                (string.IsNullOrEmpty(p.Ip) || NetworkUtilities.IsPrivateIpAddress(p.Ip)))
            .ToList();

        _logger.LogDebug("WAN IP {Ip} had no direct port match. Found {Count} NAT'd WAN port(s)",
            externalIp, natWanPorts.Count);

        // Step 2a: Exactly one NAT'd WAN port - must be it
        if (natWanPorts.Count == 1)
            return ResolvePortToNetwork(natWanPorts[0], topology);

        // Step 2b: Multiple NAT'd WAN ports - pick the one whose ISP speeds best match the result
        if (natWanPorts.Count > 1 && measuredDownloadMbps > 0)
        {
            var bestMatch = FindClosestWanBySpeed(natWanPorts, topology, measuredDownloadMbps, measuredUploadMbps);
            if (bestMatch != null)
                return (bestMatch.WanNetworkgroup, bestMatch.Name);
        }

        // Step 3: No NAT'd ports found - try matching all WANs by speed as last resort
        if (measuredDownloadMbps > 0)
        {
            var allWanPorts = gatewayDevice.PortTable
                .Where(p => p.Up && !string.IsNullOrEmpty(p.NetworkName) &&
                    wanNetworkGroups.Contains(p.NetworkName))
                .ToList();

            if (allWanPorts.Count > 0)
            {
                var bestMatch = FindClosestWanBySpeed(allWanPorts, topology, measuredDownloadMbps, measuredUploadMbps);
                if (bestMatch != null)
                    return (bestMatch.WanNetworkgroup, bestMatch.Name);
            }
        }

        _logger.LogDebug("Could not identify WAN for external IP {Ip}", externalIp);
        return (null, null);
    }

    /// <summary>
    /// Resolves a gateway port to its WAN network identity.
    /// </summary>
    private static (string? NetworkGroup, string? Name) ResolvePortToNetwork(
        SwitchPort port, NetworkTopology topology)
    {
        var network = topology.Networks.FirstOrDefault(n =>
            n.IsWan && n.WanNetworkgroup != null &&
            n.WanNetworkgroup.Equals(port.NetworkName, StringComparison.OrdinalIgnoreCase));

        return network != null
            ? (network.WanNetworkgroup, network.Name)
            : (port.NetworkName, null);
    }

    /// <summary>
    /// Among multiple NAT'd WAN ports, finds the WAN network whose configured ISP speeds
    /// most closely match the measured speed test result.
    /// </summary>
    private NetworkInfo? FindClosestWanBySpeed(
        List<SwitchPort> natPorts, NetworkTopology topology,
        double measuredDownloadMbps, double measuredUploadMbps)
    {
        var candidates = natPorts
            .Select(p => topology.Networks.FirstOrDefault(n =>
                n.IsWan && n.WanNetworkgroup != null &&
                n.WanNetworkgroup.Equals(p.NetworkName, StringComparison.OrdinalIgnoreCase)))
            .Where(n => n != null && n.WanDownloadMbps > 0)
            .ToList();

        if (candidates.Count == 0)
            return null;

        // Score by how close the measured result is to each WAN's configured speeds.
        // Use relative distance so a 200/20 Starlink result matches a 300/25 config
        // better than a 1000/50 cable config.
        var best = candidates.MinBy(n =>
        {
            var dlDiff = Math.Abs(measuredDownloadMbps - (n!.WanDownloadMbps ?? 0)) / Math.Max(n.WanDownloadMbps ?? 1, 1);
            var ulDiff = Math.Abs(measuredUploadMbps - (n.WanUploadMbps ?? 0)) / Math.Max(n.WanUploadMbps ?? 1, 1);
            return dlDiff + ulDiff;
        });

        if (best != null)
        {
            _logger.LogDebug("Matched NAT'd WAN by speed proximity: {Group} ({Name}) - configured {Down}/{Up} Mbps, measured {MeasuredDown:F1}/{MeasuredUp:F1} Mbps",
                best.WanNetworkgroup, best.Name, best.WanDownloadMbps, best.WanUploadMbps,
                measuredDownloadMbps, measuredUploadMbps);
        }

        return best;
    }

    /// <summary>
    /// Gets WAN speed from provider capabilities.
    /// When resolvedWanGroup is provided (from IdentifyWanConnectionAsync), uses it directly.
    /// When only wanIp is provided, matches the specific WAN interface by IP (existing behavior).
    /// Falls back to primary WAN when no match, then highest WAN speeds if no primary.
    /// </summary>
    private (int downloadMbps, int uploadMbps) GetWanSpeed(
        NetworkTopology topology,
        Dictionary<string, UniFiDeviceResponse> rawDevices,
        string? wanIp = null,
        string? resolvedWanGroup = null)
    {
        // Handle combo groups ("WAN+WAN2") and legacy "ALL_WAN"
        var comboGroups = resolvedWanGroup?.Split('+');
        if (comboGroups?.Length > 1 || string.Equals(resolvedWanGroup, "ALL_WAN", StringComparison.OrdinalIgnoreCase))
        {
            IEnumerable<string> targetGroups;
            if (string.Equals(resolvedWanGroup, "ALL_WAN", StringComparison.OrdinalIgnoreCase))
            {
                targetGroups = topology.Networks
                    .Where(n => n.IsWan && n.Enabled && n.WanNetworkgroup != null)
                    .Select(n => n.WanNetworkgroup!);
            }
            else
            {
                targetGroups = comboGroups!;
            }

            var targetSet = targetGroups.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var matchingWans = topology.Networks
                .Where(n => n.IsWan && n.Enabled && n.WanNetworkgroup != null
                    && targetSet.Contains(n.WanNetworkgroup))
                .ToList();
            var totalDown = matchingWans.Sum(n => n.WanDownloadMbps ?? 0);
            var totalUp = matchingWans.Sum(n => n.WanUploadMbps ?? 0);
            if (totalDown > 0 && totalUp > 0)
            {
                _logger.LogDebug("Combined WAN speeds for {Combo}: {Down}/{Up} Mbps from {Count} links",
                    resolvedWanGroup, totalDown, totalUp, matchingWans.Count);
                return (totalDown, totalUp);
            }
        }

        // When the WAN was already identified (e.g. by IdentifyWanConnectionAsync for Cloudflare tests),
        // use that resolution directly instead of re-matching by IP
        if (!string.IsNullOrEmpty(resolvedWanGroup))
        {
            var resolved = topology.Networks.FirstOrDefault(n =>
                n.IsWan && n.WanNetworkgroup != null &&
                n.WanNetworkgroup.Equals(resolvedWanGroup, StringComparison.OrdinalIgnoreCase));

            if (resolved?.WanDownloadMbps > 0 && resolved?.WanUploadMbps > 0)
            {
                _logger.LogDebug("Using pre-resolved WAN {Group} ({Down}/{Up} Mbps)",
                    resolved.WanNetworkgroup, resolved.WanDownloadMbps, resolved.WanUploadMbps);
                return (resolved.WanDownloadMbps.Value, resolved.WanUploadMbps.Value);
            }
        }

        var gateway = topology.Devices.FirstOrDefault(d => d.Type == DeviceType.Gateway);
        UniFiDeviceResponse? gatewayDevice = null;
        if (gateway != null && !string.IsNullOrEmpty(gateway.Mac))
            rawDevices.TryGetValue(gateway.Mac, out gatewayDevice);

        // When resolvedWanGroup is provided (e.g. from WAN reassignment), match directly by network group name
        if (!string.IsNullOrEmpty(resolvedWanGroup))
        {
            var matchingNetwork = topology.Networks.FirstOrDefault(n =>
                n.IsWan && n.WanNetworkgroup != null &&
                n.WanNetworkgroup.Equals(resolvedWanGroup, StringComparison.OrdinalIgnoreCase));

            if (matchingNetwork?.WanDownloadMbps > 0 && matchingNetwork?.WanUploadMbps > 0)
            {
                _logger.LogDebug("Matched resolved WAN group {Group} ({Down}/{Up} Mbps)",
                    resolvedWanGroup, matchingNetwork.WanDownloadMbps, matchingNetwork.WanUploadMbps);
                return (matchingNetwork.WanDownloadMbps.Value, matchingNetwork.WanUploadMbps.Value);
            }

            _logger.LogDebug("Resolved WAN group {Group} has no ISP speed config, falling through", resolvedWanGroup);
        }

        // When wanIp is provided, try to match it to a specific WAN port on the gateway
        if (!string.IsNullOrEmpty(wanIp) && gatewayDevice?.PortTable != null)
        {
            var matchingPort = gatewayDevice.PortTable
                .FirstOrDefault(p => p.Up && !string.IsNullOrEmpty(p.Ip) &&
                    p.Ip.Equals(wanIp, StringComparison.OrdinalIgnoreCase));

            if (matchingPort != null && !string.IsNullOrEmpty(matchingPort.NetworkName))
            {
                // Found the WAN port - look up the corresponding network for ISP speed config
                var matchingNetwork = topology.Networks.FirstOrDefault(n =>
                    n.IsWan && n.WanNetworkgroup != null &&
                    n.WanNetworkgroup.Equals(matchingPort.NetworkName, StringComparison.OrdinalIgnoreCase));

                if (matchingNetwork?.WanDownloadMbps > 0 && matchingNetwork?.WanUploadMbps > 0)
                {
                    _logger.LogDebug("Matched WAN IP {Ip} to {NetworkGroup} ({Down}/{Up} Mbps)",
                        wanIp, matchingNetwork.WanNetworkgroup,
                        matchingNetwork.WanDownloadMbps, matchingNetwork.WanUploadMbps);
                    return (matchingNetwork.WanDownloadMbps.Value, matchingNetwork.WanUploadMbps.Value);
                }

                _logger.LogDebug("Matched WAN IP {Ip} to port {Port} but no ISP speed config",
                    wanIp, matchingPort.NetworkName);
            }
            else
            {
                _logger.LogDebug("WAN IP {Ip} did not match any gateway port", wanIp);
            }

            // No ISP speed for matched port - try highest configured WAN ISP speeds
            var bestWan = topology.Networks
                .Where(n => n.IsWan && n.WanDownloadMbps > 0 && n.WanUploadMbps > 0)
                .OrderByDescending(n => Math.Max(n.WanDownloadMbps ?? 0, n.WanUploadMbps ?? 0))
                .FirstOrDefault();
            if (bestWan != null)
            {
                _logger.LogDebug("Using highest WAN speeds: {Group} ({Down}/{Up} Mbps)",
                    bestWan.WanNetworkgroup ?? bestWan.Name, bestWan.WanDownloadMbps, bestWan.WanUploadMbps);
                return (bestWan.WanDownloadMbps!.Value, bestWan.WanUploadMbps!.Value);
            }

            // No ISP speeds configured anywhere - use matched port link speed if we have one
            if (matchingPort?.Speed > 0)
            {
                _logger.LogDebug("No ISP speeds configured, using matched port {Port} link speed {Speed} Mbps",
                    matchingPort.NetworkName, matchingPort.Speed);
                return (matchingPort.Speed, matchingPort.Speed);
            }
        }

        // Default behavior (no wanIp): use primary WAN provider capabilities
        var primaryWan = topology.Networks.FirstOrDefault(n => n.IsPrimaryWan);
        if (primaryWan != null && primaryWan.WanDownloadMbps > 0 && primaryWan.WanUploadMbps > 0)
        {
            return (primaryWan.WanDownloadMbps.Value, primaryWan.WanUploadMbps.Value);
        }

        // Fallback: Gateway port where network_name = "wan" exactly (primary WAN interface)
        if (gatewayDevice != null)
        {
            var wanPort = gatewayDevice.PortTable?
                .FirstOrDefault(p => p.Up && p.Speed > 0 &&
                    p.NetworkName?.Equals("wan", StringComparison.OrdinalIgnoreCase) == true);

            if (wanPort != null)
            {
                return (wanPort.Speed, wanPort.Speed);
            }
        }

        return (0, 0);
    }

    private static HopType GetHopType(DeviceType deviceType) => deviceType switch
    {
        DeviceType.Gateway => HopType.Gateway,
        DeviceType.Switch => HopType.Switch,
        DeviceType.AccessPoint => HopType.AccessPoint,
        _ => HopType.Client
    };

    /// <summary>
    /// Gets the port name from raw device data.
    /// </summary>
    private static string? GetPortName(
        Dictionary<string, UniFiDeviceResponse> rawDevices,
        string? deviceMac,
        int? portIndex)
    {
        if (string.IsNullOrEmpty(deviceMac) || !portIndex.HasValue)
        {
            return null;
        }

        if (!rawDevices.TryGetValue(deviceMac, out var device))
        {
            return $"Port {portIndex}";
        }

        var port = device.PortTable?.FirstOrDefault(p => p.PortIdx == portIndex.Value);
        if (port != null && !string.IsNullOrEmpty(port.Name))
        {
            return port.Name;
        }

        return $"Port {portIndex}";
    }

    /// <summary>
    /// Gets the realistic maximum throughput for a given link speed.
    /// Uses empirical data where available, falls back to overhead estimates.
    /// </summary>
    /// <param name="theoreticalMbps">The theoretical/PHY link speed</param>
    /// <param name="isMeshBackhaul">True for wireless mesh backhaul (40% overhead)</param>
    /// <param name="isClientWifi">True for wireless client connection (15% overhead)</param>
    private static int GetRealisticMax(int theoreticalMbps, bool isMeshBackhaul = false, bool isClientWifi = false)
    {
        // Mesh backhaul has highest overhead (~40%) due to half-duplex, retransmits, etc.
        if (isMeshBackhaul)
        {
            return (int)(theoreticalMbps * MeshBackhaulOverheadFactor);
        }

        // Client Wi-Fi has moderate overhead (~15%)
        if (isClientWifi)
        {
            return (int)(theoreticalMbps * ClientWifiOverheadFactor);
        }

        // Wired - use empirical data if available
        if (RealisticMaxByLinkSpeed.TryGetValue(theoreticalMbps, out int realistic))
        {
            return realistic;
        }

        // Fallback: use 94% for unknown wired speeds
        return (int)(theoreticalMbps * FallbackOverheadFactor);
    }

    /// <summary>
    /// Re-derives the path's bottleneck, max, and realistic max from its hops as they stand now.
    /// For a caller that re-rates a hop after the trace (the client Wi-Fi fit): without this the
    /// stored max, realistic max, and description keep describing the trace-time rate.
    /// </summary>
    public static void RecalculateBottleneck(NetworkPath path)
    {
        foreach (var hop in path.Hops)
            hop.IsBottleneck = false;
        CalculateBottleneck(path);
    }

    private static void CalculateBottleneck(NetworkPath path)
    {
        if (path.Hops.Count == 0)
        {
            path.TheoreticalMaxMbps = 0;
            path.RealisticMaxMbps = 0;
            return;
        }

        // Collect all link speeds in the path
        var allSpeeds = new List<int>();
        int minSpeed = int.MaxValue;
        int maxSpeed = 0;
        NetworkHop? bottleneckHop = null;
        string? bottleneckPort = null;
        string? bottleneckPortDeviceName = null;
        bool isBottleneckMeshBackhaul = false;
        bool isBottleneckClientWifi = false;

        for (int i = 0; i < path.Hops.Count; i++)
        {
            var hop = path.Hops[i];

            // Check ingress - skip for WAN/VPN hops where Ingress represents download speed,
            // not a physical port. The UI bottleneck check uses EgressSpeedMbps consistently
            // (matching "to device" direction), so we only feed Egress into the min calculation
            // for these hops. Directional efficiency handles download/upload separately.
            // Exception: gateway direct paths (WAN speed test on gateway) have no LAN hops,
            // so WAN ingress (download) IS needed for bottleneck detection and asymmetric display.
            var isExternalHop = hop.Type == HopType.Wan || hop.Type == HopType.Vpn ||
                hop.Type == HopType.Tailscale || hop.Type == HopType.Teleport;
            var isGatewayDirect = path.TargetIsGateway && path.IsExternalPath;
            if (hop.IngressSpeedMbps > 0 && (!isExternalHop || isGatewayDirect))
            {
                allSpeeds.Add(hop.IngressSpeedMbps);
                if (hop.IngressSpeedMbps > maxSpeed) maxSpeed = hop.IngressSpeedMbps;
                if (hop.IngressSpeedMbps < minSpeed)
                {
                    minSpeed = hop.IngressSpeedMbps;
                    bottleneckHop = hop;
                    bottleneckPort = GetPortDescription(hop.IngressPortName, hop.IngressPort, hop.IsWirelessIngress);
                    bottleneckPortDeviceName = hop.IngressPortDeviceName;
                    // Determine wireless type: mesh backhaul vs client Wi-Fi
                    isBottleneckMeshBackhaul = hop.IsWirelessIngress &&
                        hop.IngressPortName?.Contains("mesh", StringComparison.OrdinalIgnoreCase) == true;
                    isBottleneckClientWifi = hop.IsWirelessIngress && !isBottleneckMeshBackhaul;
                }
            }

            // Check egress
            if (hop.EgressSpeedMbps > 0)
            {
                allSpeeds.Add(hop.EgressSpeedMbps);
                if (hop.EgressSpeedMbps > maxSpeed) maxSpeed = hop.EgressSpeedMbps;
                if (hop.EgressSpeedMbps < minSpeed)
                {
                    minSpeed = hop.EgressSpeedMbps;
                    bottleneckHop = hop;
                    // If this hop's egress feeds into a WirelessClient, it's a Wi-Fi link
                    var nextIsWireless = i + 1 < path.Hops.Count
                        && path.Hops[i + 1].Type == HopType.WirelessClient;
                    bottleneckPort = GetPortDescription(hop.EgressPortName, hop.EgressPort, hop.IsWirelessEgress || nextIsWireless);
                    // TODO: Wireless bottleneck names the client on WAN paths but the AP on LAN paths
                    // due to hop reversal in CalculateWanClientPathAsync. See TODO.md.
                    bottleneckPortDeviceName = hop.EgressPortDeviceName;
                    // Determine wireless type: mesh backhaul vs client Wi-Fi
                    isBottleneckMeshBackhaul = hop.IsWirelessEgress &&
                        hop.EgressPortName?.Contains("mesh", StringComparison.OrdinalIgnoreCase) == true;
                    isBottleneckClientWifi = hop.IsWirelessEgress && !isBottleneckMeshBackhaul;
                }
            }
        }

        if (minSpeed == int.MaxValue)
        {
            // No speed data available - assume 1 Gbps
            minSpeed = 1000;
        }

        path.TheoreticalMaxMbps = minSpeed;
        path.RealisticMaxMbps = Math.Max(1, GetRealisticMax(minSpeed, isBottleneckMeshBackhaul, isBottleneckClientWifi));

        // Only mark as bottleneck if there's actually a slower link than others
        path.HasRealBottleneck = allSpeeds.Count > 0 && minSpeed < maxSpeed;

        if (bottleneckHop != null)
        {
            bottleneckHop.IsBottleneck = path.HasRealBottleneck;

            // Only set description if there's a real bottleneck
            if (path.HasRealBottleneck)
            {
                // Use the device that owns the port if known, otherwise the hop's own device
                var deviceName = bottleneckPortDeviceName ?? bottleneckHop.DeviceName;

                // Skip redundant port info when device name matches port (e.g., "WAN (WAN)")
                var portSuffix = bottleneckPort?.Equals(deviceName, StringComparison.OrdinalIgnoreCase) == true
                    ? ""
                    : $" ({bottleneckPort})";

                if (minSpeed < 1000)
                {
                    path.BottleneckDescription = $"{minSpeed} Mbps link at {deviceName}{portSuffix}";
                }
                else
                {
                    var gbps = minSpeed / 1000.0;
                    var gbpsStr = gbps % 1 == 0 ? $"{(int)gbps}" : $"{gbps:F1}";
                    path.BottleneckDescription = $"{gbpsStr} Gbps link at {deviceName}{portSuffix}";
                }
            }
        }
    }

    /// <summary>
    /// Get a human-readable description for a port/link
    /// </summary>
    private static string GetPortDescription(string? portName, int? portNumber, bool isWireless)
    {
        // If we have a port name (e.g., "wireless mesh", "WAN"), use it
        if (!string.IsNullOrEmpty(portName))
            return portName;

        // For wireless links without a port name, just say "wireless"
        if (isWireless)
            return "wireless";

        // For wired links with a port number
        if (portNumber.HasValue)
            return $"port {portNumber}";

        // Fallback
        return "unknown";
    }
}

/// <summary>
/// Represents this server's position in the network.
/// </summary>
public class ServerPosition
{
    public string IpAddress { get; set; } = "";
    public string Mac { get; set; } = "";
    public string? Name { get; set; }
    public string? Hostname { get; set; }
    public string? SwitchMac { get; set; }
    public string? SwitchName { get; set; }
    public string? SwitchModel { get; set; }
    public int? SwitchPort { get; set; }
    public string? NetworkId { get; set; }
    public string? NetworkName { get; set; }
    public int? VlanId { get; set; }
    public bool IsWired { get; set; }
    /// <summary>
    /// True when the iperf3 endpoint is the gateway itself (an agent-on-gateway install).
    /// </summary>
    public bool IsGateway { get; set; }
    public DateTime DiscoveredAt { get; set; }
}
