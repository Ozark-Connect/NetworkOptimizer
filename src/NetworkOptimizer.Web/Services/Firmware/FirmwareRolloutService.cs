using System.Text.Json;
using NetworkOptimizer.Storage.Interfaces;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.Gates;
using NetworkOptimizer.Web.Services.Identity;

namespace NetworkOptimizer.Web.Services.Firmware;

/// <inheritdoc />
/// <remarks>
/// Thin over the pieces that already exist: the planner builds the plan, the repository stores it,
/// and the site's executor runs it. The only judgement here is what a plan is allowed to be - one
/// at a time, something to upgrade, and the settings it was planned from persisted before it starts,
/// because the executor reads settings live rather than off the plan.
/// </remarks>
public class FirmwareRolloutService : IFirmwareRolloutService
{
    /// <summary>Least notice a manually planned window has to leave.</summary>
    private static readonly TimeSpan ManualWindowLead = TimeSpan.FromHours(1);

    private readonly IFirmwareRolloutRepository _repository;
    private readonly FirmwareRolloutOrchestrator _orchestrator;
    private readonly IFirmwareCommandClient _commands;
    private readonly IRolloutPlanningSource _planning;
    private readonly IReleaseMetadataSource _releaseMetadata;
    private readonly IAuditContext _audit;
    private readonly ICallerContext _caller;
    private readonly ISharedFirmwareCatalogRepository _sharedCatalog;
    private readonly UbiquitiReleaseFeedClient _feed;
    private readonly ILogger<FirmwareRolloutService> _logger;

    /// <param name="repository">This site's rollout store.</param>
    /// <param name="orchestrator">This site's executor.</param>
    /// <param name="commands">Firmware command surface (the catalog refresh and console reads).</param>
    /// <param name="planning">Topology, coverage, quiet window and rollback-image sources.</param>
    /// <param name="releaseMetadata">Publish dates and changelog links from the public feed.</param>
    /// <param name="audit">Audit detail for the gated writes.</param>
    /// <param name="caller">Who is asking, recorded as the plan's author.</param>
    /// <param name="sharedCatalog">The install-wide firmware build store (main database).</param>
    /// <param name="feed">Ubiquiti public release feed for GA fallback.</param>
    /// <param name="logger">Logger.</param>
    public FirmwareRolloutService(
        IFirmwareRolloutRepository repository,
        FirmwareRolloutOrchestrator orchestrator,
        IFirmwareCommandClient commands,
        IRolloutPlanningSource planning,
        IReleaseMetadataSource releaseMetadata,
        IAuditContext audit,
        ICallerContext caller,
        ISharedFirmwareCatalogRepository sharedCatalog,
        UbiquitiReleaseFeedClient feed,
        ILogger<FirmwareRolloutService> logger)
    {
        _repository = repository;
        _orchestrator = orchestrator;
        _commands = commands;
        _planning = planning;
        _releaseMetadata = releaseMetadata;
        _audit = audit;
        _caller = caller;
        _sharedCatalog = sharedCatalog;
        _feed = feed;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task<FirmwareRolloutSettings> GetSettingsAsync(CancellationToken cancellationToken = default) =>
        _repository.GetSettingsAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<RolloutPlanView?> GetActivePlanAsync(CancellationToken cancellationToken = default)
    {
        var plan = await _repository.GetActivePlanAsync(cancellationToken);
        if (plan == null) return null;

        var document = ParseDocument(plan);
        var steps = await _repository.GetStepsAsync(plan.Id, cancellationToken);

        return new RolloutPlanView
        {
            Id = plan.Id,
            Status = plan.Status,
            CreatedAt = plan.CreatedAt,
            CreatedBy = plan.CreatedBy,
            ScheduledStartAt = plan.ScheduledStartAt,
            StartedAt = plan.StartedAt,
            CompletedAt = plan.CompletedAt,
            Plan = document,
            Steps = steps.Select(s => ToView(s, document)).ToList(),
            HasReport = !string.IsNullOrEmpty(plan.ReportJson),
        };
    }

    /// <inheritdoc />
    public Task<string?> GetAutopilotHoldReasonAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(_orchestrator.AutopilotHoldReason);

    /// <inheritdoc />
    public async Task<List<RolloutPlanSummaryView>> GetPlanHistoryAsync(
        int limit = 20, CancellationToken cancellationToken = default)
    {
        var plans = await _repository.GetPlanHistoryAsync(limit, cancellationToken);
        return await SummarizeAsync(plans, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<RolloutHistoryPage> GetPlanHistoryPageAsync(int page, int pageSize, CancellationToken cancellationToken = default)
    {
        var size = Math.Max(1, pageSize);
        var total = await _repository.CountPlansAsync(cancellationToken);
        var plans = await _repository.GetPlanHistoryPageAsync((Math.Max(1, page) - 1) * size, size, cancellationToken);
        return new RolloutHistoryPage(await SummarizeAsync(plans, cancellationToken), total);
    }

    /// <summary>History rows. An aborted plan's steps say whether an admin stopped it, which the plan row does not.</summary>
    private async Task<List<RolloutPlanSummaryView>> SummarizeAsync(List<FirmwareRolloutPlan> plans, CancellationToken cancellationToken)
    {
        var rows = new List<RolloutPlanSummaryView>(plans.Count);
        foreach (var plan in plans)
        {
            var row = ToSummary(plan);
            if (plan.Status == FirmwareRolloutStatus.Aborted)
                row.StoppedByAdmin = (await _repository.GetStepsAsync(plan.Id, cancellationToken))
                    .Any(s => RolloutSkipReasons.IsAdminStop(s.State, s.Error));
            rows.Add(row);
        }
        return rows;
    }

    private static RolloutPlanSummaryView ToSummary(FirmwareRolloutPlan plan)
    {
        var document = ParseDocument(plan);
        var report = RolloutReport.Parse(plan.ReportJson);
        return new RolloutPlanSummaryView
        {
            Id = plan.Id,
            Status = plan.Status,
            CreatedAt = plan.CreatedAt,
            CreatedBy = plan.CreatedBy,
            ScheduledStartAt = plan.ScheduledStartAt,
            StartedAt = plan.StartedAt,
            CompletedAt = plan.CompletedAt,
            DeviceCount = RolloutScopeCopy.TotalScope(document),
            WaveCount = RolloutScopeCopy.TotalWaves(document),
            HasReport = report != null,
            HasSuccesses = report?.TotalUpgraded > 0,
            // A flagged device reads Partial here, as it does in the site's rollout status.
            HasFailures = report != null && (report.DevicesFailed > 0 || report.DevicesRolledBack > 0
                || report.Rows.Any(r => r.Outcome == RolloutOutcomes.Flagged)),
        };
    }

    /// <inheritdoc />
    public async Task<RolloutReportView?> GetReportAsync(int planId, CancellationToken cancellationToken = default)
    {
        var plan = await _repository.GetPlanAsync(planId, cancellationToken);
        if (plan == null) return null;

        var document = ParseDocument(plan);
        var steps = await _repository.GetStepsAsync(plan.Id, cancellationToken);

        return new RolloutReportView
        {
            PlanId = plan.Id,
            Status = plan.Status,
            StartedAt = plan.StartedAt,
            CompletedAt = plan.CompletedAt,
            IsReady = !string.IsNullOrEmpty(plan.ReportJson),
            ReportJson = EnrichReportJson(plan.ReportJson, document),
            Steps = steps.Select(s => ToView(s, document)).ToList(),
        };
    }

    /// <summary>
    /// Old reports never persisted the console's identity, so the row Parse injects for the
    /// Network app update falls back to generic labels. The plan document carries the real name
    /// and model, so fill them in at read time and hand consumers the enriched JSON.
    /// </summary>
    private static string? EnrichReportJson(string? reportJson, RolloutPlanDocument document)
    {
        var report = RolloutReport.Parse(reportJson);
        var row = report?.Rows.FirstOrDefault(r => r.Name == "Console (UniFi Network)" && r.Model == "Console");
        if (row == null) return reportJson;

        if (!string.IsNullOrWhiteSpace(document.ConsoleName))
            row.Name = $"{document.ConsoleName} (UniFi Network)";
        if (!string.IsNullOrWhiteSpace(document.ConsoleModel))
            row.Model = UniFiProductDatabase.GetBestProductName(document.ConsoleModel, null);
        if (string.IsNullOrWhiteSpace(row.Mac) && !string.IsNullOrWhiteSpace(document.ConsoleMac))
            row.Mac = document.ConsoleMac;
        return JsonSerializer.Serialize(report);
    }

    /// <inheritdoc />
    public async Task<RolloutPreviewView> BuildPreviewAsync(
        FirmwareRolloutSettings settings, bool readOnly = false, RolloutBuildPin? pin = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        // Every step here is a console round trip, and on an agent-relayed site they are the whole
        // cost of opening the wizard. Timed individually so a slow preview names its own culprit.
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var (result, inputs) = await PlanAsync(settings, readOnly, pin, cancellationToken);
        var planMs = timer.ElapsedMilliseconds;
        var document = result.Document;
        var context = inputs.Context;
        // The console as the plan saw it, shared-catalog adoptions included. Re-reading /api/system
        // here would lose an adopted Network application update the console has not noticed yet.
        var console = inputs.Console;

        var channels = await _commands.GetChannelAvailabilityAsync(cancellationToken);
        var channelsMs = timer.ElapsedMilliseconds - planMs;
        var autoUpgrade = await _commands.GetAutoUpgradeEnabledAsync(cancellationToken);
        var autoUpgradeMs = timer.ElapsedMilliseconds - planMs - channelsMs;
        var active = await _repository.GetActivePlanAsync(cancellationToken);
        var window = await _planning.ProposeWindowAsync(
            context, document.TotalEstimatedSeconds, settings, WindowLead(settings), cancellationToken);
        var windowMs = timer.ElapsedMilliseconds - planMs - channelsMs - autoUpgradeMs;

        _logger.LogDebug(
            "Firmware Rollout preview built in {Total} ms: plan {Plan} ms, channels {Channels} ms, "
            + "auto-upgrade {Auto} ms, quiet window {Window} ms",
            timer.ElapsedMilliseconds, planMs, channelsMs, autoUpgradeMs, windowMs);

        var preview = new RolloutPreviewView
        {
            Plan = document,
            Steps = result.Steps.Select(s => ToView(s, document)).ToList(),
            ProposedWindow = window,
            Channels = channels,
            TotalDeviceCount = context.Devices.Count,
            UpgradableCount = result.Steps.Count(s => s.State != FirmwareRolloutStepState.SkippedExcluded),
            ExcludedCount = result.Steps.Count(s => s.State == FirmwareRolloutStepState.SkippedExcluded),
            Devices = context.Devices.Select(d => new RolloutDeviceView
            {
                Mac = d.Mac,
                Name = string.IsNullOrEmpty(d.Name) ? d.DisplayModel : d.Name,
                Model = d.Model,
                DisplayModel = string.IsNullOrEmpty(d.DisplayModel) ? d.Model : d.DisplayModel,
                DeviceType = FirmwareDeviceTypes.Code(d.Type),
                CurrentVersion = d.FromVersion,
                TargetVersion = d.ToVersion,
                Upgradable = d.Upgradable,
            }).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            ConsoleConnected = context.ConsoleConnected,
            IsStandaloneConsole = console?.IsStandaloneConsole == true,
            ConsoleApiAvailable = !_commands.UsesApiKey,
            HasCloudGatewayHardware = context.Devices.Any(d =>
                FirmwareTimingEstimator.Classify(d) == FirmwareDeviceClass.CloudGatewayUniFiOs),
            // The step only exists where a Cloud Gateway runs the console: a self-hosted console
            // is out of scope, and a UXG-class gateway has network firmware only. Only a console
            // KNOWN to be standalone rules it out - /api/system answers intermittently on an
            // agent-proxied site, and treating silence as "self-hosted" made the step flicker.
            HasCloudGateway = console?.IsStandaloneConsole != true && context.Devices.Any(d =>
                FirmwareTimingEstimator.Classify(d) == FirmwareDeviceClass.CloudGatewayUniFiOs),
            ConsoleAutoUpgradeEnabled = autoUpgrade == true,
            ConsoleOsAutoUpdateEnabled = console?.Firmware?.AutoUpdate?.IsScheduled == true,
            // Two independent settings reach the same outcome: the console's schedule can carry the
            // applications along, and each application can also carry a schedule of its own.
            ConsoleAppsAutoUpdateEnabled =
                console?.Firmware?.AutoUpdate is { IsScheduled: true, IncludeApplications: true }
                || console?.Apps?.Controllers?.Any(c =>
                    string.Equals(c.Name, UniFiConsoleController.NetworkName, StringComparison.OrdinalIgnoreCase)
                    && c.AutoUpdates) == true,
            HasActivePlan = active != null,
        };

        AddConsoleSteps(preview, settings, console, channels, context);
        AddWarnings(preview, settings);
        await AttachChangelogLinksAsync(preview, cancellationToken);
        return preview;
    }

    /// <inheritdoc />
    public async Task SaveSettingsAsync(FirmwareRolloutSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        settings.UpdatedAt = DateTime.UtcNow;
        await _repository.SaveSettingsAsync(settings, cancellationToken);
        // Any save that leaves the site on Autopilot gets a fresh look, not only the capturing one.
        if (settings.Mode == FirmwareRolloutMode.Autopilot)
            await _orchestrator.ReconsiderAutopilotAsync(cancellationToken);

        _audit.SetDetails(new
        {
            mode = settings.Mode.ToString(),
            globalChannel = settings.GlobalChannel,
            networkAppChannel = settings.NetworkAppChannel,
            unifiOsChannel = settings.UniFiOsChannel,
            includeUniFiOs = settings.IncludeUniFiOs,
            includeUniFiNetwork = settings.IncludeUniFiNetwork,
            spacingProfile = settings.SpacingProfile.ToString(),
            perWaveApproval = settings.PerWaveApproval,
            suppressStandardAlerts = settings.SuppressStandardAlerts,
        });
    }

    /// <inheritdoc />
    public async Task SaveAutopilotSettingsAsync(
        FirmwareRolloutSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        settings.Mode = FirmwareRolloutMode.Autopilot;
        settings.UpdatedAt = DateTime.UtcNow;
        await _repository.SaveSettingsAsync(settings, cancellationToken);
        await _repository.SaveAutopilotSnapshotAsync(
            AutopilotSettingsSnapshot.Serialize(settings), cancellationToken);
        // The wizard just showed a plan; without this the first real one is an hour away, and a
        // plan the admin stopped to get here would keep it from ever being proposed again.
        await _orchestrator.ReconsiderAutopilotAsync(cancellationToken);

        _audit.SetDetails(new
        {
            mode = settings.Mode.ToString(),
            globalChannel = settings.GlobalChannel,
            networkAppChannel = settings.NetworkAppChannel,
            unifiOsChannel = settings.UniFiOsChannel,
            includeUniFiOs = settings.IncludeUniFiOs,
            includeUniFiNetwork = settings.IncludeUniFiNetwork,
            pace = settings.SpacingProfile.ToString(),
            capturedAutopilotConfig = true,
        });
    }

    /// <inheritdoc />
    public async Task DisableAutopilotAsync(CancellationToken cancellationToken = default)
    {
        var settings = await _repository.GetSettingsAsync(cancellationToken);
        settings.Mode = FirmwareRolloutMode.ManualOnly;
        await _repository.SaveSettingsAsync(settings, cancellationToken);

        _audit.SetDetails(new { mode = settings.Mode.ToString(), autopilotConfigRetained = true });
    }

    /// <inheritdoc />
    public async Task<bool> ReEnableAutopilotAsync(CancellationToken cancellationToken = default)
    {
        var stored = await _repository.GetSettingsAsync(cancellationToken);
        var restored = AutopilotSettingsSnapshot.Deserialize(stored.AutopilotSettingsJson);
        if (restored == null)
            return false;

        // The snapshot is the standing config, so it becomes the live row wholesale: the executor
        // reads that row live, and a rollout must run under what it was planned from.
        restored.Mode = FirmwareRolloutMode.Autopilot;
        await _repository.SaveSettingsAsync(restored, cancellationToken);
        await _orchestrator.ReconsiderAutopilotAsync(cancellationToken);

        _audit.SetDetails(new
        {
            mode = restored.Mode.ToString(),
            globalChannel = restored.GlobalChannel,
            restoredFromCapturedConfig = true,
        });
        return true;
    }

    /// <inheritdoc />
    public async Task<int> SchedulePlanAsync(
        FirmwareRolloutSettings settings, DateTime startAtUtc, RolloutBuildPin? pin = null, CancellationToken cancellationToken = default)
    {
        var plan = await CreatePlanAsync(settings, FirmwareRolloutStatus.Scheduled, startAtUtc, pin, cancellationToken);

        _audit.SetTarget(plan.Id.ToString(), $"Firmware rollout {plan.Id}");
        _audit.SetDetails(new { planId = plan.Id, startAt = startAtUtc, devices = plan.DeviceCount, waves = plan.WaveCount });
        return plan.Id;
    }

    /// <inheritdoc />
    public async Task<int> StartNowAsync(
        FirmwareRolloutSettings settings, bool overrideHealthGate, RolloutBuildPin? pin = null, CancellationToken cancellationToken = default)
    {
        var plan = await CreatePlanAsync(settings, FirmwareRolloutStatus.Draft, startAtUtc: null, pin, cancellationToken);

        // The executor owns the transition to Running: it runs the health gate, the pre-flight
        // backup and the catalog refresh first, and postpones the plan itself if any of those say no.
        var started = await _orchestrator.StartNowAsync(plan.Id, overrideHealthGate, cancellationToken);
        if (!started)
        {
            _logger.LogInformation(
                "Firmware rollout {Id} was created but not started; the executor deferred it", plan.Id);
        }

        _audit.SetTarget(plan.Id.ToString(), $"Firmware rollout {plan.Id}");
        _audit.SetDetails(new
        {
            planId = plan.Id,
            devices = plan.DeviceCount,
            waves = plan.WaveCount,
            overrideHealthGate,
            started,
        });
        return plan.Id;
    }

    /// <inheritdoc />
    public async Task PauseAsync(int planId, CancellationToken cancellationToken = default)
    {
        await RequireActiveAsync(planId, cancellationToken);
        await _orchestrator.PauseAsync(cancellationToken);
        _audit.SetTarget(planId.ToString(), $"Firmware rollout {planId}");
    }

    /// <inheritdoc />
    public async Task ResumeAsync(int planId, CancellationToken cancellationToken = default)
    {
        var plan = await RequireActiveAsync(planId, cancellationToken);
        var waitingWave = ParseDocument(plan).WaitingApprovalWave;

        await _orchestrator.ResumeAsync(cancellationToken);

        _audit.SetTarget(planId.ToString(), $"Firmware rollout {planId}");
        // A resume off a wave boundary IS the per-wave approval, so the audit says which wave.
        if (waitingWave is int wave)
            _audit.SetDetails(new { planId, approvedWave = wave });
    }

    /// <inheritdoc />
    public async Task AbortAsync(int planId, CancellationToken cancellationToken = default)
    {
        await RequireActiveAsync(planId, cancellationToken);
        await _orchestrator.AbortAsync($"{ActorName()}{RolloutSkipReasons.AdminStopSuffix}", cancellationToken);
        _audit.SetTarget(planId.ToString(), $"Firmware rollout {planId}");
    }

    /// <inheritdoc />
    public async Task DeployNowAsync(int planId, CancellationToken cancellationToken = default)
    {
        await RequireActiveAsync(planId, cancellationToken);
        var started = await _orchestrator.StartNowAsync(planId, overrideHealthGate: true, cancellationToken);

        _audit.SetTarget(planId.ToString(), $"Firmware rollout {planId}");
        _audit.SetDetails(new { planId, started });
    }

    /// <inheritdoc />
    public async Task PostponeAsync(int planId, CancellationToken cancellationToken = default)
    {
        await RequireActiveAsync(planId, cancellationToken);
        if (!await _orchestrator.PostponeAsync(planId, cancellationToken))
            throw new InvalidOperationException("Only a rollout that has not started yet can be postponed.");

        var plan = await _repository.GetPlanAsync(planId, cancellationToken);
        _audit.SetTarget(planId.ToString(), $"Firmware rollout {planId}");
        _audit.SetDetails(new { planId, startAt = plan?.ScheduledStartAt });
    }

    /// <inheritdoc />
    public async Task AdvanceAsync(int planId, CancellationToken cancellationToken = default)
    {
        await RequireActiveAsync(planId, cancellationToken);
        var start = await _orchestrator.MoveStartAsync(planId, current => current - AdvanceStep, cancellationToken)
            ?? throw new InvalidOperationException("Only a rollout starting more than 24 hours from now can be moved a day earlier.");

        _audit.SetTarget(planId.ToString(), $"Firmware rollout {planId}");
        _audit.SetDetails(new { planId, startAt = start, advanced = true });
    }

    /// <inheritdoc />
    public async Task EndSoakAsync(int planId, CancellationToken cancellationToken = default)
    {
        await RequireActiveAsync(planId, cancellationToken);
        var refused = await _orchestrator.EndSoakAsync(planId, cancellationToken);
        if (refused != null)
            throw new InvalidOperationException(refused);

        _audit.SetTarget(planId.ToString(), $"Firmware rollout {planId}");
        _audit.SetDetails(new { planId });
    }

    /// <inheritdoc />
    public async Task<List<KnownFirmwareOption>> GetKnownFirmwareAsync(CancellationToken cancellationToken = default)
    {
        var context = await _planning.GetContextAsync(cancellationToken);
        var info = await _commands.GetConsoleSystemInfoAsync(cancellationToken);

        // This console's own downloads join the catalog first: they are how Early Access packages are found.
        var packages = await _commands.ReadConsoleNetworkPackagesAsync(cancellationToken: cancellationToken);
        if (packages is { Downloaded.Count: > 0 })
            await _sharedCatalog.UpsertNetworkAppPackagesAsync(packages.Downloaded, cancellationToken);

        KnownFirmwareConsole? console = null;
        if (RolloutPlanComposer.ConsoleReachable(info))
        {
            var offeredOs = info!.Firmware?.LatestByChannel.Values
                .Where(r => !string.IsNullOrWhiteSpace(r.Version) && !string.IsNullOrWhiteSpace(r.Links?.Data?.Href))
                .Select(r => (r.Version!, r.Links!.Data!.Href!))
                .ToList() ?? [];
            console = new KnownFirmwareConsole(
                info.Hardware?.Shortname,
                info.InstalledOsVersion,
                info.NetworkApplication?.Version,
                info.IsStandaloneConsole,
                offeredOs,
                info.NetworkApplication?.UpdateAvailable,
                packages?.Platform);
        }

        return KnownFirmwareOptions.Build(
            context.Devices,
            console,
            await _sharedCatalog.ListDeviceBuildsAsync(cancellationToken),
            await _sharedCatalog.ListUniFiOsBuildsAsync(cancellationToken),
            await _sharedCatalog.ListNetworkAppPackagesAsync(cancellationToken));
    }

    /// <inheritdoc />
    public async Task RescheduleAsync(int planId, DateTime startAtUtc, CancellationToken cancellationToken = default)
    {
        await RequireActiveAsync(planId, cancellationToken);
        var requested = DateTime.SpecifyKind(startAtUtc, DateTimeKind.Utc);
        var start = await _orchestrator.MoveStartAsync(planId, _ => requested, cancellationToken)
            ?? throw new InvalidOperationException("Pick a time in the future for a rollout that has not started yet.");

        _audit.SetTarget(planId.ToString(), $"Firmware rollout {planId}");
        _audit.SetDetails(new { planId, startAt = start });
    }

    /// <inheritdoc />
    public async Task<UniFiAutoUpdateLayers> TurnOffUniFiAutoUpdateAsync(
        UniFiAutoUpdateLayers layers, CancellationToken cancellationToken = default)
    {
        var off = UniFiAutoUpdateLayers.None;
        if (layers.HasFlag(UniFiAutoUpdateLayers.Devices)
            && await _commands.DisableDeviceAutoUpgradeAsync(cancellationToken))
            off |= UniFiAutoUpdateLayers.Devices;
        if (layers.HasFlag(UniFiAutoUpdateLayers.NetworkApplication)
            && await _commands.DisableConsoleAutoUpdateAsync(UniFiConsoleAutoUpdateRequest.NetworkApplication, cancellationToken))
            off |= UniFiAutoUpdateLayers.NetworkApplication;
        if (layers.HasFlag(UniFiAutoUpdateLayers.UniFiOs)
            && await _commands.DisableConsoleAutoUpdateAsync(UniFiConsoleAutoUpdateRequest.UniFiOs, cancellationToken))
            off |= UniFiAutoUpdateLayers.UniFiOs;

        _audit.SetTarget("unifi_auto_update", "UniFi auto-update");
        _audit.SetDetails(new { requested = layers.ToString(), turnedOff = off.ToString() });
        return off;
    }

    /// <summary>How far Advance moves a start: one day, the mirror of Postpone.</summary>
    private static readonly TimeSpan AdvanceStep = TimeSpan.FromHours(24);

    /// <inheritdoc />
    public async Task<bool> RollbackStepAsync(int stepId, CancellationToken cancellationToken = default)
    {
        var accepted = await _orchestrator.RollbackStepAsync(stepId, cancellationToken);
        _audit.SetTarget(stepId.ToString());
        _audit.SetDetails(new { stepId, accepted });
        return accepted;
    }

    /// <summary>
    /// Plans against the live site. The catalog refresh comes first and is not optional: it is
    /// UniFi's own "Check for Updates", and it stages the builds the plan is about to command.
    /// Read-only withholds the settings from the gather, which is what skips channel staging.
    /// </summary>
    private async Task<(RolloutPlanResult Result, RolloutPlanInputs Inputs)> PlanAsync(
        FirmwareRolloutSettings settings, bool readOnly, RolloutBuildPin? pin, CancellationToken cancellationToken)
    {
        var timings = await _repository.GetModelTimingsAsync(cancellationToken);
        var inputs = await RolloutPlanComposer.GatherAsync(
            _planning, timings, _commands, readOnly ? null : settings, _logger, _sharedCatalog, _feed, pin, cancellationToken);
        var result = RolloutPlanComposer.Plan(inputs, settings);
        result.Document.TimeZoneId = inputs.Context.TimeZoneId;
        return (result, inputs);
    }

    /// <summary>
    /// The per-model channels a hand-added device build's rollout changes, each with the entry it
    /// replaces, so the plan can put them back when it ends. Empty for any other rollout.
    /// </summary>
    internal static List<RaisedModelChannel> RaisedModelChannelsFor(RolloutBuildPin? pin, string? storedJson, string? newJson)
    {
        if (pin is not { Kind: FirmwareUrlKind.Device }) return [];

        var after = RolloutPlanner.ParseMap(newJson);
        var before = RolloutPlanner.ParseMap(storedJson);
        var raised = new List<RaisedModelChannel>();
        foreach (var model in pin.DeviceModels)
        {
            after.TryGetValue(model, out var channel);
            before.TryGetValue(model, out var previous);
            if (string.IsNullOrWhiteSpace(channel) || string.Equals(channel, previous, StringComparison.OrdinalIgnoreCase))
                continue;
            raised.Add(new RaisedModelChannel { Model = model, Channel = channel, Previous = string.IsNullOrWhiteSpace(previous) ? null : previous });
        }
        return raised;
    }

    private async Task<CreatedPlan> CreatePlanAsync(
        FirmwareRolloutSettings settings,
        FirmwareRolloutStatus status,
        DateTime? startAtUtc,
        RolloutBuildPin? pin,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var active = await _repository.GetActivePlanAsync(cancellationToken);
        if (active != null)
        {
            throw new InvalidOperationException(
                $"Rollout {active.Id} is already {active.Status.ToString().ToLowerInvariant()} on this site. " +
                "Finish or stop it before planning another.");
        }

        // Committing a plan commits the settings it was planned from: the executor reads settings
        // live (suppression, spacing, per-wave approval), so a plan built from unsaved ones would
        // run under whatever was stored instead.
        //
        // The mode is the exception, and it is not the caller's to change: planning a one-off is
        // not a decision to stop autopiloting. The wizard sets it on its working copy to shape the
        // preview, so it is overwritten here rather than trusted.
        var stored = await _repository.GetSettingsAsync(cancellationToken);
        settings.Mode = stored.Mode;
        var raised = RaisedModelChannelsFor(pin, stored.PerSkuChannelsJson, settings.PerSkuChannelsJson);
        settings.UpdatedAt = DateTime.UtcNow;
        await _repository.SaveSettingsAsync(settings, cancellationToken);

        var (result, _) = await PlanAsync(settings, readOnly: false, pin, cancellationToken);
        result.Document.RaisedModelChannels = raised;
        var upgrading = result.Steps.Count(s => s.State != FirmwareRolloutStepState.SkippedExcluded);
        // The console counts too: a Cloud Gateway's UniFi OS build waits while every device
        // reports nothing pending, and that is still a rollout worth running.
        var consoleUpgrading =
            result.Document.IncludesUniFiNetworkUpdate || result.Document.IncludesUniFiOsUpdate;
        if (upgrading == 0 && !consoleUpgrading)
            throw new InvalidOperationException("Nothing on this site has a firmware update to install.");

        await _planning.PopulatePriorVersionsAsync(result.Document, result.Steps, cancellationToken);

        var plan = await _repository.CreatePlanAsync(new FirmwareRolloutPlan
        {
            Status = status,
            ScheduledStartAt = startAtUtc,
            PlanJson = JsonSerializer.Serialize(result.Document),
            CreatedBy = ActorName(),
            CreatedAt = DateTime.UtcNow,
        }, cancellationToken);

        foreach (var step in result.Steps) step.PlanId = plan.Id;
        await _repository.AddStepsAsync(result.Steps, cancellationToken);

        _logger.LogInformation(
            "Firmware rollout {Id} planned: {Devices} devices in {Waves} waves", plan.Id, upgrading, result.Document.Waves.Count);

        return new CreatedPlan(plan.Id, upgrading, result.Document.Waves.Count);
    }

    private sealed record CreatedPlan(int Id, int DeviceCount, int WaveCount);

    /// <summary>
    /// Guards a control against a stale page: the executor acts on whatever plan is active, so a
    /// button pressed against a plan that has since finished must not move a different one.
    /// </summary>
    private async Task<FirmwareRolloutPlan> RequireActiveAsync(int planId, CancellationToken cancellationToken)
    {
        var active = await _repository.GetActivePlanAsync(cancellationToken);
        if (active == null)
            throw new InvalidOperationException("No firmware rollout is in progress on this site.");
        if (active.Id != planId)
            throw new InvalidOperationException($"Rollout {planId} is not the one in progress on this site.");
        return active;
    }

    /// <summary>
    /// Changelog links for the preview's target versions, GA-resolvable only. The feed caches for
    /// an hour and a miss is fine - a version without a link just renders unlinked.
    /// </summary>
    private async Task AttachChangelogLinksAsync(RolloutPreviewView preview, CancellationToken cancellationToken)
    {
        try
        {
            var byTarget = preview.Steps
                .Where(s => !string.IsNullOrEmpty(s.Model) && !string.IsNullOrEmpty(s.ToVersion))
                .GroupBy(s => (s.Model, s.ToVersion), StringTupleComparer.Instance)
                .Take(40);
            foreach (var group in byTarget)
            {
                var metadata = await _releaseMetadata.GetAsync(group.Key.Model, group.Key.ToVersion, cancellationToken);
                if (metadata?.ChangelogUrl == null) continue;
                foreach (var step in group) step.ChangelogUrl = metadata.ChangelogUrl;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Changelog links unavailable for the rollout preview");
        }
    }

    private sealed class StringTupleComparer : IEqualityComparer<(string Model, string? ToVersion)>
    {
        public static readonly StringTupleComparer Instance = new();
        public bool Equals((string Model, string? ToVersion) x, (string Model, string? ToVersion) y) =>
            string.Equals(x.Model, y.Model, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.ToVersion, y.ToVersion, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Model, string? ToVersion) obj) =>
            HashCode.Combine(
                obj.Model.ToLowerInvariant(),
                obj.ToVersion?.ToLowerInvariant());
    }

    /// <summary>
    /// The console's own updates. They never show up as device steps - a Cloud Gateway reports
    /// upgradable=false while its UniFi OS build waits, because the update belongs to the console -
    /// so the preview reads them off /api/system instead. The OS target comes from the build
    /// offered on the CHOSEN channel, which the console lists whether or not it is on that channel
    /// today; device targets cannot be resolved that way, hence the note in AddWarnings.
    /// </summary>
    private static void AddConsoleSteps(
        RolloutPreviewView preview,
        FirmwareRolloutSettings settings,
        UniFiConsoleSystemInfo? console,
        RolloutChannelAvailability channels,
        RolloutPlanningContext context)
    {
        if (settings.IncludeUniFiNetwork || channels.CurrentNetworkAppVersion != null)
        {
            preview.NetworkApplication = new RolloutConsoleStepPreview
            {
                Name = "UniFi Network",
                CurrentVersion = channels.CurrentNetworkAppVersion,
                TargetVersion = console?.NetworkApplication?.UpdateAvailable,
                Channel = settings.EffectiveNetworkAppChannel,
                UpdateAvailable = !string.IsNullOrEmpty(console?.NetworkApplication?.UpdateAvailable),
                Included = settings.IncludeUniFiNetwork,
            };
        }

        if (!preview.HasCloudGateway) return;

        // The plan's own channel walk, so the preview names the build the plan will install.
        var channel = settings.EffectiveUniFiOsChannel;
        var offered = RolloutPlanComposer.OfferedUniFiOsRelease(console, channel)?.Version;
        var installed = console?.InstalledOsVersion;

        preview.UniFiOs = new RolloutConsoleStepPreview
        {
            Name = "UniFi OS",
            Host = context.Devices.FirstOrDefault(d =>
                FirmwareTimingEstimator.Classify(d) == FirmwareDeviceClass.CloudGatewayUniFiOs)?.Name,
            CurrentVersion = installed,
            TargetVersion = offered,
            Channel = channel,
            // Newer, not merely different: a channel can name a build behind what is installed.
            UpdateAvailable = NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.IsNewer(offered, installed),
            Included = settings.IncludeUniFiOs,
        };
    }

    /// <summary>Numeric parts only: the console reports 5.1.28 against a catalog v5.1.28+hash.</summary>
    private static bool SameVersion(string a, string b) =>
        string.Equals(
            NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.Short(a),
            NetworkOptimizer.Core.Helpers.FirmwareVersionFormat.Short(b),
            StringComparison.OrdinalIgnoreCase);

    private static void AddWarnings(RolloutPreviewView preview, FirmwareRolloutSettings settings)
    {
        if (!preview.ConsoleConnected)
            preview.Warnings.Add(
                "Your UniFi Console isn't responding. What you're seeing here might be stale, and you " +
                "can't start a rollout until it's back.");

        // A plan that only updates the Console (UniFi Network or UniFi OS, picked or offered) has
        // no upgradable device and is still not up to date.
        if (preview.UpgradableCount == 0
            && !preview.Plan.IncludesUniFiNetworkUpdate && !preview.Plan.IncludesUniFiOsUpdate)
        {
            // Naming a surface the rollout was not asked to cover would promise something Autopilot
            // will not do, so the console half is named only when it is actually included.
            var covers = settings.IncludeUniFiNetwork || (settings.IncludeUniFiOs && preview.HasCloudGateway)
                ? "firmware and Console updates"
                : "firmware";

            preview.Notices.Add(settings.Mode == FirmwareRolloutMode.Autopilot
                ? $"You're all up to date. Autopilot will pick up new {covers} on its own."
                : $"You're all up to date. Turn on Autopilot in the Schedule step to have it manage {covers} automatically.");
        }

        // The UniFi auto-update warning is not added here: it names only the layers in the scope
        // the wizard currently shows, which changes on the page without a new preview.

        if (!preview.ConsoleApiAvailable)
        {
            var alsoOs = preview.HasCloudGatewayHardware ? " and UniFi OS" : "";
            preview.Warnings.Add(
                "This site is connected with a UniFi API key, which reaches the UniFi Network application " +
                "but not the Console itself, so only devices can be upgraded here. Connect with an account " +
                $"to include the UniFi Network application{alsoOs}.");
        }

        if (preview.IsStandaloneConsole && settings.IncludeUniFiOs)
        {
            preview.Warnings.Add(
                "This is a self-hosted UniFi OS Server, so its own operating system is left alone. The UniFi Network " +
                "application and your network devices are still covered.");
        }

        if (preview.HasActivePlan)
            preview.Warnings.Add("A rollout is already scheduled or running on this site.");

        // A Cloud Gateway's own firmware is UniFi OS, so a site with nothing else has no device to warn about.
        var hasNonConsoleDevices = preview.TotalDeviceCount > (preview.HasCloudGatewayHardware ? 1 : 0);
        if (hasNonConsoleDevices && !preview.Channels.DeviceEarlyAccessAvailable &&
            UsesChannel(settings, FirmwareChannels.Beta))
        {
            preview.Warnings.Add("This console does not offer early access builds, so those devices will stay on their current channel.");
        }

    }

    private static bool UsesChannel(FirmwareRolloutSettings settings, string channel) =>
        string.Equals(settings.GlobalChannel, channel, StringComparison.OrdinalIgnoreCase) ||
        (settings.PerDeviceTypeChannelsJson?.Contains(channel, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (settings.PerSkuChannelsJson?.Contains(channel, StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>Autopilot windows have to leave room for the heads-up alert; manual ones do not.</summary>
    private static TimeSpan WindowLead(FirmwareRolloutSettings settings) =>
        settings.Mode == FirmwareRolloutMode.Autopilot
            ? TimeSpan.FromHours(Math.Max(1, settings.NotifyHoursAhead))
            : ManualWindowLead;

    private static RolloutStepView ToView(FirmwareRolloutStep step, RolloutPlanDocument document)
    {
        var prior = document.PriorVersions
            .FirstOrDefault(p => string.Equals(p.Mac, step.DeviceMac, StringComparison.OrdinalIgnoreCase));
        var upgraded = step.State is FirmwareRolloutStepState.LitmusPassed or FirmwareRolloutStepState.RegressionFlagged
            or FirmwareRolloutStepState.CheckFlagged;
        var planned = document.Waves
            .SelectMany(w => w.Steps)
            .FirstOrDefault(s => string.Equals(s.Mac, step.DeviceMac, StringComparison.OrdinalIgnoreCase));

        return new RolloutStepView
        {
            Id = step.Id,
            Mac = step.DeviceMac,
            Name = step.DeviceName,
            Model = step.Model,
            DisplayModel = string.IsNullOrEmpty(planned?.DisplayModel)
                ? NetworkOptimizer.UniFi.UniFiProductDatabase.GetBestProductName(step.Model, null)
                : planned.DisplayModel,
            DeviceType = step.DeviceType,
            Channel = step.Channel,
            FromVersion = step.FromVersion,
            ToVersion = step.ToVersion,
            Wave = step.Wave,
            State = step.State,
            CommandedAt = step.CommandedAt,
            WentDownAt = step.WentDownAt,
            BackAt = step.BackAt,
            DowntimeSeconds = step.DowntimeSeconds,
            Error = step.Error,
            CanRollBack = upgraded && !string.IsNullOrEmpty(prior?.Url),
            RollbackUnavailableReason = upgraded && string.IsNullOrEmpty(prior?.Url)
                ? prior?.UnavailableReason ?? "no image was cached for the version this device came from"
                : null,
        };
    }

    private static RolloutPlanDocument ParseDocument(FirmwareRolloutPlan plan) => RolloutPlanDocument.Parse(plan.PlanJson);

    private string ActorName()
    {
        var name = _caller.Current?.ActorName;
        return string.IsNullOrWhiteSpace(name) ? "unknown" : name;
    }
}
