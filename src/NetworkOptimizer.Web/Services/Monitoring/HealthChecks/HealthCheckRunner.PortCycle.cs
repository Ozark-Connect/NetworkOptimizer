using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Alerts.Events;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.Web.Services.Auditing;
using NetworkOptimizer.Web.Services.Firmware;

namespace NetworkOptimizer.Web.Services.Monitoring.HealthChecks;

/// <summary>
/// Disconnected checks and the Bounce the upstream port's link remedy: both read UniFi Network rather than
/// the device, and the remedy writes through it.
/// </summary>
public sealed partial class HealthCheckRunner
{
    /// <summary>A device UniFi Network showed upgrading holds every Disconnected check on the site this long.</summary>
    internal static readonly TimeSpan UpgradeHold = TimeSpan.FromMinutes(20);

    /// <summary>A pending restore that failed is tried again this often.</summary>
    private static readonly TimeSpan PendingRestoreRetry = TimeSpan.FromSeconds(60);

    /// <summary>A bounce held before any write is planned again this often.</summary>
    private static readonly TimeSpan PortCycleHoldRetry = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<int, byte> _cyclesInFlight = new();
    private readonly ConcurrentDictionary<int, DateTime> _restoreTriedAt = new();
    private readonly ConcurrentDictionary<int, byte> _restoreAlerted = new();
    private DateTime? _upgradingSeenAt;

    /// <summary>
    /// One bounce or restore at a time per switch. Each write replaces the switch's whole
    /// <c>port_overrides</c> array, so two in flight can write back each other's disabled port.
    /// </summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _switchGates = new();

    /// <summary>How far the console's clock runs behind this server's, from the last device list.</summary>
    internal TimeSpan ConsoleSkew { get; private set; }

    /// <summary>A resolved bounce: the device list it was planned against, and the port.</summary>
    internal sealed record PortCyclePlan(IReadOnlyList<DiscoveredDevice> Devices, DiscoveredDevice Device, UpstreamPort Port);

    private async Task RunDisconnectedAsync(HealthCheckDefinition check, CheckState state, CancellationToken ct)
    {
        var devices = await ListDevicesAsync(ct);
        if (devices == null)
        {
            state.Status.Outcome = "UniFi Network is unreachable";
            return;
        }

        var wanted = Normalize(check.DeviceMac);
        var device = devices.FirstOrDefault(d => !string.IsNullOrEmpty(d.Mac) && Normalize(d.Mac) == wanted);
        if (device == null)
        {
            state.Status.Outcome = "device not found in UniFi";
            return;
        }

        await RememberAsync(check, device, ct);
        var now = DateTime.UtcNow;
        var result = HealthCheckEvaluation.EvaluateDisconnected(check, device.State, device.LastSeen, now, HeldReason(device, now), ConsoleSkew);
        await ApplyResultAsync(check, state, HealthCheckTarget.FromDevice(device, check), result, ct);
    }

    /// <summary>
    /// Why a disconnected device is expected to be down right now, or null when nothing explains it:
    /// a firmware rollout or console cycle by Network Optimizer, a planned restart, or an upgrade UniFi
    /// Network itself is running on the site.
    /// </summary>
    private string? HeldReason(DiscoveredDevice device, DateTime now)
    {
        if (_suppression.IsSiteActiveRollout(_siteSlug, now) || _suppression.IsOsCycling(_siteSlug, now))
            return "held: a firmware rollout is in progress";
        if (_suppression.IsInRolloutWindow(_siteSlug, device.Mac, now) || _suppression.IsInRestartWindow(_siteSlug, now))
            return "held: a planned restart covers the device";
        if (device.State == (int)UniFiDeviceState.Upgrading
            || (_upgradingSeenAt is { } seen && now - seen < UpgradeHold))
            return "held: UniFi Network is upgrading a device on this site";
        return null;
    }

    /// <summary>Records when UniFi Network last listed any device on the site as upgrading.</summary>
    private void NoteUpgrades(IEnumerable<DiscoveredDevice> devices, DateTime at)
    {
        if (devices.Any(d => d.State == (int)UniFiDeviceState.Upgrading))
            _upgradingSeenAt = at;
    }

    /// <summary>
    /// Bounces the link on the device's upstream port (<see cref="UpstreamPortBouncer"/>). The port's
    /// entry is saved to the check's row before the disable, so a failed restore, or a restart in
    /// between, is retried until it lands.
    /// </summary>
    private async Task<PortCycleResult> CycleUpstreamPortAsync(HealthCheckDefinition check, PortCyclePlan plan, CancellationToken ct)
    {
        var client = _connection.Client;
        if (client == null) return new(false, plan.Port, false, false, "UniFi Network is not connected");

        if (!_cyclesInFlight.TryAdd(check.Id, 0)) return new(false, plan.Port, false, false, "a port cycle is already running");
        try
        {
            var gate = SwitchGate(plan.Port.SwitchMac);
            await gate.WaitAsync(ct);
            try
            {
                RegisterBounceOutage(check, plan, DateTime.UtcNow);
                return await new UpstreamPortBouncer(_logger, check.Name).BounceAsync(client, plan.Devices, plan.Port, new CheckJournal(this, check), ct);
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            _cyclesInFlight.TryRemove(check.Id, out _);
        }
    }

    private SemaphoreSlim SwitchGate(string switchMac) => _switchGates.GetOrAdd(Normalize(switchMac), _ => new SemaphoreSlim(1, 1));

    /// <summary>
    /// What a bounce would act on, or why it is held. Everything that makes a bounce pointless or unsafe
    /// before any write is a hold here, so it costs no cooldown, daily cap, or failure alert.
    /// </summary>
    private async Task<(PortCyclePlan? Plan, string? Hold)> PlanPortCycleAsync(HealthCheckDefinition check, CancellationToken ct)
    {
        var client = _connection.Client;
        if (client == null) return (null, "UniFi Network is not connected");

        var devices = await FreshDevicesAsync(ct);
        if (devices == null) return (null, "UniFi Network did not list the site's devices");

        var device = devices.FirstOrDefault(d => UpstreamPortCycle.SameMac(d.Mac, check.DeviceMac));
        if (device == null) return (null, "UniFi Network does not list the device");

        var (port, reason) = UpstreamPortCycle.Resolve(device, devices);
        if (port == null) return (null, reason);

        var upstream = devices.FirstOrDefault(d => UpstreamPortCycle.SameMac(d.Mac, port.SwitchMac));
        if (upstream == null || upstream.State != (int)UniFiDeviceState.Connected)
            return (null, $"{port.SwitchName} is not connected to UniFi Network, so it cannot take the change");

        // Anything behind a disconnected device is already cut off, so only a reachable device's bounce can strand the restore.
        if (check.Kind != HealthCheckKind.Disconnected && await CutOffReasonAsync(device, port, devices, ct) is { } cutOff)
            return (null, cutOff);

        if (port.FromLastUplink)
        {
            try
            {
                if (UpstreamPortCycle.OccupiedByClient(port, device.Mac, await client.GetClientsAsync(ct)) is { } occupied)
                    return (null, occupied);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Health check {Check}: could not list clients to check {Port}", check.Name, port.Display);
            }
        }

        return (new PortCyclePlan(devices, device, port), null);
    }

    /// <summary>
    /// Why the bounce could never be undone (<see cref="UpstreamPortCycle.CutOffReason"/>), or null. Null
    /// too when the observers cannot be placed right now.
    /// </summary>
    internal async Task<string?> CutOffReasonAsync(
        DiscoveredDevice device, UpstreamPort port, IReadOnlyList<DiscoveredDevice> devices, CancellationToken ct)
    {
        if (_observers == null) return null;
        var observed = RolloutDeviceObserver.Observe(devices);
        try
        {
            var positions = await _observers.LocateAsync(observed, ct);
            return UpstreamPortCycle.CutOffReason(device.Mac, port, observed, positions, _isDefault);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Health check: could not place the console for {Device}", device.Name);
            return null;
        }
    }

    /// <summary>
    /// Tells the offline alerting the bounce was asked for. The devices behind the port go dark with it;
    /// the device itself is registered only when it was reachable, so a Disconnected check keeps counting.
    /// </summary>
    private void RegisterBounceOutage(HealthCheckDefinition check, PortCyclePlan plan, DateTime now)
    {
        if (check.Kind != HealthCheckKind.Disconnected)
            _suppression.Refresh(_siteSlug, check.DeviceMac, now);
        var observed = RolloutDeviceObserver.Observe(plan.Devices);
        foreach (var mac in RolloutDarkSet.DevicesCutOffFromGateway(MacNormalizer.Normalize(plan.Device.Mac), observed))
            _suppression.RefreshDark(_siteSlug, mac, now);
    }

    /// <summary>The device list read from the console now, never a cached one.</summary>
    private Task<List<DiscoveredDevice>?> FreshDevicesAsync(CancellationToken ct)
    {
        _connection.InvalidateDeviceCache();
        _devicesLoadedAt = DateTime.MinValue;
        return ListDevicesAsync(ct);
    }

    /// <summary>How long a device gets to reconnect after a bounce before the link is bounced again.</summary>
    internal static readonly TimeSpan SecondBounceWait = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan ReconnectPollInterval = TimeSpan.FromSeconds(15);

    /// <summary>
    /// A wedged uplink PHY sometimes needs two bounces to retrain, so a Disconnected check whose
    /// first bounce completed gets one more if the device stays down.
    /// </summary>
    internal static bool NeedsSecondBounce(HealthCheckDefinition check, PortCycleResult first) =>
        check.Kind == HealthCheckKind.Disconnected && first.Ok;

    /// <summary>
    /// Waits up to <see cref="SecondBounceWait"/> for UniFi Network to stop listing the device as
    /// disconnected. Any other state counts as back, as it does for the check itself.
    /// </summary>
    private async Task<bool> CameBackAsync(HealthCheckDefinition check, CancellationToken ct)
    {
        var wanted = Normalize(check.DeviceMac);
        var deadline = DateTime.UtcNow + SecondBounceWait;
        while (DateTime.UtcNow < deadline)
        {
            try { await Task.Delay(ReconnectPollInterval, ct); }
            catch (OperationCanceledException) { return true; }

            var devices = await FreshDevicesAsync(ct);
            var device = devices?.FirstOrDefault(d => !string.IsNullOrEmpty(d.Mac) && Normalize(d.Mac) == wanted);
            if (device != null && device.State != (int)UniFiDeviceState.Disconnected) return true;
        }
        return false;
    }

    /// <summary>
    /// The plan for a second bounce, or null when it must not run: the check was deleted, disabled, or
    /// changed during the wait, or a hold that stops a first bounce now applies.
    /// </summary>
    private async Task<PortCyclePlan?> SecondBouncePlanAsync(HealthCheckDefinition check, string deviceName, CancellationToken ct)
    {
        // Never throws: the first bounce is already done and must still be reported.
        string? hold;
        PortCyclePlan? plan = null;
        try
        {
            HealthCheckDefinition? stored;
            await using (var db = await CreateDbAsync(ct))
                stored = await db.HealthCheckDefinitions.AsNoTracking().FirstOrDefaultAsync(d => d.Id == check.Id, ct);

            hold = stored is not { Enabled: true, Remedy: HealthCheckRemedy.CycleUpstreamPort, Kind: HealthCheckKind.Disconnected }
                    || !UpstreamPortCycle.SameMac(stored.DeviceMac, check.DeviceMac)
                ? "the check changed"
                : SuppressionHold(check, DateTime.UtcNow);
            if (hold == null) (plan, hold) = await PlanPortCycleAsync(check, ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Health check {Check}: could not plan a second bounce", check.Name);
            (plan, hold) = (null, "the check could not be read again");
        }
        if (hold != null)
            _logger.LogInformation("Health check {Check} on {Device}: no second bounce, {Reason}", check.Name, deviceName, hold);
        return plan;
    }

    /// <summary>Why a planned event holds the remedy right now, or null.</summary>
    private string? SuppressionHold(HealthCheckDefinition check, DateTime now)
    {
        if (_suppression.IsSiteActiveRollout(_siteSlug, now) || _suppression.IsOsCycling(_siteSlug, now))
            return "a firmware rollout is in progress";
        // A device inside a restart or rollout window (its own, or an upstream one that took it dark)
        // fails its check because of that; a remedy then would restart it a second time.
        if (_suppression.IsInRolloutWindow(_siteSlug, check.DeviceMac, now))
            return "the device is in a planned restart";
        return null;
    }

    /// <summary>Writes back the port entry saved on the check's row, if one is pending.</summary>
    private Task<bool> RestorePortAsync(HealthCheckDefinition check, UniFiApiClient client, CancellationToken ct)
    {
        if (check.PortCyclePortIdx is not { } portIdx || string.IsNullOrEmpty(check.PortCycleSwitchMac)) return Task.FromResult(true);
        var snapshot = string.IsNullOrEmpty(check.PortCycleOverrideJson) ? null : JsonNode.Parse(check.PortCycleOverrideJson) as JsonObject;
        return new UpstreamPortBouncer(_logger, check.Name)
            .RestoreAsync(client, new PendingPortRestore(check.PortCycleSwitchMac, portIdx, snapshot), new CheckJournal(this, check), ct);
    }

    /// <summary>Keeps a bounce's saved port entry on the check's row and audits its writes as Network Optimizer.</summary>
    private sealed class CheckJournal(HealthCheckRunner runner, HealthCheckDefinition check) : IPortBounceJournal
    {
        public Task<bool> SaveAsync(UpstreamPort port, JsonObject? snapshot, CancellationToken ct) =>
            runner.SavePendingAsync(check, port, snapshot, ct);

        public Task ClearAsync(CancellationToken ct) => runner.ClearPendingAsync(check, ct);

        public void Disabled(UpstreamPort port, bool accepted, JsonObject? snapshot) =>
            runner._audit.Log(AuditEventBuilder.FromSystem(
                AuditCategories.Action, AuditActions.HealthCheckRemedyRun,
                outcome: accepted ? AuditOutcomes.Success : AuditOutcomes.Failure,
                targetType: "device", targetId: port.SwitchMac, targetName: port.SwitchName,
                siteSlug: runner._isDefault ? null : runner._siteSlug,
                details: new { check = check.Name, step = "disable port", port = port.PortIdx, before = snapshot?.ToJsonString() }));

        public void Restored(string switchMac, string? switchName, int portIdx, JsonObject? snapshot) =>
            runner._audit.Log(AuditEventBuilder.FromSystem(
                AuditCategories.Action, AuditActions.HealthCheckRemedyRun,
                outcome: AuditOutcomes.Success,
                targetType: "device", targetId: switchMac, targetName: switchName,
                siteSlug: runner._isDefault ? null : runner._siteSlug,
                details: new { check = check.Name, step = "restore port", port = portIdx, restored = snapshot?.ToJsonString() }));
    }

    /// <summary>Retries a pending restore in the background, at most once a minute per check.</summary>
    private void StartPendingRestore(HealthCheckDefinition check, CancellationToken ct)
    {
        if (_cyclesInFlight.ContainsKey(check.Id)) return;
        var now = DateTime.UtcNow;
        if (_restoreTriedAt.TryGetValue(check.Id, out var tried) && now - tried < PendingRestoreRetry) return;
        var client = _connection.Client;
        if (client == null) return;
        if (!_cyclesInFlight.TryAdd(check.Id, 0)) return;
        _restoreTriedAt[check.Id] = now;

        _ = Task.Run(async () =>
        {
            try
            {
                // The cached row can predate a cycle that already restored the port; only the stored row decides.
                await using (var db = await CreateDbAsync(ct))
                {
                    var stored = await db.HealthCheckDefinitions.AsNoTracking().FirstOrDefaultAsync(d => d.Id == check.Id, ct);
                    check.PortCycleSwitchMac = stored?.PortCycleSwitchMac;
                    check.PortCyclePortIdx = stored?.PortCyclePortIdx;
                    check.PortCycleOverrideJson = stored?.PortCycleOverrideJson;
                    check.PortCycleStartedAt = stored?.PortCycleStartedAt;
                }
                if (check.PortCyclePortIdx == null || string.IsNullOrEmpty(check.PortCycleSwitchMac)) return;

                // A switch the console no longer lists can take no restore: holding the row would retry forever.
                var devices = await ListDevicesAsync(ct);
                if (devices != null && !devices.Any(d => UpstreamPortCycle.SameMac(d.Mac, check.PortCycleSwitchMac)))
                {
                    _logger.LogWarning("Health check {Check}: UniFi Network no longer lists {Switch}; dropping the pending restore of port {Port}",
                        check.Name, check.PortCycleSwitchMac, check.PortCyclePortIdx);
                    await ClearPendingAsync(check, ct);
                    _restoreAlerted.TryRemove(check.Id, out _);
                    return;
                }

                bool restored;
                var gate = SwitchGate(check.PortCycleSwitchMac);
                await gate.WaitAsync(ct);
                try { restored = await RestorePortAsync(check, client, ct); }
                finally { gate.Release(); }

                if (restored)
                {
                    _restoreAlerted.TryRemove(check.Id, out _);
                    return;
                }
                if (_restoreAlerted.TryAdd(check.Id, 0))
                    await PublishRestorePendingAsync(check, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Health check {Check}: pending port restore failed", check.Name);
            }
            finally
            {
                _cyclesInFlight.TryRemove(check.Id, out _);
            }
        }, CancellationToken.None);
    }

    private async Task PublishRestorePendingAsync(HealthCheckDefinition check, CancellationToken ct)
    {
        var switchName = _devices.FirstOrDefault(d => Normalize(d.Mac) == Normalize(check.PortCycleSwitchMac ?? ""))?.Name
            ?? check.PortCycleSwitchMac;
        await _eventBus.PublishAsync(new AlertEvent
        {
            EventType = HealthCheckAlertTypes.Action,
            Source = "monitoring",
            Severity = AlertSeverity.Critical,
            Title = $"{check.Name}: port {check.PortCyclePortIdx} on {switchName} is still disabled{_siteSuffix}",
            Message = $"{check.Name} disabled port {check.PortCyclePortIdx} on {switchName} to bounce its link, and restoring its settings has not read back yet. "
                + "Network Optimizer keeps retrying every minute. To restore it by hand, re-enable the port in UniFi Network.",
            DeviceId = check.DeviceMac,
            DeviceName = check.LastKnownDeviceName ?? check.DeviceMac,
            SourceUrl = MonitoringLinks.DeviceStats(check.DeviceMac, MonitoringLinks.NowMs()),
            Tags = ["monitoring", "health-check"],
            Context = Context(check, 0, check.Remedy.ToString()),
        }, ct);
    }

    private async Task<bool> SavePendingAsync(HealthCheckDefinition check, UpstreamPort port, JsonObject? snapshot, CancellationToken ct)
    {
        var json = snapshot?.ToJsonString();
        var at = DateTime.UtcNow;
        try
        {
            await using var db = await CreateDbAsync(ct);
            var rows = await db.HealthCheckDefinitions.Where(d => d.Id == check.Id).ExecuteUpdateAsync(s => s
                .SetProperty(d => d.PortCycleSwitchMac, port.SwitchMac)
                .SetProperty(d => d.PortCyclePortIdx, port.PortIdx)
                .SetProperty(d => d.PortCycleOverrideJson, json)
                .SetProperty(d => d.PortCycleStartedAt, at), ct);
            if (rows != 1) return false;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Health check {Check}: could not save the port snapshot", check.Name);
            return false;
        }

        check.PortCycleSwitchMac = port.SwitchMac;
        check.PortCyclePortIdx = port.PortIdx;
        check.PortCycleOverrideJson = json;
        check.PortCycleStartedAt = at;
        return true;
    }

    private async Task ClearPendingAsync(HealthCheckDefinition check, CancellationToken ct)
    {
        await using var db = await CreateDbAsync(ct);
        await db.HealthCheckDefinitions.Where(d => d.Id == check.Id).ExecuteUpdateAsync(s => s
            .SetProperty(d => d.PortCycleSwitchMac, (string?)null)
            .SetProperty(d => d.PortCyclePortIdx, (int?)null)
            .SetProperty(d => d.PortCycleOverrideJson, (string?)null)
            .SetProperty(d => d.PortCycleStartedAt, (DateTime?)null), ct);

        check.PortCycleSwitchMac = null;
        check.PortCyclePortIdx = null;
        check.PortCycleOverrideJson = null;
        check.PortCycleStartedAt = null;
    }
}
