using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using NetworkOptimizer.Alerts.Events;
using NetworkOptimizer.Audit;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Audit.Rules;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Core.Models;
using NetworkOptimizer.Storage.Interfaces;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Threats.Interfaces;
using NetworkOptimizer.Threats.Models;
using AuditModels = NetworkOptimizer.Audit.Models;
using StorageAuditResult = NetworkOptimizer.Storage.Models.AuditResult;

namespace NetworkOptimizer.Web.Services;

public partial class AuditService : IAuditScanService
{
    internal const string SwitchAclCoverageGapTitle = "Possible switch ACL enforcement gap";

    // Cache keys for IMemoryCache, scoped per site so the app-wide cache never
    // leaks one site's audit state (score, findings, dismissals, running flag)
    // into another when switching sites.
    private string CacheKeyLastAuditResult => $"AuditService_LastAuditResult:{_siteContext.Slug}";
    private string CacheKeyLastAuditTime => $"AuditService_LastAuditTime:{_siteContext.Slug}";
    private string CacheKeyLastAuditId => $"AuditService_LastAuditId:{_siteContext.Slug}";
    private string CacheKeyDismissedIssues => $"AuditService_DismissedIssues:{_siteContext.Slug}";
    private string CacheKeyDismissedIssuesLoaded => $"AuditService_DismissedIssuesLoaded:{_siteContext.Slug}";
    private string CacheKeyIsRunning => $"AuditService_IsRunning:{_siteContext.Slug}";

    /// <summary>
    /// Whether an audit is currently running. Uses IMemoryCache so it's visible
    /// across scoped instances (ScheduleService checks this before starting a new audit).
    /// </summary>
    public bool IsRunning
    {
        get => _cache.Get<bool>(CacheKeyIsRunning);
        private set => _cache.Set(CacheKeyIsRunning, value);
    }

    private readonly ILogger<AuditService> _logger;
    private readonly UniFiConnectionService _connectionService;
    private readonly ConfigAuditEngine _auditEngine;
    private readonly IAuditRepository _auditRepository;
    // Scoped settings repository (NOT the SystemSettingsService singleton): it shares
    // this service's scope, so a schedule executor's OverrideSite pin carries through
    // and a scheduled audit reads the audited site's own audit:* tuning. The singleton
    // creates its own unpinned scope, which resolves to the default site in background
    // contexts.
    private readonly ISettingsRepository _settingsRepository;
    private readonly FingerprintDatabaseService _fingerprintService;
    private readonly PdfStorageService _pdfStorageService;
    private readonly IMemoryCache _cache;
    private readonly Audit.Analyzers.FirewallRuleParser _firewallParser;
    private readonly IAlertEventBus? _alertEventBus;
    private readonly IThreatRepository? _threatRepository;
    private readonly Alerts.Interfaces.INotificationTimeZoneResolver? _timeZones;
    private readonly SiteContextService _siteContext;
    private readonly Licensing.LicenseStateService _licenseState;
    private readonly SiteTunnelRouting? _tunnelRouting;
    private readonly Ssh.IGatewaySshService? _gatewaySsh;
    private readonly NetworkOptimizer.Threats.Blocking.IGatewayAgentBlocklist? _gatewayBlocklist;
    private readonly Gates.IAuditContext? _auditContext;
    private readonly AuditEquipmentReader? _equipment;

    public AuditService(
        ILogger<AuditService> logger,
        UniFiConnectionService connectionService,
        ConfigAuditEngine auditEngine,
        IAuditRepository auditRepository,
        ISettingsRepository settingsRepository,
        FingerprintDatabaseService fingerprintService,
        PdfStorageService pdfStorageService,
        IMemoryCache cache,
        Audit.Analyzers.FirewallRuleParser firewallParser,
        SiteContextService siteContext,
        Licensing.LicenseStateService licenseState,
        IAlertEventBus? alertEventBus = null,
        IThreatRepository? threatRepository = null,
        SiteTunnelRouting? tunnelRouting = null,
        Alerts.Interfaces.INotificationTimeZoneResolver? timeZones = null,
        Ssh.IGatewaySshService? gatewaySsh = null,
        NetworkOptimizer.Threats.Blocking.IGatewayAgentBlocklist? gatewayBlocklist = null,
        Gates.IAuditContext? auditContext = null,
        AuditEquipmentReader? equipment = null)
    {
        _equipment = equipment;
        _auditContext = auditContext;
        _gatewaySsh = gatewaySsh;
        _gatewayBlocklist = gatewayBlocklist;
        _timeZones = timeZones;
        _siteContext = siteContext;
        _tunnelRouting = tunnelRouting;
        _licenseState = licenseState;
        _logger = logger;
        _connectionService = connectionService;
        _auditEngine = auditEngine;
        _auditRepository = auditRepository;
        _settingsRepository = settingsRepository;
        _fingerprintService = fingerprintService;
        _pdfStorageService = pdfStorageService;
        _cache = cache;
        _firewallParser = firewallParser;
        _alertEventBus = alertEventBus;
        _threatRepository = threatRepository;
    }

    // Cache accessors using IMemoryCache
    private AuditResult? LastAuditResultCached
    {
        get => _cache.Get<AuditResult>(CacheKeyLastAuditResult);
        set
        {
            if (value != null)
                _cache.Set(CacheKeyLastAuditResult, value);
            else
                _cache.Remove(CacheKeyLastAuditResult);
        }
    }

    private DateTime? LastAuditTimeCached
    {
        get => _cache.Get<DateTime?>(CacheKeyLastAuditTime);
        set
        {
            if (value != null)
                _cache.Set(CacheKeyLastAuditTime, value);
            else
                _cache.Remove(CacheKeyLastAuditTime);
        }
    }

    /// <summary>
    /// The database ID of the last audit result, used for PDF retrieval.
    /// </summary>
    public int? LastAuditId
    {
        get => _cache.Get<int?>(CacheKeyLastAuditId);
        private set
        {
            if (value != null)
                _cache.Set(CacheKeyLastAuditId, value);
            else
                _cache.Remove(CacheKeyLastAuditId);
        }
    }

    private ConcurrentDictionary<string, byte> DismissedIssuesCache
    {
        get => _cache.GetOrCreate(CacheKeyDismissedIssues, _ => new ConcurrentDictionary<string, byte>())!;
    }

    private bool DismissedIssuesLoaded
    {
        get => _cache.Get<bool>(CacheKeyDismissedIssuesLoaded);
        set => _cache.Set(CacheKeyDismissedIssuesLoaded, value);
    }

    /// <summary>
    /// Clears all in-memory cached audit data.
    /// Call this after clearing audit data from the database.
    /// </summary>
    public void ClearCache()
    {
        _cache.Remove(CacheKeyLastAuditResult);
        _cache.Remove(CacheKeyLastAuditTime);
        _cache.Remove(CacheKeyLastAuditId);
        _cache.Remove(CacheKeyDismissedIssues);
        _cache.Remove(CacheKeyDismissedIssuesLoaded);
        _logger.LogInformation("Audit cache cleared");
    }

    /// <summary>
    /// Ensure dismissed issues are loaded from database
    /// </summary>
    private async Task EnsureDismissedIssuesLoadedAsync()
    {
        if (DismissedIssuesLoaded) return;

        try
        {
            var dismissed = await _auditRepository.GetDismissedIssuesAsync();
            var cache = DismissedIssuesCache;
            foreach (var issue in dismissed)
            {
                cache.TryAdd(issue.IssueKey, 0);
            }
            DismissedIssuesLoaded = true;
            _logger.LogInformation("Loaded {Count} dismissed issues from database", dismissed.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load dismissed issues from database");
            DismissedIssuesLoaded = true; // Don't retry on every call
        }
    }

    /// <summary>
    /// Load audit settings from database into options
    /// </summary>
    private async Task LoadAuditSettingsAsync(AuditOptions options)
    {
        try
        {
            var appleStreaming = await _settingsRepository.GetSystemSettingAsync("audit:allowAppleStreamingOnMainNetwork");
            var allStreaming = await _settingsRepository.GetSystemSettingAsync("audit:allowAllStreamingOnMainNetwork");
            var nameBrandTVs = await _settingsRepository.GetSystemSettingAsync("audit:allowNameBrandTVsOnMainNetwork");
            var allTVs = await _settingsRepository.GetSystemSettingAsync("audit:allowAllTVsOnMainNetwork");
            var mediaPlayers = await _settingsRepository.GetSystemSettingAsync("audit:allowMediaPlayersOnMainNetwork");
            var printers = await _settingsRepository.GetSystemSettingAsync("audit:allowPrintersOnMainNetwork");
            var dnatExcludedVlans = await _settingsRepository.GetSystemSettingAsync("audit:dnatExcludedVlans");
            var dohExcludedVlans = await _settingsRepository.GetSystemSettingAsync(AuditSettingsValidation.DohExcludedVlansKey);
            var dotDoqExcludedVlans = await _settingsRepository.GetSystemSettingAsync(AuditSettingsValidation.DotDoqExcludedVlansKey);
            var piholeEndpoint = await _settingsRepository.GetSystemSettingAsync("audit:piholeManagementPort");
            var trustedDnsTargets = await _settingsRepository.GetSystemSettingAsync("audit:trustedDnsRedirectTargets");
            var cloudVendors = await _settingsRepository.GetSystemSettingAsync(AuditSettingsValidation.CloudSecurityVendorsKey);
            var allowGuestPublicDns = await _settingsRepository.GetSystemSettingAsync(AuditOptions.AllowGuestPublicDnsKey);
            var unusedPortDays = await _settingsRepository.GetSystemSettingAsync("audit:unusedPortInactivityDays");
            var namedPortDays = await _settingsRepository.GetSystemSettingAsync("audit:namedPortInactivityDays");

            options.AllowAppleStreamingOnMainNetwork = appleStreaming?.ToLower() == "true";
            options.AllowAllStreamingOnMainNetwork = allStreaming?.ToLower() == "true";
            options.AllowNameBrandTVsOnMainNetwork = nameBrandTVs?.ToLower() == "true";
            options.AllowAllTVsOnMainNetwork = allTVs?.ToLower() == "true";
            options.AllowMediaPlayersOnMainNetwork = mediaPlayers?.ToLower() == "true";
            // Printers default to true (allowed) if not set
            options.AllowPrintersOnMainNetwork = printers == null || printers.ToLower() == "true";
            options.CloudSecurityVendors = AuditSettingsValidation.ParseCloudSecurityVendors(cloudVendors);
            // DNAT excluded VLANs (parse comma-separated VLAN IDs)
            options.DnatExcludedVlanIds = ParseVlanIds(dnatExcludedVlans);
            options.DohExcludedVlanIds = ParseVlanIds(dohExcludedVlans);
            options.DotDoqExcludedVlanIds = ParseVlanIds(dotDoqExcludedVlans);
            // Third-party DNS endpoint (Pi-hole, AdGuard Home, etc.) - null means auto-detect
            if (int.TryParse(piholeEndpoint, out var port) && port > 0)
            {
                options.PiholeManagementPort = port;
            }
            else if (!string.IsNullOrWhiteSpace(piholeEndpoint) && Uri.TryCreate(piholeEndpoint, UriKind.Absolute, out _))
            {
                options.PiholeManagementUrl = piholeEndpoint;
            }
            // Trusted DNS redirect targets (VIPs, anycast IPs not in LAN DNS config)
            options.TrustedDnsRedirectTargets = ParseIpList(trustedDnsTargets);
            // Guest and Hotspot networks are checked for DNS control unless the operator allows them public DNS
            options.AllowGuestPublicDns = allowGuestPublicDns?.ToLower() == "true";
            // Unused port thresholds (defaults: 15 days unnamed, 45 days named)
            options.UnusedPortInactivityDays = int.TryParse(unusedPortDays, out var unusedDays) && unusedDays > 0 ? unusedDays : 15;
            options.NamedPortInactivityDays = int.TryParse(namedPortDays, out var namedDays) && namedDays > 0 ? namedDays : 45;

            // Network purpose overrides
            var purposeOverridesJson = await _settingsRepository.GetSystemSettingAsync(AuditOptions.NetworkPurposeOverridesKey);
            if (!string.IsNullOrEmpty(purposeOverridesJson))
            {
                try
                {
                    options.NetworkPurposeOverrides = JsonSerializer.Deserialize<Dictionary<string, string>>(purposeOverridesJson);
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex, "Failed to parse network purpose overrides JSON");
                }
            }

            _logger.LogDebug("Loaded audit settings: AllowApple={Apple}, AllowAllStreaming={AllStreaming}, AllowNameBrandTVs={NameBrandTVs}, AllowAllTVs={AllTVs}, AllowMediaPlayers={MediaPlayers}, AllowPrinters={Printers}",
                options.AllowAppleStreamingOnMainNetwork, options.AllowAllStreamingOnMainNetwork,
                options.AllowNameBrandTVsOnMainNetwork, options.AllowAllTVsOnMainNetwork, options.AllowMediaPlayersOnMainNetwork, options.AllowPrintersOnMainNetwork);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load audit settings, using defaults");
        }
    }

    public AuditResult? LastAuditResult => LastAuditResultCached;
    public DateTime? LastAuditTime => LastAuditTimeCached;

    /// <summary>
    /// Get a unique key for an issue (for tracking dismissals).
    /// Findings with no port and no client (firewall rules, DNS, network-level) carry their identity
    /// only in the text, so a hash of <see cref="AuditIssue.DismissalScope"/> (or the message) is
    /// appended; without it one dismissal hides every finding that shares the title.
    /// </summary>
    public static string GetIssueKey(AuditIssue issue)
    {
        if (!string.IsNullOrEmpty(issue.Port) || (!string.IsNullOrEmpty(issue.ClientMac) && issue.DismissalScope == null))
            return $"{issue.Title}|{issue.DeviceName}|{issue.Port}";

        // One per modem: the text lists ports that come and go. Read from FixTarget, which results stored by v2.12.8 have too.
        var address = issue.Type == Audit.IssueTypes.ModemManagementExposed && !string.IsNullOrEmpty(issue.FixTarget) ? issue.FixTarget : null;
        return KeyWithScope(issue, issue.DismissalScope ?? address ?? issue.Description ?? "");
    }

    private static string KeyWithScope(AuditIssue issue, string scope)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(scope));
        var device = issue.Title == SwitchAclCoverageGapTitle ? issue.DeviceMac ?? issue.DeviceName : issue.DeviceName;
        return $"{issue.Title}|{device}|{issue.Port}|{Convert.ToHexString(hash, 0, 8)}";
    }

    /// <summary>
    /// The keys an acknowledgement stores: <see cref="GetIssueKey"/>, or one for each network or device in
    /// <see cref="AuditIssue.Access"/>. Never fold those into one key: losing access would then raise the finding again.
    /// </summary>
    internal static List<string> AcknowledgementKeys(AuditIssue issue) =>
        issue.Access is { Count: > 0 } access ? access.Select(who => AccessKey(issue, who)).ToList() : [GetIssueKey(issue)];

    /// <summary>Whether the stored keys acknowledge this finding, everyone in <see cref="AuditIssue.Access"/> included.</summary>
    internal static bool IsAcknowledged(AuditIssue issue, Func<string, bool> stored)
    {
        if (stored(GetIssueKey(issue)) || TextKeys(issue).Any(stored)) return true;
        // A network's acknowledgement covers a device on it, which keeps its own access when the network loses it.
        return issue.Access is { Count: > 0 } access
            && access.All(who => stored(AccessKey(issue, who)) || (who.IndexOf('/') is > 0 and var slash && stored(AccessKey(issue, who[..slash]))));
    }

    /// <summary>Whether restoring this finding removes the stored key, one for access it no longer has included.</summary>
    internal static bool IsKeyOf(AuditIssue issue, string key) =>
        key == GetIssueKey(issue) || TextKeys(issue).Contains(key) || (issue.Access != null && key.StartsWith(GetIssueKey(issue) + "|", StringComparison.Ordinal));

    private static string AccessKey(AuditIssue issue, string who) =>
        $"{GetIssueKey(issue)}|{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(who)), 0, 8)}";

    /// <summary>The keys a modem finding was stored under when its text identified it.</summary>
    private static IEnumerable<string> TextKeys(AuditIssue issue) => issue.Type != Audit.IssueTypes.ModemManagementExposed ? []
        : new[] { issue.Description, issue.EarlierText }.Where(text => !string.IsNullOrEmpty(text)).Select(text => KeyWithScope(issue, text!));

    /// <summary>
    /// Short ID for linking to a finding (/audit?finding=) and for its element on the page. A hash of
    /// <see cref="GetIssueKey"/>, so device names stay out of the URL.
    /// </summary>
    public static string GetFindingId(AuditIssue issue) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(GetIssueKey(issue))), 0, 8).ToLowerInvariant();

    /// <summary>
    /// The stable part of a portless finding's identity, when its message carries live counts.
    /// Null means the message itself identifies the finding.
    /// </summary>
    /// <summary>How long Suricata can be down on its own: a respawn takes about 4 s, applying new settings about 12 s.</summary>
    internal static readonly TimeSpan SuricataRestartWindow = TimeSpan.FromSeconds(20);

    /// <summary>
    /// With Intrusion Prevention on and no Suricata process found, reads again after <see cref="SuricataRestartWindow"/>,
    /// so a restart in progress never reads as not running. Keeps the first read when the second fails.
    /// </summary>
    private async Task<Audit.Models.GatewayFirewallSnapshot?> RecheckSuricataAsync(Ssh.GatewayFirewallReader reader,
        Audit.Models.GatewayFirewallSnapshot? snapshot, System.Text.Json.JsonElement? settingsData)
    {
        if (snapshot?.Ips is not { ProcessListRead: true, Running: false }
            || Audit.Analyzers.IntrusionPreventionAnalyzer.ReadSetting(settingsData) is not { IsOn: true, EnabledNetworks.Count: > 0 })
            return snapshot;
        _logger.LogInformation("Intrusion Prevention is on but Suricata is not running; reading again in {Seconds} s", SuricataRestartWindow.TotalSeconds);
        await Task.Delay(SuricataRestartWindow);
        return await reader.ReadIpsAsync() is { } again ? snapshot with { Ips = again } : snapshot;
    }

    internal static string? GetDismissalScope(AuditModels.AuditIssue issue) => issue.Type switch
    {
        // One per gateway (or per management network); the counts and lists change between audits
        Audit.IssueTypes.UpnpPortsExposed or Audit.IssueTypes.UpnpPrivilegedPort or
        Audit.IssueTypes.StaticPortForward or Audit.IssueTypes.StaticPrivilegedPort or
        Audit.IssueTypes.MgmtNoFixedIps or Audit.IssueTypes.DnsDeviceMisconfigured => issue.CurrentNetwork ?? "",
        Audit.IssueTypes.SwitchAclCoverageGap or Audit.IssueTypes.SwitchAclShadowed => GetMetadata(issue, "dismissal_scope"),
        Audit.IssueTypes.WlanClientIsolationOff => GetMetadata(issue, "dismissal_scope"),
        Audit.IssueTypes.SwitchAclCapabilityLimit => "",
        // One per console; the list of credentials and their ages change between audits
        Audit.IssueTypes.UnusedApiKeys or Audit.IssueTypes.UnusedLocalAdmins => "",
        // One per gateway; the interfaces, policies, and sets named change between audits
        _ when IsGatewayFirewallIssue(issue.Type) => "",
        // Rule Order Issue text names the slice taken, which can change; the analyzer supplies the stable text
        Audit.IssueTypes.AllowSubvertsDeny when issue.Metadata?.TryGetValue("dismissal_scope", out var scope) == true => scope?.ToString(),
        // One per forwarded port; the threat count changes every audit. A change of source restriction re-raises it.
        Audit.IssueTypes.ThreatExposedPortForward => $"{GetMetadata(issue, "port")}|{GetMetadata(issue, "source_restriction")}",
        // One per device and address; the policies and port forwards naming it change between audits
        Audit.IssueTypes.RuleAddressNotFixed => $"{GetMetadata(issue, "address")}|{issue.ClientName}",
        // One per site, or one per network: the network's id, so a rename keeps the acknowledgement
        Audit.IssueTypes.IpsOff or Audit.IssueTypes.IpsNotifyOnly or Audit.IssueTypes.IpsNotRunning or Audit.IssueTypes.IpsNotBlocking => "",
        Audit.IssueTypes.IpsNetworkExcluded or Audit.IssueTypes.IpsNetworkNotInspected => GetMetadata(issue, Audit.Analyzers.IntrusionPreventionAnalyzer.NetworkIdKey),
        // One per Wi-Fi network, by its id, so a rename keeps the acknowledgement
        Audit.IssueTypes.GuestWifiNotEncrypted => GetMetadata(issue, Audit.Analyzers.GuestWifiEncryptionAnalyzer.WlanIdKey),
        _ => null
    };

    private static string GetMetadata(AuditModels.AuditIssue issue, string key) =>
        issue.Metadata?.TryGetValue(key, out var value) == true ? value?.ToString() ?? "" : "";

    private static bool IsGatewayFirewallIssue(string type) => type is
        Audit.IssueTypes.GatewayWanNotExternal or Audit.IssueTypes.GatewayNetworkZoneMismatch or
        Audit.IssueTypes.GatewayPolicyNotEnforced or Audit.IssueTypes.GatewayDisabledPolicyEnforced or
        Audit.IssueTypes.GatewayZonePairUnwired or Audit.IssueTypes.GatewayWanZoneReference or
        Audit.IssueTypes.GatewayBlocklistNotHooked or Audit.IssueTypes.GatewayBlocklistHookDuplicated or
        Audit.IssueTypes.GatewayBlocklistChainDrift or Audit.IssueTypes.GatewayBlocklistSetEmpty;

    /// <summary>
    /// Dismiss an issue (excludes it from counts, persisted to database)
    /// </summary>
    public async Task DismissIssueAsync(AuditIssue issue)
    {
        foreach (var key in AcknowledgementKeys(issue))
            await DismissKeyAsync(key);
    }

    private async Task DismissKeyAsync(string key)
    {
        if (DismissedIssuesCache.TryAdd(key, 0))
        {
            try
            {
                await _auditRepository.SaveDismissedIssueAsync(new DismissedIssue
                {
                    IssueKey = key,
                    DismissedAt = DateTime.UtcNow
                });
                _logger.LogInformation("Dismissed and persisted issue: {Key}", key);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to persist dismissed issue: {Key}", key);
            }
        }
    }

    /// <summary>
    /// Check if an issue has been dismissed
    /// </summary>
    public bool IsIssueDismissed(AuditIssue issue)
    {
        var cache = DismissedIssuesCache;
        if (IsAcknowledged(issue, cache.ContainsKey)) return true;
        return ClientName(issue) is { } name && cache.Keys.Any(k => KeyCoversClient(k, issue.Title, name));
    }

    /// <summary>
    /// The finding's client, when one acknowledgement should cover it on any AP, any band, and offline: a client with
    /// a name of its own. Null for one known only by its type ("Smart TV"), a wired port finding, or anything else;
    /// those match on <see cref="GetIssueKey"/> alone.
    /// </summary>
    internal static string? ClientName(AuditIssue issue)
    {
        const string offline = " (offline)";
        if (!issue.ClientNamed || !string.IsNullOrEmpty(issue.Port)) return null;
        if (!string.IsNullOrEmpty(issue.ClientName)) return issue.ClientName;
        return issue.DeviceName is { } d && d.EndsWith(offline, StringComparison.Ordinal) ? d[..^offline.Length] : null;
    }

    /// <summary>
    /// Whether a stored key acknowledges this client's finding: the same title, no port, and the client's name alone,
    /// on an AP ("[TV] Den on [AP] Den (5 GHz)"), or offline. Keys saved per AP and band before this keep working.
    /// </summary>
    internal static bool KeyCoversClient(string key, string title, string name)
    {
        var parts = key.Split('|');
        if (parts.Length < 3 || parts[0] != title || parts[2].Length > 0) return false;
        var device = parts[1];
        return device == name || device == $"{name} (offline)" || device.StartsWith($"{name} on ", StringComparison.Ordinal);
    }

    /// <summary>
    /// Get active (non-dismissed) issues (synchronous - may not include dismissed filter if not yet loaded)
    /// Prefer using GetActiveIssuesAsync() for reliable results.
    /// </summary>
    public List<AuditIssue> GetActiveIssues()
    {
        // Return cached data only - don't block on loading dismissed issues
        // If dismissed issues haven't loaded yet, returns all issues
        return LastAuditResultCached?.Issues.Where(i => !IsIssueDismissed(i)).ToList() ?? new();
    }

    /// <summary>
    /// Get active (non-dismissed) issues (async version)
    /// </summary>
    public async Task<List<AuditIssue>> GetActiveIssuesAsync()
    {
        await EnsureDismissedIssuesLoadedAsync();
        return LastAuditResultCached?.Issues.Where(i => !IsIssueDismissed(i)).ToList() ?? new();
    }

    /// <summary>
    /// Get dismissed issues from the current audit result
    /// </summary>
    public async Task<List<AuditIssue>> GetDismissedIssuesAsync()
    {
        await EnsureDismissedIssuesLoadedAsync();
        return LastAuditResultCached?.Issues.Where(i => IsIssueDismissed(i)).ToList() ?? new();
    }

    /// <summary>
    /// Restore a dismissed issue (removes from dismissed list)
    /// </summary>
    public async Task RestoreIssueAsync(AuditIssue issue)
    {
        // Every key that hides it: an older acknowledgement for another AP or band hides a named client too.
        var name = ClientName(issue);
        var keys = DismissedIssuesCache.Keys.Where(k => IsKeyOf(issue, k) || (name != null && KeyCoversClient(k, issue.Title, name))).ToList();
        foreach (var key in keys)
            await RestoreKeyAsync(key);
    }

    private async Task RestoreKeyAsync(string key)
    {
        if (DismissedIssuesCache.TryRemove(key, out _))
        {
            try
            {
                await _auditRepository.DeleteDismissedIssueAsync(key);
                _logger.LogInformation("Restored issue: {Key}", key);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to remove dismissed issue from database: {Key}", key);
            }
        }
    }

    /// <summary>
    /// Get count of active critical issues
    /// </summary>
    public int ActiveCriticalCount =>
        GetActiveIssues().Count(i => i.Severity == AuditModels.AuditSeverity.Critical);

    /// <summary>
    /// Get count of active recommended issues
    /// </summary>
    public int ActiveRecommendedCount =>
        GetActiveIssues().Count(i => i.Severity == AuditModels.AuditSeverity.Recommended);

    /// <summary>
    /// Clear all dismissed issues (removes from database too)
    /// </summary>
    public async Task ClearDismissedIssuesAsync()
    {
        DismissedIssuesCache.Clear();
        try
        {
            await _auditRepository.ClearAllDismissedIssuesAsync();
            _logger.LogInformation("Cleared all dismissed issues from database");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to clear dismissed issues from database");
        }
    }

    /// <summary>
    /// Get current network purpose overrides from settings
    /// </summary>
    public async Task<Dictionary<string, string>> GetNetworkPurposeOverridesAsync()
    {
        try
        {
            var json = await _settingsRepository.GetSystemSettingAsync(AuditOptions.NetworkPurposeOverridesKey);
            if (!string.IsNullOrEmpty(json))
            {
                return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load network purpose overrides");
        }
        return new();
    }

    /// <summary>The VLANs excluded from each DNS check, as Settings - Security & Alerts saved them.</summary>
    public Task<DnsCheckExclusions> GetDnsCheckExclusionsAsync() =>
        DnsCheckExclusions.LoadAsync(key => _settingsRepository.GetSystemSettingAsync(key));

    /// <summary>Allow Guest / Hotspot Public DNS as Settings has it now, which can differ from what the last audit used.</summary>
    public async Task<bool> GetAllowGuestPublicDnsAsync() =>
        (await _settingsRepository.GetSystemSettingAsync(AuditOptions.AllowGuestPublicDnsKey))?.ToLower() == "true";

    /// <inheritdoc />
    public async Task SaveDnsCheckExclusionAsync(int vlanId, DnsCheck check, bool excluded, string? networkName = null)
    {
        if (!AuditSettingsValidation.TryParseVlanId(vlanId.ToString(), out _))
            throw new ArgumentOutOfRangeException(nameof(vlanId), "VLAN ID must be between 1 and 4094.");
        var key = DnsCheckExclusions.KeyOf(check);
        var current = await _settingsRepository.GetSystemSettingAsync(key);
        if (DnsCheckExclusions.Parse(current).Contains(vlanId) == excluded)
        {
            _auditContext?.SuppressNoChange();
            return;
        }
        await _settingsRepository.SaveSystemSettingAsync(key, DnsCheckExclusions.With(current, vlanId, excluded));
        _auditContext?.SetTarget(vlanId.ToString(), networkName is { Length: > 0 } ? $"{networkName} (VLAN {vlanId})" : $"VLAN {vlanId}");
        _auditContext?.SetDetails(new { vlan = vlanId, check = DnsCheckExclusions.LabelOf(check), excluded });
        _logger.LogInformation("DNS check exclusion: VLAN {VlanId} {Action} {Check}", vlanId, excluded ? "excluded from" : "checked for", check);
    }

    /// <summary>
    /// Save a network purpose override. If purpose is null or empty, removes the override for that network.
    /// </summary>
    public async Task SaveNetworkPurposeOverrideAsync(string networkId, string? purpose)
    {
        var overrides = await GetNetworkPurposeOverridesAsync();

        if (string.IsNullOrEmpty(purpose))
            overrides.Remove(networkId);
        else
            overrides[networkId] = purpose;

        var json = overrides.Count > 0
            ? JsonSerializer.Serialize(overrides)
            : null;

        await _settingsRepository.SaveSystemSettingAsync("audit:networkPurposeOverrides", json);
        _logger.LogInformation("Saved network purpose override: {NetworkId} = {Purpose}", networkId, purpose ?? "(removed)");
    }

    /// <summary>
    /// Load the most recent audit result from the database
    /// </summary>
    public async Task<AuditResult?> LoadLastAuditFromDatabaseAsync()
    {
        try
        {
            var latestAudit = await _auditRepository.GetLatestAuditResultAsync();

            if (latestAudit == null)
                return null;

            var result = ReadStoredAudit(latestAudit);

            // Cache it
            LastAuditResultCached = result;
            LastAuditTimeCached = latestAudit.AuditDate;

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error loading last audit from database");
            return null;
        }
    }

    /// <summary>The audits that can still be opened, newest first, the latest included.</summary>
    public Task<List<StoredAudit>> GetStoredAuditsAsync() => _auditRepository.GetStoredAuditsAsync();

    /// <summary>
    /// A stored audit with its issues split by today's acknowledgements, or null when its findings are gone.
    /// Never sets the cached last audit: the Dashboard and alerts would then report the old one as current.
    /// </summary>
    public async Task<(AuditResult Result, List<AuditIssue> Active, List<AuditIssue> Acknowledged)?> GetPastAuditAsync(int auditId)
    {
        var audit = await _auditRepository.GetAuditResultAsync(auditId);
        if (audit?.FindingsJson == null || audit.ReportDataJson == null) return null;

        await EnsureDismissedIssuesLoadedAsync();
        var result = ReadStoredAudit(audit);
        var acknowledged = result.Issues.ToLookup(IsIssueDismissed);
        return (result, acknowledged[false].ToList(), acknowledged[true].ToList());
    }

    /// <summary>The result a stored audit holds. Findings or report data that do not parse are left empty.</summary>
    private AuditResult ReadStoredAudit(StorageAuditResult audit)
    {
        // Parse the stored findings JSON
        var issues = new List<AuditIssue>();
        if (!string.IsNullOrEmpty(audit.FindingsJson))
        {
            try
            {
                issues = JsonSerializer.Deserialize<List<AuditIssue>>(audit.FindingsJson) ?? new List<AuditIssue>();
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Failed to parse audit findings JSON");
            }
        }

        var result = new AuditResult
        {
            Score = (int)audit.ComplianceScore,
            ScoreLabel = GetScoreLabel((int)audit.ComplianceScore),
            ScoreClass = GetScoreClass((int)audit.ComplianceScore),
            CriticalCount = audit.FailedChecks,
            WarningCount = audit.WarningChecks,
            InfoCount = audit.PassedChecks,
            Issues = issues,
            CompletedAt = audit.AuditDate
        };

        // Parse the stored report data JSON (for PDF generation)
        if (!string.IsNullOrEmpty(audit.ReportDataJson))
        {
            try
            {
                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                using var doc = JsonDocument.Parse(audit.ReportDataJson);
                var root = doc.RootElement;

                if (root.TryGetProperty("Statistics", out var statsEl) || root.TryGetProperty("statistics", out statsEl))
                {
                    result.Statistics = JsonSerializer.Deserialize<AuditStatistics>(statsEl.GetRawText(), options);
                }
                if (root.TryGetProperty("HardeningMeasures", out var hardeningEl) || root.TryGetProperty("hardeningMeasures", out hardeningEl))
                {
                    result.HardeningMeasures = JsonSerializer.Deserialize<List<string>>(hardeningEl.GetRawText(), options) ?? new();
                }
                if (root.TryGetProperty("Networks", out var networksEl) || root.TryGetProperty("networks", out networksEl))
                {
                    result.Networks = JsonSerializer.Deserialize<List<NetworkReference>>(networksEl.GetRawText(), options) ?? new();
                }
                if (root.TryGetProperty("Switches", out var switchesEl) || root.TryGetProperty("switches", out switchesEl))
                {
                    result.Switches = JsonSerializer.Deserialize<List<SwitchReference>>(switchesEl.GetRawText(), options) ?? new();
                }
                if (root.TryGetProperty("WirelessClients", out var wirelessEl) || root.TryGetProperty("wirelessClients", out wirelessEl))
                {
                    result.WirelessClients = JsonSerializer.Deserialize<List<WirelessClientReference>>(wirelessEl.GetRawText(), options) ?? new();
                }
                if (root.TryGetProperty("OfflineClients", out var offlineEl) || root.TryGetProperty("offlineClients", out offlineEl))
                {
                    result.OfflineClients = JsonSerializer.Deserialize<List<OfflineClientReference>>(offlineEl.GetRawText(), options) ?? new();
                }
                if (root.TryGetProperty("DnsSecurity", out var dnsEl) || root.TryGetProperty("dnsSecurity", out dnsEl))
                {
                    result.DnsSecurity = JsonSerializer.Deserialize<DnsSecurityReference>(dnsEl.GetRawText(), options);
                }
                _logger.LogInformation("Restored report data: {Networks} networks, {Switches} switches, {Wireless} wireless clients, DNS={HasDns}",
                    result.Networks.Count, result.Switches.Count, result.WirelessClients.Count, result.DnsSecurity != null);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Failed to parse audit report data JSON");
            }
        }

        return result;
    }

    /// <summary>
    /// Get audit summary for dashboard display
    /// </summary>
    public async Task<AuditSummary> GetAuditSummaryAsync()
    {
        // Try memory cache first (use active counts to exclude dismissed issues)
        var cachedResult = LastAuditResultCached;
        var cachedTime = LastAuditTimeCached;
        if (cachedResult != null && cachedTime != null)
        {
            var activeIssues = GetActiveIssues();
            return new AuditSummary
            {
                Score = cachedResult.Score,
                CriticalCount = activeIssues.Count(i => i.Severity == AuditModels.AuditSeverity.Critical),
                WarningCount = activeIssues.Count(i => i.Severity == AuditModels.AuditSeverity.Recommended),
                LastAuditTime = cachedTime.Value,
                RecentIssues = activeIssues.Take(5).ToList()
            };
        }

        // Try to load from database
        var dbResult = await LoadLastAuditFromDatabaseAsync();
        var lastAuditTime = LastAuditTimeCached;
        if (dbResult != null && lastAuditTime != null)
        {
            return new AuditSummary
            {
                Score = dbResult.Score,
                CriticalCount = dbResult.CriticalCount,
                WarningCount = dbResult.WarningCount,
                LastAuditTime = lastAuditTime.Value,
                RecentIssues = dbResult.Issues.Take(5).ToList()
            };
        }

        // No audit data available
        return new AuditSummary
        {
            Score = 0,
            CriticalCount = 0,
            WarningCount = 0,
            LastAuditTime = null,
            RecentIssues = new List<AuditIssue>()
        };
    }

    /// <summary>Stores the audit. Returns its ID, or null when it could not be stored.</summary>
    private async Task<int?> PersistAuditResultAsync(AuditResult result, bool isScheduled = false)
    {
        try
        {
            // Serialize the full report data for PDF generation after page reload
            var reportData = new
            {
                Statistics = result.Statistics,
                HardeningMeasures = result.HardeningMeasures,
                Networks = result.Networks,
                Switches = result.Switches,
                WirelessClients = result.WirelessClients,
                OfflineClients = result.OfflineClients,
                DnsSecurity = result.DnsSecurity
            };
            var reportDataJson = JsonSerializer.Serialize(reportData);

            var storageResult = new StorageAuditResult
            {
                DeviceId = "network-audit",
                DeviceName = "Network Security Audit",
                AuditDate = result.CompletedAt,
                TotalChecks = result.CriticalCount + result.WarningCount + result.InfoCount,
                PassedChecks = result.InfoCount,
                FailedChecks = result.CriticalCount,
                WarningChecks = result.WarningCount,
                ComplianceScore = result.Score,
                FindingsJson = JsonSerializer.Serialize(result.Issues),
                ReportDataJson = reportDataJson,
                AuditVersion = "1.0",
                IsScheduled = isScheduled,
                CreatedAt = DateTime.UtcNow
            };

            var auditId = await _auditRepository.SaveAuditResultAsync(storageResult);
            LastAuditId = auditId;

            _logger.LogInformation("Persisted audit result to database with ID {AuditId}, {IssueCount} issues, {ReportSize} bytes report data",
                auditId, result.Issues.Count, reportDataJson.Length);

            // Generate and save PDF for direct download (avoids JS interop issues on mobile)
            try
            {
                var threatSummary = await BuildThreatSummaryAsync();
                var pdfReportData = BuildReportData(result, threatSummary: threatSummary, timeZone: await ReportTimeZoneAsync());
                await _pdfStorageService.SavePdfAsync(auditId, pdfReportData);
            }
            catch (Exception pdfEx)
            {
                _logger.LogError(pdfEx, "Failed to generate PDF for audit {AuditId}", auditId);
                // Don't fail the whole persist operation if PDF generation fails
            }
            return auditId;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to persist audit result to database");
            return null;
        }
    }

    private async Task TrimOldAuditsAsync()
    {
        try
        {
            var days = AuditSettingsValidation.ReportRetentionDays(
                await _settingsRepository.GetSystemSettingAsync(AuditSettingsValidation.ReportRetentionDaysKey));
            var keptIds = await _auditRepository.TrimOldAuditsAsync(DateTime.UtcNow.AddDays(-days));
            _pdfStorageService.CleanupOldPdfs(keptIds);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to trim old audit reports");
        }
    }

    /// <param name="auditId">The stored audit these alerts open; null opens the latest.</param>
    /// <param name="alertedKeys">Findings a Change Control alert already reported; left out of these alerts.</param>
    /// <param name="incidentKey">The change's incident, which these alerts join. What they add beyond the change alert is
    /// delivered (<see cref="AlertEvent.AlwaysDeliver"/>); the completed event is recorded there without a delivery of its own.</param>
    internal async Task PublishAuditAlertsAsync(AuditResult result, int? auditId, bool isScheduled = false, IReadOnlySet<string>? alertedKeys = null,
        string? incidentKey = null)
    {
        if (_alertEventBus == null) return;

        try
        {
            // Filter out dismissed issues so we only alert on active findings
            await EnsureDismissedIssuesLoadedAsync();
            var activeIssues = result.Issues.Where(i => !IsIssueDismissed(i)).ToList();
            var addsToChange = incidentKey != null;
            var auditUrl = AuditUrl(auditId);
            // Exclude system-level issues (e.g., fingerprint DB unavailable) from severity counts
            // so they don't inflate audit.completed severity or trigger critical_findings alerts
            var activeCritical = activeIssues.Count(i => i.Severity == Audit.Models.AuditSeverity.Critical && i.Category != "System");
            var activeWarning = activeIssues.Count(i => i.Severity == Audit.Models.AuditSeverity.Recommended);

            // Publish completed event
            await _alertEventBus.PublishAsync(new AlertEvent
            {
                EventType = "audit.completed",
                SiteSlug = _siteContext.IsDefault ? null : _siteContext.Slug,
                Severity = activeCritical > 0 ? AlertSeverity.Error : AlertSeverity.Info,
                Source = "audit",
                Title = $"Security audit completed - Score: {result.Score}",
                Message = $"{activeCritical} critical, {activeWarning} recommended findings",
                MetricValue = result.Score,
                SourceUrl = auditUrl,
                Context = new Dictionary<string, string>
                {
                    ["criticalCount"] = activeCritical.ToString(),
                    ["warningCount"] = activeWarning.ToString()
                },
                CorrelationKey = incidentKey
            });

            // Check for score drop vs previous audit
            try
            {
                var history = await _auditRepository.GetAuditHistoryAsync(limit: 2);

                // A scheduled run tells you about findings the previous audit didn't have, only when the count rose
                if (isScheduled && history.Count > 1)
                {
                    try
                    {
                        await PublishNewFindingAlertsAsync(result, history[1], auditUrl);
                    }
                    catch (Exception newFindingsEx)
                    {
                        _logger.LogWarning(newFindingsEx, "Failed to check audit for new findings");
                    }
                }

                var previousScore = history.Count > 1 ? (int)history[1].ComplianceScore : (int?)null;
                if (previousScore.HasValue && result.Score < previousScore.Value
                    && !OnlyAlertedAreNew(activeIssues, history[1].FindingsJson, alertedKeys))
                {
                    var drop = previousScore.Value - result.Score;
                    var dropPercent = previousScore.Value > 0
                        ? (double)drop / previousScore.Value * 100 : 0;

                    await _alertEventBus.PublishAsync(new AlertEvent
                    {
                        EventType = "audit.score_dropped",
                        SiteSlug = _siteContext.IsDefault ? null : _siteContext.Slug,
                        Severity = dropPercent >= 25 ? AlertSeverity.Critical : AlertSeverity.Warning,
                        Source = "audit",
                        Title = $"Audit score dropped {drop} points ({previousScore.Value} → {result.Score})",
                        Message = $"Security audit score decreased from {previousScore.Value} to {result.Score}",
                        MetricValue = result.Score,
                        ThresholdValue = previousScore.Value,
                        SourceUrl = auditUrl,
                        Context = new Dictionary<string, string>
                        {
                            ["previousScore"] = previousScore.Value.ToString(),
                            ["currentScore"] = result.Score.ToString(),
                            ["drop"] = drop.ToString(),
                            ["drop_percent"] = dropPercent.ToString("F0")
                        },
                        CorrelationKey = incidentKey,
                        AlwaysDeliver = addsToChange
                    });
                }
            }
            catch (Exception scoreEx)
            {
                _logger.LogDebug(scoreEx, "Failed to check audit score drop");
            }

            // Publish if active (non-dismissed) critical findings exist that a change alert has not already reported
            var alertableCritical = AlertableCriticals(activeIssues, alertedKeys);
            if (alertableCritical.Count > 0)
            {
                await _alertEventBus.PublishAsync(new AlertEvent
                {
                    EventType = "audit.critical_findings",
                    SiteSlug = _siteContext.IsDefault ? null : _siteContext.Slug,
                    Severity = AlertSeverity.Critical,
                    Source = "audit",
                    Title = $"{alertableCritical.Count} critical security findings detected",
                    Message = string.Join("; ", alertableCritical.Take(5).Select(i => i.Title)),
                    MetricValue = alertableCritical.Count,
                    SourceUrl = auditUrl,
                    Context = new Dictionary<string, string>
                    {
                        ["score"] = result.Score.ToString()
                    },
                    CorrelationKey = incidentKey,
                    AlwaysDeliver = addsToChange
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to publish audit alert events");
        }
    }

    private static string AuditUrl(int? auditId) => auditId is { } id ? ChangeControl.StoredAuditFinder.Url(id) : "/audit";

    /// <summary>Active critical findings, System ones aside, that no change alert in <paramref name="alertedKeys"/> reported.</summary>
    internal static List<AuditIssue> AlertableCriticals(IEnumerable<AuditIssue> activeIssues, IReadOnlySet<string>? alertedKeys) =>
        activeIssues
            .Where(i => i.Severity == Audit.Models.AuditSeverity.Critical && i.Category != "System"
                        && alertedKeys?.Contains(ChangeControl.ImpactAnalyzer.IssueKey(i)) != true)
            .ToList();

    /// <summary>
    /// True when a change alert already reported every active finding the previous audit lacked, so a score drop says
    /// nothing new. False with no alerted findings or no previous findings: the drop then alerts as usual.
    /// </summary>
    internal static bool OnlyAlertedAreNew(List<AuditIssue> activeIssues, string? previousFindingsJson, IReadOnlySet<string>? alertedKeys)
    {
        if (alertedKeys is not { Count: > 0 } || string.IsNullOrEmpty(previousFindingsJson))
            return false;
        var previousKeys = (JsonSerializer.Deserialize<List<AuditIssue>>(
                previousFindingsJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [])
            .Select(ChangeControl.ImpactAnalyzer.IssueKey)
            .ToHashSet(StringComparer.Ordinal);
        return activeIssues.Select(ChangeControl.ImpactAnalyzer.IssueKey)
            .All(k => previousKeys.Contains(k) || alertedKeys.Contains(k));
    }

    /// <summary>
    /// Publish audit.new_info_findings (Info) and audit.new_recommendations (Warning) when a scheduled run
    /// has more active findings at that severity than the audit before it.
    /// </summary>
    private async Task PublishNewFindingAlertsAsync(AuditResult result, StorageAuditResult previousAudit, string auditUrl)
    {
        if (_alertEventBus == null || string.IsNullOrEmpty(previousAudit.FindingsJson))
            return;

        var previousIssues = JsonSerializer.Deserialize<List<AuditIssue>>(
            previousAudit.FindingsJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();

        foreach (var (severity, eventType, alertSeverity, singular, plural) in new[]
        {
            (AuditModels.AuditSeverity.Recommended, "audit.new_recommendations", AlertSeverity.Warning, "recommendation", "recommendations"),
            (AuditModels.AuditSeverity.Informational, "audit.new_info_findings", AlertSeverity.Info, "Info finding", "Info findings")
        })
        {
            var delta = AuditFindingDelta.Compare(previousIssues, result.Issues, severity, IsIssueDismissed);
            if (!delta.Increased)
                continue;

            await _alertEventBus.PublishAsync(new AlertEvent
            {
                EventType = eventType,
                SiteSlug = _siteContext.IsDefault ? null : _siteContext.Slug,
                Severity = alertSeverity,
                Source = "audit",
                Title = AuditFindingDelta.BuildTitle(singular, plural, delta),
                Message = AuditFindingDelta.BuildMessage(delta),
                MetricValue = delta.CurrentCount,
                ThresholdValue = delta.PreviousCount,
                SourceUrl = auditUrl,
                Context = new Dictionary<string, string>
                {
                    ["previousCount"] = delta.PreviousCount.ToString(),
                    ["currentCount"] = delta.CurrentCount.ToString(),
                    ["added"] = delta.Added.ToString()
                }
            });
        }
    }

    /// <summary>
    /// Builds a ReportData object from an AuditResult for PDF generation.
    /// Derives client name from gateway device name if not explicitly provided.
    /// </summary>
    public async Task<Reports.ThreatSummaryData?> BuildThreatSummaryAsync(
        int topSourcesLimit = Reports.ThreatSummaryData.DefaultTopSourcesRows,
        int categorySubTableLimit = Reports.ThreatSummaryData.DefaultCategoryRows,
        DateTime? asOf = null)
    {
        if (_threatRepository == null) return null;

        try
        {
            // An older audit's report covers the 30 days before that audit, never the 30 days before its download.
            var now = asOf ?? DateTime.UtcNow;
            var thirtyDaysAgo = now.AddDays(-30);

            topSourcesLimit = Math.Clamp(topSourcesLimit, 1, Reports.ThreatSummaryData.MaxRows);
            categorySubTableLimit = Math.Clamp(categorySubTableLimit, 1, Reports.ThreatSummaryData.MaxRows);
            var categoryQueryLimit = categorySubTableLimit * 2;

            // Apply enabled noise filters so the audit report matches what the user
            // sees on the threat dashboard. Without this, the audit always sees raw
            // events including infrastructure self-scans and trusted-user noise.
            var allFilters = await _threatRepository.GetNoiseFiltersAsync();
            var enabledFilters = allFilters.Where(f => f.Enabled).ToList();
            _threatRepository.SetNoiseFilters(enabledFilters);

            var summary = await _threatRepository.GetThreatSummaryAsync(thirtyDaysAgo, now);
            if (summary.TotalEvents == 0) return null;

            var topSources = await _threatRepository.GetTopSourcesAsync(thirtyDaysAgo, now, topSourcesLimit);
            var killChain = await _threatRepository.GetKillChainDistributionAsync(thirtyDaysAgo, now);

            // Categorized sub-tables: events matching Infrastructure / TrustedUser
            // filters are excluded from TopSources above but surfaced here so the
            // user can see what was suppressed and why.
            var infraSources = enabledFilters.Any(f => f.Category == ThreatFilterCategory.Infrastructure && f.SourceIp != null)
                ? await _threatRepository.GetSourcesByCategoryAsync(thirtyDaysAgo, now, ThreatFilterCategory.Infrastructure, categoryQueryLimit)
                : new List<NetworkOptimizer.Threats.Interfaces.SourceIpSummary>();

            var trustedSources = enabledFilters.Any(f => f.Category == ThreatFilterCategory.TrustedUser && f.SourceIp != null)
                ? await _threatRepository.GetSourcesByCategoryAsync(thirtyDaysAgo, now, ThreatFilterCategory.TrustedUser, categoryQueryLimit)
                : new List<NetworkOptimizer.Threats.Interfaces.SourceIpSummary>();

            var suppressedEventCount = infraSources.Sum(s => s.EventCount) + trustedSources.Sum(s => s.EventCount);

            return new Reports.ThreatSummaryData
            {
                TotalEvents = summary.TotalEvents,
                TotalBlocked = summary.BlockedCount,
                TotalDetected = summary.DetectedCount,
                UniqueSourceIps = summary.UniqueSourceIps,
                TimeRange = "Last 30 days",
                ByKillChain = killChain.ToDictionary(k => k.Key.ToDisplayString(), k => k.Value),
                TopSources = topSources.Select(s => new Reports.ThreatSourceEntry
                {
                    Ip = s.SourceIp,
                    CountryCode = s.CountryCode,
                    AsnOrg = s.AsnOrg,
                    EventCount = s.EventCount
                }).ToList(),
                InfrastructureSources = infraSources.Take(categorySubTableLimit).Select(s => new Reports.ThreatSourceEntry
                {
                    Ip = s.SourceIp,
                    CountryCode = s.CountryCode,
                    AsnOrg = s.AsnOrg,
                    EventCount = s.EventCount,
                    Label = s.Label
                }).ToList(),
                TrustedUserSources = trustedSources.Take(categorySubTableLimit).Select(s => new Reports.ThreatSourceEntry
                {
                    Ip = s.SourceIp,
                    CountryCode = s.CountryCode,
                    AsnOrg = s.AsnOrg,
                    EventCount = s.EventCount,
                    Label = s.Label
                }).ToList(),
                SuppressedEventCount = suppressedEventCount
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to build threat summary for report");
            return null;
        }
    }

    /// <summary>
    /// The clock a stored report is written on. It is generated with no one viewing it and
    /// downloaded later by anyone, so it takes the notification clock, not a viewer's.
    /// </summary>
    private async Task<TimeZoneInfo> ReportTimeZoneAsync() =>
        _timeZones == null ? TimeZoneInfo.Local : await _timeZones.ResolveAsync(_siteContext.Slug);

    /// <param name="timeZone">The clock the generated time is printed on, labeled; UTC with no label when null.</param>
    public Reports.ReportData BuildReportData(AuditResult result, string? clientName = null, Reports.ThreatSummaryData? threatSummary = null,
        TimeZoneInfo? timeZone = null)
    {
        // Derive client name from gateway device if not provided
        if (string.IsNullOrEmpty(clientName))
        {
            var gateway = result.Switches.FirstOrDefault(s => s.IsGateway);
            clientName = gateway != null
                ? DisplayFormatters.ExtractNetworkName(gateway.Name)
                : "Client";
        }

        return new Reports.ReportData
        {
            ThreatSummary = threatSummary,
            ClientName = clientName,
            GeneratedAt = timeZone == null ? result.CompletedAt : DateTimeUtilities.ToZone(result.CompletedAt, timeZone),
            TimeZoneLabel = timeZone == null ? null : DateTimeUtilities.ZoneAbbreviation(timeZone, result.CompletedAt),

            // Security score
            SecurityScore = new Reports.SecurityScore
            {
                Rating = Reports.SecurityScore.CalculateRating(result.CriticalCount, result.WarningCount),
                CriticalIssueCount = result.CriticalCount,
                WarningCount = result.WarningCount,
                TotalPorts = result.Statistics?.TotalPorts ?? 0,
                DisabledPorts = result.Statistics?.DisabledPorts ?? 0,
                MacRestrictedPorts = result.Statistics?.MacRestrictedPorts ?? 0,
                UnprotectedActivePorts = result.Statistics?.ActivePorts ?? 0
            },

            // Networks
            Networks = result.Networks.Select(n => new Reports.NetworkInfo
            {
                NetworkId = n.Id,
                Name = n.Name,
                VlanId = n.VlanId,
                Subnet = n.Subnet ?? "",
                Purpose = n.Purpose,
                Type = Reports.NetworkInfo.ParsePurpose(n.Purpose)
            }).ToList(),

            // Switches
            Switches = result.Switches.Select(s => new Reports.SwitchDetail
            {
                Name = s.Name,
                Mac = s.Mac ?? "",
                Model = s.Model ?? "",
                ModelName = s.ModelName ?? "",
                DeviceType = s.DeviceType ?? "",
                IpAddress = "", // Not available in SwitchReference
                IsGateway = s.IsGateway,
                MaxCustomMacAcls = s.MaxCustomMacAcls,
                Ports = s.Ports.Select(p => new Reports.PortDetail
                {
                    PortIndex = p.PortIndex,
                    Name = p.Name,
                    IsUp = p.IsUp,
                    Speed = p.Speed,
                    Forward = p.Forward,
                    IsUplink = p.IsUplink,
                    NativeNetwork = p.NativeNetwork,
                    NativeVlan = p.NativeVlan,
                    ExcludedNetworks = p.ExcludedNetworks.ToList(),
                    PoeEnabled = p.PoeEnabled,
                    PoePower = p.PoePower,
                    PoeMode = p.PoeMode ?? "",
                    PortSecurityEnabled = p.PortSecurityEnabled,
                    PortSecurityMacs = p.PortSecurityMacs.ToList(),
                    LockedToDeviceMac = p.LockedToDeviceMac,
                    Isolation = p.Isolation,
                    ConnectedDeviceType = p.ConnectedDeviceType,
                    Dot1xCtrl = p.Dot1xCtrl
                }).ToList()
            }).ToList(),

            // Critical issues
            CriticalIssues = result.Issues
                .Where(i => i.Severity == AuditModels.AuditSeverity.Critical)
                .Select(i => MapAuditIssueToReport(i, Reports.IssueSeverity.Critical))
                .ToList(),

            // Recommended improvements
            RecommendedImprovements = result.Issues
                .Where(i => i.Severity == AuditModels.AuditSeverity.Recommended)
                .Select(i => MapAuditIssueToReport(i, Reports.IssueSeverity.Warning))
                .ToList(),

            // Hardening notes
            HardeningNotes = result.HardeningMeasures.ToList(),

            // DNS Security
            DnsSecurity = result.DnsSecurity != null ? new Reports.DnsSecuritySummary
            {
                DohEnabled = result.DnsSecurity.DohEnabled,
                DohState = result.DnsSecurity.DohState,
                DohProviders = result.DnsSecurity.DohProviders.ToList(),
                DohConfigNames = result.DnsSecurity.DohConfigNames.ToList(),
                DnsLeakProtection = result.DnsSecurity.DnsLeakProtection,
                HasDns53BlockRule = result.DnsSecurity.HasDns53BlockRule,
                Dns53ProvidesFullCoverage = result.DnsSecurity.Dns53ProvidesFullCoverage,
                DnatProvidesFullCoverage = result.DnsSecurity.DnatProvidesFullCoverage,
                DotBlocked = result.DnsSecurity.DotBlocked,
                DotProvidesFullCoverage = result.DnsSecurity.DotProvidesFullCoverage,
                DoqBlocked = result.DnsSecurity.DoqBlocked,
                DoqProvidesFullCoverage = result.DnsSecurity.DoqProvidesFullCoverage,
                DohBypassBlocked = result.DnsSecurity.DohBypassBlocked,
                DohProvidesFullCoverage = result.DnsSecurity.DohProvidesFullCoverage,
                DohGap = result.DnsSecurity.DohGap,
                DnsLeakPartial = result.DnsSecurity.DnsLeakPartial,
                FullyProtected = result.DnsSecurity.FullyProtected,
                WanDnsServers = result.DnsSecurity.WanDnsServers.ToList(),
                WanDnsPtrResults = result.DnsSecurity.WanDnsPtrResults.ToList(),
                WanDnsMatchesDoH = result.DnsSecurity.WanDnsMatchesDoH,
                WanDnsOrderCorrect = result.DnsSecurity.WanDnsOrderCorrect,
                WanDnsProvider = result.DnsSecurity.WanDnsProvider,
                ExpectedDnsProvider = result.DnsSecurity.ExpectedDnsProvider,
                MismatchedDnsServers = result.DnsSecurity.MismatchedDnsServers.ToList(),
                MatchedDnsServers = result.DnsSecurity.MatchedDnsServers.ToList(),
                InterfacesWithMismatch = result.DnsSecurity.InterfacesWithMismatch.ToList(),
                InterfacesWithoutDns = result.DnsSecurity.InterfacesWithoutDns.ToList(),
                DeviceDnsPointsToGateway = result.DnsSecurity.DeviceDnsPointsToGateway,
                TotalDevicesChecked = result.DnsSecurity.TotalDevicesChecked,
                DevicesWithCorrectDns = result.DnsSecurity.DevicesWithCorrectDns,
                DhcpDeviceCount = result.DnsSecurity.DhcpDeviceCount,
                HasThirdPartyDns = result.DnsSecurity.HasThirdPartyDns,
                IsPiholeDetected = result.DnsSecurity.IsPiholeDetected,
                ThirdPartyDnsProviderName = result.DnsSecurity.ThirdPartyDnsProviderName,
                ThirdPartyNetworks = result.DnsSecurity.ThirdPartyNetworks
                    .Select(n => new Reports.ThirdPartyDnsNetworkInfo
                    {
                        NetworkName = n.NetworkName,
                        VlanId = n.VlanId,
                        DnsServerIp = n.DnsServerIp,
                        DnsProviderName = n.DnsProviderName
                    })
                    .ToList()
            } : null,

            // Access Points with wireless clients
            AccessPoints = result.WirelessClients
                .GroupBy(wc => wc.AccessPointMac ?? "unknown")
                .Select(g =>
                {
                    var firstClient = g.First();
                    return new Reports.AccessPointDetail
                    {
                        Name = firstClient.AccessPointName ?? "Unknown AP",
                        Mac = g.Key,
                        Model = firstClient.AccessPointModel ?? string.Empty,
                        ModelName = firstClient.AccessPointModelName ?? string.Empty,
                        Clients = g.Select(wc =>
                        {
                            var clientIssue = result.Issues.FirstOrDefault(i => i.IsWireless && i.ClientMac == wc.Mac);
                            return new Reports.WirelessClientDetail
                            {
                                DisplayName = wc.DisplayName,
                                Mac = wc.Mac,
                                Network = wc.NetworkName,
                                VlanId = wc.VlanId,
                                DeviceCategory = wc.DeviceCategory,
                                VendorName = wc.VendorName,
                                DetectionConfidence = wc.DetectionConfidence,
                                IsIoT = wc.IsIoT,
                                IsCamera = wc.IsCamera,
                                HasIssue = clientIssue != null,
                                IssueTitle = clientIssue?.Title,
                                IssueMessage = clientIssue?.Description
                            };
                        }).ToList()
                    };
                })
                .OrderBy(ap => ap.Name)
                .ToList(),

            // Offline clients
            OfflineClients = result.OfflineClients
                .Select(oc =>
                {
                    var clientIssue = result.Issues.FirstOrDefault(i => i.IsWireless && i.ClientMac == oc.Mac);
                    return new Reports.OfflineClientDetail
                    {
                        DisplayName = oc.DisplayName,
                        Mac = oc.Mac ?? "",
                        Network = oc.LastNetwork?.Name,
                        VlanId = oc.LastNetwork?.VlanId,
                        DeviceCategory = oc.Detection.CategoryName,
                        LastUplinkName = oc.LastUplinkName,
                        LastSeenDisplay = oc.LastSeenDisplay,
                        IsRecentlyActive = oc.IsRecentlyActive,
                        IsIoT = oc.Detection.Category.IsIoT(),
                        IsCamera = oc.Detection.Category.IsSurveillance(),
                        HasIssue = clientIssue != null,
                        IssueTitle = clientIssue?.Title,
                        IssueSeverity = clientIssue?.Severity.ToString()
                    };
                })
                .ToList()
        };
    }

    private static Reports.AuditIssue MapAuditIssueToReport(AuditIssue issue, Reports.IssueSeverity severity)
    {
        // Extract device name from "ClientName on SwitchName" format
        string deviceName;
        if (issue.DeviceName?.Contains(" on ") == true)
            deviceName = issue.DeviceName.Split(" on ")[0];
        else
            deviceName = issue.DeviceName ?? "";

        return new Reports.AuditIssue
        {
            Severity = severity,
            SwitchName = deviceName,
            SwitchMac = issue.DeviceMac,
            PortIndex = int.TryParse(issue.Port, out var p) ? p : null,
            PortId = int.TryParse(issue.Port, out _) ? null : issue.Port,
            PortName = issue.PortName ?? "",
            CurrentNetwork = issue.CurrentNetwork ?? "",
            CurrentVlan = issue.CurrentVlan,
            Message = issue.Description,
            RecommendedAction = issue.Recommendation,
            IsWireless = issue.IsWireless,
            ClientName = issue.ClientName,
            ClientMac = issue.ClientMac,
            AccessPoint = issue.AccessPoint,
            WifiBand = issue.WifiBand
        };
    }

    /// <summary>
    /// Gets the PDF bytes for a specific audit by ID.
    /// If PDF doesn't exist but audit data does, regenerates the PDF on-demand.
    /// </summary>
    /// <param name="viewerZone">The downloader's clock; null keeps the stored copy's.</param>
    public async Task<(byte[]? PdfBytes, string? FileName)> GetAuditPdfAsync(int auditId, ThreatReportRows? rows = null,
        TimeZoneInfo? viewerZone = null)
    {
        var audit = await _auditRepository.GetAuditResultAsync(auditId);
        if (audit == null)
        {
            _logger.LogWarning("Audit {AuditId} not found", auditId);
            return (null, null);
        }
        return await GetPdfForAuditAsync(audit, rows, viewerZone);
    }

    /// <summary>
    /// Gets the PDF bytes for the most recent audit.
    /// If PDF doesn't exist but audit data does, regenerates the PDF on-demand.
    /// </summary>
    /// <param name="viewerZone">The downloader's clock; null keeps the stored copy's.</param>
    public async Task<(byte[]? PdfBytes, string? FileName)> GetLatestAuditPdfAsync(ThreatReportRows? rows = null,
        TimeZoneInfo? viewerZone = null)
    {
        var audit = await _auditRepository.GetLatestAuditResultAsync();
        if (audit == null)
        {
            _logger.LogWarning("No audit results found");
            return (null, null);
        }
        return await GetPdfForAuditAsync(audit, rows, viewerZone);
    }

    /// <summary>
    /// Common logic for retrieving or regenerating a PDF for an audit.
    /// Non-default row counts always regenerate, and that copy is not stored. So does a downloader
    /// whose clock reads the audit time differently from the stored copy's (the notification clock).
    /// </summary>
    private async Task<(byte[]? PdfBytes, string? FileName)> GetPdfForAuditAsync(StorageAuditResult audit, ThreatReportRows? rows,
        TimeZoneInfo? viewerZone)
    {
        rows ??= await GetConfiguredThreatReportRowsAsync();
        var storedZone = await ReportTimeZoneAsync();
        var zone = viewerZone ?? storedZone;
        byte[]? pdfBytes;
        if (rows is { IsDefault: false } || !SameClock(zone, storedZone, audit.AuditDate))
        {
            pdfBytes = await RegeneratePdfFromStoredDataAsync(audit, rows is { IsDefault: false } ? rows : null, save: false, zone);
        }
        else
        {
            pdfBytes = await _pdfStorageService.GetPdfAsync(audit.Id);
            if (pdfBytes == null)
            {
                _logger.LogInformation("PDF not found for audit {AuditId}, attempting to regenerate", audit.Id);
                pdfBytes = await RegeneratePdfFromStoredDataAsync(audit, null, save: true, storedZone);
            }
        }

        if (pdfBytes == null)
        {
            _logger.LogWarning("Could not get or regenerate PDF for audit {AuditId}", audit.Id);
            return (null, null);
        }

        var fileName = $"NetworkAudit_{audit.AuditDate:yyyyMMdd_HHmmss}.pdf";
        return (pdfBytes, fileName);
    }

    /// <summary>
    /// Threat table row counts saved in Settings - Security Audit, clamped to the allowed range.
    /// Unset or invalid values fall back to the defaults.
    /// </summary>
    private async Task<ThreatReportRows> GetConfiguredThreatReportRowsAsync() =>
        ThreatReportRows.FromSettings(
            await _settingsRepository.GetSystemSettingAsync(ThreatReportRows.TopSourcesSettingKey),
            await _settingsRepository.GetSystemSettingAsync(ThreatReportRows.CategoryRowsSettingKey));

    /// <summary>Whether two clocks print an instant the same way, so one zone's copy serves the other.</summary>
    private static bool SameClock(TimeZoneInfo a, TimeZoneInfo b, DateTime instant) =>
        DateTimeUtilities.ToZone(instant, a) == DateTimeUtilities.ToZone(instant, b)
        && DateTimeUtilities.ZoneAbbreviation(a, instant) == DateTimeUtilities.ZoneAbbreviation(b, instant);

    /// <summary>
    /// Regenerates a PDF from the stored audit data (ReportDataJson and FindingsJson).
    /// Saves the regenerated PDF for future use.
    /// </summary>
    /// <param name="timeZone">The clock the generated time is printed on.</param>
    private async Task<byte[]?> RegeneratePdfFromStoredDataAsync(StorageAuditResult audit, ThreatReportRows? rows, bool save,
        TimeZoneInfo timeZone)
    {
        if (string.IsNullOrEmpty(audit.ReportDataJson))
        {
            _logger.LogWarning("Cannot regenerate PDF for audit {AuditId}: no ReportDataJson stored", audit.Id);
            return null;
        }

        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

            // Reconstruct AuditResult from stored data
            var result = new AuditResult
            {
                Score = (int)audit.ComplianceScore,
                ScoreLabel = GetScoreLabel((int)audit.ComplianceScore),
                ScoreClass = GetScoreClass((int)audit.ComplianceScore),
                CriticalCount = audit.FailedChecks,
                WarningCount = audit.WarningChecks,
                InfoCount = audit.PassedChecks,
                CompletedAt = audit.AuditDate
            };

            // Parse issues from FindingsJson
            if (!string.IsNullOrEmpty(audit.FindingsJson))
            {
                result.Issues = JsonSerializer.Deserialize<List<AuditIssue>>(audit.FindingsJson, options) ?? new();
            }

            // Parse report data from ReportDataJson
            using var doc = JsonDocument.Parse(audit.ReportDataJson);
            var root = doc.RootElement;

            if (root.TryGetProperty("Statistics", out var statsEl) || root.TryGetProperty("statistics", out statsEl))
            {
                result.Statistics = JsonSerializer.Deserialize<AuditStatistics>(statsEl.GetRawText(), options);
            }

            if (root.TryGetProperty("HardeningMeasures", out var hardeningEl) || root.TryGetProperty("hardeningMeasures", out hardeningEl))
            {
                result.HardeningMeasures = JsonSerializer.Deserialize<List<string>>(hardeningEl.GetRawText(), options) ?? new();
            }

            if (root.TryGetProperty("Networks", out var networksEl) || root.TryGetProperty("networks", out networksEl))
            {
                result.Networks = JsonSerializer.Deserialize<List<NetworkReference>>(networksEl.GetRawText(), options) ?? new();
            }

            if (root.TryGetProperty("Switches", out var switchesEl) || root.TryGetProperty("switches", out switchesEl))
            {
                result.Switches = JsonSerializer.Deserialize<List<SwitchReference>>(switchesEl.GetRawText(), options) ?? new();
            }

            if (root.TryGetProperty("WirelessClients", out var wirelessEl) || root.TryGetProperty("wirelessClients", out wirelessEl))
            {
                result.WirelessClients = JsonSerializer.Deserialize<List<WirelessClientReference>>(wirelessEl.GetRawText(), options) ?? new();
            }

            if (root.TryGetProperty("OfflineClients", out var offlineEl) || root.TryGetProperty("offlineClients", out offlineEl))
            {
                result.OfflineClients = JsonSerializer.Deserialize<List<OfflineClientReference>>(offlineEl.GetRawText(), options) ?? new();
            }

            if (root.TryGetProperty("DnsSecurity", out var dnsEl) || root.TryGetProperty("dnsSecurity", out dnsEl))
            {
                result.DnsSecurity = JsonSerializer.Deserialize<DnsSecurityReference>(dnsEl.GetRawText(), options);
            }

            // Build ReportData and generate PDF
            var threatSummaryForPdf = rows == null
                ? await BuildThreatSummaryAsync(asOf: audit.AuditDate)
                : await BuildThreatSummaryAsync(rows.TopSources, rows.CategoryRows, audit.AuditDate);
            var reportData = BuildReportData(result, threatSummary: threatSummaryForPdf, timeZone: timeZone);
            var generator = new Reports.PdfReportGenerator();
            var pdfBytes = generator.GenerateReportBytes(reportData);

            if (save)
                await _pdfStorageService.SavePdfAsync(audit.Id, reportData);

            _logger.LogInformation("Regenerated and saved PDF for audit {AuditId}: {Size} bytes", audit.Id, pdfBytes.Length);
            return pdfBytes;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to regenerate PDF for audit {AuditId}", audit.Id);
            return null;
        }
    }

    private static string GetScoreLabel(int score) => score switch
    {
        >= 90 => "EXCELLENT",
        >= 75 => "GOOD",
        >= 60 => "FAIR",
        _ => "NEEDS ATTENTION"
    };

    internal static string GetScoreClass(int score) => score switch
    {
        >= 90 => "excellent",
        >= 75 => "good",
        >= 60 => "fair",
        _ => "poor"
    };

    public async Task<AuditResult> RunAuditAsync(AuditOptions options)
    {
        Licensing.LicenseGuard.EnsureOperational(_licenseState, _siteContext.Slug);
        IsRunning = true;
        try
        {
            return await RunAuditCoreAsync(options);
        }
        finally
        {
            IsRunning = false;
        }
    }

    private async Task<AuditResult> RunAuditCoreAsync(AuditOptions options)
    {
        _logger.LogInformation("Running security audit with options: {@Options}", options);

        // Invalidate device cache to ensure fresh data for audit
        _connectionService.InvalidateDeviceCache();

        if (!_connectionService.IsConnected || _connectionService.Client == null)
        {
            _logger.LogWarning("Cannot run audit: UniFi controller not connected");
            return new AuditResult
            {
                RunStatus = AuditRunStatus.ConsoleUnavailable,
                Score = 0,
                ScoreLabel = "UNAVAILABLE",
                ScoreClass = "poor",
                Issues = new List<AuditIssue>
                {
                    new AuditIssue
                    {
                        Severity = AuditModels.AuditSeverity.Critical,
                        Category = "Connection",
                        Title = "Controller Not Connected",
                        Description = "Cannot run security audit without an active connection to the UniFi controller.",
                        Recommendation = "Go to Settings and connect to your UniFi controller first."
                    }
                },
                CompletedAt = DateTime.UtcNow
            };
        }

        var auditClient = _connectionService.Client;

        try
        {
            // Load streaming device settings from database
            await LoadAuditSettingsAsync(options);

            if (options.NetworkPurposeOverrides is { Count: > 0 })
                _logger.LogDebug("Network purpose overrides loaded: {Overrides}", JsonSerializer.Serialize(options.NetworkPurposeOverrides));

            // Get raw device data from UniFi API
            var deviceDataJson = await _connectionService.Client.GetDevicesRawJsonAsync();

            if (string.IsNullOrEmpty(deviceDataJson))
            {
                throw new Exception("No device data returned from UniFi API");
            }

            // Fetch connected clients for enhanced device detection (fingerprint, MAC OUI)
            var clients = await _connectionService.Client.GetClientsAsync();
            _logger.LogInformation("Fetched {ClientCount} connected clients for device detection", clients?.Count ?? 0);

            // Fetch client history for offline device detection (30 days)
            List<NetworkOptimizer.UniFi.Models.UniFiClientDetailResponse>? clientHistory = null;
            try
            {
                clientHistory = await _connectionService.Client.GetClientHistoryAsync(withinHours: 720);
                _logger.LogInformation("Fetched {HistoryCount} historical clients for offline device detection", clientHistory?.Count ?? 0);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch client history for offline device detection");
            }

            // Get fingerprint database for device name lookups
            var fingerprintDb = await _fingerprintService.GetDatabaseAsync(_connectionService);

            // Fetch settings for DNS security analysis (DoH configuration)
            System.Text.Json.JsonElement? settingsData = null;
            try
            {
                var settingsDoc = await _connectionService.Client.GetSettingsRawAsync();
                if (settingsDoc != null)
                {
                    settingsData = settingsDoc.RootElement;
                    _logger.LogInformation("Fetched site settings for DNS security analysis");
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch site settings for DNS analysis");
            }

            var wlanConfigs = settingsData is { } settings &&
                NetworkOptimizer.UniFi.Helpers.GlobalSwitchSettings.FromSettingsJson(settings)?.DeviceIsolationNetworkIds is { Count: > 0 }
                ? await _connectionService.Client.GetWlanConfigurationsAsync()
                : null;

            JsonElement? switchAclRules = null;
            if (ChangeControl.ConfigCollections.Get("acl_rule") is { } aclCollection)
            {
                var (rules, error) = await new ChangeControl.ConfigSnapshotReader(_logger)
                    .ReadCollectionAsync(new ChangeControl.SiteConfigApi(_connectionService), aclCollection, CancellationToken.None);
                if (rules != null)
                    switchAclRules = JsonSerializer.SerializeToElement(rules);
                else
                    _logger.LogWarning("Custom switch ACL coverage unavailable: {Error}", error);
            }

            // Fetch firewall groups (port lists and IP lists) for flattening group references in rules
            List<NetworkOptimizer.UniFi.Models.UniFiFirewallGroup>? firewallGroups = null;
            try
            {
                firewallGroups = await _connectionService.Client.GetFirewallGroupsAsync();
                await _connectionService.Client.ResolveDynamicFirewallGroupsAsync(firewallGroups);
                if (firewallGroups.Count > 0)
                {
                    _logger.LogInformation("Fetched {Count} firewall groups for rule flattening", firewallGroups.Count);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch firewall groups");
            }

            // Fetch and parse firewall rules into normalized FirewallRule list
            // Try v2 API first (zone-based), fall back to v1 API (legacy ruleset-based) if unavailable
            List<Audit.Models.FirewallRule>? firewallRules = null;
            var usedLegacyApi = false;
            try
            {
                // Set firewall groups for port/IP group resolution during parsing
                _firewallParser.SetFirewallGroups(firewallGroups);

                // Try v2 firewall policies API first (zone-based, newer controllers)
                var policiesDoc = await _connectionService.Client.GetFirewallPoliciesRawAsync();
                var hasV2Data = policiesDoc != null && HasFirewallData(policiesDoc.RootElement);

                if (hasV2Data)
                {
                    firewallRules = _firewallParser.ExtractFirewallPolicies(policiesDoc!.RootElement);
                    _logger.LogInformation("Parsed {Count} firewall rules from v2 policies API", firewallRules.Count);
                }
                else
                {
                    // Fall back to v1 legacy API (ruleset-based, older controllers)
                    _logger.LogInformation("v2 firewall policies API returned no data, falling back to legacy API");
                    var legacyDoc = await _connectionService.Client.GetLegacyFirewallRulesRawAsync();

                    if (legacyDoc != null && legacyDoc.RootElement.TryGetProperty("data", out var legacyData))
                    {
                        firewallRules = new List<Audit.Models.FirewallRule>();
                        foreach (var rule in legacyData.EnumerateArray())
                        {
                            var parsed = _firewallParser.ParseFirewallRule(rule);
                            if (parsed != null)
                                firewallRules.Add(parsed);
                        }
                        usedLegacyApi = true;
                        _logger.LogInformation("Parsed {Count} firewall rules from legacy v1 API (ruleset-based)", firewallRules.Count);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch/parse firewall rules for DNS analysis");
            }

            if (usedLegacyApi)
            {
                _logger.LogDebug("Using legacy firewall rules with synthetic zone IDs for DNS security analysis");
            }

            // Fetch app-based rules from combined traffic API (legacy only)
            // On zone-based systems, app_ids are included in firewall-policies destination object.
            // On legacy systems, app-based rules are in a separate combined-traffic API.
            if (usedLegacyApi)
            {
                try
                {
                    var combinedDoc = await _connectionService.Client.GetCombinedTrafficFirewallRulesRawAsync();
                    if (combinedDoc != null)
                    {
                        var appRules = _firewallParser.ExtractCombinedTrafficRules(combinedDoc.RootElement);
                        if (appRules.Count > 0)
                        {
                            firewallRules ??= new List<Audit.Models.FirewallRule>();
                            firewallRules.AddRange(appRules);
                            _logger.LogInformation("Parsed {Count} app-based rules from combined traffic API", appRules.Count);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to fetch combined traffic firewall rules for app-based DNS analysis");
                }
            }

            // Fetch NAT rules for DNAT DNS detection
            System.Text.Json.JsonElement? natRulesData = null;
            try
            {
                var natDoc = await _connectionService.Client.GetNatRulesRawAsync();
                if (natDoc != null)
                {
                    natRulesData = natDoc.RootElement;
                    _logger.LogInformation("Fetched NAT rules for DNAT DNS analysis");
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch NAT rules for DNAT DNS analysis");
            }

            _logger.LogInformation("Running audit engine on device data ({Length} bytes)", deviceDataJson.Length);

            // Fetch UniFi Protect cameras for 100% confidence detection
            ProtectCameraCollection? protectCameras = null;
            try
            {
                protectCameras = await _connectionService.Client.GetProtectCamerasAsync();
                if (protectCameras.Count > 0)
                {
                    _logger.LogInformation("Fetched {Count} UniFi Protect cameras for priority detection", protectCameras.Count);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch UniFi Protect cameras (v2 API may not be available)");
            }

            // Fetch port profiles for resolving port configuration from profiles
            List<NetworkOptimizer.UniFi.Models.UniFiPortProfile>? portProfiles = null;
            try
            {
                portProfiles = await _connectionService.Client.GetPortProfilesAsync();
                if (portProfiles.Count > 0)
                {
                    _logger.LogInformation("Fetched {Count} port profiles for port configuration resolution", portProfiles.Count);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch port profiles");
            }

            // Clients this console's UniFi apps own. stat/sta also gives a separate console (a CloudKey) a
            // product_line, but UniFi Network refuses to lock a port to one; only v2's unifi_device tells them apart.
            List<string>? unifiDeviceClientMacs = null;
            try
            {
                var activeWithDevices = await _connectionService.Client.GetActiveClientsAsync(includeUnifiDevices: true);
                if (activeWithDevices.Count > 0)
                {
                    unifiDeviceClientMacs = activeWithDevices.Where(c => c.UnifiDevice).Select(c => c.Mac).ToList();
                    _logger.LogInformation("Found {Count} clients owned by this console's UniFi apps", unifiDeviceClientMacs.Count);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch UniFi device clients; client product lines decide instead");
            }

            // Fetch the UniFi Network application version for version-gated rules (Lock Port to UniFi Device)
            string? networkApplicationVersion = null;
            try
            {
                networkApplicationVersion = (await _connectionService.Client.GetSystemInfoAsync())?.Version;
                _logger.LogInformation("UniFi Network application version: {Version}", networkApplicationVersion ?? "(unknown)");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch UniFi Network application version");
            }

            // Fetch UPnP status and port forwarding rules for UPnP security analysis
            bool? upnpEnabled = null;
            List<NetworkOptimizer.UniFi.Models.UniFiPortForwardRule>? portForwardRules = null;
            try
            {
                upnpEnabled = await _connectionService.Client.GetUpnpEnabledAsync();
                portForwardRules = await _connectionService.Client.GetPortForwardRulesAsync();
                var upnpRuleCount = portForwardRules?.Count(r => r.IsUpnp == 1) ?? 0;
                _logger.LogInformation("Fetched UPnP status (Enabled={Enabled}) and {Count} port forwarding rules ({UpnpCount} UPnP)",
                    upnpEnabled, portForwardRules?.Count ?? 0, upnpRuleCount);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch UPnP status or port forwarding rules");
            }

            // Console accounts and API keys for the unused-credential checks. A connection that cannot read
            // them gets 401/403, and the check is skipped.
            List<NetworkOptimizer.UniFi.Models.UniFiOsUser>? consoleUsers = null;
            List<NetworkOptimizer.UniFi.Models.UniFiOsApiKey>? consoleApiKeys = null;
            try
            {
                consoleUsers = await _connectionService.Client.GetConsoleUsersAsync();
                consoleApiKeys = await _connectionService.Client.GetConsoleApiKeysAsync();
                _logger.LogInformation("Console access check: {Users} accounts, {Keys} API keys",
                    consoleUsers?.Count.ToString() ?? "no access to", consoleApiKeys?.Count.ToString() ?? "no access to");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch console accounts or API keys");
            }

            // Fetch network configs for External zone ID detection (used for firewall rule analysis)
            List<NetworkOptimizer.UniFi.Models.UniFiNetworkConfig>? networkConfigs = null;
            try
            {
                networkConfigs = await _connectionService.Client.GetNetworkConfigsAsync(useCache: false);
                if (networkConfigs.Count > 0)
                {
                    var wanCount = networkConfigs.Count(n => string.Equals(n.Purpose, "wan", StringComparison.OrdinalIgnoreCase));
                    _logger.LogInformation("Fetched {Count} network configs ({WanCount} WAN) for zone ID detection", networkConfigs.Count, wanCount);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch network configs for zone ID detection");
            }

            // Fetch firewall zones for zone validation and DMZ/Hotspot identification
            List<NetworkOptimizer.UniFi.Models.UniFiFirewallZone>? firewallZones = null;
            try
            {
                firewallZones = await _connectionService.Client.GetFirewallZonesAsync();
                if (firewallZones.Count > 0)
                {
                    _logger.LogInformation("Fetched {Count} firewall zones for zone validation", firewallZones.Count);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch firewall zones for zone validation");
            }

            // Port Automations (Network 11.1+): which port profiles a vendor or MAC OUI can claim.
            List<NetworkOptimizer.UniFi.Models.UniFiPortAutomation>? portAutomations = null;
            try
            {
                portAutomations = await _connectionService.Client.GetPortAutomationsAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch Port Automations");
            }

            // Policy-Based Routes, for the VPN Kill Switch check. Empty when they cannot be read.
            List<NetworkOptimizer.UniFi.Models.UniFiTrafficRouteResponse>? trafficRoutes = null;
            try
            {
                trafficRoutes = await _connectionService.Client.GetTrafficRoutesAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch Policy-Based Routes");
            }
            // Empty when they cannot be read; the guest Wi-Fi check is then skipped.
            var wlans = await _connectionService.Client.GetWlanConfigurationsAsync();
            var liveWanGroups = await LiveWanGroupsAsync();
            var (modemAddresses, managementHosts) = await MonitoredEquipmentAsync();
            modemAddresses = await WithFoundModemsAsync(modemAddresses, managementHosts, networkConfigs, trafficRoutes, deviceDataJson);

            // The gateway's own firewall, to check it enforces what UniFi Network says. Skipped without gateway SSH.
            Audit.Models.GatewayFirewallSnapshot? gatewayFirewall = null;
            List<Audit.Models.GatewayWanPath>? gatewayWans = null;
            if (_gatewaySsh != null)
            {
                try
                {
                    var reader = new Ssh.GatewayFirewallReader(_gatewaySsh, _logger);
                    gatewayFirewall = await reader.ReadAsync();
                    if (gatewayFirewall != null)
                        gatewayWans = await GatewayWanPathsAsync(networkConfigs);
                    gatewayFirewall = await RecheckSuricataAsync(reader, gatewayFirewall, settingsData);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to read the gateway's firewall; the gateway firewall check is skipped");
                }
            }

            // A read on a dropped connection either throws (logged and skipped above) or comes back empty.
            // Scoring either one reports the missing firewall policies and port profiles as findings.
            if (ConsoleConnectionLost(_connectionService.IsConnected, _connectionService.Client, auditClient))
            {
                _logger.LogWarning("Lost the UniFi Console connection while the audit read its configuration; nothing was saved");
                return ConsoleConnectionLostResult();
            }

            // Convert options to allowance settings for the audit engine
            var allowanceSettings = new Audit.Models.DeviceAllowanceSettings
            {
                AllowAppleStreamingOnMainNetwork = options.AllowAppleStreamingOnMainNetwork,
                AllowAllStreamingOnMainNetwork = options.AllowAllStreamingOnMainNetwork,
                AllowNameBrandTVsOnMainNetwork = options.AllowNameBrandTVsOnMainNetwork,
                AllowAllTVsOnMainNetwork = options.AllowAllTVsOnMainNetwork,
                AllowMediaPlayersOnMainNetwork = options.AllowMediaPlayersOnMainNetwork,
                AllowPrintersOnMainNetwork = options.AllowPrintersOnMainNetwork,
                CloudSecurityVendors = options.CloudSecurityVendors
            };

            // Configure unused port detection thresholds
            UnusedPortRule.SetThresholds(options.UnusedPortInactivityDays, options.NamedPortInactivityDays);

            // Populate threat context for threat-informed scoring (if threat data available)
            ConfigAuditEngine.ThreatContext? threatContext = null;
            if (_threatRepository != null)
            {
                try
                {
                    var thirtyDaysAgo = DateTime.UtcNow.AddDays(-30);
                    var threatCounts = await _threatRepository.GetThreatCountsByPortAsync(thirtyDaysAgo, DateTime.UtcNow, incomingOnly: true);
                    var summary = await _threatRepository.GetThreatSummaryAsync(thirtyDaysAgo, DateTime.UtcNow);
                    var topSources = await _threatRepository.GetTopSourcesAsync(thirtyDaysAgo, DateTime.UtcNow, 100);

                    if (summary.TotalEvents > 0)
                    {
                        threatContext = new ConfigAuditEngine.ThreatContext
                        {
                            ThreatCountByDestPort = threatCounts,
                            ActivelyTargetedIps = new HashSet<string>(topSources.Select(s => s.SourceIp)),
                            TotalThreatsLast30Days = summary.TotalEvents
                        };
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to load threat context for audit scoring");
                }
            }

            // Run the audit engine with all available data for comprehensive analysis
            var auditResult = await _auditEngine.RunAuditAsync(new Audit.Models.AuditRequest
            {
                DeviceDataJson = deviceDataJson,
                Clients = clients,
                ClientHistory = clientHistory,
                FingerprintDb = fingerprintDb,
                SettingsData = settingsData,
                SwitchAclRules = switchAclRules,
                WlanConfigs = wlanConfigs,
                FirewallRules = firewallRules,
                FirewallGroups = firewallGroups,
                NatRulesData = natRulesData,
                AllowanceSettings = allowanceSettings,
                ProtectCameras = protectCameras,
                PortProfiles = portProfiles,
                NetworkApplicationVersion = networkApplicationVersion,
                UniFiDeviceClientMacs = unifiDeviceClientMacs,
                ClientName = "Network Audit",
                DnatExcludedVlanIds = options.DnatExcludedVlanIds,
                DohExcludedVlanIds = options.DohExcludedVlanIds,
                DotDoqExcludedVlanIds = options.DotDoqExcludedVlanIds,
                PiholeManagementPort = options.PiholeManagementPort,
                PiholeManagementUrl = options.PiholeManagementUrl,
                // A site reached through its agent is probed from inside its network, not from here.
                Dialer = _tunnelRouting?.DialerFor(_siteContext.Slug),
                TrustedDnsRedirectTargets = options.TrustedDnsRedirectTargets,
                AllowGuestPublicDns = options.AllowGuestPublicDns,
                UpnpEnabled = upnpEnabled,
                PortForwardRules = portForwardRules,
                NetworkConfigs = networkConfigs,
                ConsoleUsers = consoleUsers,
                ConsoleApiKeys = consoleApiKeys,
                ConnectedUsername = _connectionService.Client?.SignInUsername,
                FirewallZones = firewallZones,
                PortAutomations = portAutomations,
                TrafficRoutes = trafficRoutes,
                Wlans = wlans,
                LiveWanGroups = liveWanGroups,
                ModemAddresses = modemAddresses,
                ManagementHosts = managementHosts,
                NetworkPurposeOverrides = options.NetworkPurposeOverrides,
                ThreatContext = threatContext,
                GatewayFirewall = gatewayFirewall,
                GatewayWanInterfaces = gatewayWans,
                GatewayBlocklist = gatewayFirewall == null ? null : Ssh.GatewayFirewallReader.Expectation(_gatewayBlocklist, _siteContext.Slug),
            });

            // Convert audit result to web models
            var webResult = ConvertAuditResult(auditResult, options);

            // Add critical issue if fingerprint database failed to load
            if (_fingerprintService.LastFetchFailed)
            {
                webResult.Issues.Insert(0, new AuditIssue
                {
                    Severity = AuditModels.AuditSeverity.Critical,
                    Category = "System",
                    Title = "Device fingerprint database unavailable",
                    Description = "Device fingerprints could not be loaded from your Console. This may cause devices to be misclassified.",
                    Recommendation = "Ensure your Console has HTTPS access to *.ui.com and *.ubnt.com. Check firewall rules and DNS resolution. This may be a temporary issue, retry the audit run."
                });
                webResult.CriticalCount++;
            }

            // Cache the result
            LastAuditResultCached = webResult;
            LastAuditTimeCached = DateTime.UtcNow;

            // Persist to database
            var auditId = await PersistAuditResultAsync(webResult, options.IsScheduled);

            _logger.LogInformation("Audit complete: Score={Score}, Critical={Critical}, Recommended={Recommended}",
                webResult.Score, webResult.CriticalCount, webResult.WarningCount);

            // Publish alert events for audit results
            await PublishAuditAlertsAsync(webResult, auditId, options.IsScheduled, options.AlertedFindingKeys, options.IncidentKey);

            // After the alerts: they compare against the previous audit's findings.
            await TrimOldAuditsAsync();

            return webResult;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error running security audit");

            return new AuditResult
            {
                RunStatus = AuditRunStatus.Failed,
                Score = 0,
                ScoreLabel = "ERROR",
                ScoreClass = "poor",
                Issues = new List<AuditIssue>
                {
                    new AuditIssue
                    {
                        Severity = AuditModels.AuditSeverity.Critical,
                        Category = "System",
                        Title = "Audit Failed",
                        Description = $"An error occurred while running the security audit: {ex.Message}",
                        Recommendation = "Check the logs for more details and ensure the UniFi controller is accessible."
                    }
                },
                CompletedAt = DateTime.UtcNow
            };
        }
    }

    /// <summary>The page that fixes a finding: the site's agents in Settings - Multi-Site / Agents for an agent upgrade.</summary>
    internal static string? ActionHrefFor(Audit.Models.AuditIssue issue, string? siteSlug) =>
        issue.Metadata?.TryGetValue(Audit.Analyzers.GatewayFirewallAnalyzer.ActionKey, out var action) == true
        && Audit.Analyzers.GatewayFirewallAnalyzer.UpgradeAgentAction.Equals(action?.ToString(), StringComparison.Ordinal)
            ? $"/settings?tab=multisite&configure={Uri.EscapeDataString(siteSlug ?? "")}"
            : null;

    /// <summary>The site's monitored modems and the hosts polling them; null when they cannot be read, which skips what needs them.</summary>
    private async Task<(List<Audit.Models.ModemManagementAddress>? Modems, List<Audit.Models.ManagementHost>? Hosts)> MonitoredEquipmentAsync()
    {
        if (_equipment == null) return (null, null);
        try
        {
            return (await _equipment.GetModemAddressesAsync(), await _equipment.GetManagementHostsAsync());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read the site's modem monitoring; the modem management access check covers UniFi modems only");
            return (null, null);
        }
    }

    /// <summary>
    /// The monitored modems, the extra management ports they answer on, and the devices that answer at a common address
    /// (<see cref="ModemDiscovery"/>).
    /// </summary>
    private async Task<List<Audit.Models.ModemManagementAddress>?> WithFoundModemsAsync(List<Audit.Models.ModemManagementAddress>? monitored,
        List<Audit.Models.ManagementHost>? hosts, List<NetworkOptimizer.UniFi.Models.UniFiNetworkConfig>? networks,
        List<NetworkOptimizer.UniFi.Models.UniFiTrafficRouteResponse>? trafficRoutes, string deviceDataJson)
    {
        if (monitored == null || networks == null || trafficRoutes == null || _tunnelRouting == null || _connectionService.Client is not { } client)
            return monitored;
        try
        {
            var slug = _siteContext.Slug;
            if (!ModemDiscovery.CanDial(await _tunnelRouting.IsViaAgentAsync(slug), _tunnelRouting.IsAgentOnline(slug), _siteContext.IsDefault,
                    networks, hosts?.Select(h => h.Ip) ?? []))
                return monitored;
            using var devices = JsonDocument.Parse(deviceDataJson);
            var all = await ModemDiscovery.WithFoundAsync(_tunnelRouting.DialerFor(slug), monitored, networks, trafficRoutes, devices.RootElement,
                () => client.GetStaticRoutesAsync());
            if (all.Count > monitored.Count)
                _logger.LogInformation("Modem management found by dialing: {Found}",
                    string.Join(", ", all.Skip(monitored.Count).Select(m => m.Port is { } port ? $"{m.Address}:{port}" : m.Address)));
            return all;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to look for modems at common addresses; the modem management access check covers monitored modems only");
            return monitored;
        }
    }

    /// <summary>Each WAN network with the interface its traffic uses on the gateway, for the gateway firewall check.</summary>
    /// <summary>
    /// WAN network groups the gateway has an interface for, as Change Control reads them; null when unknown, which
    /// checks every enabled WAN.
    /// </summary>
    private async Task<IReadOnlySet<string>?> LiveWanGroupsAsync()
    {
        try
        {
            return await _connectionService.GetLiveWanGroupsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read the gateway's WAN interfaces; every enabled WAN is checked");
            return null;
        }
    }

    private async Task<List<Audit.Models.GatewayWanPath>> GatewayWanPathsAsync(List<NetworkOptimizer.UniFi.Models.UniFiNetworkConfig>? networkConfigs)
    {
        var interfaces = await _connectionService.GetAllWanInterfacesAsync();
        return GatewayWanPaths(networkConfigs, interfaces);
    }

    /// <summary>Pairs each WAN network with its WAN group's data-path interface (the physical port when it has none).</summary>
    internal static List<Audit.Models.GatewayWanPath> GatewayWanPaths(
        IReadOnlyList<NetworkOptimizer.UniFi.Models.UniFiNetworkConfig>? networkConfigs, IReadOnlyList<PrimaryWanInterfaces> interfaces) =>
        (networkConfigs ?? [])
            .Where(n => n.Enabled && string.Equals(n.Purpose, "wan", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(n.WanNetworkgroup))
            .Select(n => (Network: n, Wan: interfaces.FirstOrDefault(i => string.Equals(i.NetworkGroup, n.WanNetworkgroup, StringComparison.OrdinalIgnoreCase))))
            .Where(p => (p.Wan?.UplinkIfName ?? p.Wan?.PhysicalIfName) is { Length: > 0 })
            .Select(p => new Audit.Models.GatewayWanPath(p.Network.Id, p.Network.Name, p.Wan!.UplinkIfName ?? p.Wan.PhysicalIfName!, p.Wan.PortDisabled))
            .ToList();

    /// <summary>
    /// True when the console connection the audit started on is no longer the live, connected one.
    /// A tunnel drop or a silent console marks it down, and a reconnect replaces the client.
    /// </summary>
    internal static bool ConsoleConnectionLost(bool isConnected, object? liveClient, object? auditClient) =>
        !isConnected || !ReferenceEquals(liveClient, auditClient);

    private static AuditResult ConsoleConnectionLostResult() => new()
    {
        RunStatus = AuditRunStatus.ConsoleUnavailable,
        Score = 0,
        ScoreLabel = "UNAVAILABLE",
        ScoreClass = "poor",
        Issues = new List<AuditIssue>
        {
            new AuditIssue
            {
                Severity = AuditModels.AuditSeverity.Critical,
                Category = "Connection",
                Title = "Lost Connection to the UniFi Console",
                Description = "The connection to the UniFi Console dropped while the audit was reading its configuration. The result would have been incomplete, so it was not saved.",
                Recommendation = "Run the audit again once the console is connected. A scheduled audit retries on its own."
            }
        },
        CompletedAt = DateTime.UtcNow
    };

    internal AuditResult ConvertAuditResult(AuditModels.AuditResult engineResult, AuditOptions options)
    {
        var issues = new List<AuditIssue>();

        foreach (var issue in engineResult.Issues)
        {
            // Filter based on options
            var category = GetCategory(issue.Type);
            if (!ShouldInclude(category, options))
                continue;

            // Extract configurable setting from metadata if present
            string? configurableSetting = null;
            if (issue.Metadata?.TryGetValue("configurable_setting", out var settingObj) == true)
            {
                configurableSetting = settingObj?.ToString();
            }

            string? exceptionPattern = null;
            if (issue.Metadata?.TryGetValue("pattern", out var patternObj) == true)
            {
                exceptionPattern = patternObj?.ToString();
            }

            issues.Add(new AuditIssue
            {
                Type = issue.Type,
                Severity = issue.Severity,
                Category = category,
                // The suffix also keeps an IPv6-only finding's dismissal key apart from its IPv4 twin
                Title = GetIssueTitle(issue.Type, issue.Message, issue.Severity, issue.Description, exceptionPattern)
                        + Audit.Models.IpFamilyText.Suffix(Audit.Models.IpFamilyText.IsIpv6Only(issue.Metadata)),
                Description = issue.Message,
                DismissalScope = GetDismissalScope(issue),
                EarlierText = GetMetadata(issue, Audit.Analyzers.ModemAccessAnalyzer.EarlierTextKey) is { Length: > 0 } earlierText ? earlierText : null,
                Access = issue.Metadata?.GetValueOrDefault(Audit.Analyzers.ModemAccessAnalyzer.AccessKey) as List<string>,
                PurposeInferred = issue.Metadata?.ContainsKey(Audit.Analyzers.VlanAnalyzer.InferredPurposeKey) == true,
                NetworkId = GetMetadata(issue, Audit.Analyzers.IntrusionPreventionAnalyzer.NetworkIdKey) is { Length: > 0 } networkId ? networkId : null,
                FixTarget = issue.Type switch
                {
                    Audit.IssueTypes.ModemManagementExposed => GetMetadata(issue, Audit.Analyzers.ModemAccessAnalyzer.AddressKey),
                    Audit.IssueTypes.GuestWifiNotEncrypted => GetMetadata(issue, Audit.Analyzers.GuestWifiEncryptionAnalyzer.WlanIdKey),
                    _ => null
                },
                Recommendation = AuditModels.PortManagementNote.Apply(
                    issue.RecommendedAction ?? GetDefaultRecommendation(issue.Type), issue, engineResult.Switches),
                ActionHref = ActionHrefFor(issue, _siteContext.Slug),
                ActionLabel = ActionHrefFor(issue, _siteContext.Slug) == null ? null : "Upgrade Agent",
                // Context fields
                DeviceName = issue.DeviceName,
                DeviceMac = issue.DeviceMac,
                Port = issue.Port,
                PortName = issue.PortName,
                CurrentNetwork = issue.CurrentNetwork,
                CurrentVlan = issue.CurrentVlan,
                AclAttachments = issue.Metadata?.GetValueOrDefault("acl_attachments") as IReadOnlyList<(string SwitchMac, int Port, string NetworkId, int Vlan)>,
                RecommendedNetwork = issue.RecommendedNetwork,
                RecommendedVlan = issue.RecommendedVlan,
                // Wireless-specific fields
                IsWireless = issue.IsWireless,
                ClientName = issue.ClientName,
                ClientNamed = issue.ClientNamed,
                ClientMac = issue.ClientMac,
                AccessPoint = issue.AccessPoint,
                WifiBand = issue.WifiBand,
                // Settings link
                ConfigurableSetting = configurableSetting,
                // Rule-level detail for partial-coverage findings
                CoveringRules = issue.CoveringRules
            });
        }

        // Group by severity in single pass to avoid multiple iterations
        var severityCounts = issues.GroupBy(i => i.Severity)
            .ToDictionary(g => g.Key, g => g.Count());
        var criticalCount = severityCounts.GetValueOrDefault(AuditModels.AuditSeverity.Critical, 0);
        var warningCount = severityCounts.GetValueOrDefault(AuditModels.AuditSeverity.Recommended, 0);
        var infoCount = severityCounts.GetValueOrDefault(AuditModels.AuditSeverity.Informational, 0);

        // Recalculate score based on FILTERED issues only (excluded features don't affect score)
        var score = CalculateFilteredScore(engineResult, options);
        var scoreLabel = GetScoreLabelForScore(score);

        var scoreClass = score switch
        {
            >= 90 => "excellent",
            >= 75 => "good",
            >= 60 => "fair",
            _ => "poor"
        };

        // Convert networks
        var networks = engineResult.Networks
            .OrderBy(n => n.VlanId)
            .Select(n => new NetworkReference
            {
                Id = n.Id,
                Name = n.Name,
                VlanId = n.VlanId,
                Subnet = n.Subnet,
                Purpose = n.Purpose.ToDisplayString()
            })
            .ToList();

        // Convert switches with ports
        var switches = engineResult.Switches
            .OrderBy(s => s.IsGateway ? 0 : 1)
            .ThenBy(s => s.Name)
            .Select(s => new SwitchReference
            {
                Name = s.Name,
                Mac = s.MacAddress,
                Model = s.Model,
                ModelName = s.ModelName ?? s.Model,
                DeviceType = s.Type,
                IsGateway = s.IsGateway,
                IsAccessPoint = s.IsAccessPoint,
                MaxCustomMacAcls = s.Capabilities.MaxCustomMacAcls,
                Ports = s.Ports
                    .OrderBy(p => p.PortIndex)
                    .Select(p => ConvertPort(p, engineResult.Networks))
                    .ToList()
            })
            .ToList();

        // Convert wireless clients
        var wirelessClients = engineResult.WirelessClients
            .Select(wc => new WirelessClientReference
            {
                DisplayName = wc.DisplayName,
                Mac = wc.Mac ?? "",
                AccessPointName = wc.AccessPointName,
                AccessPointMac = wc.AccessPointMac,
                AccessPointModel = wc.AccessPointModel,
                AccessPointModelName = wc.AccessPointModelName,
                NetworkName = wc.Network?.Name,
                VlanId = wc.Network?.VlanId,
                DeviceCategory = wc.Detection.CategoryName,
                VendorName = wc.Detection.VendorName,
                DetectionConfidence = wc.Detection.ConfidenceScore,
                IsIoT = wc.Detection.Category.IsIoT(),
                IsCamera = wc.Detection.Category.IsSurveillance()
            })
            .ToList();

        // Convert offline clients from history
        var offlineClients = engineResult.OfflineClients
            .Select(oc => new OfflineClientReference
            {
                DisplayName = oc.DisplayName,
                Mac = oc.Mac,
                LastUplinkName = oc.LastUplinkName,
                LastUplinkModelName = oc.LastUplinkModelName,
                LastNetwork = oc.LastNetwork,
                DeviceCategory = oc.Detection.CategoryName,
                LastSeenDisplay = oc.LastSeenDisplay,
                IsRecentlyActive = oc.IsRecentlyActive,
                IsIoT = oc.Detection.Category.IsIoT(),
                IsCamera = oc.Detection.Category.IsSurveillance(),
                Detection = oc.Detection
            })
            .ToList();

        // Convert DNS security info
        DnsSecurityReference? dnsSecurity = null;
        if (engineResult.DnsSecurity != null)
        {
            var dns = engineResult.DnsSecurity;
            dnsSecurity = new DnsSecurityReference
            {
                DohEnabled = dns.DohEnabled,
                DohState = dns.DohState,
                DohProviders = dns.DohProviders.ToList(),
                DohConfigNames = dns.DohConfigNames.ToList(),
                DnsLeakProtection = dns.DnsLeakProtection,
                DotBlocked = dns.DotBlocked,
                DotProvidesFullCoverage = dns.DotProvidesFullCoverage,
                DoqBlocked = dns.DoqBlocked,
                DoqProvidesFullCoverage = dns.DoqProvidesFullCoverage,
                DohBypassBlocked = dns.DohBypassBlocked,
                DohProvidesFullCoverage = dns.DohProvidesFullCoverage,
                DohGap = dns.DohGap,
                DnsLeakPartial = dns.DnsLeakPartial,
                Doh3Blocked = dns.Doh3Blocked,
                FullyProtected = dns.FullyProtected,
                WanDnsServers = dns.WanDnsServers.ToList(),
                WanDnsPtrResults = dns.WanDnsPtrResults.ToList(),
                WanDnsMatchesDoH = dns.WanDnsMatchesDoH,
                WanDnsOrderCorrect = dns.WanDnsOrderCorrect,
                WanDnsProvider = dns.WanDnsProvider,
                ExpectedDnsProvider = dns.ExpectedDnsProvider,
                DeviceDnsPointsToGateway = dns.DeviceDnsPointsToGateway,
                TotalDevicesChecked = dns.TotalDevicesChecked,
                DevicesWithCorrectDns = dns.DevicesWithCorrectDns,
                DhcpDeviceCount = dns.DhcpDeviceCount,
                InterfacesWithoutDns = dns.InterfacesWithoutDns.ToList(),
                InterfacesWithMismatch = dns.InterfacesWithMismatch.ToList(),
                MismatchedDnsServers = dns.MismatchedDnsServers.ToList(),
                MatchedDnsServers = dns.MatchedDnsServers.ToList(),
                // Third-party DNS
                HasThirdPartyDns = dns.HasThirdPartyDns,
                IsPiholeDetected = dns.IsPiholeDetected,
                ThirdPartyDnsProviderName = dns.ThirdPartyDnsProviderName,
                ThirdPartyNetworks = dns.ThirdPartyNetworks
                    .Select(n => new ThirdPartyDnsNetworkReference
                    {
                        NetworkName = n.NetworkName,
                        VlanId = n.VlanId,
                        DnsServerIp = n.DnsServerIp,
                        DnsProviderName = n.DnsProviderName
                    })
                    .ToList(),
                // DNS Leak Protection Details
                HasDns53BlockRule = dns.HasDns53BlockRule,
                Dns53ProvidesFullCoverage = dns.Dns53ProvidesFullCoverage,
                // DNAT DNS Coverage
                HasDnatDnsRules = dns.HasDnatDnsRules,
                DnatProvidesFullCoverage = dns.DnatProvidesFullCoverage,
                DnatRedirectTarget = dns.DnatRedirectTarget,
                DnatCoveredNetworks = dns.DnatCoveredNetworks.ToList(),
                DnatUncoveredNetworks = dns.DnatUncoveredNetworks.ToList(),
                GuestNetworks = dns.GuestNetworks.ToList()
            };
        }

        return new AuditResult
        {
            Score = score,
            ScoreLabel = scoreLabel,
            ScoreClass = scoreClass,
            CriticalCount = criticalCount,
            WarningCount = warningCount,
            InfoCount = infoCount,
            Issues = issues,
            CompletedAt = DateTime.UtcNow,
            Statistics = new AuditStatistics
            {
                TotalPorts = engineResult.Statistics.TotalPorts,
                ActivePorts = engineResult.Statistics.ActivePorts,
                DisabledPorts = engineResult.Statistics.DisabledPorts,
                MacRestrictedPorts = engineResult.Statistics.MacRestrictedPorts,
                NetworkCount = engineResult.Networks.Count,
                SwitchCount = engineResult.Switches.Count
            },
            HardeningMeasures = engineResult.HardeningMeasures.ToList(),
            Networks = networks,
            Switches = switches,
            WirelessClients = wirelessClients,
            OfflineClients = offlineClients,
            DnsSecurity = dnsSecurity
        };
    }

    private PortReference ConvertPort(AuditModels.PortInfo port, List<AuditModels.NetworkInfo> networks)
    {
        var nativeNetwork = networks.FirstOrDefault(n => n.Id == port.NativeNetworkId);
        var excludedNetworks = port.ExcludedNetworkIds?
            .Select(id => networks.FirstOrDefault(n => n.Id == id)?.Name)
            .Where(name => name != null)
            .Select(name => name!)
            .ToList() ?? new List<string>();

        return new PortReference
        {
            PortIndex = port.PortIndex,
            Name = port.Name ?? $"Port {port.PortIndex}",
            IsUp = port.IsUp,
            Speed = port.Speed,
            Forward = port.ForwardMode ?? "all",
            IsUplink = port.IsUplink,
            IsWan = port.IsWan,
            NativeNetworkId = port.NativeNetworkId,
            NativeNetwork = nativeNetwork?.Name,
            NativeVlan = nativeNetwork?.VlanId,
            ExcludedNetworks = excludedNetworks,
            PortSecurityEnabled = port.PortSecurityEnabled,
            PortSecurityMacs = port.AllowedMacAddresses ?? new List<string>(),
            LockedToDeviceMac = port.LockedToDeviceMac,
            Isolation = port.IsolationEnabled,
            PoeEnabled = port.PoeEnabled,
            PoePower = port.PoePower,
            PoeMode = port.PoeMode,
            ConnectedDeviceType = port.ConnectedDeviceType,
            Dot1xCtrl = port.Dot1xCtrl
        };
    }

    internal static string GetCategory(string issueType) => issueType switch
    {
        // Firewall rule issues
        Audit.IssueTypes.FwAnyAny or
        Audit.IssueTypes.AllowSubvertsDeny or Audit.IssueTypes.AllowExceptionPattern or Audit.IssueTypes.DenyShadowsAllow or
        Audit.IssueTypes.PermissiveRule or Audit.IssueTypes.BroadRule or Audit.IssueTypes.OrphanedRule or
        Audit.IssueTypes.MissingIsolation or Audit.IssueTypes.IsolationBypassed or
        Audit.IssueTypes.NetworkIsolationException or Audit.IssueTypes.InternetBlockBypassed or
        Audit.IssueTypes.RedundantRule or Audit.IssueTypes.IncompleteBlock or
        Audit.IssueTypes.ModemManagementExposed or Audit.IssueTypes.RuleAddressNotFixed or
        Audit.IssueTypes.GatewayManagementExposed or Audit.IssueTypes.GatewayWanManagementExposed or
        Audit.IssueTypes.WanPassthroughVlan or Audit.IssueTypes.VpnKillSwitchLeak => "Firewall Rules",
        var t when t.StartsWith("FW-") => "Firewall Rules",

        // VLAN security issues (includes device placement - putting devices on correct VLAN)
        "VLAN_VIOLATION" or "INTER_VLAN" or Audit.IssueTypes.RoutingEnabled => "VLAN Security",
        Audit.IssueTypes.MgmtNoFixedIps => "VLAN Security",
        Audit.IssueTypes.WlanClientIsolationOff => "VLAN Security",
        Audit.IssueTypes.SecurityNetworkNotIsolated or Audit.IssueTypes.MgmtNetworkNotIsolated or Audit.IssueTypes.IotNetworkNotIsolated => "VLAN Security",
        Audit.IssueTypes.SecurityNetworkHasInternet or Audit.IssueTypes.MgmtNetworkHasInternet => "VLAN Security",
        Audit.IssueTypes.MgmtMissingUnifiAccess or Audit.IssueTypes.MgmtMissingFirmwareDownload or Audit.IssueTypes.MgmtMissingAfcAccess or Audit.IssueTypes.MgmtMissingNtpAccess or Audit.IssueTypes.MgmtMissing5gAccess => "Firewall Rules",
        // Device placement (wrong VLAN) - controlled by VLAN Security checkbox
        Audit.IssueTypes.IotVlan or Audit.IssueTypes.WifiIotVlan or "OFFLINE-IOT-VLAN" => "VLAN Security",
        Audit.IssueTypes.CameraVlan or Audit.IssueTypes.WifiCameraVlan or "OFFLINE-CAMERA-VLAN" => "VLAN Security",
        Audit.IssueTypes.InfraNotOnMgmt or Audit.IssueTypes.NoMgmtNetwork => "VLAN Security",

        // Port security issues
        Audit.IssueTypes.MacRestriction or Audit.IssueTypes.PortLock or Audit.IssueTypes.UnusedPort or Audit.IssueTypes.PortIsolation or "PORT_SECURITY" or
        Audit.IssueTypes.PortAutomationTrustedNetwork => "Port Security",

        Audit.IssueTypes.SwitchAclCapabilityLimit or Audit.IssueTypes.SwitchAclCoverageGap or Audit.IssueTypes.SwitchAclShadowed => "Switch ACLs",

        // DNS security issues
        Audit.IssueTypes.DnsLeakage or Audit.IssueTypes.DnsSharedServers or Audit.IssueTypes.DnsNoDoh or Audit.IssueTypes.DnsDohAuto or Audit.IssueTypes.DnsNo53Block or
        Audit.IssueTypes.DnsNoDotBlock or Audit.IssueTypes.DnsNoDohBlock or Audit.IssueTypes.DnsIsp or
        Audit.IssueTypes.DnsWanMismatch or Audit.IssueTypes.DnsWanOrder or Audit.IssueTypes.DnsWanNoStatic or Audit.IssueTypes.DnsDeviceMisconfigured => "DNS Security",

        // UPnP security issues
        Audit.IssueTypes.UpnpEnabled or Audit.IssueTypes.UpnpNonHomeNetwork or
        Audit.IssueTypes.UpnpPrivilegedPort or Audit.IssueTypes.UpnpPortsExposed or
        Audit.IssueTypes.StaticPortForward => "UPnP Security",

        Audit.IssueTypes.UnusedApiKeys or Audit.IssueTypes.UnusedLocalAdmins => "Console Access",

        _ when IsGatewayFirewallIssue(issueType) => "Gateway Firewall",

        _ => "General"
    };

    private static bool ShouldInclude(string category, AuditOptions options) => category switch
    {
        "Firewall Rules" => options.IncludeFirewallRules,
        "VLAN Security" => options.IncludeVlanSecurity,
        "Port Security" or "Switch ACLs" => options.IncludePortSecurity,
        "DNS Security" => options.IncludeDnsSecurity,
        _ => true
    };

    private static string GetIssueTitle(string type, string message, Audit.Models.AuditSeverity severity, string? description = null, string? exceptionPattern = null)
    {
        // Extract a short title from the issue type
        // For informational IoT/Camera issues, use "Possibly" wording
        var isInformational = severity == Audit.Models.AuditSeverity.Informational;

        return type switch
        {
            // Firewall rules
            Audit.IssueTypes.FwAnyAny => "Firewall: Any-Any Rule",
            Audit.IssueTypes.PermissiveRule => "Firewall: Overly Permissive Rule",
            Audit.IssueTypes.BroadRule => "Firewall: Broad Rule",
            Audit.IssueTypes.OrphanedRule => "Firewall: Orphaned Rule",
            Audit.IssueTypes.AllowExceptionPattern => $"Firewall: {(exceptionPattern == "return_traffic" ? "Return-Traffic Exception" : "VLAN Isolation Exception")}{(!string.IsNullOrEmpty(description) ? $" ({description})" : "")}",
            Audit.IssueTypes.AllowSubvertsDeny => "Firewall: Rule Order Issue",
            Audit.IssueTypes.DenyShadowsAllow => "Firewall: Ineffective Allow Rule",
            Audit.IssueTypes.MissingIsolation => "Firewall: Missing VLAN Isolation",
            Audit.IssueTypes.IsolationBypassed => "Firewall: VLAN Isolation Bypassed",
            Audit.IssueTypes.NetworkIsolationException => $"Firewall: VLAN Isolation Exception{(!string.IsNullOrEmpty(description) ? $" ({description})" : "")}",
            Audit.IssueTypes.InternetBlockBypassed => "Firewall: Internet Block Bypassed",
            Audit.IssueTypes.VpnKillSwitchLeak => "Firewall: VPN Kill Switch Not Enforced",
            Audit.IssueTypes.RedundantRule => "Firewall: Redundant Rule",
            Audit.IssueTypes.IncompleteBlock => "Firewall: Incomplete Block",
            Audit.IssueTypes.ModemManagementExposed => "Firewall: Modem Management Exposed",
            Audit.IssueTypes.RuleAddressNotFixed => "Firewall: Device Without Fixed IP",
            Audit.IssueTypes.GatewayManagementExposed => "Firewall: Gateway Management Exposed",
            Audit.IssueTypes.GatewayWanManagementExposed => "Firewall: Gateway Management Open to Internet",
            "VLAN_VIOLATION" => "VLAN Policy Violation",
            "INTER_VLAN" => "Inter-VLAN Access Issue",

            // Management network firewall access
            Audit.IssueTypes.MgmtMissingUnifiAccess => "Firewall: Missing UniFi Cloud Access",
            Audit.IssueTypes.MgmtMissingFirmwareDownload => "Firewall: Missing Firmware Download Access",
            Audit.IssueTypes.MgmtMissingAfcAccess => "Firewall: Missing AFC Access",
            Audit.IssueTypes.MgmtMissingNtpAccess => "Firewall: Missing NTP Access",
            Audit.IssueTypes.MgmtMissing5gAccess => "Firewall: Missing 5G/LTE Access",

            // VLAN security
            Audit.IssueTypes.RoutingEnabled => "Routing on Isolated VLAN",
            Audit.IssueTypes.MgmtNoFixedIps => "Management VLAN: Devices Without Fixed IPs",
            Audit.IssueTypes.SecurityNetworkNotIsolated => "Security Network Not Isolated",
            Audit.IssueTypes.MgmtNetworkNotIsolated => "Management Network Not Isolated",
            Audit.IssueTypes.IotNetworkNotIsolated => "IoT Network Not Isolated",
            Audit.IssueTypes.MediaNetworkNotIsolated => "Media Network Not Isolated",
            Audit.IssueTypes.SecurityNetworkHasInternet => "Security Network Has Internet",
            Audit.IssueTypes.MgmtNetworkHasInternet => "Management Network Has Internet",
            Audit.IssueTypes.IotVlan or Audit.IssueTypes.WifiIotVlan or "OFFLINE-IOT-VLAN" or "OFFLINE-PRINTER-VLAN" =>
                message.StartsWith("Printer") || message.StartsWith("Scanner")
                    ? (message.Contains("allowed per Settings")
                        ? "Printer Allowed on VLAN"
                        : (isInformational ? "Printer Possibly on Wrong VLAN" : "Printer on Wrong VLAN"))
                    : message.StartsWith("Cloud Security System")
                        ? (isInformational ? "Security System Possibly on Wrong VLAN" : "Security System on Wrong VLAN")
                        : message.StartsWith("Cloud Camera")
                            ? (isInformational ? "Camera Possibly on Wrong VLAN" : "Camera on Wrong VLAN")
                            : message.Contains("allowed per Settings")
                                ? "IoT Device Allowed on VLAN"
                                : (isInformational ? "IoT Device Possibly on Wrong VLAN" : "IoT Device on Wrong VLAN"),
            Audit.IssueTypes.CameraVlan or Audit.IssueTypes.WifiCameraVlan or "OFFLINE-CAMERA-VLAN" or "OFFLINE-CLOUD-CAMERA-VLAN" =>
                message.StartsWith("NVR")
                    ? (isInformational ? "NVR Possibly on Wrong VLAN" : "NVR on Wrong VLAN")
                    : message.StartsWith("Security System")
                        ? (isInformational ? "Security System Possibly on Wrong VLAN" : "Security System on Wrong VLAN")
                        : (isInformational ? "Camera Possibly on Wrong VLAN" : "Camera on Wrong VLAN"),
            Audit.IssueTypes.InfraNotOnMgmt => "Infrastructure Device on Wrong VLAN",
            Audit.IssueTypes.NoMgmtNetwork => "No Management Network",
            Audit.IssueTypes.WlanClientIsolationOff => "WLAN Client Device Isolation off",

            // Port security
            Audit.IssueTypes.MacRestriction => "Missing MAC Restriction",
            Audit.IssueTypes.PortLock => isInformational ? "Port Lock Available" : "Missing Port Lock",
            Audit.IssueTypes.UnusedPort => "Unused Port Enabled",
            Audit.IssueTypes.PortIsolation => "Missing Port Isolation",
            Audit.IssueTypes.AccessPortVlan => "Port Issue: Excessive Tagged VLANs",
            "PORT_SECURITY" => "Port Security Issue",

            // Switch ACLs
            Audit.IssueTypes.SwitchAclCapabilityLimit => "Switch ACL coverage limited",
            Audit.IssueTypes.SwitchAclCoverageGap => SwitchAclCoverageGapTitle,
            Audit.IssueTypes.SwitchAclShadowed => "Shadowed switch ACL",

            // VLAN subnet mismatch
            Audit.IssueTypes.VlanSubnetMismatch => "VLAN Subnet Mismatch",
            Audit.IssueTypes.WiredSubnetMismatch => "Wired Subnet Mismatch",

            // DNS security
            Audit.IssueTypes.DnsLeakage => "DNS: Leak Detected",
            Audit.IssueTypes.DnsSharedServers => "DNS: Shared Servers",
            Audit.IssueTypes.DnsNoDoh => "DNS: DoH Not Configured",
            Audit.IssueTypes.DnsDohAuto => "DNS: DoH Using Default Providers",
            Audit.IssueTypes.DnsNo53Block => "DNS: No Leak Prevention",
            Audit.IssueTypes.DnsNoDotBlock => "DNS: DoT Not Blocked",
            Audit.IssueTypes.DnsNoDohBlock => "DNS: DoH Bypass Not Blocked",
            Audit.IssueTypes.DnsNoDoqBlock => "DNS: DoQ Not Blocked",
            Audit.IssueTypes.DnsIsp => "DNS: Using ISP Servers",
            Audit.IssueTypes.DnsWanMismatch => "DNS: WAN Mismatch",
            Audit.IssueTypes.DnsWanOrder => "DNS: WAN Wrong Order",
            Audit.IssueTypes.DnsWanNoStatic => "DNS: WAN Not Configured",
            Audit.IssueTypes.DnsDeviceMisconfigured => "DNS: Device Misconfigured",
            Audit.IssueTypes.DnsThirdPartyDetected => "DNS: Third-Party Detected",
            Audit.IssueTypes.DnsInconsistentConfig => "DNS: Inconsistent Configuration",
            Audit.IssueTypes.DnsUnknownConfig => "DNS: Unknown Configuration",
            Audit.IssueTypes.DnsDnatPartialCoverage => "DNS: Partial DNAT Coverage",
            Audit.IssueTypes.DnsDnatSingleIp => "DNS: Single IP DNAT",
            Audit.IssueTypes.DnsDnatWrongDestination => "DNS: Invalid DNAT Translated IP",
            Audit.IssueTypes.DnsDnatRestrictedDestination => "DNS: Restricted DNAT Destination",
            Audit.IssueTypes.DnsDmzNetworkInfo => "DNS: DMZ Network Info",
            Audit.IssueTypes.DnsGuestThirdPartyInfo => "DNS: Guest Network Info",
            Audit.IssueTypes.DnsInfraNetworkInfo => "DNS: Infrastructure Network Info",
            Audit.IssueTypes.DnsExternalBypass => "DNS: External DNS Bypass",

            // UPnP security
            Audit.IssueTypes.UpnpEnabled => "UPnP: Enabled",
            Audit.IssueTypes.UpnpNonHomeNetwork => "UPnP: Non-Home Network",
            Audit.IssueTypes.UpnpPrivilegedPort => "UPnP: Privileged Port Exposed",
            Audit.IssueTypes.UpnpPortsExposed => "UPnP: Ports Exposed",
            Audit.IssueTypes.StaticPortForward => "Port Forwards: Static Rules",

            // CyberSecure Intrusion Prevention
            Audit.IssueTypes.IpsOff => "CyberSecure: Intrusion Prevention Off",
            Audit.IssueTypes.IpsNotifyOnly => "CyberSecure: Intrusion Prevention Notify Only",
            Audit.IssueTypes.IpsNetworkExcluded => "CyberSecure: Network Excluded from Intrusion Prevention",
            Audit.IssueTypes.IpsNotRunning => "CyberSecure: Intrusion Prevention Not Running",
            Audit.IssueTypes.IpsNetworkNotInspected => "CyberSecure: Selected Network Not Inspected",
            Audit.IssueTypes.IpsNotBlocking => "CyberSecure: Notify and Block Not Blocking",
            Audit.IssueTypes.StaticPrivilegedPort => "Port Forwards: Privileged Ports",
            Audit.IssueTypes.WanPassthroughVlan => "WAN: Passthrough VLANs Bypass the Firewall",
            Audit.IssueTypes.PortAutomationTrustedNetwork => "Port Automation: Trusted Network by Vendor or MAC OUI",

            // Wi-Fi networks
            Audit.IssueTypes.GuestWifiNotEncrypted => ChangeControl.GuestWifiFix.Title,

            // Threat Intelligence
            Audit.IssueTypes.ThreatExposedPortForward => "Threat: Actively Targeted Port Forward",

            // Console access
            Audit.IssueTypes.UnusedApiKeys => "Console Access: Unused API Keys",
            Audit.IssueTypes.UnusedLocalAdmins => "Console Access: Unused Local Admin Accounts",

            // Gateway firewall: what the gateway enforces against UniFi Network
            Audit.IssueTypes.GatewayWanNotExternal => "Gateway Firewall: WAN Not in External Zone",
            Audit.IssueTypes.GatewayNetworkZoneMismatch => "Gateway Firewall: Network in a Different Zone",
            Audit.IssueTypes.GatewayPolicyNotEnforced => "Gateway Firewall: Policies Missing on Gateway",
            Audit.IssueTypes.GatewayDisabledPolicyEnforced => "Gateway Firewall: Disabled Policies Still Enforced",
            Audit.IssueTypes.GatewayZonePairUnwired => "Gateway Firewall: Zone Policies Not Reached",
            Audit.IssueTypes.GatewayWanZoneReference => "Gateway Firewall: WAN Zone Missing in UniFi Network",
            Audit.IssueTypes.GatewayBlocklistNotHooked => "Automatic Blocking: Not in Effect on Gateway",
            Audit.IssueTypes.GatewayBlocklistHookDuplicated => "Automatic Blocking: Duplicate Gateway Hooks",
            Audit.IssueTypes.GatewayBlocklistChainDrift => "Automatic Blocking: Gateway Rules Changed",
            Audit.IssueTypes.GatewayBlocklistSetEmpty => "Automatic Blocking: Gateway Blocklist Empty",

            _ => message.Split('.').FirstOrDefault() ?? type
        };
    }

    /// <summary>
    /// Calculate security score based only on issues from enabled features.
    /// This ensures excluded features don't affect the score.
    /// Severity is already set correctly by the audit engine based on device allowance settings.
    /// </summary>
    private int CalculateFilteredScore(AuditModels.AuditResult engineResult, AuditOptions options)
    {
        // Filter issues based on enabled options
        var filteredIssues = engineResult.Issues
            .Where(issue => ShouldInclude(GetCategory(issue.Type), options))
            .ToList();

        // Calculate deductions from filtered issues only
        var criticalDeduction = Math.Min(
            filteredIssues.Where(i => i.Severity == AuditModels.AuditSeverity.Critical).Sum(i => i.ScoreImpact),
            Audit.Scoring.ScoreConstants.MaxCriticalDeduction);

        var recommendedDeduction = Math.Min(
            filteredIssues.Where(i => i.Severity == AuditModels.AuditSeverity.Recommended).Sum(i => i.ScoreImpact),
            Audit.Scoring.ScoreConstants.MaxRecommendedDeduction);

        var informationalDeduction = Math.Min(
            filteredIssues.Where(i => i.Severity == AuditModels.AuditSeverity.Informational).Sum(i => i.ScoreImpact),
            Audit.Scoring.ScoreConstants.MaxInformationalDeduction);

        // Calculate hardening bonus (same as original - not filtered)
        var hardeningBonus = 0;
        if (engineResult.Statistics.HardeningPercentage >= Audit.Scoring.ScoreConstants.ExcellentHardeningPercentage)
            hardeningBonus = Audit.Scoring.ScoreConstants.MaxHardeningPercentageBonus;
        else if (engineResult.Statistics.HardeningPercentage >= Audit.Scoring.ScoreConstants.GoodHardeningPercentage)
            hardeningBonus = 3;
        else if (engineResult.Statistics.HardeningPercentage >= Audit.Scoring.ScoreConstants.FairHardeningPercentage)
            hardeningBonus = 2;

        if (engineResult.HardeningMeasures.Count >= Audit.Scoring.ScoreConstants.ManyHardeningMeasures)
            hardeningBonus += Audit.Scoring.ScoreConstants.MaxHardeningMeasureBonus;
        else if (engineResult.HardeningMeasures.Count >= Audit.Scoring.ScoreConstants.SomeHardeningMeasures)
            hardeningBonus += 2;
        else if (engineResult.HardeningMeasures.Count >= 1)
            hardeningBonus += 1;

        var score = Audit.Scoring.ScoreConstants.BaseScore - criticalDeduction - recommendedDeduction - informationalDeduction + hardeningBonus;

        _logger.LogInformation(
            "Filtered Security Score: {Score}/100 (Critical: -{Critical}, Recommended: -{Recommended}, Informational: -{Informational}, Bonus: +{Bonus})",
            score, criticalDeduction, recommendedDeduction, informationalDeduction, hardeningBonus);

        return Math.Max(0, Math.Min(100, score));
    }

    private static string GetScoreLabelForScore(int score) => Audit.Analyzers.AuditScorer.GetScoreLabel(score);

    private static List<int>? ParseVlanIds(string? commaSeparated)
    {
        var ids = DnsCheckExclusions.Parse(commaSeparated);
        return ids.Count > 0 ? ids.Order().ToList() : null;
    }

    /// <summary>
    /// Parse a comma/space/semicolon/newline separated list of IP addresses.
    /// Invalid entries are silently dropped. Returns null if no valid IPs found.
    /// </summary>
    private static List<string>? ParseIpList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var ips = new List<string>();
        foreach (var part in raw.Split(AuditSettingsValidation.IpListSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = part.Trim();
            if (System.Net.IPAddress.TryParse(trimmed, out var parsed))
                ips.Add(parsed.ToString());
        }
        return ips.Count > 0 ? ips : null;
    }

    /// <summary>
    /// Check if a firewall API response contains actual data.
    /// Returns false for null, empty arrays, or empty objects.
    /// </summary>
    private static bool HasFirewallData(JsonElement element)
    {
        // Check for direct array
        if (element.ValueKind == JsonValueKind.Array)
            return element.GetArrayLength() > 0;

        // Check for wrapped response with data array
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("data", out var dataArray))
            {
                return dataArray.ValueKind == JsonValueKind.Array && dataArray.GetArrayLength() > 0;
            }
            // Empty object
            return false;
        }

        return false;
    }

    private static string GetDefaultRecommendation(string type) => type switch
    {
        Audit.IssueTypes.FwAnyAny => "Replace with specific allow rules for required traffic.",
        Audit.IssueTypes.PermissiveRule => "Tighten the rule to only allow necessary traffic.",
        Audit.IssueTypes.BroadRule => "Restrict the source or destination to specific networks or devices.",
        Audit.IssueTypes.InternetBlockBypassed => "Remove the allow rule, or narrow internet access to specific IPs, MACs, or devices that need it to operate.",
        Audit.IssueTypes.VpnKillSwitchLeak => "Add a Block policy from the route's devices to the WAN networks in the External zone.",
        Audit.IssueTypes.IsolationBypassed => "Delete this rule or restrict to specific ports/protocols if necessary.",
        Audit.IssueTypes.GatewayManagementExposed => "Block TCP 22, 80, and 443 from this network to the Gateway zone.",
        Audit.IssueTypes.GatewayWanManagementExposed => "Block TCP management ports from the External zone to the Gateway zone, and turn off Direct Remote Connection.",
        Audit.IssueTypes.OrphanedRule => "Remove rules that reference non-existent objects.",
        Audit.IssueTypes.MacRestriction => "Consider enabling MAC-based port security on access ports where device churn is low.",
        Audit.IssueTypes.PortLock => "Enable Lock Port to UniFi Device on ports that carry a UniFi device.",
        Audit.IssueTypes.UnusedPort => "Disable unused ports to reduce attack surface.",
        Audit.IssueTypes.PortIsolation => "Enable port isolation for security devices.",
        Audit.IssueTypes.RoutingEnabled => "Disable inter-VLAN routing for this network unless cross-network access is required.",
        Audit.IssueTypes.VlanSubnetMismatch => "Reconnect device to obtain new DHCP lease, or update fixed IP assignment to match VLAN subnet.",
        Audit.IssueTypes.WiredSubnetMismatch => "Reconnect device to obtain new DHCP lease, or update fixed IP assignment to match port's VLAN subnet.",
        Audit.IssueTypes.IotVlan or Audit.IssueTypes.WifiIotVlan => "Move IoT devices to a dedicated IoT VLAN.",
        Audit.IssueTypes.CameraVlan or Audit.IssueTypes.WifiCameraVlan => "Move cameras to a dedicated Security VLAN.",
        Audit.IssueTypes.InfraNotOnMgmt => "Move network infrastructure to a dedicated Management VLAN.",
        Audit.IssueTypes.DnsLeakage => "Configure firewall to block direct DNS queries from isolated networks.",
        Audit.IssueTypes.DnsSharedServers => "Use separate DNS for isolated networks to prevent internal hostname resolution.",
        Audit.IssueTypes.DnsNoDoh => "Configure DoH in Network Settings with a trusted provider like NextDNS or Cloudflare.",
        Audit.IssueTypes.DnsDohAuto => "Consider custom DoH servers from privacy-focused providers (NextDNS, Quad9, etc.) if query privacy is important.",
        Audit.IssueTypes.DnsNo53Block => "Create a firewall rule to block outbound UDP port 53 to Internet for all VLANs.",
        Audit.IssueTypes.DnsNoDotBlock => "Create a firewall rule to block outbound TCP port 853 to Internet.",
        Audit.IssueTypes.DnsNoDohBlock => "Create a firewall rule to block HTTPS to known DoH provider domains.",
        Audit.IssueTypes.DnsIsp => "Configure custom DNS servers or enable DoH with a privacy-focused provider.",
        Audit.IssueTypes.DnsWanMismatch => "Set WAN DNS servers to match your DoH provider.",
        Audit.IssueTypes.DnsWanNoStatic => "Configure static DNS on the WAN interface to use your DoH provider's servers.",
        Audit.IssueTypes.DnsDeviceMisconfigured => "Configure device DNS to point to the gateway.",
        Audit.IssueTypes.DnsDnatPartialCoverage => "Add DNAT rules for remaining networks or block DNS port 53 at firewall.",
        Audit.IssueTypes.DnsDnatSingleIp => "Configure DNAT rules to use network references or CIDR ranges for complete coverage.",
        Audit.IssueTypes.UpnpEnabled => "UPnP is acceptable on Home networks for gaming and media.",
        Audit.IssueTypes.UpnpNonHomeNetwork => "Disable UPnP or ensure it's only enabled for Home/Gaming networks.",
        Audit.IssueTypes.UpnpPrivilegedPort => "Review UPnP mappings - privileged ports should not be exposed via UPnP.",
        Audit.IssueTypes.UpnpPortsExposed => "Review UPnP mappings periodically in the UPnP Inspector.",
        Audit.IssueTypes.StaticPortForward => "Review static port forwards periodically to ensure they are still needed.",
        Audit.IssueTypes.StaticPrivilegedPort => "Ensure these privileged ports are intentionally exposed and properly secured.",
        Audit.IssueTypes.WanPassthroughVlan => "Keep each passthrough VLAN to the ISP service it carries, tagged only on that equipment's ports.",
        Audit.IssueTypes.PortAutomationTrustedNetwork => "Point the automation at a restricted network, and set ports on trusted networks by hand.",
        _ => "Review the configuration and apply security best practices."
    };
}

public class AuditOptions
{
    public bool IncludeFirewallRules { get; set; } = true;
    public bool IncludeVlanSecurity { get; set; } = true;
    public bool IncludePortSecurity { get; set; } = true;
    public bool IncludeDnsSecurity { get; set; } = true;
    public bool AllowAppleStreamingOnMainNetwork { get; set; } = false;
    public bool AllowAllStreamingOnMainNetwork { get; set; } = false;
    public bool AllowNameBrandTVsOnMainNetwork { get; set; } = false;
    public bool AllowAllTVsOnMainNetwork { get; set; } = false;
    public bool AllowMediaPlayersOnMainNetwork { get; set; } = false;
    public bool AllowPrintersOnMainNetwork { get; set; } = true;

    /// <summary>Vendors the site adds to the built-in cloud camera and security system list.</summary>
    public IReadOnlyList<string> CloudSecurityVendors { get; set; } = [];

    public bool IsScheduled { get; set; }

    /// <summary>
    /// Findings (<see cref="ChangeControl.ImpactAnalyzer.IssueKey"/>) a Change Control security regression alert already
    /// reported. This run's critical-findings and score-drop alerts leave them out.
    /// </summary>
    public IReadOnlySet<string>? AlertedFindingKeys { get; set; }

    /// <summary>The Change Control incident this run's alerts join (<see cref="ChangeControl.ChangeAlerts.IncidentKey"/>).</summary>
    public string? IncidentKey { get; set; }

    public List<int>? DnatExcludedVlanIds { get; set; }
    public List<int>? DohExcludedVlanIds { get; set; }
    public List<int>? DotDoqExcludedVlanIds { get; set; }
    public int? PiholeManagementPort { get; set; }
    public string? PiholeManagementUrl { get; set; }
    public List<string>? TrustedDnsRedirectTargets { get; set; }

    /// <summary>System setting: leave Guest and Hotspot networks out of DNS coverage checks and Fix it for me. Off by default.</summary>
    public const string NetworkPurposeOverridesKey = "audit:networkPurposeOverrides";

    public const string AllowGuestPublicDnsKey = "audit:allowGuestPublicDns";
    public bool AllowGuestPublicDns { get; set; }

    // Unused port detection thresholds
    public int UnusedPortInactivityDays { get; set; } = 15;
    public int NamedPortInactivityDays { get; set; } = 45;

    // Network purpose overrides (network ID -> NetworkPurpose enum name)
    public Dictionary<string, string>? NetworkPurposeOverrides { get; set; }
}

/// <summary>Whether an audit produced a score, or why it did not.</summary>
public enum AuditRunStatus
{
    /// <summary>The audit read the console and scored it.</summary>
    Completed,

    /// <summary>The console was not connected, or the connection dropped mid-read. Nothing was saved.</summary>
    ConsoleUnavailable,

    /// <summary>The audit threw. Nothing was saved.</summary>
    Failed
}

public class AuditResult
{
    /// <summary>Whether this result is a score. Only <see cref="AuditRunStatus.Completed"/> is saved.</summary>
    public AuditRunStatus RunStatus { get; set; } = AuditRunStatus.Completed;

    public int Score { get; set; }
    public string ScoreLabel { get; set; } = "";
    public string ScoreClass { get; set; } = "";
    public int CriticalCount { get; set; }
    public int WarningCount { get; set; }
    public int InfoCount { get; set; }
    public List<AuditIssue> Issues { get; set; } = new();
    public DateTime CompletedAt { get; set; }
    public AuditStatistics? Statistics { get; set; }
    public List<string> HardeningMeasures { get; set; } = new();
    public List<NetworkReference> Networks { get; set; } = new();
    public List<SwitchReference> Switches { get; set; } = new();
    public List<WirelessClientReference> WirelessClients { get; set; } = new();
    public List<OfflineClientReference> OfflineClients { get; set; } = new();
    public DnsSecurityReference? DnsSecurity { get; set; }
}

public class DnsSecurityReference
{
    public bool DohEnabled { get; set; }
    public string DohState { get; set; } = "disabled";
    public List<string> DohProviders { get; set; } = new();
    public List<string> DohConfigNames { get; set; } = new();
    public bool DnsLeakProtection { get; set; }
    public bool DotBlocked { get; set; }
    public bool DotProvidesFullCoverage { get; set; }
    public bool DoqBlocked { get; set; }
    public bool DoqProvidesFullCoverage { get; set; }
    public bool DohBypassBlocked { get; set; }
    /// <summary>True by default, so an audit stored before DoH coverage was tracked reads as it did.</summary>
    public bool DohProvidesFullCoverage { get; set; } = true;
    /// <summary>What a partial DoH block leaves open ("missing OpenDNS over IPv6"), or null.</summary>
    public string? DohGap { get; set; }
    /// <summary>Port 53 is blocked or redirected over IPv4 but not over IPv6.</summary>
    public bool DnsLeakPartial { get; set; }
    public bool Doh3Blocked { get; set; }
    public bool FullyProtected { get; set; }
    public List<string> WanDnsServers { get; set; } = new();
    public List<string?> WanDnsPtrResults { get; set; } = new();
    public bool WanDnsMatchesDoH { get; set; }
    public bool WanDnsOrderCorrect { get; set; } = true;
    public string? WanDnsProvider { get; set; }
    public string? ExpectedDnsProvider { get; set; }
    public List<string> InterfacesWithoutDns { get; set; } = new();
    public List<string> InterfacesWithMismatch { get; set; } = new();
    public List<string> MismatchedDnsServers { get; set; } = new();
    public List<string> MatchedDnsServers { get; set; } = new();
    public bool DeviceDnsPointsToGateway { get; set; } = true;
    public int TotalDevicesChecked { get; set; }
    public int DevicesWithCorrectDns { get; set; }
    public int DhcpDeviceCount { get; set; }
    public bool HasThirdPartyDns { get; set; }
    public bool IsPiholeDetected { get; set; }
    public string? ThirdPartyDnsProviderName { get; set; }
    public List<ThirdPartyDnsNetworkReference> ThirdPartyNetworks { get; set; } = new();

    // DNS Leak Protection Details
    public bool HasDns53BlockRule { get; set; }
    public bool Dns53ProvidesFullCoverage { get; set; }

    // DNAT DNS Coverage
    public bool HasDnatDnsRules { get; set; }
    public bool DnatProvidesFullCoverage { get; set; }
    public string? DnatRedirectTarget { get; set; }
    public List<string> DnatCoveredNetworks { get; set; } = new();
    public List<string> DnatUncoveredNetworks { get; set; } = new();
    /// <summary>
    /// Guest and Hotspot networks, whether or not Allow Guest / Hotspot Public DNS is on. Saved audits hold them under the JSON name.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("GuestPublicDnsNetworks")]
    public List<string> GuestNetworks { get; set; } = new();
}

public class ThirdPartyDnsNetworkReference
{
    public required string NetworkName { get; init; }
    public int VlanId { get; init; }
    public required string DnsServerIp { get; init; }
    public string? DnsProviderName { get; init; }
}

public class AuditStatistics
{
    public int TotalPorts { get; set; }
    public int ActivePorts { get; set; }
    public int DisabledPorts { get; set; }
    public int MacRestrictedPorts { get; set; }
    public int NetworkCount { get; set; }
    public int SwitchCount { get; set; }
}

public class AuditIssue
{
    /// <summary>The engine's issue type (IssueTypes); empty on synthetic issues.</summary>
    public string Type { get; set; } = "";
    public AuditModels.AuditSeverity Severity { get; set; }
    public string Category { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>
    /// Stable identity text for the dismissal key when <see cref="Description"/> carries live counts.
    /// </summary>
    public string? DismissalScope { get; set; }
    internal IReadOnlyList<(string SwitchMac, int Port, string NetworkId, int Vlan)>? AclAttachments { get; set; }
    /// <summary>The finding as an earlier version worded it, when acknowledgements saved there are keyed on that text.</summary>
    public string? EarlierText { get; set; }
    /// <summary>Who has the access the finding is about, when an acknowledgement covers only them (ModemAccessAnalyzer.AccessKey).</summary>
    public List<string>? Access { get; set; }
    /// <summary>The network a per-network finding is about, by id (Fix it for me passes it on).</summary>
    public string? NetworkId { get; set; }
    /// <summary>The audit worked out the network's purpose itself, so it may be wrong about it (VlanAnalyzer.IsInferredManagement).</summary>
    public bool PurposeInferred { get; set; }
    /// <summary>What Fix it for me fixes when it is not a network: a modem's address or a Wi-Fi network's id. Null for every other finding.</summary>
    public string? FixTarget { get; set; }
    public string Recommendation { get; set; } = "";
    public string? DeviceName { get; set; }
    public string? DeviceMac { get; set; }
    public string? Port { get; set; }
    public string? PortName { get; set; }
    public string? CurrentNetwork { get; set; }
    public int? CurrentVlan { get; set; }
    public string? RecommendedNetwork { get; set; }
    public int? RecommendedVlan { get; set; }
    public bool IsWireless { get; set; }
    public string? ClientName { get; set; }
    /// <summary>The finding's client has a name of its own, so one acknowledgement covers it on any AP, any band, and offline.</summary>
    public bool ClientNamed { get; set; }
    public string? ClientMac { get; set; }
    public string? AccessPoint { get; set; }
    public string? WifiBand { get; set; }
    /// <summary>
    /// Settings key for configurable device allowances (e.g., "printers", "streaming-devices")
    /// If set, UI shows a link to configure this setting
    /// </summary>
    public string? ConfigurableSetting { get; set; }

    /// <summary>
    /// Whether <see cref="ConfigurableSetting"/> is a hint to show, a sentence, rather than a device type's bare settings key ("smart-tvs").
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsSettingsHint => ConfigurableSetting?.Contains(' ') == true;

    /// <summary>A page that fixes the finding, shown as a button under the recommendation; null for none.</summary>
    public string? ActionHref { get; set; }

    /// <summary>The button's label, as the target page names the action.</summary>
    public string? ActionLabel { get; set; }

    /// <summary>
    /// Firewall/DNAT rules contributing partial coverage for this finding (with covered networks).
    /// Surfaced as a "Rules:" context line so users can see which rules drive the finding.
    /// </summary>
    public IReadOnlyList<AuditModels.CoveringRuleInfo>? CoveringRules { get; set; }
}

public class AuditSummary
{
    public int Score { get; set; }
    public int CriticalCount { get; set; }
    public int WarningCount { get; set; }
    public DateTime? LastAuditTime { get; set; }
    public List<AuditIssue> RecentIssues { get; set; } = new();
}

public class NetworkReference
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int VlanId { get; set; }
    public string? Subnet { get; set; }
    public string Purpose { get; set; } = "corporate";
}

public class SwitchReference
{
    public string Name { get; set; } = "";
    public string? Mac { get; set; }
    public string? Model { get; set; }
    public string? ModelName { get; set; }
    public string? DeviceType { get; set; }
    public bool IsGateway { get; set; }
    public bool IsAccessPoint { get; set; }
    public int MaxCustomMacAcls { get; set; }
    public List<PortReference> Ports { get; set; } = new();
}

public class PortReference
{
    public int PortIndex { get; set; }
    public string Name { get; set; } = "";
    public bool IsUp { get; set; }
    public int Speed { get; set; }
    public string Forward { get; set; } = "all";
    public bool IsUplink { get; set; }
    public bool IsWan { get; set; }
    internal string? NativeNetworkId { get; set; }
    public string? NativeNetwork { get; set; }
    public int? NativeVlan { get; set; }
    public List<string> ExcludedNetworks { get; set; } = new();
    public bool PortSecurityEnabled { get; set; }
    public List<string> PortSecurityMacs { get; set; } = new();

    /// <summary>
    /// MAC of the UniFi device this port is locked to (Lock Port to UniFi Device). Null when not locked.
    /// </summary>
    public string? LockedToDeviceMac { get; set; }

    /// <summary>
    /// Whether the port is locked to a UniFi device (Lock Port to UniFi Device).
    /// </summary>
    public bool IsLocked => !string.IsNullOrEmpty(LockedToDeviceMac);

    public bool Isolation { get; set; }
    public bool PoeEnabled { get; set; }
    public double PoePower { get; set; }
    public string? PoeMode { get; set; }
    /// <summary>
    /// Type of UniFi device connected to this port (e.g., "uap", "usw"). Null for regular clients.
    /// </summary>
    public string? ConnectedDeviceType { get; set; }

    /// <summary>
    /// 802.1X control mode: "auto", "mac_based", "force_authorized", "force_unauthorized", or null.
    /// </summary>
    public string? Dot1xCtrl { get; set; }
}

public class WirelessClientReference
{
    public string DisplayName { get; set; } = "";
    public string Mac { get; set; } = "";
    public string? AccessPointName { get; set; }
    public string? AccessPointMac { get; set; }
    public string? AccessPointModel { get; set; }
    public string? AccessPointModelName { get; set; }
    public string? NetworkName { get; set; }
    public int? VlanId { get; set; }
    public string DeviceCategory { get; set; } = "";
    public string? VendorName { get; set; }
    public int DetectionConfidence { get; set; }
    public bool IsIoT { get; set; }
    public bool IsCamera { get; set; }
}

public class OfflineClientReference
{
    public string DisplayName { get; set; } = "";
    public string? Mac { get; set; }
    public string? LastUplinkName { get; set; }
    public string? LastUplinkModelName { get; set; }
    public NetworkOptimizer.Audit.Models.NetworkInfo? LastNetwork { get; set; }
    public string DeviceCategory { get; set; } = "";
    public string LastSeenDisplay { get; set; } = "";
    public bool IsRecentlyActive { get; set; }
    public bool IsIoT { get; set; }
    public bool IsCamera { get; set; }
    public NetworkOptimizer.Audit.Models.DeviceDetectionResult Detection { get; set; } = null!;
}

/// <summary>
/// Row counts for the threat tables in a downloaded Security Audit PDF.
/// </summary>
public sealed record ThreatReportRows(int TopSources, int CategoryRows)
{
    /// <summary>System setting holding the Top Threat Sources row count.</summary>
    public const string TopSourcesSettingKey = "audit:pdfTopSourcesRows";

    /// <summary>System setting holding the rows per filter category.</summary>
    public const string CategoryRowsSettingKey = "audit:pdfCategoryRows";

    /// <summary>
    /// Row counts from stored setting values, clamped to 1..MaxRows. Unset or non-numeric values
    /// fall back to the defaults.
    /// </summary>
    public static ThreatReportRows FromSettings(string? topSources, string? categoryRows)
    {
        static int Parse(string? value, int fallback) =>
            int.TryParse(value, out var n) ? Math.Clamp(n, 1, Reports.ThreatSummaryData.MaxRows) : fallback;

        return new ThreatReportRows(
            Parse(topSources, Reports.ThreatSummaryData.DefaultTopSourcesRows),
            Parse(categoryRows, Reports.ThreatSummaryData.DefaultCategoryRows));
    }

    /// <summary>True when both counts match the stored PDF, so the stored copy can be served.</summary>
    public bool IsDefault =>
        TopSources == Reports.ThreatSummaryData.DefaultTopSourcesRows &&
        CategoryRows == Reports.ThreatSummaryData.DefaultCategoryRows;
}
