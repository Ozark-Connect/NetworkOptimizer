using System.Collections.Concurrent;
using NetworkOptimizer.Alerts.Events;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Monitoring.Probes;
using NetworkOptimizer.Storage.Models;

namespace NetworkOptimizer.Web.Services.Monitoring;

/// <summary>
/// Watches latency-tier probe results for state transitions (up→down, down→up,
/// sustained packet loss) and publishes AlertEvents to the existing alert bus.
/// In-memory state only; on app restart we re-learn each target's state from the
/// next few probe cycles, which means a target that was down before restart will
/// re-emit a target_offline on the first failed probe after restart. That's the
/// right behavior - users want to be told if monitoring restarts and something is
/// still broken.
///
/// Thresholds are intentionally simple: 3 consecutive failures = offline, 3
/// consecutive successes after offline = recovered. Sustained-loss detection
/// looks for ≥30% loss across the trailing window. No flapping suppression
/// beyond the consecutive-failure threshold; AlertCooldownTracker upstream
/// already handles repeat-event suppression.
///
/// Per-target events are published for Fabric and Custom targets only. The WAN-facing
/// categories (access ISP, transit, internet, legacy WAN) fail together when the connection
/// does, so their per-target state feeds <see cref="WanOutageEvaluator"/> - which publishes
/// one per-WAN outage alert instead of one alert per target - while the state machine here
/// keeps running unchanged underneath for all types.
/// </summary>
public class MonitoringAlertEvaluator
{
    private const string OfflineEventType = "monitoring.target_offline";
    private const string RecoveredEventType = "monitoring.target_recovered";
    private const int FailuresToDeclareOffline = 3;
    private const int SuccessesToDeclareRecovered = 3;
    private const double SustainedLossThresholdPercent = 30.0;
    private const int LossWindowSize = 5;

    private readonly IAlertEventBus _eventBus;
    private readonly ILogger<MonitoringAlertEvaluator> _logger;
    private readonly DeviceTransitionTracker _transitions;
    private readonly WanOutageEvaluator _wanOutages;
    private readonly DeviceOfflineDeduplicator _dedup;
    private readonly Firmware.RolloutSuppressionRegistry? _rolloutWindows;
    private readonly LanHealth.LanLinkFaults? _lanFaults;
    private readonly ConcurrentDictionary<string, TargetAlertState> _states = new();
    // Latest fabric probe per device, by normalized MAC, from either vantage (server or agent).
    private readonly ConcurrentDictionary<string, (DateTime At, bool Success)> _fabricByMac = new();
    private readonly string _siteSuffix;
    private readonly string _siteSlug;
    private readonly OpenAlertSeed _openAtStart;

    /// <param name="siteSlug">
    /// Site this instance evaluates for (one instance per site, owned by
    /// <see cref="MonitoringAlertRegistry"/> - target ids repeat across sites, so
    /// state must not be shared). Non-default sites get their slug appended to
    /// alert titles; the default site reads exactly as before.
    /// </param>
    /// <param name="scopeFactory">Reads targets still offline before a restart, so their recovery is published.</param>
    public MonitoringAlertEvaluator(IAlertEventBus eventBus, ILogger<MonitoringAlertEvaluator> logger,
        DeviceTransitionTracker transitions, WanOutageEvaluator wanOutages,
        DeviceOfflineDeduplicator dedup,
        string siteSlug = SiteManagementService.DefaultSiteSlug,
        Firmware.RolloutSuppressionRegistry? rolloutWindows = null,
        IServiceScopeFactory? scopeFactory = null,
        LanHealth.LanLinkFaults? lanFaults = null)
    {
        _lanFaults = lanFaults;
        _openAtStart = new OpenAlertSeed(scopeFactory, siteSlug ?? SiteManagementService.DefaultSiteSlug,
            [OfflineEventType], a => OpenAlertSeed.Context(a, "target_id"), logger);
        _eventBus = eventBus;
        _logger = logger;
        _transitions = transitions;
        _wanOutages = wanOutages;
        _dedup = dedup;
        _rolloutWindows = rolloutWindows;
        _siteSlug = siteSlug ?? SiteManagementService.DefaultSiteSlug;
        _siteSuffix = string.IsNullOrEmpty(siteSlug) || siteSlug == SiteManagementService.DefaultSiteSlug
            ? "" : $" (site {siteSlug})";
    }

    /// <summary>
    /// Whether the device's fabric target answered its latest probe, or null when it has no enabled
    /// fabric target or the latest result is older than <paramref name="maxAge"/>.
    /// </summary>
    public bool? FabricReachable(string deviceMac, TimeSpan maxAge, DateTime now) =>
        _fabricByMac.TryGetValue(DeviceOfflineDeduplicator.NormalizeMac(deviceMac), out var latest) && now - latest.At <= maxAge
            ? latest.Success
            : null;

    /// <summary>Whether a WAN's outage is open or confirming; null names the primary (see <see cref="WanOutageEvaluator.IsOutageOpen"/>).</summary>
    public bool IsWanOutageOpen(string? wanKey) => _wanOutages.IsOutageOpen(wanKey);

    public async ValueTask EvaluateAsync(MonitoringTarget target, PingProbeResult result, CancellationToken ct = default)
    {
        if (target.TargetType == MonitoringTargetType.Fabric && !string.IsNullOrWhiteSpace(target.DeviceMac))
            _fabricByMac[DeviceOfflineDeduplicator.NormalizeMac(target.DeviceMac)] = (DateTime.UtcNow, result.Success);

        var open = await _openAtStart.OpenAsync();
        // A target still offline before a restart starts offline, so its recovery is published.
        var state = _states.GetOrAdd(target.TargetId, id =>
        {
            var wasOpen = open.Take(OfflineEventType, id) != null;
            return new TargetAlertState { IsOffline = wasOpen, OfflinePublished = wasOpen };
        });
        var publishPerTarget = !WanOutageEvaluator.Covers(target);

        await EvaluatePerTargetAsync(target, result, state, publishPerTarget, ct);

        if (!publishPerTarget)
        {
            _wanOutages.RecordTargetState(target, result.Vantage.Id, state.IsOffline, state.IsLossy, state.ConsecutiveFailures);
            await _wanOutages.EvaluateAsync(ct);
        }
    }

    private async ValueTask EvaluatePerTargetAsync(MonitoringTarget target, PingProbeResult result,
        TargetAlertState state, bool publishPerTarget, CancellationToken ct)
    {
        if (result.Success)
        {
            state.ConsecutiveFailures = 0;
            state.ConsecutiveSuccesses++;
            state.TransitionSuppressionLogged = false;
            state.LossWindow.Enqueue(result.LossPercent);
            while (state.LossWindow.Count > LossWindowSize) state.LossWindow.Dequeue();

            if (state.IsOffline && state.ConsecutiveSuccesses >= SuccessesToDeclareRecovered)
            {
                state.IsOffline = false;
                var published = state.OfflinePublished;
                state.OfflinePublished = false;
                if (publishPerTarget)
                {
                    // Only the recovery of an alert published here: device.recovered closes device.offline.
                    if (published)
                        await _eventBus.PublishAsync(BuildRecoveredEvent(target, result), ct);
                    else
                        _logger.LogDebug("Not publishing target_recovered for {Target}: its target_offline was suppressed", target.Name);
                }
            }

            // Sustained-loss detection only matters while the target is nominally up.
            var avgLoss = state.LossWindow.Count > 0 ? state.LossWindow.Average() : 0;
            if (!state.IsOffline && state.LossWindow.Count >= LossWindowSize)
            {
                // Not marked lossy inside a planned window, so loss that outlasts the window still alerts.
                if (!state.IsLossy && avgLoss >= SustainedLossThresholdPercent && InPlannedWindow(target))
                {
                    _logger.LogDebug("Not declaring {Target} lossy: its device is inside a planned restart window", target.Name);
                }
                else if (!state.IsLossy && avgLoss >= SustainedLossThresholdPercent)
                {
                    state.IsLossy = true;
                    // One alert per fault: LAN Health's link alert already names it when the device's uplink is flapping.
                    if (target.TargetType == MonitoringTargetType.Fabric && _lanFaults?.Has(_siteSlug, target.DeviceMac) == true)
                        _logger.LogInformation("Suppressing target_sustained_loss for {Target}: its uplink has an open LAN Health alert", target.Name);
                    else if (publishPerTarget)
                        await _eventBus.PublishAsync(BuildSustainedLossEvent(target, avgLoss), ct);
                }
                else if (state.IsLossy && avgLoss < SustainedLossThresholdPercent / 2)
                {
                    // Hysteresis: only clear lossy state when loss drops well below the threshold
                    // so we don't flap on borderline averages.
                    state.IsLossy = false;
                }
            }
        }
        else
        {
            state.ConsecutiveSuccesses = 0;
            state.ConsecutiveFailures++;

            if (!state.IsOffline && state.ConsecutiveFailures >= FailuresToDeclareOffline)
            {
                // A device that UniFi reports as upgrading or provisioning stops answering because
                // someone asked it to. Stay silent for the transition, and deliberately leave
                // IsOffline unset: failures keep accruing, so the moment the device is no longer
                // in that state the next failed probe alerts immediately. Nothing is lost, and no
                // "recovered" event fires for an outage that was never announced.
                if (_transitions.IsInKnownTransition(_siteSlug, target.DeviceMac, DateTime.UtcNow))
                {
                    if (!state.TransitionSuppressionLogged)
                    {
                        state.TransitionSuppressionLogged = true;
                        _logger.LogDebug(
                            "Not declaring {Target} offline: UniFi reports its device ({Mac}) mid-transition (upgrade or provisioning)",
                            target.Name, target.DeviceMac);
                    }
                    return;
                }

                if (_rolloutWindows?.IsSiteActiveRollout(_siteSlug, DateTime.UtcNow) == true)
                {
                    _logger.LogDebug(
                        "Not declaring {Target} offline: a firmware rollout is in progress on site {Site}",
                        target.Name, _siteSlug);
                    return;
                }

                // A planned outage on the device or above it (a Device Restart, a rollout step): the same
                // silence as an upgrade, and the next failed probe alerts once the window closes.
                if (InPlannedWindow(target))
                {
                    _logger.LogDebug("Not declaring {Target} offline: its device is inside a planned restart window", target.Name);
                    return;
                }

                state.IsOffline = true;
                state.IsLossy = false; // offline supersedes lossy
                state.LossWindow.Clear();
                state.TransitionSuppressionLogged = false;
                if (publishPerTarget)
                {
                    if (target.TargetType == MonitoringTargetType.Fabric
                        && !_dedup.TryClaimSlot(target.DeviceMac, DateTime.UtcNow))
                    {
                        _logger.LogDebug(
                            "Suppressing target_offline for {Target}: device.offline already fired for the same device",
                            target.Name);
                    }
                    else
                    {
                        state.OfflinePublished = true;
                        await _eventBus.PublishAsync(BuildOfflineEvent(target), ct);
                    }
                }
            }
        }
    }

    /// <summary>
    /// A target inside a planned outage: a fabric target whose device is in a window (Device Restart marks it and
    /// everything below it), or a local Custom target while a Device Restart is under way on the site.
    /// </summary>
    private bool InPlannedWindow(MonitoringTarget target)
    {
        if (_rolloutWindows == null) return false;
        var now = DateTime.UtcNow;
        return target.TargetType switch
        {
            MonitoringTargetType.Fabric => _rolloutWindows.IsInRolloutWindow(_siteSlug, target.DeviceMac, now),
            MonitoringTargetType.Custom => LocalTargetResolver.IsLocal(target) && _rolloutWindows.IsInRestartWindow(_siteSlug, now),
            _ => false
        };
    }

    private AlertEvent BuildOfflineEvent(MonitoringTarget target) => new()
    {
        EventType = OfflineEventType,
        Source = "monitoring",
        // A far transit hop going dark is a path event past the near transit, not something to act on.
        Severity = target.IsFarTransit ? AlertSeverity.Info : TargetSeverity(target.TargetType, isOffline: true),
        Title = $"{target.Name} is offline{_siteSuffix}",
        Message = $"Monitoring target {target.Name} ({target.Address}) failed {FailuresToDeclareOffline} consecutive {target.ProbeMode.ToString().ToUpperInvariant()} probes.",
        DeviceId = target.DeviceMac,
        DeviceName = target.Name,
        DeviceIp = target.Address,
        SourceUrl = TargetSourceUrl(target, DateTime.UtcNow),
        Tags = ["monitoring", target.TargetType.ToString().ToLowerInvariant()],
        Context = new Dictionary<string, string>
        {
            ["target_id"] = target.TargetId,
            ["target_type"] = target.TargetType.ToString(),
            ["probe_mode"] = target.ProbeMode.ToString()
        }
    };

    private AlertEvent BuildRecoveredEvent(MonitoringTarget target, PingProbeResult result) => new()
    {
        EventType = RecoveredEventType,
        Source = "monitoring",
        Severity = AlertSeverity.Info,
        Title = $"{target.Name} is back online{_siteSuffix}",
        Message = $"Monitoring target {target.Name} ({target.Address}) recovered after {SuccessesToDeclareRecovered} consecutive successful probes. RTT {result.RttAvgMs:0.#} ms.",
        DeviceId = target.DeviceMac,
        DeviceName = target.Name,
        DeviceIp = target.Address,
        MetricValue = result.RttAvgMs,
        SourceUrl = TargetSourceUrl(target, DateTime.UtcNow),
        Tags = ["monitoring", target.TargetType.ToString().ToLowerInvariant()],
        Context = new Dictionary<string, string>
        {
            ["target_id"] = target.TargetId,
            ["target_type"] = target.TargetType.ToString()
        }
    };

    private AlertEvent BuildSustainedLossEvent(MonitoringTarget target, double avgLossPercent) => new()
    {
        EventType = "monitoring.target_sustained_loss",
        Source = "monitoring",
        Severity = TargetSeverity(target.TargetType, isOffline: false),
        Title = $"{target.Name} packet loss{_siteSuffix}",
        Message = $"Monitoring target {target.Name} ({target.Address}) averaged {avgLossPercent:0.#}% packet loss over the last {LossWindowSize} probes.",
        DeviceId = target.DeviceMac,
        DeviceName = target.Name,
        DeviceIp = target.Address,
        MetricValue = avgLossPercent,
        ThresholdValue = SustainedLossThresholdPercent,
        SourceUrl = TargetSourceUrl(target, DateTime.UtcNow),
        Tags = ["monitoring", "packet-loss", target.TargetType.ToString().ToLowerInvariant()],
        Context = new Dictionary<string, string>
        {
            ["target_id"] = target.TargetId,
            ["target_type"] = target.TargetType.ToString()
        }
    };

    /// <summary>
    /// Where the alert takes you: the Network Performance chart, on this target's own category
    /// and parked at the moment the alert fired, rather than the tab's default view of now. The
    /// analysis page reads all three from the link. WAN-scoped targets carry their WAN too, so a
    /// secondary WAN's alert does not open on the primary's chart.
    /// </summary>
    private static string TargetSourceUrl(MonitoringTarget target, DateTime firedAt)
    {
        var category = MonitoringLinks.CategoryFor(target.TargetType);
        var at = new DateTimeOffset(DateTime.SpecifyKind(firedAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        var url = $"/monitoring?tab=performance&category={category}&at={at}";
        // A LAN target is not reached over any one WAN, so it asks for all of them rather than
        // arriving narrowed to whichever WAN the analysis filter happened to be left on - the same
        // choice the page's own LAN jump makes. A stamped target names its WAN.
        // Fabric, and any unpinned custom target, are not reached over one WAN. Naming none left
        // the page on whichever WAN its filter was last set to, which is a different target's path.
        if (target.TargetType == MonitoringTargetType.Fabric
            || (category == MonitoringLinks.CustomCategory && MonitoringTarget.IsUnpinned(target.WanInterface)))
            return $"{url}&wan={LiveWanScope.AllWansToken}";
        return MonitoringTarget.IsUnpinned(target.WanInterface)
            ? url
            : $"{url}&wan={Uri.EscapeDataString(target.WanInterface!)}";
    }

    /// <summary>
    /// WAN/access-ISP/transit failures are user-impacting and rate as Critical. Fabric
    /// targets overlap with existing device-down detection, so Warning. Custom user
    /// targets default to Warning - the user opted in to monitor them, but we don't
    /// know how important they are.
    /// </summary>
    private static AlertSeverity TargetSeverity(MonitoringTargetType type, bool isOffline) => type switch
    {
        MonitoringTargetType.Wan => isOffline ? AlertSeverity.Critical : AlertSeverity.Warning,
        MonitoringTargetType.InternetService => isOffline ? AlertSeverity.Critical : AlertSeverity.Warning,
        MonitoringTargetType.AccessIsp => isOffline ? AlertSeverity.Critical : AlertSeverity.Warning,
        MonitoringTargetType.Transit => isOffline ? AlertSeverity.Warning : AlertSeverity.Info,
        MonitoringTargetType.Fabric => AlertSeverity.Warning,
        _ => AlertSeverity.Warning
    };

    private class TargetAlertState
    {
        public int ConsecutiveFailures;
        public int ConsecutiveSuccesses;
        public bool IsOffline;

        /// <summary>target_offline published, or open at start-up: its recovery is this evaluator's to publish.</summary>
        public bool OfflinePublished;

        public bool IsLossy;

        /// <summary>Keeps the mid-transition explanation to one log line per outage, not one per probe.</summary>
        public bool TransitionSuppressionLogged;

        public Queue<double> LossWindow { get; } = new();
    }
}
