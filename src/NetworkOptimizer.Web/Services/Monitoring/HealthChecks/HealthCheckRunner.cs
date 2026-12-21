using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Alerts.Events;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.Web.Services.Auditing;
using NetworkOptimizer.Web.Services.Firmware;
using NetworkOptimizer.Web.Services.Ssh;

namespace NetworkOptimizer.Web.Services.Monitoring.HealthChecks;

/// <summary>
/// Live state of one check, for the Setup table and the alert messages.
/// </summary>
public sealed class HealthCheckLiveStatus
{
    public DateTime? LastRunAt { get; set; }
    public double? LastValue { get; set; }
    public bool? LastFailing { get; set; }
    /// <summary>What the last run came to, in a few words: "ok", "failing", "not applicable", or the error.</summary>
    public string? Outcome { get; set; }
    public bool Tripped { get; set; }
    public int ConsecutiveFailing { get; set; }
    public DateTime? LastRemedyAt { get; set; }
    public int RemediesToday { get; set; }
}

/// <summary>
/// Runs one site's health checks on their own cadence: executes each due check over SSH, writes
/// the sample to Influx, trips and clears alerts, and runs the remedy under its guards. Own loop
/// rather than a collection tier, so an SSH stall never holds SNMP polling.
/// </summary>
public sealed partial class HealthCheckRunner
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefinitionsCacheTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DevicesCacheTtl = TimeSpan.FromSeconds(60);

    /// <summary>A tripped check re-notifies this often while it stays failing.</summary>
    private static readonly TimeSpan RenotifyInterval = TimeSpan.FromMinutes(30);

    /// <summary>
    /// A remedy that takes the device or its console away is registered as expected for this long,
    /// refreshed once partway so a slow reboot stays covered.
    /// </summary>
    private static readonly TimeSpan ExpectedOutageRefresh = TimeSpan.FromMinutes(4);

    internal sealed class CheckState
    {
        public HealthCheckLiveStatus Status { get; } = new();
        public DateTime? LastFailedAlertAt { get; set; }
        public DateTime RemedyDayUtc { get; set; }
        /// <summary>The first sample after a remedy is thrown away: it describes the run that was just ended.</summary>
        public bool DiscardNext { get; set; }
        /// <summary>The last run fell back to the last-known fields; logs the switch once each way.</summary>
        public bool UsingLastKnown { get; set; }
        /// <summary>When a link bounce was last held before any write; it is planned again after <see cref="PortCycleHoldRetry"/>.</summary>
        public DateTime? PortCycleHeldAt { get; set; }
        public int InFlight;
    }

    private readonly string _siteSlug;
    private readonly bool _isDefault;
    private readonly SiteDbContextFactory _siteDbFactory;
    private readonly IDbContextFactory<NetworkOptimizerDbContext> _mainDbFactory;
    private readonly DeviceSshRouter _ssh;
    private readonly UniFiConnectionService _connection;
    private readonly MonitoringInfluxClient _influx;
    private readonly IAlertEventBus _eventBus;
    private readonly RolloutSuppressionRegistry _suppression;
    private readonly IAuditLogger _audit;
    private readonly ILogger<HealthCheckRunner> _logger;
    private readonly string _siteSuffix;

    /// <summary>Places the console and the observers on the uplink tree; null leaves a bounce's cut-off check out.</summary>
    private readonly IRolloutObserverLocator? _observers;

    private readonly ConcurrentDictionary<int, CheckState> _states = new();
    private readonly SemaphoreSlim _sshGate = new(2);
    private readonly OpenAlertSeed _openAtStart;

    private List<HealthCheckDefinition> _definitions = new();
    private DateTime _definitionsLoadedAt = DateTime.MinValue;
    private List<DiscoveredDevice> _devices = new();
    private DateTime _devicesLoadedAt = DateTime.MinValue;

    private CancellationTokenSource? _cts;
    private Task? _loop;

    public HealthCheckRunner(
        string siteSlug,
        SiteDbContextFactory siteDbFactory,
        IDbContextFactory<NetworkOptimizerDbContext> mainDbFactory,
        DeviceSshRouter ssh,
        UniFiConnectionService connection,
        MonitoringInfluxClient influx,
        IAlertEventBus eventBus,
        RolloutSuppressionRegistry suppression,
        IAuditLogger audit,
        ILogger<HealthCheckRunner> logger,
        IServiceScopeFactory? scopeFactory = null,
        IRolloutObserverLocator? observers = null)
    {
        _observers = observers;
        _openAtStart = new OpenAlertSeed(scopeFactory, siteSlug, [HealthCheckAlertTypes.Failed], SeedSubject, logger);
        _siteSlug = siteSlug;
        _isDefault = siteSlug == SiteManagementService.DefaultSiteSlug;
        _siteDbFactory = siteDbFactory;
        _mainDbFactory = mainDbFactory;
        _ssh = ssh;
        _connection = connection;
        _influx = influx;
        _eventBus = eventBus;
        _suppression = suppression;
        _audit = audit;
        _logger = logger;
        _siteSuffix = _isDefault ? "" : $" (site {siteSlug})";
    }

    /// <summary>Starts the loop. Safe to call twice.</summary>
    public void Start()
    {
        if (_loop != null) return;
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    /// <summary>Stops the loop and waits briefly for it.</summary>
    public async Task StopAsync()
    {
        if (_cts == null || _loop == null) return;
        _cts.Cancel();
        try { await _loop.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception) { /* cancelled or timed out; the loop is done either way */ }
        _loop = null;
        _cts.Dispose();
        _cts = null;
    }

    /// <summary>Forgets the cached definitions so an edit takes effect on the next tick.</summary>
    public void InvalidateDefinitions() => _definitionsLoadedAt = DateTime.MinValue;

    /// <summary>The live status of a check, or null when it has not run since startup.</summary>
    public HealthCheckLiveStatus? GetStatus(int checkId) =>
        _states.TryGetValue(checkId, out var state) ? state.Status : null;

    private async Task LoopAsync(CancellationToken ct)
    {
        // Let the consoles connect and SSH settings load before the first pass.
        try { await Task.Delay(TimeSpan.FromSeconds(30), ct); }
        catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await TickAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Health check tick failed for site {Site}", _siteSlug);
            }

            try { await Task.Delay(TickInterval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var definitions = await LoadDefinitionsAsync(ct);
        if (definitions.Count == 0) return;

        // A port a cycle disabled and never restored (a failed restore, or a restart mid-cycle) is
        // put back before anything else, whether or not its check is still enabled.
        foreach (var check in definitions.Where(d => d.PortCyclePortIdx != null))
            StartPendingRestore(check, ct);

        var now = DateTime.UtcNow;
        var open = await _openAtStart.OpenAsync();
        foreach (var check in definitions)
        {
            if (!check.Enabled) continue;
            var state = _states.GetOrAdd(check.Id, id => NewCheckState(open, id));
            var interval = TimeSpan.FromSeconds(Math.Max(30, check.IntervalSeconds));
            if (state.Status.LastRunAt is { } last && now - last < interval) continue;
            if (Interlocked.CompareExchange(ref state.InFlight, 1, 0) != 0) continue;

            // Stamped before the run so a slow SSH round trip cannot queue a second run behind it.
            state.Status.LastRunAt = now;
            _ = RunOneAsync(check, state, ct);
        }
    }

    /// <summary>Which check a stored alert is about: the id its context carries.</summary>
    internal static string? SeedSubject(NetworkOptimizer.Alerts.Models.AlertHistoryEntry alert) =>
        OpenAlertSeed.Context(alert, CheckIdKey);

    private const string CheckIdKey = "check_id";

    /// <summary>A check first seen by this process; one still failing before a restart starts tripped, so it recovers.</summary>
    internal static CheckState NewCheckState(OpenAlerts open, int checkId)
    {
        var state = new CheckState();
        if (open.Take(HealthCheckAlertTypes.Failed, checkId.ToString()) is { } failed)
        {
            state.Status.Tripped = true;
            state.LastFailedAlertAt = failed.TriggeredAt;
        }
        return state;
    }

    private async Task RunOneAsync(HealthCheckDefinition check, CheckState state, CancellationToken ct)
    {
        try
        {
            if (check.Kind == HealthCheckKind.Disconnected)
            {
                await RunDisconnectedAsync(check, state, ct);
                return;
            }

            var (device, error) = await ResolveTargetAsync(check, state, ct);
            if (device == null)
            {
                state.Status.Outcome = error;
                return;
            }

            HealthCheckRunResult result;
            await _sshGate.WaitAsync(ct);
            try
            {
                result = await HealthCheckExecutor.RunAsync(check, device.ToSshTarget(check.DeviceMac), _ssh, ct);
            }
            finally
            {
                _sshGate.Release();
            }

            await ApplyResultAsync(check, state, device, result, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            state.Status.Outcome = ex.Message;
            _logger.LogDebug(ex, "Health check {Check} failed to run on {Mac}", check.Name, check.DeviceMac);
        }
        finally
        {
            Interlocked.Exchange(ref state.InFlight, 0);
        }
    }

    private async Task ApplyResultAsync(
        HealthCheckDefinition check, CheckState state, HealthCheckTarget device, HealthCheckRunResult result, CancellationToken ct)
    {
        var status = state.Status;

        if (!result.Ran)
        {
            status.Outcome = result.Error ?? "did not run";
            _logger.LogDebug("Health check {Check} on {Device}: {Error}", check.Name, device.Name, result.Error);
            return;
        }

        if (result.NotApplicable)
        {
            status.Outcome = check.Kind == HealthCheckKind.Disconnected && !string.IsNullOrEmpty(result.Output)
                ? result.Output
                : "not applicable on this device";
            status.LastValue = null;
            status.LastFailing = null;
            return;
        }

        if (result.Value is null)
        {
            status.Outcome = "no value found in the output";
            status.LastValue = null;
            status.LastFailing = null;
            return;
        }

        if (state.DiscardNext)
        {
            // This sample still describes the process the remedy just ended.
            state.DiscardNext = false;
            status.Outcome = "settling after the last action";
            return;
        }

        var value = result.Value.Value;
        var deviceType = MonitoringCollectionAgent.DescribeDeviceType(device.Type);
        _ = _influx.WriteCustomFieldsAsync("device_health", check.DeviceMac, new Dictionary<string, object>
        {
            [HealthCheckEvaluation.ValueField(check.FieldName)] = value,
            [HealthCheckEvaluation.FailingField(check.FieldName)] = result.Failing ? 1L : 0L,
        }, deviceType, null, null, result.At);

        status.LastValue = value;
        status.LastFailing = result.Failing;

        if (!result.Failing)
        {
            status.ConsecutiveFailing = 0;
            status.Outcome = "ok";
            if (status.Tripped)
            {
                status.Tripped = false;
                state.LastFailedAlertAt = null;
                await PublishRecoveredAsync(check, device, value, ct);
            }
            return;
        }

        status.ConsecutiveFailing++;
        var needed = Math.Max(1, check.ConsecutiveSamples);
        if (status.ConsecutiveFailing < needed)
        {
            status.Outcome = $"failing ({status.ConsecutiveFailing} of {needed})";
            return;
        }

        status.Outcome = "failing";
        var now = DateTime.UtcNow;
        var justTripped = !status.Tripped;
        status.Tripped = true;

        if (justTripped || state.LastFailedAlertAt is null || now - state.LastFailedAlertAt >= RenotifyInterval)
        {
            state.LastFailedAlertAt = now;
            await PublishFailedAsync(check, device, value, ct);
        }

        if (check.Remedy != HealthCheckRemedy.None)
            await MaybeRunRemedyAsync(check, state, device, value, ct);
    }

    private async Task MaybeRunRemedyAsync(
        HealthCheckDefinition check, CheckState state, HealthCheckTarget device, double value, CancellationToken ct)
    {
        var status = state.Status;
        var now = DateTime.UtcNow;

        var type = device.EffectiveType;
        if (!HealthCheckRemedies.SupportedOn(check.Remedy, type) || !HealthCheckRemedies.FitsKind(check.Remedy, check.Kind))
        {
            _logger.LogDebug("Health check {Check}: {Remedy} is not supported on a {Type}", check.Name, check.Remedy, type);
            return;
        }

        string? command = null;
        if (HealthCheckRemedies.RunsOverSsh(check.Remedy))
        {
            command = HealthCheckRemedies.BuildCommand(check.Remedy, check.RemedyArg);
            if (command == null)
            {
                _logger.LogWarning("Health check {Check}: remedy argument '{Arg}' is not valid; not running it", check.Name, check.RemedyArg);
                return;
            }
        }

        // A gateway is reached through its SSH settings; any other device through its last-known
        // address, which UniFi Network cannot confirm still belongs to it. Never act on a stale one.
        if (device.FromLastKnown && type != DeviceType.Gateway)
        {
            _logger.LogInformation("Health check {Check} on {Device}: holding the remedy until UniFi Network confirms the device's address", check.Name, device.Name);
            return;
        }

        if (SuppressionHold(check, now) is { } planned)
        {
            _logger.LogInformation("Health check {Check} on {Device}: holding the remedy, {Reason}", check.Name, device.Name, planned);
            return;
        }

        if (check.PortCyclePortIdx != null || _cyclesInFlight.ContainsKey(check.Id))
        {
            _logger.LogInformation("Health check {Check} on {Device}: holding the remedy, the last port cycle has not been restored yet", check.Name, device.Name);
            return;
        }

        if (status.LastRemedyAt is { } last && now - last < TimeSpan.FromSeconds(Math.Max(60, check.RemedyCooldownSeconds)))
            return;

        if (state.RemedyDayUtc != now.Date)
        {
            state.RemedyDayUtc = now.Date;
            status.RemediesToday = 0;
        }
        if (check.RemedyMaxPerDay > 0 && status.RemediesToday >= check.RemedyMaxPerDay)
        {
            _logger.LogInformation("Health check {Check} on {Device}: daily remedy cap of {Cap} reached", check.Name, device.Name, check.RemedyMaxPerDay);
            return;
        }

        // A bounce that cannot or must not run is held like the holds above: no cooldown, cap, or alert spent.
        PortCyclePlan? plan = null;
        if (check.Remedy == HealthCheckRemedy.CycleUpstreamPort)
        {
            // Planning reads the console, so a held bounce is looked at again only after a pause.
            if (state.PortCycleHeldAt is { } heldAt && now - heldAt < PortCycleHoldRetry) return;
            (plan, var held) = await PlanPortCycleAsync(check, ct);
            if (plan == null)
            {
                state.PortCycleHeldAt = now;
                _logger.LogInformation("Health check {Check} on {Device}: holding the remedy, {Reason}", check.Name, device.Name, held);
                return;
            }
            state.PortCycleHeldAt = null;
        }

        status.LastRemedyAt = now;
        status.RemediesToday++;
        state.DiscardNext = true;

        RegisterExpectedOutage(check, device, now);

        bool ok;
        string did;
        var note = "";
        string failure;
        object auditDetails;
        if (check.Remedy == HealthCheckRemedy.CycleUpstreamPort)
        {
            _logger.LogInformation("Health check {Check} on {Device}: value {Value}, cycling the upstream port", check.Name, device.Name, value);
            var cycle = await CycleUpstreamPortAsync(check, plan!, ct);
            var bounces = 1;
            if (NeedsSecondBounce(check, cycle) && !await CameBackAsync(check, ct)
                && await SecondBouncePlanAsync(check, device.Name, ct) is { } again)
            {
                _logger.LogInformation("Health check {Check} on {Device}: still disconnected after the bounce, bouncing the link again", check.Name, device.Name);
                cycle = await CycleUpstreamPortAsync(check, again, ct);
                bounces = 2;
                note = $" {device.Name} was still disconnected {SecondBounceWait.TotalMinutes:0} minutes later, so the link was bounced a second time.";
            }
            ok = cycle.Ok;
            did = HealthCheckRemedies.Describe(check.Remedy, cycle.Port?.Display);
            failure = $"Network Optimizer tried to bounce the link on {cycle.Port?.Display ?? "the upstream port"} and it failed: {cycle.Error}";
            auditDetails = new
            {
                check = check.Name, remedy = check.Remedy.ToString(), value,
                switchMac = cycle.Port?.SwitchMac, switchName = cycle.Port?.SwitchName, port = cycle.Port?.PortIdx,
                wentDown = cycle.WentDown, restored = cycle.Restored, error = cycle.Error, bounces,
            };
        }
        else
        {
            _logger.LogInformation("Health check {Check} on {Device}: value {Value}, running remedy: {Command}",
                check.Name, device.Name, value, command);

            var target = device.ToSshTarget(check.DeviceMac);
            string output;
            (ok, output) = await HealthCheckExecutor.RunRemedyAsync(command!, target, _ssh, ct);

            // A reboot drops the session, which the SSH layer reports as a failure that is not one.
            if (check.Remedy == HealthCheckRemedy.RebootDevice) ok = true;

            // systemctl reports only its own start job. A unit with Restart= retries a failed start on
            // its own (unifi.service: Restart=always, RestartSec=10), so the unit's state decides.
            var retried = false;
            string? unitState = null;
            if (!ok && check.Remedy == HealthCheckRemedy.RestartService
                && HealthCheckRemedies.BuildActiveCheckCommand(check.RemedyArg) is { } activeCheck)
            {
                var (active, reported) = await HealthCheckExecutor.RunRemedyAsync(activeCheck, target, _ssh, ct);
                unitState = Trim(reported);
                ok = retried = active;
                _logger.LogInformation("Health check {Check} on {Device}: systemctl reported the restart failed; the unit is now {State}",
                    check.Name, device.Name, unitState);
            }

            did = HealthCheckRemedies.Describe(check.Remedy, check.RemedyArg);
            if (retried) note = " The first start attempt failed, and systemd's automatic retry brought it up.";
            failure = $"Network Optimizer tried to run \"{command}\" and it failed: {Trim(output)}"
                + (unitState != null ? $" systemd reports the service as {unitState}." : "");
            auditDetails = new { check = check.Name, remedy = check.Remedy.ToString(), argument = check.RemedyArg, value, command };
        }

        var condition = $"{check.Name} was {HealthCheckEvaluation.DescribeCondition(check)} (read {value:0.##})";
        var detail = ok ? $"{condition}, so Network Optimizer {did}.{note}" : $"{condition}. {failure}";

        _ = _influx.WriteHealthCheckEventAsync(
            check.DeviceMac, MonitoringCollectionAgent.DescribeDeviceType(device.Type), check.Name, check.FieldName,
            check.Remedy.ToString(), ok ? "warning" : "critical", detail, value, now);

        _audit.Log(AuditEventBuilder.FromSystem(
            AuditCategories.Action, AuditActions.HealthCheckRemedyRun,
            outcome: ok ? AuditOutcomes.Success : AuditOutcomes.Failure,
            targetType: "device", targetId: check.DeviceMac, targetName: device.Name,
            siteSlug: _isDefault ? null : _siteSlug,
            details: auditDetails));

        await _eventBus.PublishAsync(new AlertEvent
        {
            EventType = HealthCheckAlertTypes.Action,
            Source = "monitoring",
            Severity = ok ? AlertSeverity.Info : AlertSeverity.Error,
            Title = ok
                ? $"{check.Name}: {Capitalize(did)} on {device.Name}{_siteSuffix}"
                : $"{check.Name}: action failed on {device.Name}{_siteSuffix}",
            Message = detail,
            DeviceId = check.DeviceMac,
            DeviceName = device.Name,
            DeviceIp = device.Host,
            MetricValue = value,
            ThresholdValue = check.Threshold,
            SourceUrl = MonitoringLinks.DeviceStats(check.DeviceMac, MonitoringLinks.NowMs()),
            Tags = ["monitoring", "health-check"],
            Context = Context(check, value, check.Remedy.ToString()),
        }, ct);
    }

    /// <summary>
    /// Tells the offline and reboot alerting that what is about to happen was asked for. A console
    /// restart takes every device dark for a minute or two; a gateway reboot takes the WAN too.
    /// </summary>
    private void RegisterExpectedOutage(HealthCheckDefinition check, HealthCheckTarget device, DateTime now)
    {
        void Refresh(DateTime at)
        {
            switch (check.Remedy)
            {
                case HealthCheckRemedy.RebootDevice when device.EffectiveType == DeviceType.Gateway:
                    _suppression.RefreshOsCycle(_siteSlug, at);
                    _suppression.RefreshConsoleCycle(_siteSlug, at);
                    break;
                case HealthCheckRemedy.RebootDevice:
                    _suppression.Refresh(_siteSlug, check.DeviceMac, at);
                    break;
                case HealthCheckRemedy.RestartService when device.EffectiveType == DeviceType.Gateway:
                    _suppression.RefreshConsoleCycle(_siteSlug, at);
                    break;
            }
        }

        if (check.Remedy is not (HealthCheckRemedy.RebootDevice or HealthCheckRemedy.RestartService)) return;

        Refresh(now);
        // Windows lapse after RolloutSuppressionRegistry.WindowFreshness; one refresh partway
        // covers a reboot that runs long. Fire-and-forget: nothing waits on it.
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(ExpectedOutageRefresh);
                Refresh(DateTime.UtcNow);
            }
            catch (Exception) { }
        });
    }

    private async Task PublishFailedAsync(HealthCheckDefinition check, HealthCheckTarget device, double value, CancellationToken ct)
    {
        if (!check.AlertEnabled) return;
        var severity = Enum.IsDefined(typeof(AlertSeverity), check.AlertSeverity) ? (AlertSeverity)check.AlertSeverity : AlertSeverity.Warning;
        var remedyNote = check.Remedy == HealthCheckRemedy.None
            ? ""
            : $" The check is set to {HealthCheckRemedies.Label(check.Remedy).ToLowerInvariant()}{(HealthCheckRemedies.NeedsArgument(check.Remedy) ? $" ({check.RemedyArg})" : "")} when this happens.";

        await _eventBus.PublishAsync(new AlertEvent
        {
            EventType = HealthCheckAlertTypes.Failed,
            Source = "monitoring",
            Severity = severity,
            Title = $"{check.Name} on {device.Name}{_siteSuffix}",
            Message = (check.Kind == HealthCheckKind.Disconnected
                ? $"UniFi Network has listed {device.Name} as disconnected for {value:0.#} minutes."
                : $"{check.Name} read {value:0.##} on {device.Name}, {HealthCheckEvaluation.DescribeCondition(check)} "
                  + $"for {Math.Max(1, check.ConsecutiveSamples)} consecutive sample(s).") + remedyNote,
            DeviceId = check.DeviceMac,
            DeviceName = device.Name,
            DeviceIp = device.Host,
            MetricValue = value,
            ThresholdValue = check.Threshold,
            SourceUrl = MonitoringLinks.DeviceStats(check.DeviceMac, MonitoringLinks.NowMs()),
            Tags = ["monitoring", "health-check"],
            Context = Context(check, value, null),
        }, ct);
    }

    private async Task PublishRecoveredAsync(HealthCheckDefinition check, HealthCheckTarget device, double value, CancellationToken ct)
    {
        if (!check.AlertEnabled) return;
        await _eventBus.PublishAsync(new AlertEvent
        {
            EventType = HealthCheckAlertTypes.Recovered,
            Source = "monitoring",
            Severity = AlertSeverity.Info,
            Title = $"{check.Name} recovered on {device.Name}{_siteSuffix}",
            Message = check.Kind == HealthCheckKind.Disconnected
                ? $"UniFi Network lists {device.Name} as connected again."
                : $"{check.Name} read {value:0.##} on {device.Name}, no longer {HealthCheckEvaluation.DescribeCondition(check)}.",
            DeviceId = check.DeviceMac,
            DeviceName = device.Name,
            DeviceIp = device.Host,
            MetricValue = value,
            ThresholdValue = check.Threshold,
            SourceUrl = MonitoringLinks.DeviceStats(check.DeviceMac, MonitoringLinks.NowMs()),
            Tags = ["monitoring", "health-check"],
            Context = Context(check, value, null),
        }, ct);
    }

    private static Dictionary<string, string> Context(HealthCheckDefinition check, double value, string? remedy) => new()
    {
        ["device_mac"] = check.DeviceMac,
        [CheckIdKey] = check.Id.ToString(),
        ["check"] = check.Name,
        ["field"] = check.FieldName,
        ["value"] = value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
        ["threshold"] = check.Threshold.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
        ["operator"] = HealthCheckEvaluation.OperatorSymbol(check.Operator),
        ["remedy"] = remedy ?? "",
    };

    private async Task<List<HealthCheckDefinition>> LoadDefinitionsAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow - _definitionsLoadedAt < DefinitionsCacheTtl) return _definitions;
        try
        {
            await using var db = await CreateDbAsync(ct);
            _definitions = await db.HealthCheckDefinitions.AsNoTracking().ToListAsync(ct);
            _definitionsLoadedAt = DateTime.UtcNow;

            // Drop state for checks that no longer exist.
            var live = _definitions.Select(d => d.Id).ToHashSet();
            foreach (var id in _states.Keys.Where(k => !live.Contains(k)).ToList())
                _states.TryRemove(id, out _);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not load health checks for site {Site}", _siteSlug);
        }
        return _definitions;
    }

    /// <summary>
    /// The device to run the check on. UniFi Network is the source of truth while it answers; while
    /// it does not, the check's last-known fields stand in, so a check that watches UniFi Network
    /// itself keeps running through the outage it exists to catch.
    /// </summary>
    private async Task<(HealthCheckTarget? Target, string? Error)> ResolveTargetAsync(
        HealthCheckDefinition check, CheckState state, CancellationToken ct)
    {
        var devices = await ListDevicesAsync(ct);
        if (devices != null)
        {
            var wanted = Normalize(check.DeviceMac);
            var device = devices.FirstOrDefault(d => !string.IsNullOrEmpty(d.Mac) && Normalize(d.Mac) == wanted);
            if (device == null) return (null, "device not found in UniFi");

            if (state.UsingLastKnown)
            {
                state.UsingLastKnown = false;
                _logger.LogInformation("Health check {Check} on {Device}: UniFi Network lists the device again", check.Name, device.Name);
            }
            await RememberAsync(check, device, ct);
            return (HealthCheckTarget.FromDevice(device, check), null);
        }

        var cached = HealthCheckTarget.FromCheck(check);
        if (cached == null) return (null, "UniFi Network is unreachable and this device has no last-known address yet");

        if (!state.UsingLastKnown)
        {
            state.UsingLastKnown = true;
            _logger.LogInformation(
                "Health check {Check} on {Device}: UniFi Network is unreachable, running against the last-known address {Host} (recorded {At:u})",
                check.Name, cached.Name, cached.Host ?? "(gateway SSH settings)", check.LastKnownAt);
        }
        return (cached, null);
    }

    /// <summary>
    /// UniFi Network's device list, or null when it cannot be listed right now. An empty list is a
    /// failed fetch (<see cref="UniFiConnectionService.GetDiscoveredDevicesAsync"/> returns one
    /// rather than throwing), so it is never cached as the answer.
    /// </summary>
    private async Task<List<DiscoveredDevice>?> ListDevicesAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow - _devicesLoadedAt < DevicesCacheTtl) return _devices;
        if (!_connection.IsConnected) return null;
        try
        {
            var devices = await _connection.GetDiscoveredDevicesAsync(ct);
            if (devices == null || devices.Count == 0) return null;
            _devices = devices;
            _devicesLoadedAt = DateTime.UtcNow;
            NoteUpgrades(devices, _devicesLoadedAt);
            ConsoleSkew = HealthCheckEvaluation.ConsoleClockSkew(devices.Select(d => (d.State, d.LastSeen)), _devicesLoadedAt);
            return _devices;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Could not list devices for health checks on site {Site}", _siteSlug);
            return null;
        }
    }

    /// <summary>
    /// Persists what UniFi Network lists for the device onto every check on it, when it changed.
    /// The in-memory definitions are updated too, so the next run does not write it again.
    /// </summary>
    private async Task RememberAsync(HealthCheckDefinition check, DiscoveredDevice device, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (!HealthCheckTarget.Remember(check, device, now)) return;

        foreach (var other in _definitions.Where(d => d.DeviceMac == check.DeviceMac && !ReferenceEquals(d, check)))
            HealthCheckTarget.Remember(other, device, now);

        try
        {
            await using var db = await CreateDbAsync(ct);
            await db.HealthCheckDefinitions
                .Where(d => d.DeviceMac == check.DeviceMac)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.LastKnownHost, check.LastKnownHost)
                    .SetProperty(d => d.LastKnownDeviceName, check.LastKnownDeviceName)
                    .SetProperty(d => d.LastKnownDeviceType, check.LastKnownDeviceType)
                    .SetProperty(d => d.LastKnownHardwareType, check.LastKnownHardwareType)
                    .SetProperty(d => d.LastKnownAt, check.LastKnownAt), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Could not save the last-known address for {Mac} on site {Site}", check.DeviceMac, _siteSlug);
        }
    }

    private async Task<NetworkOptimizerDbContext> CreateDbAsync(CancellationToken ct) => _isDefault
        ? await _mainDbFactory.CreateDbContextAsync(ct)
        : _siteDbFactory.CreateForSite(_siteSlug, isDefault: false);

    /// <summary>
    /// Gateway hardware is gateway-class for templates and remedies whatever role it is in: a UX7
    /// adopted as an access point still runs UniFi OS. SSH follows the real role; see DeviceSshRouter.
    /// </summary>
    internal static DeviceType EffectiveType(DiscoveredDevice device) =>
        device.HardwareType == DeviceType.Gateway ? DeviceType.Gateway : device.Type;

    private static string Normalize(string mac) => mac.Replace(":", "").Replace("-", "").ToLowerInvariant();

    private static string Trim(string? text)
    {
        var flat = (text ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim();
        return flat.Length <= 200 ? flat : flat[..200] + "...";
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
