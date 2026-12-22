using NetworkOptimizer.Storage.Services;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Rolls each site's per-client byte counters up into one point per client per hour in the
/// longterm bucket, so usage over days is a few hundred rows to read rather than millions.
/// Runs a few minutes past every hour for the hour just finished, and on start resumes the range
/// its saved cursors have not covered. Idempotent: an hour is written at its own start, so a
/// re-run overwrites it.
/// </summary>
public class ClientUsageRollupService : BackgroundService
{
    /// <summary>How far back a first run reaches, matching the longest range Client Performance offers.</summary>
    private static readonly TimeSpan BackfillHorizon = TimeSpan.FromDays(30);

    /// <summary>Past the hour, so the last write window's points have landed before it is read.</summary>
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMinutes(3);

    /// <summary>
    /// A backfill is paced rather than run flat out: a week is hundreds of hour-wide scans, the
    /// store is serving charts and collectors at the same time, and the box running it is often a
    /// small NAS where one scan takes seconds. This many hours per pass, a pause between hours,
    /// and another pass soon after while still behind - a few hours for a month on fast hardware.
    /// </summary>
    private const int MaxHoursPerPass = 4;
    private static readonly TimeSpan PauseBetweenHours = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CatchUpInterval = TimeSpan.FromMinutes(1);

    private readonly MonitoringInfluxClient _influx;
    private readonly ILogger<ClientUsageRollupService> _logger;
    private readonly string _siteSlug;

    public ClientUsageRollupService(
        MonitoringInfluxRegistry influx,
        SiteDbContextFactory siteDbFactory,
        ILogger<ClientUsageRollupService> logger,
        string siteSlug = SiteManagementService.DefaultSiteSlug)
    {
        _siteSlug = string.IsNullOrEmpty(siteSlug) ? SiteManagementService.DefaultSiteSlug : siteSlug;
        _influx = influx.GetFor(_siteSlug);
        _logger = logger;

        _cursors = new RollupCursorSet(
            _ => Task.FromResult(siteDbFactory.CreateForSite(_siteSlug, _siteSlug == SiteManagementService.DefaultSiteSlug)), logger);
        _usage = _cursors.Add("client_usage", MonitoringInfluxClient.RollupVersion, OneHour, BackfillHorizon);
        _daily = _cursors.Add("wifi_client_daily", MonitoringInfluxClient.WifiClientDailyRollupVersion, TimeSpan.FromDays(1), DailyBackfillHorizon);
        _wan = _cursors.Add("client_wan", MonitoringInfluxClient.ClientWanRollupVersion, OneHour, BackfillHorizon, backward: false);
        _phy = _cursors.Add("wifi_client_phy", MonitoringInfluxClient.PhyRollupVersion, OneHour, PhyBackfillHorizon);

        var phase = StablePhaseSeconds(_siteSlug);
        _sitePhase = TimeSpan.FromSeconds(phase % (int)PhaseSpread.TotalSeconds);
        _catchUpJitter = TimeSpan.FromSeconds(phase % 20);
    }

    /// <summary>No-op: the registry owns start and stop.</summary>
    public override void Dispose() { }

    // Sites start half a minute apart, so a multi-site box does not open with every site's scans at once.
    private static int _started;

    /// <summary>
    /// Window the per-site phase spreads over. The startup stagger above only holds for the first
    /// pass: every site then schedules from the same absolute HourStart, so a multi-site box ran
    /// every site's scans on one instant every hour for the life of the process. The phase is
    /// derived from the slug, so it is stable across restarts and needs no coordination.
    /// </summary>
    private static readonly TimeSpan PhaseSpread = TimeSpan.FromMinutes(20);

    private readonly TimeSpan _sitePhase;
    private readonly TimeSpan _catchUpJitter;

    /// <summary>FNV-1a, because string.GetHashCode is randomized per process and a phase that
    /// moves on every restart cannot keep two sites apart.</summary>
    private static int StablePhaseSeconds(string slug)
    {
        var hash = 2166136261u;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(slug))
        {
            hash ^= b;
            hash *= 16777619u;
        }
        return (int)(hash % int.MaxValue);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var stagger = TimeSpan.FromSeconds(30 * (Interlocked.Increment(ref _started) - 1));
        try { await Task.Delay(TimeSpan.FromSeconds(45) + stagger, stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            var behind = false;
            try
            {
                behind = await RollupPendingAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Client usage rollup failed for site {Site}", _siteSlug);
            }

            var now = DateTime.UtcNow;
            var next = behind
                ? now + CatchUpInterval + _catchUpJitter
                : HourStart(now).AddHours(1) + SettleDelay + _sitePhase;
            try { await Task.Delay(next - now, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private static readonly TimeSpan OneHour = TimeSpan.FromHours(1);

    private readonly RollupCursorSet _cursors;

    // Wireless client and switch port bytes.
    private readonly RollupCursor _usage;

    // client_wan (gateway conntrack) rolls on its OWN cursor and version: bumping the wifi/port
    // rollup arithmetic must never re-roll conntrack data or vice versa. Forward-only - the feed
    // starts at the agent's first report, so there is no pre-existing history to backfill, and a
    // cold seed starts at the earliest covered hour rather than grinding empty ones.
    private readonly RollupCursor _wan;

    // wifi_client_daily rolls whole UTC days on its own cursor: a day-wide scan costs barely more
    // than an hour-wide one, and slicing it finer would turn a 14-unit backfill into a 336-unit one.
    // Its horizon follows the width lookback, so moving one moves both.
    private static readonly TimeSpan DailyBackfillHorizon = ApAgent.ApAgentWidthDemand.Lookback + TimeSpan.FromDays(1);
    private readonly RollupCursor _daily;

    /// <summary>
    /// Days get their own budget, not a share of the hourly one. A day-wide scan measured 1.29 s
    /// against an hour-wide 75 ms, so four of them in a pass is eight times the query load the
    /// hourly pacing was built for, on a box already serving charts. One per pass keeps a pass
    /// bounded and still finishes the backfill in about fifteen minutes.
    /// </summary>
    private const int MaxDaysPerPass = 1;

    // Rate at signal (phy_* fields) rolls hourly on its own cursor and version, back as far as the
    // PHY rate finding reads, so a version bump re-rolls only its own fields.
    private static readonly TimeSpan PhyBackfillHorizon = Monitoring.LanHealth.RadioRateDetector.Lookback;
    private readonly RollupCursor _phy;

    // Earliest hour a late client_wan batch landed in (spool replay after a tunnel outage) -
    // hours the cursor already passed hold new points until this is consumed. long.MaxValue =
    // nothing pending.
    private long _wanRewindToTicks = long.MaxValue;

    /// <summary>
    /// Notes a client_wan batch stamped in a past hour, so the WAN rollup rewinds and re-rolls
    /// from that hour on its next pass. Safe by shape: re-rolls overwrite, and the rollup is a
    /// pure sum, so rolling again with the replayed points present cannot double-count.
    /// </summary>
    public void NoteLateClientWanBatch(DateTime batchUtc)
    {
        var hour = HourStart(batchUtc).Ticks;
        long seen;
        while (hour < (seen = Interlocked.Read(ref _wanRewindToTicks))
               && Interlocked.CompareExchange(ref _wanRewindToTicks, hour, seen) != seen) { }
    }

    /// <summary>
    /// Rolls the next few pending hours: forward to the last complete hour first, then backward to
    /// the horizon for a site whose earlier backfill stopped short. True when more remain.
    /// </summary>
    private async Task<bool> RollupPendingAsync(CancellationToken ct)
    {
        if (!_influx.IsConfigured || string.IsNullOrEmpty(_influx.LongtermBucket)) return false;

        await _cursors.BeginPassAsync(ct);

        var lastComplete = HourStart(DateTime.UtcNow).AddHours(-1);
        var lastCompleteDay = DayStart(DateTime.UtcNow).AddDays(-1);
        var hours = 0;
        var days = 0;

        async Task<int> RollAsync(RollupCursor cursor, DateTime last, Func<RollupUnit, Task<int>> roll)
        {
            var daily = cursor == _daily;
            var points = 0;
            while ((daily ? days < MaxDaysPerPass : hours < MaxHoursPerPass) && cursor.NextUnit(last) is { } unit)
            {
                ct.ThrowIfCancellationRequested();
                if (hours + days > 0) await Task.Delay(PauseBetweenHours, ct);
                // Counted before it runs, so a failing hour still spends its share of the pass.
                if (daily) days++; else hours++;
                var written = await roll(unit);
                cursor.Complete(unit, written);
                points += written;
            }
            return points;
        }

        // Only hours built at the current rollup arithmetic count as rolled; hours built an older way
        // read as not rolled and are rebuilt in place. Always newest first, so a day reads right within
        // minutes of an upgrade and a month within a few hours.
        if (!_usage.Seeded)
            _usage.Seed(await _influx.QueryFirstUsageRollupHourAsync(MonitoringInfluxClient.RollupVersion, ct),
                await _influx.QueryLastUsageRollupHourAsync(MonitoringInfluxClient.RollupVersion, ct), lastComplete);

        // Days run before hours so the 720-unit hourly backfill cannot starve the 14-unit daily
        // one and leave the width rule silent for hours on an install that looks healthy.
        if (!_daily.Seeded)
            _daily.Seed(await _influx.QueryFirstWifiClientDailyRollupDayAsync(ct),
                await _influx.QueryLastWifiClientDailyRollupDayAsync(ct), lastCompleteDay);
        var dailyPoints = await RollAsync(_daily, lastCompleteDay, unit => _influx.RollupWifiClientDayAsync(unit, ct));

        var wifi = 0;
        var ports = 0;
        await RollAsync(_usage, lastComplete, async unit =>
        {
            var clientPoints = await _influx.RollupWifiClientUsageHourAsync(unit, ct);
            var portPoints = await _influx.RollupPortUsageHourAsync(unit, ct);
            wifi += clientPoints;
            ports += portPoints;
            return clientPoints + portPoints;
        });

        if (!_wan.Seeded)
        {
            var lastWan = await _influx.QueryLastClientWanRollupHourAsync(ct);
            var firstWan = lastWan.HasValue ? await _influx.QueryFirstClientWanRollupHourAsync(ct) : null;
            DateTime? coldStart = null;
            if (!lastWan.HasValue)
            {
                var coverage = await _influx.QueryClientWanCoverageHoursAsync(_wan.HorizonAt(lastComplete), lastComplete.AddHours(1), ct: ct);
                if (coverage.Count > 0) coldStart = coverage.Keys.Min();
            }
            _wan.Seed(firstWan, lastWan, lastComplete, coldStart);
        }
        // A spool replay landed points behind the cursor: rewind and re-roll forward over them.
        var rewind = Interlocked.Exchange(ref _wanRewindToTicks, long.MaxValue);
        if (rewind != long.MaxValue) _wan.RewindTo(new DateTime(rewind, DateTimeKind.Utc), lastComplete);
        var wan = await RollAsync(_wan, lastComplete, unit => _influx.RollupClientWanUsageHourAsync(unit, ct));

        var phy = 0;
        var phyFailed = false;
        try
        {
            if (!_phy.Seeded)
                _phy.Seed(await _influx.QueryFirstPhyRollupHourAsync(ct), await _influx.QueryLastPhyRollupHourAsync(ct), lastComplete);
            phy = await RollAsync(_phy, lastComplete, unit => _influx.RollupWifiClientPhyHourAsync(unit, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Left for the next pass, which retries the same hour; it never counts as work still to go in this one.
            phyFailed = true;
            _logger.LogWarning(ex, "Client rate-at-signal rollup failed for site {Site}; retrying next pass", _siteSlug);
        }

        var remaining = _usage.Remaining(lastComplete) + _daily.Remaining(lastCompleteDay) + _wan.Remaining(lastComplete)
            + (phyFailed ? 0 : _phy.Remaining(lastComplete));
        if (hours + days > 0)
            _logger.LogInformation("Client usage rollup for site {Site}: {Hours} hour(s) and {Days} day(s), rolled {From:u} to {To:u}, {Wifi} wireless, {Ports} port, {Wan} WAN, {Phy} rate-at-signal, and {Daily} per-client daily points, {Remaining} unit(s) to go",
                _siteSlug, hours, days, _usage.Oldest, _usage.Next.AddHours(-1), wifi, ports, wan, phy, dailyPoints, remaining);
        return remaining > 0;
    }

    private static DateTime HourStart(DateTime utc) =>
        new(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, DateTimeKind.Utc);

    private static DateTime DayStart(DateTime utc) =>
        new(utc.Year, utc.Month, utc.Day, 0, 0, 0, DateTimeKind.Utc);
}
