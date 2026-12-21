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

namespace NetworkOptimizer.Web.Services.Monitoring.HealthChecks;

/// <summary>
/// Disconnected checks and the Bounce the upstream port's link remedy: both read UniFi Network rather than
/// the device, and the remedy writes through it.
/// </summary>
public sealed partial class HealthCheckRunner
{
    /// <summary>A device UniFi Network showed upgrading holds every Disconnected check on the site this long.</summary>
    internal static readonly TimeSpan UpgradeHold = TimeSpan.FromMinutes(20);

    /// <summary>How long a disabled port is given to report its link down.</summary>
    private static readonly TimeSpan PortDownWait = TimeSpan.FromSeconds(60);

    /// <summary>How long the link stays down once the switch reports it down.</summary>
    private static readonly TimeSpan PortDownHold = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan PortPollInterval = TimeSpan.FromSeconds(3);

    /// <summary>Waits between reads that confirm a restore; a read straight after a write can serve the old array.</summary>
    private static readonly TimeSpan[] RestoreReadBackDelays =
        [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15)];

    /// <summary>A pending restore that failed is tried again this often.</summary>
    private static readonly TimeSpan PendingRestoreRetry = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<int, byte> _cyclesInFlight = new();
    private readonly ConcurrentDictionary<int, DateTime> _restoreTriedAt = new();
    private readonly ConcurrentDictionary<int, byte> _restoreAlerted = new();
    private DateTime? _upgradingSeenAt;

    /// <summary>Outcome of one port cycle.</summary>
    internal sealed record PortCycleResult(bool Ok, UpstreamPort? Port, bool WentDown, bool Restored, string? Error);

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
        var result = HealthCheckEvaluation.EvaluateDisconnected(check, device.State, device.LastSeen, now, HeldReason(device, now));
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
    /// Disables the device's upstream switch port through UniFi Network, waits for the link to drop,
    /// and restores the port's entry exactly as it was. The entry is saved to the check's row before
    /// the disable is sent, so a failed restore, or a restart in between, is retried until it lands.
    /// </summary>
    private async Task<PortCycleResult> CycleUpstreamPortAsync(HealthCheckDefinition check, CancellationToken ct)
    {
        var client = _connection.Client;
        if (client == null) return new(false, null, false, false, "UniFi Network is not connected");

        _devicesLoadedAt = DateTime.MinValue;
        var devices = await ListDevicesAsync(ct);
        if (devices == null) return new(false, null, false, false, "UniFi Network did not list the site's devices");

        var wanted = Normalize(check.DeviceMac);
        var device = devices.FirstOrDefault(d => !string.IsNullOrEmpty(d.Mac) && Normalize(d.Mac) == wanted);
        if (device == null) return new(false, null, false, false, "UniFi Network does not list the device");

        var (port, reason) = UpstreamPortCycle.Resolve(device, devices);
        if (port == null) return new(false, null, false, false, reason);

        var upstream = devices.First(d => Normalize(d.Mac) == Normalize(port.SwitchMac));
        if (upstream.State != (int)UniFiDeviceState.Connected)
            return new(false, port, false, false, $"{port.SwitchName} is not connected to UniFi Network, so it cannot take the change");

        var sw = await client.GetDeviceAsync(port.SwitchMac, ct);
        if (sw == null || string.IsNullOrEmpty(sw.Id)) return new(false, port, false, false, $"could not read {port.SwitchName} from UniFi Network");

        var overrides = UpstreamPortCycle.ReadOverrides(sw);
        var snapshot = UpstreamPortCycle.EntryFor(overrides, port.PortIdx)?.DeepClone() as JsonObject;
        if (snapshot != null && UpstreamPortCycle.IsDisabled(snapshot))
            return new(false, port, false, false, $"port {port.PortIdx} is disabled in UniFi Network, so it is left alone");

        if (!_cyclesInFlight.TryAdd(check.Id, 0)) return new(false, port, false, false, "a port cycle is already running");
        try
        {
            if (!await SavePendingAsync(check, port, snapshot, ct))
                return new(false, port, false, false, "could not save the port's settings before disabling it, so it was not disabled");

            var sent = false;
            try
            {
                sent = await client.UpdateDevicePortOverridesAsync(sw.Id, UpstreamPortCycle.WithDisabled(overrides, port.PortIdx), ct);
            }
            catch (UniFiPermissionException ex)
            {
                // Refused outright, so nothing changed: no restore to chase.
                await ClearPendingAsync(check, CancellationToken.None);
                return new(false, port, false, false, ex.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The write may have landed even though the call failed; the restore below covers both.
                _logger.LogWarning(ex, "Health check {Check}: disabling {Port} failed", check.Name, port.Display);
            }
            catch (OperationCanceledException) { }

            _logger.LogInformation("Health check {Check}: disabled {Port} (accepted: {Sent})", check.Name, port.Display, sent);
            _audit.Log(AuditEventBuilder.FromSystem(
                AuditCategories.Action, AuditActions.HealthCheckRemedyRun,
                outcome: sent ? AuditOutcomes.Success : AuditOutcomes.Failure,
                targetType: "device", targetId: port.SwitchMac, targetName: port.SwitchName,
                siteSlug: _isDefault ? null : _siteSlug,
                details: new { check = check.Name, step = "disable port", port = port.PortIdx, before = snapshot?.ToJsonString() }));

            var wentDown = sent && await WaitForPortDownAsync(client, port, ct);
            if (wentDown)
            {
                try { await Task.Delay(PortDownHold, ct); }
                catch (OperationCanceledException) { }
            }

            // Never on the caller's token: a shutdown mid-cycle must not leave the port disabled.
            var restored = await RestorePortAsync(check, client, CancellationToken.None);
            var error = !sent ? "UniFi Network refused to disable the port"
                : !wentDown ? $"the switch never reported port {port.PortIdx} down within {PortDownWait.TotalSeconds:0} seconds"
                : !restored ? $"port {port.PortIdx} was disabled but its settings did not read back restored yet; Network Optimizer keeps retrying"
                : null;
            return new(error == null, port, wentDown, restored, error);
        }
        finally
        {
            _cyclesInFlight.TryRemove(check.Id, out _);
        }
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

    /// <summary>Waits up to <see cref="SecondBounceWait"/> for UniFi Network to list the device as connected.</summary>
    private async Task<bool> CameBackAsync(HealthCheckDefinition check, CancellationToken ct)
    {
        var wanted = Normalize(check.DeviceMac);
        var deadline = DateTime.UtcNow + SecondBounceWait;
        while (DateTime.UtcNow < deadline)
        {
            try { await Task.Delay(ReconnectPollInterval, ct); }
            catch (OperationCanceledException) { return true; }

            _devicesLoadedAt = DateTime.MinValue;
            var devices = await ListDevicesAsync(ct);
            var device = devices?.FirstOrDefault(d => !string.IsNullOrEmpty(d.Mac) && Normalize(d.Mac) == wanted);
            if (device?.State == (int)UniFiDeviceState.Connected) return true;
        }
        return false;
    }

    private async Task<bool> WaitForPortDownAsync(UniFiApiClient client, UpstreamPort port, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + PortDownWait;
        while (DateTime.UtcNow < deadline)
        {
            try { await Task.Delay(PortPollInterval, ct); }
            catch (OperationCanceledException) { return false; }

            var sw = await client.GetDeviceAsync(port.SwitchMac, ct);
            if (sw != null && UpstreamPortCycle.PortUp(sw, port.PortIdx) == false) return true;
        }
        return false;
    }

    /// <summary>
    /// Puts the pending port's entry back and confirms it reads back. Always writes once before
    /// trusting a read: straight after the disable, a stale read can show the old array.
    /// </summary>
    private async Task<bool> RestorePortAsync(HealthCheckDefinition check, UniFiApiClient client, CancellationToken ct)
    {
        if (check.PortCyclePortIdx is not { } portIdx || string.IsNullOrEmpty(check.PortCycleSwitchMac)) return true;
        var switchMac = check.PortCycleSwitchMac;
        var snapshot = string.IsNullOrEmpty(check.PortCycleOverrideJson) ? null : JsonNode.Parse(check.PortCycleOverrideJson) as JsonObject;

        for (var write = 0; write < 2; write++)
        {
            var sw = await client.GetDeviceAsync(switchMac, ct);
            if (sw == null || string.IsNullOrEmpty(sw.Id))
            {
                _logger.LogWarning("Health check {Check}: could not read {Switch} to restore port {Port}", check.Name, switchMac, portIdx);
                return false;
            }

            bool sent;
            try
            {
                sent = await client.UpdateDevicePortOverridesAsync(
                    sw.Id, UpstreamPortCycle.WithRestored(UpstreamPortCycle.ReadOverrides(sw), portIdx, snapshot), ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Health check {Check}: restoring port {Port} on {Switch} failed", check.Name, portIdx, switchMac);
                sent = false;
            }
            if (!sent) continue;

            foreach (var delay in RestoreReadBackDelays)
            {
                await Task.Delay(delay, ct);
                var after = await client.GetDeviceAsync(switchMac, ct);
                if (after != null && UpstreamPortCycle.IsRestored(UpstreamPortCycle.ReadOverrides(after), portIdx, snapshot))
                {
                    _logger.LogInformation("Health check {Check}: restored port {Port} on {Switch}", check.Name, portIdx, switchMac);
                    _audit.Log(AuditEventBuilder.FromSystem(
                        AuditCategories.Action, AuditActions.HealthCheckRemedyRun,
                        outcome: AuditOutcomes.Success,
                        targetType: "device", targetId: switchMac, targetName: after.Name,
                        siteSlug: _isDefault ? null : _siteSlug,
                        details: new { check = check.Name, step = "restore port", port = portIdx, restored = snapshot?.ToJsonString() }));
                    await ClearPendingAsync(check, ct);
                    return true;
                }
            }
        }

        _logger.LogWarning("Health check {Check}: port {Port} on {Switch} did not read back restored", check.Name, portIdx, switchMac);
        return false;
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
                if (check.PortCyclePortIdx == null) return;

                if (await RestorePortAsync(check, client, ct))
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
