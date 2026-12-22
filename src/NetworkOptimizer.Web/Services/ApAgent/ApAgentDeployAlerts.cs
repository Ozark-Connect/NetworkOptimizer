using NetworkOptimizer.Alerts.Events;
using NetworkOptimizer.Alerts.Models;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Web.Services.Monitoring;
using NetworkOptimizer.Web.Services.Ssh;

namespace NetworkOptimizer.Web.Services.ApAgent;

/// <summary>
/// Alerts when supervision keeps failing to get the AP Agent running on an access point, and again when it runs.
/// One alert per access point until it recovers. A deploy the user started is not reported here: its result is
/// already on their screen.
/// </summary>
internal sealed class ApAgentDeployAlerts
{
    /// <summary>Supervision could not deploy the AP Agent several times in a row.</summary>
    public const string FailedEventType = "monitoring.ap_agent_deploy_failed";

    /// <summary>The AP Agent runs again on an access point that had a failure alert.</summary>
    public const string RecoveredEventType = "monitoring.ap_agent_recovered";

    /// <summary>Failures in a row before the alert.</summary>
    internal const int FailuresBeforeAlert = 3;

    /// <summary>
    /// How long the failures must also span. The first retries come minutes apart, so a count alone would alert on an
    /// access point, switch, or gateway that is installing firmware or booting.
    /// </summary>
    internal static readonly TimeSpan MinimumSpan = TimeSpan.FromMinutes(15);

    /// <summary>
    /// A longer gap than this starts a new run: supervision was paused, so the two failures are not one condition.
    /// Longer than the retry policy's maximum delay plus a pass.
    /// </summary>
    internal static readonly TimeSpan MaximumGap = TimeSpan.FromMinutes(30);

    private const int MaxErrorLength = 400;

    private sealed class ApState
    {
        public int Failures;
        public DateTime FirstFailureUtc;
        public DateTime LastFailureUtc;
        public bool Alerted;
    }

    private readonly IAlertEventBus? _bus;
    private readonly OpenAlertSeed _openAtStart;
    private readonly ILogger _logger;
    private readonly Dictionary<string, ApState> _states = new();

    /// <param name="bus">The site's alert bus; null publishes nothing.</param>
    /// <param name="scopes">Scope factory for the site's stored alerts; null seeds nothing.</param>
    /// <param name="siteSlug">Site whose access points these are.</param>
    /// <param name="logger">Diagnostics.</param>
    public ApAgentDeployAlerts(IAlertEventBus? bus, IServiceScopeFactory? scopes, string siteSlug, ILogger logger)
    {
        _bus = bus;
        _logger = logger;
        _openAtStart = new OpenAlertSeed(scopes, siteSlug, [FailedEventType], SeedSubject, logger, includeHandResolved: true);
    }

    /// <summary>Which access point a stored alert is about.</summary>
    internal static string? SeedSubject(AlertHistoryEntry alert) => OpenAlertSeed.MacSubject(alert.DeviceId);

    /// <summary>
    /// Whether a supervision result is a failure to alert on. A cancelled or skipped action, unsupported hardware, and
    /// a wrong clock (the agent is deployed and running) are not.
    /// </summary>
    internal static bool IsFailure(ApAgentOperationResult result, bool canceled) =>
        !result.Success && !result.AlreadyInProgress && !canceled
        && result.State is not (ApAgentState.Unsupported or ApAgentState.ClockSkewed);

    /// <summary>Counts one supervision failure, and alerts once enough of them in a row span long enough.</summary>
    public async Task FailedAsync(string mac, string? name, string? ip, string? error, DateTime nowUtc, CancellationToken ct)
    {
        var state = await StateAsync(mac);
        int failures;
        lock (state)
        {
            if (state.Failures == 0 || nowUtc - state.LastFailureUtc > MaximumGap)
            {
                state.Failures = 0;
                state.FirstFailureUtc = nowUtc;
            }
            state.LastFailureUtc = nowUtc;
            failures = ++state.Failures;
            if (state.Alerted || failures < FailuresBeforeAlert || nowUtc - state.FirstFailureUtc < MinimumSpan) return;
            state.Alerted = true;
        }

        var ap = Label(name, mac);
        await PublishAsync(FailedEventType, AlertSeverity.Warning,
            $"AP Agent deployment failing on {ap}", FailureMessage(ap, failures, error), mac, name, ip, ct);
    }

    /// <summary>The AP Agent answered, healthy and current. Closes the access point's alert if it has one.</summary>
    public async Task HealthyAsync(string mac, string? name, string? ip, CancellationToken ct)
    {
        var state = await StateAsync(mac);
        lock (state)
        {
            state.Failures = 0;
            if (!state.Alerted) return;
            state.Alerted = false;
        }

        var ap = Label(name, mac);
        await PublishAsync(RecoveredEventType, AlertSeverity.Info,
            $"AP Agent running again on {ap}", $"The AP Agent is running again on {ap}.", mac, name, ip, ct);
    }

    /// <summary>
    /// Starts the count over: the access point went offline, rebooted, or was opted out, or the path to it is down for
    /// a known reason. An alert already raised stays open, so the next healthy check still closes it.
    /// </summary>
    public void ResetFailures(string mac)
    {
        ApState? state;
        lock (_states) _states.TryGetValue(Key(mac), out state);
        if (state == null) return;
        lock (state) state.Failures = 0;
    }

    /// <summary>The alert body: what failed, how often, why, and what to check when SSH is the reason.</summary>
    internal static string FailureMessage(string ap, int attempts, string? error)
    {
        var reason = string.Join(' ', (error ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.');
        if (reason.Length > MaxErrorLength) reason = reason[..MaxErrorLength].TrimEnd() + "...";

        var message = $"Network Optimizer could not deploy the AP Agent to {ap} after {attempts} attempts"
            + (reason.Length == 0 ? "." : reason.EndsWith("...", StringComparison.Ordinal) ? $": {reason}" : $": {reason}.")
            + " It keeps retrying.";
        return SshFailureSummary.IsConnectionFailure(error)
            ? message + " Check SSH credentials, firewall rules, and CyberSecure IDS/IPS."
            : message;
    }

    private static string Label(string? name, string mac) => string.IsNullOrWhiteSpace(name) ? mac : name.Trim();

    private static string Key(string mac) => OpenAlertSeed.MacSubject(mac) ?? mac;

    private async Task<ApState> StateAsync(string mac)
    {
        var key = Key(mac);
        var open = await _openAtStart.OpenAsync();
        lock (_states)
        {
            if (!_states.TryGetValue(key, out var state))
                _states[key] = state = new ApState { Alerted = open.Take(FailedEventType, key) != null };
            return state;
        }
    }

    private async Task PublishAsync(
        string eventType, AlertSeverity severity, string title, string message,
        string mac, string? name, string? ip, CancellationToken ct)
    {
        if (_bus == null) return;
        try
        {
            await _bus.PublishAsync(new AlertEvent
            {
                EventType = eventType,
                Source = "monitoring",
                Severity = severity,
                Title = title,
                Message = message,
                DeviceId = mac,
                DeviceName = name,
                DeviceIp = ip,
                SourceUrl = "/settings?tab=aptelemetry",
                Tags = ["monitoring", "wifi", "ap-agent"],
                Context = new Dictionary<string, string> { ["device_mac"] = mac },
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not publish {EventType} for {Mac}", eventType, mac);
        }
    }
}
