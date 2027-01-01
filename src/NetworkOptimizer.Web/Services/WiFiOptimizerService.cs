using System.Text.Json;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Helpers;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.WiFi;
using NetworkOptimizer.WiFi.Analyzers;
using NetworkOptimizer.WiFi.Helpers;
using NetworkOptimizer.WiFi.Models;
using NetworkOptimizer.WiFi.Providers;
using NetworkOptimizer.WiFi.Rules;
using NetworkOptimizer.WiFi.Services;
using AuditNetworkInfo = NetworkOptimizer.Audit.Models.NetworkInfo;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Service layer for Wi-Fi Optimizer feature.
/// Coordinates data providers and analyzers.
/// </summary>
public class WiFiOptimizerService : IWiFiScanService
{
    private readonly UniFiConnectionService _connectionService;
    private readonly ILogger<WiFiOptimizerService> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly SiteHealthScorer _healthScorer;
    private readonly WiFiOptimizerEngine _optimizerEngine;
    private readonly VlanAnalyzer _vlanAnalyzer;
    private readonly HeatmapDataCache _heatmapCache;
    private readonly FloorPlanService _floorPlanService;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly PlannedApService _plannedApService;
    private readonly ChannelRecommendationService _channelRecommendationService;
    private readonly NetworkOptimizer.Storage.Interfaces.IChannelMemoryRepository _channelMemoryRepository;
    private readonly NetworkOptimizer.Storage.Interfaces.IWiFiInsightRepository _wifiInsights;
    /// <summary>
    /// The registry rather than a MonitoringInfluxClient directly: the client is IAsyncDisposable,
    /// and injecting it here put one into scopes this service creates and disposes synchronously,
    /// which throws and took down propagation loading and the whole channel analysis with it. The
    /// registry owns its clients, so nothing scope-owned is added.
    /// </summary>
    private readonly MonitoringInfluxRegistry _influxRegistry;
    private readonly ChannelPlanCache _planCache;

    /// <summary>
    /// AP-measured client readings, laid over the console data the provider builds. Optional in
    /// every sense: with no AP Agent covering an access point it yields nothing and the console
    /// path stands alone.
    /// </summary>
    private readonly NetworkOptimizer.WiFi.Providers.IMeasuredWirelessClientSource _measuredClients;

    /// <summary>
    /// The agent's presence verdict for the roster's online gate, plus the roster nudge that says
    /// when the cached console client list is worth re-reading. Both no-op without AP Agents.
    /// </summary>
    private readonly NetworkOptimizer.Core.Interfaces.IAgentClientPresenceSource _agentPresence;
    private readonly ApAgent.ApAgentTelemetryRegistry _apAgentTelemetry;
    private readonly ApAgent.ApAgentInsightsRegistry _apAgentInsights;

    /// <summary>Vendor for the neighbors an AP Agent's scan adds; the console's rows carry their own.</summary>
    private readonly NetworkOptimizer.Audit.Services.IIeeeOuiDatabase _ouiDatabase;

    /// <summary>UniFi's device catalog, so a device type set by hand in UniFi Network counts.</summary>
    private readonly FingerprintDatabaseService _fingerprintService;

    /// <summary>LAN Health, which detects the mesh findings this page lists beside its own (<see cref="Monitoring.LanHealth.LanHealthWifiFindings"/>).</summary>
    private readonly Monitoring.LanHealth.ILanHealthService _lanHealth;
    private readonly IDisplayTimeZone _displayTime;

    /// <summary>
    /// Ceiling on the client-rate history query. Client evidence is an enhancement; waiting on it
    /// is never worth making the analysis feel broken.
    /// </summary>
    private static readonly TimeSpan ClientRateQueryTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Ceiling on LAN Health's report for its mesh findings; past it the page shows its own issues alone.</summary>
    private static readonly TimeSpan LanHealthTimeout = TimeSpan.FromSeconds(10);
    // Captured at construction (when this scope's site is known) so the fresh scopes
    // below can be pinned to the same site - they may run after the original scope's
    // ambient HTTP context is gone, or inside a pinned background scope whose pin a
    // fresh scope would not inherit.
    private readonly string _siteSlug;
    private readonly Licensing.LicenseStateService _licenseState;

    // Cached data (refreshed on demand)
    private List<AccessPointSnapshot>? _cachedAps;
    private List<WirelessClientSnapshot>? _cachedClients;
    private List<WlanConfiguration>? _cachedWlanConfigs;
    private List<AuditNetworkInfo>? _cachedNetworks;
    private RoamingTopology? _cachedRoamingData;
    private SiteHealthScore? _cachedHealthScore;
    private DateTimeOffset _lastRefresh = DateTimeOffset.MinValue;
    private readonly TimeSpan _cacheExpiry = TimeSpan.FromSeconds(30);
    // Serializes health-score refreshes. Overlapping calls (initial load racing the Overview
    // auto-refresh) otherwise interleave on the shared _cachedHealthScore field and append
    // each finding twice, showing duplicate Health Issues entries.
    private readonly SemaphoreSlim _healthScoreLock = new(1, 1);

    public WiFiOptimizerService(
        UniFiConnectionService connectionService,
        WiFiOptimizerEngine optimizerEngine,
        VlanAnalyzer vlanAnalyzer,
        HeatmapDataCache heatmapCache,
        FloorPlanService floorPlanService,
        IServiceScopeFactory serviceScopeFactory,
        PlannedApService plannedApService,
        ChannelRecommendationService channelRecommendationService,
        NetworkOptimizer.Storage.Interfaces.IChannelMemoryRepository channelMemoryRepository,
        NetworkOptimizer.Storage.Interfaces.IWiFiInsightRepository wifiInsights,
        MonitoringInfluxRegistry influxRegistry,
        ChannelPlanCache planCache,
        SiteContextService siteContext,
        Licensing.LicenseStateService licenseState,
        NetworkOptimizer.WiFi.Providers.IMeasuredWirelessClientSource measuredClients,
        NetworkOptimizer.Core.Interfaces.IAgentClientPresenceSource agentPresence,
        ApAgent.ApAgentTelemetryRegistry apAgentTelemetry,
        ApAgent.ApAgentInsightsRegistry apAgentInsights,
        NetworkOptimizer.Audit.Services.IIeeeOuiDatabase ouiDatabase,
        FingerprintDatabaseService fingerprintService,
        Monitoring.LanHealth.ILanHealthService lanHealth,
        IDisplayTimeZone displayTime,
        ILogger<WiFiOptimizerService> logger,
        ILoggerFactory loggerFactory)
    {
        _ouiDatabase = ouiDatabase;
        _fingerprintService = fingerprintService;
        _lanHealth = lanHealth;
        _displayTime = displayTime;
        _measuredClients = measuredClients;
        _agentPresence = agentPresence;
        _apAgentTelemetry = apAgentTelemetry;
        _apAgentInsights = apAgentInsights;
        _licenseState = licenseState;
        _siteSlug = siteContext.Slug;
        _connectionService = connectionService;
        _optimizerEngine = optimizerEngine;
        _vlanAnalyzer = vlanAnalyzer;
        _heatmapCache = heatmapCache;
        _floorPlanService = floorPlanService;
        _serviceScopeFactory = serviceScopeFactory;
        _plannedApService = plannedApService;
        _channelRecommendationService = channelRecommendationService;
        _channelMemoryRepository = channelMemoryRepository;
        _wifiInsights = wifiInsights;
        _influxRegistry = influxRegistry;
        _planCache = planCache;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _healthScorer = new SiteHealthScorer();
    }

    /// <summary>
    /// Creates a UniFiLiveDataProvider with required dependencies.
    /// </summary>
    private UniFiLiveDataProvider CreateProvider(NetworkOptimizer.Audit.Services.DeviceTypeDetectionService? clientDetection = null)
    {
        var discovery = new UniFiDiscovery(
            _connectionService.Client!,
            _loggerFactory.CreateLogger<UniFiDiscovery>(),
            _agentPresence);
        return new UniFiLiveDataProvider(
            _connectionService.Client!,
            discovery,
            _loggerFactory.CreateLogger<UniFiLiveDataProvider>(),
            _measuredClients,
            _agentPresence,
            clientDetection);
    }

    // Last background catalog fetch started from here, instance-wide: one try per window at most.
    private static long _lastCatalogFetchTicks;
    private static readonly TimeSpan CatalogFetchRetry = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Device-type detection set up as the Security Audit's: UniFi's fingerprint catalog (so a type
    /// picked by hand in UniFi Network counts) and the full IEEE OUI list. Uses the catalog only when
    /// it is already cached: a refresh never waits on it, because a Console that cannot reach ui.com
    /// fails the fetch and the catalog service retries on every call. A missing catalog starts one
    /// background fetch; until it lands, the fingerprint category, OUI, and name checks still run.
    /// </summary>
    private NetworkOptimizer.Audit.Services.DeviceTypeDetectionService CreateClientDetection()
    {
        var fingerprints = _fingerprintService.Cached;
        if (fingerprints == null)
            StartCatalogFetch();
        return new NetworkOptimizer.Audit.Services.DeviceTypeDetectionService(
            fingerprintDb: fingerprints,
            ieeeOuiDb: _ouiDatabase as NetworkOptimizer.Audit.Services.IeeeOuiDatabase);
    }

    private void StartCatalogFetch()
    {
        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _lastCatalogFetchTicks);
        if (now - last < CatalogFetchRetry.Ticks
            || Interlocked.CompareExchange(ref _lastCatalogFetchTicks, now, last) != last)
            return;

        var connection = _connectionService;
        var service = _fingerprintService;
        var logger = _logger;
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                await service.GetDatabaseAsync(connection, timeout.Token);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Fingerprint catalog unavailable for Wi-Fi client detection");
            }
        });
    }

    /// <summary>
    /// Whether the cached data still stands: inside the TTL, and no agent-observed membership
    /// change has come due since it was fetched. The nudge is what converges Client Stats about
    /// ten seconds after an association changes instead of a full cache period later.
    /// </summary>
    private bool CacheFresh()
        => DateTimeOffset.UtcNow - _lastRefresh < _cacheExpiry
        && !_apAgentTelemetry.GetFor(_siteSlug).RosterNudge.ShouldRefresh(_lastRefresh.UtcDateTime, DateTime.UtcNow);

    /// <summary>
    /// Get current site health score
    /// </summary>
    public async Task<SiteHealthScore?> GetSiteHealthScoreAsync(bool forceRefresh = false)
    {
        if (!_connectionService.IsConnected)
        {
            _logger.LogDebug("Cannot get health score - not connected to UniFi");
            return null;
        }

        if (!forceRefresh && _cachedHealthScore != null && CacheFresh())
        {
            return _cachedHealthScore;
        }

        await _healthScoreLock.WaitAsync();
        try
        {
            // Re-check under the lock: a concurrent caller may have refreshed while we waited.
            if (!forceRefresh && _cachedHealthScore != null && CacheFresh())
            {
                return _cachedHealthScore;
            }

            await RefreshDataAsync();
            // Scored from one copy on purpose, never the shared fields again below: a refresh from the page's
            // other loads replaces them mid-way, with radios that lack the hour applied here.
            var (aps, clients, roaming, wlans, networks) =
                (_cachedAps, _cachedClients, _cachedRoamingData, _cachedWlanConfigs, _cachedNetworks);
            if (aps == null || clients == null)
            {
                return null;
            }

            // Only online APs are considered for the additional issue checks.
            var onlineAps = aps.Where(ap => ap.IsOnline).ToList();
            await ApplyRadioHourAsync(onlineAps);
            await ApplyQuietestChannelsAsync(onlineAps);

            // Build into a local score and only publish it to the shared field once fully
            // assembled - never mutate _cachedHealthScore in place, or a caller could observe
            // (or a racing refresh could double up) a half-populated Issues list.

            // SSIDs on a network the Security Audit classes as IoT (directly or by PPSK) keep fast roaming off on
            // purpose, so the scorer never suggests turning it on there.
            var iotSsidIds = wlans != null && networks != null
                ? WiFiOptimizerContext.IoTSsidsOf(wlans, networks).Select(w => w.Id).ToHashSet()
                : null;

            var score = _healthScorer.Calculate(aps, clients, roaming, wlans, iotSsidIds);

            // Add MLO issue if enabled on Wi-Fi 7 capable APs (affects airtime efficiency)
            var hasWifi7Aps = onlineAps.Any(ap => ap.Radios.Any(r => r.Is11Be));
            var hasMloEnabledWlan = wlans?.Any(w => w.Enabled && w.MloEnabled) == true;
            if (hasWifi7Aps && hasMloEnabledWlan)
            {
                score.Issues.Add(new HealthIssue
                {
                    Severity = HealthIssueSeverity.Info,
                    Dimensions = { HealthDimension.AirtimeEfficiency },
                    RuleId = "WIFI-MLO-001",
                    Class = HealthIssueClass.Advisory,
                    Key = HealthIssueKeys.For("WIFI-MLO-001"),
                    Title = "MLO enabled",
                    Description = "Multi-Link Operation is enabled on one or more SSIDs. MLO allows Wi-Fi 7 devices to aggregate multiple bands simultaneously. Non-Wi-Fi 7 devices may see reduced throughput on 5 GHz and 6 GHz bands.",
                    Recommendation = "Consider disabling MLO if you have many non-Wi-Fi 7 devices experiencing slow speeds on 5 GHz or 6 GHz."
                });
            }

            // Check for 6 GHz capable APs with 6 GHz disabled
            var hasAps6GHz = onlineAps.Any(ap => ap.Radios.Any(r => r.Band == RadioBand.Band6GHz));
            var hasWlan6GHz = wlans?.Any(w => w.Enabled && w.EnabledBands.Contains(RadioBand.Band6GHz)) == true;
            if (hasAps6GHz && !hasWlan6GHz)
            {
                var aps6GHzCount = onlineAps.Count(ap => ap.Radios.Any(r => r.Band == RadioBand.Band6GHz));
                score.Issues.Add(new HealthIssue
                {
                    Severity = HealthIssueSeverity.Info,
                    Dimensions = { HealthDimension.ChannelHealth, HealthDimension.AirtimeEfficiency },
                    RuleId = "WIFI-6GHZ-DISABLED-001",
                    Class = HealthIssueClass.Advisory,
                    Key = HealthIssueKeys.For("WIFI-6GHZ-DISABLED-001"),
                    Title = "6 GHz disabled",
                    Description = $"You have {aps6GHzCount} access point{(aps6GHzCount > 1 ? "s" : "")} with 6 GHz radios, but no SSIDs are broadcasting on 6 GHz. Enabling 6 GHz can offload Wi-Fi 6E/7 capable devices from congested 2.4 GHz and 5 GHz bands.",
                    Recommendation = "Enable 6 GHz on your SSIDs in UniFi Network: Settings > WiFi > (SSID) > Radio Band."
                });
            }

            // Run WiFi Optimizer rules for IoT SSID separation, band steering recommendations, etc.
            if (wlans != null && networks != null)
            {
                var context = await BuildOptimizerContextAsync(onlineAps, clients, wlans, networks);
                _optimizerEngine.EvaluateRules(score, context);
            }

            // LAN Health's mesh findings about the radio or the air, as LAN Health words them, over its default window.
            try
            {
                using var timeout = new CancellationTokenSource(LanHealthTimeout);
                var lan = await _lanHealth.GetReportAsync(48, _displayTime.Zone, _displayTime.Format, timeout.Token);
                score.Issues.AddRange(Monitoring.LanHealth.LanHealthWifiFindings.ToIssues(lan));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "LAN Health findings unavailable for Wi-Fi Optimizer (site {Site})", _siteSlug);
            }

            // Acknowledged issues stay in the list and the score; the UI decides what to hide.
            try
            {
                var acknowledged = await _wifiInsights.GetAcknowledgedIssueKeysAsync();
                foreach (var issue in score.Issues)
                    issue.IsAcknowledged = !string.IsNullOrEmpty(issue.Key) && acknowledged.Contains(issue.Key);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not load Wi-Fi issue acknowledgments; showing every issue as active");
            }

            _cachedHealthScore = score;
            return score;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to calculate site health score");
            return null;
        }
        finally
        {
            _healthScoreLock.Release();
        }
    }

    /// <summary>Hard bound on the last hour's radio stats read; on timeout the radios keep their latest reading only.</summary>
    private static readonly TimeSpan RadioHourQueryTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Sets each radio's utilization and TX retries over the last hour, from the console's 5-minute
    /// AP stats. The busy-radio and retry issues gate on the hour, never one spiky reading; a radio
    /// the console has no rows for keeps them null and the issues fall back to its latest.
    /// One report call covers every AP, and the result is shared per site for the TTL.
    /// </summary>
    private async Task ApplyRadioHourAsync(List<AccessPointSnapshot> aps)
    {
        if (aps.Count == 0 || _connectionService.Client == null) return;

        var hour = await _planCache.GetOrBuildRadioHoursAsync(_siteSlug, async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(RadioHourQueryTimeout);
                var end = DateTimeOffset.UtcNow;
                var rows = await CreateProvider().GetApMetricsAsync(
                    aps.Select(ap => ap.Mac).ToArray(), end.AddHours(-1), end, MetricGranularity.FiveMinutes, timeout.Token);
                var hours = WiFiAnalysisHelpers.HourByRadio(rows);
                await AddTopRetryClientsAsync(aps, hours, end.UtcDateTime);
                return hours;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Last hour's radio stats unavailable; busy-radio and retry issues use the latest reading (site {Site})", _siteSlug);
                return new Dictionary<(string, RadioBand), RadioHour>();
            }
        });

        foreach (var ap in aps)
        {
            foreach (var radio in ap.Radios)
            {
                if (hour.TryGetValue((ap.Mac.ToLowerInvariant(), radio.Band), out var h))
                {
                    radio.HourUtilizationAvg = h.UtilizationAvg;
                    radio.HourUtilizationPeak = h.UtilizationPeak;
                    radio.HourTxRetryPct = h.TxRetryPct;
                    radio.HourTxRetryPeakPct = h.TxRetryPeakPct;
                    radio.HourTopRetryClient = h.TopRetryClient is { } top ? top with { Name = ClientName(top.Mac) } : null;
                }
            }
        }

        string? ClientName(string mac) => _cachedClients?
            .FirstOrDefault(c => c.Mac.Equals(mac, StringComparison.OrdinalIgnoreCase))?.Name is { Length: > 0 } name ? name : null;
    }

    /// <summary>Most radios one read names a client for, worst first, so a large site's read stays bounded.</summary>
    private const int MaxRetryRadiosRead = 20;

    /// <summary>
    /// Adds who caused the retries to each radio over its retry threshold, from the AP Agent's per-client
    /// counters. Only those radios are read, in one query of one hour. Any failure leaves the hour as it
    /// was: the issue is then raised without naming a client.
    /// </summary>
    private async Task AddTopRetryClientsAsync(
        List<AccessPointSnapshot> aps, Dictionary<(string Mac, RadioBand Band), RadioHour> hours, DateTime end)
    {
        // Radios with no live agent reading are read too, on purpose: right after a start none has one yet, and
        // the hour is kept for minutes. Those with one go first, so the limit is never spent on the others.
        var high = aps.SelectMany(ap => ap.Radios.Select(r => (Mac: ap.Mac.ToLowerInvariant(), Radio: r)))
            .Where(x => hours.TryGetValue((x.Mac, x.Radio.Band), out var h)
                && h.TxRetryPct > HighTxRetryRule.Thresholds(x.Radio.Band).Warning)
            .OrderByDescending(x => x.Radio.MeasuredAt.HasValue)
            .ThenByDescending(x => hours[(x.Mac, x.Radio.Band)].TxRetryPct)
            .Select(x => (x.Mac, x.Radio.Band))
            .Distinct()
            .Take(MaxRetryRadiosRead).ToList();
        if (high.Count == 0) return;
        try
        {
            using var timeout = new CancellationTokenSource(RadioHourQueryTimeout);
            var rows = await _influxRegistry.GetFor(_siteSlug).QueryRadioClientRetriesAsync(
                high.Select(r => (r.Mac, ApAgent.ApAgentWidthDemand.BandTag(r.Band))).ToList(), end.AddHours(-1), end, timeout.Token);
            foreach (var (mac, band) in high)
            {
                var onRadio = rows.Where(r => r.ApMac == mac && r.Band == ApAgent.ApAgentWidthDemand.BandTag(band));
                hours[(mac, band)] = hours[(mac, band)] with { TopRetryClient = ApAgent.RadioRetryAttribution.TopClient(onRadio) };
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Per-client retries unavailable; retry issues name no client (site {Site})", _siteSlug);
        }
    }

    /// <summary>
    /// Sets each radio's quietest achievable utilization: the lowest spectrum-scan reading among
    /// the channels the recommender would consider for it, under the console's DFS preference.
    /// The health score measures each radio from there, so busy air the site cannot escape costs
    /// nothing. A radio without a scan keeps null and is scored the old way. Shared per site for
    /// the TTL, since the scans and the DFS preference are console reads.
    /// </summary>
    private async Task ApplyQuietestChannelsAsync(List<AccessPointSnapshot> aps)
    {
        if (aps.Count == 0) return;

        var quietest = await _planCache.GetOrBuildQuietestChannelsAsync(_siteSlug, async () =>
        {
            var result = new Dictionary<(string, RadioBand), int>();
            try
            {
                var scans = await GetChannelScanResultsAsync(
                    startTime: DateTimeOffset.UtcNow.AddHours(-ChannelRecommendationService.ScanLookbackHours));
                var regulatory = await GetRegulatoryChannelsAsync();
                var dfs = await GetDefaultDfsPreferenceAsync();
                foreach (var ap in aps)
                {
                    foreach (var radio in ap.Radios.Where(r => r.Channel.HasValue))
                    {
                        var scan = scans
                            .Where(s => s.Band == radio.Band && s.ApMac.Equals(ap.Mac, StringComparison.OrdinalIgnoreCase) && s.Channels.Count > 0)
                            .OrderByDescending(s => s.SpectrumTableTime)
                            .FirstOrDefault();
                        if (_channelRecommendationService.QuietestCandidateUtilization(radio.Band, radio, scan, regulatory, dfs) is { } best)
                            result[(ap.Mac.ToLowerInvariant(), radio.Band)] = best;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Spectrum scans unavailable; Channel Health scores radios without their quietest channel (site {Site})", _siteSlug);
            }
            return result;
        });

        foreach (var ap in aps)
            foreach (var radio in ap.Radios)
                if (quietest.TryGetValue((ap.Mac.ToLowerInvariant(), radio.Band), out var best))
                    radio.QuietestChannelUtilization = best;
    }

    /// <summary>
    /// Get all access points with current Wi-Fi data
    /// </summary>
    public async Task<List<AccessPointSnapshot>> GetAccessPointsAsync(bool forceRefresh = false)
    {
        if (!_connectionService.IsConnected)
        {
            return new List<AccessPointSnapshot>();
        }

        if (!forceRefresh && _cachedAps != null && CacheFresh())
        {
            return _cachedAps;
        }

        await RefreshDataAsync(bypassClientCache: forceRefresh);
        return _cachedAps ?? new List<AccessPointSnapshot>();
    }

    /// <summary>
    /// Get all wireless clients with current connection data
    /// </summary>
    public async Task<List<WirelessClientSnapshot>> GetWirelessClientsAsync(bool forceRefresh = false)
    {
        if (!_connectionService.IsConnected)
        {
            return new List<WirelessClientSnapshot>();
        }

        if (!forceRefresh && _cachedClients != null && CacheFresh())
        {
            return _cachedClients;
        }

        await RefreshDataAsync();
        return _cachedClients ?? new List<WirelessClientSnapshot>();
    }

    /// <summary>
    /// Get roaming topology data
    /// </summary>
    public async Task<RoamingTopology?> GetRoamingTopologyAsync(bool forceRefresh = false)
    {
        if (!_connectionService.IsConnected)
        {
            return null;
        }

        if (!forceRefresh && _cachedRoamingData != null && CacheFresh())
        {
            return _cachedRoamingData;
        }

        await RefreshDataAsync();
        return _cachedRoamingData;
    }

    /// <summary>
    /// Get WLAN configurations with band steering settings
    /// </summary>
    public async Task<List<WlanConfiguration>> GetWlanConfigurationsAsync(bool forceRefresh = false)
    {
        if (!_connectionService.IsConnected)
        {
            return new List<WlanConfiguration>();
        }

        if (!forceRefresh && _cachedWlanConfigs != null && CacheFresh())
        {
            return _cachedWlanConfigs;
        }

        await RefreshDataAsync();
        return _cachedWlanConfigs ?? new List<WlanConfiguration>();
    }

    /// <summary>
    /// Get summary statistics for dashboard display
    /// </summary>
    public async Task<WiFiSummary> GetSummaryAsync()
    {
        var summary = new WiFiSummary();

        if (!_connectionService.IsConnected)
        {
            return summary;
        }

        try
        {
            var aps = await GetAccessPointsAsync();
            var clients = await GetWirelessClientsAsync();
            var healthScore = await GetSiteHealthScoreAsync();

            summary.TotalAps = aps.Count;
            var onlineClients = clients.Where(c => c.IsOnline).ToList();
            summary.TotalClients = onlineClients.Count;
            summary.ClientsOn2_4GHz = onlineClients.Count(c => c.Band == RadioBand.Band2_4GHz);
            summary.ClientsOn5GHz = onlineClients.Count(c => c.Band == RadioBand.Band5GHz);
            summary.ClientsOn6GHz = onlineClients.Count(c => c.Band == RadioBand.Band6GHz);
            summary.HealthScore = healthScore?.OverallScore;
            summary.HealthGrade = healthScore?.Grade;

            // UniFi's -1 means no score, not a score.
            if (onlineClients.Any(c => c.Satisfaction is >= 0))
            {
                summary.AvgSatisfaction = (int)onlineClients
                    .Where(c => c.Satisfaction is >= 0)
                    .Average(c => c.Satisfaction!.Value);
            }

            if (onlineClients.Any(c => c.Signal.HasValue))
            {
                summary.AvgSignal = (int)onlineClients
                    .Where(c => c.Signal.HasValue)
                    .Average(c => c.Signal!.Value);
            }

            summary.WeakSignalClients = onlineClients.Count(c => c.Signal.HasValue && SignalClassification.IsWeakSignal(c.Signal.Value, c.Band));

            // Check if MLO is enabled on any enabled WLAN
            var wlanConfigs = await GetWlanConfigurationsAsync();
            summary.MloEnabled = wlanConfigs.Any(w => w.Enabled && w.MloEnabled);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get Wi-Fi summary");
        }

        return summary;
    }

    /// <summary>
    /// The site's networks with the purpose Security Audit gives each one, the user's overrides included. Reads only the
    /// network list, never the APs and clients a refresh reads. Null when the console did not answer.
    /// </summary>
    public async Task<List<AuditNetworkInfo>?> GetClassifiedNetworksAsync(CancellationToken cancellationToken = default)
    {
        if (!_connectionService.IsConnected || _connectionService.Client is not { } client) return null;
        var configs = await client.GetNetworkConfigsAsync(cancellationToken);
        // Every console has a network: an empty list is a read that failed.
        return configs.Count == 0 ? null : await ClassifyNetworksAsync(configs);
    }

    private async Task<List<AuditNetworkInfo>> ClassifyNetworksAsync(List<UniFiNetworkConfig> networkConfigs)
    {
        var networks = networkConfigs
            .Where(n => !n.Purpose.Equals("wan", StringComparison.OrdinalIgnoreCase))
            .Select(n => new AuditNetworkInfo
            {
                Id = n.Id,
                Name = n.Name,
                VlanId = n.Vlan ?? 1,
                Purpose = _vlanAnalyzer.ClassifyNetwork(n.Name, n.Purpose, n.Vlan ?? 1,
                    n.DhcpdEnabled, null, n.InternetAccessEnabled, n.FirewallZoneId, null),
                Subnet = n.IpSubnet,
                DhcpEnabled = n.DhcpdEnabled,
                InternetAccessEnabled = n.InternetAccessEnabled,
                Enabled = n.Enabled,
                FirewallZoneId = n.FirewallZoneId,
                NetworkGroup = n.Networkgroup
            })
            .ToList();

        // Apply user purpose overrides (same overrides used by Security Audit).
        // Per-site key, read via a scope pinned to this service's site: the
        // singleton settings service resolves the ambient context internally,
        // which is absent when this runs inside a background collection loop.
        string? overridesJson;
        using (var overridesScope = _serviceScopeFactory.CreateScope())
        {
            overridesScope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(_siteSlug);
            overridesJson = await overridesScope.ServiceProvider
                .GetRequiredService<NetworkOptimizer.Storage.Interfaces.ISettingsRepository>()
                .GetSystemSettingAsync("audit:networkPurposeOverrides");
        }
        if (!string.IsNullOrEmpty(overridesJson))
        {
            try
            {
                var overrides = JsonSerializer.Deserialize<Dictionary<string, string>>(overridesJson);
                _vlanAnalyzer.ApplyPurposeOverrides(networks, overrides);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Failed to parse network purpose overrides");
            }
        }
        return networks;
    }

    private async Task RefreshDataAsync(bool bypassClientCache = false)
    {
        if (_connectionService.Client == null)
        {
            _logger.LogWarning("UniFi client not available");
            return;
        }

        try
        {
            var provider = CreateProvider(CreateClientDetection());

            // Fetch data in parallel - use Task.WhenAll to start all tasks,
            // but handle individual failures so one bad task doesn't block everything.
            // On an explicit refresh (forceRefresh), bypass the client device-list cache so the
            // AP snapshots reflect live state - e.g. a freshly re-paired mesh uplink.
            var apsTask = provider.GetAccessPointsAsync(useCache: !bypassClientCache);
            var clientsTask = provider.GetWirelessClientsAsync();
            var roamingTask = provider.GetRoamingTopologyAsync();
            var wlanTask = provider.GetWlanConfigurationsAsync();
            var networkTask = _connectionService.Client.GetNetworkConfigsAsync();

            // Wait for all tasks, even if some fail
            await Task.WhenAll(
                apsTask.ContinueWith(_ => { }, TaskContinuationOptions.ExecuteSynchronously),
                clientsTask.ContinueWith(_ => { }, TaskContinuationOptions.ExecuteSynchronously),
                roamingTask.ContinueWith(_ => { }, TaskContinuationOptions.ExecuteSynchronously),
                wlanTask.ContinueWith(_ => { }, TaskContinuationOptions.ExecuteSynchronously),
                networkTask.ContinueWith(_ => { }, TaskContinuationOptions.ExecuteSynchronously));

            // Extract results, logging failures individually
            if (apsTask.IsCompletedSuccessfully)
            {
                var aps = WiFiAnalysisHelpers.SortByIp(apsTask.Result);
                // Before the enricher, which takes a block center only for the channel the snapshot is on.
                await CorrectRadiosAheadOfLiveStatsAsync(aps);
                // Radios an AP Agent covers carry their measured block center; the console never
                // reports it. Applied here so the health rules, the channel recommender, and the
                // Wi-Fi Optimizer tabs all read the same snapshot.
                var collector = _apAgentTelemetry.GetFor(_siteSlug);
                var centers = ApAgent.ApAgentRadioEnricher.Apply(aps, collector.RadioAirtime, collector.NoiseFloorHourMedian);
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    foreach (var byAp in centers.GroupBy(t => t.ApName))
                        _logger.LogDebug("[ChannelCenter] {ApName}: {Radios}", byAp.Key, string.Join("; ", byAp));
                }
                _cachedAps = aps;
            }
            else if (apsTask.IsFaulted)
            {
                _logger.LogError(apsTask.Exception?.InnerException, "Failed to fetch access points");
            }

            if (clientsTask.IsCompletedSuccessfully)
            {
                _cachedClients = clientsTask.Result;
            }
            else if (clientsTask.IsFaulted)
            {
                _logger.LogError(clientsTask.Exception?.InnerException, "Failed to fetch wireless clients");
            }

            if (roamingTask.IsCompletedSuccessfully)
            {
                _cachedRoamingData = roamingTask.Result;
            }
            else if (roamingTask.IsFaulted)
            {
                _logger.LogWarning(roamingTask.Exception?.InnerException, "Failed to fetch roaming topology");
            }

            if (wlanTask.IsCompletedSuccessfully)
            {
                _cachedWlanConfigs = wlanTask.Result;
            }
            else if (wlanTask.IsFaulted)
            {
                _logger.LogWarning(wlanTask.Exception?.InnerException, "Failed to fetch WLAN configurations");
            }

            // Convert UniFi network configs to classified NetworkInfo using VlanAnalyzer
            if (networkTask.IsCompletedSuccessfully)
            {
                _cachedNetworks = await ClassifyNetworksAsync(networkTask.Result);
            }
            else if (networkTask.IsFaulted)
            {
                _logger.LogWarning(networkTask.Exception?.InnerException, "Failed to fetch network configs");
            }

            _lastRefresh = DateTimeOffset.UtcNow;

            // Enrich roaming topology with proper model names from AP data
            if (_cachedRoamingData != null && _cachedAps is { Count: > 0 })
            {
                foreach (var vertex in _cachedRoamingData.Vertices)
                {
                    var ap = _cachedAps.FirstOrDefault(a =>
                        string.Equals(a.Mac, vertex.Mac, StringComparison.OrdinalIgnoreCase));
                    if (ap != null)
                    {
                        vertex.Model = ap.Model; // Use the friendly model name
                    }
                }
            }

            _logger.LogDebug("Refreshed Wi-Fi data: {ApCount} APs, {ClientCount} clients",
                _cachedAps?.Count ?? 0, _cachedClients?.Count ?? 0);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to refresh Wi-Fi data from UniFi");
        }
    }

    /// <summary>
    /// Clear cached data to force refresh on next request
    /// </summary>
    public void ClearCache()
    {
        _cachedAps = null;
        _cachedClients = null;
        _cachedWlanConfigs = null;
        _cachedNetworks = null;
        _cachedRoamingData = null;
        _cachedHealthScore = null;
        _cachedScanResults = null;
        _lastRefresh = DateTimeOffset.MinValue;
    }

    /// <summary>
    /// Build the context for WiFi Optimizer rules evaluation.
    /// </summary>
    private async Task<WiFiOptimizerContext> BuildOptimizerContextAsync(
        List<AccessPointSnapshot> aps,
        List<WirelessClientSnapshot> clients,
        List<WlanConfiguration> wlans,
        List<AuditNetworkInfo> networks)
    {
        // Covered APs and their clients carry what only the agent measures about an association;
        // on a console-only site every one of those fields stays null.
        await EnrichWithAgentEvidenceAsync(aps, clients);

        // Determine which APs have which bands available
        var has5gAps = aps.Any(ap => ap.Radios.Any(r => r.Band == RadioBand.Band5GHz && r.Channel.HasValue));
        var has6gAps = aps.Any(ap => ap.Radios.Any(r => r.Band == RadioBand.Band6GHz && r.Channel.HasValue));

        // Classify clients
        var legacyClients = new List<WirelessClientSnapshot>();
        var steerableClients = new List<WirelessClientSnapshot>();

        foreach (var client in clients)
        {
            var supports5g = client.Capabilities.Supports5GHz;
            var supports6g = client.Capabilities.Supports6GHz;

            if (client.Band == RadioBand.Band2_4GHz)
            {
                if (supports6g && has6gAps)
                    steerableClients.Add(client);
                else if (supports5g && has5gAps)
                    steerableClients.Add(client);
                else
                    legacyClients.Add(client); // 2.4 GHz only
            }
            else if (client.Band == RadioBand.Band5GHz && supports6g && has6gAps)
            {
                steerableClients.Add(client);
            }
        }

        // Load propagation data for spatial interference checking
        ApPropagationContext? propCtx = null;
        try
        {
            // Resolve ApMapService lazily via a fresh scope to avoid circular dependency
            // (ApMapService -> WiFiOptimizerService -> ApMapService) and to survive
            // Blazor circuit disposal (the original scoped IServiceProvider can be disposed).
            // Pinned to this service's site: a fresh scope does not inherit the original
            // scope's site (ambient context may be gone, or the pin was explicit).
            using var scope = _serviceScopeFactory.CreateScope();
            scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(_siteSlug);
            var apMapService = scope.ServiceProvider.GetRequiredService<ApMapService>();
            var cached = await _heatmapCache.GetOrLoadAsync(_floorPlanService, apMapService, _plannedApService);
            // The cache keeps the AP list it loaded with, and one loaded while the console was down or restarting
            // lacks APs it has now: those would read as unplaced and lose the distance check. Reload when one is missing.
            var cachedMacs = cached.ApMarkers.Select(m => m.Mac).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (aps.Any(ap => !cachedMacs.Contains(ap.Mac)))
            {
                _heatmapCache.Invalidate();
                cached = await _heatmapCache.GetOrLoadAsync(_floorPlanService, apMapService, _plannedApService);
            }
            var placedAps = cached.ApMarkers
                .Where(a => a.Latitude.HasValue && a.Longitude.HasValue)
                .ToList();

            if (placedAps.Count > 0)
            {
                propCtx = new ApPropagationContext
                {
                    ApsByMac = placedAps.ToDictionary(
                        a => a.Mac.ToLowerInvariant(),
                        a => new PropagationAp
                        {
                            Mac = a.Mac,
                            Model = a.Model,
                            Latitude = a.Latitude!.Value,
                            Longitude = a.Longitude!.Value,
                            Floor = a.Floor ?? 1,
                            OrientationDeg = a.OrientationDeg,
                            MountType = a.MountType,
                            HeightM = a.HeightM,
                            TiltDeg = a.TiltDeg
                        }),
                    WallsByFloor = cached.WallsByFloor,
                    Buildings = cached.BuildingFloorInfos
                };
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to load propagation data for interference checking");
        }

        return new WiFiOptimizerContext
        {
            Wlans = wlans,
            Networks = networks,
            AccessPoints = aps,
            Clients = clients,
            LegacyClients = legacyClients,
            SteerableClients = steerableClients,
            PropagationContext = propCtx
        };
    }

    // Cached regulatory channel data (rarely changes - per country/regulatory domain)
    private RegulatoryChannelData? _cachedRegulatoryChannels;
    private DateTimeOffset _regulatoryChannelsFetchTime = DateTimeOffset.MinValue;
    private static readonly TimeSpan RegulatoryChannelsCacheExpiry = TimeSpan.FromMinutes(30);

    // Cached channel scan results (keyed by time range)
    private List<ChannelScanResult>? _cachedScanResults;
    private string? _cachedScanResultsTimeKey;

    // Rolling per-(AP, band) neighbor sighting history, so a channel's external load reflects the
    // fullest recent scan rather than a single under-detecting one. A neighbor that isn't
    // transmitting during one scan window would otherwise drop out and make its channel look
    // spuriously clean, which flickers marginal channel-plan moves in and out. See NeighborSightingPool.
    private readonly object _sightingHistoryLock = new();
    private readonly Dictionary<string, List<(NeighborNetwork Neighbor, DateTimeOffset SeenAt)>> _neighborSightingHistory = new();
    private static readonly TimeSpan NeighborSightingWindow = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Get RF environment channel scan results from APs
    /// </summary>
    /// <param name="forceRefresh">Force refresh even if cached</param>
    /// <param name="startTime">Optional: filter to networks seen since this time</param>
    /// <param name="endTime">Optional: filter to networks seen until this time</param>
    public async Task<List<ChannelScanResult>> GetChannelScanResultsAsync(
        bool forceRefresh = false,
        DateTimeOffset? startTime = null,
        DateTimeOffset? endTime = null)
    {
        if (!_connectionService.IsConnected || _connectionService.Client == null)
        {
            _logger.LogDebug("Cannot get scan results - not connected to UniFi");
            return new List<ChannelScanResult>();
        }

        // Create cache key based on the time range, bucketed to the minute. The recommendation
        // engine requests startTime = now - lookback, which moves every second; keying on the
        // exact second meant the key changed on every call and the cache never hit - every run
        // re-fetched scans from the controller, and the overview card and channel-plan tab could
        // land on different scan snapshots (showing different recommendations). Bucketing lets
        // calls within the cache window reuse the same snapshot.
        static long MinuteBucket(DateTimeOffset? t) =>
            t.HasValue ? (long)Math.Round(t.Value.ToUnixTimeSeconds() / 60.0) : -1;
        var timeKey = $"{MinuteBucket(startTime)}_{MinuteBucket(endTime)}";
        var cacheValid = !forceRefresh
            && _cachedScanResults != null
            && _cachedScanResultsTimeKey == timeKey
            && DateTimeOffset.UtcNow - _lastRefresh < _cacheExpiry;

        if (cacheValid)
        {
            return _cachedScanResults!;
        }

        try
        {
            var provider = CreateProvider();

            var fresh = await provider.GetChannelScanResultsAsync(
                apMac: null,
                startTime: startTime,
                endTime: endTime);
            // What agent-covered APs hear right now, laid over the console's scan for the same
            // AP and band. A covered AP with a spectrum table has no scan gap, so the quick-scan
            // targets exclude it without a rule of their own.
            var siteBssids = await BuildSiteBssidsAsync();
            var merged = ApAgent.ApAgentScanMerger.Apply(
                fresh, _apAgentTelemetry.GetFor(_siteSlug).ScanFor, DateTimeOffset.UtcNow, siteBssids, _ouiDatabase.GetVendor);
            if (merged > 0)
                _logger.LogDebug("[AgentScan] {Count} AP/band scan result(s) carry AP Agent neighbors or spectrum (site {Site})", merged, _siteSlug);
            // Record raw sightings for the rolling window, but cache and return the RAW scan -
            // the live RF Environment view must show the current scan, not a pooled union. Only
            // the channel recommendation reads the pooled view (see PoolNeighborSightings).
            RecordNeighborSightings(fresh);
            _cachedScanResults = fresh;
            _cachedScanResultsTimeKey = timeKey;
            return _cachedScanResults;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get channel scan results");
            return new List<ChannelScanResult>();
        }
    }

    /// <summary>
    /// The site's own BSSIDs: every AP's console VAPs and base MAC, then each AP Agent's VAP table,
    /// which also names the mesh backhaul and hidden VAPs the console leaves out.
    /// </summary>
    private async Task<NetworkOptimizer.WiFi.Helpers.SiteBssidLookup> BuildSiteBssidsAsync()
    {
        var aps = await GetAccessPointsAsync();
        var lookup = NetworkOptimizer.WiFi.Helpers.SiteBssidLookup.Build(aps);
        var names = aps.Where(a => !string.IsNullOrEmpty(a.Mac))
            .GroupBy(a => a.Mac, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Name, StringComparer.OrdinalIgnoreCase);
        foreach (var (apMac, vaps) in _apAgentInsights.GetFor(_siteSlug).Roams.VapsByAp)
        {
            if (!names.TryGetValue(apMac, out var apName)) continue;
            foreach (var vap in vaps)
                lookup.AddVap(vap.Bssid, apMac, apName, vap.Essid);
        }
        return lookup;
    }

    /// <summary>
    /// (AP, band) pairs that have no recent per-channel spectrum-scan measurement, so their channel
    /// recommendation falls back to the neighbor (external) scan. A non-disruptive quick-scan fills
    /// them (see <see cref="RunQuickScansAsync"/>). Derived from the same scan snapshot the
    /// recommendation uses, so it reflects exactly what the engine is working with. An AP that cannot
    /// quick-scan is listed with <see cref="SpectrumScanGap.SupportsQuickScan"/> false.
    /// </summary>
    public async Task<List<SpectrumScanGap>> GetSpectrumScanGapsAsync()
    {
        var scans = await GetChannelScanResultsAsync(
            startTime: DateTimeOffset.UtcNow.AddHours(-ChannelRecommendationService.ScanLookbackHours));

        return BuildScanGaps(scans, await CreateProvider().GetAccessPointsAsync());
    }

    internal static List<SpectrumScanGap> BuildScanGaps(
        IEnumerable<ChannelScanResult> scans, IReadOnlyCollection<AccessPointSnapshot> aps)
    {
        var apByMac = aps.ToDictionary(a => a.Mac, StringComparer.OrdinalIgnoreCase);

        // Mesh (wireless-uplink) APs can't quick-scan without dropping their uplink, so the controller
        // refuses - don't list gaps the user can never fill.
        var meshChildMacs = aps.Where(a => a.IsMeshChild)
            .Select(a => a.Mac)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return scans
            .Where(s => s.Channels.Count == 0 && !meshChildMacs.Contains(s.ApMac))
            .Select(s =>
            {
                apByMac.TryGetValue(s.ApMac, out var ap);
                var hasScanRadio = ap?.HasDedicatedScanRadio ?? false;
                // A mesh parent only matters for the warning when it lacks a dedicated scan radio
                // (then scanning its uplink band drops children; with a scan radio the uplink is safe).
                var isMeshParent = (ap?.MeshChildren.Count ?? 0) > 0;
                return new SpectrumScanGap(
                    s.ApMac, s.ApName ?? s.ApMac, s.Band, s.Band.ToUniFiCode(), hasScanRadio, isMeshParent,
                    ap?.SupportsQuickScan ?? true);
            })
            .ToList();
    }

    /// <summary>
    /// (AP, band) pairs whose recommendation is being driven or held by a STALE, uncorroborated
    /// spectrum-scan reading (see <see cref="ApChannelRecommendation.ScanRescanRecommended"/>), so a
    /// fresh quick-scan could actually change the answer. Distinct from
    /// <see cref="GetSpectrumScanGapsAsync"/>, which surfaces (AP, band) with NO scan data at all; this
    /// is present-but-aging-AND-material. Derived from an already-computed plan set, so it only costs
    /// one AP fetch for the scan-hardware enrichment, not a second recommendation pass. Mesh children
    /// are excluded - they can't quick-scan without dropping their uplink - and so are APs without
    /// quick-scan support.
    /// </summary>
    public async Task<List<SpectrumScanGap>> GetStaleScanTargetsAsync(
        IReadOnlyDictionary<RadioBand, ChannelPlan> plans)
    {
        var flagged = plans.Values
            .SelectMany(p => p.Recommendations)
            .Where(r => r.ScanRescanRecommended)
            .ToList();
        if (flagged.Count == 0) return new();

        return BuildStaleScanTargets(flagged, await CreateProvider().GetAccessPointsAsync());
    }

    internal static List<SpectrumScanGap> BuildStaleScanTargets(
        IEnumerable<ApChannelRecommendation> flagged, IReadOnlyCollection<AccessPointSnapshot> aps)
    {
        var apByMac = aps.ToDictionary(a => a.Mac, StringComparer.OrdinalIgnoreCase);
        var unscannableMacs = aps.Where(a => a.IsMeshChild || !a.SupportsQuickScan)
            .Select(a => a.Mac)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return flagged
            .Where(r => !unscannableMacs.Contains(r.ApMac))
            .Select(r =>
            {
                apByMac.TryGetValue(r.ApMac, out var ap);
                var hasScanRadio = ap?.HasDedicatedScanRadio ?? false;
                var isMeshParent = (ap?.MeshChildren.Count ?? 0) > 0;
                return new SpectrumScanGap(
                    r.ApMac, r.ApName, r.Band, r.Band.ToUniFiCode(), hasScanRadio, isMeshParent);
            })
            .ToList();
    }

    private const int QuickScanPollIntervalSeconds = 3;
    private const int QuickScanPerBandTimeoutSeconds = 150;

    /// <summary>
    /// Trigger non-disruptive quick RF scans on the given (AP, band) targets, wait for them to
    /// finish, then invalidate the scan cache so the next recommendation picks up the fresh
    /// per-channel measurements. A quick-scan does NOT disconnect clients.
    ///
    /// A radio can only scan ONE band at a time, so an AP's bands are scanned SEQUENTIALLY (trigger,
    /// wait for the AP to go idle, then the next band). Different APs scan CONCURRENTLY. Firing all of
    /// an AP's bands at once makes all but one fail - that's why an unfiltered batch only ever filled
    /// one gap per AP.
    /// </summary>
    /// <returns>The targets whose scan did not start, so the page can name them.</returns>
    public async Task<IReadOnlyList<(string ApMac, string BandCode)>> RunQuickScansAsync(
        IEnumerable<(string ApMac, string BandCode)> targets,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Licensing.LicenseGuard.EnsureOperational(_licenseState, _siteSlug);

        var list = targets.ToList();
        if (list.Count == 0 || !_connectionService.IsConnected || _connectionService.Client == null)
            return list;

        var provider = CreateProvider();

        // Scan each band at the radio's CURRENT operating width so the radio doesn't reconfigure
        // (less disruption) and the result buckets line up with the operating channel.
        var widthByApBand = new Dictionary<(string Mac, string BandCode), int>();
        foreach (var ap in await provider.GetAccessPointsAsync())
            foreach (var radio in ap.Radios)
                if (radio.ChannelWidth is int w)
                    widthByApBand[(ap.Mac, radio.Band.ToUniFiCode())] = w;

        // Report progress as each band scan STARTS (bands run sequentially within an AP but APs run
        // concurrently, so the counter is shared and bumped atomically). Counting at start - not
        // completion - means the UI shows "scanning band N" while that band is actually in flight,
        // and never sits at 0. Total = list.Count (one scan per gapped (AP, band) target).
        var bandsStarted = 0;
        void ReportBandStart()
        {
            if (progress != null)
                progress.Report(Interlocked.Increment(ref bandsStarted));
        }

        var perApScans = list
            .GroupBy(t => t.ApMac, StringComparer.OrdinalIgnoreCase)
            .Select(g => ScanApBandsSequentiallyAsync(
                provider, g.Key, g.Select(t => t.BandCode).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                widthByApBand, ReportBandStart, _logger, cancellationToken));
        (string ApMac, string BandCode)[] notStarted;
        try
        {
            notStarted = (await Task.WhenAll(perApScans)).SelectMany(n => n).ToArray();
        }
        catch (UniFiPermissionException ex)
        {
            // Insufficient UniFi role - re-throw as a UI-facing error so the user knows to fix
            // permissions rather than retry. Nothing scanned, so the cache stays valid.
            throw new ScanPermissionException(ex.Message);
        }

        // Fresh scans are in - drop the cached snapshot so the next fetch re-reads the spectrum data.
        _cachedScanResults = null;
        _cachedScanResultsTimeKey = null;
        return notStarted;
    }

    /// <summary>
    /// Scan one AP's bands one at a time, waiting for each to finish before starting the next, since
    /// the radio can only scan a single band at a time. Different APs run this concurrently. Returns
    /// the bands whose scan did not start.
    /// </summary>
    internal static async Task<List<(string ApMac, string BandCode)>> ScanApBandsSequentiallyAsync(
        IWiFiDataProvider provider, string apMac, List<string> bandCodes,
        IReadOnlyDictionary<(string Mac, string BandCode), int> widthByApBand,
        Action? onBandStart, ILogger logger, CancellationToken cancellationToken)
    {
        var notStarted = bandCodes.Select(b => (ApMac: apMac, BandCode: b)).ToList();
        foreach (var bandCode in bandCodes)
        {
            onBandStart?.Invoke();
            // Scan at the radio's current width (fall back to 20 MHz if unknown).
            var bandwidthMhz = widthByApBand.TryGetValue((apMac, bandCode), out var w) ? w : 20;
            try
            {
                if (!await provider.TriggerQuickScanAsync(apMac, bandCode, bandwidthMhz, cancellationToken))
                    continue;
                notStarted.Remove((apMac, bandCode));
                // Wait for THIS band to finish before starting the next on the same AP. If it doesn't
                // finish in time, skip the AP's remaining bands rather than fire into a still-busy
                // radio (which the controller rejects with api.err.QuickScanInProgress).
                if (!await WaitForQuickScanIdleAsync(provider, apMac, logger, cancellationToken))
                {
                    logger.LogDebug(
                        "Quick scan on {Mac} still running after {Timeout}s; skipping its remaining bands",
                        apMac, QuickScanPerBandTimeoutSeconds);
                    break;
                }
            }
            catch (UniFiPermissionException)
            {
                // Insufficient role affects every scan, not just this band - stop and let the caller
                // surface it rather than swallowing it and hammering the controller with more 403s.
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Quick scan failed for {Mac} band {Band}", apMac, bandCode);
            }
        }
        return notStarted;
    }

    /// <summary>
    /// Poll an AP until its quick-scan reports idle, so the next band on the same AP doesn't start
    /// while this one is still running. Returns true when the AP went idle, false if it was still
    /// in-progress at the timeout (caller should not start another band on it).
    /// </summary>
    private static async Task<bool> WaitForQuickScanIdleAsync(
        IWiFiDataProvider provider, string apMac, ILogger logger, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(QuickScanPerBandTimeoutSeconds);
        // Give the controller a moment to mark the scan in-progress before the first check.
        await Task.Delay(TimeSpan.FromSeconds(QuickScanPollIntervalSeconds), cancellationToken);
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                if (!await provider.IsQuickScanInProgressAsync(apMac, cancellationToken))
                    return true;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Quick scan status poll failed for {Mac}", apMac);
                return true; // can't tell - assume done rather than block the AP's other bands
            }
            await Task.Delay(TimeSpan.FromSeconds(QuickScanPollIntervalSeconds), cancellationToken);
        }
        return false;
    }

    /// <summary>
    /// Record each fresh scan's neighbor sightings into the rolling per-(AP, band) history (and
    /// prune anything past the window). Called once per fresh scan fetch; does not modify the
    /// scans, so callers still get the raw live scan back.
    /// </summary>
    private void RecordNeighborSightings(List<ChannelScanResult> fresh)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_sightingHistoryLock)
        {
            foreach (var scan in fresh)
            {
                var key = $"{scan.ApMac.ToLowerInvariant()}|{scan.Band}";
                if (!_neighborSightingHistory.TryGetValue(key, out var history))
                {
                    history = new List<(NeighborNetwork, DateTimeOffset)>();
                    _neighborSightingHistory[key] = history;
                }

                // Site BSSIDs are pooled too; the recommender drops them by IsOwnNetwork (= IsSiteBssid).
                foreach (var nb in scan.Neighbors)
                {
                    if (!string.IsNullOrEmpty(nb.Bssid))
                        history.Add((nb, now));
                }
                history.RemoveAll(s => now - s.SeenAt > NeighborSightingWindow);
            }
        }
    }

    /// <summary>
    /// Return a copy of the scans with each AP/band's neighbor list replaced by the rolling union
    /// of recent sightings, so a channel's external load reflects the fullest recent scan rather
    /// than a single under-detecting snapshot. This stabilizes marginal channel-plan moves that
    /// would otherwise flicker as consecutive scans detect slightly different neighbor sets. Used by
    /// the channel recommendation ONLY - the raw scan still drives the live RF Environment view. The
    /// originals are not mutated (the cache is shared with that view). See <see cref="NeighborSightingPool"/>.
    /// </summary>
    private List<ChannelScanResult> PoolNeighborSightings(List<ChannelScanResult> raw)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_sightingHistoryLock)
        {
            var pooled = new List<ChannelScanResult>(raw.Count);
            foreach (var scan in raw)
            {
                var key = $"{scan.ApMac.ToLowerInvariant()}|{scan.Band}";
                var neighbors = _neighborSightingHistory.TryGetValue(key, out var history)
                    ? NeighborSightingPool.Union(history, now, NeighborSightingWindow)
                    : scan.Neighbors;

                pooled.Add(new ChannelScanResult
                {
                    ApMac = scan.ApMac,
                    ApName = scan.ApName,
                    Band = scan.Band,
                    ScanTime = scan.ScanTime,
                    SpectrumTableTime = scan.SpectrumTableTime,
                    Channels = scan.Channels,
                    Neighbors = neighbors
                });
            }

            return pooled;
        }
    }

    /// <summary>
    /// Per-band, per-AP client PHY-rate history for the channel recommender, from InfluxDB.
    /// Returns null when Influx is unconfigured, unreachable, or has nothing to say - the
    /// recommender treats that as "no opinion" and behaves exactly as it does without it.
    /// </summary>
    private async Task<Dictionary<RadioBand, Dictionary<string, IReadOnlyList<ClientRateSample>>>?>
        GetClientRatesAsync()
    {
        try
        {
            var to = DateTime.UtcNow;
            // Hard bound: this must never be what makes the page slow. On timeout the recommender
            // simply scores without client evidence, which is its documented fallback.
            using var timeout = new CancellationTokenSource(ClientRateQueryTimeout);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var rows = await _influxRegistry.GetFor(_siteSlug).QueryClientChannelRatesAsync(
                to - ClientOutcomeHelper.ClientRateWindow, to, timeout.Token);
            _logger.LogDebug("[ChannelRec] client rate query returned {Rows} row(s) in {Elapsed} ms",
                rows.Count, sw.ElapsedMilliseconds);
            if (rows.Count == 0) return null;

            var byBand = new Dictionary<RadioBand, Dictionary<string, List<ClientRateSample>>>();
            foreach (var row in rows)
            {
                if (string.IsNullOrEmpty(row.ApMac)) continue;
                var band = row.Band switch
                {
                    "2.4ghz" => RadioBand.Band2_4GHz,
                    "5ghz" => RadioBand.Band5GHz,
                    "6ghz" => RadioBand.Band6GHz,
                    _ => RadioBand.Unknown
                };
                if (band == RadioBand.Unknown) continue;

                if (!byBand.TryGetValue(band, out var byAp))
                    byBand[band] = byAp = new Dictionary<string, List<ClientRateSample>>(StringComparer.OrdinalIgnoreCase);
                var mac = row.ApMac.ToLowerInvariant();
                if (!byAp.TryGetValue(mac, out var list))
                    byAp[mac] = list = new List<ClientRateSample>();
                list.Add(new ClientRateSample(
                    row.Channel, row.WidthMhz, row.SignalBandDbm, row.Day, row.WindowCount, row.MeanTxRateMbps, row.NormalizedTxRateMbps));
            }

            foreach (var (band, byAp) in byBand)
                _logger.LogDebug(
                    "[ChannelRec] client rate history {Band}: {Aps} AP(s), channels per AP: {Detail}",
                    band, byAp.Count,
                    string.Join("; ", byAp.Select(ap =>
                        $"{ap.Key}=[{string.Join(",", ap.Value.Select(v => v.Channel).Distinct().OrderBy(c => c))}]")));

            return byBand.ToDictionary(
                b => b.Key,
                b => b.Value.ToDictionary(
                    ap => ap.Key,
                    ap => (IReadOnlyList<ClientRateSample>)ap.Value,
                    StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Client rate history unavailable; scoring channels without it");
            return null;
        }
    }

    /// <summary>
    /// The client rate history without days before the site moved. Filtered on use, never in the
    /// query: the history is cached, and a move can be found while a cached copy is still good.
    /// </summary>
    internal static Dictionary<string, IReadOnlyList<ClientRateSample>>? SinceSiteMove(
        Dictionary<string, IReadOnlyList<ClientRateSample>>? rates, DateTimeOffset? siteMovedAt) =>
        rates == null || siteMovedAt == null
            ? rates
            : rates.ToDictionary(
                ap => ap.Key,
                ap => (IReadOnlyList<ClientRateSample>)ap.Value
                    .Where(s => !ChannelMemoryHelper.IsDayBeforeSiteMove(s.Day, siteMovedAt)).ToList(),
                StringComparer.OrdinalIgnoreCase);

    /// <summary>The console's radio metrics without samples from before the site moved.</summary>
    internal static List<SiteWiFiMetrics> SinceSiteMove(List<SiteWiFiMetrics> metrics, DateTimeOffset? siteMovedAt) =>
        siteMovedAt is { } movedAt ? metrics.Where(m => m.Timestamp >= movedAt).ToList() : metrics;

    /// <summary>
    /// The remembered AP-to-AP signal per band: each (observer, source) pair's strongest sighting
    /// over the recent window, and how many days it was heard on. Null on any failure, which
    /// leaves the engine on the live scans alone. Days before a site move are left out: the APs
    /// stood somewhere else.
    /// </summary>
    internal async Task<Dictionary<RadioBand, Dictionary<(string ObserverMac, string SourceMac), RememberedSiblingSignal>>?>
        GetRememberedSiblingSignalsAsync(DateTimeOffset? siteMovedAt)
    {
        try
        {
            var rows = await _channelMemoryRepository.GetSiblingSignalsSinceAsync(
                DateTime.UtcNow - ChannelMemoryHelper.SiblingSignalMemoryWindow);
            return rows
                .Where(r => !ChannelMemoryHelper.IsDayBeforeSiteMove(r.BucketDate, siteMovedAt))
                .GroupBy(r => RadioBandExtensions.FromUniFiCode(r.Band))
                .Where(g => g.Key != RadioBand.Unknown)
                .ToDictionary(
                    g => g.Key,
                    g => g.GroupBy(r => (r.ObserverMac, r.SourceMac))
                          .ToDictionary(p => p.Key, p => new RememberedSiblingSignal(
                              p.Max(r => r.SignalDbm), p.Select(r => r.BucketDate).Distinct().Count())));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to load remembered AP-to-AP signals");
            return null;
        }
    }

    /// <summary>
    /// The site move in force (see <see cref="ChannelMemoryHelper.ResolveSiteMove"/>), and the one on
    /// record. The memory collector calls this to keep the record current.
    /// </summary>
    internal async Task<(DateTimeOffset? InForce, DateTimeOffset? Recorded)> GetSiteMoveAsync()
    {
        var recorded = await LoadRecordedSiteMoveAsync();
        var inForce = ChannelMemoryHelper.ResolveSiteMove(
            await LoadKeptNeighborSightingsAsync(), recorded, DateTimeOffset.UtcNow);
        return (inForce, recorded);
    }

    private async Task<DateTimeOffset?> LoadRecordedSiteMoveAsync() =>
        await _channelMemoryRepository.GetSiteMovedAtAsync() is { } at
            ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc))
            : null;

    /// <summary>
    /// The persisted long-term neighbor memory, without this site's own BSSIDs or anything heard
    /// before the site moved, and when that move was. Neighbors are null on any failure.
    /// </summary>
    internal async Task<(List<RememberedNeighborSighting>? Neighbors, DateTimeOffset? SiteMovedAt)> LoadRememberedNeighborsAsync()
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var remembered = await LoadKeptNeighborSightingsAsync();
            var movedAt = ChannelMemoryHelper.ResolveSiteMove(remembered, await LoadRecordedSiteMoveAsync(), now);
            remembered.RemoveAll(s => s.LastSeenAt < now - ChannelMemoryHelper.NeighborMemoryWindow);
            if (movedAt is { } at)
            {
                var dropped = remembered.RemoveAll(s => s.LastSeenAt < at);
                _logger.LogDebug(
                    "[ChannelRec] site moved {MovedAt:MM/dd HH:mm} UTC: ignoring {Count} neighbor sighting(s) and all channel history from before it",
                    at.UtcDateTime, dropped);
            }
            return (remembered, movedAt);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to load remembered neighbor sightings");
            return (null, null);
        }
    }

    /// <summary>
    /// Every neighbor sighting still stored, without this site's own BSSIDs. Reaches past the window
    /// the engine merges: a site move is proven by neighbors last heard before it.
    /// </summary>
    private async Task<List<RememberedNeighborSighting>> LoadKeptNeighborSightingsAsync()
    {
        var rows = await _channelMemoryRepository.GetNeighborSightingsSinceAsync(
            DateTime.UtcNow.AddDays(-ChannelMemoryHelper.NeighborRetentionDays));
        if (rows.Count == 0) return new List<RememberedNeighborSighting>();

        var remembered = rows
            .Select(r => new RememberedNeighborSighting(
                r.ApMac,
                RadioBandExtensions.FromUniFiCode(r.Band),
                r.Bssid,
                r.Channel,
                r.WidthMhz,
                r.SignalDbm,
                r.SightingCount,
                new DateTimeOffset(DateTime.SpecifyKind(r.LastSeenUtc, DateTimeKind.Utc)),
                r.Ssid,
                new DateTimeOffset(DateTime.SpecifyKind(r.FirstSeenUtc, DateTimeKind.Utc))))
            .Where(s => s.Band != RadioBand.Unknown)
            .ToList();

        // Rows persisted before the MAC-derived rule can be our own mesh VAPs; they are never interference.
        var siteBssids = await BuildSiteBssidsAsync();
        remembered.RemoveAll(s => siteBssids.TryResolve(s.Bssid, s.Ssid, out _));
        return remembered;
    }

    /// <summary>
    /// Mark each soaking radio that hears a loud neighbor it had no record of before its move (see
    /// <see cref="ChannelMemoryHelper.FindNewLoudNeighbor"/>). Without the memory nothing can be
    /// called new, so the soak stands.
    /// </summary>
    internal static Dictionary<string, ChannelSoakInfo>? WithNewLoudNeighbors(
        Dictionary<string, ChannelSoakInfo>? soak,
        List<AccessPointSnapshot> bandAps,
        RadioBand band,
        List<ChannelScanResult> scans,
        List<RememberedNeighborSighting>? remembered)
    {
        if (soak == null || remembered == null) return soak;

        var marked = new Dictionary<string, ChannelSoakInfo>(soak, StringComparer.OrdinalIgnoreCase);
        foreach (var ap in bandAps)
        {
            if (!soak.TryGetValue(ap.Mac.ToLowerInvariant(), out var info)) continue;
            var radio = ap.Radios.First(r => r.Band == band && r.Channel.HasValue);
            var loud = ChannelMemoryHelper.FindNewLoudNeighbor(
                scans.Where(s => s.Band == band && s.ApMac.Equals(ap.Mac, StringComparison.OrdinalIgnoreCase))
                    .SelectMany(s => s.Neighbors),
                remembered, ap.Mac, band,
                ChannelSpanHelper.GetChannelSpan(band, radio.Channel!.Value, radio.ChannelWidth ?? 20, radio.CenterChannel),
                info.LastChangeAt);
            if (loud != null)
                marked[ap.Mac.ToLowerInvariant()] = info with { NewLoudNeighbor = loud };
        }
        return marked;
    }

    /// <summary>
    /// Fold the persisted long-term neighbor memory into the pooled scan results (see
    /// <see cref="ChannelMemoryHelper.MergeRememberedNeighbors"/>). Used by the channel
    /// recommendation only; degrades gracefully to the live-only picture on any failure.
    /// </summary>
    private List<ChannelScanResult> MergeRememberedNeighbors(
        List<ChannelScanResult> pooled, List<RememberedNeighborSighting>? remembered)
    {
        if (remembered is not { Count: > 0 }) return pooled;
        try
        {
            var merged = ChannelMemoryHelper.MergeRememberedNeighbors(pooled, remembered, DateTimeOffset.UtcNow);

            var addedCount = merged.Sum(s => s.Neighbors.Count) - pooled.Sum(s => s.Neighbors.Count);
            if (addedCount > 0)
                _logger.LogDebug(
                    "[ChannelRec] neighbor memory added {Count} remembered sighting(s) beyond the live scan picture",
                    addedCount);
            return merged;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to merge remembered neighbor sightings");
            return pooled;
        }
    }

    /// <summary>
    /// Get regulatory channel availability data for the site's country.
    /// Cached for 30 minutes since regulatory data rarely changes.
    /// </summary>
    public async Task<RegulatoryChannelData?> GetRegulatoryChannelsAsync()
    {
        if (!_connectionService.IsConnected || _connectionService.Client == null)
        {
            _logger.LogDebug("Cannot get regulatory channels - not connected to UniFi");
            return null;
        }

        if (_cachedRegulatoryChannels != null &&
            DateTimeOffset.UtcNow - _regulatoryChannelsFetchTime < RegulatoryChannelsCacheExpiry)
        {
            return _cachedRegulatoryChannels;
        }

        try
        {
            using var doc = await _connectionService.Client.GetCurrentChannelDataAsync();
            if (doc == null) return _cachedRegulatoryChannels; // Return stale cache if available

            if (doc.RootElement.TryGetProperty("data", out var data) &&
                data.ValueKind == JsonValueKind.Array &&
                data.GetArrayLength() > 0)
            {
                _cachedRegulatoryChannels = RegulatoryChannelData.Parse(data[0]);
                _regulatoryChannelsFetchTime = DateTimeOffset.UtcNow;
                _logger.LogInformation("Loaded regulatory channel data");
            }

            return _cachedRegulatoryChannels;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get regulatory channel data");
            return _cachedRegulatoryChannels; // Return stale cache on error
        }
    }

    /// <summary>
    /// Get site-wide Wi-Fi metrics time series for AirView charts
    /// </summary>
    public async Task<List<WiFi.Models.SiteWiFiMetrics>> GetSiteMetricsAsync(
        DateTimeOffset start,
        DateTimeOffset end,
        WiFi.MetricGranularity granularity = WiFi.MetricGranularity.FiveMinutes)
    {
        if (!_connectionService.IsConnected || _connectionService.Client == null)
        {
            _logger.LogDebug("Cannot get site metrics - not connected to UniFi");
            return new List<WiFi.Models.SiteWiFiMetrics>();
        }

        try
        {
            var provider = CreateProvider();

            return await provider.GetSiteMetricsAsync(start, end, granularity);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get site metrics");
            return new List<WiFi.Models.SiteWiFiMetrics>();
        }
    }

    /// <summary>
    /// Get per-AP Wi-Fi metrics time series (filtered by AP MAC)
    /// </summary>
    /// <param name="throwOnFailure">When true, disconnection or a fetch failure throws instead
    /// of returning an empty list, so callers that must not confuse "no data" with "fetch
    /// failed" (the outcome-memory collector) can abort without corrupting their state.</param>
    public async Task<List<WiFi.Models.SiteWiFiMetrics>> GetApMetricsAsync(
        string[] apMacs,
        DateTimeOffset start,
        DateTimeOffset end,
        WiFi.MetricGranularity granularity = WiFi.MetricGranularity.FiveMinutes,
        bool throwOnFailure = false)
    {
        if (!_connectionService.IsConnected || _connectionService.Client == null)
        {
            if (throwOnFailure)
                throw new InvalidOperationException("Not connected to UniFi Console");
            _logger.LogDebug("Cannot get AP metrics - not connected to UniFi");
            return new List<WiFi.Models.SiteWiFiMetrics>();
        }

        try
        {
            var provider = CreateProvider();

            return await provider.GetApMetricsAsync(apMacs, start, end, granularity, throwOnFailure: throwOnFailure);
        }
        catch (Exception ex)
        {
            if (throwOnFailure) throw;
            _logger.LogError(ex, "Failed to get AP metrics for {ApMacs}", string.Join(",", apMacs));
            return new List<WiFi.Models.SiteWiFiMetrics>();
        }
    }

    /// <summary>
    /// Get AP channel change events from the system log (v2 API).
    /// Returns empty list on failure unless <paramref name="throwOnFailure"/> is set - an empty
    /// list is indistinguishable from "no channel changes", which is exactly wrong for callers
    /// attributing metrics to a channel timeline.
    /// </summary>
    public async Task<List<WiFi.Models.ChannelChangeEvent>> GetChannelChangeEventsAsync(
        DateTimeOffset start,
        DateTimeOffset end,
        string? apMac = null,
        bool throwOnFailure = false)
    {
        if (!_connectionService.IsConnected || _connectionService.Client == null)
        {
            if (throwOnFailure)
                throw new InvalidOperationException("Not connected to UniFi Console");
            return new List<WiFi.Models.ChannelChangeEvent>();
        }

        try
        {
            var provider = CreateProvider();
            return await provider.GetChannelChangeEventsAsync(start, end, apMac, throwOnFailure: throwOnFailure);
        }
        catch (Exception ex)
        {
            if (throwOnFailure) throw;
            _logger.LogDebug(ex, "Failed to get channel change events");
            return new List<WiFi.Models.ChannelChangeEvent>();
        }
    }

    /// <summary>
    /// Get per-client Wi-Fi metrics time series
    /// </summary>
    public async Task<List<WiFi.Models.ClientWiFiMetrics>> GetClientMetricsAsync(
        string clientMac,
        DateTimeOffset start,
        DateTimeOffset end,
        WiFi.MetricGranularity granularity = WiFi.MetricGranularity.FiveMinutes)
    {
        if (!_connectionService.IsConnected || _connectionService.Client == null)
        {
            _logger.LogDebug("Cannot get client metrics - not connected to UniFi");
            return new List<WiFi.Models.ClientWiFiMetrics>();
        }

        try
        {
            var provider = CreateProvider();

            return await provider.GetClientMetricsAsync(clientMac, start, end, granularity);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get client metrics for {ClientMac}", clientMac);
            return new List<WiFi.Models.ClientWiFiMetrics>();
        }
    }

    /// <summary>
    /// Get client connection events (connects, disconnects, roams)
    /// </summary>
    public async Task<List<WiFi.Models.ClientConnectionEvent>> GetClientConnectionEventsAsync(
        string clientMac,
        int limit = 200)
    {
        if (!_connectionService.IsConnected || _connectionService.Client == null)
        {
            _logger.LogDebug("Cannot get client events - not connected to UniFi");
            return new List<WiFi.Models.ClientConnectionEvent>();
        }

        try
        {
            var provider = CreateProvider();

            return await provider.GetClientConnectionEventsAsync(clientMac, limit);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get client events for {ClientMac}", clientMac);
            return new List<WiFi.Models.ClientConnectionEvent>();
        }
    }

    /// <summary>
    /// Read the console's configured DFS preference for the 5 GHz radio from the
    /// "radio_ai" (Auto-Optimize / RF Scanning) settings. Returns true when DFS is
    /// enabled, false when it is disabled, or null when unavailable so callers can
    /// fall back to their own default.
    /// </summary>
    public async Task<bool?> GetAutoOptimizeDfsEnabledAsync()
    {
        var client = _connectionService.Client;
        if (client == null)
            return null;

        try
        {
            using var settings = await client.GetSettingsRawAsync();
            var radioAi = RadioAiSettings.FromSettingsJson(settings);
            return radioAi?.GetDfsEnabled(RadioAiSettings.Radio5GHz);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to read radio_ai DFS preference");
            return null;
        }
    }

    /// <summary>
    /// The DFS preference that matches the console's Auto-Optimize setting: Avoid DFS when it has
    /// DFS off, Include DFS otherwise. Every default plan uses it, so the Overview and Channels
    /// ask the same question and share one cached plan.
    /// </summary>
    public async Task<DfsPreference> GetDefaultDfsPreferenceAsync()
    {
        var autoOptimizeDfs = await GetAutoOptimizeDfsEnabledAsync();
        return autoOptimizeDfs == false ? DfsPreference.Exclude : DfsPreference.IncludeWithPenalty;
    }

    /// <summary>
    /// Get channel recommendations for a specific band.
    /// Coordinates data loading and calls the recommendation engine for all bands.
    /// </summary>
    public async Task<Dictionary<RadioBand, ChannelPlan>> GetAllChannelRecommendationsAsync(
        RecommendationOptions? options = null,
        bool forceRefresh = false)
    {
        // Keyed by option set as well as site: pinning an AP or allowing DFS is a different
        // question, not a stale answer to the same one.
        var opts = options ?? new RecommendationOptions();
        var pinned = opts.PinnedApMacs is { Count: > 0 }
            ? string.Join("+", opts.PinnedApMacs.OrderBy(m => m, StringComparer.Ordinal))
            : "none";
        // Kept radios are a constraint on the plan, so a Keep is a different question too.
        var kept = await GetKeptRadiosAsync();
        var keptKey = kept.Count > 0
            ? string.Join("+", kept.Select(k => $"{k.ApMac}/{k.Band}").OrderBy(k => k, StringComparer.Ordinal))
            : "none";
        var key = $"{_siteSlug}|{opts.DfsPreference}|{opts.OptimizeWidths}|{pinned}|kept:{keptKey}";

        // A run that lost a band is served but never cached: caching it would hide that band for
        // the rest of the hour behind a plan that looks complete.
        var partial = false;
        return await _planCache.GetOrBuildPlanAsync(key, forceRefresh,
            async () =>
            {
                var (plans, anyBandFailed) = await BuildAllChannelRecommendationsAsync(options, forceRefresh, kept);
                partial = anyBandFailed;
                return plans;
            },
            shouldCache: p => p is { Count: > 0 } && !partial);
    }

    /// <summary>Kept radios, or none when the store cannot be read: a plan is never blocked on a preference.</summary>
    private async Task<List<(string ApMac, string Band)>> GetKeptRadiosAsync()
    {
        try
        {
            return await _wifiInsights.GetKeptRadiosAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not load kept radios; planning without them");
            return new List<(string, string)>();
        }
    }

    /// <summary>
    /// The options for one band: the caller's, plus the radios kept on that band as pins. The
    /// engine's pin is per AP MAC and per Optimize call, and Optimize runs per band, so a
    /// per-radio Keep is a per-band pin set.
    /// </summary>
    private static RecommendationOptions WithKeptRadios(
        RecommendationOptions? options, IReadOnlyList<(string ApMac, string Band)> kept, RadioBand band)
    {
        var source = options ?? new RecommendationOptions();
        var bandCode = band.ToUniFiCode();
        var pins = new HashSet<string>(source.PinnedApMacs ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var k in kept.Where(k => k.Band == bandCode))
            pins.Add(k.ApMac);
        return new RecommendationOptions
        {
            DfsPreference = source.DfsPreference,
            // Width candidates are gated per radio on agent evidence, so asking for them costs a
            // console-only site nothing.
            OptimizeWidths = true,
            PinnedApMacs = pins.Count > 0 ? pins : source.PinnedApMacs
        };
    }

    /// <summary>Hard bound on the negotiated-width history read; on timeout the history is absent.</summary>
    private static readonly TimeSpan NegotiatedWidthQueryTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan NegotiatedWidthCacheFor = TimeSpan.FromMinutes(10);
    private IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>>? _negotiatedWidths;
    private DateTime _negotiatedWidthsAt = DateTime.MinValue;

    /// <summary>
    /// Lays the agent's per-association facts over the client snapshots and the site-wide
    /// negotiated-width demand over the radios. Both no-ops on a site without agents: the
    /// collector holds no facts and the history query returns no rows.
    /// </summary>
    private async Task EnrichWithAgentEvidenceAsync(List<AccessPointSnapshot> aps, List<WirelessClientSnapshot> clients)
    {
        var collector = _apAgentTelemetry.GetFor(_siteSlug);
        var enriched = ApAgent.ApAgentClientEnricher.Apply(aps, clients, collector.ClientFacts, collector.ClientHourStats, collector.MeasuredClientCount);
        if (enriched > 0)
            _logger.LogDebug("[ClientEvidence] {Count} client(s) carry AP Agent association facts (site {Site})", enriched, _siteSlug);

        var history = await GetNegotiatedWidthHistoryAsync();
        if (history == null) return;
        var radios = ApAgent.ApAgentWidthDemand.Apply(aps, clients, history, await GetApLocksAsync());
        if (radios > 0)
            _logger.LogDebug("[ClientEvidence] negotiated-width demand set on {Radios} radio(s) from {Clients} client(s) of history (site {Site})",
                radios, history.Count, _siteSlug);
    }

    private IReadOnlyDictionary<string, string>? _apLocks;
    private DateTime _apLocksAt = DateTime.MinValue;

    /// <summary>
    /// AP locks (client MAC to AP MAC) from the console's full client roster, which knows a
    /// device's lock whether or not it is online. Null when the roster cannot be read, in which
    /// case only the active clients' locks apply.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>?> GetApLocksAsync()
    {
        if (_apLocks != null && DateTime.UtcNow - _apLocksAt < NegotiatedWidthCacheFor)
            return _apLocks;
        if (_connectionService.Client == null) return null;
        try
        {
            using var timeout = new CancellationTokenSource(NegotiatedWidthQueryTimeout);
            var roster = await _connectionService.Client.GetAllKnownClientsAsync(timeout.Token);
            _apLocks = roster
                .Where(c => c.FixedApEnabled == true && !string.IsNullOrEmpty(c.FixedApMac) && !string.IsNullOrEmpty(c.Mac))
                .GroupBy(c => c.Mac, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().FixedApMac!, StringComparer.OrdinalIgnoreCase);
            _apLocksAt = DateTime.UtcNow;
            return _apLocks;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Client roster unavailable; AP locks come from active clients only (site {Site})", _siteSlug);
            return null;
        }
    }

    /// <summary>
    /// The widest width each client negotiated per band over the lookback, from the agent's
    /// client rows. Null when the read failed or timed out, which keeps every "unused width"
    /// judgment silent rather than made from a snapshot.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>>?> GetNegotiatedWidthHistoryAsync()
    {
        if (_negotiatedWidths != null && DateTime.UtcNow - _negotiatedWidthsAt < NegotiatedWidthCacheFor)
            return _negotiatedWidths;
        try
        {
            using var timeout = new CancellationTokenSource(NegotiatedWidthQueryTimeout);
            var to = DateTime.UtcNow;
            _negotiatedWidths = await _influxRegistry.GetFor(_siteSlug)
                .QueryNegotiatedWidthsAsync(to - ApAgent.ApAgentWidthDemand.Lookback, to, timeout.Token);
            _negotiatedWidthsAt = DateTime.UtcNow;
            return _negotiatedWidths;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Negotiated-width history unavailable; width judgments stay silent (site {Site})", _siteSlug);
            return null;
        }
    }

    /// <summary>
    /// What the agent measured about each radio's clients on one band, for width candidates. A
    /// radio gets evidence only when every online client on it is agent-measured and the radio's
    /// own airtime reading is fresh; anything less leaves the radio at its width.
    /// </summary>
    private static Dictionary<string, RadioWidthEvidence> BuildWidthEvidence(
        List<AccessPointSnapshot> aps, List<WirelessClientSnapshot> clients, RadioBand band)
    {
        var evidence = new Dictionary<string, RadioWidthEvidence>(StringComparer.OrdinalIgnoreCase);
        foreach (var ap in aps.Where(a => a.IsOnline))
        {
            var radio = ap.Radios.FirstOrDefault(r => r.Band == band && r.Channel.HasValue);
            if (radio?.MeasuredUtilization is null) continue;

            var onRadio = clients.Where(c => c.IsOnline && c.Band == band
                && c.ApMac.Equals(ap.Mac, StringComparison.OrdinalIgnoreCase)).ToList();
            if (onRadio.Count == 0 || onRadio.Any(c => c.NegotiatedWidth is not > 0)) continue;

            // The negotiated width is site-wide over the lookback (devices roam); without that
            // history the live width is read as the radio's own, so nothing argues it narrower.
            var liveMax = onRadio.Max(c => c.NegotiatedWidth!.Value);
            var negotiated = radio.MeasuredMaxNegotiatedWidth is { } demand
                ? Math.Max(demand, liveMax)
                : Math.Max(liveMax, radio.ChannelWidth ?? liveMax);
            evidence[ap.Mac.ToLowerInvariant()] = new RadioWidthEvidence
            {
                ClientCount = onRadio.Count,
                MaxNegotiatedWidth = negotiated,
                MaxSupportedWidth = Math.Max(negotiated, onRadio.Max(c => c.Capabilities.MaxChannelWidth ?? 0)),
                MeasuredUtilization = radio.MeasuredUtilization,
                CarriesBackhaul = ap.MeshBackhaulUsesBand(band)
            };
        }
        return evidence;
    }

    /// <summary>
    /// Corrects radios whose fresh move the console's live stats have not caught up with
    /// (<see cref="LiveChannelCorrection"/>). Safe to run twice on the same snapshots.
    /// </summary>
    private async Task CorrectRadiosAheadOfLiveStatsAsync(List<AccessPointSnapshot> aps)
    {
        var now = DateTime.UtcNow;
        List<Storage.Models.ApChannelChange> recent;
        try
        {
            recent = await _channelMemoryRepository.GetChangesSinceAsync(now - ChannelMemoryHelper.LiveStatsLag);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to load recent channel changes; using the console's live channels");
            return;
        }

        foreach (var c in LiveChannelCorrection.Apply(aps, recent, now))
            _logger.LogDebug(
                "[ChannelRec] {ApName} {Band}: live stats still say ch{Live}; using ch{New} from the {Source} move at {At:HH:mm:ss}{Parent}",
                c.ApName, c.Band, c.Reported, c.Move.NewChannel, c.Move.Source, c.Move.ChangedAtUtc,
                c.FromParent ? " (its mesh parent's)" : "");
    }

    private async Task<(Dictionary<RadioBand, ChannelPlan> Plans, bool AnyBandFailed)>
        BuildAllChannelRecommendationsAsync(
        RecommendationOptions? options,
        bool forceRefresh,
        IReadOnlyList<(string ApMac, string Band)> kept)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var results = new Dictionary<RadioBand, ChannelPlan>();
        var anyBandFailed = false;

        if (!_connectionService.IsConnected)
        {
            _logger.LogDebug("Cannot get channel recommendations - not connected to UniFi");
            return (results, false);
        }

        try
        {
            // Load all required data once (shared across all bands)
            var apsTask = GetAccessPointsAsync();
            var regulatoryTask = GetRegulatoryChannelsAsync();
            var scanTask = GetChannelScanResultsAsync(
                startTime: DateTimeOffset.UtcNow.AddHours(-ChannelRecommendationService.ScanLookbackHours));

            await Task.WhenAll(apsTask, regulatoryTask, scanTask);

            // The plan search depends on input order. Never feed it the display order: a change to how
            // lists are shown would change the advice.
            var aps = apsTask.Result
                .OrderBy(ap => NetworkOptimizer.Core.Helpers.NetworkUtilities.IpSortKey(ap.Ip), StringComparer.Ordinal)
                .ToList();
            var regulatoryData = regulatoryTask.Result;
            // Pool neighbor sightings across the rolling window so a single under-detecting scan
            // can't flip marginal channel moves (the live RF Environment view still uses raw scans),
            // then fold in the persisted neighbor memory so a serving radio keeps age-decayed
            // neighbor evidence for channels it isn't currently on.
            var (remembered, siteMovedAt) = await LoadRememberedNeighborsAsync();
            var scanResults = MergeRememberedNeighbors(PoolNeighborSightings(scanTask.Result), remembered);

            if (aps.Count == 0)
            {
                _logger.LogDebug("No APs available for channel recommendations");
                return (results, false);
            }

            // Again here: a move recorded since these snapshots were cached is not in them yet.
            await CorrectRadiosAheadOfLiveStatsAsync(aps);

            // Load propagation context once (same pattern as BuildOptimizerContextAsync)
            ApPropagationContext? propCtx = null;
            bool hasBuildingData = false;
            try
            {
                // Pinned like BuildOptimizerContextAsync's scope above: a fresh scope
                // does not inherit this service's site.
                using var scope = _serviceScopeFactory.CreateScope();
                scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(_siteSlug);
                var apMapService = scope.ServiceProvider.GetRequiredService<ApMapService>();
                var cached = await _heatmapCache.GetOrLoadAsync(_floorPlanService, apMapService, _plannedApService);
                var placedAps = cached.ApMarkers
                    .Where(a => a.Latitude.HasValue && a.Longitude.HasValue)
                    .ToList();

                hasBuildingData = placedAps.Count > 0 && cached.BuildingFloorInfos.Count > 0;

                if (placedAps.Count > 0)
                {
                    propCtx = new ApPropagationContext
                    {
                        ApsByMac = placedAps.ToDictionary(
                            a => a.Mac.ToLowerInvariant(),
                            a => new PropagationAp
                            {
                                Mac = a.Mac,
                                Model = a.Model,
                                Latitude = a.Latitude!.Value,
                                Longitude = a.Longitude!.Value,
                                Floor = a.Floor ?? 1,
                                OrientationDeg = a.OrientationDeg,
                                MountType = a.MountType,
                                HeightM = a.HeightM,
                                TiltDeg = a.TiltDeg
                            }),
                        WallsByFloor = cached.WallsByFloor,
                        Buildings = cached.BuildingFloorInfos
                    };
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to load propagation data for channel recommendations");
            }

            // Fetch historical radio stats paired with channel change events (UniFi metrics
            // window + persisted long-term outcome memory) and soak-period state
            var historicalContext = await GetHistoricalContextAsync(aps, siteMovedAt);
            var siblingSignals = await GetRememberedSiblingSignalsAsync(siteMovedAt);

            // What clients actually achieved per channel. Entirely optional - any failure leaves
            // this null and the recommender scores exactly as it did before it existed.
            var clientRates = await _planCache.GetOrBuildClientRatesAsync(
                _siteSlug, forceRefresh, GetClientRatesAsync);

            // Client snapshots carrying the agent's association facts, for width candidates.
            var clients = await GetWirelessClientsAsync();
            await EnrichWithAgentEvidenceAsync(aps, clients);

            // Generate recommendations for each band that has APs
            var bands = new[] { RadioBand.Band2_4GHz, RadioBand.Band5GHz, RadioBand.Band6GHz };
            foreach (var band in bands)
            {
                var bandAps = aps.Where(ap =>
                    ap.IsOnline && ap.Radios.Any(r => r.Band == band && r.Channel.HasValue)).ToList();
                if (bandAps.Count == 0) continue;

                try
                {
                    var bandStress = historicalContext?.Stress?.GetValueOrDefault(band);
                    var bandSoak = WithNewLoudNeighbors(
                        historicalContext?.Soak.GetValueOrDefault(band), bandAps, band, scanResults, remembered);
                    var bandOptions = WithKeptRadios(options, kept, band);
                    var graph = _channelRecommendationService.BuildInterferenceGraph(
                        aps, band, propCtx, scanResults, regulatoryData, bandOptions, bandStress, bandSoak,
                        SinceSiteMove(clientRates?.GetValueOrDefault(band), siteMovedAt),
                        historicalContext?.Credibility.GetValueOrDefault(band),
                        historicalContext?.NoiseFloor.GetValueOrDefault(band),
                        BuildWidthEvidence(aps, clients, band),
                        siblingSignals?.GetValueOrDefault(band));

                    var plan = _channelRecommendationService.Optimize(
                        graph, band, regulatoryData, bandOptions, hasBuildingData);

                    // What the operator said about each radio, for the card: kept, or set by hand.
                    var keptOnBand = kept.Where(k => k.Band == band.ToUniFiCode())
                        .Select(k => k.ApMac).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var moves = _apAgentInsights.GetFor(_siteSlug).ChannelMoves.Tracker;
                    foreach (var rec in plan.Recommendations)
                    {
                        rec.IsKept = keptOnBand.Contains(rec.ApMac);
                        rec.IsChannelFixed = aps
                            .FirstOrDefault(ap => ap.Mac.Equals(rec.ApMac, StringComparison.OrdinalIgnoreCase))?
                            .Radios.Any(r => r.Band == band && r.Channel.HasValue && r.ChannelIsFixed) == true;

                        // A move the agent saw within the last day, and how it measured, for the card.
                        var move = moves.For(rec.ApMac, band.ToUniFiCode());
                        if (move != null && DateTime.UtcNow - move.At <= TimeSpan.FromDays(1) && move.ToChannel == rec.CurrentChannel)
                        {
                            rec.MovedAt = move.At;
                            rec.MoveVerdictDueAt = move.VerdictDueAt;
                            rec.MoveInterferenceBefore = move.InterferenceBefore;
                            rec.MoveInterferenceAfter = move.InterferenceAfter;
                        }
                    }
                    plan.KeptRadioCount = plan.Recommendations.Count(r => r.IsKept);

                    plan.ComputedAtUtc = DateTime.UtcNow;
                    results[band] = plan;
                }
                catch (Exception ex)
                {
                    anyBandFailed = true;
                    _logger.LogError(ex, "Failed to get channel recommendations for {Band}", band);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get channel recommendations");
        }

        _logger.LogDebug(
            "[ChannelRec] built plans for {Bands} band(s) in {Elapsed} ms ({Cacheable})",
            results.Count, sw.ElapsedMilliseconds,
            anyBandFailed ? "not cached - a band failed" : $"cached for {ChannelPlanCache.PlanTtl}");
        return (results, anyBandFailed);
    }

    /// <summary>
    /// Historical inputs for the channel recommendation engine, built per run.
    /// </summary>
    internal sealed class HistoricalChannelContext
    {
        /// <summary>Per-channel measured stress keyed by band → AP MAC (lower) → channel.
        /// Recent UniFi metrics merged with the persisted long-term outcome memory.</summary>
        public Dictionary<RadioBand, Dictionary<string, Dictionary<int, (double Utilization, double Interference, double TxRetryPct)>>>? Stress { get; set; }

        /// <summary>Soak-period state keyed by band → AP MAC (lower). An entry exists only
        /// when the radio changed channels within the soak window.</summary>
        public Dictionary<RadioBand, Dictionary<string, ChannelSoakInfo>> Soak { get; } = new();

        /// <summary>How far each channel's remembered stress is trusted, 0-1, per band and AP.</summary>
        public Dictionary<RadioBand, Dictionary<string, Dictionary<int, double>>> Credibility { get; } = new();

        /// <summary>Remembered noise floor per channel (dBm), per band and AP; only agent-measured hours carry one.</summary>
        public Dictionary<RadioBand, Dictionary<string, Dictionary<int, double>>> NoiseFloor { get; } = new();
    }

    /// <summary>
    /// Build the engine's historical context: per-AP per-channel stress maps (7-day hourly +
    /// 1-day 5-min UniFi metrics attributed to the channel actually live via change events,
    /// extended with the persisted long-term outcome memory for channels the UniFi window no
    /// longer covers) and soak-period state from recent channel changes (UniFi system log
    /// plus the persisted change log). Stress measured before a site move is left out.
    /// </summary>
    internal async Task<HistoricalChannelContext?> GetHistoricalContextAsync(
        List<AccessPointSnapshot> aps, DateTimeOffset? siteMovedAt)
    {
        if (!_connectionService.IsConnected || _connectionService.Client == null)
            return null;

        var now = DateTimeOffset.UtcNow;
        var onlineAps = aps.Where(ap => ap.IsOnline).ToList();
        if (onlineAps.Count == 0) return null;

        var context = new HistoricalChannelContext();
        var bands = new[] { RadioBand.Band2_4GHz, RadioBand.Band5GHz, RadioBand.Band6GHz };

        // Fetch 7-day hourly + 1-day 5-min metrics and channel change events concurrently.
        // A failure here must not sink the whole context - the outcome memory and persisted
        // change log below can still provide stress and soak data.
        (string Mac, List<SiteWiFiMetrics> Metrics, List<SiteWiFiMetrics> RecentMetrics, List<ChannelChangeEvent> Events)[]? allResults = null;
        try
        {
            var start = now.AddDays(-7);
            var recentStart = now.AddDays(-1);
            var tasks = onlineAps.Select(async ap =>
            {
                var metricsTask = GetApMetricsAsync(
                    new[] { ap.Mac }, start, now, MetricGranularity.Hourly);
                var recentMetricsTask = GetApMetricsAsync(
                    new[] { ap.Mac }, recentStart, now, MetricGranularity.FiveMinutes);
                var eventsTask = GetChannelChangeEventsAsync(start, now, ap.Mac);

                await Task.WhenAll(metricsTask, recentMetricsTask, eventsTask);

                return (ap.Mac, Metrics: SinceSiteMove(metricsTask.Result, siteMovedAt),
                    RecentMetrics: SinceSiteMove(recentMetricsTask.Result, siteMovedAt),
                    Events: eventsTask.Result);
            });

            allResults = await Task.WhenAll(tasks);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to fetch historical stress metrics, continuing with outcome memory only");
        }

        if (allResults != null)
        {
            var result = new Dictionary<RadioBand, Dictionary<string, Dictionary<int, (double, double, double)>>>();
            foreach (var band in bands)
                result[band] = new Dictionary<string, Dictionary<int, (double, double, double)>>(StringComparer.OrdinalIgnoreCase);

            // A failure in attribution/aggregation must not sink the whole context either -
            // fall through with whatever stress was built plus the memory/soak sections below.
            try
            {
                foreach (var (mac, metrics, recentMetrics, events) in allResults)
                {
                    if (metrics.Count == 0) continue;
                    var macLower = mac.ToLowerInvariant();

                    // Find the current channel for each band from the AP snapshot
                    var ap = onlineAps.First(a => a.Mac.Equals(mac, StringComparison.OrdinalIgnoreCase));

                    foreach (var band in bands)
                    {
                        var radio = ap.Radios.FirstOrDefault(r => r.Band == band && r.Channel.HasValue);
                        if (radio == null) continue;

                        // Build channel timeline from change events (sorted chronologically)
                        var bandEvents = events
                            .Where(e => e.Band == band)
                            .OrderBy(e => e.Timestamp)
                            .ToList();

                        _logger.LogDebug("[ChannelRec] {ApName} {Band}: {EventCount} channel events, current=ch{CurrentCh}, events=[{Events}]",
                            ap.Name, band, bandEvents.Count, radio.Channel,
                            string.Join(", ", bandEvents.Select(e => $"{e.Timestamp:MM/dd} ch{e.PreviousChannel}→ch{e.NewChannel}")));

                        // 7-day hourly: average per channel
                        var channelMetrics = new Dictionary<int, List<(double Util, double Interf, double TxRetry)>>();
                        foreach (var metric in metrics)
                        {
                            if (!metric.ByBand.TryGetValue(band, out var bandData) ||
                                !bandData.ChannelUtilization.HasValue)
                                continue;

                            var channel = ChannelMemoryHelper.GetChannelAtTime(metric.Timestamp, bandEvents, radio.Channel!.Value);
                            // An event parsed without PREVIOUS_CHANNEL yields channel 0 for samples
                            // predating it - not a real channel, don't build stress for it.
                            if (channel <= 0) continue;
                            if (!channelMetrics.ContainsKey(channel))
                                channelMetrics[channel] = new List<(double, double, double)>();
                            channelMetrics[channel].Add((
                                bandData.ChannelUtilization ?? 0,
                                bandData.Interference ?? 0,
                                bandData.TxRetryPct ?? 0));
                        }

                        // 1-day 5-min: average for current channel only (higher resolution recent data)
                        var recentCurrentChannel = new List<(double Util, double Interf, double TxRetry)>();
                        foreach (var metric in recentMetrics)
                        {
                            if (!metric.ByBand.TryGetValue(band, out var bandData) ||
                                !bandData.ChannelUtilization.HasValue)
                                continue;

                            var channel = ChannelMemoryHelper.GetChannelAtTime(metric.Timestamp, bandEvents, radio.Channel!.Value);
                            if (channel == radio.Channel!.Value)
                            {
                                recentCurrentChannel.Add((
                                    bandData.ChannelUtilization ?? 0,
                                    bandData.Interference ?? 0,
                                    bandData.TxRetryPct ?? 0));
                            }
                        }

                        if (channelMetrics.Count > 0)
                        {
                            var perChannel = new Dictionary<int, (double, double, double)>();
                            foreach (var (ch, dataPoints) in channelMetrics)
                            {
                                var avg = (
                                    dataPoints.Average(d => d.Util),
                                    dataPoints.Average(d => d.Interf),
                                    dataPoints.Average(d => d.TxRetry));

                                // For current channel: use max of 7-day avg and 1-day avg
                                // so recent deterioration isn't diluted by older data
                                if (ch == radio.Channel!.Value && recentCurrentChannel.Count > 0)
                                {
                                    var recentAvg = (
                                        recentCurrentChannel.Average(d => d.Util),
                                        recentCurrentChannel.Average(d => d.Interf),
                                        recentCurrentChannel.Average(d => d.TxRetry));

                                    avg = (
                                        Math.Max(avg.Item1, recentAvg.Item1),
                                        Math.Max(avg.Item2, recentAvg.Item2),
                                        Math.Max(avg.Item3, recentAvg.Item3));

                                    _logger.LogDebug("[ChannelRec] {ApName} {Band} ch{Ch}: 7d avg u={U7:F1}% i={I7:F1}% tx={T7:F1}%, " +
                                        "1d avg u={U1:F1}% i={I1:F1}% tx={T1:F1}% ({Count} samples), using max",
                                        ap.Name, band, ch,
                                        dataPoints.Average(d => d.Util), dataPoints.Average(d => d.Interf), dataPoints.Average(d => d.TxRetry),
                                        recentAvg.Item1, recentAvg.Item2, recentAvg.Item3, recentCurrentChannel.Count);
                                }

                                perChannel[ch] = avg;
                            }
                            result[band][macLower] = perChannel;
                        }
                    }
                }

                context.Stress = result;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to attribute historical stress metrics, continuing with outcome memory only");
            }
        }

        // Extend the recent stress with the persisted long-term outcome memory: channels an
        // AP sat on weeks or months ago keep their measured ground truth instead of scoring
        // as unknown once they age out of the UniFi metrics window. Recent data wins for
        // channels it covers.
        try
        {
            var outcomes = await _channelMemoryRepository.GetOutcomesSinceAsync(
                now.UtcDateTime - ChannelMemoryHelper.LongTermOutcomeWindow);
            outcomes.RemoveAll(o => ChannelMemoryHelper.IsDayBeforeSiteMove(o.BucketDate, siteMovedAt));
            if (outcomes.Count > 0)
            {
                var outcomeLookup = outcomes.ToLookup(o => (o.ApMac, o.Band));

                // Band-level neighbor load sets how far remembered outcomes are trusted. Weighted by
                // the same CCA curve the interference score uses, so a sighting too weak to make a
                // radio defer contributes nothing. Losing this must not cost us the memory itself.
                var neighborLoad = new Dictionary<(string Mac, string Band), double>();
                try
                {
                    var sightings = await _channelMemoryRepository.GetNeighborSightingsSinceAsync(
                        now.UtcDateTime - ChannelMemoryHelper.NeighborMemoryWindow);
                    foreach (var sighting in sightings.Where(s => siteMovedAt == null || s.LastSeenUtc >= siteMovedAt.Value.UtcDateTime))
                    {
                        var key = (sighting.ApMac.ToLowerInvariant(), sighting.Band);
                        neighborLoad[key] = neighborLoad.GetValueOrDefault(key)
                            + ChannelSpanHelper.SignalToInterferenceWeight(sighting.SignalDbm);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Neighbor load unavailable; trusting outcome memory at full strength");
                }
                context.Stress ??= bands.ToDictionary(
                    b => b,
                    _ => new Dictionary<string, Dictionary<int, (double, double, double)>>(StringComparer.OrdinalIgnoreCase));

                foreach (var band in bands)
                {
                    var bandCode = band.ToUniFiCode();
                    foreach (var ap in onlineAps)
                    {
                        var radio = ap.Radios.FirstOrDefault(r => r.Band == band && r.Channel.HasValue);
                        if (radio == null) continue;

                        var macLower = ap.Mac.ToLowerInvariant();
                        var buckets = outcomeLookup[(macLower, bandCode)]
                            .Select(o => new ChannelOutcomeBucket(
                                o.Channel, o.WidthMhz, o.UtilizationSum, o.InterferenceSum,
                                o.TxRetrySum, o.SampleCount,
                                new DateTimeOffset(DateTime.SpecifyKind(o.LastSampleUtc, DateTimeKind.Utc)),
                                o.CenterChannel, o.NoiseFloorSum, o.NoiseFloorSamples))
                            .ToList();
                        if (buckets.Count == 0) continue;

                        var recent = context.Stress[band].GetValueOrDefault(macLower);
                        var credibility = new Dictionary<int, double>();
                        var noiseFloor = new Dictionary<int, double>();
                        var confidence = ChannelMemoryHelper.HistoryConfidenceFromNeighbors(
                            neighborLoad.GetValueOrDefault((macLower, bandCode)));
                        var merged = ChannelMemoryHelper.MergeLongTermOutcomes(
                            recent, buckets, radio.ChannelWidth ?? 20, now,
                            ChannelMemoryHelper.MinLongTermSamples, band, confidence,
                            trace: msg => _logger.LogDebug("[ChannelRec] {ApName} {Band}: {Message}",
                                ap.Name, band, msg),
                            credibilityOut: credibility,
                            noiseFloorOut: noiseFloor);
                        if (merged == null) continue;

                        // Logged unconditionally: when confidence suppresses the memory the channel
                        // count does not move, and that silent case is exactly the one worth seeing.
                        _logger.LogDebug(
                            "[ChannelRec] {ApName} {Band}: outcome memory added {Added} channel(s) beyond " +
                            "the UniFi metrics window (neighbor load {Load:F1}, history confidence {Confidence:F2})",
                            ap.Name, band, merged.Count - (recent?.Count ?? 0),
                            neighborLoad.GetValueOrDefault((macLower, bandCode)), confidence);
                        context.Stress[band][macLower] = merged;
                        if (credibility.Count > 0)
                        {
                            if (!context.Credibility.TryGetValue(band, out var bandCred))
                                context.Credibility[band] = bandCred =
                                    new Dictionary<string, Dictionary<int, double>>(StringComparer.OrdinalIgnoreCase);
                            bandCred[macLower] = credibility;
                        }
                        if (noiseFloor.Count > 0)
                        {
                            if (!context.NoiseFloor.TryGetValue(band, out var bandNoise))
                                context.NoiseFloor[band] = bandNoise =
                                    new Dictionary<string, Dictionary<int, double>>(StringComparer.OrdinalIgnoreCase);
                            bandNoise[macLower] = noiseFloor;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to merge long-term channel outcome memory");
        }

        // Soak-period state: channels a radio left within the soak window must not be
        // recommended again yet. Union the UniFi system-log events with the persisted change
        // log (which also catches changes UniFi's short retention has already dropped);
        // BuildSoakInfo tolerates the duplicates the union produces.
        try
        {
            List<Storage.Models.ApChannelChange> persistedChanges;
            try
            {
                persistedChanges = await _channelMemoryRepository.GetChangesSinceAsync(
                    now.UtcDateTime - ChannelMemoryHelper.SoakPeriod);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to load persisted channel changes for soak state");
                persistedChanges = new List<Storage.Models.ApChannelChange>();
            }

            // UniFi Network logs no channel-change event for a move Channel AI makes, so a radio can
            // be on a channel nothing recorded. The memory collector catches that on its 6-hour
            // cycle; here the live channel is checked against the last recorded config on every
            // build, so the move starts soaking on the next refresh instead of hours later. The
            // record is persisted so the collector sees a config that agrees and writes nothing.
            List<Storage.Models.ApChannelChange> latestConfigs;
            try
            {
                latestConfigs = await _channelMemoryRepository.GetLatestConfigsAsync();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to load latest channel configs for soak state");
                latestConfigs = new List<Storage.Models.ApChannelChange>();
            }
            var unlogged = new List<Storage.Models.ApChannelChange>();

            foreach (var band in bands)
            {
                var bandCode = band.ToUniFiCode();
                var bandSoak = new Dictionary<string, ChannelSoakInfo>(StringComparer.OrdinalIgnoreCase);

                foreach (var ap in onlineAps)
                {
                    var radio = ap.Radios.FirstOrDefault(r => r.Band == band && r.Channel.HasValue);
                    if (radio == null) continue;

                    var macLower = ap.Mac.ToLowerInvariant();
                    var currentChannel = radio.Channel!.Value;
                    var changeEvents = new List<ChannelChangeEvent>();

                    if (allResults != null)
                    {
                        var apResult = allResults.FirstOrDefault(r =>
                            r.Mac.Equals(ap.Mac, StringComparison.OrdinalIgnoreCase));
                        if (apResult.Events != null)
                            changeEvents.AddRange(apResult.Events.Where(e => e.Band == band));
                    }

                    changeEvents.AddRange(persistedChanges
                        .Where(c => c.ApMac.Equals(macLower, StringComparison.OrdinalIgnoreCase) &&
                                    c.Band == bandCode && c.PreviousChannel is > 0)
                        .Select(c => new ChannelChangeEvent
                        {
                            Timestamp = new DateTimeOffset(DateTime.SpecifyKind(c.ChangedAtUtc, DateTimeKind.Utc)),
                            ApMac = c.ApMac,
                            Band = band,
                            NewChannel = c.NewChannel,
                            PreviousChannel = c.PreviousChannel!.Value
                        }));

                    var lastKnown = latestConfigs.FirstOrDefault(c =>
                        c.ApMac.Equals(macLower, StringComparison.OrdinalIgnoreCase) && c.Band == bandCode);
                    // A corrected channel is a recorded move or a mesh parent's, never an observation to store.
                    if (lastKnown != null && radio.ReportedChannel == null
                        && ChannelMemoryHelper.IsUnloggedChange(currentChannel, lastKnown.NewChannel, changeEvents))
                    {
                        // Stamped at detection: the move happened since the last build or collector
                        // pass, and a stale stamp would spend soak the radio never got.
                        var observed = new Storage.Models.ApChannelChange
                        {
                            ApMac = macLower,
                            Band = bandCode,
                            PreviousChannel = lastKnown.NewChannel,
                            PreviousWidthMhz = lastKnown.NewWidthMhz,
                            NewChannel = currentChannel,
                            NewWidthMhz = radio.ChannelWidth is > 0 ? radio.ChannelWidth : null,
                            ChangedAtUtc = now.UtcDateTime,
                            Source = Storage.Models.ApChannelChangeSource.Observed
                        };
                        unlogged.Add(observed);
                        changeEvents.Add(new ChannelChangeEvent
                        {
                            Timestamp = now,
                            ApMac = macLower,
                            Band = band,
                            NewChannel = currentChannel,
                            PreviousChannel = lastKnown.NewChannel
                        });
                        _logger.LogDebug(
                            "[ChannelRec] {ApName} {Band}: on ch{Current} with no change logged since ch{Previous}; recording the move and starting its soak",
                            ap.Name, band, currentChannel, lastKnown.NewChannel);
                    }

                    var soak = ChannelMemoryHelper.BuildSoakInfo(changeEvents, currentChannel, now);
                    // The agent's one-hour verdict on the move that started this soak, where there
                    // is one. Read by the soak escape alone.
                    var move = _apAgentInsights.GetFor(_siteSlug).ChannelMoves.Tracker.For(macLower, bandCode);
                    if (soak != null && move is { Outcome: not null } && move.ToChannel == currentChannel)
                    {
                        soak = new ChannelSoakInfo
                        {
                            SoakedChannels = soak.SoakedChannels,
                            LastChangeAt = soak.LastChangeAt,
                            SoakEndsAt = soak.SoakEndsAt,
                            MeasuredOutcome = move.Outcome,
                            MeasuredAt = move.VerdictAt
                        };
                    }
                    if (soak != null)
                        bandSoak[macLower] = soak;
                }

                if (bandSoak.Count > 0)
                    context.Soak[band] = bandSoak;
            }

            if (unlogged.Count > 0)
            {
                try
                {
                    await _channelMemoryRepository.AddChangesAsync(unlogged);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to persist {Count} observed channel change(s); soak holds for this build only", unlogged.Count);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to build soak-period state");
        }

        return context;
    }
}

/// <summary>
/// Summary data for dashboard display
/// </summary>
public class WiFiSummary
{
    public int TotalAps { get; set; }
    public int TotalClients { get; set; }
    public int ClientsOn2_4GHz { get; set; }
    public int ClientsOn5GHz { get; set; }
    public int ClientsOn6GHz { get; set; }
    public int? HealthScore { get; set; }
    public string? HealthGrade { get; set; }
    public int? AvgSatisfaction { get; set; }
    public int? AvgSignal { get; set; }
    public int WeakSignalClients { get; set; }

    /// <summary>
    /// Whether MLO (Multi-Link Operation) is enabled on any enabled WLAN.
    /// When true, may impact throughput for non-MLO devices on 5 GHz and 6 GHz bands.
    /// </summary>
    public bool MloEnabled { get; set; }
}
