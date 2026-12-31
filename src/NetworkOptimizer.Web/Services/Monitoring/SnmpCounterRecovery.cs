using System.Collections.Concurrent;
using NetworkOptimizer.Alerts.Events;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.Auditing;

namespace NetworkOptimizer.Web.Services.Monitoring;

/// <summary>Alert event types <see cref="SnmpCounterRecovery"/> publishes. Each has a seeded rule in DefaultAlertRules.</summary>
public static class SnmpCounterAlertTypes
{
    public const string CountersMissing = "device.snmp.counters_missing";
    public const string LeftOff = "device.snmp.left_off";
    public const string Restarted = "device.snmp.restarted";
}

/// <summary>One interface as one SNMP poll read it: name, link up, and both octet counters.</summary>
public readonly record struct SnmpInterfaceRead(string IfName, bool OperUp, long InOctets, long OutOctets);

/// <summary>
/// Spots a device whose SNMP agent still answers but has stopped serving the 64-bit counters for most of its
/// interfaces: the poller then reads both octet counters of an up interface as exactly zero. A live counter
/// never reads zero both ways, so the read alone shows it, with no history from before a restart.
/// </summary>
public sealed class SnmpCounterLossDetector
{
    /// <summary>Fewer zeroed interfaces than this is ordinary (a VLAN that never carried a frame).</summary>
    public const int MinLostInterfaces = 3;
    public static readonly TimeSpan SustainFor = TimeSpan.FromMinutes(5);

    private readonly Dictionary<string, DateTime> _zeroSince = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The up interfaces reading zero both ways, when there are enough of them to count.</summary>
    public static IReadOnlyList<string> ZeroedInterfaces(IEnumerable<SnmpInterfaceRead> reads)
    {
        var zeroed = reads
            .Where(r => r.OperUp && r.InOctets == 0 && r.OutOctets == 0 && !string.IsNullOrEmpty(r.IfName))
            .Select(r => r.IfName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return zeroed.Count >= MinLostInterfaces ? zeroed : Array.Empty<string>();
    }

    /// <summary>
    /// Feeds one poll. Returns the interfaces that read zero in every poll for <see cref="SustainFor"/>, when there
    /// are enough of them, otherwise empty. Each interface has its own wait, on purpose: a device with a few idle
    /// interfaces always reads some at zero, so one wait for the device would let a single bad poll count as the fault.
    /// </summary>
    public IReadOnlyList<string> Observe(IReadOnlyList<string> zeroed, DateTime now)
    {
        // Two collectors can report one device at the same moment (an On-Site Agent handover).
        lock (_zeroSince)
        {
            foreach (var name in _zeroSince.Keys.Except(zeroed, StringComparer.OrdinalIgnoreCase).ToList())
                _zeroSince.Remove(name);
            foreach (var name in zeroed)
                _zeroSince.TryAdd(name, now);
            var sustained = zeroed.Where(name => now - _zeroSince[name] >= SustainFor).ToList();
            return sustained.Count >= MinLostInterfaces ? sustained : Array.Empty<string>();
        }
    }

    /// <summary>Whether the last poll had too few interfaces at zero to count.</summary>
    public bool Healthy
    {
        get { lock (_zeroSince) return _zeroSince.Count == 0; }
    }

    /// <summary>
    /// Whether the interfaces a restart set out to bring back have counters again. Only those count: a device can
    /// keep a few idle interfaces at zero for good.
    /// </summary>
    public static bool LostAreBack(IReadOnlyList<string> zeroed, IReadOnlyList<string> lost) =>
        zeroed.Count(z => lost.Contains(z, StringComparer.OrdinalIgnoreCase)) < MinLostInterfaces;

    /// <summary>
    /// Whether the zeroed interfaces are the fault, given how many of the device's interfaces carried traffic in the
    /// last day. The fault empties most of the counter table. Never drop the share: a few interfaces also go back to
    /// zero when a settings change recreates them, and stay there until they carry traffic again.
    /// </summary>
    public static bool IsCounterLoss(int lost, int withTraffic) =>
        lost >= MinLostInterfaces && lost * 2 >= withTraffic;
}

/// <summary>When a device's zeroed counters may be looked into, and when its SNMP may be restarted again. Thread-safe.</summary>
public sealed class SnmpRestartSchedule
{
    private readonly object _lock = new();
    private readonly List<DateTime> _restarts = [];
    private DateTime _nextCheck = DateTime.MinValue;
    private HashSet<string> _checked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Claims a check of these zeroed interfaces: hourly, or at once when enough of them were not in the last check.
    /// Idle interfaces keep the hourly check going, and a real fault must not wait for the next one. A check without a
    /// restart never adds to the backoff, on purpose: idle interfaces would otherwise delay a real fault by up to a day.
    /// </summary>
    public bool TryBeginCheck(IReadOnlyList<string> zeroed, DateTime now)
    {
        lock (_lock)
        {
            _restarts.RemoveAll(t => now - t >= SnmpCounterRecovery.MaxInterval);
            var due = now >= _nextCheck
                || zeroed.Count(name => !_checked.Contains(name)) >= SnmpCounterLossDetector.MinLostInterfaces;
            if (!due || !SnmpCounterRecovery.MayAttempt(_restarts, now)) return false;
            _nextCheck = now + SnmpCounterRecovery.MinInterval;
            _checked = new HashSet<string>(zeroed, StringComparer.OrdinalIgnoreCase);
            return true;
        }
    }

    /// <summary>Records a restart, right before SNMP is turned off, so one that fails halfway counts too.</summary>
    public void RestartStarted(DateTime now)
    {
        lock (_lock) _restarts.Add(now);
    }
}

/// <summary>
/// Restarts a device's SNMP agent when its interface counters go missing, the way an admin does it in UniFi
/// Network: clear the device's SNMP Location and Contact (SNMP off), then put them back (SNMP on). Fed by both
/// SNMP paths (this server's own poll and On-Site Agent batches). Alerts only when the restart cannot be done or
/// does not bring the counters back.
/// </summary>
public sealed class SnmpCounterRecovery
{
    /// <summary>Never restart the same device more often: each restart provisions it.</summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromHours(1);
    /// <summary>The longest wait between restarts, and how long a device stays clean before the wait drops back.</summary>
    public static readonly TimeSpan MaxInterval = TimeSpan.FromHours(24);
    /// <summary>Restarts that worked within <see cref="MaxInterval"/> before the fault counts as recurring.</summary>
    public const int RecurringRestarts = 3;
    /// <summary>A device that just booted fills its counters within seconds; zeros then are not the fault.</summary>
    public static readonly TimeSpan MinUptime = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan VerifyWithin = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan HistoryWindow = TimeSpan.FromHours(24);
    private static readonly TimeSpan ProvisionWait = TimeSpan.FromMinutes(3);
    private const int RestoreAttempts = 3;

    private sealed class DeviceState
    {
        public readonly SnmpCounterLossDetector Detector = new();
        public int Busy;
        public readonly SnmpRestartSchedule Schedule = new();
        /// <summary>Restarts that worked, within <see cref="MaxInterval"/>. Guarded by the state's lock.</summary>
        public readonly List<DateTime> Restarts = [];
        public DateTime? VerifyUntil;
        public IReadOnlyList<string> Lost = Array.Empty<string>();
        /// <summary>Set after a restart that did not help: no more restarts until the counters are seen again.</summary>
        public bool GaveUp;
        public string Name = "";
    }

    private readonly ConcurrentDictionary<string, DeviceState> _states = new();
    private readonly SiteConnectionRegistry _connections;
    private readonly MonitoringInfluxRegistry _influx;
    private readonly IAlertEventBus _alerts;
    private readonly IAuditLogger _audit;
    private readonly ILogger<SnmpCounterRecovery> _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public SnmpCounterRecovery(
        SiteConnectionRegistry connections,
        MonitoringInfluxRegistry influx,
        IAlertEventBus alerts,
        IAuditLogger audit,
        ILogger<SnmpCounterRecovery> logger)
        : this(connections, influx, alerts, audit, logger, Task.Delay) { }

    internal SnmpCounterRecovery(
        SiteConnectionRegistry connections,
        MonitoringInfluxRegistry influx,
        IAlertEventBus alerts,
        IAuditLogger audit,
        ILogger<SnmpCounterRecovery> logger,
        Func<TimeSpan, CancellationToken, Task> delay)
    {
        _connections = connections;
        _influx = influx;
        _alerts = alerts;
        _audit = audit;
        _logger = logger;
        _delay = delay;
    }

    /// <summary>
    /// Feeds one device's poll. Cheap and synchronous; a restart runs off the caller's thread.
    /// <paramref name="device"/> is the console's record for the device, when the caller has one.
    /// </summary>
    public void Observe(string siteSlug, string deviceMac, string? deviceName, UniFiDeviceResponse? device,
        IEnumerable<SnmpInterfaceRead> reads, DateTime now)
    {
        if (string.IsNullOrEmpty(deviceMac)) return;
        // A poll with no interfaces says nothing about the counters (the device is provisioning or unreachable),
        // and taking it as healthy would end a restart's check early.
        var readList = reads as IReadOnlyCollection<SnmpInterfaceRead> ?? reads.ToList();
        if (readList.Count == 0) return;
        var mac = deviceMac.ToLowerInvariant();
        var state = _states.GetOrAdd($"{siteSlug}/{mac}", _ => new DeviceState());
        state.Name = deviceName ?? device?.Name ?? mac;

        var zeroed = SnmpCounterLossDetector.ZeroedInterfaces(readList);
        var sustained = state.Detector.Observe(zeroed, now);

        // After a restart, only the interfaces it set out to bring back decide the outcome: a device can keep a
        // few idle VLANs at zero for good, and counting those would report a restart that worked as failed.
        var recovered = state.Detector.Healthy
            || (state.Lost.Count > 0 && (state.VerifyUntil != null || state.GaveUp)
                && SnmpCounterLossDetector.LostAreBack(zeroed, state.Lost));
        if (recovered)
        {
            if (state.VerifyUntil != null)
            {
                int restarts;
                lock (state)
                {
                    state.Restarts.Add(now);
                    Prune(state.Restarts, now);
                    restarts = state.Restarts.Count;
                }
                if (restarts == RecurringRestarts)
                    _ = PublishMissingAsync(siteSlug, mac, state.Name, state.Lost,
                        "This is the third time in 24 hours, and each SNMP restart brought them back. " +
                        "Network Optimizer now waits longer between restarts.");
                _logger.LogInformation("SNMP counters are back on {Device} ({Mac}, site {Slug}) after the SNMP restart",
                    state.Name, mac, siteSlug);
                var lost = state.Lost;
                _ = PublishAsync(siteSlug, SnmpCounterAlertTypes.Restarted, AlertSeverity.Info, mac, state.Name,
                    $"SNMP Restarted: {state.Name}",
                    $"{state.Name} stopped reporting traffic for {lost.Count} interfaces ({JoinNames(lost)}). " +
                    "Network Optimizer turned SNMP off and on for it, and the counters came back.");
            }
            state.VerifyUntil = null;
            state.GaveUp = false;
            return;
        }

        if (state.VerifyUntil is { } until)
        {
            if (now < until) return;
            state.VerifyUntil = null;
            state.GaveUp = true;
            _logger.LogWarning("SNMP counters still missing on {Device} ({Mac}, site {Slug}) after the SNMP restart",
                state.Name, mac, siteSlug);
            _ = PublishMissingAsync(siteSlug, mac, state.Name, state.Lost,
                "Network Optimizer turned SNMP off and on for it, and the counters did not come back.");
            return;
        }

        // Only a device the console lists can be restarted the UniFi Network way.
        if (sustained.Count == 0 || state.GaveUp || device == null) return;
        if (device is { Uptime: > 0 } && TimeSpan.FromSeconds(device.Uptime) < MinUptime) return;
        // Busy first: a check claimed while another still runs would mark its interfaces checked and never look at them.
        if (Interlocked.CompareExchange(ref state.Busy, 1, 0) != 0) return;
        if (!state.Schedule.TryBeginCheck(sustained, now))
        {
            Interlocked.Exchange(ref state.Busy, 0);
            return;
        }

        _ = Task.Run(async () =>
        {
            try { await RecoverAsync(siteSlug, mac, state, sustained); }
            catch (Exception ex) { _logger.LogWarning(ex, "SNMP restart for {Mac} (site {Slug}) failed", mac, siteSlug); }
            finally { Interlocked.Exchange(ref state.Busy, 0); }
        });
    }

    /// <summary>
    /// The wait after the nth restart in the last day: one hour, doubling each time, at most a day. Deliberate: a fault
    /// that comes back after every restart that worked would otherwise provision the device every hour for good.
    /// </summary>
    public static TimeSpan Backoff(int attempts) =>
        attempts <= 1 ? MinInterval : TimeSpan.FromTicks(Math.Min(MaxInterval.Ticks, MinInterval.Ticks << Math.Min(attempts - 1, 10)));

    /// <summary>Whether a restart may start now, given the restarts in the last day (oldest first).</summary>
    public static bool MayAttempt(IReadOnlyList<DateTime> attempts, DateTime now) =>
        attempts.Count == 0 || now - attempts[^1] >= Backoff(attempts.Count);

    /// <summary>
    /// Where the traffic history starts: a day back, or the device's boot when that is later. A boot sets every
    /// counter to zero, so traffic from before it says nothing about an interface that has been idle since.
    /// </summary>
    public static DateTime HistoryStart(DateTime now, long uptimeSeconds) =>
        uptimeSeconds > 0 && uptimeSeconds < HistoryWindow.TotalSeconds ? now.AddSeconds(-uptimeSeconds) : now - HistoryWindow;

    private static void Prune(List<DateTime> times, DateTime now) => times.RemoveAll(t => now - t >= MaxInterval);

    private async Task RecoverAsync(string slug, string mac, DeviceState state, IReadOnlyList<string> zeroed)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var ct = cts.Token;

        // Only interfaces that carried traffic in the last day count: a device whose counter table never covered
        // an interface reads it as zero forever, and restarting SNMP would not change that.
        var now = DateTime.UtcNow;
        var hadTraffic = await _influx.GetFor(slug).QueryInterfacesWithTrafficAsync(mac, now - HistoryWindow, now, ct);
        if (hadTraffic == null) return;
        var lost = zeroed.Where(hadTraffic.Contains).ToList();
        if (!SnmpCounterLossDetector.IsCounterLoss(lost.Count, hadTraffic.Count))
        {
            _logger.LogDebug("SNMP zero counters on {Mac} (site {Slug}) cover {Lost} of {Total} interfaces with recent traffic; no restart",
                mac, slug, lost.Count, hadTraffic.Count);
            return;
        }

        var conn = _connections.GetFor(slug);
        var client = conn.Client;
        var device = client == null ? null
            : (await client.GetDevicesAsync(ct, useCache: false))?
                .FirstOrDefault(d => string.Equals(d.Mac, mac, StringComparison.OrdinalIgnoreCase));
        if (client == null || device == null || string.IsNullOrEmpty(device.Id))
        {
            _logger.LogWarning("SNMP counters missing on {Device} ({Mac}, site {Slug}); the UniFi Console did not return the device, so no SNMP restart",
                state.Name, mac, slug);
            return;
        }
        // Read again from the boot, with the console's fresh uptime: the caller's record can predate a reboot.
        var historyStart = HistoryStart(now, device.Uptime);
        if (historyStart > now - HistoryWindow)
        {
            hadTraffic = await _influx.GetFor(slug).QueryInterfacesWithTrafficAsync(mac, historyStart, now, ct);
            if (hadTraffic == null) return;
            lost = zeroed.Where(hadTraffic.Contains).ToList();
            if (!SnmpCounterLossDetector.IsCounterLoss(lost.Count, hadTraffic.Count))
            {
                _logger.LogDebug("SNMP zero counters on {Mac} (site {Slug}) cover {Lost} of {Total} interfaces with traffic since its boot; no restart",
                    mac, slug, lost.Count, hadTraffic.Count);
                return;
            }
        }
        state.Lost = lost;

        var location = device.SnmpLocation ?? "";
        var contact = device.SnmpContact ?? "";
        // Never set a value the admin did not: with both empty, SNMP is already off and there is nothing to restart.
        if (location.Length == 0 && contact.Length == 0) return;

        _logger.LogInformation("SNMP counters missing on {Device} ({Mac}, site {Slug}) for {Count} interfaces; restarting SNMP",
            state.Name, mac, slug, lost.Count);
        state.Schedule.RestartStarted(DateTime.UtcNow);
        try
        {
            if (!await client.UpdateDeviceSnmpAsync(device.Id, "", "", ct))
            {
                Audit(slug, mac, state.Name, AuditOutcomes.Failure, "off", location, contact, lost);
                return;
            }
        }
        catch (UniFiPermissionException)
        {
            Audit(slug, mac, state.Name, AuditOutcomes.Denied, "off", location, contact, lost);
            state.GaveUp = true;
            await PublishMissingAsync(slug, mac, state.Name, lost,
                "Network Optimizer could not turn SNMP off and on for it: the UniFi account lacks permission to change device settings. " +
                "In UniFi Network, give this account Network: Full (Site Admin in older versions).");
            return;
        }

        // From here SNMP is off, so the rest gets its own budget: the first one may be spent on a slow console.
        using var restoreCts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        ct = restoreCts.Token;
        try { await WaitForProvisionAsync(client, mac, ct); }
        catch (OperationCanceledException) { }

        // Restore on purpose even after a failed wait: a device left with SNMP off stops all monitoring of it.
        for (var attempt = 1; attempt <= RestoreAttempts; attempt++)
        {
            try
            {
                using var attemptCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                if (await client.UpdateDeviceSnmpAsync(device.Id, location, contact, attemptCts.Token))
                {
                    Audit(slug, mac, state.Name, AuditOutcomes.Success, "restarted", location, contact, lost);
                    state.VerifyUntil = DateTime.UtcNow + VerifyWithin;
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Putting SNMP back on {Mac} (site {Slug}) failed, try {Attempt}", mac, slug, attempt);
            }
            if (attempt < RestoreAttempts) await _delay(TimeSpan.FromSeconds(10), CancellationToken.None);
        }

        Audit(slug, mac, state.Name, AuditOutcomes.Failure, "left_off", location, contact, lost);
        state.GaveUp = true;
        await PublishAsync(slug, SnmpCounterAlertTypes.LeftOff, AlertSeverity.Critical, mac, state.Name,
            $"SNMP Left Off: {state.Name}",
            $"Network Optimizer turned SNMP off for {state.Name} to restart it, then could not turn it back on. " +
            $"In UniFi Network, set this device's SNMP Location back to \"{location}\".");
    }

    /// <summary>Waits until the console shows the device connected again after the SNMP-off provision.</summary>
    private async Task WaitForProvisionAsync(UniFiApiClient client, string mac, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + ProvisionWait;
        // A first look straight after the write still sees the old state, so give the console time to start.
        await _delay(TimeSpan.FromSeconds(15), ct);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var d = (await client.GetDevicesAsync(ct, useCache: false))?
                    .FirstOrDefault(x => string.Equals(x.Mac, mac, StringComparison.OrdinalIgnoreCase));
                if (d is { State: 1 }) return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Device state read during the SNMP restart of {Mac} failed", mac);
            }
            await _delay(TimeSpan.FromSeconds(10), ct);
        }
    }

    private Task PublishMissingAsync(string slug, string mac, string name, IReadOnlyList<string> lost, string why) =>
        PublishAsync(slug, SnmpCounterAlertTypes.CountersMissing, AlertSeverity.Warning, mac, name,
            $"SNMP Counters Missing: {name}",
            $"{name} still answers SNMP, but stopped reporting traffic for {lost.Count} interfaces ({JoinNames(lost)}). {why}");

    private static string JoinNames(IReadOnlyList<string> names) =>
        string.Join(", ", names.Take(8)) + (names.Count > 8 ? ", ..." : "");

    private async Task PublishAsync(string slug, string eventType, AlertSeverity severity, string mac, string name,
        string title, string message)
    {
        var suffix = slug == SiteManagementService.DefaultSiteSlug ? "" : $" (site {slug})";
        try
        {
            await new SiteAlertEventBus(_alerts, slug).PublishAsync(new AlertEvent
            {
                EventType = eventType,
                Source = "device",
                Severity = severity,
                Title = title + suffix,
                Message = message,
                DeviceId = mac,
                DeviceName = name,
                SourceUrl = MonitoringLinks.Device(mac, MonitoringLinks.NowMs()),
                Tags = ["device", "snmp"],
                Context = new Dictionary<string, string> { ["device_mac"] = mac },
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not publish {EventType} for {Mac}", eventType, mac);
        }
    }

    private void Audit(string slug, string mac, string name, string outcome, string step,
        string location, string contact, IReadOnlyList<string> lost) =>
        _audit.Log(AuditEventBuilder.FromSystem(
            AuditCategories.Action, AuditActions.DeviceSnmpRestarted, outcome,
            targetType: "device", targetId: mac, targetName: name,
            siteSlug: slug == SiteManagementService.DefaultSiteSlug ? null : slug,
            details: new
            {
                step,
                reason = "interface counters missing",
                interfaces = string.Join(",", lost),
                snmpLocation = location,
                snmpContact = contact,
            }));
}
