using System.Text.Json.Nodes;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Web.Services.Monitoring.HealthChecks;

/// <summary>Outcome of one link bounce.</summary>
internal sealed record PortCycleResult(bool Ok, UpstreamPort? Port, bool WentDown, bool Restored, string? Error);

/// <summary>A disabled port whose saved entry has not been written back yet.</summary>
internal sealed record PendingPortRestore(string SwitchMac, int PortIdx, JsonObject? Snapshot);

/// <summary>
/// Where a bounce keeps its saved port entry and reports its writes. The health check runner keeps the
/// entry on the check's row so a restart cannot lose it; the live test keeps it in memory.
/// </summary>
internal interface IPortBounceJournal
{
    /// <summary>Saves the port's entry before the disable is sent. False stops the bounce before any write.</summary>
    Task<bool> SaveAsync(UpstreamPort port, JsonObject? snapshot, CancellationToken ct);

    /// <summary>Forgets the saved entry once it reads back restored, or when the disable was refused.</summary>
    Task ClearAsync(CancellationToken ct);

    void Disabled(UpstreamPort port, bool accepted, JsonObject? snapshot);

    void Restored(string switchMac, string? switchName, int portIdx, JsonObject? snapshot);
}

/// <summary>
/// Bounces a device's upstream port link through UniFi Network: disables the switch or gateway port,
/// waits for the link to drop, and writes the port's entry back exactly as it was.
/// </summary>
internal sealed class UpstreamPortBouncer
{
    /// <summary>How long the switch is given to apply the disable.</summary>
    internal static readonly TimeSpan PortDownWait = TimeSpan.FromSeconds(60);

    /// <summary>How long the port stays disabled once the switch has applied it.</summary>
    private static readonly TimeSpan PortDownHold = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan PortPollInterval = TimeSpan.FromSeconds(3);

    /// <summary>How long a disable is given when the switch can show no sign of it (a port already down, no <c>provisioned_at</c>).</summary>
    private static readonly TimeSpan UnobservedApplyWait = TimeSpan.FromSeconds(30);

    /// <summary>Waits between reads that confirm a restore; a read straight after a write can serve the old array.</summary>
    private static readonly TimeSpan[] RestoreReadBackDelays =
        [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15)];

    private readonly ILogger _logger;
    private readonly string _label;

    /// <param name="logger">Logger for the bounce's steps.</param>
    /// <param name="label">Who is bouncing, for log lines (the check's name).</param>
    public UpstreamPortBouncer(ILogger logger, string label)
    {
        _logger = logger;
        _label = label;
    }

    /// <summary>
    /// Bounces the link on <paramref name="deviceMac"/>'s upstream port. The entry is saved to the journal
    /// before the disable is sent, and the restore never runs on <paramref name="ct"/>, so a shutdown
    /// mid-bounce cannot leave the port disabled.
    /// </summary>
    public async Task<PortCycleResult> BounceAsync(
        UniFiApiClient client, IReadOnlyList<DiscoveredDevice> devices, string deviceMac, IPortBounceJournal journal, CancellationToken ct)
    {
        var device = devices.FirstOrDefault(d => UpstreamPortCycle.SameMac(d.Mac, deviceMac));
        if (device == null) return new(false, null, false, false, "UniFi Network does not list the device");

        var (port, reason) = UpstreamPortCycle.Resolve(device, devices);
        if (port == null) return new(false, null, false, false, reason);
        return await BounceAsync(client, devices, port, journal, ct);
    }

    /// <summary>Bounces the link on one resolved switch or gateway port.</summary>
    public async Task<PortCycleResult> BounceAsync(
        UniFiApiClient client, IReadOnlyList<DiscoveredDevice> devices, UpstreamPort port, IPortBounceJournal journal, CancellationToken ct)
    {
        var upstream = devices.FirstOrDefault(d => UpstreamPortCycle.SameMac(d.Mac, port.SwitchMac));
        if (upstream == null) return new(false, port, false, false, $"UniFi Network does not list {port.SwitchName}");
        if (upstream.State != (int)UniFiDeviceState.Connected)
            return new(false, port, false, false, $"{port.SwitchName} is not connected to UniFi Network, so it cannot take the change");

        UniFiDeviceResponse? sw;
        try { sw = await client.GetDeviceAsync(port.SwitchMac, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Health check {Check}: could not read {Switch}", _label, port.SwitchName);
            sw = null;
        }
        if (sw == null || string.IsNullOrEmpty(sw.Id)) return new(false, port, false, false, $"could not read {port.SwitchName} from UniFi Network");

        var overrides = UpstreamPortCycle.ReadOverrides(sw);
        var baseline = UpstreamPortCycle.Baseline(sw, port.PortIdx);
        var snapshot = UpstreamPortCycle.EntryFor(overrides, port.PortIdx)?.DeepClone() as JsonObject;
        if (snapshot != null && UpstreamPortCycle.IsDisabled(snapshot))
            return new(false, port, false, false, $"port {port.PortIdx} is disabled in UniFi Network, so it is left alone");

        if (!await journal.SaveAsync(port, snapshot, ct))
            return new(false, port, false, false, "could not save the port's settings before disabling it, so it was not disabled");

        var sent = false;
        try
        {
            sent = await client.UpdateDevicePortOverridesAsync(sw.Id, UpstreamPortCycle.WithDisabled(overrides, port.PortIdx), ct);
        }
        catch (UniFiPermissionException ex)
        {
            // Refused outright, so nothing changed: no restore to chase.
            await journal.ClearAsync(CancellationToken.None);
            return new(false, port, false, false, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The write may have landed even though the call failed; the restore below covers both.
            _logger.LogWarning(ex, "Health check {Check}: disabling {Port} failed", _label, port.Display);
        }
        catch (OperationCanceledException) { }

        _logger.LogInformation("Health check {Check}: disabled {Port} (accepted: {Sent})", _label, port.Display, sent);
        journal.Disabled(port, sent, snapshot);

        var wentDown = sent && await WaitForDisableAsync(client, port, baseline, ct);
        if (wentDown)
        {
            try { await Task.Delay(PortDownHold, ct); }
            catch (OperationCanceledException) { }
        }

        var restored = await RestoreAsync(client, new PendingPortRestore(port.SwitchMac, port.PortIdx, snapshot), journal, CancellationToken.None);
        var error = !sent ? "UniFi Network refused to disable the port"
            : !wentDown ? $"{port.SwitchName} did not apply the disable within {PortDownWait.TotalSeconds:0} seconds"
            : !restored ? $"port {port.PortIdx} was disabled but its settings did not read back restored yet; Network Optimizer keeps retrying"
            : null;
        return new(error == null, port, wentDown, restored, error);
    }

    /// <summary>
    /// Puts the pending port's entry back and confirms it reads back. Always writes once before
    /// trusting a read: straight after the disable, a stale read can show the old array.
    /// </summary>
    public async Task<bool> RestoreAsync(UniFiApiClient client, PendingPortRestore pending, IPortBounceJournal journal, CancellationToken ct)
    {
        var (switchMac, portIdx, snapshot) = pending;
        for (var write = 0; write < 2; write++)
        {
            // A failed read ends this attempt, never the caller: the pending restore tries again.
            UniFiDeviceResponse? sw = null;
            try { sw = await client.GetDeviceAsync(switchMac, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Health check {Check}: reading {Switch} failed", _label, switchMac);
            }
            if (sw == null || string.IsNullOrEmpty(sw.Id))
            {
                _logger.LogWarning("Health check {Check}: could not read {Switch} to restore port {Port}", _label, switchMac, portIdx);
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
                _logger.LogWarning(ex, "Health check {Check}: restoring port {Port} on {Switch} failed", _label, portIdx, switchMac);
                sent = false;
            }
            if (!sent) continue;

            foreach (var delay in RestoreReadBackDelays)
            {
                await Task.Delay(delay, ct);
                UniFiDeviceResponse? after = null;
                try { after = await client.GetDeviceAsync(switchMac, ct); }
                catch (Exception) when (!ct.IsCancellationRequested) { }
                if (after != null && UpstreamPortCycle.IsRestored(UpstreamPortCycle.ReadOverrides(after), portIdx, snapshot))
                {
                    _logger.LogInformation("Health check {Check}: restored port {Port} on {Switch}", _label, portIdx, switchMac);
                    journal.Restored(switchMac, after.Name, portIdx, snapshot);
                    await journal.ClearAsync(ct);
                    return true;
                }
            }
        }

        _logger.LogWarning("Health check {Check}: port {Port} on {Switch} did not read back restored", _label, portIdx, switchMac);
        return false;
    }

    /// <summary>
    /// Waits for the switch to apply the disable (<see cref="UpstreamPortCycle.DisableApplied"/>). A port
    /// that can show no change is given <see cref="UnobservedApplyWait"/> instead. A failed read is
    /// another poll, never an exit: the caller must reach its restore.
    /// </summary>
    private static async Task<bool> WaitForDisableAsync(UniFiApiClient client, UpstreamPort port, PortBaseline baseline, CancellationToken ct)
    {
        if (!baseline.Observable)
        {
            try { await Task.Delay(UnobservedApplyWait, ct); }
            catch (OperationCanceledException) { return false; }
            return true;
        }

        var deadline = DateTime.UtcNow + PortDownWait;
        while (DateTime.UtcNow < deadline)
        {
            try { await Task.Delay(PortPollInterval, ct); }
            catch (OperationCanceledException) { return false; }

            UniFiDeviceResponse? sw;
            try { sw = await client.GetDeviceAsync(port.SwitchMac, ct); }
            catch (Exception)
            {
                if (ct.IsCancellationRequested) return false;
                continue;
            }
            if (sw != null && UpstreamPortCycle.DisableApplied(baseline, sw, port.PortIdx)) return true;
        }
        return false;
    }
}
