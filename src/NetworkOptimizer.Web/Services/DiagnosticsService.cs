using Microsoft.Extensions.Caching.Memory;
using NetworkOptimizer.Audit.Services;
using NetworkOptimizer.Diagnostics;
using NetworkOptimizer.Diagnostics.Models;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Service for running network diagnostics and caching results.
/// </summary>
public class DiagnosticsService
{
    // Scoped per site so the app-wide cache never shows one site's diagnostics
    // (trunk consistency, AP lock, etc.) after switching to another site.
    private string CacheKeyLastResult => $"DiagnosticsService_LastResult:{_siteContext.Slug}";
    private string CacheKeyLastRunTime => $"DiagnosticsService_LastRunTime:{_siteContext.Slug}";
    private string CacheKeyIsRunning => $"DiagnosticsService_IsRunning:{_siteContext.Slug}";

    private readonly ILogger<DiagnosticsService> _logger;
    private readonly UniFiConnectionService _connectionService;
    private readonly FingerprintDatabaseService _fingerprintService;
    private readonly IeeeOuiDatabase _ieeeOuiDb;
    private readonly IMemoryCache _cache;
    private readonly ILoggerFactory _loggerFactory;
    private readonly SiteContextService _siteContext;
    private readonly Licensing.LicenseStateService _licenseState;
    private readonly Ssh.GatewayShaperProbeService _shaperProbe;
    private readonly Ssh.GatewayFastRoamingProbeService _fastRoamingProbe;
    private readonly Storage.Services.MonitoringInfluxClient _influx;

    public DiagnosticsService(
        ILogger<DiagnosticsService> logger,
        UniFiConnectionService connectionService,
        FingerprintDatabaseService fingerprintService,
        IeeeOuiDatabase ieeeOuiDb,
        IMemoryCache cache,
        ILoggerFactory loggerFactory,
        SiteContextService siteContext,
        Licensing.LicenseStateService licenseState,
        Ssh.GatewayShaperProbeService shaperProbe,
        Ssh.GatewayFastRoamingProbeService fastRoamingProbe,
        Storage.Services.MonitoringInfluxClient influx)
    {
        _influx = influx;
        _siteContext = siteContext;
        _licenseState = licenseState;
        _logger = logger;
        _connectionService = connectionService;
        _fingerprintService = fingerprintService;
        _ieeeOuiDb = ieeeOuiDb;
        _cache = cache;
        _loggerFactory = loggerFactory;
        _shaperProbe = shaperProbe;
        _fastRoamingProbe = fastRoamingProbe;
    }

    /// <summary>
    /// Get the last diagnostics result (if any).
    /// </summary>
    public DiagnosticsResult? LastResult => _cache.Get<DiagnosticsResult>(CacheKeyLastResult);

    /// <summary>
    /// Get the time of the last diagnostics run.
    /// </summary>
    public DateTime? LastRunTime => _cache.Get<DateTime?>(CacheKeyLastRunTime);

    /// <summary>
    /// Check if diagnostics are currently running.
    /// </summary>
    public bool IsRunning => _cache.Get<bool>(CacheKeyIsRunning);

    /// <summary>
    /// Clear cached diagnostics results.
    /// </summary>
    public void ClearCache()
    {
        _cache.Remove(CacheKeyLastResult);
        _cache.Remove(CacheKeyLastRunTime);
        _logger.LogInformation("Diagnostics cache cleared");
    }

    /// <summary>
    /// Run network diagnostics.
    /// </summary>
    /// <param name="options">Options to control which analyzers run</param>
    /// <returns>Diagnostics result</returns>
    public async Task<DiagnosticsResult> RunDiagnosticsAsync(DiagnosticsOptions? options = null)
    {
        Licensing.LicenseGuard.EnsureOperational(_licenseState, _siteContext.Slug);

        if (IsRunning)
        {
            _logger.LogWarning("Diagnostics already running, returning last result");
            return LastResult ?? new DiagnosticsResult();
        }

        _cache.Set(CacheKeyIsRunning, true);

        try
        {
            _logger.LogInformation("Starting diagnostics run");

            if (!_connectionService.IsConnected || _connectionService.Client == null)
            {
                _logger.LogWarning("Cannot run diagnostics: UniFi controller not connected");
                return CreateErrorResult("Controller Not Connected",
                    "Cannot run diagnostics without an active connection to the UniFi controller.");
            }

            // Fetch all required data in parallel
            var devicesTask = _connectionService.Client.GetDevicesAsync(useCache: false);
            var clientsTask = _connectionService.Client.GetClientsAsync();
            var networksTask = _connectionService.Client.GetNetworkConfigsAsync();
            var portProfilesTask = _connectionService.Client.GetPortProfilesAsync();
            var clientHistoryTask = _connectionService.Client.GetClientHistoryAsync(withinHours: 720); // 30 days
            var settingsTask = _connectionService.Client.GetSettingsRawAsync();
            var qosRulesTask = _connectionService.Client.GetQosRulesRawAsync();
            var wanEnrichedTask = _connectionService.Client.GetWanEnrichedConfigRawAsync();

            // The gateway's traffic control, for WANs with Smart Queues enabled. Runs alongside
            // the rest of the fetches and returns nothing at all when the gateway can't be read
            // over SSH.
            var shaperTask = ProbeWanShapersAsync(networksTask, options);
            var fastRoamingTask = ReadFastRoamingAsync(_connectionService.Client, devicesTask, options);

            await Task.WhenAll(devicesTask, clientsTask, networksTask, portProfilesTask, clientHistoryTask,
                settingsTask, qosRulesTask, wanEnrichedTask, shaperTask, fastRoamingTask);

            var devices = await devicesTask;
            var clients = await clientsTask;
            var networks = await networksTask;
            var portProfiles = await portProfilesTask;
            var clientHistory = await clientHistoryTask;
            using var settingsDoc = await settingsTask;
            using var qosRulesDoc = await qosRulesTask;
            using var wanEnrichedDoc = await wanEnrichedTask;
            var wanShaperStates = await shaperTask;
            var (wlans, fastRoamingState) = await fastRoamingTask;

            _logger.LogInformation(
                "Fetched data for diagnostics: {DeviceCount} devices, {ClientCount} clients, " +
                "{NetworkCount} networks, {ProfileCount} port profiles, {HistoryCount} history clients",
                devices.Count, clients.Count, networks.Count, portProfiles.Count, clientHistory.Count);

            // Get fingerprint database for device detection
            var fingerprintDb = await _fingerprintService.GetDatabaseAsync(_connectionService);

            // Create device detection service with all available data sources
            var deviceDetection = new DeviceTypeDetectionService(
                _loggerFactory.CreateLogger<DeviceTypeDetectionService>(),
                fingerprintDb,
                _ieeeOuiDb,
                _loggerFactory);

            // Create and run the diagnostics engine
            var engine = new DiagnosticsEngine(
                deviceDetection,
                _loggerFactory.CreateLogger<DiagnosticsEngine>(),
                _loggerFactory.CreateLogger<Diagnostics.Analyzers.ApLockAnalyzer>(),
                _loggerFactory.CreateLogger<Diagnostics.Analyzers.TrunkConsistencyAnalyzer>(),
                _loggerFactory.CreateLogger<Diagnostics.Analyzers.PortProfileSuggestionAnalyzer>(),
                performanceLogger: _loggerFactory.CreateLogger<Diagnostics.Analyzers.PerformanceAnalyzer>());

            var wanLinkSpeedHistory = await ReadWanLinkSpeedHistoryAsync(devices, options);

            var result = engine.RunDiagnostics(clients, devices, portProfiles, networks, options, clientHistory,
                settingsDoc, qosRulesDoc, wanEnrichedDoc, wanShaperStates, wanLinkSpeedHistory,
                wlans, fastRoamingState);

            // Cache the result
            _cache.Set(CacheKeyLastResult, result);
            _cache.Set(CacheKeyLastRunTime, DateTime.UtcNow);

            _logger.LogInformation(
                "Diagnostics completed: {Total} issues found in {Duration}ms",
                result.TotalIssueCount, result.Duration.TotalMilliseconds);

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Diagnostics run failed");
            return CreateErrorResult("Diagnostics Failed", ex.Message);
        }
        finally
        {
            _cache.Set(CacheKeyIsRunning, false);
        }
    }

    /// <summary>
    /// The gateway's shaper state for WANs with Smart Queues enabled, or nothing when there is
    /// no such WAN.
    ///
    /// Gated on the network configs this run already fetches: reading the shapers means asking the
    /// controller for the WAN interface names, which costs a second device-list fetch, and an
    /// install with Smart Queues off everywhere can never produce the finding that would pay for
    /// it. Waiting on that one small call is what buys the skip - everything else stays parallel.
    /// </summary>
    private async Task<List<Diagnostics.Models.WanShaperState>> ProbeWanShapersAsync(
        Task<List<UniFi.Models.UniFiNetworkConfig>> networksTask, DiagnosticsOptions? options)
    {
        var none = new List<Diagnostics.Models.WanShaperState>();

        if (!(options?.RunPerformanceAnalyzer ?? true))
            return none;

        var networks = await networksTask;
        var smartQueuesAnywhere = networks.Any(n =>
            string.Equals(n.Purpose, "wan", StringComparison.OrdinalIgnoreCase) && n.WanSmartqEnabled);

        if (!smartQueuesAnywhere)
        {
            _logger.LogDebug("No WAN has Smart Queues enabled - skipping the gateway shaper read");
            return none;
        }

        return await _shaperProbe.RunAsync();
    }

    /// <summary>
    /// The WLANs and, only when the wiring can be affected, the gateway's switch rules for the Fast Roaming check.
    /// A failure skips the check, never the run.
    /// </summary>
    private async Task<(List<UniFi.Models.UniFiWlanConfig>? Wlans, FastRoamingGatewayState? State)> ReadFastRoamingAsync(
        UniFi.UniFiApiClient client, Task<List<UniFi.Models.UniFiDeviceResponse>> devicesTask, DiagnosticsOptions? options)
    {
        if (!(options?.RunPerformanceAnalyzer ?? true)) return (null, null);
        var devices = await devicesTask;
        try
        {
            var wlans = await client.GetWlanConfigurationsAsync();
            var interfaces = Diagnostics.Analyzers.FastRoamingPathAnalyzer.InterfacesToRead(devices, wlans);
            return (wlans, await _fastRoamingProbe.RunAsync(interfaces));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WLAN configurations unavailable for the Fast Roaming check");
            return (null, null);
        }
    }

    /// <summary>
    /// Each gateway WAN port's recorded link speed history. Empty when InfluxDB is not set up or
    /// cannot be read: the check it feeds is skipped, never the run.
    /// </summary>
    private async Task<List<WanLinkSpeedHistory>> ReadWanLinkSpeedHistoryAsync(
        List<UniFi.Models.UniFiDeviceResponse> devices, DiagnosticsOptions? options)
    {
        if (!(options?.RunPerformanceAnalyzer ?? true)) return new List<WanLinkSpeedHistory>();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            return await Monitoring.WanLinkSpeedHistoryReader.ReadAsync(_influx, devices, DateTime.UtcNow, cts.Token);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WAN link speed history unavailable for diagnostics");
            return new List<WanLinkSpeedHistory>();
        }
    }

    private static DiagnosticsResult CreateErrorResult(string title, string message)
    {
        return new DiagnosticsResult
        {
            Timestamp = DateTime.UtcNow,
            // Add a synthetic issue to show the error
            ApLockIssues = new List<ApLockIssue>
            {
                new ApLockIssue
                {
                    ClientName = title,
                    Recommendation = message,
                    Severity = ApLockSeverity.Unknown
                }
            }
        };
    }
}
