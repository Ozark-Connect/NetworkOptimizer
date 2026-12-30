using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Storage.Models;

namespace NetworkOptimizer.Web.Services.Monitoring;

/// <summary>
/// Re-runs upstream tracer discovery on a 7-day cadence (locked Gate 2 decision 6).
/// When the new candidate set differs from what's currently committed, flips
/// MonitoringSettings.UpstreamDiscoveryNeedsReview = true so the Monitoring page
/// can surface a banner. Never silently replaces targets - the user reviews and
/// commits, just like the first run.
///
/// Ticks hourly to evaluate the threshold; the actual discovery sweep only happens
/// when 7 days have elapsed since LastUpstreamDiscoveryAt.
/// </summary>
public class UpstreamRediscoveryService : BackgroundService
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan RediscoveryThreshold = TimeSpan.FromDays(7);

    // An auto-discovered ASN must be absent from this many gated increments before it's a removal
    // candidate. Combined with AbsentIncrementGate, that's a real-time floor (3 increments >= 6h
    // apart => absence sustained >= ~12h), long enough to ride out maintenance windows and to keep
    // a transit provider's brief drain from confirming.
    private const int RemovalConfirmRuns = 3;

    // Per-ASN minimum time between miss-counter increments. A completed run that finds an ASN still
    // absent but within this window of its last increment HOLDS the count instead of advancing, so
    // rapid manual traces (or a tight recheck) can't stack the counter - absence has to persist
    // across real time, not just across runs. Kept in step with PendingRecheckInterval so scheduled
    // rechecks reliably clear the gate.
    private static readonly TimeSpan AbsentIncrementGate = TimeSpan.FromHours(6);

    // While a removal counter is pending (some ASN currently absent), re-check on this shorter
    // cadence instead of the full threshold, so a real removal confirms in ~12-18h rather than
    // ~3 weeks and a transient miss clears quickly. Matched to AbsentIncrementGate so each recheck
    // lands just past the gate and actually advances the counter.
    private static readonly TimeSpan PendingRecheckInterval = TimeSpan.FromHours(6);

    private readonly IDbContextFactory<NetworkOptimizerDbContext> _dbFactory;
    private readonly NetworkOptimizer.Storage.Services.SiteDbContextFactory _siteDbFactory;
    private readonly UpstreamTracerRegistry _tracerRegistry;
    private readonly NetworkOptimizer.Web.Services.AgentTunnelRegistry _tunnelRegistry;
    private readonly ILogger<UpstreamRediscoveryService> _logger;

    private readonly NetworkOptimizer.Core.ISiteWorkGate _siteWorkGate;
    private readonly SiteVantageDnsResolver? _dnsResolver;
    private readonly UpstreamDiscoveryGate? _healthGate;
    private readonly Auditing.IAuditLogger? _audit;
    private readonly PathMap.PathRouteRecorder? _routes;

    // A run where more than this share of candidates failed reachability, after a committed run
    // where fewer than DegradedBaselineShare did, measured the WAN's state, not the path.
    internal const double DegradedFailShare = 0.5;
    internal const double DegradedBaselineShare = 0.2;

    public UpstreamRediscoveryService(
        IDbContextFactory<NetworkOptimizerDbContext> dbFactory,
        NetworkOptimizer.Storage.Services.SiteDbContextFactory siteDbFactory,
        UpstreamTracerRegistry tracerRegistry,
        NetworkOptimizer.Core.ISiteWorkGate siteWorkGate,
        NetworkOptimizer.Web.Services.AgentTunnelRegistry tunnelRegistry,
        ILogger<UpstreamRediscoveryService> logger,
        SiteVantageDnsResolver? dnsResolver = null,
        UpstreamDiscoveryGate? healthGate = null,
        Auditing.IAuditLogger? audit = null,
        PathMap.PathRouteRecorder? routes = null)
    {
        _routes = routes;
        _healthGate = healthGate;
        _audit = audit;
        _dnsResolver = dnsResolver;
        _tunnelRegistry = tunnelRegistry;
        _dbFactory = dbFactory;
        _siteDbFactory = siteDbFactory;
        _tracerRegistry = tracerRegistry;
        _siteWorkGate = siteWorkGate;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // First tick after a short warm-up so we don't run on the same boot as the
        // app starting. Re-discovery is cheap but it does fire 10 traceroutes.
        await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await TickAsync(stoppingToken); }
            catch (Exception ex) { _logger.LogWarning(ex, "Upstream re-discovery tick failed"); }

            try { await Task.Delay(TickInterval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        // Each enabled site re-discovers independently: its own per-site tracer (own
        // vantage + gateway) writing to its own DB. Default site first.
        List<(string Slug, bool IsDefault)> sites;
        try
        {
            await using var mainDb = await _dbFactory.CreateDbContextAsync(ct);
            sites = (await mainDb.Sites.AsNoTracking().Where(s => s.Enabled)
                    .Select(s => new { s.Slug, s.IsDefault }).ToListAsync(ct))
                .Select(s => (s.Slug, s.IsDefault))
                .OrderBy(x => x.IsDefault ? 0 : 1)
                .ToList();
        }
        catch { sites = new(); }
        // Pre-multisite installs have no Sites rows; fall back to the default site.
        if (sites.Count == 0)
            sites = new() { (SiteManagementService.DefaultSiteSlug, true) };

        foreach (var (slug, isDefault) in sites)
        {
            if (ct.IsCancellationRequested) return;
            // Re-discovery drives gateway SSH, traceroutes, and monitoring-target writes, so a site
            // licensing has closed must not tick at all.
            if (!_siteWorkGate.IsSiteOperational(slug))
            {
                _logger.LogDebug("Skipping upstream re-discovery for non-operational site {Slug}", slug);
                continue;
            }
            try { await TickSiteAsync(slug, isDefault, ct); }
            catch (Exception ex) { _logger.LogWarning(ex, "Upstream re-discovery tick failed for site {Slug}", slug); }
        }
    }

    private async Task TickSiteAsync(string slug, bool isDefault, CancellationToken ct)
    {
        var tracer = _tracerRegistry.GetFor(slug);
        await using var db = isDefault
            ? await _dbFactory.CreateDbContextAsync(ct)
            : _siteDbFactory.CreateForSite(slug, isDefault: false);
        var settings = await db.MonitoringSettings.FirstOrDefaultAsync(ct);
        if (settings == null || !settings.Enabled) return;

        // Settle any target whose address has not been resolved to a local/not-local answer yet.
        // A batch at a time, nulls only, so it costs nothing once a site is settled.
        try
        {
            var resolver = _dnsResolver;
            var settled = await LocalTargetResolver.SweepUnresolvedAsync(db, _logger, ct,
                resolver == null ? null : (host, token) => resolver.ResolveAddressesAsync(slug, host, token));
            if (settled > 0)
            {
                await db.SaveChangesAsync(ct);
                _logger.LogDebug("Resolved {Count} target(s) as local or not for site {Slug}", settled, slug);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not resolve local targets for site {Slug} this tick", slug);
        }

        // Keep Custom/Internet witness targets' ancestry filled and fresh every tick (hourly),
        // independent of the 7-day full re-discovery cadence below. They aren't part of the sweep,
        // so this is what keeps them usable as routes-through witnesses.
        if (_routes != null) await tracer.BackfillWitnessAncestryAsync(_routes, ct);

        // Secondary WANs discover on their own per-WAN cadence, before the primary's gates below:
        // a primary WAN sitting in "needs review" must not stall the other WANs' discovery, and
        // there is nothing to review for them anyway (they commit as they go). No contexts means
        // this returns immediately, which is every single-WAN install.
        // WANs a confirmed Path Map path shift asked to re-discover early (at most once a day each).
        HashSet<string> shiftDue;
        try { shiftDue = await PathMap.ShiftRediscovery.DueAsync(db, DateTime.UtcNow, ct); }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read path-shift re-discovery requests for site {Slug}", slug);
            shiftDue = new HashSet<string>();
        }

        await RunWanContextDiscoveriesAsync(slug, db, shiftDue, ct);

        // A flagged review waits for the operator. Its candidates live only in the tracer's memory, so
        // after a restart the banner would open a card with nothing to review: run again to rebuild it.
        var rebuildReview = settings.UpstreamDiscoveryNeedsReview && ReviewIsLost(tracer.State.Step);
        if (settings.UpstreamDiscoveryNeedsReview && !rebuildReview) return;
        if (!settings.LastUpstreamDiscoveryAt.HasValue) return; // never committed - nothing to re-discover

        // While a count is pending, run on the shorter recheck cadence so a genuine removal confirms
        // quickly and a transient miss clears, instead of waiting a full 7-day cycle each time. Each
        // counter stores null when nothing is in flight. A count on a WAN no context owns is the
        // primary run's; a vantage WAN's counts move only that WAN's cadence.
        var threshold = await PrimaryHasPendingRecheckAsync(db, ct) ? PendingRecheckInterval : RediscoveryThreshold;

        var sinceLast = DateTime.UtcNow - settings.LastUpstreamDiscoveryAt.Value;
        var shiftEarly = shiftDue.Contains(PathMap.ShiftRediscovery.PrimaryKey);
        if (sinceLast < threshold && !shiftEarly && !rebuildReview) return;

        if (!await HealthGateAllowsAsync(slug, null, "the primary WAN", ct)) return;

        if (rebuildReview)
            _logger.LogInformation("Running upstream re-discovery on site {Slug} to rebuild the pending review, which the app lost when it restarted", slug);
        else if (sinceLast < threshold)
        {
            _logger.LogInformation("Running upstream re-discovery early on site {Slug}: a target's route shifted (last commit {Days:0.0} days ago)", slug, sinceLast.TotalDays);
            await PathMap.ShiftRediscovery.MarkRanAsync(db, PathMap.ShiftRediscovery.PrimaryKey, DateTime.UtcNow, ct);
        }
        else
            _logger.LogInformation("Running scheduled upstream re-discovery on site {Slug} (last commit {Days:0.0} days ago)", slug, sinceLast.TotalDays);

        await tracer.StartDiscoveryAsync(ct);
        await tracer.WaitForCompletionAsync();

        // After WaitForCompletionAsync, the state machine has settled (ReviewingResults
        // on success, Failed otherwise). The tracer state holds the new candidate set.
        if (tracer.State.Step != TracerStep.ReviewingResults)
        {
            _logger.LogInformation("Re-discovery on site {Slug} finished in state {Step}; no review flag set", slug, tracer.State.Step);
            return;
        }

        await CompletePrimaryRunAsync(db, tracer, settings, slug, ct);
    }

    /// <summary>
    /// Whether a flagged review's candidates are gone: the tracer holds no review and is not running
    /// (a restart rehydrates it as Done, or it is Idle or Failed). A run in progress is left alone.
    /// </summary>
    internal static bool ReviewIsLost(TracerStep step) => step is TracerStep.Idle or TracerStep.Done or TracerStep.Failed;

    /// <summary>
    /// What a completed scheduled run of the primary WAN does: discard a degraded run, run the shared
    /// counters, then roll the cadence forward when nothing changed or flag the review when it did.
    /// It never commits: the primary WAN's changes are the operator's to save.
    /// </summary>
    internal async Task CompletePrimaryRunAsync(NetworkOptimizerDbContext db, UpstreamTracerService tracer,
        MonitoringSettings settings, string slug, CancellationToken ct)
    {
        // Left Idle without touching the review flag, so the next tick retries and the panel shows the committed state.
        if (await DiscardsDegradedRunAsync(db, tracer.State, tracer.State.WanInterface ?? "wan", slug, "the primary WAN", ct))
        {
            tracer.ResetToIdle();
            return;
        }

        await ApplyAutomaticRunCountersAsync(db, tracer, tracer.State.WanInterface ?? "wan",
            isUnboundRun: true, slug, "the primary WAN", ct);
        // The counters may have paused or resumed rows: the review's diff shows only what Save changes.
        await tracer.RefreshReviewBaselineAsync(ct);

        // The tracer already ran the shared post-run evaluation when the run settled in
        // ReviewingResults - it does the same for manually-started runs, so the absence counters
        // advance exactly once per completed run regardless of who initiated it. Read the staged
        // outcome here.
        var added = tracer.State.DiscoveryAddedAsns;
        var removedToPause = tracer.State.RemovedTransitAsns;
        var ispChange = tracer.State.IspChange;

        if (added.Count == 0 && removedToPause.Count == 0 && ispChange == null)
        {
            _logger.LogInformation("Re-discovery on site {Slug} matched committed ASNs (no actionable change); rolling forward LastUpstreamDiscoveryAt", slug);
            settings.LastUpstreamDiscoveryAt = DateTime.UtcNow;
            // A review flagged earlier and rebuilt here no longer holds: nothing is left to review.
            settings.UpstreamDiscoveryNeedsReview = false;
            settings.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            // Don't auto-commit; just reset the tracer state since there's nothing to review.
            tracer.ResetToIdle();
            return;
        }

        _logger.LogInformation("Re-discovery on site {Slug} found upstream changes; flagging for review. Added: [{Added}] Off-path (to pause): [{Removed}] ISP change: {IspChange}",
            slug, string.Join(", ", added), string.Join(", ", removedToPause.Select(r => $"AS{r.AsnNumber}")),
            ispChange == null ? "none" : $"AS{ispChange.OldAsnNumber} -> AS{ispChange.NewAsnNumber}");

        settings.UpstreamDiscoveryNeedsReview = true;
        settings.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        // Leave the tracer in ReviewingResults so the user lands on the candidate set
        // when they open the Monitoring page and click the banner.
    }

    /// <summary>
    /// Discovers the upstream path of every WAN that has a context, one WAN at a time.
    ///
    /// Each run waits for the health gate, and a run that comes back degraded is not committed.
    /// The commit is automatic, so it never pauses an existing target on one run's verdict; the
    /// shared counters pause one whose verdict holds across runs, as they do for the primary WAN.
    ///
    /// Each context traces the WAN it names, bound the way its targets are probed, and its
    /// access/transit targets are committed straight away rather than staged for review: the
    /// review flag is the primary WAN's alone, and the Upstream Path Discovery panel's per-WAN view
    /// is an affordance, not a gate (owner-confirmed with Phase 3 of multi-WAN monitoring).
    /// Committing is what gives that WAN targets to probe and hop ancestry to grade at all - the
    /// alternative is discovering nothing for it.
    ///
    /// Cadence is per-WAN, off that WAN's own <see cref="WanDiscoveryContext.LastDiscoveryAt"/>,
    /// so the WANs don't all sweep on the same hour and a new context discovers on the next tick.
    /// Best-effort per context: one WAN that can't be traced (its agent offline, the WAN gone)
    /// doesn't stop the others.
    /// </summary>
    /// <param name="slug">Site being ticked.</param>
    /// <param name="db">The site's database.</param>
    /// <param name="shiftDue">WANs a confirmed path shift asked to re-discover early.</param>
    /// <param name="ct">Cancellation.</param>
    private async Task RunWanContextDiscoveriesAsync(string slug, NetworkOptimizerDbContext db, IReadOnlySet<string> shiftDue,
        CancellationToken ct)
    {
        List<WanContext> contexts;
        try
        {
            contexts = await db.WanContexts.AsNoTracking().OrderBy(c => c.Id).ToListAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Couldn't read WAN contexts for site {Slug}; skipping per-WAN discovery", slug);
            return;
        }
        if (contexts.Count == 0) return;

        var lastByWan = await db.WanDiscoveryContexts.AsNoTracking()
            .ToDictionaryAsync(c => c.WanInterface, c => c.LastDiscoveryAt, StringComparer.OrdinalIgnoreCase, ct);

        var recheckWans = await LoadRecheckPendingWansAsync(db, ct);
        var scheduled = ContextsDueForDiscovery(contexts, lastByWan, DateTime.UtcNow, RediscoveryThreshold, recheckWans, PendingRecheckInterval);
        var early = contexts.Where(c => !string.IsNullOrWhiteSpace(c.WanInterface) && shiftDue.Contains(c.WanInterface!)
            && !scheduled.Any(s => s.Id == c.Id)).ToList();
        foreach (var context in scheduled.Concat(early))
        {
            if (ct.IsCancellationRequested) return;
            if (!CanBindForContext(context, slug))
            {
                _logger.LogWarning(
                    "Skipping upstream discovery for WAN context '{Context}' ({Wan}) on site {Slug}: it binds to "
                    + "interface {Interface}, and the assigned agent does not report source binding. Tracing anyway "
                    + "would leave by the agent's own route and record another WAN's hops as this one's. Update the agent.",
                    context.Name, context.WanInterface, slug, context.InterfaceName);
                continue;
            }
            try
            {
                var label = $"WAN context '{context.Name}' ({context.WanInterface})";
                if (!await HealthGateAllowsAsync(slug, context.WanInterface, label, ct)) continue;

                var tracer = _tracerRegistry.GetForContext(slug, context);
                _logger.LogInformation("Running upstream discovery for WAN context '{Context}' ({Wan}) on site {Slug}",
                    context.Name, context.WanInterface, slug);
                // Due early or on schedule, the run satisfies a path shift's request either way.
                if (shiftDue.Contains(context.WanInterface!))
                    await PathMap.ShiftRediscovery.MarkRanAsync(db, context.WanInterface!, DateTime.UtcNow, ct);
                await tracer.StartDiscoveryAsync(ct);
                await tracer.WaitForCompletionAsync();
                if (tracer.State.Step != TracerStep.ReviewingResults)
                {
                    _logger.LogInformation("WAN context '{Context}' ({Wan}) discovery finished in state {Step}: {Reason}",
                        context.Name, context.WanInterface, tracer.State.Step, tracer.State.FailureMessage ?? "no candidates");
                    continue;
                }
                await CompleteContextRunAsync(db, tracer, context, slug, label, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Upstream discovery failed for WAN context '{Context}' ({Wan}) on site {Slug}",
                    context.Name, context.WanInterface, slug);
            }
        }
    }

    /// <summary>
    /// What a completed run of a vantage WAN does: discard a degraded run, run the shared counters
    /// (the same ones the primary WAN runs), then commit automatically, since a vantage WAN has no
    /// review gate (the panel's per-WAN view is an affordance, not a gate). The commit never pauses on
    /// one run's verdict; each target it adds, pauses, or resumes is logged and audited.
    /// </summary>
    internal async Task CompleteContextRunAsync(NetworkOptimizerDbContext db, UpstreamTracerService tracer,
        WanContext context, string slug, string label, CancellationToken ct)
    {
        if (await DiscardsDegradedRunAsync(db, tracer.State, context.WanInterface!, slug, label, ct))
        {
            tracer.ResetToIdle();
            return;
        }

        await ApplyAutomaticRunCountersAsync(db, tracer, context.WanInterface!, isUnboundRun: false, slug, label, ct);

        // Counted before the commit, which clears the review lists.
        var detail = new
        {
            wan = context.WanInterface,
            accessHops = tracer.State.AccessHops.Count(h => h.Enabled),
            transitAsns = tracer.State.TransitAsns.Count(t => t.Enabled),
            unreachable = tracer.State.ReachabilityFailed,
            checkedCandidates = tracer.State.ReachabilityChecked,
        };
        var changes = await tracer.CommitResultsAsync(automatic: true, ct);
        // Same action as an operator's commit, so both show together in the Audit Log.
        _audit?.Log(Auditing.AuditEventBuilder.FromSystem(
            NetworkOptimizer.Storage.Models.Identity.AuditCategories.Action,
            NetworkOptimizer.Storage.Models.Identity.AuditActions.MonitoringSetupChanged,
            targetType: "upstream_discovery",
            targetId: context.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            targetName: context.Name,
            siteSlug: slug,
            details: new { detail.wan, detail.accessHops, detail.transitAsns, detail.unreachable, detail.checkedCandidates,
                added = changes.Added.Count, paused = changes.Paused.Count, resumed = changes.Resumed.Count }));

        foreach (var row in changes.Added)
        {
            _logger.LogInformation("Added upstream target {Name} ({Address}) for {Label} on site {Slug}: found by an automatic discovery run",
                row.Name, row.Address, label, slug);
            AuditTargetChange(row, slug, enabled: true, "found by an automatic discovery run");
        }
        foreach (var row in changes.Paused)
        {
            _logger.LogInformation("Paused upstream target {Name} ({Address}) for {Label} on site {Slug}: {Reason}",
                row.Name, row.Address, label, slug, row.PauseReason ?? "paused by an automatic discovery commit");
            AuditTargetChange(row, slug, enabled: false, row.PauseReason ?? "paused by an automatic discovery commit");
        }
        foreach (var row in changes.Resumed)
        {
            _logger.LogInformation("Resumed upstream target {Name} ({Address}) for {Label} on site {Slug}: resumed by an automatic discovery commit",
                row.Name, row.Address, label, slug);
            AuditTargetChange(row, slug, enabled: true, "resumed by an automatic discovery commit");
        }
    }

    /// <summary>
    /// The counters every accepted automatic run feeds, primary and vantage alike, in one place so
    /// the two paths cannot drift apart: a network back on the path, unanswered, customer premises,
    /// then off the path (drift).
    /// </summary>
    private async Task ApplyAutomaticRunCountersAsync(NetworkOptimizerDbContext db, UpstreamTracerService tracer,
        string wanInterface, bool isUnboundRun, string slug, string label, CancellationToken ct)
    {
        await ApplyNetworkBackOnPathAsync(db, tracer.State, wanInterface, isUnboundRun, slug, label, ct);
        await ApplyUnansweredTargetsAsync(db, tracer.State, wanInterface, isUnboundRun, slug, label, ct);
        await ApplyCustomerPremisesAsync(db, tracer.State, wanInterface, isUnboundRun, slug, label, ct);
        await ApplyTransitDriftAsync(db, tracer, wanInterface, isUnboundRun, slug, label, ct);
    }

    /// <summary>The clock the counters read; tests replace it to cross the 6 h gates.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>
    /// Whether this context's discovery can actually be bound to its WAN by the agent that would
    /// run it.
    /// <para>
    /// Only contexts that bind PER PROBE need the capability - an interface name goes out as the
    /// probe's source and the agent has to know what to do with it. A context whose agent sits
    /// behind the WAN already (policy-routed by MAC, no interface named) needs no binding at all,
    /// so any agent version traces it correctly.
    /// </para>
    /// <para>
    /// The failure this prevents is silent: an agent too old to bind a traceroute runs it over its
    /// own route and returns hops that look exactly like a successful bound trace, which then get
    /// persisted as that WAN's upstream path. Skipping and saying so is the only honest option.
    /// </para>
    /// </summary>
    private bool CanBindForContext(WanContext context, string slug)
    {
        if (string.IsNullOrEmpty(context.InterfaceName)) return true;
        if (context.AgentId is not int agentId) return true;   // server-probed: the server binds
        var connection = _tunnelRegistry.GetForSite(slug).FirstOrDefault(c => c.AgentId == agentId);
        // Not connected: let the run start and fail on its own terms rather than blaming the agent
        // version for an absence.
        return connection == null || connection.SupportsSourceBind == true;
    }

    /// <summary>
    /// Whether the health gate lets an automatic run start on this WAN. A blocked run logs why and
    /// moves no timestamp, so the next hourly tick tries again.
    /// </summary>
    private async Task<bool> HealthGateAllowsAsync(string slug, string? wanInterface, string label, CancellationToken ct)
    {
        if (_healthGate == null) return true;
        var verdict = await _healthGate.EvaluateAsync(slug, wanInterface, ct);
        if (verdict.Ok) return true;
        _logger.LogInformation("Postponing upstream discovery for {Label} on site {Slug}: the WAN is busy ({Reason}). Retrying next hour",
            label, slug, verdict.Reason);
        return false;
    }

    /// <summary>
    /// Whether a completed automatic run is thrown away as degraded. Updates and saves the WAN's
    /// degraded-run counter either way: a clean run clears it, and a degraded run that
    /// <see cref="DecideDegradedRun"/> accepts goes on as a normal run.
    /// </summary>
    private async Task<bool> DiscardsDegradedRunAsync(NetworkOptimizerDbContext db, UpstreamTracerState state,
        string wanInterface, string slug, string label, CancellationToken ct)
    {
        var outcome = await RecordRunOutcomeAsync(db, state, wanInterface, DateTime.UtcNow, ct);
        if (outcome.Accepted)
            _logger.LogInformation(
                "Accepting upstream discovery for {Label} on site {Slug}: {Failed} of {Checked} candidate(s) did not answer, "
                + "as in {Runs} earlier runs at least {Hours:0} h apart, so this is the path now",
                label, slug, state.ReachabilityFailed, state.ReachabilityChecked, DegradedRunsBeforeAccept, DegradedRunIncrementGate.TotalHours);
        else if (outcome.Discard)
            _logger.LogInformation(
                "Discarding upstream discovery for {Label} on site {Slug}: {Failed} of {Checked} candidate(s) did not answer, "
                + "far more than the last committed run ({Count} of {Needed} degraded runs counted). Retrying next hour",
                label, slug, state.ReachabilityFailed, state.ReachabilityChecked, outcome.Count, DegradedRunsBeforeAccept);
        return outcome.Discard;
    }

    /// <summary>How a completed automatic run was judged: thrown away, or accepted after enough degraded runs.</summary>
    internal sealed record RunOutcome(bool Discard, bool Accepted, int Count);

    /// <summary>
    /// Judges a completed automatic run against the WAN's baseline and updates its degraded-run counter,
    /// saving it. A clean run clears the counter; a degraded one counts per <see cref="DecideDegradedRun"/>.
    /// </summary>
    internal static async Task<RunOutcome> RecordRunOutcomeAsync(NetworkOptimizerDbContext db, UpstreamTracerState state,
        string wanInterface, DateTime nowUtc, CancellationToken ct)
    {
        var degraded = IsDegradedRun(state.ReachabilityFailed, state.ReachabilityChecked,
            await LoadUnreachableShareAsync(db, wanInterface, ct));
        var prior = await LoadDegradedRunsAsync(db, wanInterface, ct);
        if (!degraded)
        {
            if (prior != null)
            {
                await SaveDegradedRunsAsync(db, wanInterface, null, ct);
                await db.SaveChangesAsync(ct);
            }
            return new RunOutcome(false, false, 0);
        }

        var (accept, next) = DecideDegradedRun(prior, nowUtc);
        await SaveDegradedRunsAsync(db, wanInterface, next, ct);
        await db.SaveChangesAsync(ct);
        return new RunOutcome(!accept, accept, next?.Count ?? 0);
    }

    /// <summary>Degraded runs counted, at least <see cref="DegradedRunIncrementGate"/> apart, before the next one is accepted.</summary>
    internal const int DegradedRunsBeforeAccept = 3;

    /// <summary>Minimum time between two counted degraded runs, so hourly retries during one bad afternoon count once.</summary>
    internal static readonly TimeSpan DegradedRunIncrementGate = TimeSpan.FromHours(6);

    /// <summary>
    /// What to do with a degraded run given the WAN's counter. Once <see cref="DegradedRunsBeforeAccept"/>
    /// runs are counted, the next degraded run is accepted and the counter resets (null). Otherwise it is
    /// discarded, and counts only when <see cref="DegradedRunIncrementGate"/> has passed since the last count.
    /// </summary>
    /// <param name="prior">The WAN's counter, or null when none is recorded.</param>
    /// <param name="nowUtc">Current time.</param>
    internal static (bool Accept, MissRecord? Next) DecideDegradedRun(MissRecord? prior, DateTime nowUtc)
    {
        if (prior is { } p && p.Count >= DegradedRunsBeforeAccept) return (true, null);
        if (prior is { } held && nowUtc - held.LastIncrementUtc < DegradedRunIncrementGate) return (false, held);
        return (false, new MissRecord((prior?.Count ?? 0) + 1, nowUtc));
    }

    private static string DegradedRunsKey(string wanInterface) =>
        SystemSettingKeys.UpstreamDegradedRunsPrefix + wanInterface;

    /// <summary>The WAN's degraded-run counter, stored as <c>{"c":count,"t":lastIncrementUtc}</c>, or null.</summary>
    internal static async Task<MissRecord?> LoadDegradedRunsAsync(NetworkOptimizerDbContext db, string wanInterface, CancellationToken ct)
    {
        var row = await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == DegradedRunsKey(wanInterface), ct);
        if (string.IsNullOrEmpty(row?.Value)) return null;
        try
        {
            using var doc = JsonDocument.Parse(row.Value);
            var count = doc.RootElement.TryGetProperty("c", out var c) ? c.GetInt32() : 0;
            var when = doc.RootElement.TryGetProperty("t", out var t) && t.TryGetDateTime(out var dt)
                ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
                : DateTime.MinValue;
            return count > 0 ? new MissRecord(count, when) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Upserts the WAN's degraded-run counter; null clears it. Does not SaveChanges; the caller's does.</summary>
    internal static async Task SaveDegradedRunsAsync(NetworkOptimizerDbContext db, string wanInterface, MissRecord? record, CancellationToken ct)
    {
        var key = DegradedRunsKey(wanInterface);
        var value = record is { } r ? JsonSerializer.Serialize(new { c = r.Count, t = r.LastIncrementUtc }) : null;
        var row = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == key, ct);
        if (row == null)
        {
            if (value == null) return;
            db.SystemSettings.Add(new SystemSetting { Key = key, Value = value, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        }
        else
        {
            row.Value = value;
            row.UpdatedAt = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Whether a completed run's reachability results describe a degraded WAN rather than the path:
    /// more than <see cref="DegradedFailShare"/> of its candidates failed where the last committed run
    /// had under <see cref="DegradedBaselineShare"/>. No baseline means no verdict.
    /// </summary>
    /// <param name="failed">Candidates that did not answer this run.</param>
    /// <param name="checkedCount">Candidates pinged this run.</param>
    /// <param name="lastCommittedShare">The last committed run's failed share, or null when none is recorded.</param>
    internal static bool IsDegradedRun(int failed, int checkedCount, double? lastCommittedShare) =>
        checkedCount > 0
        && lastCommittedShare is double last && last < DegradedBaselineShare
        && (double)failed / checkedCount > DegradedFailShare;

    private static string UnreachableShareKey(string wanInterface) =>
        SystemSettingKeys.UpstreamUnreachableSharePrefix + wanInterface;

    /// <summary>The last committed run's failed reachability share for the WAN, or null when none is recorded.</summary>
    internal static async Task<double?> LoadUnreachableShareAsync(NetworkOptimizerDbContext db, string wanInterface, CancellationToken ct)
    {
        var row = await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == UnreachableShareKey(wanInterface), ct);
        return double.TryParse(row?.Value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var share) ? share : null;
    }

    /// <summary>Records a committed run's failed reachability share for the WAN. Does not SaveChanges; the caller's does.</summary>
    internal static async Task SaveUnreachableShareAsync(NetworkOptimizerDbContext db, string wanInterface, double share, CancellationToken ct)
    {
        var key = UnreachableShareKey(wanInterface);
        var value = share.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        var row = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == key, ct);
        if (row == null)
            db.SystemSettings.Add(new SystemSetting { Key = key, Value = value, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        else
        {
            row.Value = value;
            row.UpdatedAt = DateTime.UtcNow;
        }
    }

    /// <summary>Automatic runs, at least <see cref="UnansweredIncrementGate"/> apart, a target goes unanswered in before it is paused.</summary>
    internal const int UnansweredRunsBeforePause = 3;

    /// <summary>Minimum time between two counted misses of one target, so hourly retries count once.</summary>
    internal static readonly TimeSpan UnansweredIncrementGate = TimeSpan.FromHours(6);

    // The legacy per-WAN marks' "paused" value (FoldLegacyMarksAsync); "kept" is the only other one.
    internal const string LegacyPausedMark = "paused";

    /// <summary>The rows a run's unanswered counter paused and resumed, and its per-target decisions (for the debug log).</summary>
    internal sealed record UnansweredOutcome(List<MonitoringTarget> Paused, List<MonitoringTarget> Resumed, List<string> Judgments);

    /// <summary>
    /// Counts, per target, the accepted automatic runs it did not answer in, and pauses its enabled
    /// rows on this WAN once <see cref="UnansweredRunsBeforePause"/> are counted, recording the pause on
    /// the row. A target the counter paused resumes when a later run reaches it; a pause with any other
    /// origin is never undone here. Hand-added targets are never counted, and an admin who resumes a
    /// paused target keeps it until it answers once. Off-path candidates are left to the drift counter.
    /// A resume also checks the run's candidate, so the commit that follows keeps it. Does not
    /// SaveChanges; the caller's does.
    /// </summary>
    internal static async Task<UnansweredOutcome> RecordUnansweredTargetsAsync(NetworkOptimizerDbContext db,
        UpstreamTracerState state, string wanInterface, bool isUnboundRun, DateTime nowUtc, CancellationToken ct)
    {
        var outcome = new UnansweredOutcome(new(), new(), new());
        // A provider change replaces the whole path; its misses say nothing about one target.
        if (state.IspChange != null) return outcome;

        var answeredByAddress = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        void See(string? address, bool answered)
        {
            if (string.IsNullOrEmpty(address)) return;
            answeredByAddress[address] = answered || (answeredByAddress.TryGetValue(address, out var prior) && prior);
        }
        foreach (var hop in state.AccessHops) See(hop.Address, !hop.Unreachable);
        foreach (var transit in state.TransitAsns.Where(t => !t.OffPath))
            See(transit.HopAddress ?? transit.PathProxyTarget, !transit.Unreachable);

        var priorCounts = await LoadUnansweredCountsAsync(db, wanInterface, ct);
        var nextCounts = new Dictionary<string, MissRecord>(StringComparer.OrdinalIgnoreCase);

        var rows = (await db.MonitoringTargets
                .Where(t => t.DiscoveryMethod != DiscoveryMethod.UserProvided
                    && (t.TargetType == MonitoringTargetType.AccessIsp
                        || t.TargetType == MonitoringTargetType.Transit
                        || t.TargetType == MonitoringTargetType.InternetService))
                .ToListAsync(ct))
            .Where(t => UpstreamTracerService.OwnsTargetRow(t.WanInterface, wanInterface, isUnboundRun))
            .ToList();
        await FoldLegacyMarksAsync(db, UnansweredPausedKey(wanInterface), TargetPauseOrigin.Unanswered,
            TargetPauseRecord.UnansweredReason(UnansweredRunsBeforePause), rows, ct);

        foreach (var (address, answered) in answeredByAddress)
        {
            var owned = rows.Where(r => string.Equals(r.Address, address, StringComparison.OrdinalIgnoreCase)).ToList();
            if (owned.Count == 0) continue;

            var ours = owned.Where(r => !r.Enabled && r.PauseOrigin == TargetPauseOrigin.Unanswered).ToList();
            if (ours.Count > 0)
            {
                if (!answered) continue;
                foreach (var row in ours)
                {
                    row.MarkResumed(byUser: false);
                    outcome.Resumed.Add(row);
                }
                // The candidate copied the paused row's checkbox; left unchecked, the
                // commit (or the review) would pause the row again.
                CheckCandidates(state, address);
                continue;
            }

            // An admin resumed this counter's pause: theirs until it answers once.
            var kept = owned.Where(r => r.IsHeldAgainst(TargetPauseOrigin.Unanswered)).ToList();
            if (kept.Count > 0)
            {
                if (answered) foreach (var row in kept) row.ReleaseHold(TargetPauseOrigin.Unanswered);
                else outcome.Judgments.Add($"{address}: no answer, but an admin resumed it; left alone until it answers");
                continue;
            }

            if (answered) continue;
            var enabled = owned.Where(r => r.Enabled).ToList();
            if (enabled.Count == 0) continue;

            var record = NextCount(priorCounts, address, nowUtc);
            outcome.Judgments.Add($"{address}: no answer, run {record.Count} of {UnansweredRunsBeforePause}"
                + (priorCounts.TryGetValue(address, out var prior) && record == prior ? " (within 6 h of the last count, held)" : ""));
            if (record.Count >= UnansweredRunsBeforePause)
            {
                foreach (var row in enabled)
                    row.MarkPaused(TargetPauseOrigin.Unanswered, TargetPauseRecord.SystemActor,
                        TargetPauseRecord.UnansweredReason(UnansweredRunsBeforePause), nowUtc);
                outcome.Paused.AddRange(enabled);
            }
            else
                nextCounts[address] = record;
        }

        // A target this run's trace did not reach drops its count: the drift and off-path ASN
        // counters own that case, and a held count would keep the WAN on the recheck cadence indefinitely.
        await SaveSettingAsync(db, UnansweredRunsKey(wanInterface), nextCounts.Count == 0 ? null : SerializeCounts(nextCounts), ct);
        return outcome;
    }

    /// <summary>
    /// Moves a counter's per-WAN "paused" / "kept" marks (the record before pause origins were kept
    /// on the row) onto the rows it owns, then clears the setting. A no-op once a WAN is converted.
    /// </summary>
    internal static async Task FoldLegacyMarksAsync(NetworkOptimizerDbContext db, string key, TargetPauseOrigin origin,
        string reason, IReadOnlyList<MonitoringTarget> ownedRows, CancellationToken ct)
    {
        var marks = await LoadAddressMarksAsync(db, key, ct);
        if (marks.Count == 0) return;
        foreach (var (address, mark) in marks)
            foreach (var row in ownedRows.Where(r => string.Equals(r.Address, address, StringComparison.OrdinalIgnoreCase)))
            {
                if (!row.Enabled && row.PauseOrigin == null && mark == LegacyPausedMark)
                {
                    row.PauseOrigin = origin;
                    row.PausedBy = TargetPauseRecord.SystemActor;
                    row.PauseReason = reason;
                }
                else if (row.Enabled && row.ResumedOverOrigin == null)
                    row.ResumedOverOrigin = origin;   // "kept", or "paused" that someone has since resumed
            }
        await SaveSettingAsync(db, key, null, ct);
    }

    /// <summary>Automatic runs, at least <see cref="UnansweredIncrementGate"/> apart, a saved access hop is judged customer premises in before it is paused.</summary>
    internal const int CustomerPremisesRunsBeforePause = UnansweredRunsBeforePause;

    /// <summary>The rows the customer-premises counter paused and resumed, and its per-hop decisions (for the debug log).</summary>
    internal sealed record CustomerPremisesOutcome(List<MonitoringTarget> Paused, List<MonitoringTarget> Resumed, List<string> Judgments);

    /// <summary>
    /// Counts, per saved auto-discovered access hop, the accepted automatic runs that judged it
    /// customer premises, and pauses it once <see cref="CustomerPremisesRunsBeforePause"/> are counted,
    /// the same evidence rule as the other counters. An operator's commit still pauses on one run,
    /// because they saw the review. A hop this counter paused resumes when a later run reaches it and
    /// judges it the ISP's; an admin who resumes it keeps it until then. Hand-added hops are never
    /// counted, and a run that staged a provider change counts nothing. Does not SaveChanges.
    /// </summary>
    internal static async Task<CustomerPremisesOutcome> RecordCustomerPremisesAsync(NetworkOptimizerDbContext db,
        UpstreamTracerState state, string wanInterface, bool isUnboundRun, DateTime nowUtc, CancellationToken ct)
    {
        var outcome = new CustomerPremisesOutcome(new(), new(), new());
        if (state.IspChange != null) return outcome;

        var rows = (await db.MonitoringTargets
                .Where(t => t.TargetType == MonitoringTargetType.AccessIsp && t.DiscoveryMethod != DiscoveryMethod.UserProvided)
                .ToListAsync(ct))
            .Where(t => UpstreamTracerService.OwnsTargetRow(t.WanInterface, wanInterface, isUnboundRun))
            .ToList();
        var priorCounts = await LoadAddressCountsAsync(db, CustomerPremisesRunsKey(wanInterface), ct);
        var nextCounts = new Dictionary<string, MissRecord>(StringComparer.OrdinalIgnoreCase);

        // A hop that did not answer has no verdict this run; one judged anything else is the ISP's.
        foreach (var hop in state.AccessHops.Where(h => !h.Unreachable))
        {
            var owned = rows.Where(r => string.Equals(r.Address, hop.Address, StringComparison.OrdinalIgnoreCase)).ToList();
            if (owned.Count == 0) continue;

            var ours = owned.Where(r => !r.Enabled && r.PauseOrigin == TargetPauseOrigin.CustomerPremises).ToList();
            if (ours.Count > 0)
            {
                if (hop.CustomerPremises) continue;
                foreach (var row in ours)
                {
                    row.MarkResumed(byUser: false);
                    outcome.Resumed.Add(row);
                }
                CheckCandidates(state, hop.Address);
                continue;
            }

            var kept = owned.Where(r => r.IsHeldAgainst(TargetPauseOrigin.CustomerPremises)).ToList();
            if (kept.Count > 0)
            {
                if (!hop.CustomerPremises) foreach (var row in kept) row.ReleaseHold(TargetPauseOrigin.CustomerPremises);
                else outcome.Judgments.Add($"{hop.Address}: customer premises, but an admin resumed it; left alone");
                continue;
            }

            if (!hop.CustomerPremises) continue;
            var enabled = owned.Where(r => r.Enabled).ToList();
            if (enabled.Count == 0) continue;

            var record = NextCount(priorCounts, hop.Address, nowUtc);
            outcome.Judgments.Add($"{hop.Address}: customer premises, run {record.Count} of {CustomerPremisesRunsBeforePause}");
            if (record.Count >= CustomerPremisesRunsBeforePause)
            {
                foreach (var row in enabled)
                    row.MarkPaused(TargetPauseOrigin.CustomerPremises, TargetPauseRecord.SystemActor,
                        TargetPauseRecord.CustomerPremisesReason(CustomerPremisesRunsBeforePause), nowUtc);
                outcome.Paused.AddRange(enabled);
            }
            else
                nextCounts[hop.Address] = record;
        }

        await SaveSettingAsync(db, CustomerPremisesRunsKey(wanInterface), nextCounts.Count == 0 ? null : SerializeCounts(nextCounts), ct);
        return outcome;
    }

    private static string CustomerPremisesRunsKey(string wanInterface) =>
        SystemSettingKeys.UpstreamCustomerPremisesRunsPrefix + wanInterface;

    private static void CheckCandidates(UpstreamTracerState state, string address)
    {
        foreach (var hop in state.AccessHops.Where(h => string.Equals(h.Address, address, StringComparison.OrdinalIgnoreCase)))
            hop.Enabled = true;
        foreach (var transit in state.TransitAsns.Where(t =>
                     string.Equals(t.HopAddress ?? t.PathProxyTarget, address, StringComparison.OrdinalIgnoreCase)))
            transit.Enabled = true;
    }

    /// <summary>WANs with an unanswered count in flight, which re-check on <see cref="PendingRecheckInterval"/>.</summary>
    internal static Task<HashSet<string>> LoadUnansweredPendingWansAsync(NetworkOptimizerDbContext db, CancellationToken ct) =>
        LoadPendingWansAsync(db, SystemSettingKeys.UpstreamUnansweredRunsPrefix, ct);

    private static string UnansweredRunsKey(string wanInterface) =>
        SystemSettingKeys.UpstreamUnansweredRunsPrefix + wanInterface;

    private static string UnansweredPausedKey(string wanInterface) =>
        SystemSettingKeys.UpstreamUnansweredPausedPrefix + wanInterface;

    private static Task<Dictionary<string, MissRecord>> LoadUnansweredCountsAsync(
        NetworkOptimizerDbContext db, string wanInterface, CancellationToken ct) =>
        LoadAddressCountsAsync(db, UnansweredRunsKey(wanInterface), ct);

    /// <summary>A per-address count map (address -> {"c":count,"t":utc}) stored under one setting key.</summary>
    private static async Task<Dictionary<string, MissRecord>> LoadAddressCountsAsync(
        NetworkOptimizerDbContext db, string key, CancellationToken ct)
    {
        var result = new Dictionary<string, MissRecord>(StringComparer.OrdinalIgnoreCase);
        var row = await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == key, ct);
        if (string.IsNullOrEmpty(row?.Value)) return result;
        try
        {
            using var doc = JsonDocument.Parse(row.Value);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                var count = prop.Value.TryGetProperty("c", out var c) ? c.GetInt32() : 0;
                var when = prop.Value.TryGetProperty("t", out var t) && t.TryGetDateTime(out var dt)
                    ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
                    : DateTime.MinValue;
                if (count > 0) result[prop.Name] = new MissRecord(count, when);
            }
        }
        catch
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
        return result;
    }

    /// <summary>A legacy per-address mark map (address -> "paused" / "kept") stored under one setting key.</summary>
    private static Task<Dictionary<string, string>> LoadAddressMarksAsync(
        NetworkOptimizerDbContext db, string key, CancellationToken ct) => LoadMapAsync<string>(db, key, ct);

    /// <summary>A setting holding a JSON map keyed by address (case-insensitive); empty when unset or unreadable.</summary>
    private static async Task<Dictionary<string, T>> LoadMapAsync<T>(NetworkOptimizerDbContext db, string key, CancellationToken ct)
    {
        var row = await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == key, ct);
        if (string.IsNullOrEmpty(row?.Value)) return new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, T>>(row.Value);
            return parsed == null
                ? new(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, T>(parsed, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// The next count for an address judged this run: one more, unless its last increment is within
    /// <see cref="UnansweredIncrementGate"/>, so a count needs runs that far apart.
    /// </summary>
    private static MissRecord NextCount(IReadOnlyDictionary<string, MissRecord> prior, string address, DateTime nowUtc)
    {
        if (!prior.TryGetValue(address, out var last)) return new MissRecord(1, nowUtc);
        return nowUtc - last.LastIncrementUtc < UnansweredIncrementGate ? last : new MissRecord(last.Count + 1, nowUtc);
    }

    /// <summary>Upserts a SystemSetting value; null clears it. Does not SaveChanges.</summary>
    private static async Task SaveSettingAsync(NetworkOptimizerDbContext db, string key, string? value, CancellationToken ct)
    {
        var row = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == key, ct);
        if (row == null)
        {
            if (value == null) return;
            db.SystemSettings.Add(new SystemSetting { Key = key, Value = value, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        }
        else
        {
            row.Value = value;
            row.UpdatedAt = DateTime.UtcNow;
        }
    }

    /// <summary>Counts the run's unanswered targets, saves, and logs and audits every pause and resume.</summary>
    private async Task ApplyUnansweredTargetsAsync(NetworkOptimizerDbContext db, UpstreamTracerState state,
        string wanInterface, bool isUnboundRun, string slug, string label, CancellationToken ct)
    {
        var outcome = await RecordUnansweredTargetsAsync(db, state, wanInterface, isUnboundRun, UtcNow(), ct);
        await db.SaveChangesAsync(ct);
        foreach (var judgment in outcome.Judgments)
            _logger.LogDebug("Unanswered check for {Label} on site {Slug}: {Judgment}", label, slug, judgment);
        foreach (var row in outcome.Paused)
        {
            _logger.LogInformation(
                "Paused upstream target {Name} ({Address}) for {Label} on site {Slug}: it did not answer in {Runs} discovery runs at least {Hours:0} h apart",
                row.Name, row.Address, label, slug, UnansweredRunsBeforePause, UnansweredIncrementGate.TotalHours);
            AuditTargetChange(row, slug, enabled: false, row.PauseReason ?? TargetPauseRecord.UnansweredReason(UnansweredRunsBeforePause));
        }
        foreach (var row in outcome.Resumed)
        {
            _logger.LogInformation("Resumed upstream target {Name} ({Address}) for {Label} on site {Slug}: it answers again",
                row.Name, row.Address, label, slug);
            AuditTargetChange(row, slug, enabled: true, "answers again");
        }
    }

    /// <summary>Counts the run's customer-premises verdicts, saves, and logs and audits every pause and resume.</summary>
    private async Task ApplyCustomerPremisesAsync(NetworkOptimizerDbContext db, UpstreamTracerState state,
        string wanInterface, bool isUnboundRun, string slug, string label, CancellationToken ct)
    {
        var outcome = await RecordCustomerPremisesAsync(db, state, wanInterface, isUnboundRun, UtcNow(), ct);
        await db.SaveChangesAsync(ct);
        foreach (var judgment in outcome.Judgments)
            _logger.LogDebug("Customer-premises check for {Label} on site {Slug}: {Judgment}", label, slug, judgment);
        foreach (var row in outcome.Paused)
        {
            _logger.LogInformation(
                "Paused upstream target {Name} ({Address}) for {Label} on site {Slug}: judged customer premises in {Runs} discovery runs at least {Hours:0} h apart",
                row.Name, row.Address, label, slug, CustomerPremisesRunsBeforePause, UnansweredIncrementGate.TotalHours);
            AuditTargetChange(row, slug, enabled: false, row.PauseReason ?? "customer premises");
        }
        foreach (var row in outcome.Resumed)
        {
            _logger.LogInformation("Resumed upstream target {Name} ({Address}) for {Label} on site {Slug}: judged the ISP's again",
                row.Name, row.Address, label, slug);
            AuditTargetChange(row, slug, enabled: true, "judged the ISP's again");
        }
    }

    /// <summary>
    /// Resumes the targets an automatic commit paused because their network left the path
    /// (<see cref="TargetPauseOrigin.NetworkLeftPath"/>) once this run proposes them again: on the
    /// path, answering, and not marked off it. Any other pause is left alone. Does not SaveChanges.
    /// </summary>
    internal static async Task<List<MonitoringTarget>> RecordNetworkBackOnPathAsync(NetworkOptimizerDbContext db,
        UpstreamTracerState state, string wanInterface, bool isUnboundRun, CancellationToken ct)
    {
        var proposed = state.TransitAsns
            .Where(t => !t.Unreachable && !t.OffPath && !string.IsNullOrEmpty(t.HopAddress ?? t.PathProxyTarget))
            .Select(t => t.HopAddress ?? t.PathProxyTarget!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = (await db.MonitoringTargets
                .Where(t => t.TargetType == MonitoringTargetType.Transit && !t.Enabled
                    && t.PauseOrigin == TargetPauseOrigin.NetworkLeftPath)
                .ToListAsync(ct))
            .Where(t => UpstreamTracerService.OwnsTargetRow(t.WanInterface, wanInterface, isUnboundRun)
                && proposed.Contains(t.Address))
            .ToList();
        foreach (var row in rows)
        {
            row.MarkResumed(byUser: false);
            // The candidate copied the paused row's checkbox; left unchecked, a commit would pause it again.
            CheckCandidates(state, row.Address);
        }
        return rows;
    }

    private async Task ApplyNetworkBackOnPathAsync(NetworkOptimizerDbContext db, UpstreamTracerState state,
        string wanInterface, bool isUnboundRun, string slug, string label, CancellationToken ct)
    {
        try
        {
            var resumed = await RecordNetworkBackOnPathAsync(db, state, wanInterface, isUnboundRun, ct);
            if (resumed.Count == 0) return;
            await db.SaveChangesAsync(ct);
            foreach (var row in resumed)
            {
                _logger.LogInformation("Resumed upstream target {Name} ({Address}) for {Label} on site {Slug}: its network is back on the path",
                    row.Name, row.Address, label, slug);
                AuditTargetChange(row, slug, enabled: true, "its network is back on the path");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not check paused targets whose network left the path for {Label} on site {Slug}", label, slug);
        }
    }

    private void AuditTargetChange(MonitoringTarget row, string slug, bool enabled, string reason) =>
        _audit?.Log(Auditing.AuditEventBuilder.FromSystem(
            NetworkOptimizer.Storage.Models.Identity.AuditCategories.Action,
            NetworkOptimizer.Storage.Models.Identity.AuditActions.MonitoringSetupChanged,
            targetType: "monitoring_target",
            targetId: row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            targetName: row.Name,
            siteSlug: slug,
            details: new
            {
                enabled,
                address = row.Address,
                wan = row.WanInterface,
                origin = row.PauseOrigin?.ToString(),
                reason,
            }));

    /// <summary>Automatic runs, at least <see cref="UnansweredIncrementGate"/> apart, a transit target is judged off the path in before it is paused.</summary>
    internal const int DriftRunsBeforePause = UnansweredRunsBeforePause;

    /// <summary>
    /// The rows a run's drift counter paused and resumed, and the same-router hops it found on the
    /// path for the paused ones that no target covers yet. <see cref="Judgments"/> says, per enabled row
    /// off this run's path, what the counter decided and why (for the debug log).
    /// </summary>
    internal sealed record TransitDriftOutcome(List<MonitoringTarget> Paused, List<MonitoringTarget> Resumed,
        List<TransitAsnCandidate> Replacements, List<string> Judgments);

    /// <summary>
    /// Counts, per auto-discovered transit target, the accepted automatic runs in which it measured
    /// off the path while its ASN stayed on it, and pauses it once <see cref="DriftRunsBeforePause"/>
    /// are counted. Off the path is either the run marking it off path on the trace, or, absent from
    /// the trace, a direct ping well above its reference: an on-path hop with the exact same PTR (the
    /// same router), else the RTT it last measured on the path. No reference leaves it alone, so a
    /// legitimately distant hop is never judged against a near one.
    /// <para>
    /// A target this counter paused (its row's <see cref="TargetPauseOrigin.OffPath"/>) resumes when a
    /// later run finds it on the path; an admin who resumes it keeps it until then. The transit witness
    /// is never judged. Skipped for a run that staged a provider change. Does not SaveChanges.
    /// </para>
    /// </summary>
    /// <param name="ping">Direct-ping minimum RTT per address, null where it did not answer enough.</param>
    internal static async Task<TransitDriftOutcome> RecordTransitDriftAsync(NetworkOptimizerDbContext db,
        UpstreamTracerState state, string wanInterface, bool isUnboundRun, DateTime nowUtc,
        Func<IReadOnlyList<(string Address, NetworkOptimizer.Core.Enums.ProbeMode Mode)>, Task<Dictionary<string, double?>>> ping,
        CancellationToken ct)
    {
        var outcome = new TransitDriftOutcome(new(), new(), new(), new());
        if (state.IspChange != null) return outcome;

        var onPath = state.TransitAsns
            .Where(t => t.Method == DiscoveryMethod.DirectRouter && !string.IsNullOrEmpty(t.HopAddress)
                && !t.Unreachable && t.VerifiedRttMs.HasValue)
            .ToList();
        var onPathByAddress = onPath
            .GroupBy(t => t.HopAddress!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var onPathAsns = onPath.Select(t => t.AsnNumber).ToHashSet();
        var offPathOnTrace = state.TransitAsns
            .Where(t => t.OffPath && !string.IsNullOrEmpty(t.HopAddress))
            .Select(t => t.HopAddress!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // The curated transit witness is never judged here: it is an anycast anchor, attached while its
        // network is near transit and retired with that network by the off-path ASN counter.
        var ownedRows = (await db.MonitoringTargets
                .Where(t => t.TargetType == MonitoringTargetType.Transit && t.DiscoveryMethod == DiscoveryMethod.DirectRouter)
                .ToListAsync(ct))
            .Where(t => !string.IsNullOrEmpty(t.Address)
                && !t.TargetId.StartsWith(UpstreamTracerService.TransitWitnessIdPrefix, StringComparison.OrdinalIgnoreCase)
                && UpstreamTracerService.OwnsTargetRow(t.WanInterface, wanInterface, isUnboundRun))
            .ToList();
        var rows = ownedRows.GroupBy(t => t.Address, StringComparer.OrdinalIgnoreCase).ToList();

        var priorCounts = await LoadAddressCountsAsync(db, DriftRunsKey(wanInterface), ct);
        var priorRtts = await LoadOnPathRttsAsync(db, wanInterface, ct);
        var nextCounts = new Dictionary<string, MissRecord>(StringComparer.OrdinalIgnoreCase);
        var nextRtts = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        var drifted = new List<(IGrouping<string, MonitoringTarget> Rows, TransitAsnCandidate? Sibling)>();
        var toPing = new List<(IGrouping<string, MonitoringTarget> Rows, double ReferenceMs, TransitAsnCandidate? Sibling)>();
        foreach (var group in rows)
        {
            var address = group.Key;
            if (priorRtts.TryGetValue(address, out var lastRtt)) nextRtts[address] = lastRtt;
            var ours = group.Where(r => !r.Enabled && r.PauseOrigin == TargetPauseOrigin.OffPath).ToList();
            var kept = group.Where(r => r.IsHeldAgainst(TargetPauseOrigin.OffPath)).ToList();

            if (onPathByAddress.TryGetValue(address, out var seen))
            {
                nextRtts[address] = seen.VerifiedRttMs!.Value;
                foreach (var row in ours)
                {
                    row.MarkResumed(byUser: false);
                    outcome.Resumed.Add(row);
                }
                // The candidate copied the paused row's checkbox; left unchecked, a commit would pause it again.
                if (ours.Count > 0) CheckCandidates(state, address);
                foreach (var row in kept) row.ReleaseHold(TargetPauseOrigin.OffPath);
                continue;
            }

            if (ours.Count > 0) continue;
            if (kept.Count > 0)
            {
                outcome.Judgments.Add($"{address}: an admin resumed it after an off-path pause; left alone until it is on the path again");
                continue;
            }

            var first = group.FirstOrDefault(r => r.Enabled);
            if (first == null) continue;
            var sibling = SameRouterOnPath(first, onPath);
            if (offPathOnTrace.Contains(address))
            {
                outcome.Judgments.Add($"{address}: off the path on the trace");
                drifted.Add((group, sibling));
                continue;
            }
            if (first.AsnNumber is not int asn || !onPathAsns.Contains(asn))
            {
                outcome.Judgments.Add($"{address}: its ASN is off the path (the ASN counter owns it)");
                continue;
            }
            double? reference = sibling?.VerifiedRttMs ?? (priorRtts.TryGetValue(address, out var own) ? own : null);
            if (reference is double referenceMs) toPing.Add((group, referenceMs, sibling));
            else outcome.Judgments.Add($"{address}: no same-PTR hop on the path and no recorded on-path RTT");
        }

        if (toPing.Count > 0)
        {
            var pings = await ping(toPing.Select(p => (p.Rows.Key, p.Rows.First(r => r.Enabled).ProbeMode)).ToList());
            foreach (var (group, referenceMs, sibling) in toPing)
            {
                var pingMs = pings.TryGetValue(group.Key, out var ms) ? ms : null;
                var off = pingMs is double measured && UpstreamTracerService.IsOffPath(referenceMs, measured);
                outcome.Judgments.Add($"{group.Key}: ping {(pingMs is double v ? $"{v:0.0} ms" : "too few replies")} vs " +
                    $"{(sibling != null ? $"same-PTR hop {sibling.HopAddress}" : "own on-path RTT")} {referenceMs:0.0} ms, " +
                    (off ? "off the path" : "fine"));
                if (off) drifted.Add((group, sibling));
            }
        }

        foreach (var (group, sibling) in drifted)
        {
            var address = group.Key;
            var record = NextCount(priorCounts, address, nowUtc);
            if (record.Count < DriftRunsBeforePause)
            {
                nextCounts[address] = record;
                continue;
            }
            var enabled = group.Where(r => r.Enabled).ToList();
            foreach (var row in enabled)
                row.MarkPaused(TargetPauseOrigin.OffPath, TargetPauseRecord.SystemActor,
                    TargetPauseRecord.OffPathReason(DriftRunsBeforePause), nowUtc);
            outcome.Paused.AddRange(enabled);
            if (sibling != null
                && !outcome.Replacements.Any(r => string.Equals(r.HopAddress, sibling.HopAddress, StringComparison.OrdinalIgnoreCase)))
                outcome.Replacements.Add(sibling);
        }

        // Any row already on the address, of any type or WAN and paused or not, is someone's decision:
        // the upsert would re-enable it, so only an address no target holds gets one.
        if (outcome.Replacements.Count > 0)
        {
            var wanted = outcome.Replacements.Select(r => r.HopAddress!).ToList();
            var taken = (await db.MonitoringTargets.AsNoTracking().Where(t => wanted.Contains(t.Address))
                    .Select(t => t.Address).ToListAsync(ct))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            outcome.Replacements.RemoveAll(r => taken.Contains(r.HopAddress!));
        }

        await SaveSettingAsync(db, DriftRunsKey(wanInterface), nextCounts.Count == 0 ? null : SerializeCounts(nextCounts), ct);
        await SaveSettingAsync(db, OnPathRttKey(wanInterface), nextRtts.Count == 0 ? null : JsonSerializer.Serialize(nextRtts), ct);
        return outcome;
    }

    /// <summary>
    /// The on-path hop, in the target's ASN, whose PTR is exactly the target's: another interface of the
    /// same router. Placeholder and missing PTRs match nothing. The lowest RTT wins among several.
    /// </summary>
    internal static TransitAsnCandidate? SameRouterOnPath(MonitoringTarget target, IEnumerable<TransitAsnCandidate> onPath)
    {
        var ptr = NormalizePtr(target.PtrHostname);
        if (ptr == null || UpstreamTracerService.IsPlaceholderPtrHostname(ptr)) return null;
        return onPath
            .Where(c => c.AsnNumber == target.AsnNumber
                && !string.Equals(c.HopAddress, target.Address, StringComparison.OrdinalIgnoreCase)
                && string.Equals(NormalizePtr(c.HopHostname), ptr, StringComparison.OrdinalIgnoreCase))
            .OrderBy(c => c.VerifiedRttMs)
            .FirstOrDefault();
    }

    private static string? NormalizePtr(string? hostname) =>
        string.IsNullOrWhiteSpace(hostname) ? null : hostname.Trim().TrimEnd('.');

    private static string SerializeCounts(Dictionary<string, MissRecord> counts) =>
        JsonSerializer.Serialize(counts.ToDictionary(kv => kv.Key, kv => new { c = kv.Value.Count, t = kv.Value.LastIncrementUtc }));

    private static Task<Dictionary<string, double>> LoadOnPathRttsAsync(
        NetworkOptimizerDbContext db, string wanInterface, CancellationToken ct) => LoadMapAsync<double>(db, OnPathRttKey(wanInterface), ct);

    /// <summary>WANs with a drift count in flight, which re-check on <see cref="PendingRecheckInterval"/>.</summary>
    internal static Task<HashSet<string>> LoadDriftPendingWansAsync(NetworkOptimizerDbContext db, CancellationToken ct) =>
        LoadPendingWansAsync(db, SystemSettingKeys.UpstreamDriftRunsPrefix, ct);

    /// <summary>WANs with a non-null value under a per-WAN counter prefix.</summary>
    private static async Task<HashSet<string>> LoadPendingWansAsync(NetworkOptimizerDbContext db, string prefix, CancellationToken ct)
    {
        var keys = await db.SystemSettings.AsNoTracking()
            .Where(s => s.Key.StartsWith(prefix) && s.Value != null)
            .Select(s => s.Key)
            .ToListAsync(ct);
        return keys.Select(k => k[prefix.Length..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Whether a count is in flight on a WAN no vantage context owns: the primary run's.</summary>
    internal static async Task<bool> PrimaryHasPendingRecheckAsync(NetworkOptimizerDbContext db, CancellationToken ct)
    {
        var contextWans = (await db.WanContexts.AsNoTracking().Select(c => c.WanInterface).ToListAsync(ct))
            .Where(w => !string.IsNullOrEmpty(w)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (await LoadRecheckPendingWansAsync(db, ct)).Any(w => !contextWans.Contains(w));
    }

    /// <summary>
    /// WANs with any count in flight (an absent ASN, or a target unanswered, off the path, or judged
    /// customer premises), each of which re-checks on <see cref="PendingRecheckInterval"/>. Per WAN: one
    /// WAN's count never moves another WAN's cadence.
    /// </summary>
    internal static async Task<HashSet<string>> LoadRecheckPendingWansAsync(NetworkOptimizerDbContext db, CancellationToken ct)
    {
        var wans = await LoadPendingWansAsync(db, SystemSettingKeys.UpstreamAbsentAsnCountsPrefix, ct);
        wans.UnionWith(await LoadUnansweredPendingWansAsync(db, ct));
        wans.UnionWith(await LoadDriftPendingWansAsync(db, ct));
        wans.UnionWith(await LoadPendingWansAsync(db, SystemSettingKeys.UpstreamCustomerPremisesRunsPrefix, ct));
        return wans;
    }

    private static string DriftRunsKey(string wanInterface) => SystemSettingKeys.UpstreamDriftRunsPrefix + wanInterface;

    private static string OnPathRttKey(string wanInterface) => SystemSettingKeys.UpstreamOnPathRttPrefix + wanInterface;

    /// <summary>
    /// Runs the drift counter for a completed automatic run, adds the same-router replacements, saves,
    /// and logs and audits each change. Never fails the run: a ping or database error is logged.
    /// </summary>
    private async Task ApplyTransitDriftAsync(NetworkOptimizerDbContext db, UpstreamTracerService tracer,
        string wanInterface, bool isUnboundRun, string slug, string label, CancellationToken ct)
    {
        try
        {
            var outcome = await RecordTransitDriftAsync(db, tracer.State, wanInterface, isUnboundRun, UtcNow(),
                targets => tracer.PingCommittedTargetsAsync(targets, ct), ct);
            foreach (var judgment in outcome.Judgments)
                _logger.LogDebug("Transit drift check for {Label} on site {Slug}: {Judgment}", label, slug, judgment);
            foreach (var replacement in outcome.Replacements)
                await tracer.AddTransitTargetAsync(db, replacement, ct);
            await db.SaveChangesAsync(ct);

            foreach (var row in outcome.Paused)
            {
                _logger.LogInformation(
                    "Paused upstream target {Name} ({Address}) for {Label} on site {Slug}: it measured off the path in {Runs} discovery runs at least {Hours:0} h apart while its network stayed on it",
                    row.Name, row.Address, label, slug, DriftRunsBeforePause, UnansweredIncrementGate.TotalHours);
                AuditTargetChange(row, slug, enabled: false, row.PauseReason ?? TargetPauseRecord.OffPathReason(DriftRunsBeforePause));
            }
            foreach (var row in outcome.Resumed)
            {
                _logger.LogInformation("Resumed upstream target {Name} ({Address}) for {Label} on site {Slug}: it is on the path again",
                    row.Name, row.Address, label, slug);
                AuditTargetChange(row, slug, enabled: true, "on the path again");
            }
            if (outcome.Replacements.Count == 0) return;
            var addresses = outcome.Replacements.Select(r => r.HopAddress!).ToList();
            var added = (await db.MonitoringTargets.AsNoTracking().Where(t => addresses.Contains(t.Address)).ToListAsync(ct))
                .Where(t => UpstreamTracerService.OwnsTargetRow(t.WanInterface, wanInterface, isUnboundRun));
            foreach (var row in added)
            {
                _logger.LogInformation("Added upstream target {Name} ({Address}) for {Label} on site {Slug}: the same router as a paused target, on the path",
                    row.Name, row.Address, label, slug);
                AuditTargetChange(row, slug, enabled: true, "same router as a target that left the path");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not check transit targets for drift for {Label} on site {Slug}", label, slug);
        }
    }

    /// <summary>
    /// Which of a site's WAN contexts discover on this tick. A context with no WAN yet cannot be
    /// discovered at all - there would be nothing to record the result under - and each WAN runs
    /// off its OWN last discovery, so the WANs stagger themselves instead of all sweeping on the
    /// same hour, and a context added today discovers on the next tick rather than in a week.
    /// </summary>
    /// <param name="contexts">The site's WAN contexts.</param>
    /// <param name="lastDiscoveryByWan">Last discovery time per WAN key, from WanDiscoveryContexts.</param>
    /// <param name="now">Current time.</param>
    /// <param name="threshold">How stale a WAN's discovery has to be before it re-runs.</param>
    /// <param name="recheckWans">WANs with an unanswered count in flight, which use <paramref name="recheckThreshold"/>.</param>
    /// <param name="recheckThreshold">The shorter staleness for <paramref name="recheckWans"/>.</param>
    internal static List<WanContext> ContextsDueForDiscovery(
        IEnumerable<WanContext> contexts,
        IReadOnlyDictionary<string, DateTime?> lastDiscoveryByWan,
        DateTime now,
        TimeSpan threshold,
        IReadOnlySet<string>? recheckWans = null,
        TimeSpan? recheckThreshold = null)
    {
        var due = new List<WanContext>();
        foreach (var context in contexts)
        {
            if (string.IsNullOrWhiteSpace(context.WanInterface)) continue;
            var staleAfter = recheckThreshold is { } recheck && recheckWans?.Contains(context.WanInterface!) == true
                ? recheck
                : threshold;
            if (lastDiscoveryByWan.TryGetValue(context.WanInterface!, out var last)
                && last.HasValue
                && now - last.Value < staleAfter)
                continue;
            due.Add(context);
        }
        return due;
    }

    /// <summary>Result of comparing a run's discovered ASNs against the committed views.</summary>
    internal sealed record ChangeEvaluation(
        List<string> Added,
        List<string> RemovalCandidates,
        Dictionary<string, MissRecord> NewMisses);

    /// <summary>
    /// A per-ASN absence counter: the consecutive-miss <paramref name="Count"/> plus
    /// <paramref name="LastIncrementUtc"/>, the time it last advanced, so the increment can be
    /// time-gated (at most once per <see cref="AbsentIncrementGate"/>). Legacy stored counters
    /// (a bare int) load with <see cref="DateTime.MinValue"/>, i.e. immediately gate-eligible.
    /// </summary>
    internal readonly record struct MissRecord(int Count, DateTime LastIncrementUtc);

    /// <summary>
    /// Two committed views, both keyed on the stable ASN identity (see IdentityKey):
    /// <list type="bullet">
    /// <item><b>Monitored</b> (added-suppression): every ASN already monitored or curated -
    /// auto-discovered (DirectRouter/PathProxy/L2Neighbor) or a curated access fallback
    /// (ConfiguredFallback) on this WAN, plus all UserProvided
    /// (WAN-agnostic, since a hand-added Cogent may carry an empty/other WanInterface). Discovery
    /// finding one of these is not "added".</item>
    /// <item><b>RemovalEligible</b> (removed-eligibility): ASNs auto-discovered
    /// (DirectRouter/PathProxy/L2Neighbor) on this WAN at some point - enabled OR NOT, since a
    /// flaky auto target the user paused must stay eligible so its dangling hand-added siblings
    /// get caught when the ASN goes dark - that still have at least one enabled target row
    /// (auto on this WAN or UserProvided on any WAN). A fully-disabled ASN has nothing to pause,
    /// so counting it would only pin the recheck cadence; a manual-only ASN carries no auto
    /// evidence, so we can't conclude it's off-path.</item>
    /// </list>
    /// Both are reachability-independent (no relation to whether a hop answered ping this run).
    /// </summary>
    internal static async Task<(HashSet<string> Monitored, HashSet<string> RemovalEligible)> BuildCommittedViewsAsync(
        NetworkOptimizerDbContext db, string wanInterface, CancellationToken ct)
    {
        var rows = await db.MonitoringTargets
            .Where(t => t.DiscoveryMethod == DiscoveryMethod.UserProvided
                || ((t.DiscoveryMethod == DiscoveryMethod.DirectRouter
                        || t.DiscoveryMethod == DiscoveryMethod.PathProxy
                        || t.DiscoveryMethod == DiscoveryMethod.L2Neighbor
                        || t.DiscoveryMethod == DiscoveryMethod.ConfiguredFallback)
                    && t.WanInterface == wanInterface))
            .Select(t => new { t.TargetType, t.AsnNumber, t.Address, t.Enabled, t.DiscoveryMethod, t.WanInterface })
            .ToListAsync(ct);

        var monitored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var autoEvidence = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasEnabledRow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in rows)
        {
            var key = IdentityKey(t.TargetType, t.AsnNumber, t.Address);
            monitored.Add(key);
            // A curated fallback host is known, but it was never seen on the path: no removal evidence.
            if (t.DiscoveryMethod == DiscoveryMethod.ConfiguredFallback) continue;
            if (t.WanInterface == wanInterface
                && (t.DiscoveryMethod == DiscoveryMethod.DirectRouter
                    || t.DiscoveryMethod == DiscoveryMethod.PathProxy
                    || t.DiscoveryMethod == DiscoveryMethod.L2Neighbor))
                autoEvidence.Add(key);
            if (t.Enabled)
                hasEnabledRow.Add(key);
        }
        var removalEligible = new HashSet<string>(autoEvidence, StringComparer.OrdinalIgnoreCase);
        removalEligible.IntersectWith(hasEnabledRow);
        return (monitored, removalEligible);
    }

    /// <summary>
    /// Pure change-detection. Added = discovered ASNs not already monitored (flag now). Missing =
    /// removal-eligible ASNs absent this run; each bumps a consecutive-miss counter, but only when
    /// it's been at least <paramref name="incrementGate"/> since that ASN last incremented (a
    /// too-soon miss holds the count and its timestamp, so absence must persist across real time,
    /// not just across runs). An ASN becomes a removal candidate once its count reaches
    /// <paramref name="removalThreshold"/> - a confirmed ASN that's gated this run stays a
    /// candidate. The returned map holds only currently-absent ASNs, so reappeared ones reset by
    /// omission. <paramref name="nowUtc"/> is passed in so this stays pure and deterministic.
    /// </summary>
    internal static ChangeEvaluation EvaluateChange(
        HashSet<string> monitoredAsns,
        HashSet<string> removalEligibleAsns,
        HashSet<string> candidate,
        IReadOnlyDictionary<string, MissRecord> priorMisses,
        DateTime nowUtc,
        TimeSpan incrementGate,
        int removalThreshold)
    {
        var added = candidate.Except(monitoredAsns).OrderBy(x => x).ToList();

        var newMisses = new Dictionary<string, MissRecord>(StringComparer.OrdinalIgnoreCase);
        var removalCandidates = new List<string>();
        foreach (var key in removalEligibleAsns)
        {
            if (candidate.Contains(key)) continue; // present this run - counter resets (omitted)
            var hadPrior = priorMisses.TryGetValue(key, out var prior);
            int count;
            DateTime lastIncrement;
            if (hadPrior && nowUtc - prior.LastIncrementUtc < incrementGate)
            {
                // Gated: absent again, but too soon since the last increment - hold as-is.
                count = prior.Count;
                lastIncrement = prior.LastIncrementUtc;
            }
            else
            {
                count = (hadPrior ? prior.Count : 0) + 1;
                lastIncrement = nowUtc;
            }
            newMisses[key] = new MissRecord(count, lastIncrement);
            if (count >= removalThreshold) removalCandidates.Add(key);
        }
        removalCandidates.Sort(StringComparer.OrdinalIgnoreCase);
        return new ChangeEvaluation(added, removalCandidates, newMisses);
    }

    /// <summary>
    /// Shared post-run change evaluation, called by the tracer whenever a discovery run settles
    /// in ReviewingResults - scheduled AND manually-started runs alike, so removal evidence
    /// accumulates the same regardless of who initiated the run. Bumps the per-WAN miss counters
    /// (time-gated: at most one increment per ASN per AbsentIncrementGate, so rapid manual traces
    /// can't stack them), prunes confirmations with no pause action, persists the counters, and
    /// stages the added keys plus the confirmed off-path transit ASNs on the tracer state for the
    /// review UI and the scheduler's gate. Removed-detection stays persistence-gated: a single
    /// incomplete/degraded run only bumps a counter that resets the moment the ASN reappears.
    /// </summary>
    internal static Task EvaluateCompletedRunAsync(
        NetworkOptimizerDbContext db, UpstreamTracerState state, CancellationToken ct) =>
        EvaluateCompletedRunAsync(db, state, DateTime.UtcNow, ct);

    /// <inheritdoc cref="EvaluateCompletedRunAsync(NetworkOptimizerDbContext, UpstreamTracerState, CancellationToken)"/>
    internal static async Task EvaluateCompletedRunAsync(
        NetworkOptimizerDbContext db, UpstreamTracerState state, DateTime nowUtc, CancellationToken ct)
    {
        var wanInterface = state.WanInterface ?? "wan";
        var (monitoredAsns, removalEligibleAsns) = await BuildCommittedViewsAsync(db, wanInterface, ct);
        var candidate = BuildCandidateSignature(state);
        // A network whose every hop this run is unanswered or off the path is not flagged as new: Save
        // adds nothing for it, so no Save could clear the review. It still counts as present.
        var unsavable = UnsavableKeys(state);

        // A changed access ISP supersedes per-transit off-path handling: the whole upstream path
        // is replaced at once, so staging N individual transit removals alongside would be noise.
        // Stage only the ISP-change question (plus the added keys for the scheduler's gate) and
        // leave the miss counters frozen - a confirm wipes them wholesale, and a decline lets the
        // next unchanged run resume advancing them normally. No multi-run miss-gate here: the
        // access ASN is the stable first hop and the event is user-confirmed, so one run with a
        // valid different ASN is enough to prompt.
        state.IspChange = await DetectAccessIspChangeAsync(db, wanInterface, state, ct);
        if (state.IspChange != null)
        {
            state.DiscoveryAddedAsns = candidate.Except(monitoredAsns).Where(k => !unsavable.Contains(k)).OrderBy(x => x).ToList();
            state.RemovedTransitAsns = new();
            state.PendingRemovalTransitAsns = new();
            return;
        }

        var priorMisses = await LoadMissCountsAsync(db, wanInterface, ct);
        var eval = EvaluateChange(monitoredAsns, removalEligibleAsns, candidate, priorMisses,
            nowUtc, AbsentIncrementGate, RemovalConfirmRuns);

        var removedToPause = await BuildRemovedTransitAsnsAsync(db, wanInterface, eval.RemovalCandidates, ct);

        // Confirmed keys with no pause action (access/path tiers, which this detector doesn't act
        // on) must not keep a counter pinned at the threshold: any non-null counter map holds
        // pendingRecheck on, which would lock the site into the recheck cadence forever. Prune them
        // so the evidence re-accumulates instead.
        var actionable = new HashSet<string>(
            removedToPause.Select(r => "transit:as" + r.AsnNumber), StringComparer.OrdinalIgnoreCase);
        foreach (var key in eval.RemovalCandidates)
            if (!actionable.Contains(key)) eval.NewMisses.Remove(key);

        // The map only holds currently-absent ASNs, so reappeared/removed ones prune by omission.
        await SaveMissCountsAsync(db, wanInterface, eval.NewMisses, ct);
        await db.SaveChangesAsync(ct);

        // Transit ASNs absent this run but still below the confirm threshold: surface them read-only
        // in the review as "tracking toward removal" so the detection isn't invisible until it
        // suddenly confirms. Pending and confirmed are mutually exclusive (one count per key), and
        // an eligible ASN always has >=1 enabled target, so BuildRemovedTransitAsnsAsync resolves a
        // target count for each. RunsRemaining is remaining gated increments; each is >= the gate
        // apart, so it's also a rough remaining-time floor.
        var pendingKeys = eval.NewMisses
            .Where(kv => kv.Value.Count < RemovalConfirmRuns
                && kv.Key.StartsWith("transit:as", StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Key)
            .ToList();
        var pendingInfo = await BuildRemovedTransitAsnsAsync(db, wanInterface, pendingKeys, ct);
        var pending = pendingInfo
            .Select(r => new PendingRemovalTransitAsn
            {
                AsnNumber = r.AsnNumber,
                AsnName = r.AsnName,
                TargetCount = r.TargetCount,
                ManualCount = r.ManualCount,
                MissCount = eval.NewMisses["transit:as" + r.AsnNumber].Count,
                RunsRemaining = RemovalConfirmRuns - eval.NewMisses["transit:as" + r.AsnNumber].Count,
            })
            .OrderBy(p => p.AsnNumber)
            .ToList();

        state.DiscoveryAddedAsns = eval.Added.Where(k => !unsavable.Contains(k)).ToList();
        // The dead host's row still marks the access ASN as monitored, so its replacement is not "added" above.
        if (await FindFallbackReplacementAsync(db, wanInterface, state, ct) is { } replacement
            && !state.DiscoveryAddedAsns.Contains(replacement, StringComparer.OrdinalIgnoreCase))
            state.DiscoveryAddedAsns.Add(replacement);
        state.RemovedTransitAsns = removedToPause;
        state.PendingRemovalTransitAsns = pending;
    }

    /// <summary>
    /// Maps confirmed-removed identity keys to review entries: <c>transit:as{n}</c> keys only,
    /// resolved to the enabled Transit targets that would be paused - auto targets scoped to this
    /// WAN, UserProvided targets matched by ASN regardless of WAN (hand-added rows are
    /// WAN-agnostic). An ASN with nothing enabled yields no entry (nothing to do, no nag).
    /// </summary>
    internal static async Task<List<RemovedTransitAsn>> BuildRemovedTransitAsnsAsync(
        NetworkOptimizerDbContext db, string wanInterface, IReadOnlyList<string> confirmedRemoved, CancellationToken ct)
    {
        var asns = new List<int>();
        foreach (var key in confirmedRemoved)
        {
            if (!key.StartsWith("transit:as", StringComparison.OrdinalIgnoreCase)) continue;
            if (int.TryParse(key.AsSpan("transit:as".Length), out var asn)) asns.Add(asn);
        }
        if (asns.Count == 0) return new();

        var targets = await db.MonitoringTargets
            .Where(t => t.TargetType == MonitoringTargetType.Transit && t.Enabled
                && t.AsnNumber != null && asns.Contains(t.AsnNumber.Value)
                && (t.DiscoveryMethod == DiscoveryMethod.UserProvided || t.WanInterface == wanInterface))
            .Select(t => new { t.AsnNumber, t.AsnName, t.DiscoveryMethod })
            .ToListAsync(ct);

        return targets
            .GroupBy(t => t.AsnNumber!.Value)
            .Select(g => new RemovedTransitAsn
            {
                AsnNumber = g.Key,
                AsnName = g.Select(x => x.AsnName).FirstOrDefault(n => !string.IsNullOrEmpty(n)) ?? $"AS{g.Key}",
                TargetCount = g.Count(),
                ManualCount = g.Count(x => x.DiscoveryMethod == DiscoveryMethod.UserProvided),
                Keep = false,
            })
            .OrderBy(r => r.AsnNumber)
            .ToList();
    }

    /// <summary>
    /// Detects a candidate access-ISP change for the run: every access ASN this run resolved is
    /// different from every access ASN committed for the WAN. Guards: a run that failed to
    /// attribute any access ASN never triggers (null/unresolved is not a change); no committed
    /// auto-discovered access ASN means there's no baseline to differ from (first run); any
    /// overlap between the two sets means the provider is unchanged; and a new primary ASN the
    /// user already declined is suppressed. Returns the staged candidate with the reset scope
    /// pre-counted for the review, or null.
    /// </summary>
    internal static async Task<IspChangeCandidate?> DetectAccessIspChangeAsync(
        NetworkOptimizerDbContext db, string wanInterface, UpstreamTracerState state, CancellationToken ct)
    {
        var newAsns = state.AccessHops
            .Where(h => h.AsnNumber.HasValue)
            .Select(h => h.AsnNumber!.Value)
            .ToList();
        if (newAsns.Count == 0) return null;

        // The stored access ISP: auto-discovered AccessIsp rows on this WAN, enabled or not - a
        // paused access target still records who the provider was. UserProvided rows are excluded
        // since a hand-added access target carries no discovery evidence of the provider.
        var oldRows = await db.MonitoringTargets
            .Where(t => t.TargetType == MonitoringTargetType.AccessIsp
                && t.WanInterface == wanInterface
                && t.AsnNumber != null
                && t.DiscoveryMethod != DiscoveryMethod.UserProvided)
            .Select(t => new { t.AsnNumber, t.AsnName })
            .ToListAsync(ct);
        if (oldRows.Count == 0) return null;

        var oldSet = oldRows.Select(r => r.AsnNumber!.Value).ToHashSet();
        if (newAsns.Any(oldSet.Contains)) return null;

        var newPrimary = newAsns
            .GroupBy(a => a)
            .OrderByDescending(g => g.Count()).ThenBy(g => newAsns.IndexOf(g.Key))
            .First().Key;

        var declinedRow = await db.SystemSettings.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == DeclinedAccessAsnKey(wanInterface), ct);
        if (int.TryParse(declinedRow?.Value, out var declinedAsn) && declinedAsn == newPrimary)
            return null;

        var oldPrimary = oldRows
            .GroupBy(r => r.AsnNumber!.Value)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
            .First().Key;
        var oldName = oldRows.Where(r => r.AsnNumber == oldPrimary)
            .Select(r => r.AsnName).FirstOrDefault(n => !string.IsNullOrEmpty(n)) ?? $"AS{oldPrimary}";
        var newName = state.AccessHops
            .Where(h => h.AsnNumber == newPrimary)
            .Select(h => h.AsnName).FirstOrDefault(n => !string.IsNullOrEmpty(n)) ?? $"AS{newPrimary}";

        var scope = await LoadIspResetScopeAsync(db, wanInterface, ct);
        return new IspChangeCandidate
        {
            OldAsnNumber = oldPrimary,
            OldAsnName = oldName,
            NewAsnNumber = newPrimary,
            NewAsnName = newName,
            TargetCount = scope.Count,
            ManualCount = scope.Count(t => t.DiscoveryMethod == DiscoveryMethod.UserProvided),
        };
    }

    /// <summary>
    /// The targets a confirmed ISP-change reset pauses: every enabled upstream monitoring target
    /// for the connection across all three tiers (access, transit, path-proxy). Auto-discovered
    /// rows are scoped to this WAN; UserProvided rows count when assigned to this WAN or to no
    /// WAN (hand-added rows are often WAN-agnostic), so a reset on one WAN never touches manual
    /// targets pinned to another.
    /// </summary>
    internal static Task<List<MonitoringTarget>> LoadIspResetScopeAsync(
        NetworkOptimizerDbContext db, string wanInterface, CancellationToken ct) =>
        db.MonitoringTargets
            .Where(t => t.Enabled
                && (t.TargetType == MonitoringTargetType.AccessIsp
                    || t.TargetType == MonitoringTargetType.Transit
                    || t.TargetType == MonitoringTargetType.InternetService)
                && (t.DiscoveryMethod == DiscoveryMethod.UserProvided
                    ? (t.WanInterface == wanInterface || t.WanInterface == null || t.WanInterface == ""
                        || t.WanInterface == MonitoringTarget.UnpinnedWan)
                    : t.WanInterface == wanInterface))
            .ToListAsync(ct);

    /// <summary>
    /// Applies a confirmed ISP change for the WAN: pauses (Enabled = false, never deletes) every
    /// target in the reset scope, wipes the WAN's absent-ASN miss counters (they described the
    /// old provider's path), and clears any recorded decline. The caller then commits the fresh
    /// candidates as the new baseline. Does not SaveChanges; the caller's does. Returns how many
    /// targets were paused.
    /// </summary>
    internal static async Task<int> ApplyIspChangeResetAsync(
        NetworkOptimizerDbContext db, string wanInterface, CancellationToken ct, string pausedBy)
    {
        var stale = await LoadIspResetScopeAsync(db, wanInterface, ct);
        foreach (var t in stale) t.MarkPaused(TargetPauseOrigin.IspChange, pausedBy, TargetPauseRecord.IspChangeReason, DateTime.UtcNow);

        await SaveMissCountsAsync(db, wanInterface, new(StringComparer.OrdinalIgnoreCase), ct);

        var declined = await db.SystemSettings
            .FirstOrDefaultAsync(s => s.Key == DeclinedAccessAsnKey(wanInterface), ct);
        if (declined != null)
        {
            declined.Value = null;
            declined.UpdatedAt = DateTime.UtcNow;
        }
        return stale.Count;
    }

    /// <summary>
    /// Records a declined ISP change: the user said the new access ASN is not a provider switch,
    /// so detection suppresses that ASN for the WAN instead of re-prompting every run. Does not
    /// SaveChanges; the caller's does.
    /// </summary>
    internal static async Task RecordDeclinedIspChangeAsync(
        NetworkOptimizerDbContext db, string wanInterface, int declinedNewAsn, CancellationToken ct)
    {
        var key = DeclinedAccessAsnKey(wanInterface);
        var row = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == key, ct);
        if (row == null)
        {
            db.SystemSettings.Add(new SystemSetting
            {
                Key = key,
                Value = declinedNewAsn.ToString(),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
        }
        else
        {
            row.Value = declinedNewAsn.ToString();
            row.UpdatedAt = DateTime.UtcNow;
        }
    }

    private static string DeclinedAccessAsnKey(string wanInterface) =>
        SystemSettingKeys.UpstreamDeclinedAccessAsnPrefix + wanInterface;

    /// <summary>
    /// Removes the given identity keys from the WAN's absent-ASN miss counters. Called by commit
    /// for the surfaced off-path ASNs: a kept ASN would otherwise still sit at the confirm
    /// threshold and re-flag review on the very next daily recheck - clearing it makes the
    /// evidence re-accumulate from zero instead. Does not SaveChanges; the caller's does.
    /// </summary>
    internal static async Task ClearMissCountKeysAsync(
        NetworkOptimizerDbContext db, string wanInterface, IEnumerable<string> keys, CancellationToken ct)
    {
        var misses = await LoadMissCountsAsync(db, wanInterface, ct);
        var removed = false;
        foreach (var key in keys)
            removed |= misses.Remove(key);
        if (removed)
            await SaveMissCountsAsync(db, wanInterface, misses, ct);
    }

    private static string MissCountsKey(string wanInterface) =>
        SystemSettingKeys.UpstreamAbsentAsnCountsPrefix + wanInterface;

    /// <summary>
    /// Loads the per-WAN absent-ASN counters. The stored value is a JSON map of identity key to
    /// <c>{"c":count,"t":lastIncrementUtc}</c>. Legacy values (a bare int per key, from before the
    /// increment gate) parse with <see cref="DateTime.MinValue"/> so they're immediately
    /// gate-eligible on the next run - no migration needed.
    /// </summary>
    private static async Task<Dictionary<string, MissRecord>> LoadMissCountsAsync(
        NetworkOptimizerDbContext db, string wanInterface, CancellationToken ct)
    {
        var result = new Dictionary<string, MissRecord>(StringComparer.OrdinalIgnoreCase);
        var row = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == MissCountsKey(wanInterface), ct);
        if (string.IsNullOrEmpty(row?.Value)) return result;
        try
        {
            using var doc = JsonDocument.Parse(row.Value);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Number)
                {
                    // Legacy {key:int}: no timestamp recorded, so treat as long-ago (not gated).
                    var legacy = prop.Value.GetInt32();
                    if (legacy > 0) result[prop.Name] = new MissRecord(legacy, DateTime.MinValue);
                }
                else if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    var count = prop.Value.TryGetProperty("c", out var c) ? c.GetInt32() : 0;
                    var when = prop.Value.TryGetProperty("t", out var t) && t.TryGetDateTime(out var dt)
                        ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
                        : DateTime.MinValue;
                    if (count > 0) result[prop.Name] = new MissRecord(count, when);
                }
            }
        }
        catch
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
        return result;
    }

    /// <summary>Upserts the counter map into the SystemSetting row. Does not SaveChanges - the
    /// caller's SaveChanges persists it alongside the settings update.</summary>
    private static async Task SaveMissCountsAsync(
        NetworkOptimizerDbContext db, string wanInterface, Dictionary<string, MissRecord> misses, CancellationToken ct)
    {
        var key = MissCountsKey(wanInterface);
        var row = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == key, ct);
        var value = misses.Count == 0
            ? null
            : JsonSerializer.Serialize(misses.ToDictionary(
                kv => kv.Key,
                kv => new { c = kv.Value.Count, t = kv.Value.LastIncrementUtc }));
        if (row == null)
        {
            if (value == null) return;
            db.SystemSettings.Add(new SystemSetting { Key = key, Value = value, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        }
        else
        {
            row.Value = value;
            row.UpdatedAt = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// The access key to flag for review when this run found a curated host to replace one that is gone,
    /// or null. Gone is silent this run and dropped from the curated list, or paused by the unanswered
    /// counter. A listed host that misses one run is not gone: flagging that would ask for a review on
    /// every blip. Null too while another access target is enabled and not silent.
    /// </summary>
    internal static async Task<string?> FindFallbackReplacementAsync(
        NetworkOptimizerDbContext db, string wanInterface, UpstreamTracerState state, CancellationToken ct)
    {
        var found = state.AccessHops.FirstOrDefault(h =>
            h.Method == DiscoveryMethod.ConfiguredFallback && h.Enabled && !h.Unreachable && h.AsnNumber.HasValue);
        if (found == null) return null;
        if (found.MovedFromSilentAddress) return IdentityKey(MonitoringTargetType.AccessIsp, found.AsnNumber, found.Address);

        var rows = await db.MonitoringTargets.AsNoTracking()
            .Where(t => t.TargetType == MonitoringTargetType.AccessIsp && t.WanInterface == wanInterface)
            .ToListAsync(ct);
        if (UpstreamTracerService.ReviewRowForAccessHop(
                rows.Where(t => string.Equals(t.Address, found.Address, StringComparison.OrdinalIgnoreCase)).ToList(), found) != null)
            return null;

        var silent = state.AccessHops.Where(h => h.Unreachable).Select(h => h.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (rows.Any(t => t.Enabled && !silent.Contains(t.Address))) return null;

        var asn = found.AsnNumber!.Value;
        var gone = rows.Any(t => t.DiscoveryMethod == DiscoveryMethod.ConfiguredFallback && t.AsnNumber == asn
            && (t.Enabled
                ? !UpstreamTracerService.IsCurrentAccessFallback(t.TargetId, asn)
                : t.PauseOrigin == TargetPauseOrigin.Unanswered));
        return gone ? IdentityKey(MonitoringTargetType.AccessIsp, asn, found.Address) : null;
    }

    /// <summary>
    /// The signature keys whose every access or transit hop this run failed verification (no ping
    /// answer, or off the path). Save adds no row for such a hop. A path-end host is always saved.
    /// </summary>
    internal static HashSet<string> UnsavableKeys(UpstreamTracerState state) =>
        state.AccessHops
            .Select(h => (Key: IdentityKey(MonitoringTargetType.AccessIsp, h.AsnNumber, h.Address), h.Unreachable))
            .Concat(state.TransitAsns
                .Where(t => t.Method != DiscoveryMethod.PathProxy)
                .Select(t => (Key: IdentityKey(MonitoringTargetType.Transit, t.AsnNumber, t.HopAddress), t.Unreachable)))
            .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.All(x => x.Unreachable))
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static HashSet<string> BuildCandidateSignature(UpstreamTracerState state)
    {
        // Reachability-independent (no Enabled filter): every ASN discovered on the path this
        // run, so a hop that flapped the ping gate doesn't drop its ASN and read as a change.
        var sig = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var hop in state.AccessHops)
            sig.Add(IdentityKey(MonitoringTargetType.AccessIsp, hop.AsnNumber, hop.Address));
        foreach (var transit in state.TransitAsns)
        {
            var type = transit.Method == DiscoveryMethod.PathProxy
                ? MonitoringTargetType.InternetService
                : MonitoringTargetType.Transit;
            sig.Add(IdentityKey(type, transit.AsnNumber, transit.HopAddress ?? transit.PathProxyTarget));
        }
        return sig;
    }

    // Stable change-detection identity: the upstream ASN within its tier namespace, so ECMP
    // hop-IP churn within an ASN doesn't read as a change. Falls back to the hop address only
    // when no ASN could be attributed (e.g. a private first-mile hop).
    internal static string IdentityKey(MonitoringTargetType type, int? asn, string? address)
    {
        var ns = type switch
        {
            MonitoringTargetType.AccessIsp => "access",
            MonitoringTargetType.Transit => "transit",
            MonitoringTargetType.InternetService => "path",
            _ => "other"
        };
        var id = asn.HasValue ? $"as{asn.Value}" : (string.IsNullOrEmpty(address) ? "?" : address);
        return $"{ns}:{id}";
    }
}
