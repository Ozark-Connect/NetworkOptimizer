using System.Collections.Concurrent;
using System.Text.Json;
using NetworkOptimizer.Alerts.Events;
using NetworkOptimizer.Alerts.Interfaces;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Core.Models;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Web.Services.Firmware;

/// <summary>
/// One site's firmware rollout executor: the per-device state machine, the canary holds, the
/// channel group switches, and every alert a rollout publishes.
///
/// Two rules from live testing shape the whole machine and must not be softened:
/// an accepted command (rc:ok) is acceptance and not success, and even a full offline/online cycle
/// is not success - a revert once cycled an AP and brought it back on the version it started on.
/// A step only passes when the version the console reports after the device is back EQUALS the
/// step's target. The second rule is the mirror: a device that never goes into Upgrading or
/// Offline inside the grace window never took the command, so the SSH path is tried before the
/// step is failed.
///
/// Every transition is persisted immediately against a DETACHED read, because the repository's
/// plan and step reads are AsNoTracking - mutating the instance a create returned writes fields
/// the update path deliberately leaves alone.
///
/// Deadlines are measured in time the executor could actually SEE the site, never in wall time:
/// a dark console, a dropped agent tunnel or a process that was not running says nothing about the
/// device it would otherwise condemn, so blind time stalls a rollout rather than failing it.
/// </summary>
public class FirmwareRolloutOrchestrator : BackgroundService
{
    /// <summary>How often the executor polls device state.</summary>
    public static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long after a command a device has to enter Upgrading or go offline before the command is
    /// treated as not taken. The same window applies again after the SSH escalation.
    /// </summary>
    public static readonly TimeSpan CommandGraceWindow = TimeSpan.FromMinutes(5);

    /// <summary>Settling time for APs and switches after a reboot.</summary>
    public static readonly TimeSpan CoolDown = TimeSpan.FromMinutes(5);

    /// <summary>Settling time for gateways - heavier restart, but always the last step so no wave waits on it.</summary>
    public static readonly TimeSpan GatewayCoolDown = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How much of the cool-down the short litmus ignores. The first minutes after a boot are all
    /// spike, so the canary is judged on the quiet tail of the cool-down.
    /// </summary>
    public static readonly TimeSpan ShortLitmusSettle = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Length of the before and after windows the resource comparison averages over, when a site
    /// has no soak configured. The soak IS this window: it is how much settled running sits on each
    /// side of the comparison, not a wait bolted on after the numbers are already in.
    /// </summary>
    public static readonly TimeSpan ResourceWindow = TimeSpan.FromHours(2);

    /// <summary>The configured soak, as the window the comparison reads on both sides.</summary>
    private static TimeSpan ResourceWindowFor(FirmwareRolloutSettings settings) =>
        settings.SoakHours > 0 ? TimeSpan.FromHours(settings.SoakHours) : ResourceWindow;

    /// <summary>How long to wait for the console to stage a device's target build before commanding anyway.</summary>
    public static readonly TimeSpan CatalogReflectWait = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a device has to stay Disconnected, from its turn, before it is skipped instead of
    /// commanded. Long enough that a reboot or a brief drop still gets its upgrade.
    /// </summary>
    public static readonly TimeSpan OfflineAtTurnGrace = TimeSpan.FromMinutes(5);

    /// <summary>How far a health-gated start is pushed out. One window, per the approved behavior.</summary>
    public static readonly TimeSpan HealthPostponeWindow = TimeSpan.FromHours(24);

    /// <summary>
    /// Fixed heads-up before a scheduled start, whatever lead the plan was booked with. Autopilot's
    /// own alert goes out when the plan is built, which can be a week ahead of the run.
    /// </summary>
    public static readonly TimeSpan ReminderLead = TimeSpan.FromHours(12);

    /// <summary>
    /// A plan announced this recently before the reminder is not restated - the first alert is
    /// still the one on screen.
    /// </summary>
    public static readonly TimeSpan ReminderSuppression = TimeSpan.FromHours(8);

    /// <summary>
    /// How long the UniFi Network application gets to restart into its new build. Past this the
    /// rollout retries over SSH once, on a fresh budget, and then upgrades devices anyway.
    /// </summary>
    public static readonly TimeSpan NetworkAppUpdateBudget = TimeSpan.FromMinutes(10);

    /// <summary>
    /// No Network-app judgment before this much has passed since the trigger: the application
    /// takes several seconds to shut down, and a console that has not gone dark yet is
    /// indistinguishable from one that already came back.
    /// </summary>
    public static readonly TimeSpan NetworkAppJudgeDelay = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long the console gets to come back from a UniFi OS update. The cloud gateway class
    /// budget, because that is exactly what this is: the gateway's own full cycle.
    /// </summary>
    public static readonly TimeSpan UniFiOsUpdateBudget =
        TimeSpan.FromSeconds(FirmwareTimingEstimator.CloudGatewayOfflineBudgetSeconds);

    /// <summary>How often the Network route is read over SSH while UniFi OS is back and the Network API is not.</summary>
    public static readonly TimeSpan NetworkRouteProbeInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long Network must run unrouted before the rollout acts. UniFi OS registers Network within
    /// a second of each Network start, so this is a margin, not an estimate.
    /// </summary>
    public static readonly TimeSpan NetworkUnroutedHold = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long Network gets to come up after UniFi OS is back, or after a recovery action, before
    /// the step stops waiting. Longer than unifi.service's own 15-minute start timeout.
    /// </summary>
    public static readonly TimeSpan NetworkStartBudget = TimeSpan.FromMinutes(20);

    /// <summary>
    /// No OS-update judgment before this much has passed since the trigger: the state fields can
    /// lag the accept, and download runs with the console still answering on the old version.
    /// </summary>
    public static readonly TimeSpan UniFiOsJudgeDelay = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long the site has to be out of sight before the rollout says so. A device reboot takes
    /// the console with it for a minute or two, which is the run working rather than stalling.
    /// </summary>
    public static readonly TimeSpan VisibilityLostAfter = TimeSpan.FromMinutes(8);

    /// <summary>How long a firmware catalog read is reused before the console is asked again.</summary>
    private static readonly TimeSpan CatalogCacheTtl = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How often a plan that has not started is checked for work that no longer needs doing. The
    /// same cadence autopilot looks for new updates on.
    /// </summary>
    public static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

    /// <summary>
    /// Blind stretches kept on the plan. A flapping tunnel adds one every other pass, and anything
    /// this far back is long past every deadline still in flight.
    /// </summary>
    private const int MaxBlindIntervals = 500;

    private readonly IFirmwareRolloutRepositoryAccessor _repositories;
    private readonly IFirmwareCommandClient _commands;
    private readonly IRolloutDeviceObserver _observer;
    private readonly IRolloutLitmusService _litmus;
    private readonly IRolloutHealthGate _health;
    private readonly IMeshRepairQueue _meshRepairs;
    private readonly RolloutChannelManager _channels;
    private readonly RolloutSuppressionRegistry _suppression;
    private readonly IRolloutAutopilot _autopilot;
    private readonly IReleaseMetadataSource _releases;
    private readonly IAlertEventBus _eventBus;
    private readonly SiteTunnelRouting? _tunnelRouting;
    private readonly IRolloutRebootWitness? _rebootWitness;
    private readonly IRolloutObserverLocator? _observerLocator;
    private readonly ApAgent.ApAgentRegistry? _apAgents;
    private readonly TimeProvider _time;
    private readonly ILogger<FirmwareRolloutOrchestrator> _logger;
    private readonly Auditing.IAuditLogger? _audit;
    private readonly INotificationTimeZoneResolver? _timeZones;
    private readonly string _siteSlug;
    private readonly string _siteSuffix;

    // In-memory only. Losing any of it across a restart costs at most a repeated escalation or a
    // re-queued mesh re-pair; none of it changes whether a step succeeds.
    private readonly ConcurrentDictionary<int, DateTime> _escalatedAt = new();
    // Pasted-build steps whose SSH session closed mid-command, by step: no other command until the device shows it or SshDropHold passes.
    private readonly ConcurrentDictionary<int, DateTime> _sshUnconfirmedAt = new();
    private readonly ConcurrentDictionary<int, DateTime> _commandWaitSince = new();
    // Steps whose planned image the Console refused before staging: they wait for staging, then run every path.
    private readonly ConcurrentDictionary<int, DateTime> _urlRefused = new();
    private readonly ConcurrentDictionary<int, DateTime> _offlineAtTurnSince = new();

    /// <summary>What this pass observed, by MAC; the live uplink tree the cool-down reads.</summary>
    private IReadOnlyDictionary<string, RolloutDeviceObservation> _observed =
        new Dictionary<string, RolloutDeviceObservation>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _meshRepairsQueued = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _skuAbortsPublished = new(StringComparer.OrdinalIgnoreCase);
    // Devices, vantages, and devices cut off from the gateway each in-flight step has taken dark so far,
    // so one that drops off the console's device list mid-cycle keeps its window refreshed until the step settles.
    private readonly Dictionary<string, (HashSet<string> Devices, HashSet<string> Vantages, HashSet<string> Carriers)> _darkOfStep = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _tickLock = new(1, 1);
    private IReadOnlyList<UniFiFirmwareCatalogEntry> _catalog = [];
    private DateTime _catalogReadAt = DateTime.MinValue;
    private DateTime? _lastWaveSettledAt;
    private DateTime? _lastWaveCommandedAt;
    private DateTime _lastPruneAt = DateTime.MinValue;
    private int _prunedPlanId;
    private int _reconciledPlanId;
    private int _darkSetsLoggedPlanId;
    private DateTime _darkSetsRetryAt = DateTime.MinValue;
    private bool _restoreSweepDone;
    private bool _resumeGapCharged;
    // Set at start-up and by an abort that leaves a device mid-cycle; cleared once none are left.
    private bool _strandedCheckDue = true;

    // This pass's copy of the plan's visibility record, so the deadline helpers do not each have to
    // be handed the document.
    private RolloutVisibility _visibility = new();

    /// <param name="repositories">Site-pinned rollout repository access.</param>
    /// <param name="commands">Firmware command surface.</param>
    /// <param name="observer">Live device state.</param>
    /// <param name="litmus">Post-upgrade checks.</param>
    /// <param name="health">Start-time health gate.</param>
    /// <param name="meshRepairs">Background mesh re-pair queue.</param>
    /// <param name="channels">Console channel set and restore.</param>
    /// <param name="suppression">Standard-alert suppression windows and AP Agent holds.</param>
    /// <param name="autopilot">Unattended plan builder, driven by the registry's tick.</param>
    /// <param name="releases">Changelog links for the post-soak report.</param>
    /// <param name="eventBus">Site-stamped alert bus.</param>
    /// <param name="time">Clock.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="siteSlug">Site this instance executes for.</param>
    /// <param name="tunnelRouting">
    /// Agent tunnel state, where the app has it. Null falls back to console silence alone as the
    /// blindness signal, which is what a build without the routing service can tell.
    /// </param>
    /// <param name="apAgents">
    /// AP Agent deployment services, for stopping the agent on an access point before it flashes.
    /// Null skips the stop; the redeploy hold still applies.
    /// </param>
    /// <param name="observerLocator">
    /// Where the console and the probe vantages sit on the uplink tree. Null places the console at
    /// the tree's root (a Cloud Gateway) and no vantage at all.
    /// </param>
    /// <param name="alertEditor">
    /// Corrects the open Scheduled and Starting Soon alerts when a waiting plan's start moves. Null
    /// leaves them as they were published.
    /// </param>
    private readonly NetworkOptimizer.Storage.Interfaces.ISharedFirmwareCatalogRepository? _sharedCatalog;
    private readonly IRolloutConfigGuard? _configGuard;
    private readonly IRolloutAlertEditor? _alertEditor;

    public FirmwareRolloutOrchestrator(
        IFirmwareRolloutRepositoryAccessor repositories,
        IFirmwareCommandClient commands,
        IRolloutDeviceObserver observer,
        IRolloutLitmusService litmus,
        IRolloutHealthGate health,
        IMeshRepairQueue meshRepairs,
        RolloutChannelManager channels,
        RolloutSuppressionRegistry suppression,
        IRolloutAutopilot autopilot,
        IReleaseMetadataSource releases,
        IAlertEventBus eventBus,
        TimeProvider time,
        ILogger<FirmwareRolloutOrchestrator> logger,
        string siteSlug = SiteManagementService.DefaultSiteSlug,
        SiteTunnelRouting? tunnelRouting = null,
        ApAgent.ApAgentRegistry? apAgents = null,
        IRolloutRebootWitness? rebootWitness = null,
        IRolloutObserverLocator? observerLocator = null,
        Auditing.IAuditLogger? audit = null,
        NetworkOptimizer.Storage.Interfaces.ISharedFirmwareCatalogRepository? sharedCatalog = null,
        IRolloutConfigGuard? configGuard = null,
        INotificationTimeZoneResolver? timeZones = null,
        IRolloutAlertEditor? alertEditor = null)
    {
        _configGuard = configGuard;
        _timeZones = timeZones;
        _alertEditor = alertEditor;
        _audit = audit;
        _sharedCatalog = sharedCatalog;
        _tunnelRouting = tunnelRouting;
        _apAgents = apAgents;
        _rebootWitness = rebootWitness;
        _observerLocator = observerLocator;
        _repositories = repositories;
        _commands = commands;
        _observer = observer;
        _litmus = litmus;
        _health = health;
        _meshRepairs = meshRepairs;
        _channels = channels;
        _suppression = suppression;
        _autopilot = autopilot;
        _releases = releases;
        _eventBus = eventBus;
        _time = time;
        _logger = logger;
        _siteSlug = string.IsNullOrEmpty(siteSlug) ? SiteManagementService.DefaultSiteSlug : siteSlug;
        _siteSuffix = _siteSlug == SiteManagementService.DefaultSiteSlug ? "" : $" (site {_siteSlug})";
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>Step states the executor is actively watching.</summary>
    private static bool IsInFlight(FirmwareRolloutStep step) => step.State
        is FirmwareRolloutStepState.Commanded
        or FirmwareRolloutStepState.Down
        or FirmwareRolloutStepState.BackOnline
        or FirmwareRolloutStepState.CoolDown;

    /// <summary>
    /// Whether this step's cool-down may stop holding related waves before it ends: the plan sets a
    /// release point, and the step is neither a canary (it proves its model) nor a gateway.
    /// </summary>
    private static bool ReleasesEarly(RolloutPlanDocument document, FirmwareRolloutStep step) =>
        document.ReleaseAfterBackSeconds > 0 && !IsGatewayStep(step) && !IsCanary(document, step.DeviceMac);

    /// <summary>
    /// In flight and still holding waves. A device past its release point is back on its build and
    /// only finishing its check, so it no longer holds the waves related to it or counts toward the
    /// caps. The check itself runs to the end of the cool-down either way.
    /// </summary>
    private bool HoldsWaves(RolloutPlanDocument document, FirmwareRolloutStep step) =>
        IsInFlight(step)
        && !(step.State == FirmwareRolloutStepState.CoolDown
            && ReleasesEarly(document, step)
            && step.BackAt is DateTime back
            && ElapsedObserved(back) >= TimeSpan.FromSeconds(document.ReleaseAfterBackSeconds));

    /// <summary>Step states nothing more will happen to as part of the rollout.</summary>
    private static bool IsSettled(FirmwareRolloutStep step) => step.State
        is FirmwareRolloutStepState.LitmusPassed
        or FirmwareRolloutStepState.RegressionFlagged
        or FirmwareRolloutStepState.CheckFlagged
        or FirmwareRolloutStepState.Failed
        or FirmwareRolloutStepState.SkippedExcluded
        or FirmwareRolloutStepState.AbortedSku
        or FirmwareRolloutStepState.AbortedInFlight
        or FirmwareRolloutStepState.AbortedByAdmin;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // A rollout that stops watching is worse than one that logs and retries: devices
                // are mid-cycle and nothing else is going to move them along.
                _logger.LogError(ex, "Firmware rollout pass failed for site {Site}", _siteSlug);
            }

            try { await Task.Delay(TickInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// One pass of the state machine: start anything due, move every in-flight step, release or
    /// abort canary peers, run comparisons that have come of age, and open the next wave.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task TickAsync(CancellationToken cancellationToken = default)
    {
        await _tickLock.WaitAsync(cancellationToken);
        try
        {
            await SweepPendingChannelRestoreAsync(cancellationToken);

            var plan = await _repositories.UseAsync((r, c) => r.GetActivePlanAsync(c), cancellationToken);
            if (plan == null)
            {
                _suppression.ClearSite(_siteSlug);
                await SettleStrandedStepsAsync(cancellationToken);
                return;
            }

            if (plan.Status is FirmwareRolloutStatus.Scheduled or FirmwareRolloutStatus.Announced)
            {
                // Once per waiting plan, however it was made: autopilot builds its own and never
                // passes through the wizard's preview. Marked done only once it has been written:
                // after a restart an agent-relayed console answers nothing until its tunnel is up.
                // Retried a minute apart, not every tick: each try against a silent console makes
                // the observer write its own warning.
                if (_darkSetsLoggedPlanId != plan.Id && _logger.IsEnabled(LogLevel.Debug) && Now >= _darkSetsRetryAt)
                {
                    var waiting = await _repositories.UseAsync((r, c) => r.GetStepsAsync(plan.Id, c), cancellationToken);
                    if (await LogPlannedDarkSetsAsync(waiting, cancellationToken))
                        _darkSetsLoggedPlanId = plan.Id;
                    else
                        _darkSetsRetryAt = Now + TimeSpan.FromMinutes(1);
                }

                if (plan.ScheduledStartAt is DateTime due && due <= Now)
                    await BeginAsync(plan, overrideHealthGate: false, cancellationToken, automatic: true);
                else if (!await PruneIfDueAsync(plan, cancellationToken))
                    await RemindOfImminentStartAsync(plan, cancellationToken);
                return;
            }

            // The before/after resource windows only close an hour past a device's cool-down, which
            // is long after the last wave settles - so the soak keeps being ticked for them.
            if (plan.Status == FirmwareRolloutStatus.SoakWait)
            {
                var soaking = await _repositories.UseAsync((r, c) => r.GetStepsAsync(plan.Id, c), cancellationToken);
                await WatchRollbacksAsync(plan, soaking, cancellationToken);
                var soakDoc = ParseDocument(plan);
                await RunDueResourceComparisonsAsync(soaking, plan, soakDoc, cancellationToken);
                await BuildSoakReportIfDueAsync(plan, soaking, cancellationToken);
                return;
            }

            if (plan.Status is not (FirmwareRolloutStatus.Running or FirmwareRolloutStatus.Paused))
                return;

            await ReconcileOnResumeAsync(plan, cancellationToken);
            await AdvanceAsync(plan, cancellationToken);
        }
        finally
        {
            _tickLock.Release();
        }
    }

    /// <summary>
    /// Starts a plan straight away. The health gate is advisory here: a Site Admin who has read the
    /// warning can start anyway, which is what <paramref name="overrideHealthGate"/> carries.
    /// </summary>
    /// <param name="planId">Plan to start.</param>
    /// <param name="overrideHealthGate">True to start despite open critical alerts.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when the plan is now running.</returns>
    public async Task<bool> StartNowAsync(int planId, bool overrideHealthGate, CancellationToken cancellationToken = default)
    {
        var plan = await _repositories.UseAsync((r, c) => r.GetPlanAsync(planId, c), cancellationToken);
        if (plan == null)
        {
            _logger.LogWarning("Cannot start firmware rollout {Id} on site {Site}: it no longer exists", planId, _siteSlug);
            return false;
        }

        if (plan.Status is FirmwareRolloutStatus.Running)
            return true;

        return await BeginAsync(plan, overrideHealthGate, cancellationToken);
    }

    /// <summary>
    /// Starts any scheduled plan whose time has come. Driven by the registry's reconcile tick so a
    /// site with nothing running still starts its overnight rollout.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task StartDueScheduledPlansAsync(CancellationToken cancellationToken = default)
    {
        var plan = await _repositories.UseAsync((r, c) => r.GetActivePlanAsync(c), cancellationToken);
        if (plan is null or { Status: not (FirmwareRolloutStatus.Scheduled or FirmwareRolloutStatus.Announced) })
            return;
        if (plan.ScheduledStartAt is not DateTime due || due > Now)
            return;

        await BeginAsync(plan, overrideHealthGate: false, cancellationToken, automatic: true);
    }

    /// <summary>
    /// Gives autopilot its hourly chance to build the next unattended rollout. The executor still
    /// only runs whatever plan exists; this is the one place that decides one should.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public Task CreateAutopilotPlanIfDueAsync(CancellationToken cancellationToken = default) =>
        _autopilot.CreatePlanIfDueAsync(cancellationToken);

    /// <summary>Autopilot was saved or re-enabled: see <see cref="IRolloutAutopilot.ReconsiderAsync"/>.</summary>
    public Task ReconsiderAutopilotAsync(CancellationToken cancellationToken = default) =>
        _autopilot.ReconsiderAsync(cancellationToken);

    /// <summary>See <see cref="IRolloutAutopilot.HoldReason"/>.</summary>
    public string? AutopilotHoldReason => _autopilot.HoldReason;

    /// <summary>Holds a running rollout. In-flight devices are still watched to the end of their cycle.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task PauseAsync(CancellationToken cancellationToken = default)
    {
        // The tick lock keeps this off a pass in flight, whose stale plan copy would otherwise be
        // persisted over the status change. Same for every mutator below.
        await _tickLock.WaitAsync(cancellationToken);
        try
        {
            var plan = await _repositories.UseAsync((r, c) => r.GetActivePlanAsync(c), cancellationToken);
            if (plan is not { Status: FirmwareRolloutStatus.Running }) return;

            plan.Status = FirmwareRolloutStatus.Paused;
            await PersistPlanAsync(plan, cancellationToken);
            _logger.LogInformation("Firmware rollout {Id} on site {Site} paused", plan.Id, _siteSlug);
        }
        finally
        {
            _tickLock.Release();
        }
    }

    /// <summary>
    /// Releases a hold. When the plan was paused at a wave boundary for approval, this is the
    /// approval: the waiting wave is recorded as approved so the boundary is not hit again.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task ResumeAsync(CancellationToken cancellationToken = default)
    {
        await _tickLock.WaitAsync(cancellationToken);
        try
        {
            var plan = await _repositories.UseAsync((r, c) => r.GetActivePlanAsync(c), cancellationToken);
            if (plan is not { Status: FirmwareRolloutStatus.Paused }) return;

            var document = ParseDocument(plan);
            if (document.WaitingApprovalWave is int wave)
            {
                document.ApprovedThroughWave = Math.Max(document.ApprovedThroughWave, wave);
                document.WaitingApprovalWave = null;
                plan.PlanJson = JsonSerializer.Serialize(document);
            }

            plan.Status = FirmwareRolloutStatus.Running;
            await PersistPlanAsync(plan, cancellationToken);
            // Nothing was watched while paused, so an offline device's grace starts again.
            _offlineAtTurnSince.Clear();
            _logger.LogInformation("Firmware rollout {Id} on site {Site} resumed", plan.Id, _siteSlug);
        }
        finally
        {
            _tickLock.Release();
        }
    }

    /// <summary>
    /// Pushes a rollout that has not started yet out by one window. No alert: an admin who
    /// postponed a rollout does not need to be told they did, and the action is audited where it
    /// was taken - unlike the health-gated postpone, which nobody asked for.
    /// </summary>
    /// <param name="planId">Plan to push out.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when the plan was pushed out.</returns>
    public async Task<bool> PostponeAsync(int planId, CancellationToken cancellationToken = default)
    {
        await _tickLock.WaitAsync(cancellationToken);
        try
        {
            var plan = await _repositories.UseAsync((r, c) => r.GetPlanAsync(planId, c), cancellationToken);
            if (plan is not { Status: FirmwareRolloutStatus.Scheduled or FirmwareRolloutStatus.Announced })
                return false;

            var previous = plan.ScheduledStartAt ?? Now;
            plan.ScheduledStartAt = previous + HealthPostponeWindow;
            plan.Status = FirmwareRolloutStatus.Scheduled;
            await PersistPlanAsync(plan, cancellationToken);
            await RestateStartAsync(plan, previous, cancellationToken);

            _logger.LogInformation(
                "Firmware rollout {Id} on site {Site} postponed to {When}", plan.Id, _siteSlug, plan.ScheduledStartAt);
            return true;
        }
        finally
        {
            _tickLock.Release();
        }
    }

    /// <summary>
    /// Moves the start of a rollout that has not started yet to a time the user chose. The
    /// starting-soon reminder is marked sent for the new start: the user just picked it.
    /// </summary>
    /// <param name="planId">Plan to move.</param>
    /// <param name="target">The new start from the current one, or null to refuse the move.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The new start, or null when the plan was not moved.</returns>
    public async Task<DateTime?> MoveStartAsync(
        int planId, Func<DateTime, DateTime?> target, CancellationToken cancellationToken = default)
    {
        await _tickLock.WaitAsync(cancellationToken);
        try
        {
            var plan = await _repositories.UseAsync((r, c) => r.GetPlanAsync(planId, c), cancellationToken);
            if (plan is not { Status: FirmwareRolloutStatus.Scheduled or FirmwareRolloutStatus.Announced })
                return null;

            var previous = plan.ScheduledStartAt ?? Now;
            if (target(previous) is not DateTime start || start <= Now)
                return null;

            var document = ParseDocument(plan);
            document.ReminderSentForStartAt = start;
            plan.PlanJson = JsonSerializer.Serialize(document);
            plan.ScheduledStartAt = start;
            plan.Status = FirmwareRolloutStatus.Scheduled;
            await PersistPlanAsync(plan, cancellationToken);
            await RestateStartAsync(plan, previous, cancellationToken);

            _logger.LogInformation(
                "Firmware rollout {Id} on site {Site} moved to {When}", plan.Id, _siteSlug, start);
            return start;
        }
        finally
        {
            _tickLock.Release();
        }
    }

    /// <summary>
    /// Stops a rollout for good, puts the console channels back, and drops every device that had
    /// not started. Devices already mid-cycle are left to finish - nothing can call them back.
    /// </summary>
    /// <param name="reason">Why it was stopped, recorded on the dropped steps.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task AbortAsync(string reason, CancellationToken cancellationToken = default)
    {
        await _tickLock.WaitAsync(cancellationToken);
        try
        {
            var plan = await _repositories.UseAsync((r, c) => r.GetActivePlanAsync(c), cancellationToken);
            if (plan == null) return;

            await AbortCoreAsync(plan, reason, cancellationToken);
        }
        finally
        {
            _tickLock.Release();
        }
    }

    private async Task AbortCoreAsync(FirmwareRolloutPlan plan, string reason, CancellationToken cancellationToken)
    {
        var steps = await _repositories.UseAsync((r, c) => r.GetStepsAsync(plan.Id, c), cancellationToken);
        foreach (var step in steps.Where(s => s.State is FirmwareRolloutStepState.Pending or FirmwareRolloutStepState.Held))
        {
            // Its own state, not AbortedSku: nothing about the model failed.
            step.State = FirmwareRolloutStepState.AbortedByAdmin;
            step.Error = $"{RolloutSkipReasons.RolloutAbortedPrefix}{reason}";
            await PersistStepAsync(step, cancellationToken);
        }

        await RestoreChannelsAsync(plan, cancellationToken);
        await RestoreRaisedModelChannelAsync(plan, ParseDocument(plan), cancellationToken);

        plan.Status = FirmwareRolloutStatus.Aborted;
        plan.CompletedAt = Now;
        await PersistPlanAsync(plan, cancellationToken);

        // Only clear suppression for steps that were dropped. Devices mid-cycle are left to
        // finish, and their suppression window must stay open until the tick loop sees them
        // settle (no active plan → ClearSite in the normal sweep).
        var inFlight = steps.Where(s => !IsSettled(s)).Select(s => s.DeviceMac).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (inFlight.Count == 0)
        {
            _suppression.ClearSite(_siteSlug);
            _darkOfStep.Clear();
        }
        else
        {
            foreach (var step in steps.Where(s => IsSettled(s)))
                CloseStepWindows(step);
            _strandedCheckDue = true;
        }

        _logger.LogWarning("Firmware rollout {Id} on site {Site} aborted: {Reason}", plan.Id, _siteSlug, reason);
    }

    /// <summary>
    /// Settles the steps an abort left mid-cycle, which no tick watches once their plan has ended.
    /// Runs only while the site has no plan, so it never touches a live rollout. A device seen back
    /// after its offline budget settles with no BackAt: a later plan may have cycled it since, and
    /// the time between is not this upgrade's downtime.
    /// </summary>
    private async Task SettleStrandedStepsAsync(CancellationToken cancellationToken)
    {
        if (!_strandedCheckDue) return;
        var stranded = await _repositories.UseAsync((r, c) => r.GetStrandedStepsAsync(c), cancellationToken);
        if (stranded.Count == 0)
        {
            _strandedCheckDue = false;
            return;
        }

        var documents = new Dictionary<int, RolloutPlanDocument>();
        foreach (var planId in stranded.Select(s => s.PlanId).Distinct())
        {
            var owner = await _repositories.UseAsync((r, c) => r.GetPlanAsync(planId, c), cancellationToken);
            documents[planId] = owner == null ? new RolloutPlanDocument() : ParseDocument(owner);
        }
        bool WithinBudget(FirmwareRolloutStep step) =>
            (step.WentDownAt ?? step.CommandedAt) is DateTime since
            && Now - since <= TimeSpan.FromSeconds(OfflineBudgetSecondsFor(documents[step.PlanId], step));

        // The console is asked only while some device could still be counted back.
        var waiting = stranded.Where(s => s.State is FirmwareRolloutStepState.Commanded or FirmwareRolloutStepState.Down
            && WithinBudget(s)).ToList();
        var byMac = waiting.Count == 0
            ? new Dictionary<string, RolloutDeviceObservation>(StringComparer.OrdinalIgnoreCase)
            : (await _observer.ObserveAsync(cancellationToken)).ToDictionary(o => o.Mac, StringComparer.OrdinalIgnoreCase);

        foreach (var step in stranded)
        {
            if (waiting.Contains(step))
            {
                if (!byMac.TryGetValue(step.DeviceMac, out var seen)) continue;
                var kind = UniFiDeviceStateMap.ToStatus(seen.State).Kind;
                if (step.State == FirmwareRolloutStepState.Commanded)
                {
                    if (kind is DeviceStatusKind.Transitional or DeviceStatusKind.Offline
                        || LostItsMesh(documents[step.PlanId], step, seen))
                    {
                        step.State = FirmwareRolloutStepState.Down;
                        step.WentDownAt = Now;
                        await PersistStepAsync(step, cancellationToken);
                        continue;
                    }
                    // Back on the target with no down seen: a short cycle between two passes.
                    if (!(VersionsMatch(seen.Firmware, step.ToVersion) && !VersionsMatch(step.FromVersion, step.ToVersion)))
                        continue;
                    step.WentDownAt ??= step.CommandedAt;
                }
                else if (kind != DeviceStatusKind.Online)
                    continue;

                step.BackAt = Now;
                if (step.WentDownAt is DateTime down)
                    step.DowntimeSeconds = (int)Math.Max(0, (Now - down).TotalSeconds);
            }

            step.State = FirmwareRolloutStepState.AbortedInFlight;
            step.Error ??= "The rollout was aborted while this device was mid-upgrade.";
            await PersistStepAsync(step, cancellationToken);
            _logger.LogInformation("{Device} on site {Site}, mid-upgrade when rollout {Id} was aborted, settled {Outcome}",
                step.DeviceName, _siteSlug, step.PlanId, step.BackAt != null ? "on its return" : "with no return seen");
        }
    }

    /// <summary>
    /// Puts one device back on the firmware it was running before the rollout, over SSH first.
    /// <para>
    /// SSH leads because the console's own arbitrary-version command was observed to burn a reboot
    /// cycle without changing the version. The step goes back through the normal machine afterwards
    /// with the prior version as its target, so the same version comparison decides whether the
    /// rollback worked.
    /// </para>
    /// </summary>
    /// <param name="stepId">Step to roll back.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when a rollback command was accepted.</returns>
    public async Task<bool> RollbackStepAsync(int stepId, CancellationToken cancellationToken = default)
    {
        await _tickLock.WaitAsync(cancellationToken);
        try
        {
            return await RollbackStepCoreAsync(stepId, cancellationToken);
        }
        finally
        {
            _tickLock.Release();
        }
    }

    private async Task<bool> RollbackStepCoreAsync(int stepId, CancellationToken cancellationToken)
    {
        var plan = await _repositories.UseAsync((r, c) => r.GetActivePlanAsync(c), cancellationToken);
        if (plan == null) return false;

        var steps = await _repositories.UseAsync((r, c) => r.GetStepsAsync(plan.Id, c), cancellationToken);
        var step = steps.FirstOrDefault(s => s.Id == stepId);
        if (step == null) return false;

        if (!IsUpgraded(step))
        {
            _logger.LogWarning(
                "Not rolling back {Device} on site {Site}: the step is {State}, not an upgraded one",
                step.DeviceName, _siteSlug, step.State);
            return false;
        }

        var document = ParseDocument(plan);
        var prior = document.PriorVersions
            .FirstOrDefault(p => string.Equals(p.Mac, step.DeviceMac, StringComparison.OrdinalIgnoreCase));
        if (prior?.Url == null)
        {
            _logger.LogWarning(
                "Not rolling back {Device} on site {Site}: no image URL was cached for {Version} ({Reason})",
                step.DeviceName, _siteSlug, prior?.Version ?? step.FromVersion ?? "its previous version",
                prior?.UnavailableReason ?? "the release feed carries no such build");
            return false;
        }

        var observations = await _observer.ObserveAsync(cancellationToken);
        var observation = observations.FirstOrDefault(o => o.Mac == step.DeviceMac);

        // The step settled after its upgrade, so the agent's supervisor has likely redeployed by now.
        await HoldApAgentAsync(step, cancellationToken);

        var result = await SshUpgradeAsync(step, observation?.IpAddress ?? string.Empty, prior.Url, cancellationToken);
        if (!result.IsOk)
            result = await _commands.TriggerExternalUpgradeAsync(step.DeviceMac, prior.Url, cancellationToken);

        if (!result.IsOk)
        {
            _logger.LogError("Rollback of {Device} on site {Site} was not accepted: {Message}",
                step.DeviceName, _siteSlug, result.Message);
            return false;
        }

        var upgradedTo = step.ToVersion;
        step.FromVersion = upgradedTo;
        step.ToVersion = prior.Version;
        step.State = FirmwareRolloutStepState.Commanded;
        step.CommandedAt = Now;
        step.WentDownAt = null;
        step.BackAt = null;
        step.DowntimeSeconds = null;
        step.PostStatsJson = null;
        step.Error = null;
        // The SSH path is already spent: a device that never acts must fail after the grace window,
        // not be "escalated" to the catalog URL - which carries the NEW build and would undo this.
        _escalatedAt[step.Id] = Now;
        await PersistStepAsync(step, cancellationToken);
        if (!document.FirmwareReverted)
        {
            document.FirmwareReverted = true;
            await PersistDocumentAsync(plan, document, cancellationToken);
        }

        await PublishAsync(
            plan.Id,
            RolloutAlerts.RollbackExecuted,
            AlertSeverity.Info,
            $"Firmware Rolled Back: {step.DeviceName}{_siteSuffix}",
            $"{step.DeviceName} ({step.Model}) is going back from {ShortVersion(upgradedTo) ?? "its new firmware"} to {ShortVersion(prior.Version) ?? "its previous firmware"}.",
            step.DeviceMac,
            step.DeviceName,
            cancellationToken);

        return true;
    }

    // --- Start ---------------------------------------------------------------------------------

    /// <summary>
    /// One start at a time per plan: the scheduled-start check reads the status and only writes it
    /// several awaits later, so two callers can both pass it and double-run the pre-flight. Keyed
    /// by site and plan so it holds even where more than one executor resolves to the same site.
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> StartGates = new();

    /// <param name="automatic">True when the executor starts a plan at its scheduled time rather than on
    /// a user's Start Now; only then is the start audited here, since the gate audits the user's.</param>
    private async Task<bool> BeginAsync(
        FirmwareRolloutPlan plan, bool overrideHealthGate, CancellationToken cancellationToken, bool automatic = false)
    {
        var gate = StartGates.GetOrAdd($"{_siteSlug}:{plan.Id}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            // Re-read inside the gate: whoever held it first may have started this already.
            var current = await _repositories.UseAsync((r, c) => r.GetPlanAsync(plan.Id, c), cancellationToken);
            if (current is null or { Status: not (FirmwareRolloutStatus.Scheduled or FirmwareRolloutStatus.Announced or FirmwareRolloutStatus.Draft) })
                return current is { Status: FirmwareRolloutStatus.Running };

            bool started;
            try
            {
                started = await BeginCoreAsync(current, overrideHealthGate, automatic, cancellationToken);
            }
            catch
            {
                await ClearStartingAsync(current.Id);
                throw;
            }
            if (started && automatic)
            {
                RolloutAudit.LogSystem(_audit, NetworkOptimizer.Storage.Models.Identity.AuditActions.FirmwareRolloutStarted, _siteSlug, current.Id,
                    new { planId = current.Id, scheduledStartAt = current.ScheduledStartAt });
            }
            return started;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>A start that threw leaves the plan waiting, so the page must not keep showing it as starting.</summary>
    private async Task ClearStartingAsync(int planId)
    {
        try
        {
            var plan = await _repositories.UseAsync((r, c) => r.GetPlanAsync(planId, c), CancellationToken.None);
            if (plan is null or { Status: not (FirmwareRolloutStatus.Scheduled or FirmwareRolloutStatus.Announced or FirmwareRolloutStatus.Draft) })
                return;
            var document = ParseDocument(plan);
            if (document.StartingAt == null) return;
            document.StartingAt = null;
            plan.PlanJson = JsonSerializer.Serialize(document);
            await PersistPlanAsync(plan, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not clear the starting mark of rollout {Id} on site {Site}", planId, _siteSlug);
        }
    }

    private async Task<bool> BeginCoreAsync(
        FirmwareRolloutPlan plan, bool overrideHealthGate, bool automatic, CancellationToken cancellationToken)
    {
        if (!overrideHealthGate)
        {
            // A scheduled start counts only trouble since the plan was booked; a critical already open
            // then would otherwise hold it every window until someone closed the alert.
            var verdict = await _health.EvaluateAsync(automatic ? plan.CreatedAt : null, cancellationToken);
            if (!verdict.Healthy)
            {
                await PostponeAsync(plan, verdict.Reason ?? "the site is not healthy", verdict.Source, cancellationToken);
                return false;
            }
        }

        var settings = await _repositories.UseAsync((r, c) => r.GetSettingsAsync(c), cancellationToken);
        var document = ParseDocument(plan);

        // Last look before anything is commanded: what was brought current since the hourly check
        // comes out here, and a plan that has nothing left does not start.
        var steps = await _repositories.UseAsync((r, c) => r.GetStepsAsync(plan.Id, c), cancellationToken);
        await PruneAlreadyCurrentAsync(plan, document, steps, cancellationToken);
        if (await AbortIfNothingLeftAsync(plan, document, steps, cancellationToken))
            return false;

        // Not Running yet: a tick would read the untriggered Network update as nothing to do.
        document.StartingAt = Now;
        plan.PlanJson = JsonSerializer.Serialize(document);
        await PersistPlanAsync(plan, cancellationToken);

        if (_configGuard != null)
            document.ConfigSnapshotId = await _configGuard.PinBeforeRolloutAsync(_siteSlug, plan.Id, cancellationToken);
        if (document.IncludesUniFiNetworkUpdate || document.IncludesUniFiOsUpdate)
            await RunPreFlightBackupAsync(plan, document, cancellationToken);
        if (document.IncludesUniFiOsUpdate && await IsStandaloneConsoleAsync(cancellationToken))
        {
            // Standalone UniFi OS Server consoles are often custom deploys, so their OS is never
            // ours to update. The UniFi Network application stays in scope on them.
            document.IncludesUniFiOsUpdate = false;
            document.Notes.Add("UniFi OS is not updated on a self-hosted Console; this rollout covers network devices only.");
            plan.PlanJson = JsonSerializer.Serialize(document);
            _logger.LogWarning(
                "Refusing the UniFi OS step of rollout {Id} on site {Site}: the console is a self-hosted UniFi OS Server",
                plan.Id, _siteSlug);
        }

        // The catalog refresh IS UniFi's "Check for Updates" - it stages builds as well as listing
        // them, so a rollout that skipped it would command devices the console has nothing ready for.
        await RefreshCatalogAsync(force: true, cancellationToken);

        var appChannelInForce = await ApplyNetworkAppChannelAsync(plan, document, settings, cancellationToken);
        await TriggerNetworkAppUpdateAsync(plan.Id, document, appChannelInForce, cancellationToken);

        // The first advance pass is a full tick away and the application can drop inside it, so
        // the suppression window opens at the trigger rather than on the next pass.
        if (document.NetworkAppUpdate is { Triggered: true, Settled: false } && settings.SuppressStandardAlerts)
            _suppression.RefreshConsoleCycle(_siteSlug, Now);

        plan.PlanJson = JsonSerializer.Serialize(document);
        plan.Status = FirmwareRolloutStatus.Running;
        plan.StartedAt = Now;
        await PersistPlanAsync(plan, cancellationToken);

        var upgrading = steps.Count(s => !IsSettled(s));
        await PublishAsync(
            plan.Id,
            RolloutAlerts.Started,
            AlertSeverity.Info,
            $"Firmware Rollout Started{_siteSuffix}",
            $"Upgrading {RolloutScopeCopy.Scope(document, upgrading, document.Waves.Count)}.",
            null, null, cancellationToken);

        _logger.LogInformation("Firmware rollout {Id} started on site {Site}", plan.Id, _siteSlug);
        return true;
    }

    private async Task RunPreFlightBackupAsync(
        FirmwareRolloutPlan plan, RolloutPlanDocument document, CancellationToken cancellationToken)
    {
        var console = await _commands.GetConsoleSystemInfoAsync(cancellationToken);
        if (!RolloutPlanComposer.ConsoleReachable(console))
        {
            await AddBackupNoteAsync(plan, document,
                "No Console backup was taken: the Console API is not reachable (API-key connection).",
                cancellationToken);
            return;
        }

        var backup = await _commands.TriggerBackupAsync(cancellationToken);
        if (backup.IsOk)
        {
            _logger.LogInformation("Pre-flight console backup succeeded on site {Site}", _siteSlug);
            return;
        }

        _logger.LogWarning(
            "Pre-flight console backup failed on site {Site}: {Reason} - proceeding anyway",
            _siteSlug, backup.Message);
        // UniFi backs itself up before applying an update through its own API, whatever the account
        // is, so our backup failing is not the exposure the old wording implied. It still matters on
        // the SSH path, which is why the unreachable-console note above is left as it is.
        // The reason is left out on purpose: in practice it is always the account, and the console's
        // own wording for it ("did not answer the backup request") reads as a timeout instead.
        await AddBackupNoteAsync(plan, document, ApiBackupNote, cancellationToken);
    }

    internal const string ApiBackupNote =
        "Our Console backup didn't run, usually due to the service account role or permissions. "
        + "UniFi takes its own before applying an update through its API, so you do have a backup "
        + "available if you need it.";

    internal const string SshBackupNote = "No backup was taken: ours didn't run, and an SSH install skips UniFi's own.";

    /// <summary>An SSH install bypasses UniFi's own pre-update backup, so the API note's promise no longer holds.</summary>
    private static void NoteSshSkipsUniFiBackup(RolloutPlanDocument document)
    {
        var index = document.Notes.IndexOf(ApiBackupNote);
        if (index >= 0) document.Notes[index] = SshBackupNote;
    }

    private async Task AddBackupNoteAsync(
        FirmwareRolloutPlan plan, RolloutPlanDocument document, string note, CancellationToken cancellationToken)
    {
        if (!document.Notes.Contains(note))
        {
            document.Notes.Add(note);
            plan.PlanJson = JsonSerializer.Serialize(document);
            await PersistPlanAsync(plan, cancellationToken);
        }
    }

    /// <summary>
    /// The fixed reminder ahead of a start that is nearly here. Autopilot announces a plan when it
    /// books it, which is up to a week before the site reboots, and a manually scheduled plan is
    /// never announced at all - so this is the alert that lands while there is still time to act on
    /// it. Suppressed when the plan was booked inside <see cref="ReminderSuppression"/> of this
    /// point, so a short-lead run is announced once rather than twice.
    /// </summary>
    private async Task RemindOfImminentStartAsync(FirmwareRolloutPlan plan, CancellationToken cancellationToken)
    {
        if (plan.ScheduledStartAt is not DateTime start) return;

        var now = Now;
        if (start - now > ReminderLead) return;
        if (start - plan.CreatedAt <= ReminderLead + ReminderSuppression) return;

        var document = ParseDocument(plan);
        if (document.ReminderSentForStartAt == start) return;

        var devices = document.Waves.Sum(w => w.Steps.Count);
        var zone = _timeZones == null ? TimeZoneInfo.Local : await _timeZones.ResolveAsync(_siteSlug, cancellationToken);
        var format = _timeZones == null ? DisplayFormat.Fallback : await _timeZones.ResolveFormatAsync(_siteSlug, cancellationToken);

        await PublishAsync(
            plan.Id,
            RolloutAlerts.StartingSoon,
            // Warning, like the announcement it restates: this is the last chance to postpone
            // before an unattended rollout reboots the site.
            AlertSeverity.Warning,
            $"Firmware Rollout Starting Soon{_siteSuffix}",
            $"{RolloutScopeCopy.Sentence(RolloutScopeCopy.Subject(document, devices))} will be upgraded starting "
                + $"{RolloutScopeCopy.AlertStartLabel(start, document.TimeZoneId, zone, format)}, "
                + $"{RolloutScopeCopy.StartsIn(start - now)}. "
                + "Open Firmware Rollout to postpone or stop it.",
            null, null, cancellationToken);

        document.ReminderSentForStartAt = start;
        plan.PlanJson = JsonSerializer.Serialize(document);
        await PersistPlanAsync(plan, cancellationToken);

        _logger.LogInformation(
            "Reminded site {Site} that firmware rollout {Id} starts at {When}", _siteSlug, plan.Id, start);
    }

    /// <summary>
    /// The hourly pass over a plan that has not started. Returns true when the plan was aborted
    /// for having nothing left, so the caller does not go on to remind anyone of it.
    /// </summary>
    private async Task<bool> PruneIfDueAsync(FirmwareRolloutPlan plan, CancellationToken cancellationToken)
    {
        // A freshly booked plan gets its first look straight away rather than up to an hour on.
        if (_prunedPlanId == plan.Id && Now - _lastPruneAt < PruneInterval) return false;

        var document = ParseDocument(plan);
        var steps = await _repositories.UseAsync((r, c) => r.GetStepsAsync(plan.Id, c), cancellationToken);
        var answered = await PruneAlreadyCurrentAsync(plan, document, steps, cancellationToken);

        // The hour only starts on a pass the site answered. Right after a restart the executor
        // ticks before the console has reconnected, and an unanswered look is not a look.
        if (answered)
        {
            _prunedPlanId = plan.Id;
            _lastPruneAt = Now;
        }
        return await AbortIfNothingLeftAsync(plan, document, steps, cancellationToken);
    }

    /// <summary>
    /// Drops from a plan whatever was brought to its target outside the rollout: a device someone
    /// upgraded by hand, a console that took its own update. Judged on what runs NOW against the
    /// plan's target, never on whether the console still offers an update - the read-only preview
    /// stages no channels, so its absence of an offer proves nothing.
    /// </summary>
    /// <returns>True when every source the plan needed answered, whether or not anything was dropped.</returns>
    private async Task<bool> PruneAlreadyCurrentAsync(
        FirmwareRolloutPlan plan,
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        CancellationToken cancellationToken)
    {
        var changed = false;

        var observations = await _observer.ObserveAsync(cancellationToken);
        var answered = observations.Count > 0;
        var byMac = observations.ToDictionary(o => o.Mac, StringComparer.OrdinalIgnoreCase);
        // Read before the loop drops pruned devices from the document.
        var familyOf = FamilyLookup(document);
        foreach (var step in steps.Where(s => s.State is FirmwareRolloutStepState.Pending or FirmwareRolloutStepState.Held))
        {
            if (!byMac.TryGetValue(step.DeviceMac, out var seen)
                || string.IsNullOrWhiteSpace(seen.Firmware)
                || string.IsNullOrWhiteSpace(step.ToVersion)
                || NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(step.ToVersion, seen.Firmware))
            {
                continue;
            }

            // A pinned downgrade is behind what runs by design; only reaching it is done.
            if (RolloutPlanComposer.IsPinnedTarget(document.TargetImages, step.DeviceMac, step.ToVersion)
                && !VersionsMatch(seen.Firmware, step.ToVersion))
            {
                continue;
            }

            var running = ShortVersion(seen.Firmware);
            step.State = FirmwareRolloutStepState.SkippedExcluded;
            step.Error = $"Already on {running}, updated outside this rollout.";
            await PersistStepAsync(step, cancellationToken);
            document.Notes.Add($"{step.DeviceName} ({step.Model}) is already on {running} and was dropped from the plan.");
            _logger.LogInformation(
                "Dropping {Device} from firmware rollout {Id} on site {Site}: already on {Version}",
                step.DeviceName, plan.Id, _siteSlug, running);

            // A device of the SKU running the target and answering is the canary's proof, so its
            // held peers are not left waiting on a step that will never run.
            if (IsCanary(document, step.DeviceMac))
            {
                var family = familyOf(step);
                foreach (var held in steps.Where(s => s.State == FirmwareRolloutStepState.Held
                    && string.Equals(familyOf(s), family, StringComparison.OrdinalIgnoreCase)))
                {
                    held.State = FirmwareRolloutStepState.Pending;
                    await PersistStepAsync(held, cancellationToken);
                }
            }

            foreach (var wave in document.Waves)
                wave.Steps.RemoveAll(s => string.Equals(s.Mac, step.DeviceMac, StringComparison.OrdinalIgnoreCase));
            changed = true;
        }

        if (document.IncludesUniFiNetworkUpdate || document.IncludesUniFiOsUpdate)
        {
            var console = await _commands.GetConsoleSystemInfoAsync(cancellationToken);
            answered &= console != null;

            var app = console?.NetworkApplication?.Version;
            var appTarget = document.NetworkAppUpdate.TargetVersion;
            if (document.IncludesUniFiNetworkUpdate
                && !string.IsNullOrWhiteSpace(app) && !string.IsNullOrWhiteSpace(appTarget)
                && !NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(appTarget, app))
            {
                document.IncludesUniFiNetworkUpdate = false;
                document.UniFiNetworkUpdateSeconds = 0;
                document.Notes.Add($"The UniFi Network application is already on {ShortVersion(app)} and was dropped from the plan.");
                _logger.LogInformation(
                    "Dropping the UniFi Network application from firmware rollout {Id} on site {Site}: already on {Version}",
                    plan.Id, _siteSlug, app);
                changed = true;
            }

            var os = console?.InstalledOsVersion;
            var osTarget = document.UniFiOsUpdate.TargetVersion;
            if (document.IncludesUniFiOsUpdate
                && !string.IsNullOrWhiteSpace(os) && !string.IsNullOrWhiteSpace(osTarget)
                && (OsVersionMatches(os, osTarget) || !NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(osTarget, os)))
            {
                document.IncludesUniFiOsUpdate = false;
                document.UniFiOsUpdateSeconds = 0;
                document.Notes.Add($"UniFi OS is already on {ShortVersion(os)} and was dropped from the plan.");
                _logger.LogInformation(
                    "Dropping UniFi OS from firmware rollout {Id} on site {Site}: already on {Version}",
                    plan.Id, _siteSlug, os);
                changed = true;
            }
        }

        if (!changed) return answered;

        document.Waves.RemoveAll(w => w.Steps.Count == 0);
        document.ChannelGroups.RemoveAll(g => !document.Waves.Any(w => w.Number >= g.FirstWave && w.Number <= g.LastWave));
        foreach (var group in document.ChannelGroups)
            group.DeviceCount = document.Waves.Where(w => w.Number >= group.FirstWave && w.Number <= group.LastWave).Sum(w => w.Steps.Count);
        var settings = await _repositories.UseAsync((r, c) => r.GetSettingsAsync(c), cancellationToken);
        RolloutPlanner.ComputeTimeline(document, ResolvedSpacing.For(settings.SpacingProfile, settings.AdvancedSpacingJson));
        await PersistDocumentAsync(plan, document, cancellationToken);
        return answered;
    }

    /// <summary>
    /// Ends a plan that pruning emptied, and says so: the announcement promised a rollout, so its
    /// disappearance is explained rather than left to be noticed.
    /// </summary>
    private async Task<bool> AbortIfNothingLeftAsync(
        FirmwareRolloutPlan plan,
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        CancellationToken cancellationToken)
    {
        if (steps.Any(s => !IsSettled(s)) || document.IncludesUniFiNetworkUpdate || document.IncludesUniFiOsUpdate)
            return false;

        await AbortCoreAsync(plan, "everything it covered is already up to date", cancellationToken);
        RolloutAudit.LogSystem(_audit, NetworkOptimizer.Storage.Models.Identity.AuditActions.FirmwareRolloutAborted, _siteSlug, plan.Id,
            new { planId = plan.Id, reason = "everything it covered is already up to date" });
        await PublishAsync(
            plan.Id,
            RolloutAlerts.NothingLeft,
            AlertSeverity.Info,
            $"Firmware Rollout Cancelled{_siteSuffix}",
            "Everything the scheduled rollout covered has been updated already, so there is nothing left for it to do.",
            null, null, cancellationToken);
        return true;
    }

    private async Task PostponeAsync(
        FirmwareRolloutPlan plan, string reason, RolloutHealthSource? source, CancellationToken cancellationToken)
    {
        var previous = plan.ScheduledStartAt ?? Now;
        var start = previous + HealthPostponeWindow;
        plan.ScheduledStartAt = start;
        plan.Status = FirmwareRolloutStatus.Scheduled;
        var document = ParseDocument(plan);
        document.HealthPostponeReason = reason;
        document.HealthPostponeSource = source;
        document.HealthPostponedStartAt = start;
        plan.PlanJson = JsonSerializer.Serialize(document);
        await PersistPlanAsync(plan, cancellationToken);
        RolloutAudit.LogSystem(_audit, NetworkOptimizer.Storage.Models.Identity.AuditActions.FirmwareRolloutPostponed, _siteSlug, plan.Id,
            new { planId = plan.Id, reason, startAt = plan.ScheduledStartAt });
        await RestateStartAsync(plan, previous, cancellationToken);

        // The retry time on the notification clock, labeled, as every other rollout alert writes it.
        var zone = _timeZones == null ? TimeZoneInfo.Local : await _timeZones.ResolveAsync(_siteSlug, cancellationToken);
        var format = _timeZones == null ? DisplayFormat.Fallback : await _timeZones.ResolveFormatAsync(_siteSlug, cancellationToken);
        await PublishAsync(
            plan.Id,
            RolloutAlerts.PostponedHealth,
            AlertSeverity.Info,
            $"Firmware Rollout Postponed{_siteSuffix}",
            $"The rollout did not start because {reason}. It will try again at "
                + $"{RolloutScopeCopy.AlertStartLabel(start, document.TimeZoneId, zone, format)}.",
            null, null, cancellationToken);

        _logger.LogInformation(
            "Firmware rollout {Id} on site {Site} postponed to {When}: {Reason}",
            plan.Id, _siteSlug, plan.ScheduledStartAt, reason);
    }

    /// <summary>
    /// Restates the open Scheduled and Starting Soon alerts with the plan's new start. Edited in
    /// place, so the move notifies nobody. A failed edit leaves the old text and never stops the move.
    /// </summary>
    private async Task RestateStartAsync(FirmwareRolloutPlan plan, DateTime previous, CancellationToken cancellationToken)
    {
        if (_alertEditor == null || plan.ScheduledStartAt is not DateTime start) return;

        var document = ParseDocument(plan);
        try
        {
            var zone = _timeZones == null ? TimeZoneInfo.Local : await _timeZones.ResolveAsync(_siteSlug, cancellationToken);
            var format = _timeZones == null ? DisplayFormat.Fallback : await _timeZones.ResolveFormatAsync(_siteSlug, cancellationToken);
            var message = RolloutScopeCopy.Moved(document, document.Waves.Sum(w => w.Steps.Count), start, previous, Now, zone, format);
            await _alertEditor.RewriteOpenAsync([RolloutAlerts.Upcoming, RolloutAlerts.StartingSoon], message, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not update the open alerts for firmware rollout {Id} on site {Site}", plan.Id, _siteSlug);
        }
    }

    private async Task<bool> IsStandaloneConsoleAsync(CancellationToken cancellationToken)
    {
        var info = await _commands.GetConsoleSystemInfoAsync(cancellationToken);
        return info?.IsStandaloneConsole == true;
    }

    // --- The pass ------------------------------------------------------------------------------

    private async Task AdvanceAsync(FirmwareRolloutPlan plan, CancellationToken cancellationToken)
    {
        var document = ParseDocument(plan);
        var settings = await _repositories.UseAsync((r, c) => r.GetSettingsAsync(c), cancellationToken);
        // No early-out on zero steps: a console-only plan (every device current, only the UniFi
        // Network or UniFi OS update in scope) has none and must still advance to completion.
        var steps = await _repositories.UseAsync((r, c) => r.GetStepsAsync(plan.Id, c), cancellationToken);

        var observations = await _observer.ObserveAsync(cancellationToken);
        var byMac = observations.ToDictionary(o => o.Mac, StringComparer.OrdinalIgnoreCase);
        var consoleDark = observations.Count == 0;

        // Before anything is judged: a deadline must never count time this pass could not watch.
        // A device missing from a console that answered is NOT this - that is the device's own news.
        await TrackVisibilityAsync(plan, document, consoleDark, await IsTunnelDownAsync(), cancellationToken);

        await ReconcileStepsWithPlanAsync(document, steps, cancellationToken);
        _observed = byMac;

        var inFlightSteps = steps.Where(IsInFlight).ToList();
        if (inFlightSteps.Count > 0 && settings.SuppressStandardAlerts)
            _suppression.RefreshSiteActive(_siteSlug, Now);

        foreach (var step in inFlightSteps)
        {
            if (settings.SuppressStandardAlerts)
                await OpenStepWindowsAsync(step, byMac, cancellationToken);

            // Not gated on SuppressStandardAlerts: pushing a binary at a flashing AP is a hazard,
            // not a preference. Clear releases the hold once the step settles.
            if (IsAccessPointStep(step))
                _suppression.RefreshAgentHold(_siteSlug, step.DeviceMac, Now);

            byMac.TryGetValue(step.DeviceMac, out var observation);
            await ProgressStepAsync(plan, document, steps, step, observation, consoleDark, cancellationToken);

            if (IsSettled(step))
            {
                CloseStepWindows(step);
                _lastWaveSettledAt = Now;
            }
        }

        await PropagateCanaryOutcomesAsync(document, steps, cancellationToken);
        await RunDueResourceComparisonsAsync(steps, plan, document, cancellationToken);
        EnqueueDueMeshRepairs(document, steps);

        // Wave 0. The UniFi Network application update aligns the firmware catalog every device
        // step then works from, so no device is commanded until it has been through.
        // Keep refreshing while in-flight: devices go dark when the app restarts and take minutes
        // to reconnect after it comes back. Once Settled, the refresh stops and the 5-minute
        // WindowFreshness expires naturally, giving devices time to check back in.
        if (document.NetworkAppUpdate is { Triggered: true, Settled: false } && settings.SuppressStandardAlerts)
            _suppression.RefreshConsoleCycle(_siteSlug, Now);

        var networkAppSettled = await AdvanceNetworkAppUpdateAsync(plan, document, consoleDark, cancellationToken);
        if (networkAppSettled && await HoldForConfigReviewAsync(plan, document, cancellationToken))
            return;

        if (networkAppSettled && plan.Status == FirmwareRolloutStatus.Running)
            await OpenNextWaveAsync(plan, document, settings, steps, byMac, cancellationToken);

        // The Running check holds the console's own update while the plan is paused - in-flight
        // devices are watched to the end of their cycle above, but nothing new may start.
        // The Network app gate covers plans with 0 device steps: without it, steps.All(IsSettled)
        // is vacuously true and the rollout completes while the app is still mid-restart.
        if (!networkAppSettled || plan.Status != FirmwareRolloutStatus.Running || !steps.All(IsSettled))
            return;

        // The planner forces the gateway's channel group last, so every device step being settled
        // is exactly "the gateway step has settled" - and is also the right point on a plan that
        // has no gateway step at all.
        if (document.UniFiOsUpdate is { Triggered: true, Settled: false } && settings.SuppressStandardAlerts)
        {
            _suppression.RefreshConsoleCycle(_siteSlug, Now);
            _suppression.RefreshOsCycle(_siteSlug, Now);
        }

        if (!await AdvanceUniFiOsUpdateAsync(plan, document, steps, consoleDark, cancellationToken))
            return;

        await CompleteAsync(plan, document, steps, cancellationToken);
    }

    /// <summary>
    /// Change Control's post-upgrade check, once per rollout after the Network app step settles on a
    /// new build: a security regression or a change no admin made pauses the rollout for review.
    /// </summary>
    private async Task<bool> HoldForConfigReviewAsync(FirmwareRolloutPlan plan, RolloutPlanDocument document, CancellationToken cancellationToken)
    {
        if (_configGuard == null || document.ConfigChecked || document.NetworkAppUpdate is not { Settled: true, Outcome: "updated" })
            return false;
        var reason = await _configGuard.CheckAfterNetworkAppAsync(_siteSlug, plan.StartedAt ?? Now, cancellationToken);
        document.ConfigChecked = true;
        if (reason == null)
        {
            await PersistDocumentAsync(plan, document, cancellationToken);
            return false;
        }

        plan.Status = FirmwareRolloutStatus.Paused;
        document.Notes.Add($"Paused after the UniFi Network update: {reason}");
        plan.PlanJson = JsonSerializer.Serialize(document);
        await PersistPlanAsync(plan, cancellationToken);
        _audit?.Log(Auditing.AuditEventBuilder.FromSystem(NetworkOptimizer.Storage.Models.Identity.AuditCategories.Action,
            NetworkOptimizer.Storage.Models.Identity.AuditActions.FirmwareRolloutPaused, targetType: "firmware_rollout",
            targetId: plan.Id.ToString(), siteSlug: _siteSlug, details: new Dictionary<string, object?> { ["reason"] = reason }));
        await PublishAsync(plan.Id, RolloutAlerts.ConfigHeld, AlertSeverity.Warning, $"Firmware Rollout Paused for Config Review{_siteSuffix}",
            $"Paused after the UniFi Network update: {reason}", null, null, cancellationToken);
        _logger.LogWarning("Firmware rollout {Id} on site {Site} paused by the post-upgrade config check: {Reason}", plan.Id, _siteSlug, reason);
        return true;
    }

    /// <summary>
    /// Commands the UniFi Network application update once, at rollout start. A console with nothing
    /// to install says so by refusing, which is not a failure of anything.
    /// </summary>
    private async Task TriggerNetworkAppUpdateAsync(int planId, RolloutPlanDocument document, bool channelInForce, CancellationToken cancellationToken)
    {
        var state = document.NetworkAppUpdate;
        if (!document.IncludesUniFiNetworkUpdate)
        {
            state.Settled = true;
            state.Outcome = "skipped";
            return;
        }

        if (state.Triggered || state.Settled)
            return;

        // The console only knows what its channel offers once it has looked, so the check comes
        // first; updateAvailable is then the answer, and its absence means nothing to install.
        await _commands.CheckForApplicationUpdatesAsync(cancellationToken);
        var console = await _commands.GetConsoleSystemInfoAsync(cancellationToken);
        var application = console?.NetworkApplication;

        // A build chosen by hand installs by URL, since the API installs the console's newest. When the
        // console's newest IS the chosen build, the API is used: an Early Access package is not
        // published at the URL derived from its version, so SSH by URL would 404.
        var consoleOffersPin = state.Pinned
            && NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.SameBuild(application?.UpdateAvailable, state.TargetVersion);
        if (state.Pinned && !consoleOffersPin)
        {
            var pinnedNewer = console?.IsStandaloneConsole != true
                && NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(state.TargetVersion, application?.Version);
            if (pinnedNewer && !string.IsNullOrWhiteSpace(state.Url))
            {
                var pinnedSsh = await _commands.TriggerSshNetworkAppUpdateAsync(state.Url, await NetworkCompanionsAsync(state.Url, cancellationToken), cancellationToken);
                if (pinnedSsh.IsOk)
                {
                    state.Triggered = true;
                    state.ViaSsh = true;
                    state.TriggeredAt = Now;
                    NoteSshSkipsUniFiBackup(document);
                    _logger.LogInformation(
                        "Installing the chosen UniFi Network {Version} over SSH on site {Site}", state.TargetVersion, _siteSlug);
                    return;
                }
                _logger.LogWarning(
                    "SSH install of the chosen UniFi Network {Version} failed on site {Site}: {Reason}",
                    state.TargetVersion, _siteSlug, pinnedSsh.Message);
                state.Error = ConsoleStepError(pinnedSsh.Message);
            }
            else if (pinnedNewer)
            {
                state.Error = NetworkAppNoDownloadError(state.TargetVersion);
            }

            state.Settled = true;
            state.Outcome = pinnedNewer ? "refused" : "nothing-to-update";
            return;
        }

        // A console that refused the channel switch offers whichever build its own channel carries.
        // Only the build the plan captured may go through the API then, as on the UniFi OS step.
        var offerIsPlanned = channelInForce
            || NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.SameBuild(application?.UpdateAvailable, state.TargetVersion);
        var declined = false;
        if (!state.Pinned && application is { HasUpdate: true } && !offerIsPlanned)
        {
            declined = true;
            state.Error = $"The Console stayed on its own channel and offers {ShortVersion(application.UpdateAvailable) ?? application.UpdateAvailable}, not the planned {ShortVersion(state.TargetVersion) ?? "build"}.";
            _logger.LogError(
                "Declining the UniFi Network update on site {Site}: the console would not take the planned channel and offers {Offered}, not the planned {Planned}",
                _siteSlug, application.UpdateAvailable, state.TargetVersion ?? "build");
            await PublishAsync(
                planId,
                RolloutAlerts.NetworkAppUpdateRefused,
                AlertSeverity.Warning,
                $"UniFi Network Update Declined{_siteSuffix}",
                $"The Console would not switch to the planned UniFi Network channel and is offering {ShortVersion(application.UpdateAvailable) ?? application.UpdateAvailable} instead of the planned {ShortVersion(state.TargetVersion) ?? "build"}. It was not installed.",
                document.ConsoleMac, document.ConsoleName, cancellationToken);
        }

        var apiPathAvailable = !declined
            && application is not { HasUpdate: false }
            && !string.IsNullOrWhiteSpace(application?.Version)
            && NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(application.UpdateAvailable, application.Version);

        if (apiPathAvailable)
        {
            state.TargetVersion = application!.UpdateAvailable;

            if (await _commands.TriggerNetworkApplicationUpdateAsync(cancellationToken))
            {
                state.Triggered = true;
                state.TriggeredAt = Now;
                _logger.LogInformation("Installing the UniFi Network application update on site {Site}", _siteSlug);
                return;
            }

            _logger.LogWarning("API trigger refused the Network app update on site {Site}", _siteSlug);
            if (state.Pinned) state.Error = "The Console did not accept the update command.";
        }
        else
        {
            _logger.LogInformation(
                "The console on site {Site} does not see a Network app update (installed {Version}); "
                + "checking the SSH fallback", _siteSlug, application?.Version ?? "unknown");
        }

        // The console may not see an update because the channel switch failed, but the plan
        // captured the URL at planning time when the channel was still right. Not on a standalone
        // console: its Network app runs on the UOS Server host, not the gateway this SSH reaches.
        var sshAttempted = false;
        var installedApp = application?.Version;
        var plannedApp = state.TargetVersion;
        if (console?.IsStandaloneConsole != true
            && !string.IsNullOrWhiteSpace(state.Url)
            && !string.IsNullOrWhiteSpace(plannedApp)
            && !string.IsNullOrWhiteSpace(installedApp)
            && NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(plannedApp, installedApp))
        {
            sshAttempted = true;
            _logger.LogInformation(
                "Falling back to SSH for the Network app update on site {Site} ({Url})", _siteSlug, state.Url);
            var ssh = await _commands.TriggerSshNetworkAppUpdateAsync(state.Url, await NetworkCompanionsAsync(state.Url, cancellationToken), cancellationToken);
            if (ssh.IsOk)
            {
                state.Triggered = true;
                state.ViaSsh = true;
                state.TriggeredAt = Now;
                state.Error = null;
                NoteSshSkipsUniFiBackup(document);
                _logger.LogInformation("SSH Network app update accepted on site {Site}", _siteSlug);
                return;
            }
            _logger.LogWarning(
                "SSH Network app update also failed on site {Site}: {Reason}", _siteSlug, ssh.Message);
            state.Error = ConsoleStepError(ssh.Message);
        }

        // A planned build the console no longer offers, with no package URL to install it from,
        // was not installed: say so rather than read it as nothing to do.
        var noDownload = !sshAttempted && !declined && !apiPathAvailable
            && console?.IsStandaloneConsole != true
            && string.IsNullOrWhiteSpace(state.Url)
            && !string.IsNullOrWhiteSpace(plannedApp)
            && !string.IsNullOrWhiteSpace(installedApp)
            && NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(plannedApp, installedApp);
        if (noDownload)
            state.Error = NetworkAppNoDownloadError(plannedApp);

        // A chosen build, an SSH install that was tried and failed, a declined offer, or a planned
        // build with nothing to install it from is a refusal, not nothing to do: the report and the
        // history must not read it as a clean run. The console's API declining an unpinned offer
        // stays nothing-to-update: that is a stale offer, not a failed install.
        var refused = state.Pinned || sshAttempted || declined || noDownload;
        state.Settled = true;
        state.Outcome = refused ? "refused" : "nothing-to-update";
        if (refused)
            _logger.LogWarning(
                "UniFi Network {Version} could not be installed on site {Site}; going on to the devices", state.TargetVersion, _siteSlug);
        else
            _logger.LogInformation(
                "No UniFi Network application update to install on site {Site}; going straight to the devices", _siteSlug);
    }

    private static readonly TimeSpan InstallLogReadInterval = TimeSpan.FromMinutes(1);
    private DateTime _lastInstallLogRead = DateTime.MinValue;

    private Task<NetworkInstallLog?> ReadInstallLogAsync(CancellationToken cancellationToken)
    {
        _lastInstallLogRead = Now;
        return _commands.ReadSshNetworkInstallLogAsync(cancellationToken);
    }

    /// <summary>The packages the Network package at <paramref name="url"/> was released with, from the catalog.</summary>
    private async Task<IReadOnlyList<string>?> NetworkCompanionsAsync(string? url, CancellationToken cancellationToken)
    {
        if (_sharedCatalog == null || string.IsNullOrWhiteSpace(url)) return null;
        var package = (await _sharedCatalog.ListNetworkAppPackagesAsync(cancellationToken))
            .FirstOrDefault(p => string.Equals(p.Url, url, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(package?.CompanionUrlsJson)) return null;
        try { return JsonSerializer.Deserialize<List<string>>(package.CompanionUrlsJson); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Records the package a Network install just downloaded, with its real URL, so other sites of
    /// the same platform can install it. A fresh read: the console's log only now holds it.
    /// </summary>
    private async Task RecordNetworkPackagesAsync(CancellationToken cancellationToken)
    {
        if (_sharedCatalog == null) return;
        try
        {
            var read = await _commands.ReadConsoleNetworkPackagesAsync(fresh: true, cancellationToken);
            if (read is { Downloaded.Count: > 0 })
                await _sharedCatalog.UpsertNetworkAppPackagesAsync(read.Downloaded, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not record the Network packages on site {Site}", _siteSlug);
        }
    }

    /// <summary>The last line of a failed install's output, capped: enough to say why, short enough for a report.</summary>
    internal static string? ConsoleStepError(string? output)
    {
        // apt names an unmet dependency on a "Depends:" line and ends on solver detail ("[no choices]").
        var lines = (output ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var line = lines.FirstOrDefault(l => l.Contains(" Depends: ", StringComparison.Ordinal)) ?? lines.LastOrDefault();
        if (string.IsNullOrEmpty(line)) return null;
        return line.Length <= 200 ? line : line[..200] + "...";
    }

    /// <summary>
    /// Waits out the application restart. Returns true once there is nothing left to wait for -
    /// including when it never came back, because an application update that failed must not
    /// strand the device upgrades behind it.
    /// </summary>
    private async Task<bool> AdvanceNetworkAppUpdateAsync(
        FirmwareRolloutPlan plan, RolloutPlanDocument document, bool consoleDark, CancellationToken cancellationToken)
    {
        var state = document.NetworkAppUpdate;
        if (state.Settled) return true;
        if (!state.Triggered) return true;

        // Stamped once and measured from the stamp: re-reading a null as Now every tick keeps
        // elapsed at zero forever, so neither the judgment nor the budget is ever reached.
        if (state.TriggeredAt == null)
        {
            state.TriggeredAt = Now;
            await PersistDocumentAsync(plan, document, cancellationToken);
        }
        var triggeredAt = state.TriggeredAt.Value;

        // The application takes several seconds to shut down, and a console that has not gone dark
        // yet is indistinguishable from one that already came back. Wait before judging.
        if (ElapsedReachable(triggeredAt) < NetworkAppJudgeDelay)
            return false;

        // An SSH install runs detached on the console; one that ended on a failure (a package that
        // would not download or install) has nothing left to wait for, and its log says why. Read
        // once a minute: the install takes minutes, and every read is an SSH session.
        if (state.ViaSsh && !consoleDark && Now - _lastInstallLogRead >= InstallLogReadInterval
            && await ReadInstallLogAsync(cancellationToken) is { ExitCode: > 0 } failedInstall)
        {
            state.Settled = true;
            state.Outcome = "refused";
            state.Error = ConsoleStepError(failedInstall.Output);
            await PersistDocumentAsync(plan, document, cancellationToken);
            _logger.LogWarning(
                "SSH install of UniFi Network {Version} failed on site {Site}: {Reason}", state.TargetVersion, _siteSlug, state.Error);
            return true;
        }

        string? installed = null;
        var standalone = false;
        var failed = false;
        if (!consoleDark)
        {
            // Answering is not updated: the app downloads its build and keeps answering on the old
            // version until the restart, so the reported version decides where it can be read.
            var console = await _commands.GetConsoleSystemInfoAsync(cancellationToken);
            installed = console?.NetworkApplication?.Version;
            standalone = console?.IsStandaloneConsole == true;
            failed = console?.NetworkApplication?.UpdateFailed == true;
            var verifiable = !string.IsNullOrWhiteSpace(installed) && !string.IsNullOrWhiteSpace(state.TargetVersion);
            if (!verifiable
                || NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.SameBuild(installed, state.TargetVersion)
                || NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(installed, state.TargetVersion))
            {
                state.Settled = true;
                state.Outcome = "updated";
                await PersistDocumentAsync(plan, document, cancellationToken);
                _logger.LogInformation(
                    "The UniFi Network application on site {Site} is answering again on {Version}",
                    _siteSlug, installed ?? "an unreported version");
                await RecordNetworkPackagesAsync(cancellationToken);
                return true;
            }
        }

        // A console that says the install failed has nothing left to wait for; otherwise the
        // budget decides, because a console that is quietly mid-install reads the same as one
        // that already gave up.
        if (!failed && ElapsedReachable(triggeredAt) < NetworkAppUpdateBudget)
            return false;

        if (!consoleDark && await RetryNetworkAppOverSshAsync(plan, document, installed, standalone, failed, cancellationToken))
            return false;

        state.Settled = true;
        state.Outcome = "stuck";
        await PersistDocumentAsync(plan, document, cancellationToken);

        var retried = state.SshRetriedAt != null ? " and an SSH retry did not finish either" : string.Empty;
        await PublishAsync(
            plan.Id,
            RolloutAlerts.NetworkAppUpdateStuck,
            AlertSeverity.Warning,
            $"UniFi Network Application Not Back{_siteSuffix}",
            $"The UniFi Network application update has not finished after {NetworkAppUpdateBudget.TotalMinutes:0} minutes{retried}. The device upgrades are going ahead anyway.",
            null, null, cancellationToken);

        _logger.LogError(
            "The UniFi Network application on site {Site} has not finished its update within {Budget}; upgrading devices anyway",
            _siteSlug, NetworkAppUpdateBudget);
        return true;
    }

    /// <summary>
    /// The console accepted the Network app command and the install died inside it: either it says
    /// so (installState "updateFailed"; a Cloud Gateway aborts when its apt refresh fails and
    /// keeps the old build), or it is still answering on the old build past the budget. One retry
    /// over SSH with the package the plan captured, on a fresh budget. False when there is nothing
    /// to retry with, or the retry was refused.
    /// </summary>
    private async Task<bool> RetryNetworkAppOverSshAsync(
        FirmwareRolloutPlan plan, RolloutPlanDocument document, string? installed, bool standalone, bool failed,
        CancellationToken cancellationToken)
    {
        var state = document.NetworkAppUpdate;
        if (state.SshRetriedAt != null
            || standalone
            || string.IsNullOrWhiteSpace(state.Url)
            || string.IsNullOrWhiteSpace(installed)
            || string.IsNullOrWhiteSpace(state.TargetVersion)
            || !NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(state.TargetVersion, installed))
            return false;

        _logger.LogWarning(
            "The console on site {Site} took the Network app update but {Why}; retrying over SSH ({Url})",
            _siteSlug,
            failed ? "reports the install failed" : $"is still on {installed} after {NetworkAppUpdateBudget}",
            state.Url);

        var ssh = await _commands.TriggerSshNetworkAppUpdateAsync(state.Url, await NetworkCompanionsAsync(state.Url, cancellationToken), cancellationToken);
        state.SshRetriedAt = Now;
        if (ssh.IsOk)
        {
            state.TriggeredAt = Now;
            state.ViaSsh = true;
            NoteSshSkipsUniFiBackup(document);
        }
        await PersistDocumentAsync(plan, document, cancellationToken);

        if (ssh.IsOk)
        {
            _logger.LogInformation("SSH Network app update accepted on site {Site}", _siteSlug);
            return true;
        }

        _logger.LogWarning("SSH Network app update also failed on site {Site}: {Reason}", _siteSlug, ssh.Message);
        return false;
    }

    /// <summary>
    /// The last step of a rollout: the console's own UniFi OS update, once every device is through.
    /// Returns true when there is nothing left to wait for.
    /// <para>
    /// Success is the version check every device step gets: Cloud Gateways report the installed
    /// UniFi OS as hardware.firmwareVersion in catalog-comparable form. Consoles without that field
    /// fall back to "the build it accepted is no longer on offer". Download and install run BEFORE
    /// the reboot with the console still answering and the build still offered, so no judgment is
    /// made while the update state machine reports work in progress or inside the judge delay.
    /// </para>
    /// </summary>
    private async Task<bool> AdvanceUniFiOsUpdateAsync(
        FirmwareRolloutPlan plan,
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        bool consoleDark,
        CancellationToken cancellationToken)
    {
        var state = document.UniFiOsUpdate;
        if (state.Settled) return true;

        if (!document.IncludesUniFiOsUpdate)
        {
            state.Settled = true;
            state.Outcome = "skipped";
            await PersistDocumentAsync(plan, document, cancellationToken);
            return true;
        }

        if (!state.Triggered)
            return await StartUniFiOsUpdateAsync(plan, document, cancellationToken);

        // Stamped once, as on the Network app path: a null read as Now every tick never accrues
        // elapsed time, so the judge delay and the budget both become unreachable.
        if (state.TriggeredAt == null)
        {
            state.TriggeredAt = Now;
            await PersistDocumentAsync(plan, document, cancellationToken);
        }
        var triggeredAt = state.TriggeredAt.Value;
        var info = await _commands.GetConsoleSystemInfoAsync(cancellationToken);

        if (info == null)
        {
            if (state.WentDownAt == null)
            {
                state.WentDownAt = Now;
                await PersistDocumentAsync(plan, document, cancellationToken);
            }

            // The rollout's own recovery reboot restarts the clock: the budget began before it.
            if (ElapsedReachable(state.ConsoleRebootedAt ?? triggeredAt) < UniFiOsUpdateBudget)
                return false;

            await SettleUniFiOsAsync(plan, document, "stuck", cancellationToken);
            await PublishAsync(
                plan.Id,
                RolloutAlerts.DeviceStuckOffline,
                AlertSeverity.Critical,
                $"Console Stuck Offline After UniFi OS Update{_siteSuffix}",
                $"The Console was updated to UniFi OS {ShortVersion(state.TargetVersion) ?? "its pending build"} and has not answered for {UniFiOsUpdateBudget.TotalMinutes:0} minutes.",
                steps.FirstOrDefault(IsGatewayStep)?.DeviceMac,
                steps.FirstOrDefault(IsGatewayStep)?.DeviceName,
                cancellationToken);
            return true;
        }

        // The installed version is the definitive answer. Check it before progress state,
        // which can report stale "started"/"updating" after the install has already finished.
        var installed = info.InstalledOsVersion;

        // Downtime is observed, not judged, so it is recorded outside the judge delay below.
        // Answering on the old version means the reboot is still ahead: a null we saw earlier was
        // a blip during the download, not the console going away, so the clock restarts.
        var onTarget = installed != null && OsVersionMatches(installed, state.TargetVersion);
        if (!onTarget && state.WentDownAt != null && state.BackAt == null)
        {
            state.WentDownAt = null;
            await PersistDocumentAsync(plan, document, cancellationToken);
        }
        else if (onTarget && state.WentDownAt != null && state.BackAt == null)
        {
            state.BackAt = Now;
            await PersistDocumentAsync(plan, document, cancellationToken);
        }

        if (installed != null && ElapsedReachable(triggeredAt) >= UniFiOsJudgeDelay)
        {
            if (OsVersionMatches(installed, state.TargetVersion))
            {
                if (!await NetworkRoutedAfterUniFiOsAsync(plan, document, steps, consoleDark, cancellationToken))
                    return false;

                await SettleUniFiOsAsync(plan, document, "updated", cancellationToken);
                _logger.LogInformation(
                    "The console on site {Site} is back on UniFi OS {Version}", _siteSlug, installed);
                return true;
            }

            // A detached SSH install is judged by its own log, not by the console's progress state,
            // which an fwupdate started from the shell does not drive: a failed exit says why, and
            // anything else gets the whole budget, since the reboot that proves it is still ahead.
            if (state.ViaSsh)
            {
                var log = await ReadOsInstallLogAsync(cancellationToken);
                if (log is { ExitCode: > 0 })
                {
                    state.Error = ConsoleStepError(log.Output);
                    await SettleUniFiOsAsync(plan, document, "refused", cancellationToken);
                    _logger.LogWarning(
                        "SSH install of UniFi OS {Version} failed on site {Site}: {Reason}", state.TargetVersion, _siteSlug, state.Error);
                    return true;
                }
                if (ElapsedReachable(triggeredAt) < UniFiOsUpdateBudget)
                    return false;
            }

            if (!UniFiOsUpdateInProgress(info))
            {
                await SettleUniFiOsAsync(plan, document, "unchanged", cancellationToken);
                _logger.LogError(
                    "The console on site {Site} came back on UniFi OS {Installed}, not {Target}, so the update did not take",
                    _siteSlug, installed, state.TargetVersion);
                return true;
            }
        }

        if (ElapsedReachable(triggeredAt) < UniFiOsUpdateBudget)
            return false;

        await SettleUniFiOsAsync(plan, document, installed != null && OsVersionMatches(installed, state.TargetVersion) ? "updated" : "stuck", cancellationToken);
        if (installed == null || !OsVersionMatches(installed, state.TargetVersion))
        {
            await PublishAsync(
                plan.Id,
                RolloutAlerts.DeviceStuckOffline,
                AlertSeverity.Critical,
                $"Console Stuck Updating UniFi OS{_siteSuffix}",
                $"The UniFi OS {ShortVersion(state.TargetVersion) ?? "update"} install has been running for {UniFiOsUpdateBudget.TotalMinutes:0} minutes without finishing.",
                steps.FirstOrDefault(IsGatewayStep)?.DeviceMac,
                steps.FirstOrDefault(IsGatewayStep)?.DeviceName,
                cancellationToken);
        }
        return true;
    }

    /// <summary>
    /// Installed "5.1.28" against catalog "v5.1.28+baa7152": numeric parts only, because the
    /// hardware block never reports the build hash.
    /// </summary>
    internal static bool OsVersionMatches(string? installed, string? target)
    {
        if (string.IsNullOrWhiteSpace(installed) || string.IsNullOrWhiteSpace(target))
            return false;
        var t = target.Trim().TrimStart('v', 'V');
        var plus = t.IndexOf('+');
        if (plus >= 0) t = t[..plus];
        return string.Equals(installed.Trim().TrimStart('v', 'V'), t, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether the console reports the OS update still working. Only the known busy states count
    /// as busy - an unrecognized state is judged by version rather than waited on, so a vendor
    /// string we have never seen cannot hang the step until the budget's false alarm.
    /// </summary>
    private static bool UniFiOsUpdateInProgress(UniFiConsoleSystemInfo info)
    {
        return IsBusy(info.Firmware?.Progress?.State) || IsBusy(info.Firmware?.Update?.State);

        static bool IsBusy(string? state) =>
            state != null && BusyOsStates.Any(b => state.Contains(b, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly string[] BusyOsStates = ["download", "install", "progress", "updating", "applying", "started"];

    private async Task<bool> StartUniFiOsUpdateAsync(
        FirmwareRolloutPlan plan, RolloutPlanDocument document, CancellationToken cancellationToken)
    {
        // Belt and braces on the scope rule: BeginAsync clears the flag on a self-hosted console,
        // and this refuses again at the only moment it would actually command one.
        var console = await _commands.GetConsoleSystemInfoAsync(cancellationToken);
        if (console?.IsStandaloneConsole == true)
        {
            _logger.LogWarning(
                "Refusing the UniFi OS update on site {Site}: the console is a self-hosted UniFi OS Server", _siteSlug);
            await SettleUniFiOsAsync(plan, document, "refused", cancellationToken);
            return true;
        }

        // The channel decides which build is on offer, so it goes on before the offer is read.
        var channelInForce = await ApplyUniFiOsChannelAsync(plan, document, console, cancellationToken);

        var pending = await _commands.GetPendingUniFiOsUpdateAsync(cancellationToken);
        var installedOs = (await _commands.GetConsoleSystemInfoAsync(cancellationToken))?.InstalledOsVersion;

        // A console that refused the channel switch offers whichever build its own channel
        // carries. Only the build the plan captured may go through the API then; anything else
        // is another channel's release, and installing it would put the console on a track
        // nobody chose. Version match, not "newer": a beta on offer is newer than the planned RC.
        var offerIsPlanned = channelInForce
            || NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.SameBuild(pending?.Version, document.UniFiOsUpdate.TargetVersion);
        if (pending?.Version != null && !offerIsPlanned && !document.UniFiOsUpdate.Pinned)
        {
            _logger.LogError(
                "Declining the UniFi OS update on site {Site}: the console would not take the planned channel and offers {Offered}, not the planned {Planned}",
                _siteSlug, pending.Version, document.UniFiOsUpdate.TargetVersion ?? "build");
            await PublishAsync(
                plan.Id,
                RolloutAlerts.UniFiOsUpdateRefused,
                AlertSeverity.Warning,
                $"UniFi OS Update Declined{_siteSuffix}",
                $"The Console would not switch to the planned UniFi OS channel and is offering {ShortVersion(pending.Version) ?? pending.Version} instead of the planned {ShortVersion(document.UniFiOsUpdate.TargetVersion) ?? "build"}. It was not installed.",
                document.ConsoleMac, document.ConsoleName, cancellationToken);
        }

        var apiPathAvailable = pending?.Version != null
            && offerIsPlanned
            && !string.IsNullOrWhiteSpace(installedOs)
            && NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(pending.Version, installedOs);

        // Capture the gateway's pre-update stats for the report.
        if (!string.IsNullOrWhiteSpace(document.ConsoleMac) && document.UniFiOsUpdate.PreStatsJson == null)
        {
            var settings = await _repositories.UseAsync((r, c) => r.GetSettingsAsync(c), cancellationToken);
            var preWindow = ResourceWindowFor(settings);
            document.UniFiOsUpdate.PreStatsJson = JsonSerializer.Serialize(
                await _litmus.CaptureStatsAsync(document.ConsoleMac, Now - preWindow, Now, cancellationToken));
        }

        // A build chosen by hand installs by URL, since the API installs the console's newest. When
        // the console's newest IS the chosen build, the API is the fallback for a failed SSH start.
        if (document.UniFiOsUpdate.Pinned)
        {
            var pinnedNewer = NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(
                document.UniFiOsUpdate.TargetVersion, installedOs);
            if (pinnedNewer && !string.IsNullOrWhiteSpace(document.UniFiOsUpdate.Url)
                && await TrySshUniFiOsUpdateAsync(plan, document, cancellationToken))
                return false;

            var consoleOffersPin = apiPathAvailable && pending?.Version != null
                && NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.SameBuild(pending.Version, document.UniFiOsUpdate.TargetVersion);
            if (pinnedNewer && consoleOffersPin && await _commands.TriggerUniFiOsUpdateAsync(cancellationToken))
            {
                document.UniFiOsUpdate.Error = null;
                document.UniFiOsUpdate.Triggered = true;
                document.UniFiOsUpdate.TriggeredAt = Now;
                await PersistDocumentAsync(plan, document, cancellationToken);
                _logger.LogInformation(
                    "Installing the chosen UniFi OS {Version} through the console on site {Site}, which offers that build itself; expect it to go dark",
                    pending!.Version, _siteSlug);
                return false;
            }

            await SettleUniFiOsAsync(plan, document, pinnedNewer ? "refused" : "nothing-to-update", cancellationToken);
            return true;
        }

        // A plan adopted from the shared catalog targets a build newer than the console's own offer.
        // Taking the API path here would install the older build, so the URL goes first.
        var sshTried = false;
        if (apiPathAvailable
            && !string.IsNullOrWhiteSpace(document.UniFiOsUpdate.Url)
            && NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(document.UniFiOsUpdate.TargetVersion, pending!.Version))
        {
            if (await TrySshUniFiOsUpdateAsync(plan, document, cancellationToken)) return false;
            sshTried = true;
        }

        if (apiPathAvailable)
        {
            document.UniFiOsUpdate.TargetVersion = pending!.Version;

            if (await _commands.TriggerUniFiOsUpdateAsync(cancellationToken))
            {
                document.UniFiOsUpdate.Triggered = true;
                document.UniFiOsUpdate.TriggeredAt = Now;
                await PersistDocumentAsync(plan, document, cancellationToken);
                _logger.LogInformation(
                    "Installing UniFi OS {Version} on the console for site {Site}; expect it to go dark",
                    pending.Version, _siteSlug);
                return false;
            }

            _logger.LogWarning("API trigger refused the UniFi OS update on site {Site}", _siteSlug);
        }
        else
        {
            _logger.LogInformation(
                "The console on site {Site} does not see a UniFi OS update (installed {Installed}, pending {Pending}); "
                + "checking the SSH fallback",
                _siteSlug, installedOs ?? "unknown", pending?.Version ?? "none");
        }

        // The console may not see the build because the channel switch failed, or because the
        // build came from another site's console; the plan captured its URL either way.
        var plannedOs = document.UniFiOsUpdate.TargetVersion;
        if (!sshTried
            && !string.IsNullOrWhiteSpace(document.UniFiOsUpdate.Url)
            && !string.IsNullOrWhiteSpace(plannedOs)
            && !string.IsNullOrWhiteSpace(installedOs)
            && NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(plannedOs, installedOs))
        {
            if (await TrySshUniFiOsUpdateAsync(plan, document, cancellationToken)) return false;
        }

        var outcome = apiPathAvailable || (pending?.Version != null && !offerIsPlanned) ? "refused" : "nothing-to-update";
        await SettleUniFiOsAsync(plan, document, outcome, cancellationToken);
        return true;
    }

    /// <summary>Installs the plan's UniFi OS image by URL over SSH. True when the gateway accepted it.</summary>
    private async Task<bool> TrySshUniFiOsUpdateAsync(
        FirmwareRolloutPlan plan, RolloutPlanDocument document, CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Installing UniFi OS {Version} over SSH on site {Site} ({Url})",
            document.UniFiOsUpdate.TargetVersion, _siteSlug, document.UniFiOsUpdate.Url);

        document.UniFiOsUpdate.SendingAt = Now;
        await PersistDocumentAsync(plan, document, cancellationToken);

        var attemptId = Guid.NewGuid().ToString("N")[..12];
        FirmwareCommandResult ssh;
        try
        {
            ssh = await _commands.TriggerSshUniFiOsUpdateAsync(document.UniFiOsUpdate.Url!, attemptId, cancellationToken);
        }
        finally
        {
            document.UniFiOsUpdate.SendingAt = null;
        }

        // A failed call is not a failed start: the session can drop (an agent tunnel reset) after
        // the gateway took the command. The install log's start line is the gateway's own answer.
        var accepted = ssh.IsOk || await SshUniFiOsStartLoggedAsync(attemptId, cancellationToken);
        if (accepted)
        {
            document.UniFiOsUpdate.Triggered = true;
            document.UniFiOsUpdate.ViaSsh = true;
            document.UniFiOsUpdate.TriggeredAt = Now;
            NoteSshSkipsUniFiBackup(document);
            await PersistDocumentAsync(plan, document, cancellationToken);
            _logger.LogInformation(
                ssh.IsOk
                    ? "SSH UniFi OS update started on site {Site}; expect it to go dark"
                    : "The SSH session for the UniFi OS update on site {Site} dropped, but the gateway logged the start; the command took",
                _siteSlug);
            return true;
        }

        document.UniFiOsUpdate.Error = ConsoleStepError(ssh.Message);
        await PersistDocumentAsync(plan, document, cancellationToken);
        _logger.LogWarning("SSH UniFi OS update failed on site {Site}: {Reason}", _siteSlug, ssh.Message);
        return false;
    }

    /// <summary>
    /// Whether the gateway's install log names this attempt, re-read for up to
    /// <see cref="SshDropSettleWindow"/>: the read goes over the same SSH route that just dropped.
    /// </summary>
    private async Task<bool> SshUniFiOsStartLoggedAsync(string attemptId, CancellationToken cancellationToken)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var log = await _commands.ReadSshUniFiOsInstallLogAsync(cancellationToken);
            if (string.Equals(log?.AttemptId, attemptId, StringComparison.Ordinal))
                return true;

            if (waited.Elapsed >= SshDropSettleWindow)
                return false;
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
        }
    }

    private DateTime _lastOsInstallLogRead = DateTime.MinValue;

    /// <summary>
    /// How a detached UniFi OS install stands, read at most once a minute while the console still
    /// answers on its old version. Null when the log cannot be read, or was read too recently.
    /// </summary>
    private async Task<UniFiOsInstallLog?> ReadOsInstallLogAsync(CancellationToken cancellationToken)
    {
        if (Now - _lastOsInstallLogRead < InstallLogReadInterval) return null;
        _lastOsInstallLogRead = Now;
        return await _commands.ReadSshUniFiOsInstallLogAsync(cancellationToken);
    }

    private async Task SettleUniFiOsAsync(
        FirmwareRolloutPlan plan, RolloutPlanDocument document, string outcome, CancellationToken cancellationToken)
    {
        document.UniFiOsUpdate.Settled = true;
        document.UniFiOsUpdate.Outcome = outcome;
        await PersistDocumentAsync(plan, document, cancellationToken);
    }

    private DateTime _lastNetworkRouteProbe = DateTime.MinValue;

    /// <summary>
    /// Whether UniFi OS routes to UniFi Network after its own update, recovering over SSH when it
    /// does not. Returns true when there is nothing left to wait for.
    /// <para>
    /// UniFi OS can come back on its new build without registering Network: Network runs, and
    /// /proxy/network serves the login page until something restarts Network. Registration follows
    /// each Network start within a second, so a Network restart comes first and a console reboot
    /// only if that did not take. Each runs once per rollout.
    /// </para>
    /// </summary>
    private async Task<bool> NetworkRoutedAfterUniFiOsAsync(
        FirmwareRolloutPlan plan,
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        bool consoleDark,
        CancellationToken cancellationToken)
    {
        // Devices answered, so the Network API did. Without gateway SSH the route cannot be read,
        // and the step settles as it did before this check existed.
        if (!consoleDark || !await _commands.HasGatewaySshAsync(cancellationToken))
            return true;

        if (Now - _lastNetworkRouteProbe < NetworkRouteProbeInterval)
            return false;
        _lastNetworkRouteProbe = Now;

        var state = document.UniFiOsUpdate;
        var route = await _commands.ProbeNetworkRouteAsync(cancellationToken);
        if (route == NetworkRouteState.Routed)
            return true;

        if (route == NetworkRouteState.Unrouted)
        {
            if (state.NetworkUnroutedSince == null)
            {
                state.NetworkUnroutedSince = Now;
                await PersistDocumentAsync(plan, document, cancellationToken);
                _logger.LogWarning(
                    "UniFi Network is running on site {Site} but UniFi OS is not routing to it", _siteSlug);
            }

            if (ElapsedReachable(state.NetworkUnroutedSince.Value) < NetworkUnroutedHold)
                return false;

            return await RecoverNetworkRouteAsync(plan, document, steps, cancellationToken);
        }

        // Still starting, or SSH did not answer. Neither is the failure this looks for, so the hold
        // starts over and only the wait is bounded.
        if (state.NetworkUnroutedSince != null)
        {
            state.NetworkUnroutedSince = null;
            await PersistDocumentAsync(plan, document, cancellationToken);
        }

        var since = state.ConsoleRebootedAt ?? state.NetworkRestartedAt ?? state.BackAt ?? state.TriggeredAt ?? Now;
        if (ElapsedReachable(since) < NetworkStartBudget)
            return false;

        _logger.LogWarning(
            "UniFi Network on site {Site} did not come up within {Minutes:0} minutes of UniFi OS; settling the UniFi OS step",
            _siteSlug, NetworkStartBudget.TotalMinutes);

        // Before any recovery ran this is the step's old behavior; after one, nothing else will say it.
        if (state.NetworkRestartedAt != null)
            await PublishNetworkUnreachableAsync(plan, document, steps, cancellationToken);
        return true;
    }

    /// <summary>
    /// The next recovery action for an unrouted Network: restart it, then reboot the console, then
    /// say so. Each action is stamped before it is sent, so a restarted server never repeats it.
    /// </summary>
    private async Task<bool> RecoverNetworkRouteAsync(
        FirmwareRolloutPlan plan,
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        CancellationToken cancellationToken)
    {
        var state = document.UniFiOsUpdate;
        state.NetworkUnroutedSince = null;

        if (state.NetworkRestartedAt == null || state.ConsoleRebootedAt == null)
        {
            var restart = state.NetworkRestartedAt == null;
            if (restart) state.NetworkRestartedAt = Now;
            else state.ConsoleRebootedAt = Now;
            await PersistDocumentAsync(plan, document, cancellationToken);

            var result = restart
                ? await _commands.RestartNetworkApplicationAsync(cancellationToken)
                : await _commands.RebootConsoleAsync(cancellationToken);
            _logger.LogWarning(
                "UniFi OS on site {Site} has not routed to UniFi Network for {Minutes:0} minutes; {Action}: {Result}",
                _siteSlug, NetworkUnroutedHold.TotalMinutes, restart ? "restarted UniFi Network" : "rebooted the console",
                result.IsOk ? "accepted" : result.Message);
            RolloutAudit.LogSystem(_audit, NetworkOptimizer.Storage.Models.Identity.AuditActions.FirmwareRolloutNetworkRecovery, _siteSlug, plan.Id, new
            {
                action = restart ? "restart_network" : "reboot_console",
                reason = "UniFi OS was not routing to UniFi Network after the UniFi OS update",
                accepted = result.IsOk,
                error = result.IsOk ? null : result.Message,
            });
            return false;
        }

        await PublishNetworkUnreachableAsync(plan, document, steps, cancellationToken);
        return true;
    }

    /// <summary>
    /// The Critical for a UniFi Network still unreachable after recovery. Names only the actions
    /// that ran, and says "tried" because an SSH command can fail without the step knowing why.
    /// </summary>
    private async Task PublishNetworkUnreachableAsync(
        FirmwareRolloutPlan plan,
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        CancellationToken cancellationToken)
    {
        var state = document.UniFiOsUpdate;
        var tried = state.ConsoleRebootedAt != null
            ? "restarting UniFi Network, then rebooting the Console"
            : "restarting UniFi Network";
        state.Error = $"UniFi Network was unreachable after UniFi OS updated. Network Optimizer tried {tried}.";
        await PersistDocumentAsync(plan, document, cancellationToken);
        await PublishAsync(
            plan.Id,
            RolloutAlerts.DeviceStuckOffline,
            AlertSeverity.Critical,
            $"UniFi Network Unreachable After UniFi OS Update{_siteSuffix}",
            $"The Console is on UniFi OS {ShortVersion(state.TargetVersion) ?? "its new build"}, but UniFi Network is unreachable. Network Optimizer tried {tried}. UniFi Network is still unreachable.",
            steps.FirstOrDefault(IsGatewayStep)?.DeviceMac,
            steps.FirstOrDefault(IsGatewayStep)?.DeviceName,
            cancellationToken);
    }

    private async Task ProgressStepAsync(
        FirmwareRolloutPlan plan,
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        FirmwareRolloutStep step,
        RolloutDeviceObservation? observation,
        bool consoleDark,
        CancellationToken cancellationToken)
    {
        switch (step.State)
        {
            case FirmwareRolloutStepState.Commanded:
                await ProgressCommandedAsync(document, steps, step, observation, consoleDark, cancellationToken);
                break;

            case FirmwareRolloutStepState.Down:
                await ProgressDownAsync(document, steps, step, observation, cancellationToken);
                break;

            case FirmwareRolloutStepState.BackOnline:
                step.State = FirmwareRolloutStepState.CoolDown;
                await PersistStepAsync(step, cancellationToken);
                break;

            case FirmwareRolloutStepState.CoolDown:
                await ProgressCoolDownAsync(document, steps, step, observation, cancellationToken);
                break;
        }
    }

    private async Task ProgressCommandedAsync(
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        FirmwareRolloutStep step,
        RolloutDeviceObservation? observation,
        bool consoleDark,
        CancellationToken cancellationToken)
    {
        if (observation == null)
        {
            // A console that answers nothing at all is expected while a gateway reboots - its own
            // upgrade takes the console with it - so that one step reads the silence as Down. For
            // every other device the silence is no information, and no information moves nothing.
            if (consoleDark && IsGatewayStep(step))
                await MarkDownAsync(step, cancellationToken);
            return;
        }

        var status = UniFiDeviceStateMap.ToStatus(observation.State);
        if (status.Kind is DeviceStatusKind.Transitional or DeviceStatusKind.Offline
            || LostItsMesh(document, step, observation))
        {
            await MarkDownAsync(step, cancellationToken);
            return;
        }

        // A short cycle can fall entirely between two passes. Accept it only on the evidence that
        // matters: the reported version is now the target, and it was not the target before.
        if (VersionsMatch(observation.Firmware, step.ToVersion) && !VersionsMatch(step.FromVersion, step.ToVersion))
        {
            step.WentDownAt ??= step.CommandedAt;
            await MarkBackOnlineAsync(document, steps, step, observation, cancellationToken);
            return;
        }

        // A dropped SSH install not yet confirmed: the checks above confirm it; past the hold, the Console gets the link.
        if (_sshUnconfirmedAt.TryGetValue(step.Id, out var droppedAt))
        {
            if (ElapsedObserved(droppedAt) < SshDropHold) return;
            _sshUnconfirmedAt.TryRemove(step.Id, out _);
            await CommandAfterUnconfirmedSshAsync(document, steps, step, cancellationToken);
            return;
        }

        var commandedAt = step.CommandedAt ?? Now;
        if (_escalatedAt.TryGetValue(step.Id, out var escalatedAt))
        {
            if (ElapsedObserved(escalatedAt) >= CommandGraceWindow)
            {
                await FailStepAsync(document, steps, step,
                    "The device never started the upgrade, over the Console or over SSH.", cancellationToken);
            }
            return;
        }

        if (ElapsedObserved(commandedAt) < CommandGraceWindow)
            return;

        await EscalateToSshAsync(document, steps, step, observation, cancellationToken);
    }

    private async Task EscalateToSshAsync(
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        FirmwareRolloutStep step,
        RolloutDeviceObservation observation,
        CancellationToken cancellationToken)
    {
        var url = await StepImageUrlAsync(document, step, cancellationToken);
        if (url == null)
        {
            await FailStepAsync(document, steps, step,
                "The upgrade command was accepted but nothing happened, and the Console lists no image URL to retry over SSH.",
                cancellationToken);
            return;
        }

        if (string.IsNullOrWhiteSpace(observation.IpAddress))
        {
            await FailStepAsync(document, steps, step,
                "The upgrade command was accepted but nothing happened, and the device has no address to reach over SSH.",
                cancellationToken);
            return;
        }

        _logger.LogWarning(
            "{Device} on site {Site} did not act on its upgrade command; retrying over SSH",
            step.DeviceName, _siteSlug);

        // A session the device closed is judged by the watch: it fails there after the grace window if nothing happens.
        var (result, _) = await SshUpgradeDeferringDropAsync(step, observation.IpAddress, url, cancellationToken);
        if (!result.IsOk)
        {
            await FailStepAsync(document, steps, step,
                $"The upgrade did not start and the SSH retry failed: {result.Message}", cancellationToken);
            return;
        }

        _escalatedAt[step.Id] = Now;
    }

    /// <summary>
    /// One SSH retry for a device that cycled and came back on its prior firmware, instead of
    /// failing the step on the first wrong-version return. The escalation stamp makes it once per
    /// step, and the step re-enters the normal watch as a fresh cycle from its new command time.
    /// </summary>
    private async Task RetryPriorVersionOverSshAsync(
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        FirmwareRolloutStep step,
        RolloutDeviceObservation observation,
        CancellationToken cancellationToken)
    {
        var cameBack = $"The device cycled but came back on {ShortVersion(observation.Firmware) ?? "an unknown version"}, not {ShortVersion(step.ToVersion)}";

        var url = await StepImageUrlAsync(document, step, cancellationToken);
        if (url == null)
        {
            await FailStepAsync(document, steps, step,
                $"{cameBack}, and the Console lists no image URL to retry over SSH.", cancellationToken);
            return;
        }

        if (string.IsNullOrWhiteSpace(observation.IpAddress))
        {
            await FailStepAsync(document, steps, step,
                $"{cameBack}, and the device has no address to reach over SSH.", cancellationToken);
            return;
        }

        _logger.LogWarning(
            "{Device} on site {Site} came back on {Version}, not {Target}; retrying the upgrade over SSH",
            step.DeviceName, _siteSlug, observation.Firmware, step.ToVersion);

        // A second flash is still a flash, so the AP Agent hold applies to the retry too.
        await HoldApAgentAsync(step, cancellationToken);

        var (result, _) = await SshUpgradeDeferringDropAsync(step, observation.IpAddress, url, cancellationToken);
        if (!result.IsOk)
        {
            await FailStepAsync(document, steps, step,
                $"{cameBack}, and the SSH retry failed: {result.Message}", cancellationToken);
            return;
        }

        // The retry is judged on its own terms: command time reset, the first cycle's downtime
        // bookkeeping cleared - the same reset a rollback gives its step.
        step.State = FirmwareRolloutStepState.Commanded;
        step.CommandedAt = Now;
        step.WentDownAt = null;
        step.BackAt = null;
        step.DowntimeSeconds = null;
        await PersistStepAsync(step, cancellationToken);
        _escalatedAt[step.Id] = Now;
    }

    private async Task ProgressDownAsync(
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        FirmwareRolloutStep step,
        RolloutDeviceObservation? observation,
        CancellationToken cancellationToken)
    {
        if (observation != null && UniFiDeviceStateMap.ToStatus(observation.State).Kind == DeviceStatusKind.Online)
        {
            await MarkBackOnlineAsync(document, steps, step, observation, cancellationToken);
            return;
        }

        var wentDownAt = step.WentDownAt ?? step.CommandedAt ?? Now;
        var budget = TimeSpan.FromSeconds(OfflineBudgetSecondsFor(document, step));
        // A quiet console is this device's own doing when the device IS the console, so that time
        // counts against it; a gateway that never comes back must still reach Critical rather than
        // hiding behind a visibility warning. Vantage blindness is never charged to any device.
        var elapsed = IsGatewayStep(step) ? ElapsedReachable(wentDownAt) : ElapsedObserved(wentDownAt);
        if (elapsed < budget)
            return;

        // The console has not called it back, but a recorded boot may already say it upgraded - a
        // device that comes up close to the deadline would otherwise fail and drop its whole model.
        if (await SettledByRecordedBootAsync(document, steps, step, wentDownAt, cancellationToken))
            return;

        await FailStepAsync(document, steps, step,
            $"The device has been offline for over {budget.TotalMinutes:0} minutes and has not come back.",
            cancellationToken);

        await PublishAsync(
            step.PlanId,
            RolloutAlerts.DeviceStuckOffline,
            AlertSeverity.Critical,
            $"Device Stuck Offline After Upgrade: {step.DeviceName}{_siteSuffix}",
            $"{step.DeviceName} ({step.Model}) went down for its firmware upgrade and has not returned within {budget.TotalMinutes:0} minutes. Remaining {step.Model} devices have been dropped from the rollout.",
            step.DeviceMac,
            step.DeviceName,
            cancellationToken);
    }

    /// <summary>
    /// Settles a step from a recorded boot when the device came up on its target version but the
    /// console never reported it Online. Returns true when the step was settled.
    /// </summary>
    private async Task<bool> SettledByRecordedBootAsync(
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        FirmwareRolloutStep step,
        DateTime wentDownAt,
        CancellationToken cancellationToken)
    {
        if (_rebootWitness == null || string.IsNullOrWhiteSpace(step.ToVersion)) return false;

        var booted = await _rebootWitness.FirstBootSinceAsync(step.DeviceMac, wentDownAt, cancellationToken);
        if (booted == null || !VersionsMatch(booted.FirmwareVersion, step.ToVersion)) return false;

        _logger.LogInformation(
            "{Device} on site {Site} was recorded booting {Version} at {BootedAt} while offline; settling the step instead of failing it",
            step.DeviceName, _siteSlug, booted.FirmwareVersion, booted.BootedAt);

        // The version already matched, so MarkBackOnlineAsync cannot take its mismatch branch and
        // the observation only has to carry what that check reads.
        var observed = new RolloutDeviceObservation
        {
            Mac = step.DeviceMac,
            Name = step.DeviceName,
            Model = step.Model,
            Firmware = booted.FirmwareVersion
        };
        await MarkBackOnlineAsync(document, steps, step, observed, cancellationToken, booted.BootedAt);
        return true;
    }

    private async Task ProgressCoolDownAsync(
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        FirmwareRolloutStep step,
        RolloutDeviceObservation? observation,
        CancellationToken cancellationToken)
    {
        var backAt = step.BackAt ?? Now;
        var cooldown = IsGatewayStep(step) ? GatewayCoolDown : CoolDown;
        if (ElapsedObserved(backAt) < cooldown)
            return;

        var preStats = ParseStats(step.PreStatsJson);
        var windowFrom = backAt + ShortLitmusSettle;

        // A released device is still being checked when the waves after it start, and one of them
        // may hold its uplink. Its reboot says nothing about this device's build, so the check waits
        // for every device above it to come back, then judges only the time after.
        if (ReleasesEarly(document, step))
        {
            var above = UpstreamStepsCommandedSince(document, steps, step, backAt);
            if (above.Any(s => s.BackAt == null && !IsSettled(s)))
                return;
            if (above.Where(s => s.BackAt != null).Select(s => s.BackAt!.Value).DefaultIfEmpty().Max() is var lastBack
                && lastBack != default)
            {
                if (ElapsedObserved(lastBack) < cooldown)
                    return;
                windowFrom = lastBack + ShortLitmusSettle;
            }
        }

        var verdict = await _litmus.RunShortLitmusAsync(
            step.DeviceMac, preStats, windowFrom, Now, cancellationToken);

        // Silence we did not watch is not evidence. Telemetry stops for reasons that have nothing
        // to do with this device - another device's reboot cutting the path, a dropped tunnel, the
        // console restarting - and failing it here can roll back a healthy device for someone
        // else's outage. Wait out one more cool-down for the site to come back, then judge on
        // whatever we have: a device that is genuinely gone still fails, just later. A mesh device
        // that came back under a different parent gets the same allowance: re-meshing drops its
        // reporting for a while without saying anything about the build.
        if (verdict is { Passed: false, Silence: true }
            && (WasBlindDuring(windowFrom, Now) || ReMeshed(document, step, observation))
            && ElapsedObserved(backAt) < cooldown + cooldown)
        {
            return;
        }

        // A released device is judged while later waves run, and one of them may hold its uplink.
        // A failing reading taken while the site was moving gets the same one extra cool-down.
        if (!verdict.Passed
            && ReleasesEarly(document, step)
            && steps.Any(s => s.Id != step.Id && s.CommandedAt >= backAt)
            && ElapsedObserved(backAt) < cooldown + cooldown)
        {
            return;
        }

        if (!verdict.Passed)
        {
            await FailStepAsync(
                document, steps, step, verdict.Reason ?? "The post-upgrade check failed.",
                cancellationToken, healthCheckFailed: true);
            return;
        }

        step.State = FirmwareRolloutStepState.LitmusPassed;
        await PersistStepAsync(step, cancellationToken);
        _logger.LogInformation(
            "{Device} on site {Site} passed its post-upgrade checks on {Version}",
            step.DeviceName, _siteSlug, step.ToVersion);
    }

    private async Task MarkDownAsync(FirmwareRolloutStep step, CancellationToken cancellationToken)
    {
        step.State = FirmwareRolloutStepState.Down;
        step.WentDownAt ??= Now;
        _sshUnconfirmedAt.TryRemove(step.Id, out _);
        await PersistStepAsync(step, cancellationToken);
    }

    private async Task MarkBackOnlineAsync(
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        FirmwareRolloutStep step,
        RolloutDeviceObservation observation,
        CancellationToken cancellationToken,
        DateTime? backAt = null)
    {
        _sshUnconfirmedAt.TryRemove(step.Id, out _);
        // backAt is supplied when a recorded boot, not a console observation, is the evidence: the
        // device was back before we noticed, and charging it the difference would teach the timing
        // store a downtime it never had.
        step.BackAt = backAt ?? Now;
        if (step.WentDownAt is DateTime down)
            step.DowntimeSeconds = (int)Math.Max(0, (step.BackAt.Value - down).TotalSeconds);

        // rc:ok and a full offline/online cycle both lie. The reported version is the only proof.
        if (!string.IsNullOrWhiteSpace(step.ToVersion) && !VersionsMatch(observation.Firmware, step.ToVersion))
        {
            _logger.LogError(
                "{Device} on site {Site} rebooted but is still on {Version}, not {Target}",
                step.DeviceName, _siteSlug, observation.Firmware, step.ToVersion);

            // One SSH retry first: some devices burn a reboot cycle without installing the
            // console-delivered image. Spent is spent - and a rollback's stamp must hold, since
            // its catalog URL carries the NEW build and retrying with it would undo the rollback.
            if (!_escalatedAt.ContainsKey(step.Id))
            {
                await RetryPriorVersionOverSshAsync(document, steps, step, observation, cancellationToken);
                return;
            }

            // Through FailStepAsync, not inline: a device that came back on the old firmware is the
            // clearest evidence the build is bad, so its model must stop here like any other failure.
            await FailStepAsync(
                document, steps, step,
                $"The device cycled but came back on {ShortVersion(observation.Firmware) ?? "an unknown version"}, not {ShortVersion(step.ToVersion)}.",
                cancellationToken);
            return;
        }

        step.State = FirmwareRolloutStepState.BackOnline;
        await PersistStepAsync(step, cancellationToken);

        // Only a verified upgrade feeds the timing store: a cycle that changed nothing is not a
        // measurement of how long this model takes to upgrade.
        if (step.DowntimeSeconds is int seconds && seconds > 0 && !string.IsNullOrWhiteSpace(step.Model))
        {
            await _repositories.UseAsync(
                (r, c) => r.RecordModelTimingAsync(step.Model, seconds, c), cancellationToken);
        }
    }

    private async Task FailStepAsync(
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        FirmwareRolloutStep step,
        string error,
        CancellationToken cancellationToken,
        bool healthCheckFailed = false)
    {
        // A device that failed only the post-upgrade check is on its target build: it did not fail
        // to upgrade, so it is flagged. Its model still stops here.
        step.State = healthCheckFailed ? FirmwareRolloutStepState.CheckFlagged : FirmwareRolloutStepState.Failed;
        step.Error = error;
        await PersistStepAsync(step, cancellationToken);
        if (healthCheckFailed)
            _logger.LogWarning("{Device} on site {Site} upgraded but failed its post-upgrade check: {Error}", step.DeviceName, _siteSlug, error);
        else
            _logger.LogError("{Device} on site {Site} failed its upgrade: {Error}", step.DeviceName, _siteSlug, error);

        await AbortSkuAsync(document, steps, step, error, cancellationToken, healthCheckFailed);
    }

    /// <summary>
    /// Drops every device of a failed device's SKU that has not started. A failure that reproduces
    /// is a firmware problem with that model, and the rest of the fleet keeps rolling regardless.
    /// </summary>
    private async Task AbortSkuAsync(
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        FirmwareRolloutStep failed,
        string reason,
        CancellationToken cancellationToken,
        bool healthCheckFailed = false)
    {
        if (string.IsNullOrWhiteSpace(failed.Model)) return;

        var peers = steps
            .Where(s => s.Id != failed.Id
                && string.Equals(s.Model, failed.Model, StringComparison.OrdinalIgnoreCase)
                && s.State is FirmwareRolloutStepState.Pending or FirmwareRolloutStepState.Held)
            .ToList();

        foreach (var peer in peers)
        {
            peer.State = FirmwareRolloutStepState.AbortedSku;
            peer.Error = $"Dropped after {failed.DeviceName} failed: {reason}";
            await PersistStepAsync(peer, cancellationToken);
        }

        if (!_skuAbortsPublished.Add(failed.Model))
            return;

        var model = ResolvedModel(failed);
        var version = ShortVersion(failed.ToVersion) ?? "the target version";

        // A model with only one device in the plan has no canary - the label describes a device
        // that goes first so the others can follow, and there are no others.
        var hasSiblings = steps.Count(s =>
            string.Equals(s.Model, failed.Model, StringComparison.OrdinalIgnoreCase)) > 1;
        var canary = hasSiblings && IsCanary(document, failed.DeviceMac) ? ", the canary for this model" : "";

        // Only when peers were actually dropped: with none, the sentence reports a consequence
        // that did not happen.
        var dropped = peers.Count > 0
            ? $" {peers.Count} remaining {model} device{(peers.Count == 1 ? " was" : "s were")} dropped;"
            + " other models keep rolling."
            : " Other models keep rolling.";

        var opening = healthCheckFailed
            ? $"{failed.DeviceName} ({model}{canary}) upgraded to {version} but failed its post-upgrade check."
            : $"{failed.DeviceName} ({model}{canary}) did not successfully upgrade to {version}.";

        await PublishAsync(
            failed.PlanId,
            healthCheckFailed ? RolloutAlerts.PostUpgradeCheckFailed : RolloutAlerts.SkuAborted,
            healthCheckFailed ? AlertSeverity.Info : AlertSeverity.Warning,
            healthCheckFailed
                ? $"Firmware Rollout: {model} Failed Its Post-Upgrade Check{_siteSuffix}"
                : $"Firmware Rollout: {model} Failed{_siteSuffix}",
            $"{opening} {reason}{dropped}",
            failed.DeviceMac,
            failed.DeviceName,
            cancellationToken);
    }

    /// <summary>
    /// The device's product name, resolved the same way the report resolves it. The SKU the
    /// console reports is a key, never a label.
    /// </summary>
    private static string ResolvedModel(FirmwareRolloutStep step) =>
        NetworkOptimizer.UniFi.UniFiProductDatabase.GetBestProductName(step.Model, null);

    /// <summary>
    /// Releases a model's held peers once its canary is through, which is the whole point of the
    /// hold: one device of each model proves the build before the rest follow it. A canary found
    /// already running the target at its turn proves it as well as a pass does.
    /// </summary>
    private async Task PropagateCanaryOutcomesAsync(
        RolloutPlanDocument document, List<FirmwareRolloutStep> steps, CancellationToken cancellationToken)
    {
        var held = steps.Where(s => s.State == FirmwareRolloutStepState.Held).ToList();
        if (held.Count == 0) return;

        var familyOf = FamilyLookup(document);
        foreach (var group in held.GroupBy(familyOf, StringComparer.OrdinalIgnoreCase))
        {
            var canaries = steps
                .Where(s => string.Equals(familyOf(s), group.Key, StringComparison.OrdinalIgnoreCase)
                    && IsCanary(document, s.DeviceMac))
                .ToList();
            if (canaries.Count == 0) continue;

            if (canaries.Any(c => c.State is FirmwareRolloutStepState.LitmusPassed or FirmwareRolloutStepState.RegressionFlagged
                || IsAlreadyOnTarget(c)))
            {
                foreach (var step in group)
                {
                    step.State = FirmwareRolloutStepState.Pending;
                    await PersistStepAsync(step, cancellationToken);
                }

                _logger.LogInformation(
                    "The {Model} canary passed on site {Site}; releasing {Count} held device(s)",
                    group.Key, _siteSlug, group.Count());
            }
        }
    }

    private static bool IsAlreadyOnTarget(FirmwareRolloutStep step) =>
        step.State == FirmwareRolloutStepState.SkippedExcluded && step.Error == RolloutSkipReasons.AlreadyOnTarget;

    private async Task RunDueResourceComparisonsAsync(List<FirmwareRolloutStep> steps,
        FirmwareRolloutPlan? plan, RolloutPlanDocument? document, CancellationToken cancellationToken)
    {
        var settings = await _repositories.UseAsync((r, c) => r.GetSettingsAsync(c), cancellationToken);
        var window = ResourceWindowFor(settings);

        // Flagged devices are on their new build too, so they get the same soak comparison.
        var due = steps.Where(s =>
            s.State is FirmwareRolloutStepState.LitmusPassed or FirmwareRolloutStepState.CheckFlagged
            && s.PostStatsJson == null
            && s.BackAt is DateTime back
            && Now >= back + CoolDownFor(s) + window);

        foreach (var step in due.ToList())
        {
            var from = step.BackAt!.Value + CoolDownFor(step);
            var post = await _litmus.CaptureStatsAsync(step.DeviceMac, from, from + window, cancellationToken);
            step.PostStatsJson = JsonSerializer.Serialize(post);

            var comparison = LitmusThresholds.Compare(ParseStats(step.PreStatsJson), post);
            if (comparison.Verdict == ResourceComparisonVerdict.Regression && step.State == FirmwareRolloutStepState.LitmusPassed)
                step.State = FirmwareRolloutStepState.RegressionFlagged;

            await PersistStepAsync(step, cancellationToken);

            if (comparison.Verdict == ResourceComparisonVerdict.Regression)
            {
                await PublishAsync(
                    step.PlanId,
                    RolloutAlerts.ResourceRegression,
                    AlertSeverity.Warning,
                    $"Heavier After Upgrade: {step.DeviceName}{_siteSuffix}",
                    $"{step.DeviceName} ({step.Model}) went from {ShortVersion(step.FromVersion) ?? "its previous firmware"} to {ShortVersion(step.ToVersion) ?? "its new firmware"} and is working harder since. {comparison.Detail} Power cycle it first; if that doesn't help, roll back.",
                    step.DeviceMac, step.DeviceName, cancellationToken);
            }
            else if (comparison.Verdict == ResourceComparisonVerdict.Improvement)
            {
                await PublishAsync(
                    step.PlanId,
                    RolloutAlerts.ResourceImprovement,
                    AlertSeverity.Info,
                    $"Lighter After Upgrade: {step.DeviceName}{_siteSuffix}",
                    $"{step.DeviceName} ({step.Model}) went from {ShortVersion(step.FromVersion) ?? "its previous firmware"} to {ShortVersion(step.ToVersion) ?? "its new firmware"} and is working less hard since. {comparison.Detail}",
                    step.DeviceMac, step.DeviceName, cancellationToken);
            }
        }

        if (plan != null && document != null
            && document.UniFiOsUpdate is { Outcome: "updated", PostStatsJson: null }
            && !string.IsNullOrWhiteSpace(document.ConsoleMac)
            && document.UniFiOsUpdate.TriggeredAt is DateTime osTriggered
            && Now >= osTriggered + GatewayCoolDown + window)
        {
            try
            {
                var from = osTriggered + GatewayCoolDown;
                var post = await _litmus.CaptureStatsAsync(document.ConsoleMac, from, from + window, cancellationToken);
                document.UniFiOsUpdate.PostStatsJson = JsonSerializer.Serialize(post);
                await PersistDocumentAsync(plan, document, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not capture post-OS-update stats for site {Site}", _siteSlug);
            }
        }
    }

    /// <summary>
    /// Queues a mesh pair's backhaul re-scan once BOTH halves are through. Re-scanning before the
    /// parent is upgraded would only re-pair to a link that is about to drop again.
    /// </summary>
    private void EnqueueDueMeshRepairs(RolloutPlanDocument document, List<FirmwareRolloutStep> steps)
    {
        foreach (var repair in document.MeshRepairs)
        {
            if (string.IsNullOrEmpty(repair.ChildMac) || _meshRepairsQueued.Contains(repair.ChildMac))
                continue;

            var child = steps.FirstOrDefault(s => s.DeviceMac == repair.ChildMac);
            var parent = repair.ParentMac == null ? null : steps.FirstOrDefault(s => s.DeviceMac == repair.ParentMac);

            var childDone = child == null || IsPassed(child);
            var parentDone = parent == null || IsPassed(parent);
            var waveDone = steps.Where(s => s.Wave <= repair.AfterWave).All(IsSettled);

            if (!((childDone && parentDone) || waveDone))
                continue;

            // A pair whose halves failed has nothing worth re-pairing.
            if (child != null && !IsPassed(child))
            {
                _meshRepairsQueued.Add(repair.ChildMac);
                continue;
            }

            if (_meshRepairs.Enqueue(repair.ChildIp, repair.Iface, repair.ChildName, repair.ChildMac))
            {
                _logger.LogInformation(
                    "Queued a mesh backhaul re-pair for {Ap} on site {Site}", repair.ChildName, _siteSlug);
            }

            _meshRepairsQueued.Add(repair.ChildMac);
        }
    }

    private static bool IsPassed(FirmwareRolloutStep step) => step.State
        is FirmwareRolloutStepState.LitmusPassed or FirmwareRolloutStepState.RegressionFlagged;

    /// <summary>On its target build, whether or not the post-upgrade check objected.</summary>
    private static bool IsUpgraded(FirmwareRolloutStep step) =>
        IsPassed(step) || step.State == FirmwareRolloutStepState.CheckFlagged;

    // --- Waves ---------------------------------------------------------------------------------

    private async Task OpenNextWaveAsync(
        FirmwareRolloutPlan plan,
        RolloutPlanDocument document,
        FirmwareRolloutSettings settings,
        List<FirmwareRolloutStep> steps,
        Dictionary<string, RolloutDeviceObservation> byMac,
        CancellationToken cancellationToken)
    {
        var pending = steps.Where(s => !IsSettled(s)).ToList();
        if (pending.Count == 0)
            return;

        // The lowest wave with anything left to command. Waves already moving are skipped rather
        // than ending the pass, which is what lets an unrelated wave start behind them.
        var startable = pending
            .Where(s => s.State is FirmwareRolloutStepState.Pending or FirmwareRolloutStepState.Held)
            .Select(s => s.Wave)
            .DefaultIfEmpty(-1)
            .Min();
        if (startable < 0)
            return;

        // A device restart from the Dashboard is taking devices down: the wave waits for it, and the
        // restart executor in turn locks out while this rollout runs, so the two never overlap.
        if (_suppression.IsRestartActive(_siteSlug, DateTime.UtcNow))
            return;

        var wave = startable;
        var waveSteps = pending.Where(s => s.Wave == wave).ToList();

        // An offline-at-turn grace must be continuous, so any pass that sees the device back resets
        // it, even one that goes on to hold the wave for another reason.
        foreach (var step in waveSteps)
        {
            if (byMac.TryGetValue(step.DeviceMac, out var seen) && !IsOfflineAtTurn(document, step, seen))
                _offlineAtTurnSince.TryRemove(step.Id, out _);
        }

        // A cool-down is a device settling, not the site holding its breath: it blocks only the
        // waves the planner found a topology relationship with. Waves are still commanded in
        // order - a blocked wave ends the pass rather than letting a later one jump it.
        var mayOverlap = document.Waves.FirstOrDefault(w => w.Number == wave)?.MayOverlapWaves ?? [];
        var inFlightWaves = steps.Where(s => HoldsWaves(document, s)).Select(s => s.Wave).Distinct().ToList();
        if (inFlightWaves.Any(w => w != wave && !mayOverlap.Contains(w)))
            return;

        // The overlap above is plan-time topology, and a mesh device can re-mesh after planning. A
        // wave holding a device that is NOW above one in flight would cut that device's path.
        if (HoldsALiveAncestor(document, waveSteps, steps, byMac))
            return;

        var spacingLimits = ResolvedSpacing.For(settings.SpacingProfile, settings.AdvancedSpacingJson);
        if (!inFlightWaves.Contains(wave) && inFlightWaves.Count >= spacingLimits.MaxWaveOverlap)
            return;

        // Waves that each fit the per-class caps can breach them together, and on a site with no
        // placements the AP cap is the only thing standing in for coverage. Count devices, not
        // waves. Plans built before overlap carry no caps and never reach here with anything in
        // flight, so zero means "unset" rather than "none allowed".
        // A held step takes nothing down, so only the steps ready to command count.
        var apBudget = int.MaxValue;
        var switchBudget = int.MaxValue;
        if (document.MaxApsInFlight > 0)
        {
            var inFlight = steps.Where(s => HoldsWaves(document, s)).ToList();
            var ready = waveSteps.Where(s => s.State == FirmwareRolloutStepState.Pending).ToList();
            var switchCap = Math.Max(1, document.MaxSwitchesInFlight);
            apBudget = document.MaxApsInFlight - InFlightCount(inFlight, DeviceType.AccessPoint);
            switchBudget = switchCap - InFlightCount(inFlight, DeviceType.Switch);
            var overBudget = InFlightCount(ready, DeviceType.AccessPoint) > apBudget
                || InFlightCount(ready, DeviceType.Switch) > switchBudget;
            // A wave over the caps on its own (a canary promotion moved peers into it) would wait
            // forever: it starts once nothing else holds them, and is commanded a cap's worth at a time.
            var overOnItsOwn = InFlightCount(ready, DeviceType.AccessPoint) > document.MaxApsInFlight
                || InFlightCount(ready, DeviceType.Switch) > switchCap;
            if (!inFlightWaves.Contains(wave) && overBudget && !(overOnItsOwn && inFlight.Count == 0))
            {
                return;
            }
        }

        // A failed AP that stays offline has settled, so the cap no longer counts it. Hold a wave
        // that would take the last AP still up, then skip it rather than leave the site without Wi-Fi.
        if (!inFlightWaves.Contains(wave))
        {
            if (document.KeepCoverage && TakesLastApUp(document, steps, waveSteps, byMac))
            {
                document.LastApHoldSince ??= Now;
                if (Now - document.LastApHoldSince.Value >= LastApHoldTimeout)
                {
                    foreach (var step in waveSteps.Where(s => !IsSettled(s) && IsAccessPointStep(s)))
                    {
                        step.State = FirmwareRolloutStepState.AbortedSku;
                        step.Error = RolloutSkipReasons.LastApOnline;
                        await PersistStepAsync(step, cancellationToken);
                        _logger.LogWarning(
                            "Skipped {Ap} on site {Site}: it was the last access point still online",
                            step.DeviceName, _siteSlug);
                    }
                    document.LastApHoldSince = null;
                }
                plan.PlanJson = JsonSerializer.Serialize(document);
                await PersistPlanAsync(plan, cancellationToken);
                return;
            }
            if (document.LastApHoldSince != null)
            {
                document.LastApHoldSince = null;
                plan.PlanJson = JsonSerializer.Serialize(document);
                await PersistPlanAsync(plan, cancellationToken);
            }
        }

        if (waveSteps.All(s => s.State == FirmwareRolloutStepState.Held))
        {
            var familyOf = FamilyLookup(document);
            var waveFamilies = waveSteps.Select(familyOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var stillGating = steps.Any(s => IsCanary(document, s.DeviceMac)
                && waveFamilies.Contains(familyOf(s))
                && !IsSettled(s));
            if (stillGating) return;

            // Its canary settled without passing, or a pass would have released it already. Never
            // let it run instead: a model that has not been proven does not upgrade in this plan.
            foreach (var step in waveSteps)
            {
                step.State = FirmwareRolloutStepState.AbortedSku;
                step.Error = RolloutSkipReasons.NoCanaryPassed;
                await PersistStepAsync(step, cancellationToken);
                _logger.LogWarning(
                    "Skipped {Device} on site {Site}: no canary passed for its model",
                    step.DeviceName, _siteSlug);
            }
            return;
        }

        if (settings.PerWaveApproval && document.ApprovedThroughWave < wave)
        {
            await PauseForApprovalAsync(plan, document, wave, cancellationToken);
            return;
        }

        // Both anchors hold: the gap is measured from the last wave to settle AND from the last one
        // commanded. Overlapping waves settle long after they start, so a start-anchored gap is the
        // only thing spacing them apart.
        var gap = GapBefore(waveSteps, settings);
        if (_lastWaveSettledAt is DateTime settled && Now - settled < gap)
            return;
        var commandedAt = _lastWaveCommandedAt ?? document.LastWaveCommandedAt;
        if (commandedAt is DateTime commanded && Now - commanded < gap)
            return;

        var channel = waveSteps.Select(s => s.Channel).FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));
        if (!string.IsNullOrWhiteSpace(channel))
            await EnsureChannelAsync(plan, channel, cancellationToken);

        var commandable = CommandableNow(document, waveSteps, steps, byMac, apBudget, switchBudget);
        foreach (var step in commandable)
        {
            byMac.TryGetValue(step.DeviceMac, out var observation);
            await CommandStepAsync(plan, document, steps, step, observation, byMac, settings, cancellationToken);
        }

        // Anchor the gap on a command that actually went out. A step the console was too dark to
        // command is still Pending and must be free to retry on the very next pass. A device skipped
        // as offline was never commanded either.
        if (commandable.Any(s => s.State is not (FirmwareRolloutStepState.Pending or FirmwareRolloutStepState.AbortedSku)))
        {
            _lastWaveCommandedAt = Now;
            // Persisted as well: this is the only thing spacing overlapping waves apart, and a
            // restart while a wave is in flight would otherwise release the next one immediately.
            document.LastWaveCommandedAt = Now;
            plan.PlanJson = JsonSerializer.Serialize(document);
            await PersistPlanAsync(plan, cancellationToken);
        }
    }

    private async Task PauseForApprovalAsync(
        FirmwareRolloutPlan plan, RolloutPlanDocument document, int wave, CancellationToken cancellationToken)
    {
        document.WaitingApprovalWave = wave;
        plan.PlanJson = JsonSerializer.Serialize(document);
        plan.Status = FirmwareRolloutStatus.Paused;
        await PersistPlanAsync(plan, cancellationToken);

        await PublishAsync(
            plan.Id,
            RolloutAlerts.WaveAwaitingApproval,
            AlertSeverity.Info,
            $"Firmware Rollout Waiting on You{_siteSuffix}",
            $"Wave {wave} is ready to go and this rollout approves every wave by hand. Open Firmware Rollout to let it run.",
            null, null, cancellationToken);

        _logger.LogInformation(
            "Firmware rollout {Id} on site {Site} is waiting for approval of wave {Wave}", plan.Id, _siteSlug, wave);
    }

    private async Task CommandStepAsync(
        FirmwareRolloutPlan plan,
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        FirmwareRolloutStep step,
        RolloutDeviceObservation? observation,
        IReadOnlyDictionary<string, RolloutDeviceObservation> byMac,
        FirmwareRolloutSettings settings,
        CancellationToken cancellationToken)
    {
        if (observation == null)
            return;

        // A command to a device that is offline at its turn runs out its offline budget and reads
        // as a bad build, so after a continuous grace it is skipped instead.
        if (IsOfflineAtTurn(document, step, observation))
        {
            var offlineSince = _offlineAtTurnSince.GetOrAdd(step.Id, _ => Now);
            if (ElapsedObserved(offlineSince) >= OfflineAtTurnGrace)
                await SkipOfflineAtTurnAsync(plan, document, steps, step, byMac, cancellationToken);
            return;
        }
        _offlineAtTurnSince.TryRemove(step.Id, out _);

        // The image this plan committed to, captured on this device's own channel. Only used when it
        // names the version this step is for - the catalog is matched by model code, so a
        // disagreement means the entry is not this step's build and the URL cannot be trusted.
        var image = document.TargetImages
            .FirstOrDefault(i => string.Equals(i.Mac, step.DeviceMac, StringComparison.OrdinalIgnoreCase));
        var planned = image != null
            && NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.SameBuild(image.Version, step.ToVersion)
            ? image.Url
            : null;

        // Cellular modems can't reach the CDN (their management route goes through the LAN, but
        // the CDN download runs on the device itself). Console-cached first for them, always.
        var preferConsoleCached = string.Equals(step.DeviceType, "cellularmodem", StringComparison.OrdinalIgnoreCase);

        var staged = VersionsMatch(observation.UpgradeToFirmware, step.ToVersion)
            || VersionsMatch(observation.Firmware, step.ToVersion);

        // A command by URL installs that build whatever the Console has staged, so it never waits for
        // staging. Once the URL has been refused, the Console's own build is the fallback, and that waits.
        var byUrl = !string.IsNullOrWhiteSpace(planned) && !preferConsoleCached && !_urlRefused.ContainsKey(step.Id);

        // The console has to have staged this device's build before its own upgrade has anything to
        // install. After the wait it is commanded anyway: some models report nothing here even when ready.
        // A pinned image installs by URL, and the Console never stages a build older than it runs.
        if (!byUrl
            && !string.IsNullOrWhiteSpace(step.ToVersion)
            && !RolloutPlanComposer.IsPinnedTarget(document.TargetImages, step.DeviceMac, step.ToVersion)
            && !staged)
        {
            var waitingSince = _commandWaitSince.GetOrAdd(step.Id, _ => Now);
            if (ElapsedObserved(waitingSince) < CatalogReflectWait)
                return;
        }

        // Historical, so the window costs nothing to widen: it is read out of what the site already
        // recorded before the command, and has to match the after-window for the two to compare.
        var preWindow = ResourceWindowFor(settings);
        step.PreStatsJson = JsonSerializer.Serialize(
            await _litmus.CaptureStatsAsync(step.DeviceMac, Now - preWindow, Now, cancellationToken));

        // Last gate before this device reboots. The plan can be hours old and the console restages
        // on its own, so what it runs NOW decides - a target that is not ahead of it is a downgrade
        // whatever the plan says, and firmware does not come back on its own. The exception is a
        // build pasted by URL: that downgrade was chosen by hand.
        // TODO: a deliberate fleet-wide downgrade is the separate opt-in mode, as for the console.
        var pinnedPending = RolloutPlanComposer.IsPinnedTarget(document.TargetImages, step.DeviceMac, step.ToVersion)
            && !VersionsMatch(observation.Firmware, step.ToVersion);
        if (!pinnedPending
            && !NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(step.ToVersion, observation.Firmware))
        {
            _logger.LogWarning(
                "Refusing to command {Device} on site {Site}: {Target} is not newer than the installed {Installed}",
                step.DeviceName, _siteSlug, step.ToVersion ?? "no target", observation.Firmware ?? "unknown");
            step.State = FirmwareRolloutStepState.SkippedExcluded;
            step.Error = RolloutSkipReasons.AlreadyOnTarget;
            await PersistStepAsync(step, cancellationToken);
            return;
        }

        await HoldApAgentAsync(step, cancellationToken);

        // Open the alert windows before the command, not after: the SSH install holds this pass while
        // the device flashes and reboots, so a window opened on return is opened too late.
        if (settings.SuppressStandardAlerts)
        {
            _suppression.RefreshSiteActive(_siteSlug, Now);
            await OpenStepWindowsAsync(step, byMac, cancellationToken);
        }

        // A build pasted by URL installs over SSH first, as a rollback does: upgrade-external has
        // cycled a device without flashing an older build. The SSH path is then spent.
        FirmwareCommandResult? sshFirst = null;
        if (pinnedPending && !string.IsNullOrWhiteSpace(planned) && !string.IsNullOrWhiteSpace(observation.IpAddress))
        {
            // The SSH command holds while the device downloads its image, so the step reads
            // Starting from the moment it is sent rather than once the session ends.
            step.State = FirmwareRolloutStepState.Commanded;
            step.CommandedAt = Now;
            await PersistStepAsync(step, cancellationToken);

            var (first, dropped) = await SshUpgradeDeferringDropAsync(step, observation.IpAddress, planned, cancellationToken);
            sshFirst = first;
            if (dropped)
                // Held, not sent: the watch confirms the flash, or sends the Console the same link once the hold runs out.
                _sshUnconfirmedAt[step.Id] = Now;
            else if (sshFirst.IsOk)
                _escalatedAt[step.Id] = Now;
            else
                _logger.LogWarning(
                    "SSH install of the pasted build on {Device} on site {Site} failed ({Message}); trying the Console with the same link",
                    step.DeviceName, _siteSlug, sshFirst.Message);
        }

        // Skipping the staging wait is only safe while the URL decides the build: the Console's own
        // upgrade installs whatever it has staged, which right after a channel change is not the target.
        var unstagedByUrl = byUrl && !staged && image?.Pinned != true;
        var (result, url) = sshFirst is { IsOk: true }
            ? (sshFirst, null)
            : await CommandOverConsoleAsync(document, step, planned, image, preferConsoleCached, cancellationToken,
                allowConsoleBuild: !unstagedByUrl);

        // Refused by URL before the wait: wait for staging after all, then run every path as usual.
        if (!result.IsOk && unstagedByUrl)
        {
            CloseStepWindows(step);
            _urlRefused[step.Id] = Now;
            _commandWaitSince[step.Id] = Now;
            _logger.LogWarning(
                "The Console refused the planned image for {Device} on site {Site} ({Message}); waiting up to {Wait} for it to stage the build",
                step.DeviceName, _siteSlug, result.Message, CatalogReflectWait);
            return;
        }

        // A pasted build already tried SSH with this link first; a second try only adds a timeout.
        if (!result.IsOk && url != null && sshFirst == null && !string.IsNullOrWhiteSpace(observation.IpAddress))
        {
            var (retry, _) = await SshUpgradeDeferringDropAsync(step, observation.IpAddress, url, cancellationToken);
            result = retry;
            if (result.IsOk)
                _escalatedAt[step.Id] = Now;
        }

        if (!result.IsOk)
        {
            CloseStepWindows(step);
            await FailStepAsync(document, steps, step,
                $"The upgrade could not be started: {result.Message ?? "no path accepted the command"}",
                cancellationToken);
            return;
        }

        step.State = FirmwareRolloutStepState.Commanded;
        step.CommandedAt = Now;
        _commandWaitSince.TryRemove(step.Id, out _);
        _urlRefused.TryRemove(step.Id, out _);
        await PersistStepAsync(step, cancellationToken);

        // Refreshed again on return: an SSH install can hold the pass for minutes.
        if (settings.SuppressStandardAlerts)
        {
            _suppression.RefreshSiteActive(_siteSlug, Now);
            await OpenStepWindowsAsync(step, byMac, cancellationToken);
        }

        _logger.LogInformation(
            "Commanded {Device} ({Model}) on site {Site} to upgrade to {Version}",
            step.DeviceName, step.Model, _siteSlug, step.ToVersion);
    }

    /// <summary>
    /// Settles a device that stayed offline through its turn without commanding it. A skip, not a
    /// failure: nothing is known about the build, so it never drops the model or raises an alert.
    /// A skipped canary hands the job to an online held peer (<see cref="PromoteCanaryAsync"/>).
    /// Only with no peer online does it take its held peers with it, since nothing else may release
    /// them; the next plan picks them all up again.
    /// </summary>
    private async Task SkipOfflineAtTurnAsync(
        FirmwareRolloutPlan plan,
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        FirmwareRolloutStep step,
        IReadOnlyDictionary<string, RolloutDeviceObservation> byMac,
        CancellationToken cancellationToken)
    {
        _offlineAtTurnSince.TryRemove(step.Id, out _);
        step.State = FirmwareRolloutStepState.AbortedSku;
        step.Error = RolloutSkipReasons.OfflineAtTurn;
        await PersistStepAsync(step, cancellationToken);
        _logger.LogWarning(
            "Skipped {Device} on site {Site}: it was offline when its turn came", step.DeviceName, _siteSlug);

        if (!IsCanary(document, step.DeviceMac))
            return;

        if (await PromoteCanaryAsync(plan, document, steps, step, byMac, cancellationToken))
            return;

        var familyOf = FamilyLookup(document);
        var family = familyOf(step);
        foreach (var peer in steps.Where(s => s.Id != step.Id
            && s.State == FirmwareRolloutStepState.Held
            && string.Equals(familyOf(s), family, StringComparison.OrdinalIgnoreCase)))
        {
            peer.State = FirmwareRolloutStepState.AbortedSku;
            peer.Error = RolloutSkipReasons.NoOnlineCanary;
            await PersistStepAsync(peer, cancellationToken);
            _logger.LogWarning(
                "Skipped {Device} on site {Site}: its model's canary was offline when its turn came",
                peer.DeviceName, _siteSlug);
        }
    }

    /// <summary>
    /// Brings the step rows back in line with the plan after a canary promotion that a restart cut
    /// short (the plan is written first): a step takes its planned wave, and a canary is never held.
    /// </summary>
    private async Task ReconcileStepsWithPlanAsync(
        RolloutPlanDocument document, List<FirmwareRolloutStep> steps, CancellationToken cancellationToken)
    {
        var plannedWave = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var wave in document.Waves)
            foreach (var planned in wave.Steps)
                plannedWave[planned.Mac] = wave.Number;

        foreach (var step in steps)
        {
            var changed = false;
            if (plannedWave.TryGetValue(step.DeviceMac, out var wave) && step.Wave != wave && !IsSettled(step))
            {
                step.Wave = wave;
                changed = true;
            }
            if (step.State == FirmwareRolloutStepState.Held && IsCanary(document, step.DeviceMac))
            {
                step.State = FirmwareRolloutStepState.Pending;
                changed = true;
            }
            if (changed)
                await PersistStepAsync(step, cancellationToken);
        }
    }

    /// <summary>
    /// Hands the canary job of a model whose canary was offline at its turn to an online held peer:
    /// the first in wave order, so it runs next. Peers held in earlier waves are offline (an online
    /// one would have been picked), and they move into the new canary's wave behind it, as the
    /// planner places offline peers: the lowest wave left to run must not be one only they hold,
    /// or it would wait on a canary that runs after it. Returns false when no peer is online.
    /// </summary>
    private async Task<bool> PromoteCanaryAsync(
        FirmwareRolloutPlan plan,
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        FirmwareRolloutStep skipped,
        IReadOnlyDictionary<string, RolloutDeviceObservation> byMac,
        CancellationToken cancellationToken)
    {
        var familyOf = FamilyLookup(document);
        var family = familyOf(skipped);
        var held = steps
            .Where(s => s.Id != skipped.Id
                && s.State == FirmwareRolloutStepState.Held
                && string.Equals(familyOf(s), family, StringComparison.OrdinalIgnoreCase))
            .OrderBy(s => s.Wave)
            .ThenBy(s => s.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var promoted = held.FirstOrDefault(s =>
            byMac.TryGetValue(s.DeviceMac, out var seen) && UniFiDeviceStateMap.IsOnline(seen.State));
        if (promoted == null)
            return false;

        var planned = PlannedStep(document, promoted.DeviceMac);
        if (planned != null)
        {
            planned.IsCanary = true;
            planned.HeldForCanary = false;
        }

        var targetWave = document.Waves.FirstOrDefault(w => w.Number == promoted.Wave);
        var movedPeers = held.Where(s => s.Wave < promoted.Wave).ToList();
        foreach (var peer in movedPeers)
        {
            var from = document.Waves.FirstOrDefault(w => w.Number == peer.Wave);
            var moved = from?.Steps.FirstOrDefault(p => string.Equals(p.Mac, peer.DeviceMac, StringComparison.OrdinalIgnoreCase));
            if (from != null && moved != null && targetWave != null)
            {
                from.Steps.Remove(moved);
                targetWave.Steps.Add(moved);
            }
            // A moved mesh device's backhaul re-pair waits for its new wave, not its old one.
            foreach (var repair in document.MeshRepairs.Where(r =>
                string.Equals(r.ChildMac, peer.DeviceMac, StringComparison.OrdinalIgnoreCase)
                || string.Equals(r.ParentMac, peer.DeviceMac, StringComparison.OrdinalIgnoreCase)))
            {
                repair.AfterWave = Math.Max(repair.AfterWave, promoted.Wave);
            }
        }

        // The plan first: a restart between the writes must still know which device is the canary.
        plan.PlanJson = JsonSerializer.Serialize(document);
        await PersistPlanAsync(plan, cancellationToken);

        promoted.State = FirmwareRolloutStepState.Pending;
        await PersistStepAsync(promoted, cancellationToken);
        foreach (var peer in movedPeers)
        {
            peer.Wave = promoted.Wave;
            await PersistStepAsync(peer, cancellationToken);
        }

        _logger.LogInformation(
            "{Device} on site {Site} is the {Model} canary in place of {Skipped}, which was offline at its turn",
            promoted.DeviceName, _siteSlug, family, skipped.DeviceName);
        return true;
    }

    private async Task CompleteAsync(
        FirmwareRolloutPlan plan,
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        CancellationToken cancellationToken)
    {
        await RestoreChannelsAsync(plan, cancellationToken);
        await RestoreRaisedModelChannelAsync(plan, document, cancellationToken);

        plan.Status = FirmwareRolloutStatus.SoakWait;
        plan.CompletedAt = Now;
        await PersistPlanAsync(plan, cancellationToken);
        // Don't ClearSite here: devices may still be reconnecting after the final console
        // cycle (OS or Network app restart). The WindowFreshness lapse handles it.

        var upgraded = steps.Count(IsUpgraded);
        var failed = steps.Count(s => s.State == FirmwareRolloutStepState.Failed);
        var dropped = steps.Count(s => s.State == FirmwareRolloutStepState.AbortedSku);
        var nothingToSoak = upgraded == 0 && !ConsoleSurfaceUpdated(document);

        await PublishAsync(
            plan.Id,
            RolloutAlerts.Completed,
            AlertSeverity.Info,
            $"Firmware Rollout Complete{_siteSuffix}",
            // A console-only rollout has no device tallies to report, and printing three zeros
            // reads as a rollout that did nothing.
            (steps.Count == 0 && RolloutScopeCopy.IncludesConsole(document)
                ? ConsoleUpdateSummary(document).TrimStart()
                : $"{upgraded} device{(upgraded == 1 ? "" : "s")} upgraded, {failed} failed, {dropped} dropped."
                  + ConsoleUpdateSummary(document))
            + (nothingToSoak ? " Nothing changed, so the report is ready now." : " The report follows after the soak."),
            null, null, cancellationToken);

        _logger.LogInformation(
            "Firmware rollout {Id} on site {Site} finished: {Upgraded} upgraded, {Failed} failed, {Dropped} dropped",
            plan.Id, _siteSlug, upgraded, failed, dropped);

        // The soak exists to compare before/after resource use. With nothing upgraded - no device
        // passed, neither console surface changed - there is nothing to compare, so the report is
        // built now rather than after a wait that measures nothing.
        if (nothingToSoak)
            await BuildSoakReportIfDueAsync(plan, steps, cancellationToken);
    }

    /// <summary>Whether either console surface actually installed something this rollout.</summary>
    private static bool ConsoleSurfaceUpdated(RolloutPlanDocument document) =>
        document.NetworkAppUpdate.Outcome == "updated" || document.UniFiOsUpdate.Outcome == "updated";

    // --- Report --------------------------------------------------------------------------------

    /// <summary>
    /// Keeps watching steps a rollback put back in flight during the soak. The normal step pass
    /// only runs for Running plans, so without this a mid-soak rollback would sit in Commanded
    /// forever.
    /// </summary>
    private async Task WatchRollbacksAsync(
        FirmwareRolloutPlan plan, List<FirmwareRolloutStep> steps, CancellationToken cancellationToken)
    {
        if (!steps.Any(IsInFlight)) return;

        var document = ParseDocument(plan);
        var settings = await _repositories.UseAsync((r, c) => r.GetSettingsAsync(c), cancellationToken);
        var observations = await _observer.ObserveAsync(cancellationToken);
        var byMac = observations.ToDictionary(o => o.Mac, StringComparer.OrdinalIgnoreCase);
        var consoleDark = observations.Count == 0;
        await TrackVisibilityAsync(plan, document, consoleDark, await IsTunnelDownAsync(), cancellationToken);

        foreach (var step in steps.Where(IsInFlight).ToList())
        {
            if (settings.SuppressStandardAlerts)
                await OpenStepWindowsAsync(step, byMac, cancellationToken);

            if (IsAccessPointStep(step))
                _suppression.RefreshAgentHold(_siteSlug, step.DeviceMac, Now);

            byMac.TryGetValue(step.DeviceMac, out var observation);
            await ProgressStepAsync(plan, document, steps, step, observation, consoleDark, cancellationToken);

            if (IsSettled(step))
                CloseStepWindows(step);
        }
    }

    /// <summary>
    /// Builds the post-soak report once the plan has sat in SoakWait for the site's soak window and
    /// moves it to Reported. The wait is what makes the report worth reading: every device's
    /// before/after resource window has closed by then, so nothing in it is still provisional.
    /// </summary>
    /// <summary>
    /// Whether the report must wait for the console's own before/after numbers. Bounded: a capture
    /// that never lands (no telemetry, Influx down) stops holding the report one window past due.
    /// </summary>
    private bool AwaitingGatewayPostStats(RolloutPlanDocument document, TimeSpan window)
    {
        var os = document.UniFiOsUpdate;
        if (os is not { Outcome: "updated", PostStatsJson: null } || string.IsNullOrWhiteSpace(document.ConsoleMac))
            return false;
        if (os.TriggeredAt is not DateTime triggered)
            return false;

        return Now < triggered + GatewayCoolDown + window + window;
    }

    /// <summary>
    /// Names the console row from the live device list on a plan built before the planner captured
    /// it. Cosmetic, so a console that will not answer leaves the report's generic labels in place.
    /// </summary>
    /// <returns>True when the document gained a console name and is worth persisting.</returns>
    private async Task<bool> NameConsoleFromSiteAsync(RolloutPlanDocument document, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(document.ConsoleMac) || !string.IsNullOrWhiteSpace(document.ConsoleName))
            return false;

        var observations = await _observer.ObserveAsync(cancellationToken);
        var console = observations.FirstOrDefault(o =>
            string.Equals(o.Mac, document.ConsoleMac, StringComparison.OrdinalIgnoreCase));
        if (console == null)
            return false;

        document.ConsoleName = console.Name;
        document.ConsoleModel = console.Model;
        return true;
    }

    private async Task BuildSoakReportIfDueAsync(
        FirmwareRolloutPlan plan, List<FirmwareRolloutStep> steps, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(plan.ReportJson))
            return;

        // A mid-soak rollback is still cycling; reporting now would make the plan terminal and
        // stop the tick from ever finishing that step.
        if (steps.Any(IsInFlight))
            return;

        var settings = await _repositories.UseAsync((r, c) => r.GetSettingsAsync(c), cancellationToken);

        // Due when the comparisons are in, not on a clock of its own: every upgraded device has
        // been measured over its own soak window, so there is nothing left to wait for. Waiting
        // past that only delayed a report whose numbers were already final.
        var measured = steps.Where(IsUpgraded).ToList();
        if (measured.Count > 0 && measured.Any(s => s.PostStatsJson == null))
            return;

        // The console's window opens a gateway cool-down after ITS trigger, which is always after
        // the last device wave - so the device comparisons finishing is not enough to report.
        var document = ParseDocument(plan);
        if (AwaitingGatewayPostStats(document, ResourceWindowFor(settings)))
            return;

        // With no measured device the wait only serves an updated console surface; a rollout where
        // nothing changed at all has nothing to compare and reports immediately.
        var completedAt = plan.CompletedAt ?? Now;
        if (measured.Count == 0 && ConsoleSurfaceUpdated(document) && Now - completedAt < ResourceWindowFor(settings))
            return;

        await BuildSoakReportAsync(plan, steps, document, settings, measured, announce: true, cancellationToken);
    }

    /// <summary>
    /// Ends a soak before its window closes: any comparison whose window has already closed is
    /// captured, the report is built from those, and the plan becomes Reported, which frees the
    /// site to plan again.
    /// </summary>
    /// <param name="planId">The soaking plan.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Why the soak could not end, or null when it ended.</returns>
    public async Task<string?> EndSoakAsync(int planId, CancellationToken cancellationToken = default)
    {
        await _tickLock.WaitAsync(cancellationToken);
        try
        {
            var plan = await _repositories.UseAsync((r, c) => r.GetPlanAsync(planId, c), cancellationToken);
            if (plan is not { Status: FirmwareRolloutStatus.SoakWait } || !string.IsNullOrEmpty(plan.ReportJson))
                return "Only a rollout that is soaking can end its soak early.";

            var steps = await _repositories.UseAsync((r, c) => r.GetStepsAsync(plan.Id, c), cancellationToken);
            if (steps.Any(IsInFlight))
                return "A rollback is still running. The soak can end once it finishes.";

            // A window can close between ticks; capture it first, or the report drops after-stats it could have had.
            await RunDueResourceComparisonsAsync(steps, plan, ParseDocument(plan), cancellationToken);

            var settings = await _repositories.UseAsync((r, c) => r.GetSettingsAsync(c), cancellationToken);
            var measured = steps.Where(IsUpgraded).ToList();

            // No Report Ready alert: the person who ended it is looking at the report.
            await BuildSoakReportAsync(plan, steps, ParseDocument(plan), settings, measured, announce: false, cancellationToken);
            _logger.LogInformation("Firmware rollout {Id} on site {Site}: soak ended early", plan.Id, _siteSlug);
            return null;
        }
        finally
        {
            _tickLock.Release();
        }
    }

    private async Task BuildSoakReportAsync(
        FirmwareRolloutPlan plan,
        List<FirmwareRolloutStep> steps,
        RolloutPlanDocument document,
        FirmwareRolloutSettings settings,
        List<FirmwareRolloutStep> measured,
        bool announce,
        CancellationToken cancellationToken)
    {
        if (await NameConsoleFromSiteAsync(document, cancellationToken))
            plan.PlanJson = JsonSerializer.Serialize(document);
        var changelogs = await ResolveChangelogsAsync(steps, cancellationToken);
        var report = RolloutReportBuilder.Build(plan, document, steps, Now, changelogs);

        plan.ReportJson = JsonSerializer.Serialize(report);
        plan.Status = FirmwareRolloutStatus.Reported;
        await PersistPlanAsync(plan, cancellationToken);

        _logger.LogInformation(
            "Firmware rollout {Id} on site {Site} reported: {Upgraded} upgraded, {Failed} failed, {Skipped} skipped",
            plan.Id, _siteSlug, report.DevicesUpgraded, report.DevicesFailed, report.DevicesSkipped);

        if (!announce) return;

        var issues = report.Issues.Count switch
        {
            0 => "Nothing regressed.",
            1 => "1 thing is worth a look.",
            var count => $"{count} things are worth a look.",
        };

        var consoleOnly = steps.Count == 0 && RolloutScopeCopy.IncludesConsole(document);
        var subject = consoleOnly
            ? $"{(string.IsNullOrWhiteSpace(document.ConsoleName) ? "The console" : document.ConsoleName)} has"
            : $"{report.DevicesUpgraded} device{(report.DevicesUpgraded == 1 ? " has" : "s have")}";

        await PublishAsync(
            plan.Id,
            RolloutAlerts.ReportReady,
            AlertSeverity.Info,
            $"Firmware Rollout Report Ready{_siteSuffix}",
            measured.Count == 0 && !ConsoleSurfaceUpdated(document)
                ? "Nothing upgraded in this rollout, so there is no before-and-after to compare. Open Firmware Rollout for the details."
                : $"{subject} been running {(consoleOnly || report.DevicesUpgraded == 1 ? "its" : "their")} new firmware "
                  + $"for {TimeFormatHelper.Pluralize(settings.SoakHours, "hour")}. {issues} "
                  + "Open Firmware Rollout for the before-and-after.",
            null, null, cancellationToken);
    }

    /// <summary>
    /// Changelog links for the versions the plan installed, one lookup per model and version. A
    /// feed that will not answer costs the links, not the report.
    /// </summary>
    private async Task<Dictionary<string, string?>> ResolveChangelogsAsync(
        List<FirmwareRolloutStep> steps, CancellationToken cancellationToken)
    {
        var urls = new Dictionary<string, string?>(StringComparer.Ordinal);

        foreach (var step in steps)
        {
            if (string.IsNullOrWhiteSpace(step.Model) || string.IsNullOrWhiteSpace(step.ToVersion))
                continue;

            var key = RolloutReportBuilder.ChangelogKey(step.Model, step.ToVersion);
            if (urls.ContainsKey(key)) continue;

            try
            {
                urls[key] = (await _releases.GetAsync(step.Model, step.ToVersion, cancellationToken))?.ChangelogUrl;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "No changelog for {Model} {Version} on site {Site}",
                    step.Model, step.ToVersion, _siteSlug);
                urls[key] = null;
            }
        }

        return urls;
    }

    // --- Visibility ----------------------------------------------------------------------------

    /// <summary>
    /// Records what this pass could see and announces a spell that has gone on long enough to be
    /// worth knowing about. Runs before any deadline is judged, so time this pass could not watch
    /// is already excluded when the deadlines are read.
    /// </summary>
    private async Task TrackVisibilityAsync(
        FirmwareRolloutPlan plan,
        RolloutPlanDocument document,
        bool consoleDark,
        bool tunnelDown,
        CancellationToken cancellationToken)
    {
        var visibility = document.Visibility;
        _visibility = visibility;
        var blind = consoleDark || tunnelDown;

        // A process that was not running watched nothing, so the gap it left is ours. Charged only
        // on the first pass: a long gap later is this executor running slowly, which still had its
        // own eyes on the site either side of it.
        if (!_resumeGapCharged)
        {
            _resumeGapCharged = true;
            if (visibility.LastTickAt is DateTime last && Now - last > TickInterval)
                AddBlind(visibility, last, Now, vantage: true);
        }

        var spell = TimeSpan.Zero;
        if (blind)
        {
            // From the last pass that could see, not from now: the site went quiet somewhere in
            // between, and charging the whole gap is the direction that never blames a device.
            visibility.BlindSince ??= visibility.LastTickAt ?? Now;
            visibility.BlindIsVantage |= tunnelDown;
            spell = Now - visibility.BlindSince.Value;
        }
        else if (visibility.BlindSince is DateTime since)
        {
            spell = Now - since;
            AddBlind(visibility, since, Now, visibility.BlindIsVantage);
            visibility.BlindSince = null;
            visibility.BlindIsVantage = false;
        }

        visibility.LastTickAt = Now;

        await AnnounceVisibilityAsync(plan.Id, visibility, blind, spell, cancellationToken);
        await PersistDocumentAsync(plan, document, cancellationToken);
    }

    /// <summary>
    /// Says once that the site has gone out of sight, and once that it is back. Without this a
    /// rollout that has stopped counting time is indistinguishable from one that is just slow.
    /// </summary>
    private async Task AnnounceVisibilityAsync(
        int planId, RolloutVisibility visibility, bool blind, TimeSpan spell, CancellationToken cancellationToken)
    {
        if (blind)
        {
            if (visibility.LostAnnounced || spell < VisibilityLostAfter)
                return;

            visibility.LostAnnounced = true;
            _logger.LogWarning(
                "Firmware rollout on site {Site} has had no sight of the site for {Minutes:0} minutes; every deadline is holding",
                _siteSlug, spell.TotalMinutes);

            await PublishAsync(
                planId,
                RolloutAlerts.VisibilityLost,
                AlertSeverity.Warning,
                $"Firmware Rollout Cannot See The Site{_siteSuffix}",
                $"Network Optimizer hasn't been able to reach this site's UniFi Console for {spell.TotalMinutes:0} minutes. The rollout is paused until it comes back online.",
                null, null, cancellationToken);
            return;
        }

        if (!visibility.LostAnnounced)
            return;

        visibility.LostAnnounced = false;
        _logger.LogInformation(
            "Firmware rollout on site {Site} can see the site again after {Minutes:0} minutes", _siteSlug, spell.TotalMinutes);

        await PublishAsync(
            planId,
            RolloutAlerts.VisibilityRestored,
            AlertSeverity.Info,
            $"Firmware Rollout Can See The Site Again{_siteSuffix}",
            $"The site is answering again after {spell.TotalMinutes:0} minutes and the rollout has picked up where it left off.",
            null, null, cancellationToken);
    }

    /// <summary>
    /// Whether an agent-served site's tunnel is down. That is our own way in failing rather than
    /// anything about the site, so it never counts against a device or against the console.
    /// </summary>
    private async Task<bool> IsTunnelDownAsync()
    {
        if (_tunnelRouting == null)
            return false;

        try
        {
            return await _tunnelRouting.IsViaAgentAsync(_siteSlug) && !_tunnelRouting.IsAgentOnline(_siteSlug);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not read the agent tunnel state for site {Site}", _siteSlug);
            return false;
        }
    }

    /// <summary>
    /// Adds a blind stretch, extending the last one where they touch and dropping the oldest once
    /// the list is long enough to bloat the plan document.
    /// </summary>
    private static void AddBlind(RolloutVisibility visibility, DateTime from, DateTime to, bool vantage)
    {
        if (to <= from) return;

        var last = visibility.Blind.Count > 0 ? visibility.Blind[^1] : null;
        if (last != null && from <= last.To && vantage == last.Vantage)
        {
            if (to > last.To) last.To = to;
            return;
        }

        visibility.Blind.Add(new RolloutBlindInterval { From = from, To = to, Vantage = vantage });
        if (visibility.Blind.Count > MaxBlindIntervals)
            visibility.Blind.RemoveAt(0);
    }

    /// <summary>
    /// How much of the time since <paramref name="from"/> the rollout could see the site. Every
    /// device deadline is measured with this: a dark console, a dropped tunnel or a server that was
    /// not running says nothing about the device it would otherwise condemn.
    /// </summary>
    private TimeSpan ElapsedObserved(DateTime from) => ObservedBetween(_visibility, from, Now, vantageOnly: false);

    /// <summary>Whether any of that stretch went unseen, so silence in it proves nothing.</summary>
    private bool WasBlindDuring(DateTime from, DateTime to) =>
        to > from && ObservedBetween(_visibility, from, to, vantageOnly: false) < to - from;

    /// <summary>
    /// How much of that time this server could have reached the site at all - our own outages taken
    /// out, the console's silence left in.
    /// <para>
    /// The two console-level budgets use this rather than <see cref="ElapsedObserved"/> because for
    /// them a quiet console IS the measurement: an application or a UniFi OS that never comes back
    /// is exactly what they exist to catch, and excluding that time would make them unreachable.
    /// </para>
    /// </summary>
    private TimeSpan ElapsedReachable(DateTime from) => ObservedBetween(_visibility, from, Now, vantageOnly: true);

    /// <summary>Time between two points with the blind stretches taken out.</summary>
    /// <param name="visibility">The plan's visibility record.</param>
    /// <param name="from">Start of the interval.</param>
    /// <param name="to">End of the interval.</param>
    /// <param name="vantageOnly">Subtract only the stretches that were this server's own fault.</param>
    internal static TimeSpan ObservedBetween(RolloutVisibility visibility, DateTime from, DateTime to, bool vantageOnly)
    {
        if (to <= from) return TimeSpan.Zero;

        var spells = visibility.Blind
            .Where(b => !vantageOnly || b.Vantage)
            .Select(b => (b.From, b.To))
            .ToList();

        if (visibility.BlindSince is DateTime open && (!vantageOnly || visibility.BlindIsVantage))
            spells.Add((open, to));

        var blind = TimeSpan.Zero;
        var counted = from;
        foreach (var spell in spells
            .Select(s => (Start: s.From < from ? from : s.From, End: s.To > to ? to : s.To))
            .Where(s => s.End > s.Start)
            .OrderBy(s => s.Start))
        {
            // Overlapping stretches (a resume gap inside a blind spell) must not be counted twice.
            var start = spell.Start < counted ? counted : spell.Start;
            if (spell.End <= start) continue;

            blind += spell.End - start;
            counted = spell.End;
        }

        var observed = to - from - blind;
        return observed > TimeSpan.Zero ? observed : TimeSpan.Zero;
    }

    // --- Channels and resume -------------------------------------------------------------------

    private async Task EnsureChannelAsync(FirmwareRolloutPlan plan, string channel, CancellationToken cancellationToken)
    {
        if (!await _channels.NeedsChangeAsync(channel, cancellationToken))
            return;

        if (OriginalChannelSettings.Parse(plan.OriginalChannelSettingsJson)?.DeviceChannel == null)
        {
            // Persisted BEFORE the change: a crash between the two would otherwise leave the site
            // on a channel it never chose with nothing recording what to put back.
            plan.OriginalChannelSettingsJson = await _channels.CaptureAsync(
                plan.OriginalChannelSettingsJson, device: true, cancellationToken: cancellationToken);
            await PersistPlanAsync(plan, cancellationToken);
        }

        await _channels.ApplyAsync(channel, cancellationToken);
        await RefreshCatalogAsync(force: true, cancellationToken);
    }

    /// <summary>
    /// Puts the UniFi Network application on the channel this rollout wants, before the wave-0
    /// update reads what that channel is offering. A surface the rollout does not update is a
    /// surface it does not re-channel, so this only runs when the application is included.
    /// False only when the console refused the switch: it is then offering its own channel's build.
    /// </summary>
    private async Task<bool> ApplyNetworkAppChannelAsync(
        FirmwareRolloutPlan plan,
        RolloutPlanDocument document,
        FirmwareRolloutSettings settings,
        CancellationToken cancellationToken)
    {
        if (!document.IncludesUniFiNetworkUpdate || document.ConsoleChannels.NetworkAppChannel != null)
            return true;

        var channel = settings.EffectiveNetworkAppChannel;
        if (string.IsNullOrWhiteSpace(channel))
            return true;

        var console = await _commands.GetConsoleSystemInfoAsync(cancellationToken);
        var current = console?.NetworkApplication?.ReleaseChannel;
        if (RolloutChannelManager.AlreadyOn(current, channel))
            return true;

        if (string.IsNullOrWhiteSpace(current))
        {
            // Never change a channel that cannot be read back: without the original there is
            // nothing to restore, and the site would be left on a channel it never chose.
            _logger.LogWarning(
                "Leaving the UniFi Network application channel alone on site {Site}: the console does not report the one it is on",
                _siteSlug);
            return true;
        }

        plan.OriginalChannelSettingsJson = await _channels.CaptureAsync(
            plan.OriginalChannelSettingsJson, networkApp: true, console: console, cancellationToken: cancellationToken);
        await PersistDocumentAsync(plan, document, cancellationToken);

        if (!await _channels.ApplyNetworkAppChannelAsync(channel, cancellationToken))
            return false;

        document.ConsoleChannels.NetworkAppChannel = channel;
        await PersistDocumentAsync(plan, document, cancellationToken);
        return true;
    }

    /// <summary>
    /// Puts the console's UniFi OS on the channel this rollout wants, before the pending build is
    /// read. Cloud Gateways only - the caller has already refused a self-hosted console.
    /// </summary>
    /// <summary>
    /// Puts the plan's UniFi OS channel in force on the console. False only when the console
    /// refused the switch: it is then offering its own channel's build, not the plan's.
    /// </summary>
    private async Task<bool> ApplyUniFiOsChannelAsync(
        FirmwareRolloutPlan plan,
        RolloutPlanDocument document,
        UniFiConsoleSystemInfo? console,
        CancellationToken cancellationToken)
    {
        if (document.ConsoleChannels.UniFiOsChannel != null)
            return true;

        var settings = await _repositories.UseAsync((r, c) => r.GetSettingsAsync(c), cancellationToken);
        var channel = settings.EffectiveUniFiOsChannel;
        if (string.IsNullOrWhiteSpace(channel))
            return true;

        var current = console?.Firmware?.ReleaseChannel;
        if (RolloutChannelManager.AlreadyOn(current, channel))
            return true;

        if (string.IsNullOrWhiteSpace(current))
        {
            _logger.LogWarning(
                "Leaving the UniFi OS channel alone on site {Site}: the console does not report the one it is on", _siteSlug);
            return true;
        }

        plan.OriginalChannelSettingsJson = await _channels.CaptureAsync(
            plan.OriginalChannelSettingsJson, unifiOs: true, console: console, cancellationToken: cancellationToken);
        await PersistDocumentAsync(plan, document, cancellationToken);

        if (!await _channels.ApplyUniFiOsChannelAsync(channel, console, cancellationToken))
            return false;

        document.ConsoleChannels.UniFiOsChannel = channel;
        await PersistDocumentAsync(plan, document, cancellationToken);
        return true;
    }

    private async Task RestoreChannelsAsync(FirmwareRolloutPlan plan, CancellationToken cancellationToken)
    {
        if (plan.OriginalChannelSettingsJson == null)
            return;

        await _channels.RestoreAsync(plan.OriginalChannelSettingsJson, cancellationToken);
        plan.OriginalChannelSettingsJson = null;
        await PersistPlanAsync(plan, cancellationToken);
    }

    /// <summary>
    /// Puts back the per-model channels a hand-added device build's rollout raised. The console
    /// channels come back through <see cref="RestoreChannelsAsync"/>, but these live only in the
    /// saved settings, where the next wizard would otherwise read them. An entry changed since is left alone.
    /// </summary>
    private async Task RestoreRaisedModelChannelAsync(
        FirmwareRolloutPlan plan, RolloutPlanDocument document, CancellationToken cancellationToken)
    {
        if (document.RaisedModelChannels.Count == 0)
            return;

        var settings = await _repositories.UseAsync((r, c) => r.GetSettingsAsync(c), cancellationToken);
        var map = RolloutPlanner.ParseMap(settings.PerSkuChannelsJson);
        var restored = new List<RaisedModelChannel>();
        foreach (var raised in document.RaisedModelChannels)
        {
            if (!map.TryGetValue(raised.Model, out var current)
                || !string.Equals(current, raised.Channel, StringComparison.OrdinalIgnoreCase))
                continue;
            if (raised.Previous == null) map.Remove(raised.Model);
            else map[raised.Model] = raised.Previous;
            restored.Add(raised);
        }

        if (restored.Count > 0)
        {
            settings.PerSkuChannelsJson = JsonSerializer.Serialize(map);
            await _repositories.UseAsync((r, c) => r.SaveSettingsAsync(settings, c), cancellationToken);

            _logger.LogInformation(
                "Put the per-model channel back for {Models} on site {Site} after rollout {Id}",
                string.Join(", ", restored.Select(r => r.Model)), _siteSlug, plan.Id);
            RolloutAudit.LogSystem(_audit, NetworkOptimizer.Storage.Models.Identity.AuditActions.FirmwareRolloutSettingsChanged,
                _siteSlug, plan.Id, new
                {
                    models = restored.Select(r => new { model = r.Model, from = r.Channel, to = r.Previous }).ToList(),
                    reason = "rollout ended",
                });
        }

        document.RaisedModelChannels = [];
        await PersistDocumentAsync(plan, document, cancellationToken);
    }

    /// <summary>
    /// Puts the channels back for a rollout that ended while the server was down. The capture is
    /// only cleared once the restore has been made, so a leftover value is a restore that never ran.
    /// </summary>
    private async Task SweepPendingChannelRestoreAsync(CancellationToken cancellationToken)
    {
        if (_restoreSweepDone) return;
        _restoreSweepDone = true;

        var history = await _repositories.UseAsync((r, c) => r.GetPlanHistoryAsync(10, c), cancellationToken);
        foreach (var plan in history.Where(p => FirmwareRolloutStatuses.Terminal.Contains(p.Status)))
        {
            var document = ParseDocument(plan);
            if (plan.OriginalChannelSettingsJson == null && document.RaisedModelChannels.Count == 0)
                continue;

            _logger.LogWarning(
                "Firmware rollout {Id} on site {Site} ended without putting the firmware channels back; restoring now",
                plan.Id, _siteSlug);
            await RestoreChannelsAsync(plan, cancellationToken);
            await RestoreRaisedModelChannelAsync(plan, document, cancellationToken);
        }
    }

    /// <summary>
    /// First look at a rollout that was already running when this instance started. The step
    /// machine reconciles itself against live device state on the normal pass, so all this adds is
    /// the record of what it found and a clean slate for the in-memory escalation timers.
    /// </summary>
    private async Task ReconcileOnResumeAsync(FirmwareRolloutPlan plan, CancellationToken cancellationToken)
    {
        if (_reconciledPlanId == plan.Id) return;
        _reconciledPlanId = plan.Id;

        _escalatedAt.Clear();
        _sshUnconfirmedAt.Clear();
        _commandWaitSince.Clear();
        _urlRefused.Clear();
        _offlineAtTurnSince.Clear();

        var document = ParseDocument(plan);
        var settings = await _repositories.UseAsync((r, c) => r.GetSettingsAsync(c), cancellationToken);
        var spacing = ResolvedSpacing.For(settings.SpacingProfile, settings.AdvancedSpacingJson);
        RolloutPlanner.ComputeTimeline(document, spacing);
        plan.PlanJson = JsonSerializer.Serialize(document);
        await PersistPlanAsync(plan, cancellationToken);

        var steps = await _repositories.UseAsync((r, c) => r.GetStepsAsync(plan.Id, c), cancellationToken);
        var inFlight = steps.Where(IsInFlight).ToList();
        if (inFlight.Count == 0) return;

        _logger.LogInformation(
            "Resuming firmware rollout {Id} on site {Site} with {Count} device(s) mid-cycle: {Devices}",
            plan.Id, _siteSlug, inFlight.Count, string.Join(", ", inFlight.Select(s => $"{s.DeviceName} ({s.State})")));
    }

    // --- Helpers -------------------------------------------------------------------------------

    /// <summary>How long a failed SSH upgrade waits for UniFi to show the device flashing.</summary>
    internal TimeSpan SshDropSettleWindow { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// How long a pasted build whose SSH session dropped waits for the device to show the upgrade before
    /// the Console is sent the same link. A device can keep reporting Connected while it writes the image:
    /// drop to offline took 55 s to 2 min on U7 models, so the hold leaves a minute over the slowest.
    /// </summary>
    internal TimeSpan SshDropHold { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// <see cref="SshUpgradeAsync"/>, except that a session the device closed mid-command
    /// (<see cref="Ssh.SshFailureSummary.IsSessionDropped"/>) is not judged here: it returns accepted with
    /// <c>Dropped</c> set, and the step watch decides from what the device does next. Used where a later
    /// fallback or failure already covers a command that never took; a rollback keeps the immediate check.
    /// </summary>
    private async Task<(FirmwareCommandResult Result, bool Dropped)> SshUpgradeDeferringDropAsync(
        FirmwareRolloutStep step, string host, string url, CancellationToken cancellationToken)
    {
        var result = await _commands.TriggerSshUpgradeAsync(
            step.DeviceMac, host, url, StepRole(step), SshUpgradesAsGateway(step), cancellationToken);
        if (!result.IsOk && !string.IsNullOrWhiteSpace(host) && Ssh.SshFailureSummary.IsSessionDropped(result.Message))
        {
            _logger.LogInformation(
                "The SSH session to {Device} on site {Site} closed mid-command ({Message}); watching it for the upgrade",
                step.DeviceName, _siteSlug, result.Message);
            return (FirmwareCommandResult.Ok(result.Message), true);
        }
        return (result.IsOk ? result : await SettleSshFailureAsync(step, host, result, cancellationToken), false);
    }

    /// <summary>
    /// The Console command for a step: the plan's image first, then the Console's own build (never for a
    /// build chosen by hand), then the step's image URL. Url is that last link when it was needed, for a
    /// caller that may still try it over SSH.
    /// </summary>
    private async Task<(FirmwareCommandResult Result, string? Url)> CommandOverConsoleAsync(
        RolloutPlanDocument document, FirmwareRolloutStep step, string? planned, PlanTargetImage? image,
        bool preferConsoleCached, CancellationToken cancellationToken, bool allowConsoleBuild = true)
    {
        var result = string.IsNullOrWhiteSpace(planned) || preferConsoleCached
            ? await _commands.TriggerUpgradeAsync(step.DeviceMac, cancellationToken)
            : await _commands.TriggerExternalUpgradeAsync(step.DeviceMac, planned, cancellationToken);

        // A build Ubiquiti has since pulled 404s, so the console's own catalog is still the fallback.
        // Not for a build chosen by hand: the console would install its newest one instead.
        // Not before the console has staged the target either: the caller waits for that first.
        if (!result.IsOk && !string.IsNullOrWhiteSpace(planned) && !preferConsoleCached && image?.Pinned != true)
        {
            if (!allowConsoleBuild) return (result, planned);
            result = await _commands.TriggerUpgradeAsync(step.DeviceMac, cancellationToken);
        }

        if (result.IsOk) return (result, null);
        var url = planned ?? await StepImageUrlAsync(document, step, cancellationToken);
        if (url != null)
            result = await _commands.TriggerExternalUpgradeAsync(step.DeviceMac, url, cancellationToken);
        return (result, url);
    }

    /// <summary>
    /// A pasted build's SSH session dropped and the device showed no upgrade within <see cref="SshDropHold"/>:
    /// the Console gets the same command a failed SSH install sends it at once, and the step carries on from it.
    /// </summary>
    private async Task CommandAfterUnconfirmedSshAsync(
        RolloutPlanDocument document, List<FirmwareRolloutStep> steps, FirmwareRolloutStep step, CancellationToken cancellationToken)
    {
        var image = document.TargetImages
            .FirstOrDefault(i => string.Equals(i.Mac, step.DeviceMac, StringComparison.OrdinalIgnoreCase));
        var planned = image != null && NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.SameBuild(image.Version, step.ToVersion)
            ? image.Url
            : null;
        var preferConsoleCached = string.Equals(step.DeviceType, "cellularmodem", StringComparison.OrdinalIgnoreCase);

        _logger.LogWarning(
            "{Device} on site {Site} showed no upgrade {Hold} after its SSH session closed; trying the Console with the same link",
            step.DeviceName, _siteSlug, SshDropHold);
        var (result, _) = await CommandOverConsoleAsync(document, step, planned, image, preferConsoleCached, cancellationToken);
        if (!result.IsOk)
        {
            CloseStepWindows(step);
            await FailStepAsync(document, steps, step,
                $"The upgrade could not be started: {result.Message ?? "no path accepted the command"}", cancellationToken);
            return;
        }

        step.CommandedAt = Now;
        await PersistStepAsync(step, cancellationToken);
        _logger.LogInformation("Commanded {Device} ({Model}) on site {Site} to upgrade to {Version} over the Console",
            step.DeviceName, step.Model, _siteSlug, step.ToVersion);
    }

    /// <summary>
    /// Runs the SSH upgrade, reading a dropped session as accepted when UniFi then reports the
    /// device Upgrading or offline: an AP or switch closes the session itself once it starts to
    /// flash, and UniFi can take some seconds to say so.
    /// </summary>
    private async Task<FirmwareCommandResult> SshUpgradeAsync(
        FirmwareRolloutStep step, string host, string url, CancellationToken cancellationToken)
    {
        var result = await _commands.TriggerSshUpgradeAsync(
            step.DeviceMac, host, url, StepRole(step), SshUpgradesAsGateway(step), cancellationToken);
        return result.IsOk ? result : await SettleSshFailureAsync(step, host, result, cancellationToken);
    }

    /// <summary>
    /// A failed SSH upgrade read as accepted when UniFi reports the device Upgrading or offline within
    /// <see cref="SshDropSettleWindow"/>; otherwise the failure stands.
    /// </summary>
    private async Task<FirmwareCommandResult> SettleSshFailureAsync(
        FirmwareRolloutStep step, string host, FirmwareCommandResult result, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(host))
            return result;

        // Wall-clock: this waits on UniFi inside one tick, not across ticks.
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var seen = (await _observer.ObserveAsync(cancellationToken))
                .FirstOrDefault(o => string.Equals(o.Mac, step.DeviceMac, StringComparison.OrdinalIgnoreCase));
            if (seen != null && (seen.State == (int)NetworkOptimizer.UniFi.Models.UniFiDeviceState.Upgrading
                || UniFiDeviceStateMap.ToStatus(seen.State).Kind == DeviceStatusKind.Offline))
            {
                _logger.LogInformation(
                    "The SSH session to {Device} on site {Site} ended ({Message}), but UniFi reports it {State}; the command took",
                    step.DeviceName, _siteSlug, result.Message, UniFiDeviceStateMap.ToStatus(seen.State).Label);
                return FirmwareCommandResult.Ok(result.Message);
            }

            if (waited.Elapsed >= SshDropSettleWindow)
                return result;
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
        }
    }

    /// <summary>
    /// The image a retry installs: only ever the step's own target. The plan's captured image comes
    /// first (a pasted build, or a shared build newer than the Console offers), then the Console's
    /// catalog entry, used only when it names that same version - the catalog lists one build per
    /// model, which can be older than the target. Null when neither matches.
    /// </summary>
    private async Task<string?> StepImageUrlAsync(
        RolloutPlanDocument document, FirmwareRolloutStep step, CancellationToken cancellationToken)
    {
        var image = document.TargetImages.FirstOrDefault(i =>
            string.Equals(i.Mac, step.DeviceMac, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(i.Url)
            && VersionsMatch(i.Version, step.ToVersion));
        if (image != null)
            return image.Url;

        var entry = await ResolveCatalogEntryAsync(step.Model, cancellationToken);
        return entry != null && VersionsMatch(entry.Version, step.ToVersion) ? entry.Url : null;
    }

    private async Task<UniFiFirmwareCatalogEntry?> ResolveCatalogEntryAsync(string model, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(model)) return null;

        await RefreshCatalogAsync(force: false, cancellationToken);
        var entry = _catalog.FirstOrDefault(e =>
            string.Equals(e.BaseModel, model, StringComparison.OrdinalIgnoreCase)
            || string.Equals(e.Device, model, StringComparison.OrdinalIgnoreCase));
        return string.IsNullOrWhiteSpace(entry?.Url) ? null : entry;
    }

    private async Task RefreshCatalogAsync(bool force, CancellationToken cancellationToken)
    {
        if (!force && Now - _catalogReadAt < CatalogCacheTtl && _catalog.Count > 0)
            return;

        _catalog = await _commands.CheckForUpdatesAsync(cancellationToken);
        _catalogReadAt = Now;
    }

    private TimeSpan GapBefore(List<FirmwareRolloutStep> waveSteps, FirmwareRolloutSettings settings)
    {
        var spacing = ResolvedSpacing.For(settings.SpacingProfile, settings.AdvancedSpacingJson);
        var seconds = waveSteps
            .Select(s => FirmwareDeviceTypes.Parse(s.DeviceType) switch
            {
                DeviceType.Gateway => spacing.GatewayGapSeconds,
                DeviceType.Switch => spacing.SwitchGapSeconds,
                _ => spacing.ApGapSeconds,
            })
            .DefaultIfEmpty(spacing.ApGapSeconds)
            .Max();
        return TimeSpan.FromSeconds(seconds);
    }

    private static int OfflineBudgetSecondsFor(RolloutPlanDocument document, FirmwareRolloutStep step)
    {
        var planned = document.Waves
            .SelectMany(w => w.Steps)
            .FirstOrDefault(s => string.Equals(s.Mac, step.DeviceMac, StringComparison.OrdinalIgnoreCase));
        if (planned is { OfflineBudgetSeconds: > 0 })
            return planned.OfflineBudgetSeconds;

        var type = FirmwareDeviceTypes.Parse(step.DeviceType);
        return FirmwareTimingEstimator.OfflineBudgetSeconds(
            FirmwareTimingEstimator.Classify(type, step.Model, step.Model));
    }

    /// <summary>How long a wave waits on an offline AP before it is skipped as the last one up.</summary>
    internal static readonly TimeSpan LastApHoldTimeout = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Whether commanding this wave leaves no AP on the site online. False on plans without the
    /// site's AP list, and while the Console is dark: nothing it says can be judged then.
    /// </summary>
    private static bool TakesLastApUp(
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> steps,
        List<FirmwareRolloutStep> waveSteps,
        Dictionary<string, RolloutDeviceObservation> byMac)
    {
        if (document.SiteApMacs.Count < 2 || byMac.Count == 0)
            return false;

        var going = waveSteps.Where(IsAccessPointStep)
            .Concat(steps.Where(IsInFlight))
            .Select(s => s.DeviceMac)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!waveSteps.Any(IsAccessPointStep))
            return false;

        return !document.SiteApMacs.Any(mac => !going.Contains(mac)
            && byMac.TryGetValue(mac, out var seen)
            && seen.State != (int)NetworkOptimizer.UniFi.Models.UniFiDeviceState.Disconnected);
    }

    /// <summary>
    /// Whether a device still to be commanded in this wave sits, on the live uplink tree, above a
    /// device that is in flight or cooling down. Only ever adds a hold on top of the plan's own
    /// overlap rules, and only while that step is moving.
    /// </summary>
    private bool HoldsALiveAncestor(
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> waveSteps,
        List<FirmwareRolloutStep> steps,
        Dictionary<string, RolloutDeviceObservation> byMac)
    {
        var starting = waveSteps
            .Where(s => s.State is FirmwareRolloutStepState.Pending or FirmwareRolloutStepState.Held)
            .Select(s => s.DeviceMac)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var moving = steps.Where(s => HoldsWaves(document, s)).ToList();
        if (starting.Count == 0 || moving.Count == 0 || byMac.Count == 0)
            return false;

        var parents = RolloutDarkSet.ParentMap(byMac.Values);
        foreach (var step in moving)
        {
            // ChainToRoot stops at a cycle; index 0 is the device itself.
            var above = RolloutDarkSet.ChainToRoot(step.DeviceMac, parents).Skip(1).FirstOrDefault(starting.Contains);
            if (above == null) continue;

            _logger.LogDebug(
                "Holding wave {Wave} on site {Site}: {Above} is now upstream of {Device}, which is {State}",
                waveSteps[0].Wave, _siteSlug, above, step.DeviceName, step.State);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Steps commanded since <paramref name="since"/> that sit above <paramref name="step"/>: the
    /// gateway, anything on its live uplink chain, and its planned uplink chain within the plan.
    /// </summary>
    private List<FirmwareRolloutStep> UpstreamStepsCommandedSince(
        RolloutPlanDocument document, List<FirmwareRolloutStep> steps, FirmwareRolloutStep step, DateTime since)
    {
        var upstream = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_observed.Count > 0)
        {
            // ChainToRoot stops at a cycle; index 0 is the device itself.
            foreach (var mac in RolloutDarkSet.ChainToRoot(step.DeviceMac, RolloutDarkSet.ParentMap(_observed.Values)).Skip(1))
                upstream.Add(mac);
        }
        var walked = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { step.DeviceMac };
        for (var planned = PlannedStep(document, step.DeviceMac); planned?.UplinkMac is string uplink && walked.Add(uplink);)
        {
            upstream.Add(uplink);
            planned = PlannedStep(document, uplink);
        }

        return steps
            .Where(s => s.Id != step.Id
                && s.CommandedAt is DateTime commanded && commanded >= since
                && (IsGatewayStep(s) || upstream.Contains(s.DeviceMac)))
            .ToList();
    }

    /// <summary>
    /// The wave's Pending steps to command on this pass. A step waits while a device in flight is
    /// now above it (one planned with no uplink can be back under a switch that is rebooting), or
    /// while a device below it in this same wave is still to go, so the lower one goes first
    /// (mesh APs can re-mesh onto each other after planning). AP and switch counts stay within
    /// what the caps leave.
    /// </summary>
    private List<FirmwareRolloutStep> CommandableNow(
        RolloutPlanDocument document,
        List<FirmwareRolloutStep> waveSteps,
        List<FirmwareRolloutStep> steps,
        Dictionary<string, RolloutDeviceObservation> byMac,
        int apBudget,
        int switchBudget)
    {
        var pending = waveSteps.Where(s => s.State == FirmwareRolloutStepState.Pending).ToList();
        var parents = byMac.Count > 0 ? RolloutDarkSet.ParentMap(byMac.Values) : null;
        var moving = steps.Where(s => HoldsWaves(document, s)).Select(s => s.DeviceMac)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // ChainToRoot stops at a cycle; index 0 is the device itself.
        var above = parents == null
            ? new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            : pending.ToDictionary(s => s.DeviceMac,
                s => RolloutDarkSet.ChainToRoot(s.DeviceMac, parents).Skip(1).ToList(),
                StringComparer.OrdinalIgnoreCase);

        var result = new List<FirmwareRolloutStep>();
        foreach (var step in pending)
        {
            if (above.TryGetValue(step.DeviceMac, out var chain))
            {
                if (chain.Any(moving.Contains)) continue;
                // Two devices each above the other (a passing uplink loop) hold neither.
                if (pending.Any(other => other.Id != step.Id
                    && above.TryGetValue(other.DeviceMac, out var otherChain)
                    && otherChain.Contains(step.DeviceMac, StringComparer.OrdinalIgnoreCase)
                    && !chain.Contains(other.DeviceMac, StringComparer.OrdinalIgnoreCase)))
                {
                    continue;
                }
            }

            var type = FirmwareDeviceTypes.Parse(step.DeviceType);
            if (type == DeviceType.AccessPoint)
            {
                if (apBudget <= 0) continue;
                apBudget--;
            }
            else if (type == DeviceType.Switch)
            {
                if (switchBudget <= 0) continue;
                switchBudget--;
            }
            result.Add(step);
        }
        return result;
    }

    private static int InFlightCount(IEnumerable<FirmwareRolloutStep> steps, DeviceType type) =>
        steps.Count(s => FirmwareDeviceTypes.Parse(s.DeviceType) == type);

    private static bool IsGatewayStep(FirmwareRolloutStep step) =>
        FirmwareDeviceTypes.Parse(step.DeviceType) == DeviceType.Gateway;

    private static bool IsAccessPointStep(FirmwareRolloutStep step) =>
        FirmwareDeviceTypes.Parse(step.DeviceType) == DeviceType.AccessPoint;

    /// <summary>
    /// Opens the alert windows an in-flight step needs. A gateway that is not the console (a UXG
    /// behind a separate Console) upgrades as an ordinary device step, so the console-cycle and
    /// OS-cycle windows only the console's own steps open never open for it - yet its reboot takes
    /// every device reached through it dark, and WAN with it. Both are opened here instead.
    /// Any other step also opens a window for each device its reboot hides from the console, marks
    /// each probe vantage it cuts off from the gateway, and opens the carrier window of each device
    /// it cuts off from the gateway, for a cellular modem's WAN (<see cref="RolloutDarkSet"/>).
    /// </summary>
    private async Task OpenStepWindowsAsync(
        FirmwareRolloutStep step, IReadOnlyDictionary<string, RolloutDeviceObservation> byMac, CancellationToken cancellationToken)
    {
        _suppression.Refresh(_siteSlug, step.DeviceMac, Now);
        if (IsGatewayStep(step))
        {
            _suppression.RefreshConsoleCycle(_siteSlug, Now);
            _suppression.RefreshOsCycle(_siteSlug, Now);
            return;
        }

        // Read only for a cellular modem that carries a WAN; cheap for every other device.
        _suppression.RefreshCarrier(_siteSlug, step.DeviceMac, Now);
        await RefreshDarkWindowsAsync(step, byMac, cancellationToken);
    }

    /// <summary>
    /// Refreshes the windows for everything the step takes dark, from the console's uplink tree
    /// and where the observers sit on it, plus whatever it was seen to take dark earlier in the
    /// cycle. Purely additive to alert suppression, and best effort: any failure leaves the
    /// step's own window as it was.
    /// </summary>
    private async Task RefreshDarkWindowsAsync(
        FirmwareRolloutStep step, IReadOnlyDictionary<string, RolloutDeviceObservation> byMac, CancellationToken cancellationToken)
    {
        try
        {
            if (!_darkOfStep.TryGetValue(step.DeviceMac, out var dark))
            {
                dark = (new HashSet<string>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                _darkOfStep[step.DeviceMac] = dark;
            }

            var devices = byMac.Values.ToList();

            // Before the observer lookup, which calls the console: a cellular modem behind the step loses its WAN
            // tunnel to the gateway, and that window must not depend on the console answering.
            dark.Carriers.UnionWith(RolloutDarkSet.DevicesCutOffFromGateway(step.DeviceMac, devices));
            foreach (var mac in dark.Carriers)
                _suppression.RefreshCarrier(_siteSlug, mac, Now);

            var positions = _observerLocator == null
                ? RolloutObserverPositions.ConsoleAtRoot
                : await _observerLocator.LocateAsync(devices, cancellationToken);
            var wiredInfrastructure = !IsAccessPointStep(step);

            var before = (dark.Devices.Count, dark.Vantages.Count, dark.Carriers.Count);
            dark.Devices.UnionWith(RolloutDarkSet.DevicesDarkenedBy(step.DeviceMac, wiredInfrastructure, devices, positions));

            var parents = RolloutDarkSet.ParentMap(devices);
            var gatewayMac = devices.FirstOrDefault(d => d.IsGateway)?.Mac;
            foreach (var (vantage, attach) in positions.VantageAttachMacs)
            {
                if (RolloutDarkSet.VantageDarkenedBy(step.DeviceMac, wiredInfrastructure, attach, gatewayMac, parents))
                    dark.Vantages.Add(vantage);
            }

            string Label(string mac) => byMac.TryGetValue(mac, out var seen) && !string.IsNullOrEmpty(seen.Name) ? seen.Name : mac;
            if (before != (dark.Devices.Count, dark.Vantages.Count, dark.Carriers.Count))
                _logger.LogDebug(
                    "Step {Device} on site {Site} takes {Devices} device(s) dark [{Dark}], cuts off vantage(s) [{CutOff}], and cuts off from the gateway [{Carriers}]",
                    step.DeviceName, _siteSlug, dark.Devices.Count,
                    string.Join(", ", dark.Devices.Select(Label).OrderBy(n => n, StringComparer.OrdinalIgnoreCase)),
                    string.Join(", ", dark.Vantages),
                    string.Join(", ", dark.Carriers.Select(Label).OrderBy(n => n, StringComparer.OrdinalIgnoreCase)));

            foreach (var mac in dark.Devices)
                _suppression.RefreshDark(_siteSlug, mac, Now);
            foreach (var vantage in dark.Vantages)
                _suppression.RefreshWanDark(_siteSlug, vantage, Now);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Dark-set alert windows for {Mac} on site {Site} not refreshed", step.DeviceMac, _siteSlug);
        }
    }

    /// <summary>
    /// Logs, per planned step, what its reboot would take dark - the same calculation an in-flight
    /// step runs, against the same device list and observer placement. A plan nobody starts is
    /// then enough to check the dark sets on a live site. Debug-only: the placement costs console
    /// calls, and none are spent where nothing would be written.
    /// </summary>
    /// <param name="steps">The plan's steps.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// True when there is nothing left to write: the lines went out, or debug is off. False when
    /// the console did not answer, so the caller can try again.
    /// </returns>
    private async Task<bool> LogPlannedDarkSetsAsync(IEnumerable<FirmwareRolloutStep> steps, CancellationToken cancellationToken)
    {
        if (!_logger.IsEnabled(LogLevel.Debug)) return true;

        try
        {
            var devices = await _observer.ObserveAsync(cancellationToken);
            if (devices.Count == 0) return false;

            var positions = _observerLocator == null
                ? RolloutObserverPositions.ConsoleAtRoot
                : await _observerLocator.LocateAsync(devices, cancellationToken);
            var parents = RolloutDarkSet.ParentMap(devices);
            var gatewayMac = devices.FirstOrDefault(d => d.IsGateway)?.Mac;
            var names = devices.ToDictionary(d => d.Mac, d => d.Name, StringComparer.OrdinalIgnoreCase);
            string Label(string mac) => names.TryGetValue(mac, out var name) && !string.IsNullOrEmpty(name) ? name : mac;

            foreach (var step in steps.Where(s => s.State != FirmwareRolloutStepState.SkippedExcluded))
            {
                if (IsGatewayStep(step))
                {
                    _logger.LogDebug(
                        "Planned dark set on site {Site}: {Device} is the gateway - every device and every WAN vantage, by the console and OS cycle windows",
                        _siteSlug, step.DeviceName);
                    continue;
                }

                var wiredInfrastructure = !IsAccessPointStep(step);
                var dark = RolloutDarkSet.DevicesDarkenedBy(step.DeviceMac, wiredInfrastructure, devices, positions);
                var cutOff = positions.VantageAttachMacs
                    .Where(v => RolloutDarkSet.VantageDarkenedBy(step.DeviceMac, wiredInfrastructure, v.Value, gatewayMac, parents))
                    .Select(v => v.Key)
                    .ToList();
                var fromGateway = RolloutDarkSet.DevicesCutOffFromGateway(step.DeviceMac, devices);

                _logger.LogDebug(
                    "Planned dark set on site {Site}: {Device} ({Type}) takes {Count} of {Total} device(s) dark [{Dark}] and cuts off vantage(s) [{CutOff}] of [{Vantages}], and cuts off from the gateway [{FromGateway}]; console at {Console} (unlocated: {Unlocated})",
                    _siteSlug, step.DeviceName, step.DeviceType, dark.Count, devices.Count - 1,
                    string.Join(", ", dark.Select(Label).OrderBy(n => n, StringComparer.OrdinalIgnoreCase)),
                    string.Join(", ", cutOff),
                    string.Join(", ", positions.VantageAttachMacs.Select(v => $"{v.Key}@{(v.Value == null ? "?" : Label(v.Value))}")),
                    string.Join(", ", fromGateway.Select(Label).OrderBy(n => n, StringComparer.OrdinalIgnoreCase)),
                    positions.ConsoleAttachMac == null ? "root" : Label(positions.ConsoleAttachMac),
                    positions.ConsoleUnlocated);
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Done as far as the caller is concerned: a failure that is not the console being
            // silent would repeat on every tick.
            _logger.LogDebug(ex, "Planned dark sets on site {Site} not logged", _siteSlug);
            return true;
        }
    }

    /// <summary>
    /// Ends a settled step's own window. The windows of what it took dark are left to lapse: the
    /// device reporting back says nothing about when the devices behind it re-inform.
    /// </summary>
    private void CloseStepWindows(FirmwareRolloutStep step)
    {
        _suppression.Clear(_siteSlug, step.DeviceMac);
        // A step that went down leaves its WAN to lapse (the carrier attach outlasts the return);
        // one that never went down took no WAN with it.
        if (step.WentDownAt == null)
            _suppression.ClearCarrier(_siteSlug, step.DeviceMac);
        _darkOfStep.Remove(step.DeviceMac);
    }

    /// <summary>
    /// Stops the AP Agent on an access point about to flash, and opens the hold that keeps its
    /// supervisor from redeploying mid-upgrade. Best effort: the stop is a precaution, not a
    /// precondition, so the upgrade proceeds whatever happens here.
    /// </summary>
    private async Task HoldApAgentAsync(FirmwareRolloutStep step, CancellationToken cancellationToken)
    {
        if (!IsAccessPointStep(step)) return;

        _suppression.RefreshAgentHold(_siteSlug, step.DeviceMac, Now);
        if (_apAgents == null) return;

        try
        {
            var agents = _apAgents.GetFor(_siteSlug);
            if (!await agents.IsSiteEnabledAsync()) return;

            var result = await agents.RemoveAsync(step.DeviceMac, cancellationToken);
            if (!result.Success)
            {
                _logger.LogInformation("AP Agent could not be stopped on {Device} before its upgrade: {Error}",
                    step.DeviceName, result.Error);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "AP Agent could not be stopped on {Device} before its upgrade", step.DeviceName);
        }
    }

    /// <summary>
    /// Whether the SSH path takes the UniFi OS gateway command. Legacy USG models (UGW*) predate
    /// UniFi OS and upgrade with <c>upgrade</c> like an AP.
    /// </summary>
    /// <summary>
    /// Whether the SSH upgrade treats the device as a UniFi OS gateway. An Express (UX, UX7) adopted as an AP
    /// is still one, so it takes firmware as it does when it is the gateway.
    /// </summary>
    private static bool SshUpgradesAsGateway(FirmwareRolloutStep step) =>
        (IsGatewayStep(step) && step.Model?.StartsWith("UGW", StringComparison.OrdinalIgnoreCase) != true)
        || NetworkOptimizer.UniFi.UniFiProductDatabase.IsCloudGateway(step.Model, null);

    private static DeviceType StepRole(FirmwareRolloutStep step) => FirmwareDeviceTypes.Parse(step.DeviceType);

    private static TimeSpan CoolDownFor(FirmwareRolloutStep step) =>
        IsGatewayStep(step) ? GatewayCoolDown : CoolDown;

    private static bool IsCanary(RolloutPlanDocument document, string mac) =>
        document.Waves.SelectMany(w => w.Steps)
            .Any(s => string.Equals(s.Mac, mac, StringComparison.OrdinalIgnoreCase) && s.IsCanary);

    private static PlanWaveStep? PlannedStep(RolloutPlanDocument document, string mac) =>
        document.Waves.SelectMany(w => w.Steps)
            .FirstOrDefault(s => string.Equals(s.Mac, mac, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether the device rides a wireless mesh backhaul, when planned or now.</summary>
    private static bool IsMeshUplinked(
        RolloutPlanDocument document, FirmwareRolloutStep step, RolloutDeviceObservation? observation) =>
        observation?.WirelessUplink == true || PlannedStep(document, step.DeviceMac)?.WirelessUplink == true;

    /// <summary>
    /// Whether a device not yet commanded cannot take the command: Disconnected, or an AP (or mesh
    /// device) Isolated, which has no uplink and is searching for a mesh parent. Heartbeat Missed
    /// stays commandable: a device in it usually still upgrades.
    /// </summary>
    private static bool IsOfflineAtTurn(
        RolloutPlanDocument document, FirmwareRolloutStep step, RolloutDeviceObservation observation) =>
        observation.State == (int)UniFiDeviceState.Disconnected
        || (observation.State == (int)UniFiDeviceState.Isolated
            && (IsAccessPointStep(step) || IsMeshUplinked(document, step, observation)));

    /// <summary>
    /// A mesh device that drops its backhaul to flash reports Isolated or Incorrect Topology rather
    /// than Offline. Wired devices are left out: for them Isolated after a command is not a reboot,
    /// and reading it as one would skip the SSH retry for a command that was never taken.
    /// </summary>
    private static bool LostItsMesh(
        RolloutPlanDocument document, FirmwareRolloutStep step, RolloutDeviceObservation observation) =>
        observation.State is (int)UniFiDeviceState.Isolated or (int)UniFiDeviceState.IncorrectTopology
        && IsMeshUplinked(document, step, observation);

    /// <summary>
    /// Whether a mesh device now uplinks through a different parent than it did when the plan was
    /// built. Both ends must be known: a missing live uplink is no evidence of a move.
    /// </summary>
    private static bool ReMeshed(
        RolloutPlanDocument document, FirmwareRolloutStep step, RolloutDeviceObservation? observation)
    {
        if (observation?.UplinkMac is not string live || !IsMeshUplinked(document, step, observation))
            return false;
        var planned = PlannedStep(document, step.DeviceMac)?.UplinkMac;
        return planned != null && !string.Equals(planned, live, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Model family of a step, the key the planner pairs a canary with its peers on. The raw SKU
    /// is not: the same device in another shell has its own code but shares the canary.
    /// </summary>
    private static Func<FirmwareRolloutStep, string> FamilyLookup(RolloutPlanDocument document)
    {
        var displayModels = document.Waves.SelectMany(w => w.Steps)
            .GroupBy(s => s.Mac, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().DisplayModel, StringComparer.OrdinalIgnoreCase);
        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        return step =>
        {
            if (known.TryGetValue(step.DeviceMac, out var cached)) return cached;
            // An empty display name would come back as the family of every unknown code alike.
            var display = displayModels.GetValueOrDefault(step.DeviceMac);
            var family = NetworkOptimizer.UniFi.UniFiProductDatabase.GetModelFamily(
                step.Model, string.IsNullOrWhiteSpace(display) ? null : display);
            return known[step.DeviceMac] = string.IsNullOrWhiteSpace(family) ? step.Model : family;
        };
    }

    /// <summary>
    /// Version equality across the two spellings the console and the feed use. Whitespace and a
    /// leading "v" differ between sources for the same build.
    /// </summary>
    private static bool VersionsMatch(string? left, string? right) =>
        NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.SameBuild(left, right);

    private static RolloutPlanDocument ParseDocument(FirmwareRolloutPlan plan) => RolloutPlanDocument.Parse(plan.PlanJson);

    private static RolloutResourceStats? ParseStats(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<RolloutResourceStats>(json); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// What the two console-level updates did, for the completion alert. Only outcomes a reader
    /// would act on or be surprised by earn a sentence.
    /// </summary>
    /// <summary>Alert copy shows the short version (8.0.1, not 8.0.1.19967).</summary>
    private static string? ShortVersion(string? version) =>
        NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.ShortOrNull(version);

    internal static string ConsoleUpdateSummary(RolloutPlanDocument document)
    {
        var parts = new List<string>();

        switch (document.NetworkAppUpdate.Outcome)
        {
            case "updated": parts.Add("The UniFi Network application was updated."); break;
            case "stuck": parts.Add("The UniFi Network application did not come back after its update."); break;
            case "refused": parts.Add(NetworkAppRefusedSummary(document)); break;
        }

        switch (document.UniFiOsUpdate.Outcome)
        {
            case "updated":
                parts.Add($"The Console was updated to UniFi OS {ShortVersion(document.UniFiOsUpdate.TargetVersion) ?? "its newest build"}.");
                break;
            case "unchanged":
                parts.Add($"The Console accepted UniFi OS {ShortVersion(document.UniFiOsUpdate.TargetVersion) ?? "its newest build"} but is still offering it.");
                break;
            case "stuck":
                parts.Add("The Console has not answered since its UniFi OS update.");
                break;
            case "refused":
                parts.Add(UniFiOsRefusedSummary(document));
                break;
        }

        return parts.Count == 0 ? "" : " " + string.Join(" ", parts);
    }

    /// <summary>The step error when a planned Network build is neither offered nor downloadable.</summary>
    internal static string NetworkAppNoDownloadError(string? version) =>
        $"The Console is not offering UniFi Network {ShortVersion(version) ?? version}, and no download for this Console's platform is known, so it was not installed.";

    /// <summary>The Network refusal with its reason when one was recorded, for the completion alert.</summary>
    internal static string NetworkAppRefusedSummary(RolloutPlanDocument document)
    {
        var state = document.NetworkAppUpdate;
        var version = ShortVersion(state.TargetVersion) ?? state.TargetVersion;
        var reason = state.Error == NetworkAppNoDownloadError(state.TargetVersion)
            ? "the Console is not offering it, and no download for this Console's platform is known"
            : state.Error?.Trim();
        if (string.IsNullOrWhiteSpace(reason)) return $"UniFi Network {version} was not installed.";
        return $"UniFi Network {version} was not installed: {reason}{(reason.EndsWith('.') ? "" : ".")}";
    }

    /// <summary>
    /// The Network refusal as the report states it: the no-download reason is already a full
    /// sentence, anything else reads as the alert does.
    /// </summary>
    internal static string NetworkAppRefusedIssue(RolloutPlanDocument document)
    {
        var state = document.NetworkAppUpdate;
        return state.Error == NetworkAppNoDownloadError(state.TargetVersion)
            ? state.Error
            : NetworkAppRefusedSummary(document);
    }

    /// <summary>The refusal with its reason when one was recorded, for the alert and the report alike.</summary>
    internal static string UniFiOsRefusedSummary(RolloutPlanDocument document)
    {
        var error = document.UniFiOsUpdate.Error;
        return string.IsNullOrWhiteSpace(error)
            ? "The Console would not take its UniFi OS update."
            : $"The Console would not take its UniFi OS update: {error}";
    }

    private async Task PersistDocumentAsync(
        FirmwareRolloutPlan plan, RolloutPlanDocument document, CancellationToken cancellationToken)
    {
        plan.PlanJson = JsonSerializer.Serialize(document);
        await PersistPlanAsync(plan, cancellationToken);
    }

    private Task PersistPlanAsync(FirmwareRolloutPlan plan, CancellationToken cancellationToken) =>
        _repositories.UseAsync((r, c) => r.UpdatePlanAsync(plan, c), cancellationToken);

    private Task PersistStepAsync(FirmwareRolloutStep step, CancellationToken cancellationToken) =>
        _repositories.UseAsync((r, c) => r.UpdateStepAsync(step, c), cancellationToken);

    private async Task PublishAsync(
        int planId,
        string eventType,
        AlertSeverity severity,
        string title,
        string message,
        string? deviceMac,
        string? deviceName,
        CancellationToken cancellationToken)
    {
        await _eventBus.PublishAsync(new AlertEvent
        {
            EventType = eventType,
            Source = RolloutAlerts.Source,
            Severity = severity,
            Title = title,
            Message = message,
            DeviceId = deviceMac,
            DeviceName = deviceName,
            SourceUrl = RolloutAlerts.PlanUrl(planId),
        }, cancellationToken);
    }
}
