using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NetworkOptimizer.Alerts.Delivery;
using NetworkOptimizer.Alerts.Events;
using NetworkOptimizer.Alerts.Interfaces;
using NetworkOptimizer.Alerts.Models;
using NetworkOptimizer.Core;
using NetworkOptimizer.Core.Helpers;

namespace NetworkOptimizer.Alerts;

/// <summary>
/// Background service that consumes alert events from the event bus,
/// evaluates them against configured rules, persists history,
/// correlates into incidents, and dispatches to delivery channels.
/// </summary>
public class AlertProcessingService : BackgroundService
{
    private readonly ILogger<AlertProcessingService> _logger;
    private readonly IAlertEventBus _eventBus;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AlertRuleEvaluator _ruleEvaluator;
    private readonly AlertCorrelationService _correlationService;
    private readonly IEnumerable<IAlertDeliveryChannel> _deliveryChannels;
    private readonly AlertCooldownTracker _cooldownTracker;
    private readonly IAlertSiteNameResolver _siteNameResolver;
    private readonly NetworkOptimizer.Core.ISiteWorkGate? _siteWorkGate;
    private readonly INotificationTimeZoneResolver? _timeZones;
    private readonly string? _appBaseUrl;

    // In-memory rule cache (refreshed periodically)
    // Enabled rules cached per originating site ("" = default/main). Site DBs have
    // independent rule id sequences, so caches must never be shared across sites.
    private readonly ConcurrentDictionary<string, (List<AlertRule> Rules, DateTime CachedAt)> _rulesBySite = new();
    private static readonly TimeSpan RuleCacheDuration = TimeSpan.FromSeconds(60);
    private DateTime _lastCooldownCleanup = DateTime.UtcNow;
    private static readonly TimeSpan CooldownCleanupInterval = TimeSpan.FromMinutes(30);

    public AlertProcessingService(
        ILogger<AlertProcessingService> logger,
        IAlertEventBus eventBus,
        IServiceScopeFactory scopeFactory,
        AlertRuleEvaluator ruleEvaluator,
        AlertCorrelationService correlationService,
        IEnumerable<IAlertDeliveryChannel> deliveryChannels,
        AlertCooldownTracker cooldownTracker,
        IAlertSiteNameResolver siteNameResolver,
        IConfiguration configuration,
        NetworkOptimizer.Core.ISiteWorkGate? siteWorkGate = null,
        INotificationTimeZoneResolver? timeZones = null)
    {
        _siteWorkGate = siteWorkGate;
        _timeZones = timeZones;
        _logger = logger;
        _eventBus = eventBus;
        _scopeFactory = scopeFactory;
        _ruleEvaluator = ruleEvaluator;
        _correlationService = correlationService;
        _deliveryChannels = deliveryChannels;
        _cooldownTracker = cooldownTracker;
        _siteNameResolver = siteNameResolver;

        // Build base URL using same priority as canonical host redirect in Program.cs:
        // REVERSE_PROXIED_HOST_NAME (https) > HOST_NAME (http:8042) > HOST_IP (http:8042)
        var reverseProxy = configuration["REVERSE_PROXIED_HOST_NAME"];
        var hostName = configuration["HOST_NAME"];
        var hostIp = configuration["HOST_IP"];

        if (!string.IsNullOrEmpty(reverseProxy))
            _appBaseUrl = $"https://{NetworkUtilities.ComposeAuthority(reverseProxy, configuration["REVERSE_PROXIED_PORT"], defaultPort: 443)}";
        else if (!string.IsNullOrEmpty(hostName))
            _appBaseUrl = $"http://{hostName}:8042";
        else if (!string.IsNullOrEmpty(hostIp))
            _appBaseUrl = $"http://{hostIp}:8042";
        else
        {
            var detectedIp = NetworkUtilities.DetectLocalIpFromInterfaces();
            if (!string.IsNullOrEmpty(detectedIp))
                _appBaseUrl = $"http://{detectedIp}:8042";
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Alert processing service started");

        try
        {
            await foreach (var alertEvent in _eventBus.ConsumeAsync(stoppingToken))
            {
                try
                {
                    await ProcessEventAsync(alertEvent, stoppingToken);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to process alert event {EventType}", alertEvent.EventType);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown
        }

        _logger.LogInformation("Alert processing service stopped");
    }

    /// <summary>Whether background work may run for a site; no gate wired means yes (fail-open).</summary>
    private bool MayRunForSite(string? siteKey) => _siteWorkGate?.IsSiteOperational(siteKey) ?? true;

    /// <summary>
    /// The event with the default site as a null slug, whichever form the publisher used. Kept as
    /// "main", delivery added the main-site channels a second time (they are the site's own) and
    /// labeled the copy "[main]".
    /// </summary>
    internal static AlertEvent WithDefaultSiteAsNull(AlertEvent alertEvent) =>
        string.Equals(alertEvent.SiteSlug, SiteSlugs.Default, StringComparison.OrdinalIgnoreCase)
            ? alertEvent with { SiteSlug = null }
            : alertEvent;

    private async Task ProcessEventAsync(AlertEvent alertEvent, CancellationToken cancellationToken)
    {
        alertEvent = WithDefaultSiteAsNull(alertEvent);

        // Delivery is outbound and user-visible, so a site licensing has closed raises nothing.
        // Checked before the scope is created: no rules read, no history written, no notification.
        if (!MayRunForSite(alertEvent.SiteSlug))
        {
            _logger.LogDebug("Skipping alert {EventType} for non-operational site {Site}",
                alertEvent.EventType, string.IsNullOrEmpty(alertEvent.SiteSlug) ? SiteSlugs.Default : alertEvent.SiteSlug);
            return;
        }

        using var scope = _scopeFactory.CreateScope();
        // Pin the scope to the site this alert came from BEFORE the repository resolves its
        // DbContext, so rules and history read/write that site's database. A null slug is
        // the default (main) site, so single-site installs are unaffected.
        scope.ServiceProvider.GetRequiredService<IAlertSiteScope>().UseSite(alertEvent.SiteSlug);
        var repository = scope.ServiceProvider.GetRequiredService<IAlertRepository>();

        // Close whatever this event supersedes before any rule is consulted, so an install with
        // no rule for the recovery event still gets its open alerts closed.
        await ResolveSupersededAlertsAsync(alertEvent, repository, cancellationToken);
        if (alertEvent.ResolveOnly) return;

        var siteKey = alertEvent.SiteSlug ?? "";
        var rules = await GetRulesAsync(repository, siteKey, cancellationToken);

        // Periodic cooldown cleanup to prevent unbounded growth
        if ((DateTime.UtcNow - _lastCooldownCleanup) > CooldownCleanupInterval)
        {
            CleanupCooldowns();
            _lastCooldownCleanup = DateTime.UtcNow;
        }

        // Evaluate event against this site's rules
        var matchingRules = _ruleEvaluator.Evaluate(alertEvent, rules);
        if (matchingRules.Count == 0)
        {
            _logger.LogDebug("No matching rules for event {EventType} (site {Site})",
                alertEvent.EventType, siteKey.Length == 0 ? SiteSlugs.Default : siteKey);
            return;
        }

        foreach (var rule in matchingRules)
        {
            try
            {
                _ruleEvaluator.RecordFired(rule, alertEvent);
                await ProcessRuleMatchAsync(alertEvent, rule, repository, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to process rule {RuleId} for event {EventType}", rule.Id, alertEvent.EventType);
            }
        }
    }

    // --- WAN outage alerts: one of the open/close families, unlike the rest of the alert catalog ---
    //
    // The three monitoring.wan_* event types maintain at most one open alert per (WAN, kind).
    // A WAN raises a partial outage while part of the path out is unreachable but traffic still
    // flows, and a total outage once the whole WAN is confirmed down; "all-wans" is the site-level
    // rollup raised when every WAN is out at once. Both kinds close themselves: monitoring.wan_recovered
    // closes the WAN's open outage alerts (and invalidates any rollup, since a rollup asserts that
    // every WAN was out), and a confirmed total outage supersedes the partial it grew out of rather
    // than stacking a second open alert on the same WAN.
    //
    // Per-target monitoring alerts (monitoring.target_offline and friends) have no such pairing and
    // stay open until a user resolves them, so this closing step applies only to the families that
    // do: monitoring.wan_* here, and starlink.*, the WAN link speed, AP Agent, and rollout pairs below.

    internal const string WanOutageEventType = "monitoring.wan_outage";
    internal const string WanOutagePartialEventType = "monitoring.wan_outage_partial";
    internal const string WanRecoveredEventType = "monitoring.wan_recovered";

    /// <summary>DeviceId carried by the site-level rollup alert, instead of a single WAN's key.</summary>
    internal const string AllWansDeviceId = "all-wans";

    /// <summary>
    /// Decides which open alerts an incoming event closes: each entry is the set of event types to
    /// resolve for one DeviceId, or for EVERY device when the DeviceId is null. Empty for every
    /// event outside the WAN outage family.
    /// </summary>
    internal static List<(string[] EventTypes, string? DeviceId)> GetWanAlertsToResolve(string eventType, string? deviceId)
    {
        var targets = new List<(string[] EventTypes, string? DeviceId)>();
        var wanKey = deviceId?.Trim();

        // The site rollup supersedes every per-WAN alert: it says the whole site is down, which
        // is the same outage those alerts were each describing a piece of.
        if (eventType == WanOutageEventType && wanKey == AllWansDeviceId)
        {
            targets.Add(([WanOutageEventType, WanOutagePartialEventType], null));
            return targets;
        }

        if (eventType == WanRecoveredEventType)
        {
            // A recovery closes this WAN's own outage alerts, whichever kind is open...
            if (!string.IsNullOrEmpty(wanKey))
                targets.Add(([WanOutageEventType, WanOutagePartialEventType], wanKey));

            // ...and invalidates the site rollup, which claimed every WAN was out.
            targets.Add(([WanOutageEventType], AllWansDeviceId));
        }
        else if (eventType == WanOutageEventType && !string.IsNullOrEmpty(wanKey) && wanKey != AllWansDeviceId)
        {
            // The total outage supersedes the partial that preceded it on the same WAN.
            targets.Add(([WanOutagePartialEventType], wanKey));
        }

        return targets;
    }

    // --- Starlink dish alerts: an open/close family ---
    //
    // The dish poll keeps at most one open alert per (dish, condition). A condition that is
    // already alerting republishes only on new evidence, and a starlink.recovered event names the
    // condition it closes in its context, so a dish that clears its obstruction keeps whatever
    // other alert it still has open.

    internal const string StarlinkRecoveredEventType = "starlink.recovered";

    /// <summary>
    /// Context key on a starlink.recovered event naming the event type it closes. Written by
    /// StarlinkAlertEvaluator.RecoveredTypeKey, which lives in the Web project and so cannot be
    /// shared with this one; the two must stay in step.
    /// </summary>
    internal const string StarlinkRecoveredTypeKey = "recovered_type";

    private const string StarlinkEventPrefix = "starlink.";

    /// <summary>
    /// Which open Starlink alerts an incoming starlink.* event closes. A recovery closes the one
    /// condition it names on that dish; any other Starlink event supersedes the open alert of its
    /// own type on the same dish, which is what keeps one condition to one open alert. Empty for
    /// every event outside the family, and for one carrying no dish.
    /// </summary>
    internal static List<(string[] EventTypes, string? DeviceId)> GetStarlinkAlertsToResolve(
        string eventType, string? deviceId, IReadOnlyDictionary<string, string>? context)
    {
        var targets = new List<(string[] EventTypes, string? DeviceId)>();
        var dishId = deviceId?.Trim();
        if (string.IsNullOrEmpty(dishId) || !eventType.StartsWith(StarlinkEventPrefix, StringComparison.Ordinal))
            return targets;

        if (eventType == StarlinkRecoveredEventType)
        {
            if (context != null
                && context.TryGetValue(StarlinkRecoveredTypeKey, out var recovered)
                && !string.IsNullOrWhiteSpace(recovered))
            {
                targets.Add(([recovered], dishId));
            }
            return targets;
        }

        targets.Add(([eventType], dishId));
        return targets;
    }

    // --- WAN link speed alerts: an open/close pair ---
    //
    // At most one open alert per gateway WAN port. A recovery closes it, and a re-publish (new
    // evidence, e.g. a further downshift) supersedes it, so its rule needs cooldown 0 like Starlink's.

    internal const string WanLinkSpeedDegradedEventType = "wan.link_speed_degraded";
    internal const string WanLinkSpeedRecoveredEventType = "wan.link_speed_recovered";

    /// <summary>
    /// Which open WAN link speed alerts an incoming event closes: the degraded alert on the same
    /// port (DeviceId), for both the recovery and a re-publish. Empty for every other event.
    /// </summary>
    internal static List<(string[] EventTypes, string? DeviceId)> GetWanLinkSpeedAlertsToResolve(string eventType, string? deviceId)
    {
        var targets = new List<(string[] EventTypes, string? DeviceId)>();
        var portKey = deviceId?.Trim();
        if (string.IsNullOrEmpty(portKey)) return targets;
        if (eventType is WanLinkSpeedDegradedEventType or WanLinkSpeedRecoveredEventType)
            targets.Add(([WanLinkSpeedDegradedEventType], portKey));
        return targets;
    }

    // --- AP Agent deployment: an open/close pair per access point ---

    internal const string ApAgentDeployFailedEventType = "monitoring.ap_agent_deploy_failed";
    internal const string ApAgentRecoveredEventType = "monitoring.ap_agent_recovered";

    /// <summary>
    /// Which open AP Agent alerts an incoming event closes: the failure on the same access point
    /// (DeviceId), for the recovery. Empty for every other event.
    /// </summary>
    internal static List<(string[] EventTypes, string? DeviceId)> GetApAgentAlertsToResolve(string eventType, string? deviceId)
    {
        var targets = new List<(string[] EventTypes, string? DeviceId)>();
        var mac = deviceId?.Trim();
        if (eventType == ApAgentRecoveredEventType && !string.IsNullOrEmpty(mac))
            targets.Add(([ApAgentDeployFailedEventType], mac));
        return targets;
    }

    // --- Firmware Rollout: an open/close pair ---
    //
    // A site runs one rollout at a time, and its Started alert carries no device, so the Completed
    // event closes every open Started alert on the site.

    internal const string RolloutStartedEventType = "rollout.started";
    internal const string RolloutCompletedEventType = "rollout.completed";

    /// <summary>
    /// Alerts their closing event resolves even when someone acknowledged them: a finished rollout is over whoever
    /// saw it. Every other type closes only while still active.
    /// </summary>
    internal static readonly IReadOnlySet<string> ResolvesWhenAcknowledged = new HashSet<string> { RolloutStartedEventType };

    /// <summary>
    /// Which open rollout alerts an incoming event closes: every open Started alert, for the
    /// Completed event. Empty for every other event.
    /// </summary>
    internal static List<(string[] EventTypes, string? DeviceId)> GetRolloutAlertsToResolve(string eventType)
    {
        var targets = new List<(string[] EventTypes, string? DeviceId)>();
        if (eventType == RolloutCompletedEventType)
            targets.Add(([RolloutStartedEventType], null));
        return targets;
    }

    /// <summary>
    /// Closes the open alerts this event supersedes and re-derives the status of any incident they
    /// belonged to. Failures are logged and swallowed: resolution is housekeeping and must never
    /// stop the event from being processed into an alert.
    /// </summary>
    internal async Task ResolveSupersededAlertsAsync(
        AlertEvent alertEvent,
        IAlertRepository repository,
        CancellationToken cancellationToken)
    {
        var targets = GetWanAlertsToResolve(alertEvent.EventType, alertEvent.DeviceId);
        targets.AddRange(GetStarlinkAlertsToResolve(
            alertEvent.EventType, alertEvent.DeviceId, alertEvent.Context));
        targets.AddRange(GetWanLinkSpeedAlertsToResolve(alertEvent.EventType, alertEvent.DeviceId));
        targets.AddRange(GetApAgentAlertsToResolve(alertEvent.EventType, alertEvent.DeviceId));
        targets.AddRange(GetRolloutAlertsToResolve(alertEvent.EventType));
        if (targets.Count == 0)
            return;

        try
        {
            foreach (var (eventTypes, deviceId) in targets)
            {
                var resolved = deviceId == null
                    ? eventTypes.All(ResolvesWhenAcknowledged.Contains)
                        ? await repository.ResolveOpenAlertsAnyDeviceAsync(eventTypes, cancellationToken)
                        : await repository.ResolveActiveAlertsAnyDeviceAsync(eventTypes, cancellationToken)
                    : await repository.ResolveActiveAlertsAsync(eventTypes, deviceId, cancellationToken);
                if (resolved.Count == 0)
                    continue;

                _logger.LogDebug("Closed {Count} open alert(s) for {DeviceId} on {EventType}",
                    resolved.Count, deviceId, alertEvent.EventType);

                foreach (var alert in resolved)
                    await AlertCorrelationService.RecalculateIncidentStatusAsync(alert, repository, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to close open alerts for event {EventType} ({DeviceId})",
                alertEvent.EventType, alertEvent.DeviceId);
        }
    }

    private async Task ProcessRuleMatchAsync(
        AlertEvent alertEvent,
        AlertRule rule,
        IAlertRepository repository,
        CancellationToken cancellationToken)
    {
        // Create history entry
        var historyEntry = new AlertHistoryEntry
        {
            EventType = alertEvent.EventType,
            Severity = alertEvent.Severity,
            Source = alertEvent.Source,
            Title = alertEvent.Title,
            Message = alertEvent.Message,
            DeviceId = alertEvent.DeviceId,
            DeviceName = alertEvent.DeviceName,
            DeviceIp = alertEvent.DeviceIp,
            SourceUrl = ResolveSourceUrl(alertEvent.SourceUrl, alertEvent.SiteSlug),
            RuleId = rule.Id,
            TriggeredAt = DateTime.UtcNow,
            ContextJson = alertEvent.Context.Count > 0
                ? JsonSerializer.Serialize(alertEvent.Context)
                : null
        };

        await repository.SaveAlertAsync(historyEntry, cancellationToken);

        // Correlate into incidents
        var correlation = await _correlationService.CorrelateWithOutcomeAsync(alertEvent, historyEntry, repository, cancellationToken);

        // Persist incident correlation even for digest-only rules
        if (historyEntry.IncidentId.HasValue)
        {
            await repository.UpdateAlertAsync(historyEntry, cancellationToken);
        }

        // Skip delivery for digest-only rules
        if (rule.DigestOnly)
        {
            _logger.LogDebug("Rule {RuleId} is digest-only, skipping immediate delivery", rule.Id);
            return;
        }

        if (!AlertCorrelationService.ShouldDeliver(alertEvent, correlation))
        {
            _logger.LogDebug("{EventType} joined incident {IncidentId} at no higher severity; recorded, not delivered",
                alertEvent.EventType, historyEntry.IncidentId);
            return;
        }

        // Deliver to matching channels (use resolved absolute URL for delivery). For a
        // non-default site, label the delivered copy with the site's name so external
        // channels - which have no site column - name their origin. The in-app history
        // row is already scoped to the site's own database, so only this copy is relabeled.
        var deliveryEvent = alertEvent with { SourceUrl = historyEntry.SourceUrl };
        if (!string.IsNullOrEmpty(alertEvent.SiteSlug))
        {
            var siteName = await _siteNameResolver.ResolveNameAsync(alertEvent.SiteSlug, cancellationToken)
                ?? alertEvent.SiteSlug;
            deliveryEvent = deliveryEvent with
            {
                Title = $"[{siteName}] {alertEvent.Title}",
                Context = new Dictionary<string, string> { ["Site"] = siteName }
                    .Concat(alertEvent.Context.Where(kv => kv.Key != "Site"))
                    .ToDictionary(kv => kv.Key, kv => kv.Value)
            };
        }
        await DeliverAsync(deliveryEvent, historyEntry, repository, cancellationToken);
    }

    internal async Task DeliverAsync(
        AlertEvent alertEvent,
        AlertHistoryEntry historyEntry,
        IAlertRepository repository,
        CancellationToken cancellationToken)
    {
        // Deliver to this site's own channels plus the global (main-site) channels. For an
        // alert from the default site the two are the same set, so there's no extra query.
        var channels = await repository.GetEnabledChannelsAsync(cancellationToken);
        if (!string.IsNullOrEmpty(alertEvent.SiteSlug))
        {
            using var mainScope = _scopeFactory.CreateScope();
            mainScope.ServiceProvider.GetRequiredService<IAlertSiteScope>().UseSite(null);
            var mainRepo = mainScope.ServiceProvider.GetRequiredService<IAlertRepository>();
            var globalChannels = await mainRepo.GetEnabledChannelsAsync(cancellationToken);
            channels = channels.Concat(globalChannels).ToList();
        }

        var deliveredTo = new List<int>();
        var errors = new List<string>();
        // Resolved on the first channel that sends, inside its error handling: an alert no channel
        // takes costs no lookup, and a failed one is recorded like any other delivery error.
        TimeZoneInfo? timeZone = null;
        DisplayFormat? format = null;

        foreach (var channel in channels)
        {
            // Skip channels with higher minimum severity than this alert
            if (alertEvent.Severity < channel.MinSeverity)
                continue;

            // Channels with digest enabled still get immediate alerts too
            // (digest is an additional summary, not a replacement for immediate delivery)

            var handler = _deliveryChannels.FirstOrDefault(d => d.ChannelType == channel.ChannelType);
            if (handler == null)
            {
                _logger.LogWarning("No delivery handler for channel type {Type}", channel.ChannelType);
                continue;
            }

            try
            {
                timeZone ??= _timeZones == null
                    ? TimeZoneInfo.Local
                    : await _timeZones.ResolveAsync(alertEvent.SiteSlug, cancellationToken);
                format ??= _timeZones == null
                    ? DisplayFormat.Fallback
                    : await _timeZones.ResolveFormatAsync(alertEvent.SiteSlug, cancellationToken);
                var success = await handler.SendAsync(alertEvent, historyEntry, channel, timeZone, format, cancellationToken);
                if (success)
                {
                    deliveredTo.Add(channel.Id);
                }
                else
                {
                    errors.Add($"Channel {channel.Id} ({channel.Name}): delivery returned false");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to deliver alert to channel {ChannelId} ({ChannelName})",
                    channel.Id, channel.Name);
                errors.Add($"Channel {channel.Id} ({channel.Name}): {ex.Message}");
            }
        }

        // Update history entry with delivery results
        historyEntry.DeliveredToChannels = deliveredTo.Count > 0
            ? string.Join(",", deliveredTo)
            : null;
        historyEntry.DeliverySucceeded = deliveredTo.Count > 0 && errors.Count == 0;
        historyEntry.DeliveryError = errors.Count > 0
            ? string.Join("; ", errors)
            : null;

        await repository.UpdateAlertAsync(historyEntry, cancellationToken);
    }

    private async Task<List<AlertRule>> GetRulesAsync(IAlertRepository repository, string siteKey, CancellationToken cancellationToken)
    {
        var hasCache = _rulesBySite.TryGetValue(siteKey, out var cached);
        if (hasCache && (DateTime.UtcNow - cached.CachedAt) < RuleCacheDuration)
            return cached.Rules;

        try
        {
            var rules = await repository.GetEnabledRulesAsync(cancellationToken);
            _rulesBySite[siteKey] = (rules, DateTime.UtcNow);
            return rules;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to refresh alert rule cache for site {Site}",
                siteKey.Length == 0 ? SiteSlugs.Default : siteKey);
            // Keep using stale cache rather than failing
            return hasCache ? cached.Rules : [];
        }
    }

    /// <summary>
    /// Resolves a relative SourceUrl (e.g., "/audit") to an absolute URL using the app's
    /// configured hostname. Falls back to the relative path if no hostname is configured.
    /// Always appends ?site=&lt;slug&gt; - including for the default site - so the "View"
    /// link pins its own browser tab to the alert's originating site instead of resolving
    /// the recipient's browser-default site cookie, which may point at another site.
    /// </summary>
    private string? ResolveSourceUrl(string? relativeUrl, string? siteSlug)
    {
        if (string.IsNullOrEmpty(relativeUrl))
            return null;

        // The default site arrives here as null/empty; its selectable slug is "main".
        var slug = string.IsNullOrEmpty(siteSlug) ? SiteSlugs.Default : siteSlug;

        // In front of any #fragment, not on the end of the string. A speed test alert points at
        // one result (/speedtest#result-12), and appending blindly put the query INSIDE the
        // fragment - "#result-12?site=main" - which names no element and no site.
        var hash = relativeUrl.IndexOf('#');
        var head = hash < 0 ? relativeUrl : relativeUrl[..hash];
        var fragment = hash < 0 ? "" : relativeUrl[hash..];
        var separator = head.Contains('?') ? '&' : '?';
        var url = $"{head}{separator}site={Uri.EscapeDataString(slug)}{fragment}";

        if (_appBaseUrl != null)
            return $"{_appBaseUrl}{url}";

        return url;
    }

    private void CleanupCooldowns()
    {
        _cooldownTracker.Cleanup(TimeSpan.FromHours(2));
    }
}
