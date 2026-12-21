using NetworkOptimizer.Monitoring.Models;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Storage.Interfaces;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.Ssh;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Service for polling cellular modem stats.
/// Delegates the per-vendor poll mechanics to an ICellularModemProvider
/// resolved by ProviderKey; this class owns the timer, cache, persistence
/// glue, and UniFi auto-discovery. One instance exists per site, owned by
/// <see cref="ModemMonitorRegistry"/>: configurations, stats, discovery, and
/// alerts all belong to that site (the registry builds the provider set with
/// the site's device SSH service, and HTTP/per-modem-SSH polls route through
/// the site's agent tunnel when its devices are reached that way). The
/// registry flips <see cref="Active"/> as sites are enabled and disabled.
/// </summary>
public class CellularModemService : ICellularModemService, IDisposable
{
    private readonly ILogger<CellularModemService> _logger;
    private readonly IServiceProvider _serviceProvider;
    private readonly UniFiSshService _sshService;
    private readonly UniFiConnectionService _connectionService;
    private readonly SiteTunnelRouting _tunnelRouting;
    private readonly MonitoringInfluxClient _influx;
    private readonly ICredentialProtectionService _credentialProtection;
    private readonly Dictionary<string, ICellularModemProvider> _providers;
    private readonly NetworkOptimizer.Web.Services.Monitoring.CellularAlertEvaluator _alertEvaluator;
    private readonly Timer? _pollingTimer;
    private readonly object _lock = new();
    private CellularModemStats? _lastStats;
    private readonly Dictionary<int, CellularModemStats> _statsCache = new();
    private bool _isPolling;
    private readonly string _siteSlug;

    private const string DefaultProviderKey = "qmicli";

    /// <summary>
    /// Whether the timer-driven poll loop runs. The registry keeps the default
    /// site's instance always active and toggles non-default instances with
    /// their site's Enabled flag. Manual polls from the UI work regardless.
    /// </summary>
    public bool Active { get; set; }

    public CellularModemService(
        ILogger<CellularModemService> logger,
        IServiceProvider serviceProvider,
        UniFiSshService sshService,
        SiteConnectionRegistry siteConnections,
        SiteTunnelRouting tunnelRouting,
        MonitoringInfluxRegistry influxRegistry,
        MonitoringAlertRegistry alertRegistry,
        ICredentialProtectionService credentialProtection,
        IEnumerable<ICellularModemProvider> providers,
        string siteSlug = SiteManagementService.DefaultSiteSlug)
    {
        _logger = logger;
        _serviceProvider = serviceProvider;
        _siteSlug = string.IsNullOrEmpty(siteSlug) ? SiteManagementService.DefaultSiteSlug : siteSlug;
        Active = _siteSlug == SiteManagementService.DefaultSiteSlug;
        _sshService = sshService;
        _connectionService = siteConnections.GetFor(_siteSlug);
        _tunnelRouting = tunnelRouting;
        _influx = influxRegistry.GetFor(_siteSlug);
        _credentialProtection = credentialProtection;
        _alertEvaluator = alertRegistry.GetFor(_siteSlug).Cellular;
        _providers = providers.ToDictionary(p => p.ProviderKey, StringComparer.OrdinalIgnoreCase);

        if (!_providers.ContainsKey(DefaultProviderKey))
        {
            _logger.LogError(
                "Default cellular modem provider '{Key}' is not registered. " +
                "Polling will fail until the provider is added to DI.",
                DefaultProviderKey);
        }

        // Start polling timer (checks every minute, but respects per-modem intervals)
        _pollingTimer = new Timer(state => _ = PollAllModemsAsync(), null, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// Creates a DI scope pinned to this instance's site so scoped services
    /// (repositories, DbContext) hit this site's database.
    /// </summary>
    private IServiceScope CreateSiteScope()
    {
        var scope = _serviceProvider.CreateScope();
        scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(_siteSlug);
        return scope;
    }

    /// <summary>
    /// Get the most recent stats for all modems
    /// </summary>
    public CellularModemStats? GetLastStats()
    {
        lock (_lock)
        {
            return _lastStats;
        }
    }

    /// <summary>
    /// Get cached stats for a specific modem without polling.
    /// Returns null if no cached stats exist for this modem.
    /// </summary>
    public Task<CellularModemStats?> GetCachedStatsAsync(int modemId)
    {
        lock (_lock)
        {
            return Task.FromResult(_statsCache.TryGetValue(modemId, out var stats) ? stats : null);
        }
    }

    /// <summary>
    /// Auto-discover UniFi cellular modems from the controller device list
    /// </summary>
    public async Task<List<DiscoveredModem>> DiscoverModemsAsync()
    {
        var discovered = new List<DiscoveredModem>();

        if (!_connectionService.IsConnected || _connectionService.Client == null)
        {
            _logger.LogWarning("Cannot discover modems: UniFi controller not connected");
            return discovered;
        }

        try
        {
            var devices = await _connectionService.Client.GetDevicesAsync();

            foreach (var device in devices)
            {
                // Use product database to identify cellular modems
                if (UniFiProductDatabase.IsCellularModem(device.Model, device.Shortname, device.Type))
                {
                    var displayModel = UniFiProductDatabase.GetBestProductName(device.Model, device.Shortname);
                    discovered.Add(new DiscoveredModem
                    {
                        DeviceId = device.Id,
                        Name = device.Name,
                        Model = displayModel,
                        Host = device.Ip ?? "",
                        MacAddress = device.Mac,
                        IsOnline = UniFiDeviceStateMap.IsOnline(device.State) && device.Adopted,
                        WanNetworkgroup = string.IsNullOrWhiteSpace(device.WanNetworkgroup) ? null : device.WanNetworkgroup,
                    });
                    _logger.LogInformation("Discovered cellular modem: {Name} ({Model}) at {Host}",
                        device.Name, displayModel, device.Ip);
                }
                else if (UniFiProductDatabase.IsCellularGateway(device.Model, device.Shortname))
                {
                    // A gateway's device IP is its WAN address, so list it at its LAN address.
                    // Polls go to the Gateway SSH host either way.
                    var lanIp = (await _connectionService.GetDiscoveredDevicesAsync())
                        .FirstOrDefault(d => string.Equals(d.Mac, device.Mac, StringComparison.OrdinalIgnoreCase))
                        ?.LanIpAddress;
                    var displayModel = UniFiProductDatabase.GetBestProductName(device.Model, device.Shortname);
                    discovered.Add(new DiscoveredModem
                    {
                        DeviceId = device.Id,
                        Name = device.Name,
                        Model = displayModel,
                        Host = lanIp ?? device.Ip ?? "",
                        MacAddress = device.Mac,
                        IsOnline = UniFiDeviceStateMap.IsOnline(device.State) && device.Adopted,
                        Provider = CellularModemProviders.ModemProviderKeys.UniFiGateway,
                    });
                    _logger.LogInformation("Discovered cellular gateway: {Name} ({Model}) at {Host}",
                        device.Name, displayModel, lanIp ?? device.Ip);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error discovering modems from UniFi controller");
        }

        return discovered;
    }

    /// <summary>
    /// Resolve the ICellularModemProvider for a modem configuration.
    /// Falls back to DefaultProviderKey for legacy rows with empty Provider.
    /// </summary>
    private ICellularModemProvider? ResolveProvider(ModemConfiguration modem)
    {
        var providerKey = string.IsNullOrWhiteSpace(modem.Provider)
            ? DefaultProviderKey
            : modem.Provider;

        if (_providers.TryGetValue(providerKey, out var provider))
            return provider;

        _logger.LogError(
            "No cellular modem provider registered for key '{Key}' (modem {Name})",
            providerKey, modem.Name);
        return null;
    }

    // TODO: Move to ICellularModemProvider.RequiresSharedSsh property when adding a 4th provider
    /// <summary>
    /// Whether this modem's provider requires the shared UniFi SSH credentials.
    /// Providers with per-modem SSH credentials (quectel-at, quectel-ssh) handle their own auth.
    /// </summary>
    private static bool RequiresSharedSsh(ModemConfiguration modem) =>
        CellularModemProviders.ModemProviderKeys.UsesSharedSsh(modem.Provider);

    /// <summary>
    /// Dispatch a poll to the appropriate provider based on the row's Provider column.
    /// </summary>
    private async Task<PollResult<CellularModemStats>> ExecutePollAsync(ModemConfiguration modem)
    {
        var provider = ResolveProvider(modem);
        if (provider == null)
            return PollResult<CellularModemStats>.Failed($"No provider is registered for '{modem.Provider}'.");

        var context = await ToPollContextAsync(modem);
        return await provider.PollAsync(context);
    }

    private async Task<ModemPollContext> ToPollContextAsync(ModemConfiguration modem)
    {
        var context = ToPollContext(modem);
        if (!OffersStoredKey(modem))
            return context;

        using var scope = CreateSiteScope();
        return await WithStoredKeyAsync(context, scope.ServiceProvider);
    }

    /// <summary>
    /// Whether the modem is offered the site's stored key: opt-in per modem, and per-modem SSH only, so
    /// a modem that authenticates with a password is never offered a key it does not hold.
    /// </summary>
    internal static bool OffersStoredKey(ModemConfiguration modem)
        => modem.UseManagedSshKey && CellularModemProviders.ModemProviderKeys.UsesPerModemSsh(modem.Provider);

    /// <summary>
    /// Adds the site's stored SSH key to a per-modem SSH context, the same additive way gateway SSH
    /// does. The provider must be scoped to the modem's site. Returns the context unchanged without a key.
    /// </summary>
    internal static async Task<ModemPollContext> WithStoredKeyAsync(ModemPollContext context, IServiceProvider siteScopedProvider)
    {
        // The reader attaches to a connection, so a throwaway one carries the key across.
        var carrier = new SshConnectionInfo { Host = context.Host, Username = context.Username ?? "" };
        await StoredSshKeyReader.AttachAsync(siteScopedProvider, carrier);
        if (string.IsNullOrEmpty(carrier.StoredPrivateKeyPem))
            return context;

        return context with
        {
            StoredPrivateKeyPem = carrier.StoredPrivateKeyPem,
            StoredPrivateKeyPassphrase = carrier.StoredPrivateKeyPassphrase,
        };
    }

    private ModemPollContext ToPollContext(ModemConfiguration modem)
    {
        string? password = null;
        if (!string.IsNullOrEmpty(modem.Password))
        {
            try { password = _credentialProtection.Decrypt(modem.Password); }
            catch { password = modem.Password; }
        }

        return new ModemPollContext
        {
            Id = modem.Id,
            SiteSlug = _siteSlug,
            Name = modem.Name,
            Host = modem.Host,
            Port = modem.Port,
            Dialer = _tunnelRouting.DialerFor(_siteSlug),
            Username = string.IsNullOrEmpty(modem.Username) ? null : modem.Username,
            Password = password,
            PrivateKeyPath = string.IsNullOrEmpty(modem.PrivateKeyPath) ? null : modem.PrivateKeyPath,
            ModemType = modem.ModemType,
            TransportPath = modem.QmiDevice,
        };
    }

    /// <summary>
    /// Power-cycle a modem's radio to force a fresh cell selection, then re-poll so
    /// the caller sees the result. The caller is responsible for confirming with the
    /// user first: this drops the cellular connection for several seconds.
    /// </summary>
    /// <param name="modemId">The modem configuration ID.</param>
    /// <returns>A tuple containing success status and message.</returns>
    public async Task<(bool success, string message)> ResetRadioAsync(int modemId)
    {
        var modems = await GetModemsAsync();
        var modem = modems.FirstOrDefault(m => m.Id == modemId);
        if (modem == null)
            return (false, "That modem is no longer configured.");

        if (ResolveProvider(modem) is not ISupportsRadioReset provider)
            return (false, $"{modem.Name} does not support a radio reset.");

        var context = await ToPollContextAsync(modem);
        var result = await provider.ResetRadioAsync(context);

        if (result.success)
            await PollModemAsync(modem);

        return result;
    }

    /// <summary>
    /// Provider-aware probe. Resolves the provider for the configuration
    /// and asks it to verify reachability and (where applicable) auth.
    /// Used by the Settings page Probe & Detect button.
    /// </summary>
    public async Task<(bool success, string message)> ProbeModemAsync(ModemConfiguration modem)
    {
        var provider = ResolveProvider(modem);
        if (provider == null)
            return (false, $"No provider registered for '{modem.Provider}'");

        var context = await ToPollContextAsync(modem);
        return await provider.TestConnectionAsync(context);
    }

    /// <summary>
    /// Poll a modem - fetches stats via the resolved provider and updates LastPolled timestamp
    /// </summary>
    public async Task<(bool success, string message)> PollModemAsync(ModemConfiguration modem)
    {
        try
        {
            var result = await ExecutePollAsync(modem);
            var stats = result.Stats;

            if (stats != null)
            {
                if (string.IsNullOrWhiteSpace(stats.HostVersion))
                    await TryFillHostVersionFromConsoleAsync(modem, stats);

                if (await UpdateModemConfigAsync(modem.Id, null, success: true, detectedModel: stats.ModemModel))
                {
                    lock (_lock)
                    {
                        _lastStats = stats;
                        _statsCache[modem.Id] = stats;
                    }

                    // Write to InfluxDB for time-series charting
                    WriteCellularToInflux(modem, stats);

                    _ = _alertEvaluator.EvaluateAsync(
                        modem.Id, modem.Name,
                        stats.SignalQuality, stats.NetworkMode, stats.IsRoaming);
                }

                return (true, $"Modem polled successfully. RSRP: {stats.Lte?.Rsrp ?? stats.Nr5g?.Rsrp}dBm");
            }
            else
            {
                var reason = string.IsNullOrWhiteSpace(result.FailureReason)
                    ? "The modem returned no data."
                    : result.FailureReason;
                await UpdateModemConfigAsync(modem.Id, reason, success: false);
                return (false, reason);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error refreshing modem {Name}", modem.Name);
            await UpdateModemConfigAsync(modem.Id, ex.Message, success: false);
            return (false, $"Error: {ex.Message}");
        }
    }

    /// <summary>
    /// Get all configured modems
    /// </summary>
    public async Task<List<ModemConfiguration>> GetModemsAsync()
    {
        using var scope = CreateSiteScope();
        var repository = scope.ServiceProvider.GetRequiredService<IModemRepository>();
        return await repository.GetModemConfigurationsAsync();
    }

    /// <summary>
    /// Enable or disable polling for one modem (the Settings row Disable/Enable toggle).
    /// Disabled configs are skipped by the poll loop (GetEnabledModemConfigurationsAsync)
    /// while their configuration is retained.
    /// </summary>
    public async Task SetModemEnabledAsync(int id, bool enabled)
    {
        using var scope = CreateSiteScope();
        var repository = scope.ServiceProvider.GetRequiredService<IModemRepository>();
        await repository.SetModemEnabledAsync(id, enabled);
    }

    /// <summary>
    /// Add or update a modem configuration.
    /// Encrypts the password before persisting.
    /// </summary>
    public async Task<ModemConfiguration> SaveModemAsync(ModemConfiguration config)
    {
        if (!string.IsNullOrEmpty(config.Password) && !_credentialProtection.IsEncrypted(config.Password))
        {
            config.Password = _credentialProtection.EncryptForSite(config.Password, _siteSlug);
        }

        var isNew = config.Id == 0;

        using var scope = CreateSiteScope();
        var repository = scope.ServiceProvider.GetRequiredService<IModemRepository>();
        await repository.SaveModemConfigurationAsync(config);

        if (isNew)
            await AlertRuleAutoEnable.EnableBySourceAsync(scope, "cellular", _logger);

        return config;
    }

    /// <summary>
    /// Delete a modem configuration
    /// </summary>
    public async Task DeleteModemAsync(int id)
    {
        using var scope = CreateSiteScope();
        var repository = scope.ServiceProvider.GetRequiredService<IModemRepository>();
        await repository.DeleteModemConfigurationAsync(id);

        lock (_lock)
        {
            _statsCache.Remove(id);
            _lastStats = null;
        }
    }

    private async Task PollAllModemsAsync()
    {
        if (!Active) return;
        // While an agent-routed site's tunnel is down, every poll fails and stamps a
        // misleading device error, so the Settings card reads "Error" for a device
        // that's actually fine and recovers as soon as the agent returns. Skip polling
        // until the agent is back (the last known state and any real error are kept).
        if (await _tunnelRouting.IsViaAgentAsync(_siteSlug) && !_tunnelRouting.IsAgentOnline(_siteSlug))
            return;
        if (_isPolling) return;

        try
        {
            _isPolling = true;

            // SSH-based providers require SSH credentials; HTTP-based providers
            // handle their own auth. Check once per cycle so SSH modems skip
            // gracefully without blocking the entire poll loop.
            var sshSettings = await _sshService.GetSettingsAsync();
            var sshAvailable = sshSettings.Enabled && sshSettings.HasCredentials;

            // Only poll configured and enabled modems (not auto-discovered ones)
            // Auto-discovered modems must be added to config before they're polled
            using var scope = CreateSiteScope();
            var repository = scope.ServiceProvider.GetRequiredService<IModemRepository>();

            var modems = await repository.GetEnabledModemConfigurationsAsync();

            foreach (var modem in modems)
            {
                if (RequiresSharedSsh(modem) && !sshAvailable)
                    continue;

                // Check if it's time to poll this modem
                if (modem.LastPolled.HasValue)
                {
                    var elapsed = DateTime.UtcNow - modem.LastPolled.Value;
                    if (elapsed.TotalSeconds < modem.PollingIntervalSeconds)
                        continue;
                }

                await PollModemAsync(modem);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in modem polling timer");
        }
        finally
        {
            _isPolling = false;
        }
    }

    /// <summary>
    /// A UniFi modem's own firmware, which the console knows and the modem does not report over
    /// SSH, matched on the configured host address. Best effort: a miss leaves it unset. Skipped
    /// for providers that already read the host build off the device itself.
    /// </summary>
    private async Task TryFillHostVersionFromConsoleAsync(ModemConfiguration modem, CellularModemStats stats)
    {
        try
        {
            var devices = await _connectionService.GetDiscoveredDevicesAsync();
            var device = devices.FirstOrDefault(d =>
                string.Equals(d.IpAddress, modem.Host, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(d.LanIpAddress, modem.Host, StringComparison.OrdinalIgnoreCase));

            if (!string.IsNullOrWhiteSpace(device?.Firmware))
                stats.HostVersion = device.Firmware;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the console firmware for modem {Name}", modem.Name);
        }
    }

    private async Task<bool> UpdateModemConfigAsync(int modemId, string? error, bool success, string? detectedModel = null)
    {
        try
        {
            using var scope = CreateSiteScope();
            var repository = scope.ServiceProvider.GetRequiredService<IModemRepository>();
            return await repository.UpdateModemPollResultAsync(
                modemId, success ? DateTime.UtcNow : (DateTime?)null, error, detectedModel);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update modem config after poll");
            return false;
        }
    }

    /// <summary>
    /// Cell and tracking area ids are carried as strings on the model but are numeric
    /// on every provider, so they chart as numbers. Returns null when non-numeric.
    /// </summary>
    private static int? ParseCellNumber(string? value) =>
        int.TryParse(value, out var parsed) ? parsed : null;

    /// <summary>
    /// Write cellular signal metrics to InfluxDB for time-series charting.
    /// In NSA mode, writes separate points for LTE and NR5G so both bands
    /// are charted independently. Fire-and-forget; InfluxDB client handles
    /// buffering and graceful skip when not configured.
    /// </summary>
    private void WriteCellularToInflux(ModemConfiguration modem, CellularModemStats stats)
    {
        var modemId = modem.Id.ToString();
        var provider = modem.Provider ?? "qmicli";

        // Write NR5G signal if present
        if (stats.Nr5g?.Rsrp.HasValue == true)
        {
            _ = _influx.WriteCellularAsync(
                modemId: modemId,
                modemName: stats.ModemName,
                provider: provider,
                networkMode: stats.NetworkModeLabel,
                carrier: stats.Carrier,
                bandName: stats.ActiveBand?.BandName,
                channel: stats.ActiveBand?.Channel,
                bandwidthMhz: stats.ActiveBand?.BandwidthMhz,
                rsrp: stats.Nr5g.Rsrp,
                rsrq: stats.Nr5g.Rsrq,
                snr: stats.Nr5g.Snr,
                rssi: stats.Nr5g.Rssi,
                signalQuality: stats.SignalQuality,
                signalBars: stats.Nr5g.Bars,
                isRoaming: stats.IsRoaming,
                timestamp: stats.Timestamp,
                softwareVersion: stats.SoftwareVersion,
                hostVersion: stats.HostVersion,
                moduleVendor: stats.ModuleVendor,
                moduleModel: stats.ModuleModel);
        }

        // Write LTE signal (always present in LTE-only and NSA modes)
        if (stats.Lte?.Rsrp.HasValue == true)
        {
            // In NSA mode, signal quality is on the NR5G point; in LTE-only, attach it here
            var lteSignalQuality = stats.Nr5g?.Rsrp.HasValue == true ? (int?)null : stats.SignalQuality;

            // Cell identity rides the LTE point because get-cell-tower-info describes the
            // LTE anchor even under NR. Absent tower data must not read as zero neighbors.
            var cell = stats.ServingCell;
            var hasTowerInfo = cell?.TimingAdvance.HasValue == true || cell?.Tac != null;
            // Offset by 1 tick so InfluxDB doesn't overwrite the NR5G point
            _ = _influx.WriteCellularAsync(
                modemId: modemId,
                modemName: stats.ModemName,
                provider: provider,
                networkMode: "LTE",
                carrier: stats.Carrier,
                bandName: null,
                channel: null,
                bandwidthMhz: null,
                rsrp: stats.Lte.Rsrp,
                rsrq: stats.Lte.Rsrq,
                snr: stats.Lte.Snr,
                rssi: stats.Lte.Rssi,
                signalQuality: lteSignalQuality,
                signalBars: stats.Lte.Bars,
                isRoaming: stats.IsRoaming,
                timestamp: stats.Timestamp.AddTicks(1),
                timingAdvanceUs: cell?.TimingAdvance,
                cellId: ParseCellNumber(cell?.GlobalCellId),
                tac: ParseCellNumber(cell?.Tac),
                neighborCount: hasTowerInfo ? stats.NeighborCells.Count : null,
                nsaAvailable: stats.Is5gNsaAvailable,
                softwareVersion: stats.SoftwareVersion,
                hostVersion: stats.HostVersion,
                moduleVendor: stats.ModuleVendor,
                moduleModel: stats.ModuleModel);
        }
    }

    /// <summary>
    /// No-op. Owned by ModemMonitorRegistry but scope-forwarded, so the DI
    /// container calls Dispose at request/circuit scope end. Only the registry
    /// tears it down, via DisposeOwned. Mirrors UniFiConnectionService.
    /// </summary>
    public void Dispose() { }

    /// <summary>Real teardown, invoked only by the owning registry.</summary>
    internal void DisposeOwned()
    {
        _pollingTimer?.Dispose();
    }
}

/// <summary>
/// Represents a discovered cellular modem from UniFi
/// </summary>
public class DiscoveredModem
{
    public string DeviceId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Model { get; set; } = "";
    public string Host { get; set; } = "";
    public string MacAddress { get; set; } = "";
    public bool IsOnline { get; set; }

    /// <summary>The provider key the modem is added with: qmicli, or unifi-gateway for a built-in modem.</summary>
    public string Provider { get; set; } = CellularModemProviders.ModemProviderKeys.Qmicli;

    /// <summary>True for a gateway's built-in modem, which is polled with the Gateway SSH credentials.</summary>
    public bool IsGateway => CellularModemProviders.ModemProviderKeys.UsesGatewaySsh(Provider);

    /// <summary>
    /// The WAN ("WAN2") whose gateway port the modem is plugged into, from the modem's device record.
    /// Null for a modem tunneled over the LAN and for a built-in modem.
    /// </summary>
    public string? WanNetworkgroup { get; set; }

    /// <summary>
    /// True for a modem on a gateway WAN port: only that gateway reaches its 192.0.0.x link address,
    /// so polling it from the LAN needs a Monitoring Interface.
    /// </summary>
    public bool OnWanPort => !IsGateway && NetworkOptimizer.Core.Helpers.NetworkUtilities.IsIpv4ServiceContinuityAddress(Host);
}
