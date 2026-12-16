using System.Collections.Concurrent;

namespace NetworkOptimizer.Web.Services.Firmware;

/// <summary>
/// Remembers which devices are inside their own firmware rollout window, so the standard
/// <c>device.offline</c> and <c>device.rebooted</c> alerts stay quiet for a restart the rollout
/// asked for. The rollout's own alerts always flow; this only mutes the generic ones, and only
/// while the plan has <c>SuppressStandardAlerts</c> on. It also carries the AP Agent hold
/// (<see cref="RefreshAgentHold"/>), which is independent of that flag: not redeploying a binary
/// at a flashing access point is never a preference.
///
/// Same shape and the same deliberate staleness as <c>DeviceTransitionTracker</c>: the orchestrator
/// refreshes an entry on every pass while a device's window is open, so if the orchestrator stops,
/// crashes, or loses the site, suppression LAPSES within
/// <see cref="WindowFreshness"/> and alerting resumes. Failing to alert is worse than alerting
/// during an upgrade. <see cref="Clear"/> ends a window immediately once a step settles.
///
/// MAC keys strip separators, matching <c>DeviceTransitionTracker</c> - the writer here and the
/// readers in the evaluators must agree, or suppression silently does nothing.
/// </summary>
public class RolloutSuppressionRegistry
{
    /// <summary>
    /// How long one refresh keeps suppressing. Comfortably longer than the orchestrator's poll
    /// cadence, short enough that a forgotten entry cannot mute a real outage for long.
    /// </summary>
    public static readonly TimeSpan WindowFreshness = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<(string Site, string Mac), DateTime> _windowRefreshedAt = new();
    private readonly ConcurrentDictionary<(string Site, string Mac), DateTime> _darkRefreshedAt = new();
    private readonly ConcurrentDictionary<(string Site, string Vantage), DateTime> _wanDarkAt = new();
    private readonly ConcurrentDictionary<(string Site, string Mac), DateTime> _carrierAt = new();
    private readonly ConcurrentDictionary<(string Site, string Mac), DateTime> _agentHoldAt = new();
    private readonly ConcurrentDictionary<string, DateTime> _consoleCyclingAt = new();
    private readonly ConcurrentDictionary<string, DateTime> _osCyclingAt = new();
    private readonly ConcurrentDictionary<string, DateTime> _siteActiveAt = new();
    private readonly ConcurrentDictionary<string, DateTime> _devicesQuietAt = new();
    private readonly ConcurrentDictionary<string, DateTime> _restartActiveAt = new();
    private readonly ConcurrentDictionary<(string Site, string Mac), DateTime> _restartWindowAt = new();
    private readonly ConcurrentDictionary<string, DateTime> _restartSiteAt = new();

    /// <summary>
    /// Marks a device as inside a Device Restart's planned outage (the restarted device or one below it). Kept apart from
    /// the rollout's own windows: the rollout orchestrator's <see cref="Clear"/> and <see cref="ClearSite"/> run on every
    /// pass and would end a restart's window seconds after it opened. Only lapses, like <see cref="RefreshDark"/>.
    /// </summary>
    /// <param name="siteSlug">Site the device belongs to.</param>
    /// <param name="deviceMac">Device MAC in any format.</param>
    /// <param name="observedAt">When the window was last confirmed open.</param>
    public void RefreshRestart(string siteSlug, string? deviceMac, DateTime observedAt)
    {
        var site = NormalizeSite(siteSlug);
        var at = observedAt.ToUniversalTime();
        _restartSiteAt[site] = at;
        if (!string.IsNullOrWhiteSpace(deviceMac))
            _restartWindowAt[(site, Normalize(deviceMac))] = at;
    }

    /// <summary>
    /// Whether a Device Restart's planned outage is open anywhere on the site. For targets that name no device (a local
    /// Custom target): which device they sit behind is unknown, so the whole site's restart window covers them.
    /// </summary>
    public bool IsInRestartWindow(string siteSlug, DateTime now) =>
        _restartSiteAt.TryGetValue(NormalizeSite(siteSlug), out var at) && now.ToUniversalTime() - at <= WindowFreshness;

    /// <summary>
    /// Mutes every device's offline and reboot alerts on a site for <see cref="WindowFreshness"/> from now: a Change Control
    /// plan that writes firewall zones re-provisions the gateway, and devices can drop off for a moment. Devices only; the
    /// console's own alerts still flow. Lapses on its own, and a firmware rollout's <see cref="ClearSite"/> leaves it be.
    /// </summary>
    public void RefreshDevicesQuiet(string siteSlug, DateTime observedAt) =>
        _devicesQuietAt[NormalizeSite(siteSlug)] = observedAt.ToUniversalTime();

    /// <summary>
    /// Marks the entire site as cycling a console-level step (Network app or UniFi OS update, or a
    /// Performance Tweak that stops UniFi Network). Every device goes dark during these, not just
    /// the ones being firmware-upgraded.
    /// </summary>
    public void RefreshConsoleCycle(string siteSlug, DateTime observedAt) =>
        _consoleCyclingAt[NormalizeSite(siteSlug)] = observedAt.ToUniversalTime();

    /// <summary>Ends the console-cycle window for a site.</summary>
    public void ClearConsoleCycle(string siteSlug) =>
        _consoleCyclingAt.TryRemove(NormalizeSite(siteSlug), out _);

    /// <summary>
    /// Marks the site as cycling a UniFi OS update. The gateway reboots during these, taking
    /// WAN connectivity with it, so WAN outage alerts are suppressed in addition to the
    /// device/target alerts that <see cref="RefreshConsoleCycle"/> already covers.
    /// </summary>
    public void RefreshOsCycle(string siteSlug, DateTime observedAt) =>
        _osCyclingAt[NormalizeSite(siteSlug)] = observedAt.ToUniversalTime();

    /// <summary>Whether the site's gateway is mid-UniFi OS update (WAN expected to be down).</summary>
    public bool IsOsCycling(string siteSlug, DateTime now)
    {
        var site = NormalizeSite(siteSlug);
        return _osCyclingAt.TryGetValue(site, out var at) && now.ToUniversalTime() - at <= WindowFreshness;
    }

    /// <summary>
    /// Marks the site as having an active rollout. Any device reboot during a rollout can
    /// take downstream devices dark, so monitoring target alerts are suppressed site-wide.
    /// </summary>
    public void RefreshSiteActive(string siteSlug, DateTime observedAt) =>
        _siteActiveAt[NormalizeSite(siteSlug)] = observedAt.ToUniversalTime();

    /// <summary>
    /// Marks the site as having a device restart in flight (Dashboard Device Status). The rollout
    /// holds its next wave while this is fresh.
    /// </summary>
    public void RefreshRestartActive(string siteSlug, DateTime observedAt) =>
        _restartActiveAt[NormalizeSite(siteSlug)] = observedAt.ToUniversalTime();

    /// <summary>Ends the site's restart window once the restart settles.</summary>
    public void ClearRestartActive(string siteSlug) => _restartActiveAt.TryRemove(NormalizeSite(siteSlug), out _);

    /// <summary>Whether a device restart is in flight on this site.</summary>
    public bool IsRestartActive(string siteSlug, DateTime now) =>
        _restartActiveAt.TryGetValue(NormalizeSite(siteSlug), out var at) && now.ToUniversalTime() - at <= WindowFreshness;

    /// <summary>Whether any rollout activity is happening on this site.</summary>
    public bool IsSiteActiveRollout(string siteSlug, DateTime now)
    {
        var site = NormalizeSite(siteSlug);
        var utcNow = now.ToUniversalTime();
        return (_siteActiveAt.TryGetValue(site, out var at) && utcNow - at <= WindowFreshness)
            || (_consoleCyclingAt.TryGetValue(site, out var cycleAt) && utcNow - cycleAt <= WindowFreshness);
    }

    /// <summary>
    /// Marks a device as one an in-flight step's reboot hides from the console (see
    /// <see cref="RolloutDarkSet"/>). Unlike the step's own window this is never cleared, only
    /// left to lapse: the switch reporting back says nothing about when the devices behind it
    /// re-inform, and a switch coming back up blips the LAN for a minute after it returns.
    /// </summary>
    /// <param name="siteSlug">Site the device belongs to.</param>
    /// <param name="deviceMac">Device MAC in any format.</param>
    /// <param name="observedAt">When the window was last confirmed open.</param>
    public void RefreshDark(string siteSlug, string? deviceMac, DateTime observedAt)
    {
        if (string.IsNullOrWhiteSpace(deviceMac)) return;
        _darkRefreshedAt[(NormalizeSite(siteSlug), Normalize(deviceMac))] = observedAt.ToUniversalTime();
    }

    /// <summary>
    /// Marks a device as cycling in an in-flight step, for the WAN it may carry: a cellular modem's
    /// WAN is down while it flashes and boots, and for a carrier attach after it reports back. Lapses
    /// like <see cref="RefreshDark"/> rather than ending when the step settles, because that attach
    /// outlasts the device's return; <see cref="ClearCarrier"/> ends it for a step that never went down.
    /// </summary>
    /// <param name="siteSlug">Site the device belongs to.</param>
    /// <param name="deviceMac">Device MAC in any format.</param>
    /// <param name="observedAt">When the window was last confirmed open.</param>
    public void RefreshCarrier(string siteSlug, string? deviceMac, DateTime observedAt)
    {
        if (string.IsNullOrWhiteSpace(deviceMac)) return;
        _carrierAt[(NormalizeSite(siteSlug), Normalize(deviceMac))] = observedAt.ToUniversalTime();
    }

    /// <summary>Ends a device's carrier window at once (its step was refused or never took it down).</summary>
    public void ClearCarrier(string siteSlug, string? deviceMac)
    {
        if (string.IsNullOrWhiteSpace(deviceMac)) return;
        _carrierAt.TryRemove((NormalizeSite(siteSlug), Normalize(deviceMac)), out _);
    }

    /// <summary>
    /// Whether the WAN a device carries is expected down: the device is cycling in a rollout step,
    /// or inside a Device Restart's planned outage.
    /// </summary>
    /// <param name="siteSlug">Site the device belongs to.</param>
    /// <param name="deviceMac">Device MAC in any format.</param>
    /// <param name="now">Current time.</param>
    public bool IsCarrierCycling(string siteSlug, string? deviceMac, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(deviceMac)) return false;
        var key = (NormalizeSite(siteSlug), Normalize(deviceMac));
        var utcNow = now.ToUniversalTime();
        return (_carrierAt.TryGetValue(key, out var at) && utcNow - at <= WindowFreshness)
            || (_restartWindowAt.TryGetValue(key, out var restartAt) && utcNow - restartAt <= WindowFreshness);
    }

    /// <summary>
    /// Marks a probe vantage as cut off from the gateway by an in-flight step, so its WAN probes
    /// sit out the WAN outage verdict. Lapses like <see cref="RefreshDark"/>, for the same reason.
    /// </summary>
    /// <param name="siteSlug">Site the vantage probes for.</param>
    /// <param name="vantageId">Vantage as probe results name it ("server", "agent-{id}").</param>
    /// <param name="observedAt">When the cut-off was last confirmed.</param>
    public void RefreshWanDark(string siteSlug, string vantageId, DateTime observedAt) =>
        _wanDarkAt[(NormalizeSite(siteSlug), vantageId)] = observedAt.ToUniversalTime();

    /// <summary>Whether this vantage's WAN probes are currently cut off by a rollout step.</summary>
    /// <param name="siteSlug">Site the vantage probes for.</param>
    /// <param name="vantageId">Vantage as probe results name it.</param>
    /// <param name="now">Current time.</param>
    public bool IsWanDark(string siteSlug, string vantageId, DateTime now) =>
        _wanDarkAt.TryGetValue((NormalizeSite(siteSlug), vantageId), out var at)
            && now.ToUniversalTime() - at <= WindowFreshness;

    /// <summary>
    /// Whether this server's own path to the WAN is down for a planned event on the default site: its gateway is
    /// mid-update or restart, or a step or restart has cut the server off from the gateway.
    /// </summary>
    /// <param name="now">Current time.</param>
    public bool IsServerWanPathDown(DateTime now) =>
        IsOsCycling(SiteManagementService.DefaultSiteSlug, now)
        || IsWanDark(SiteManagementService.DefaultSiteSlug, RolloutObserverLocator.ServerVantage, now);

    /// <summary>
    /// Marks a device as inside its rollout window as of now. Called every pass while the device's
    /// step is in flight.
    /// </summary>
    /// <param name="siteSlug">Site the device belongs to.</param>
    /// <param name="deviceMac">Device MAC in any format.</param>
    /// <param name="observedAt">When the window was last confirmed open.</param>
    public void Refresh(string siteSlug, string? deviceMac, DateTime observedAt)
    {
        if (string.IsNullOrWhiteSpace(deviceMac)) return;
        _windowRefreshedAt[(NormalizeSite(siteSlug), Normalize(deviceMac))] = observedAt.ToUniversalTime();
    }

    /// <summary>
    /// Marks the device's AP Agent as held off while its own upgrade step is in flight, so the
    /// agent's supervisor does not push the binary back at a device that is flashing or booting.
    /// Unlike the alert windows, never gated on <c>SuppressStandardAlerts</c>; same staleness rule,
    /// so a crashed rollout releases the hold within <see cref="WindowFreshness"/>.
    /// </summary>
    /// <param name="siteSlug">Site the device belongs to.</param>
    /// <param name="deviceMac">Device MAC in any format.</param>
    /// <param name="observedAt">When the hold was last confirmed open.</param>
    public void RefreshAgentHold(string siteSlug, string? deviceMac, DateTime observedAt)
    {
        if (string.IsNullOrWhiteSpace(deviceMac)) return;
        _agentHoldAt[(NormalizeSite(siteSlug), Normalize(deviceMac))] = observedAt.ToUniversalTime();
    }

    /// <summary>Whether this device's AP Agent is held off by an in-flight rollout step.</summary>
    /// <param name="siteSlug">Site the device belongs to.</param>
    /// <param name="deviceMac">Device MAC in any format.</param>
    /// <param name="now">Current time.</param>
    public bool IsAgentHeld(string siteSlug, string? deviceMac, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(deviceMac)) return false;
        return _agentHoldAt.TryGetValue((NormalizeSite(siteSlug), Normalize(deviceMac)), out var at)
            && now.ToUniversalTime() - at <= WindowFreshness;
    }

    /// <summary>
    /// Ends a device's window at once, so a settled step is alertable again without waiting out
    /// the staleness. Releases the AP Agent hold too: a settled step means the redeploy is welcome.
    /// </summary>
    /// <param name="siteSlug">Site the device belongs to.</param>
    /// <param name="deviceMac">Device MAC in any format.</param>
    public void Clear(string siteSlug, string? deviceMac)
    {
        if (string.IsNullOrWhiteSpace(deviceMac)) return;
        var key = (NormalizeSite(siteSlug), Normalize(deviceMac));
        _windowRefreshedAt.TryRemove(key, out _);
        _agentHoldAt.TryRemove(key, out _);
    }

    /// <summary>
    /// Whether this device is inside a rollout window that was confirmed recently enough to trust.
    /// </summary>
    /// <param name="siteSlug">Site the device belongs to.</param>
    /// <param name="deviceMac">Device MAC in any format.</param>
    /// <param name="now">Current time.</param>
    public bool IsInRolloutWindow(string siteSlug, string? deviceMac, DateTime now)
    {
        var site = NormalizeSite(siteSlug);
        var utcNow = now.ToUniversalTime();

        if (_consoleCyclingAt.TryGetValue(site, out var cycleAt) && utcNow - cycleAt <= WindowFreshness)
            return true;

        if (string.IsNullOrWhiteSpace(deviceMac)) return false;
        if (_devicesQuietAt.TryGetValue(site, out var quietAt) && utcNow - quietAt <= WindowFreshness)
            return true;

        var key = (site, Normalize(deviceMac));
        return (_windowRefreshedAt.TryGetValue(key, out var at) && utcNow - at <= WindowFreshness)
            || (_darkRefreshedAt.TryGetValue(key, out var darkAt) && utcNow - darkAt <= WindowFreshness)
            || (_restartWindowAt.TryGetValue(key, out var restartAt) && utcNow - restartAt <= WindowFreshness);
    }

    /// <summary>Drops every window a site holds (rollout finished, aborted, or the site went away).</summary>
    /// <param name="siteSlug">Site to clear.</param>
    public void ClearSite(string siteSlug)
    {
        var site = NormalizeSite(siteSlug);
        _siteActiveAt.TryRemove(site, out _);
        // The console and OS cycle windows are deliberately NOT cleared: they lapse on their own.
        // A console restart takes devices dark for a minute or two AFTER the plan completes, and
        // clearing here let four devices alert 87 s past a rollout that had already finished.
        // The dark-set and WAN-dark windows lapse for the same reason. Device Restart windows are not the rollout's to end.
        foreach (var key in _windowRefreshedAt.Keys.Where(k => k.Site == site).ToList())
            _windowRefreshedAt.TryRemove(key, out _);
        foreach (var key in _agentHoldAt.Keys.Where(k => k.Site == site).ToList())
            _agentHoldAt.TryRemove(key, out _);
    }

    private static string Normalize(string mac) =>
        mac.Replace(":", "").Replace("-", "").ToLowerInvariant();

    // The default site is spelled both as its slug and as an empty string across the registries,
    // and a writer disagreeing with a reader here would silently disable suppression.
    private static string NormalizeSite(string? siteSlug) =>
        string.IsNullOrEmpty(siteSlug) ? SiteManagementService.DefaultSiteSlug : siteSlug;
}
