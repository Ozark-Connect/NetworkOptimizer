using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetworkOptimizer.Alerts.Events;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.Web.Services.Auditing;
using NetworkOptimizer.Web.Services.Firmware;

namespace NetworkOptimizer.Web.Services.ChangeControl;

/// <summary>Apply-time facts about the caller, checked by the coordinator (the gate checks the role).</summary>
public sealed record PlanActor(string Name, bool IsSiteAdmin);

/// <summary>
/// One site's plan lifecycle (spec "Approvals", "Lockout pre-flight", "Changes and incidents"):
/// create with its impact, acknowledgements, submit and approve, approval invalidation when the
/// touched objects change, the auto-pinned snapshot before every apply, the apply itself, the
/// verify snapshot, the commit-confirmed watch with automatic revert, and the before/after report.
/// </summary>
public sealed class PlanCoordinator
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private static readonly TimeSpan ReportDelay = TimeSpan.FromMinutes(65);
    private static readonly TimeSpan ReportWindow = TimeSpan.FromMinutes(60);
    private const int MissesToRevert = 2;

    private readonly ChangeControlSiteEngine _engine;
    private readonly ICredentialProtectionService _crypto;
    private readonly IChangeEvaluator? _evaluator;
    private readonly IAlertEventBus? _bus;
    private readonly IAuditLogger? _audit;
    private readonly Func<string, DateTime, DateTime, CancellationToken, Task<RolloutResourceStats?>>? _stats;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<int, int> _misses = new();
    private readonly SemaphoreSlim _applyLock = new(1, 1);

    /// <summary>The site is reached through an On-Site Agent (longer window, agent-side revert).</summary>
    public Func<bool> IsAgentSite { get; set; } = () => false;

    /// <summary>Console host for the inform-path checks.</summary>
    public Func<string?> ConsoleHost { get; set; } = () => null;

    /// <summary>The site's display name, stored on each plan as its lockout confirmation phrase.</summary>
    public Func<CancellationToken, Task<string>>? SiteName { get; set; }

    /// <summary>Hands the revert to the On-Site Agent before an apply (step 15); null on direct sites.</summary>
    public IAgentRevertArmer? AgentRevert { get; set; }

    public PlanCoordinator(ChangeControlSiteEngine engine, ICredentialProtectionService crypto, ILogger logger,
        IChangeEvaluator? evaluator = null, IAlertEventBus? bus = null, IAuditLogger? audit = null,
        Func<string, DateTime, DateTime, CancellationToken, Task<RolloutResourceStats?>>? stats = null)
    {
        _engine = engine;
        _crypto = crypto;
        _logger = logger;
        _evaluator = evaluator;
        _bus = bus;
        _audit = audit;
        _stats = stats;
    }

    private static readonly TimeSpan AuditSettleDelay = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Called once the gateway settles after a plan that created or deleted firewall zones applied (a Roll Back too):
    /// Threat Intelligence writes its per-zone policies for the zones there are now.
    /// </summary>
    public Func<CancellationToken, Task>? ZonesChanged { get; set; }

    /// <summary>Mutes device offline and reboot alerts for a few minutes from now (a zone write re-provisions the gateway).</summary>
    public Action? QuietDevices { get; set; }

    /// <summary>The clock alert text and stored report notes are written on; null writes UTC, labeled.</summary>
    public NetworkOptimizer.Alerts.Interfaces.INotificationTimeZoneResolver? NotificationClock { get; set; }

    private async Task<string> AlertTimeAsync(DateTime utc, CancellationToken ct)
    {
        var zone = NotificationClock != null ? await NotificationClock.ResolveAsync(Slug, ct) : TimeZoneInfo.Utc;
        var format = NotificationClock != null ? await NotificationClock.ResolveFormatAsync(Slug, ct) : DisplayFormat.Fallback;
        return TimeFormatHelper.FormatLabeledDateTime(utc, zone, format);
    }

    // A gateway provisions for about two minutes after a zone write (grounding.md 2026-10-23); it is not in state 5 at once.
    internal static TimeSpan ZoneSettleFirstWait = TimeSpan.FromSeconds(20);
    internal static TimeSpan ZoneSettlePoll = TimeSpan.FromSeconds(15);
    internal static TimeSpan ZoneSettleLimit = TimeSpan.FromMinutes(10);

    // How long building or applying a plan that writes to the gateway waits for one still provisioning.
    internal static TimeSpan ProvisionWaitPoll = TimeSpan.FromSeconds(5);
    internal static TimeSpan ProvisionWaitLimit = TimeSpan.FromMinutes(3);
    internal const string StillProvisioning = "The gateway is still provisioning after 3 minutes. Try again once it has finished.";

    // Waits before re-reading a write that does not read back yet; null is PlanExecutor's default.
    internal static IReadOnlyList<TimeSpan>? ReadBackRetries;

    /// <summary>
    /// Waits while the gateway provisions, for a plan that writes to it (<paramref name="collections"/> null is every collection).
    /// Mid-provision, UniFi is still applying the last write (a zone write pausing and stripping policies), so a plan read then
    /// diffs against a passing state: writes that are no-ops once it settles, and gateway writes left waiting. False on timeout;
    /// true at once when nothing writes to the gateway or the device list does not load.
    /// </summary>
    private async Task<bool> GatewaySettledForAsync(IEnumerable<string>? collections, CancellationToken ct)
    {
        if (collections != null && !collections.Any(c => ConfigCollections.Get(c)?.Write?.NeedsGateway == true)) return true;
        var deadline = DateTime.UtcNow + ProvisionWaitLimit;
        while (await GatewaysSettledAsync(ct) == false)
        {
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(ProvisionWaitPoll, ct);
        }
        return true;
    }

    private string Slug => _engine.SiteSlug;

    /// <summary>Serializes and encrypts a plan document for storage.</summary>
    public string Seal(PlanDocument doc) => _crypto.EncryptForSite(JsonSerializer.Serialize(doc, Json), Slug);

    /// <summary>Decrypts a stored plan document.</summary>
    public PlanDocument Open(ConfigPlan plan) =>
        string.IsNullOrEmpty(plan.OperationsEncrypted)
            ? new PlanDocument()
            : JsonSerializer.Deserialize<PlanDocument>(_crypto.Decrypt(plan.OperationsEncrypted), Json) ?? new PlanDocument();

    /// <summary>The plan options for this site (agent flag, console host).</summary>
    public PlanOptions Options(PlanOptions? baseOptions = null) => new()
    {
        SameSite = baseOptions?.SameSite ?? true,
        Collections = baseOptions?.Collections,
        DeleteMissing = baseOptions?.DeleteMissing ?? true,
        ForgetClients = baseOptions?.ForgetClients ?? false,
        KeptClientsBy = baseOptions?.KeptClientsBy,
        OnlyObjects = baseOptions?.OnlyObjects,
        DeviceMap = baseOptions?.DeviceMap ?? new Dictionary<string, string>(),
        TargetHasGateway = baseOptions?.TargetHasGateway ?? true,
        MergeLists = baseOptions?.MergeLists ?? false,
        AgentSite = IsAgentSite(),
        ConsoleHost = ConsoleHost(),
        ManagementAddresses = ManagementAddresses(),
        ReachAddresses = ReachAddresses(),
    };

    /// <summary>Addresses Network Optimizer reaches the site from, for the lockout pre-flight.</summary>
    public Func<IReadOnlyList<string>> ManagementAddresses { get; set; } = () => [];

    /// <summary>The addresses Network Optimizer's traffic to the console leaves from (the routed source on a direct site).</summary>
    public Func<IReadOnlyList<string>> ReachAddresses { get; set; } = () => [];

    /// <summary>
    /// The console's address and port when Network Optimizer reaches it through an On-Site Agent on the gateway,
    /// resolved by that agent; null when it does not, or the agent cannot resolve it.
    /// </summary>
    public Func<CancellationToken, Task<(string Address, int Port)?>>? GatewayConsole { get; set; }

    /// <summary>The WAN network groups the gateway carries traffic on; null when unknown.</summary>
    public Func<CancellationToken, Task<IReadOnlySet<string>?>>? LiveWanGroups { get; set; }

    /// <summary>
    /// Builds a plan against live, runs its impact, and stores it as a Draft. <paramref name="runImpact"/> false
    /// skips the Security Audit, only for a change no audit rule reads (a lease time).
    /// </summary>
    public async Task<ConfigPlan> CreateAsync(ConfigPlanKind kind, string name, string source, int? sourceSnapshotId, string? sourceSite,
        ConfigState desired, PlanOptions options, string createdBy, CancellationToken ct, Action<PlanDocument>? decorate = null,
        ConfigState? impactBefore = null, int? rollsBackChangeId = null, bool runImpact = true)
    {
        if (!await GatewaySettledForAsync(options.Collections, ct)) throw new InvalidOperationException(StillProvisioning);
        var live = await _engine.ReadLiveAsync(ct);
        // Same test as a snapshot: a console that answered nothing would plan "Nothing to write".
        if (ChangeControlSiteEngine.IsUnread(live))
            throw new InvalidOperationException("The UniFi Console is not connected yet. Try again once it is.");
        var opts = Options(options);
        if (opts.Collections == null || opts.Collections.Overlaps(["firewall_zone", "firewall_policy", "nat"]))
        {
            opts.InformAddresses = await InformAddressesAsync(ct);
            if (GatewayConsole != null && await GatewayConsole(ct) is { } console)
                (opts.GatewayConsoleAddress, opts.GatewayConsolePort) = console;
        }
        if (LiveWanGroups != null && (opts.Collections == null || opts.Collections.Contains("networkconf")))
        {
            try { opts.LiveWanGroups = await LiveWanGroups(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Unknown counts every WAN, as before.
                _logger.LogWarning(ex, "Could not read the gateway's live WANs for the WAN checks; every WAN counts");
            }
        }
        var doc = PlanBuilder.Build(desired, live, opts);
        if (SiteName != null) doc.ConfirmationPhrase = await SiteName(ct);
        decorate?.Invoke(doc);
        if (IsAgentSite() && (doc.WatchDevices || doc.WatchInternet) && AgentRevert?.CanArm() != true)
            doc.Notes.Add("This site's On-Site Agent cannot hold the revert (it needs an agent update). "
                + "If the change cuts the tunnel, the automatic revert cannot reach the site.");
        if (runImpact) await RunImpactAsync(doc, impactBefore ?? live, live, ct);

        var plan = new ConfigPlan
        {
            Name = name,
            Kind = kind,
            Status = ConfigPlanStatus.Draft,
            SourceDescription = source,
            SourceSnapshotId = sourceSnapshotId,
            SourceSiteSlug = sourceSite,
            RollsBackChangeId = rollsBackChangeId,
            OperationsEncrypted = Seal(doc),
            HighestTier = doc.HighestTier,
            ObjectCount = doc.Operations.Count(o => o.Collection != "device"),
            DeviceCount = doc.Operations.Where(o => o.Collection == "device").Select(o => o.ObjectId).Distinct().Count(),
            ApprovedLiveHash = PlanReadiness.TouchedHash(doc, live),
            CreatedBy = createdBy,
            CreatedAt = DateTime.UtcNow,
            AcknowledgementsJson = JsonSerializer.Serialize(new PlanAcknowledgements()),
        };
        return await _engine.Repositories.UseAsync((r, c) => r.CreatePlanAsync(plan, c), ct);
    }

    /// <summary>IPv4 addresses devices inform to, from each device's inform_url. Empty when the console does not answer.</summary>
    [NetworkOptimizer.Core.VendorSpecific("UniFi", "stat/device inform_url")]
    internal async Task<IReadOnlyList<string>> InformAddressesAsync(CancellationToken ct)
    {
        UniFiRawResponse devices;
        try { devices = await _engine.Api.SendAsync(UniFiApiScope.SiteV1, HttpMethod.Get, "stat/device", null, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return []; }
        if (!devices.IsSuccess || ConfigSnapshotReader.ExtractList(devices.Body) is not { } list) return [];
        var hosts = list.OfType<System.Text.Json.Nodes.JsonObject>()
            .Select(d => Uri.TryCreate(d["inform_url"]?.ToString(), UriKind.Absolute, out var u) ? u.Host : null)
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase);
        var addresses = new List<string>();
        foreach (var host in hosts)
        {
            if (Readdressing.ParseIp(host) != null) { addresses.Add(host); continue; }
            try
            {
                addresses.AddRange((await System.Net.Dns.GetHostAddressesAsync(host, ct))
                    .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).Select(a => a.ToString()));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // An inform name that does not resolve here is left out of the check.
            }
        }
        return addresses.Distinct().ToList();
    }

    /// <summary>
    /// Audits the planned config against <paramref name="before"/>: live normally, the legacy source
    /// for a translated firewall. Regressions the plan already carries (unproven rules) are kept.
    /// </summary>
    private async Task RunImpactAsync(PlanDocument doc, ConfigState before, ConfigState live, CancellationToken ct)
    {
        if (_evaluator == null || !ImpactAnalyzer.Triggers(doc.Collections)) return;
        var planned = PlanBuilder.PlannedState(live, doc);
        var impact = await _evaluator.RunImpactAsync(Slug, before, planned, ct);
        if (impact == null) return;
        doc.ImpactRan = true;
        doc.Regressions = [.. doc.Regressions, .. impact.Regressions];
        doc.Fixes = impact.Fixes;
    }

    /// <summary>Loads a plan and its document.</summary>
    public async Task<(ConfigPlan Plan, PlanDocument Doc, PlanAcknowledgements Acks)?> LoadAsync(int planId, CancellationToken ct)
    {
        var plan = await _engine.Repositories.UseAsync((r, c) => r.GetPlanAsync(planId, c), ct);
        if (plan == null) return null;
        var acks = string.IsNullOrEmpty(plan.AcknowledgementsJson) ? new PlanAcknowledgements()
            : JsonSerializer.Deserialize<PlanAcknowledgements>(plan.AcknowledgementsJson) ?? new PlanAcknowledgements();
        return (plan, Open(plan), acks);
    }

    /// <summary>Stores acknowledgements (Save Draft keeps them).</summary>
    public async Task SaveAcknowledgementsAsync(int planId, PlanAcknowledgements acks, CancellationToken ct)
    {
        var plan = await _engine.Repositories.UseAsync((r, c) => r.GetPlanAsync(planId, c), ct) ?? throw new InvalidOperationException("Plan not found.");
        if (ConfigPlanStatuses.Terminal.Contains(plan.Status)) throw new InvalidOperationException("The plan is finished.");
        plan.AcknowledgementsJson = JsonSerializer.Serialize(acks);
        await _engine.Repositories.UseAsync((r, c) => r.UpdatePlanAsync(plan, c), ct);
    }

    /// <summary>Sets when the plan applies: after approval, or at a time.</summary>
    public async Task ScheduleAsync(int planId, DateTime? scheduledForUtc, bool applyOnApproval, CancellationToken ct)
    {
        var plan = await _engine.Repositories.UseAsync((r, c) => r.GetPlanAsync(planId, c), ct) ?? throw new InvalidOperationException("Plan not found.");
        plan.ScheduledFor = scheduledForUtc;
        plan.ApplyOnApproval = applyOnApproval;
        if (plan.Status == ConfigPlanStatus.Approved && scheduledForUtc != null) plan.Status = ConfigPlanStatus.Scheduled;
        await _engine.Repositories.UseAsync((r, c) => r.UpdatePlanAsync(plan, c), ct);
    }

    /// <summary>Submits a plan for approval.</summary>
    public async Task SubmitAsync(int planId, string by, CancellationToken ct)
    {
        var plan = await _engine.Repositories.UseAsync((r, c) => r.GetPlanAsync(planId, c), ct) ?? throw new InvalidOperationException("Plan not found.");
        if (plan.Status != ConfigPlanStatus.Draft) throw new InvalidOperationException("Only a draft can be submitted.");
        plan.Status = ConfigPlanStatus.PendingApproval;
        plan.SubmittedBy = by;
        plan.SubmittedAt = DateTime.UtcNow;
        await _engine.Repositories.UseAsync((r, c) => r.UpdatePlanAsync(plan, c), ct);
        await Publish(ChangeAlerts.PlanAwaitingApproval, AlertSeverity.Info, $"Plan awaiting approval: {plan.Name}",
            $"Submitted by {by}.", plan.Id, ct);
    }

    /// <summary>Approves a plan and records the live state it was approved against.</summary>
    public async Task ApproveAsync(int planId, string by, CancellationToken ct)
    {
        var loaded = await LoadAsync(planId, ct) ?? throw new InvalidOperationException("Plan not found.");
        var plan = loaded.Plan;
        if (plan.Status != ConfigPlanStatus.PendingApproval) throw new InvalidOperationException("The plan is not waiting for approval.");
        var live = await _engine.ReadLiveAsync(ct);
        plan.ApprovedLiveHash = PlanReadiness.TouchedHash(loaded.Doc, live);
        plan.ApprovedBy = by;
        plan.ApprovedAt = DateTime.UtcNow;
        plan.Status = plan.ScheduledFor != null ? ConfigPlanStatus.Scheduled : ConfigPlanStatus.Approved;
        await _engine.Repositories.UseAsync((r, c) => r.UpdatePlanAsync(plan, c), ct);
        await Publish(ChangeAlerts.PlanApproved, AlertSeverity.Info, $"Plan approved: {plan.Name}",
            $"Approved by {by}." + (plan.ScheduledFor is { } at ? $" Scheduled for {await AlertTimeAsync(at, ct)}." : plan.ApplyOnApproval ? " Applying now." : ""), plan.Id, ct);
        if (plan.ApplyOnApproval && plan.ScheduledFor == null)
        {
            // The gate audited the approval; the apply it starts needs its own row.
            var why = await ApplyAsync(planId, new PlanActor(by, IsSiteAdmin: true), requireApproval: false, automatic: false, ct);
            Audit(AuditActions.ChangeControlPlanApplied, plan, why == null ? AuditOutcomes.Success : AuditOutcomes.Failure, new { onApproval = true, by, why });
        }
    }

    /// <summary>Discards a plan that has not applied.</summary>
    public async Task CancelAsync(int planId, CancellationToken ct)
    {
        var plan = await _engine.Repositories.UseAsync((r, c) => r.GetPlanAsync(planId, c), ct) ?? throw new InvalidOperationException("Plan not found.");
        if (plan.Status is ConfigPlanStatus.Applying or ConfigPlanStatus.Watching || ConfigPlanStatuses.Terminal.Contains(plan.Status))
            throw new InvalidOperationException("The plan has already applied.");
        plan.Status = ConfigPlanStatus.Cancelled;
        plan.Message = null;
        _informTried.TryRemove(plan.Id, out _);
        plan.CompletedAt = DateTime.UtcNow;
        await _engine.Repositories.UseAsync((r, c) => r.UpdatePlanAsync(plan, c), ct);
    }

    /// <summary>
    /// A plan built again from the same wizard (Back from Review Plan, a change, Review Plan again) replaces the one it
    /// was built over: that one is cancelled while it is still a draft of the same kind, and logged as Network Optimizer's.
    /// One submitted, approved, or scheduled is left alone: someone else may be acting on it.
    /// </summary>
    public async Task SupersedeAsync(int replaced, ConfigPlan by, CancellationToken ct)
    {
        if (replaced == by.Id) return;
        var plan = await _engine.Repositories.UseAsync((r, c) => r.GetPlanAsync(replaced, c), ct);
        if (plan == null || plan.Status != ConfigPlanStatus.Draft || plan.Kind != by.Kind) return;
        plan.Status = ConfigPlanStatus.Cancelled;
        plan.CompletedAt = DateTime.UtcNow;
        await _engine.Repositories.UseAsync((r, c) => r.UpdatePlanAsync(plan, c), ct);
        Audit(AuditActions.ChangeControlPlanCancelled, plan, AuditOutcomes.Success, new { reason = $"Replaced by {by.Name}", replacedBy = by.Id });
    }

    /// <summary>
    /// Applies a plan. With approvals required, it must be Approved and its touched objects unchanged
    /// since approval, or it returns to Pending approval. Every apply is preceded by a pinned snapshot.
    /// </summary>
    /// <returns>Null on success, else why it did not apply.</returns>
    public async Task<string?> ApplyAsync(int planId, PlanActor actor, bool requireApproval, bool automatic, CancellationToken ct)
    {
        await _applyLock.WaitAsync(ct);
        try
        {
            var loaded = await LoadAsync(planId, ct);
            if (loaded == null) return "Plan not found.";
            var (plan, doc, acks) = loaded.Value;
            if (plan.Status is ConfigPlanStatus.Applying or ConfigPlanStatus.Watching || ConfigPlanStatuses.Terminal.Contains(plan.Status))
                return "The plan has already applied.";
            if (requireApproval && plan.Status is not (ConfigPlanStatus.Approved or ConfigPlanStatus.Scheduled))
                return "The plan needs a Site Admin's approval first.";

            var remaining = PlanReadiness.Remaining(doc, acks, actor.IsSiteAdmin);
            if (remaining.Count > 0) return "Still open: " + string.Join(", ", remaining) + ".";

            if (!await GatewaySettledForAsync(doc.Operations.Select(o => o.Collection).Distinct(), ct)) return StillProvisioning;
            var live = await _engine.ReadLiveAsync(ct);
            if (PlanReadiness.TouchedHash(doc, live) != plan.ApprovedLiveHash)
            {
                plan.Status = requireApproval ? ConfigPlanStatus.PendingApproval : ConfigPlanStatus.Draft;
                plan.Message = "Objects this plan touches changed after it was built or approved. Review it again.";
                await _engine.Repositories.UseAsync((r, c) => r.UpdatePlanAsync(plan, c), ct);
                return plan.Message;
            }
            // Unticked items leave here, after the hash (built on the whole plan): the sealed document, verify, and
            // the commit-confirmed watch all see only what applied.
            PlanReadiness.Exclude(doc, acks.Excluded);

            if (PlanReadiness.HasCertainLockout(doc))
                _audit?.Log(AuditEventBuilder.FromSystem(AuditCategories.Action, AuditActions.ChangeControlLockoutOverridden,
                    targetType: "config_plan", targetId: plan.Id.ToString(), targetName: plan.Name, siteSlug: Slug,
                    details: new { by = actor.Name, devices = string.Join(", ", PlanReadiness.LockoutDevices(doc)) }));

            var pre = await _engine.TakeSnapshotAsync(ConfigSnapshotTrigger.BeforeApply, plan.Name, $"Before apply: {plan.Name}", ct);
            // No pinned snapshot means no way back, so nothing is written.
            if (pre == null)
                return "The snapshot before the apply could not be taken (the UniFi Console did not return the config). Nothing was written.";
            plan.PreApplySnapshotId = pre.Id;
            plan.Status = ConfigPlanStatus.Applying;
            // "Review it again" from an earlier try no longer holds.
            plan.Message = null;
            plan.AppliedBy = actor.Name;
            plan.StartedAt = DateTime.UtcNow;
            await _engine.Repositories.UseAsync((r, c) => r.UpdatePlanAsync(plan, c), ct);

            // Devices online now are the ones the commit-confirmed watch expects to stay online.
            var online = await OnlineDevicesAsync(ct);
            doc.Context["watch_online"] = string.Join(",", online);
            // Only a site whose internet was reachable can lose it; one with no gateway reports no signal.
            if (doc.WatchInternet)
                doc.Context[InternetBeforeContext] = await InternetReachableAsync(ct) == true ? "true" : "false";
            var settings = await _engine.Repositories.UseAsync((r, c) => r.GetSettingsAsync(c), ct);
            var window = TimeSpan.FromMinutes(IsAgentSite() ? settings.AgentCommitWindowMinutes : settings.CommitWindowMinutes);
            var watch = doc.WatchDevices || (doc.WatchInternet && settings.WatchInternet);
            // The agent reaches the console at the address this plan moves, so it cannot revert a path move either.
            if (watch && AgentRevert != null && pre != null && !AlertsInsteadOfRevert(doc))
                plan.AgentRevertArmed = await AgentRevert.ArmAsync(plan, doc, pre.Id, window, ct);

            // Once as the writes start and again as they end, so the window spans the gateway's provisioning after them.
            var zoneWrites = doc.Operations.Any(o => o.Collection == "firewall_zone");
            if (zoneWrites) QuietDevices?.Invoke();
            bool ok;
            PlanResult result;
            using (UniFiWriteSource.Use($"{ChangeAttributor.PlanSourcePrefix}{plan.Id}"))
                (ok, result) = await new PlanExecutor(_engine.Api, _logger, ReadBackRetries).ApplyAsync(doc, HasGateway(live), null, ct);
            if (zoneWrites) QuietDevices?.Invoke();

            // Verify: a fresh snapshot, compared with what the plan meant to write.
            var post = await _engine.TakeSnapshotAsync(ConfigSnapshotTrigger.AfterApply, plan.Name, null, ct);
            plan.PostApplySnapshotId = post?.Id;
            var after = post == null ? null : await _engine.LoadSnapshotStateAsync(post.Id, ct);
            if (after != null)
                result.VerifyDifferences = VerifyAgainst(doc, live, after,
                    result.Operations.Where(o => o.Outcome == "Waiting").Select(o => o.Key).ToHashSet(StringComparer.Ordinal));

            // A re-address that moves the console's own network writes it last; its reply can be lost with
            // the old address. Only those writes going unanswered is the expected end: a console refusal is a failure,
            // except on a write marked ContinueOnError, whose refusal is reported and does not undo the rest.
            var pathKeys = MovesConsolePath(doc) ? doc.Context[ReaddressPathContext].Split(',').ToHashSet(StringComparer.Ordinal) : [];
            var errors = result.Operations.Where(o => o.Outcome == "Error").ToList();
            var lost = errors.Where(o => o.NoReply && pathKeys.Contains(o.Key)).ToList();
            var refused = errors.Except(lost).Where(o => doc.Operations.FirstOrDefault(d => d.Key == o.Key)?.ContinueOnError == true).ToList();
            var accepted = !ok && errors.Count > 0 && lost.Count + refused.Count == errors.Count;
            if (accepted)
            {
                ok = true;
                string Name(string key) => doc.Operations.FirstOrDefault(d => d.Key == key)?.ObjectName ?? key;
                var parts = new List<string>();
                if (lost.Count > 0)
                {
                    parts.Add("The Console's network moved last, so its reply could not come back from the old address. Check the site once Network Optimizer reconnects at the new one.");
                    parts.Add($"No reply for: {NameList(lost.Select(o => Name(o.Key)))}; check these landed.");
                    var answered = result.Operations.Select(o => o.Key).ToHashSet(StringComparer.Ordinal);
                    if (doc.Operations.Where(o => !answered.Contains(o.Key)).Select(o => o.ObjectName).ToList() is { Count: > 0 } unsent)
                        parts.Add($"Not sent once the Console stopped answering: {NameList(unsent)}.");
                }
                if (refused.Count > 0)
                    parts.Add($"Refused by the Console: {NameList(refused.Select(o => $"{Name(o.Key)} ({o.Message})"))}; set these by hand.");
                plan.Message = string.Join(" ", parts);
            }
            plan.ResultJson = JsonSerializer.Serialize(result);
            plan.OperationsEncrypted = Seal(doc);
            if (!ok)
            {
                plan.Status = ConfigPlanStatus.Failed;
                plan.CompletedAt = DateTime.UtcNow;
                plan.Message = (result.Operations.LastOrDefault(o => o.Outcome == "Error")?.Message ?? "A write failed.") + MovedNetworks(doc, result);
                await _engine.Repositories.UseAsync((r, c) => r.UpdatePlanAsync(plan, c), ct);
                if (plan.AgentRevertArmed && AgentRevert != null) await AgentRevert.CancelAsync(plan, ct);
                await Publish(ChangeAlerts.PlanFailed, AlertSeverity.Warning, $"Plan failed: {plan.Name}",
                    $"{plan.Message} Writes before it stay applied; Roll Back to the pinned snapshot puts them back.", plan.Id, ct);
                if (automatic) Audit(AuditActions.ChangeControlPlanApplied, plan, AuditOutcomes.Failure, new { plan.Message });
                return plan.Message;
            }

            plan.CompletedAt = DateTime.UtcNow;
            // Only a write held for the gateway waits on its adoption; one naming an object not created is not sent at all.
            var waiting = result.Operations.Where(o => o.Outcome == "Waiting").ToList();
            var forGateway = waiting.Count(o => o.Message == PlanExecutor.NeedsGatewayMessage);
            var held = new List<string>();
            if (forGateway > 0) held.Add($"{forGateway} write{(forGateway == 1 ? "" : "s")} need the gateway adopted first. Run the plan again once it is.");
            if (waiting.Count > forGateway) held.Add($"{waiting.Count - forGateway} write{(waiting.Count - forGateway == 1 ? " was" : "s were")} not sent: {waiting.First(o => o.Message != PlanExecutor.NeedsGatewayMessage).Message}.");
            if (held.Count > 0)
                plan.Message = (accepted ? plan.Message + " " : "") + string.Join(" ", held);
            if (watch)
            {
                plan.Status = ConfigPlanStatus.Watching;
                plan.WatchUntil = DateTime.UtcNow + window;
            }
            else
            {
                plan.Status = ConfigPlanStatus.Applied;
            }
            await _engine.Repositories.UseAsync((r, c) => r.UpdatePlanAsync(plan, c), ct);
            await MoveOwnSettingsAsync(plan, doc, ct);
            // Now the created IDs are known, the agent's copy also deletes what the plan created.
            if (plan.AgentRevertArmed && AgentRevert != null && after != null && plan.WatchUntil is { } deadline)
                await AgentRevert.RearmAsync(plan, doc, after, deadline, ct);
            if (automatic) Audit(AuditActions.ChangeControlPlanApplied, plan, AuditOutcomes.Success, new { scheduled = true });
            await Publish(ChangeAlerts.PlanApplied, AlertSeverity.Info, $"Plan applied: {plan.Name}",
                $"{TimeFormatHelper.Pluralize(doc.Operations.Count, "write")} by {actor.Name}." + (watch ? $" Watching for {TimeFormatHelper.FormatDurationExact(window)}." : "")
                + (result.VerifyDifferences.Count > 0 ? $" {TimeFormatHelper.Pluralize(result.VerifyDifferences.Count, "difference")} {(result.VerifyDifferences.Count == 1 ? "remains" : "remain")} after verify." : "")
                + (refused.Count > 0 ? $" {plan.Message}" : ""), plan.Id, ct);
            _engine.PollSoon();
            if (ZonesChanged != null && ChangedZones(doc, result))
                _ = Task.Run(() => AfterZonesSettleAsync(plan.Id));
            // In the background: the apply returns now, and the Security Audit page shows the new config without a Run Audit.
            // The wait lets UniFi settle what it derives from the writes: an audit 1.5 s after a zone apply still read the old zones.
            if (_evaluator != null && ImpactAnalyzer.Triggers(doc.Collections))
                _ = Task.Run(async () =>
                {
                    await Task.Delay(AuditSettleDelay);
                    await _evaluator.RunSecurityAuditAsync(Slug);
                });
            return null;
        }
        finally
        {
            _applyLock.Release();
        }
    }

    /// <summary>Whether the plan created or deleted a firewall zone, by a write that applied.</summary>
    internal static bool ChangedZones(PlanDocument doc, PlanResult result)
    {
        var applied = result.Operations.Where(o => o.Outcome == "Applied").Select(o => o.Key).ToHashSet(StringComparer.Ordinal);
        return doc.Operations.Any(o => o.Collection == "firewall_zone" && o.Action is PlanAction.Create or PlanAction.Delete && applied.Contains(o.Key));
    }

    /// <summary>Waits for the gateway to finish provisioning (or ten minutes at most), then calls <see cref="ZonesChanged"/>.</summary>
    internal async Task AfterZonesSettleAsync(int planId)
    {
        try
        {
            await Task.Delay(ZoneSettleFirstWait);
            var deadline = DateTime.UtcNow + ZoneSettleLimit;
            while (DateTime.UtcNow < deadline && await GatewaysSettledAsync(CancellationToken.None) == false)
                await Task.Delay(ZoneSettlePoll);
            await ZonesChanged!(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Plan {Plan} changed firewall zones; Threat Intelligence was not told", planId);
        }
    }

    /// <summary>Whether every adopted gateway is connected (state 1); null when the device list does not load.</summary>
    private async Task<bool?> GatewaysSettledAsync(CancellationToken ct) => (await GatewayStateAsync(ct, fresh: true)).Settled;

    private (DateTime At, bool? Settled, bool Any) _gatewayState;
    private static readonly TimeSpan GatewayStateMaxAge = TimeSpan.FromSeconds(4);

    /// <summary>
    /// The gateway check for the page indicator: whether any gateway is adopted, and whether all are connected.
    /// Cached a few seconds so every open tab shares one device read; the plan gates pass <paramref name="fresh"/>.
    /// </summary>
    /// <summary>For the indicator: true while any adopted gateway is not connected, null with no gateway or no device list.</summary>
    internal async Task<bool?> GatewayProvisioningAsync(CancellationToken ct)
    {
        var (settled, any) = await GatewayStateAsync(ct);
        return any && settled is { } s ? !s : null;
    }

    internal async Task<(bool? Settled, bool Any)> GatewayStateAsync(CancellationToken ct, bool fresh = false)
    {
        var cached = _gatewayState;
        if (!fresh && DateTime.UtcNow - cached.At < GatewayStateMaxAge) return (cached.Settled, cached.Any);
        var r = await _engine.Api.SendAsync(UniFiApiScope.SiteV1, HttpMethod.Get, "stat/device", null, ct);
        if (!r.IsSuccess) return (null, false);
        var gateways = (ConfigSnapshotReader.ExtractList(r.Body) ?? [])
            .Where(d => ConfigCollections.IsGateway(d) && d["adopted"]?.GetValueKind() != System.Text.Json.JsonValueKind.False)
            .ToList();
        var settled = gateways.All(d => d["state"]?.ToString() == "1");
        _gatewayState = (DateTime.UtcNow, settled, gateways.Count > 0);
        return (settled, gateways.Count > 0);
    }

    /// <summary>
    /// Whether a gateway is adopted: without one, gateway-bound writes (routes, NAT, port forwards,
    /// traffic routes, QoS) are refused, so they wait instead of failing the plan (grounding: blank console).
    /// </summary>
    internal static bool HasGateway(ConfigState live) =>
        live.Get("device").Any(d => ConfigCollections.IsGateway(d)
                                    && d["adopted"]?.GetValueKind() != System.Text.Json.JsonValueKind.False);

    /// <summary>Differences left between the plan's intent and the console after it applied (class F).</summary>
    internal static List<string> VerifyAgainst(PlanDocument doc, ConfigState before, ConfigState after, IReadOnlySet<string>? waiting = null)
    {
        var intended = PlanBuilder.PlannedState(before, doc);
        var diffs = new List<string>();
        // A reference to an object this plan created compares as the ID the console gave it.
        var createdIds = doc.Operations.Where(o => o.Action == PlanAction.Create && o.ObjectId != null)
            .ToDictionary(o => PlanBuilder.RefPrefix + o.Key, o => o.ObjectId!, StringComparer.Ordinal);
        var unresolved = false;
        JsonNode? ResolveRefs(JsonNode? node) => node switch
        {
            JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, ResolveRefs(p.Value)))),
            JsonArray a => new JsonArray(a.Select(ResolveRefs).ToArray()),
            JsonValue v when v.TryGetValue<string>(out var s) && s.StartsWith(PlanBuilder.RefPrefix, StringComparison.Ordinal) =>
                createdIds.TryGetValue(s, out var id) ? JsonValue.Create(id) : MarkUnresolved(v),
            _ => node?.DeepClone(),
        };
        JsonNode MarkUnresolved(JsonValue v) { unresolved = true; return v.DeepClone(); }

        foreach (var op in doc.Operations.Where(o => o.Action is PlanAction.Update or PlanAction.Create))
        {
            if (waiting?.Contains(op.Key) == true) continue;
            var def = ConfigCollections.Get(op.Collection);
            if (def == null) continue;
            var want = intended.Get(op.Collection).FirstOrDefault(o => ConfigState.IdOf(o) == op.ObjectId || ConfigState.IdOf(o) == PlanBuilder.RefPrefix + op.Key);
            var got = after.Get(op.Collection).FirstOrDefault(o => op.ObjectId != null && ConfigState.IdOf(o) == op.ObjectId)
                      ?? after.Get(op.Collection).FirstOrDefault(o => ConfigState.DisplayName(def, o) == op.ObjectName);
            if (want == null) continue;
            if (got == null) { diffs.Add($"{def.Noun} {op.ObjectName}: not on the Console"); continue; }
            foreach (var field in op.WriteFields)
            {
                if (ConfigCollections.IsSecretField(def, field)) continue;
                unresolved = false;
                var w = ResolveRefs(want[field]);
                if (unresolved) continue;
                if (PlanExecutor.NormalizedFields.GetValueOrDefault(op.Collection, []).Contains(field)
                    || PlanExecutor.IsNormalizedHere(op.Collection, field, got)) continue;
                var single = ConfigDiffEngine.CompareObjects(def, new JsonObject { [field] = w?.DeepClone() }, new JsonObject { [field] = got[field]?.DeepClone() });
                if (single != null) diffs.Add($"{def.Noun} {op.ObjectName}: {ChangeDescriber.LabelFor(field)} did not land");
            }
        }
        return diffs;
    }

    /// <summary>
    /// A report from the On-Site Agent about a revert it held: it reverted (or tried to) while the
    /// server could not see the site, or it is holding because every local check passed.
    /// </summary>
    public async Task OnAgentReportAsync(int agentId, AgentProtocol.ConfigRevertReport report, CancellationToken ct)
    {
        var plan = await _engine.Repositories.UseAsync((r, c) => r.GetPlanAsync((int)report.PlanId, c), ct);
        if (plan != null && plan.Status is ConfigPlanStatus.Watching or ConfigPlanStatus.Applied)
        {
            if (report.State is AgentProtocol.ConfigRevert.Reverted or AgentProtocol.ConfigRevert.RevertFailed)
            {
                var reverted = report.State == AgentProtocol.ConfigRevert.Reverted;
                plan.Status = reverted ? ConfigPlanStatus.Reverted : ConfigPlanStatus.Failed;
                plan.Message = report.Detail;
                _informTried.TryRemove(plan.Id, out _);
                plan.CompletedAt = DateTime.UtcNow;
                _misses.TryRemove(plan.Id, out _);
                await _engine.Repositories.UseAsync((r, c) => r.UpdatePlanAsync(plan, c), ct);
                Audit(AuditActions.ChangeControlPlanReverted, plan, reverted ? AuditOutcomes.Success : AuditOutcomes.Failure,
                    new { by = "On-Site Agent", report.Detail, report.CallsOk, report.CallsFailed });
                await Publish(ChangeAlerts.PlanReverted, reverted ? AlertSeverity.Warning : AlertSeverity.Critical,
                    reverted ? $"Plan reverted by the On-Site Agent: {plan.Name}" : $"On-Site Agent revert incomplete: {plan.Name}",
                    report.Detail + (reverted ? "" : " Roll Back to the pinned snapshot from Change Control."), plan.Id, ct);
                _engine.PollSoon();
            }
            else if (report.State == AgentProtocol.ConfigRevert.Held)
            {
                plan.Message = report.Detail;
                await _engine.Repositories.UseAsync((r, c) => r.UpdatePlanAsync(plan, c), ct);
            }
        }
        AgentRevert?.AcknowledgeReport(agentId, report.PlanId);
    }

    /// <summary>Plans due to apply, commit-confirmed watches, and reports. Called from the registry tick.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        var plans = await _engine.Repositories.UseAsync((r, c) => r.GetPlansAsync(
            [ConfigPlanStatus.Approved, ConfigPlanStatus.Scheduled, ConfigPlanStatus.Watching, ConfigPlanStatus.Applied], 50, c), ct);
        var now = DateTime.UtcNow;
        foreach (var plan in plans)
        {
            try
            {
                if (plan.Status is ConfigPlanStatus.Approved or ConfigPlanStatus.Scheduled && plan.ScheduledFor is { } at && at <= now && _engine.Api.IsConnected)
                {
                    // Readiness was checked when it was booked (with the booker's role) or approved
                    // (by a Site Admin); the audit names that person.
                    var booker = plan.ApprovedBy ?? plan.AppliedBy ?? "Network Optimizer";
                    var why = await ApplyAsync(plan.Id, new PlanActor($"{booker} (scheduled)", IsSiteAdmin: true),
                        requireApproval: false, automatic: true, ct);
                    if (why != null) _logger.LogWarning("Scheduled plan {Plan} did not apply: {Why}", plan.Id, why);
                }
                else if (plan.Status == ConfigPlanStatus.Watching)
                {
                    await WatchAsync(plan, ct);
                }
                else if (plan.Status == ConfigPlanStatus.Applied && plan.ReportJson == null && plan.CompletedAt is { } done
                         && now - done > ReportDelay && plan.Kind != ConfigPlanKind.Revert && _engine.Api.IsConnected)
                {
                    await BuildReportAsync(plan, ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Change Control plan tick failed for plan {Plan}", plan.Id);
            }
        }
    }

    private async Task<HashSet<string>> OnlineDevicesAsync(CancellationToken ct)
    {
        var r = await _engine.Api.SendAsync(UniFiApiScope.SiteV1, HttpMethod.Get, "stat/device", null, ct);
        if (!r.IsSuccess) return [];
        return (ConfigSnapshotReader.ExtractList(r.Body) ?? [])
            .Where(d => d["state"]?.ToString() == "1")
            .Select(d => d["mac"]?.ToString()?.ToLowerInvariant() ?? "")
            .Where(m => m.Length > 0).ToHashSet();
    }

    /// <summary>
    /// Commit-confirmed: every device online before the apply stays online, and when the plan
    /// touched the WAN path, the internet stays reachable. Two misses in a row revert the plan.
    /// </summary>
    private async Task WatchAsync(ConfigPlan plan, CancellationToken ct)
    {
        var doc = Open(plan);
        var expected = doc.Context.GetValueOrDefault("watch_online", "").Split(',', StringSplitOptions.RemoveEmptyEntries);

        if (!_engine.Api.IsConnected)
        {
            // An armed agent decides locally. Otherwise the server cannot revert what it cannot reach:
            // it says so once, with the devices and the recovery step, and keeps watching.
            if (plan.AgentRevertArmed) return;
            if (_misses.AddOrUpdate(plan.Id, 1, (_, n) => n + 1) == MissesToRevert)
                await Publish(ChangeAlerts.PlanFailed, AlertSeverity.Critical, $"UniFi Console unreachable after: {plan.Name}",
                    $"Network Optimizer lost the UniFi Console after applying this plan, so it cannot revert it. Watched: {string.Join(", ", expected)}. "
                    + "If the change cut the path, restore the snapshot taken before the apply from the UniFi Console's own backup, or SSH to an affected device and run set-inform with the Console's inform URL.",
                    plan.Id, ct);
            return;
        }

        if (plan.WatchUntil is { } until && DateTime.UtcNow >= until)
        {
            plan.Status = ConfigPlanStatus.Applied;
            plan.Message = null;
            _misses.TryRemove(plan.Id, out _);
            _informTried.TryRemove(plan.Id, out _);
            await _engine.Repositories.UseAsync((r, c) => r.UpdatePlanAsync(plan, c), ct);
            if (plan.AgentRevertArmed && AgentRevert != null) await AgentRevert.ConfirmAsync(plan, ct);
            return;
        }

        var offline = doc.WatchDevices ? await GoneDevicesAsync(expected, ct) : [];
        string? reason = null;
        if (offline is null) reason = "The device list did not load";
        else if (offline.Count > 0) reason = $"{offline.Count} network device{(offline.Count == 1 ? "" : "s")} went offline";
        else if (doc.WatchInternet && doc.Context.GetValueOrDefault(InternetBeforeContext) == "true"
                 && await InternetReachableAsync(ct) == false) reason = "Internet reachability was lost";

        if (reason == null)
        {
            _misses.TryRemove(plan.Id, out _);
            return;
        }
        var misses = _misses.AddOrUpdate(plan.Id, 1, (_, n) => n + 1);
        if (misses < MissesToRevert) return;

        // Never auto-revert a re-address across a management network: network devices drop while they move to their
        // new addresses (or until the console moves), and a revert written meanwhile is what they would provision.
        if (AlertsInsteadOfRevert(doc))
        {
            if (misses == MissesToRevert)
            {
                var title = $"Network devices offline after: {plan.Name}";
                var message = MovesConsolePath(doc) && ConsoleFollows(doc)
                    ? $"{reason} after a Re-address that moved the UniFi Console's Network. The UniFi Console runs on the Gateway and moves with it, so Network Devices "
                      + "reconnect once the Gateway provisions its new addresses, and Network Optimizer does not revert this Plan. If one stays offline, Roll Back in Review Plan puts the old addresses back."
                    : MovesConsolePath(doc)
                    ? $"{reason} after a Re-address that moved the UniFi Console's Network. Network Devices reach the UniFi Console at its old address until it moves too, "
                      + "so Network Optimizer does not revert this Plan. Move the UniFi Console to its new address; Roll Back in Review Plan puts the old addresses back."
                    : $"{reason} after a Re-address that moved their management network ({doc.Context[ReaddressManagementContext]}). Network Devices reconnect at their new addresses "
                      + "once the Gateway provisions them, so Network Optimizer does not revert this Plan. If one stays offline, Roll Back in Review Plan puts the old addresses back.";
                await Publish(ChangeAlerts.PlanFailed, AlertSeverity.Warning, title, message, plan.Id, ct);
                var gone = plan.Kind == ConfigPlanKind.Readdress ? InformTargets(doc, offline ?? []) : [];
                if (gone.Count > 0)
                {
                    // Off the tick, so the watch's timing is the same with or without SSH; its outcome follows the alert.
                    var planId = plan.Id;
                    var planName = plan.Name;
                    InformFallback = Task.Run(async () =>
                    {
                        try
                        {
                            List<SetInformResult> results;
                            try { results = await SetInformAsync(planId, planName, gone, CancellationToken.None); }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "set-inform pass failed for plan {Plan}", planId);
                                results = [.. gone.Select(d => new SetInformResult(d, SetInformOutcome.Failed))];
                            }
                            await Publish(ChangeAlerts.PlanFailed, AlertSeverity.Warning, $"{SetInformTitle}{planName}",
                                DescribeSetInform(results).TrimStart(), planId, CancellationToken.None);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Could not publish the set-inform outcome for plan {Plan}", planId);
                        }
                    }, CancellationToken.None);
                }
            }
            return;
        }
        _misses.TryRemove(plan.Id, out _);

        // Never revert a revert: its "before" is the state after the original change.
        if (plan.Kind == ConfigPlanKind.Revert)
        {
            plan.Status = ConfigPlanStatus.Applied;
            plan.Message = $"{reason} after the revert.";
            await _engine.Repositories.UseAsync((r, c) => r.UpdatePlanAsync(plan, c), ct);
            await Publish(ChangeAlerts.PlanFailed, AlertSeverity.Critical, $"Problem after revert: {plan.Name}",
                $"{reason} after the revert applied. Offline: {string.Join(", ", offline ?? [])}. "
                + "Check the device's uplink; if it stays offline, SSH to it and run set-inform with the UniFi Console's inform URL.", plan.Id, ct);
            return;
        }
        await RevertAsync(plan.Id, reason, offline ?? [], automatic: true, ct);
    }

    /// <summary>Device SSH has credentials on this site; null or false skips every set-inform attempt.</summary>
    public Func<CancellationToken, Task<bool>>? DeviceSshConfigured { get; set; }

    /// <summary>Gateway SSH has credentials on this site; the gateway's set-inform goes through it.</summary>
    public Func<CancellationToken, Task<bool>>? GatewaySshConfigured { get; set; }

    /// <summary>Runs a command on a UniFi device through <see cref="Ssh.DeviceSshRouter"/> (the gateway through Gateway SSH).</summary>
    public Func<Ssh.DeviceSshTarget, string, TimeSpan, CancellationToken, Task<(bool Success, string Output)>>? RunDeviceSsh { get; set; }

    /// <summary>The last background set-inform pass and its alert, for tests to await.</summary>
    internal Task InformFallback { get; private set; } = Task.CompletedTask;

    internal static TimeSpan SetInformTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Title prefix of the follow-up alert that reports the set-inform pass.</summary>
    internal const string SetInformTitle = "Re-point over SSH after: ";
    private readonly ConcurrentDictionary<int, ConcurrentDictionary<string, byte>> _informTried = new();

    /// <summary>What happened to one offline device in the set-inform pass.</summary>
    internal enum SetInformOutcome { Repointed, Failed, NoAddress, NoSsh, NoGatewaySsh, TriedBefore }

    internal sealed record SetInformResult(InformDevice Device, SetInformOutcome Outcome, string? Address = null);

    private const int SetInformParallel = 4;

    /// <summary>
    /// The re-address plan's devices that are offline now, from the verdicts stored when it was built. A device whose
    /// inform host did not move is offline for another reason: set-inform would only replace its working URL.
    /// </summary>
    internal static List<InformDevice> InformTargets(PlanDocument doc, IReadOnlyCollection<string> offline)
    {
        if (offline.Count == 0 || !doc.Context.TryGetValue(ReaddressInform.Context, out var json)) return [];
        var gone = offline.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (JsonSerializer.Deserialize<List<InformDevice>>(json) ?? [])
            .Where(d => gone.Contains(d.Mac) && d.Route != InformRoute.NotAffected).ToList();
    }

    /// <summary>
    /// set-inform over SSH on each offline device, once per device per plan: the new static address first, then
    /// the old one, where a device that never provisioned still sits. Never writes to the Console.
    /// </summary>
    internal async Task<List<SetInformResult>> SetInformAsync(int planId, string planName, IReadOnlyList<InformDevice> gone, CancellationToken ct)
    {
        var run = RunDeviceSsh;
        bool ssh;
        try { ssh = run != null && DeviceSshConfigured != null && await DeviceSshConfigured(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not read the Device SSH settings for plan {Plan}", planId);
            ssh = false;
        }
        var gatewaySsh = false;
        if (ssh && gone.Any(d => d.Role == DeviceType.Gateway))
        {
            try { gatewaySsh = GatewaySshConfigured != null && await GatewaySshConfigured(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Could not read the Gateway SSH settings for plan {Plan}", planId); }
        }
        var tried = _informTried.GetOrAdd(planId, _ => new(StringComparer.OrdinalIgnoreCase));
        using var slots = new SemaphoreSlim(SetInformParallel);
        var results = await Task.WhenAll(gone.Select(async d =>
        {
            var gateway = d.Role == DeviceType.Gateway;
            if (!gateway && d.NewIp == null && d.OldIp == null) return new SetInformResult(d, SetInformOutcome.NoAddress);
            if (!ssh) return new SetInformResult(d, SetInformOutcome.NoSsh);
            if (gateway && !gatewaySsh) return new SetInformResult(d, SetInformOutcome.NoGatewaySsh);
            if (!tried.TryAdd(d.Mac, 0)) return new SetInformResult(d, SetInformOutcome.TriedBefore);
            await slots.WaitAsync(ct);
            try { return await DialAsync(d); }
            finally { slots.Release(); }
        }));
        return [.. results];

        async Task<SetInformResult> DialAsync(InformDevice d)
        {
            var gateway = d.Role == DeviceType.Gateway;
            // The gateway is dialed at Gateway SSH's own host, so one attempt.
            var hosts = gateway ? [d.NewIp ?? d.OldIp ?? ""] : new[] { d.NewIp, d.OldIp }.OfType<string>().Distinct().ToArray();
            foreach (var host in hosts)
            {
                var command = ReaddressInform.SshCommand(d, atOldAddress: !gateway && host != d.NewIp);
                (bool Success, string Output) r;
                try { r = await run!(new Ssh.DeviceSshTarget(d.Mac, host, d.Role), command, SetInformTimeout, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { r = (false, ex.Message); }
                _audit?.Log(AuditEventBuilder.FromSystem(AuditCategories.Action, AuditActions.ChangeControlDeviceInformSet,
                    r.Success ? AuditOutcomes.Success : AuditOutcomes.Failure, targetType: "device", targetId: d.Mac, targetName: d.Name,
                    siteSlug: Slug, details: new { planId, plan = planName, address = host, command, output = r.Output.Length > 200 ? r.Output[..200] : r.Output }));
                if (r.Success) return new SetInformResult(d, SetInformOutcome.Repointed, host);
            }
            return new SetInformResult(d, SetInformOutcome.Failed);
        }
    }

    /// <summary>The alert's set-inform lines: where it was sent, and the exact command for each device still to do by hand.</summary>
    internal static string DescribeSetInform(IReadOnlyList<SetInformResult> results)
    {
        var text = "";
        var done = results.Where(r => r.Outcome == SetInformOutcome.Repointed).ToList();
        if (done.Count > 0) text += $" set-inform sent over SSH: {NameList(done.Select(r => $"{r.Device.Name} at {r.Address}"))}.";
        // Reached at its old address, a device accepts set-inform but has no route to the Console's new one without the host route.
        var stuck = done.Where(r => r.Address != r.Device.NewIp && r.Device.ConsoleOnLink).ToList();
        var hand = results.Where(r => r.Outcome != SetInformOutcome.Repointed).Concat(stuck).ToList();
        if (hand.Count == 0) return text;
        if (hand.Any(r => r.Outcome == SetInformOutcome.NoSsh)) text += " Device SSH is not configured.";
        else if (hand.Any(r => r.Outcome == SetInformOutcome.NoGatewaySsh)) text += " Gateway SSH is not configured.";
        // The rewritten policies refuse old-subnet sources, so the person dials from a host that already moved.
        text += $" {(done.Count > 0 ? "For the rest, or one that stays offline, SSH to it" : "SSH to each Device")} at the address shown, from a host already on its new address, and run: ";
        static string Where(InformDevice d) =>
            d.NewIp == null ? d.Role == DeviceType.Gateway ? "the Gateway" : d.OldIp != null ? $"DHCP, last at {d.OldIp}" : "DHCP, address unknown"
            : d.OldIp != null && d.OldIp != d.NewIp ? $"{d.NewIp}, or {d.OldIp} if it never moved" : d.NewIp;
        text += string.Join("; ", hand.Select(r => $"{r.Device.Name} ({Where(r.Device)}): {ReaddressInform.HandCommand(r.Device)}")) + ".";
        return hand.Any(r => r.Device.ConsoleOnLink) ? text + " <if> is the interface holding the Device's address (br0, eth0)." : text;
    }

    /// <summary>
    /// Watched devices now gone (missing, or state 0 disconnected, 6 heartbeat missed, 9 inform
    /// error, 11 isolated). Provisioning and upgrading are not gone: a gateway provisions for about
    /// two minutes after a config write. Null when the device list does not load.
    /// </summary>
    private async Task<List<string>?> GoneDevicesAsync(IReadOnlyCollection<string> expected, CancellationToken ct)
    {
        var r = await _engine.Api.SendAsync(UniFiApiScope.SiteV1, HttpMethod.Get, "stat/device", null, ct);
        if (!r.IsSuccess) return null;
        var state = (ConfigSnapshotReader.ExtractList(r.Body) ?? [])
            .Where(d => d["mac"] != null)
            .GroupBy(d => d["mac"]!.ToString().ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.First()["state"]?.ToString() ?? "");
        return expected.Where(m => !state.TryGetValue(m, out var s) || s is "0" or "6" or "9" or "11").ToList();
    }

    /// <summary>
    /// Internet reachability from the console's own health: the "www" subsystem (the gateway's own
    /// internet test) or, without it, the "wan" subsystem. Null when there is no signal: a site with
    /// no gateway reports "unknown" for both.
    /// </summary>
    private async Task<bool?> InternetReachableAsync(CancellationToken ct)
    {
        var r = await _engine.Api.SendAsync(UniFiApiScope.SiteV1, HttpMethod.Get, "stat/health", null, ct);
        if (!r.IsSuccess) return false;
        var subsystems = ConfigSnapshotReader.ExtractList(r.Body) ?? [];
        var www = subsystems.FirstOrDefault(s => s["subsystem"]?.ToString() == "www")
                  ?? subsystems.FirstOrDefault(s => s["subsystem"]?.ToString() == "wan");
        return HealthReachable(www?["status"]?.ToString());
    }

    /// <summary>A health status as reachability: "ok" is reachable, "unknown" or none is no signal.</summary>
    internal static bool? HealthReachable(string? status) => status switch
    {
        "ok" => true,
        null or "" or "unknown" => null,
        _ => false,
    };

    /// <summary>Context key: internet was reachable before the apply, so the watch may hold the plan to it.</summary>
    private const string InternetBeforeContext = "watch_internet_before";

    /// <summary>
    /// Puts back the pre-apply snapshot for the objects a plan touched, as a Revert plan applied at once.
    /// Where the revert cannot reach a device, the alert names it and the recovery step.
    /// </summary>
    /// <param name="by">The person reverting; null for the automatic watch, which acts as Site Admin.</param>
    public async Task<string?> RevertAsync(int planId, string reason, IReadOnlyList<string> offlineMacs, bool automatic, CancellationToken ct, PlanActor? by = null)
    {
        var loaded = await LoadAsync(planId, ct);
        if (loaded == null) return "Plan not found.";
        var (plan, doc, _) = loaded.Value;
        if (plan.PreApplySnapshotId is not { } snapId || await _engine.LoadSnapshotStateAsync(snapId, ct) is not { } before)
            return "The snapshot taken before the apply is not available.";
        // The server reverts now, so the agent must not replay the same revert later.
        if (plan.AgentRevertArmed && AgentRevert != null) await AgentRevert.CancelAsync(plan, ct);

        var touched = doc.Operations.Where(o => o.ObjectId != null).Select(o => (o.Collection, o.ObjectId!)).ToHashSet();
        var revert = await CreateAsync(ConfigPlanKind.Revert, $"Revert: {plan.Name}", $"Snapshot before {plan.Name}", snapId, null,
            before, new PlanOptions { OnlyObjects = touched, Collections = doc.Collections.ToHashSet() },
            automatic ? "Network Optimizer" : "Roll Back", ct, ReaddressRevertOrder(doc, before));
        revert.RevertOfPlanId = plan.Id;
        await _engine.Repositories.UseAsync((r, c) => r.UpdatePlanAsync(revert, c), ct);

        var revertDoc = Open(revert);
        // A person who is not a Site Admin never gets a lockout confirmation typed for them: that
        // revert stays a draft for a Site Admin in Review Plan.
        if (by is { IsSiteAdmin: false } && PlanReadiness.HasCertainLockout(revertDoc))
            return $"The revert would cut a device off from management. A Site Admin applies it from Review Plan ({revert.Name}).";
        // A revert puts back what was there; nothing else in it needs acknowledging.
        var acks = new PlanAcknowledgements
        {
            Items = revertDoc.Operations.Select(o => o.Key).ToHashSet(),
            Regressions = revertDoc.Regressions.Select(r => r.Key).ToHashSet(),
            TypedConfirmation = PlanReadiness.ConfirmationText(revertDoc),
        };
        await SaveAcknowledgementsAsync(revert.Id, acks, ct);
        var why = await ApplyAsync(revert.Id, by ?? new PlanActor("Network Optimizer", IsSiteAdmin: true), requireApproval: false, automatic: by == null, ct);

        plan = (await _engine.Repositories.UseAsync((r, c) => r.GetPlanAsync(planId, c), ct))!;
        // Reverted only when the revert went through; otherwise the change may still be live.
        plan.Status = why == null ? ConfigPlanStatus.Reverted : ConfigPlanStatus.Failed;
        plan.Message = why == null ? reason : $"{reason}. The revert did not apply: {why}";
        _informTried.TryRemove(planId, out _);
        plan.CompletedAt = DateTime.UtcNow;
        await _engine.Repositories.UseAsync((r, c) => r.UpdatePlanAsync(plan, c), ct);

        var names = offlineMacs.Count == 0 ? "" : $" Offline: {string.Join(", ", offlineMacs)}.";
        var recovery = offlineMacs.Count > 0 ? " If a device stays offline, SSH to it and run set-inform with the UniFi Console's inform URL." : "";
        // A person's own Roll Back that went through is news, like their apply; the watch's revert, or
        // a revert that did not finish, means something broke.
        var severity = !automatic && why == null ? AlertSeverity.Info : AlertSeverity.Critical;
        // Said by who reverted: the watch acted on its own; a person's Roll Back already names them in the reason.
        var outcome = automatic
            ? "Network Optimizer put back the snapshot taken before the apply" + (why == null ? "." : $", but the revert did not finish: {why}")
            : why == null ? "The snapshot taken before the apply is back." : $"The revert did not finish: {why}";
        await Publish(ChangeAlerts.PlanReverted, severity, $"Plan reverted: {plan.Name}", $"{reason}.{names} {outcome}" + recovery, plan.Id, ct);
        if (automatic) Audit(AuditActions.ChangeControlPlanReverted, plan, why == null ? AuditOutcomes.Success : AuditOutcomes.Failure, new { reason, offline = offlineMacs, why });
        return why;
    }

    /// <summary>The before/after report, through Firmware Rollout's builder (spec: reuse it).</summary>
    private async Task BuildReportAsync(ConfigPlan plan, CancellationToken ct)
    {
        var doc = Open(plan);
        var started = plan.StartedAt ?? plan.CompletedAt!.Value;
        var done = plan.CompletedAt!.Value;
        var macs = new List<(string Mac, string Name, string Model, string Type)>();
        if (plan.PostApplySnapshotId is { } postId && await _engine.LoadSnapshotStateAsync(postId, ct) is { } state)
        {
            var touchedDevices = doc.Operations.Where(o => o.Collection == "device").Select(o => o.ObjectId).ToHashSet();
            foreach (var d in state.Get("device"))
            {
                var type = d[ConfigCollections.DeviceMetaField]?["type"]?.ToString() ?? "";
                var isGateway = ConfigCollections.IsGateway(d);
                if (!touchedDevices.Contains(ConfigState.IdOf(d)) && !isGateway) continue;
                macs.Add((d["mac"]?.ToString() ?? "", ConfigState.DisplayName(ConfigCollections.Get("device"), d), d["model"]?.ToString() ?? "", type));
            }
        }

        var steps = new List<FirmwareRolloutStep>();
        foreach (var (mac, name, model, type) in macs)
        {
            RolloutResourceStats? pre = null, post = null;
            if (_stats != null)
            {
                pre = await _stats(mac, started - ReportWindow, started, ct);
                post = await _stats(mac, done, done + ReportWindow, ct);
            }
            steps.Add(new FirmwareRolloutStep
            {
                DeviceMac = mac,
                DeviceName = name,
                Model = model,
                DeviceType = type,
                State = FirmwareRolloutStepState.LitmusPassed,
                BackAt = done,
                PreStatsJson = pre == null ? null : JsonSerializer.Serialize(pre),
                PostStatsJson = post == null ? null : JsonSerializer.Serialize(post),
            });
        }

        var incidents = await _engine.Repositories.UseAsync((r, c) => ChangeIncidents.StartedAsync(r, started, done + ChangeControlSiteEngine.IncidentWindow, c), ct);
        var rolloutPlan = new FirmwareRolloutPlan { StartedAt = started, CompletedAt = done, CreatedBy = plan.AppliedBy ?? "" };
        var rolloutDoc = new RolloutPlanDocument();
        rolloutDoc.Notes.Add($"Change Control plan: {plan.Name}");
        foreach (var s in incidents)
            rolloutDoc.Notes.Add($"Incident after{(s.IsWan ? " (WAN)" : "")}: {s.Incident.Title} ({await AlertTimeAsync(s.Incident.FirstTriggeredAt, ct)})");
        var report = RolloutReportBuilder.Build(rolloutPlan, rolloutDoc, steps, DateTime.UtcNow);
        foreach (var row in report.Rows) row.Outcome = "Applied";
        plan.ReportJson = JsonSerializer.Serialize(report);
        await _engine.Repositories.UseAsync((r, c) => r.UpdatePlanAsync(plan, c), ct);
    }

    /// <summary>Moves Network Optimizer's own settings for a site's subnets (applied, revert, failure-safe).</summary>
    public Func<IReadOnlyList<SubnetMove>, IReadOnlyList<string>, CancellationToken, Task<List<SettingRewrite>>>? MoveSettings { get; set; }

    /// <summary>Plan context key carrying a re-address plan's subnet moves (JSON).</summary>
    public const string ReaddressContext = "readdress";

    /// <summary>Plan context key carrying the WAN and VPN ranges a re-address leaves alone (JSON string list).</summary>
    public const string ReaddressRemoteContext = "readdress_remote";

    /// <summary>Plan context key carrying the operation keys of the networks that hold the console's path (comma-separated).</summary>
    public const string ReaddressPathContext = "readdress_path";

    /// <summary>A re-address that moves the network holding the console, or Network Optimizer's path to it.</summary>
    /// <summary>
    /// For a re-address that stopped part way: which networks moved and which did not, since a half-moved
    /// gateway and its clients need the rest moved (or Roll Back) and the reader cannot tell from the error.
    /// </summary>
    internal static string MovedNetworks(PlanDocument doc, PlanResult result)
    {
        if (!doc.Context.ContainsKey(ReaddressContext)) return "";
        var applied = result.Operations.Where(o => o.Outcome == "Applied").Select(o => o.Key).ToHashSet(StringComparer.Ordinal);
        var networks = doc.Operations.Where(o => o.Collection == "networkconf").ToList();
        var moved = networks.Where(o => applied.Contains(o.Key)).Select(o => o.ObjectName).ToList();
        var notMoved = networks.Where(o => !applied.Contains(o.Key)).Select(o => o.ObjectName).ToList();
        return moved.Count == 0 ? " No network moved."
            : $" Moved: {string.Join(", ", moved)}." + (notMoved.Count > 0 ? $" Not moved: {string.Join(", ", notMoved)}." : "");
    }

    /// <summary>
    /// A re-address rolls back into the same refusals in reverse (honeypots and reservations checked against the
    /// subnets in place), so its revert takes the same write order: networks holding the console's path last,
    /// gateway last among devices, honeypots off before the networks, reservations carried after them.
    /// </summary>
    internal static Action<PlanDocument>? ReaddressRevertOrder(PlanDocument original, ConfigState before)
    {
        if (!original.Context.TryGetValue(ReaddressContext, out var movesJson)) return null;
        var pathKeys = original.Context.GetValueOrDefault(ReaddressPathContext, "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var pathNetworks = original.Operations.Where(o => o.Collection == "networkconf" && o.ObjectId != null && pathKeys.Contains(o.Key))
            .Select(o => o.ObjectId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var gateways = ChangeControlService.GatewayIds(before);
        var reversed = Readdressing.Reverse(JsonSerializer.Deserialize<List<SubnetMove>>(movesJson) ?? []);
        return d =>
        {
            ChangeControlService.CarryReservations(d, before);
            ChangeControlService.OrderReaddressWrites(d, pathNetworks, gateways, reversed, ChangeControlService.DeviceDepths(before));
            d.Context[ReaddressContext] = JsonSerializer.Serialize(reversed);
            if (original.Context.TryGetValue(ReaddressRemoteContext, out var remote)) d.Context[ReaddressRemoteContext] = remote;
        };
    }

    /// <summary>Names for a plan message, the first <paramref name="shown"/> and a count of the rest.</summary>
    internal static string NameList(IEnumerable<string> names, int shown = 10)
    {
        var list = names.Distinct().ToList();
        return string.Join(", ", list.Take(shown)) + (list.Count > shown ? $" and {list.Count - shown} more" : "");
    }

    public static bool MovesConsolePath(PlanDocument doc) =>
        doc.Context.TryGetValue(ReaddressPathContext, out var keys) && keys.Length > 0;

    /// <summary>Context key: the Console runs on the gateway (or a CloudKey), so it moves with the re-address.</summary>
    public const string ReaddressConsoleFollowsContext = "readdress_console_follows";

    /// <summary>The re-address moves a Console that runs on the gateway: it moves with the plan, not after it.</summary>
    public static bool ConsoleFollows(PlanDocument doc) => doc.Context.GetValueOrDefault(ReaddressConsoleFollowsContext) == "true";

    /// <summary>Context key: the management networks a re-address moves, by name.</summary>
    public const string ReaddressManagementContext = "readdress_management";

    /// <summary>
    /// The commit-confirmed watch alerts instead of reverting: a re-address that moves the console's network or a
    /// network device's management network, where network devices dropping is the expected path through it.
    /// </summary>
    public static bool AlertsInsteadOfRevert(PlanDocument doc) =>
        MovesConsolePath(doc) || (doc.Context.TryGetValue(ReaddressManagementContext, out var names) && names.Length > 0);

    /// <summary>
    /// A re-address moves Network Optimizer's own settings with the site once its writes land; a Revert of
    /// one moves them back. A failure here never fails the plan: the console writes already happened.
    /// </summary>
    private async Task MoveOwnSettingsAsync(ConfigPlan plan, PlanDocument doc, CancellationToken ct)
    {
        if (MoveSettings == null) return;
        try
        {
            List<SubnetMove>? moves = null;
            var source = doc;
            if (doc.Context.TryGetValue(ReaddressContext, out var json)) moves = JsonSerializer.Deserialize<List<SubnetMove>>(json);
            else if (plan.Kind == ConfigPlanKind.Revert && plan.RevertOfPlanId is { } original
                     && await LoadAsync(original, ct) is { } o && o.Doc.Context.TryGetValue(ReaddressContext, out var originalJson))
            {
                moves = Readdressing.Reverse(JsonSerializer.Deserialize<List<SubnetMove>>(originalJson) ?? []);
                source = o.Doc;
            }
            if (moves == null || moves.Count == 0) return;
            var remote = source.Context.TryGetValue(ReaddressRemoteContext, out var r) ? JsonSerializer.Deserialize<List<string>>(r) ?? [] : [];
            var moved = await MoveSettings(moves, remote, ct);
            if (moved.Count > 0)
                Audit(AuditActions.ChangeControlPlanApplied, plan, AuditOutcomes.Success,
                    new { networkOptimizerSettingsMoved = moved.Count, settings = string.Join(", ", moved.Select(m => $"{m.Setting} {m.Name}").Distinct()) });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Moving Network Optimizer settings for plan {PlanId} failed", plan.Id);
        }
    }

    private void Audit(string action, ConfigPlan plan, string outcome, object? details) =>
        _audit?.Log(AuditEventBuilder.FromSystem(AuditCategories.Action, action, outcome,
            targetType: "config_plan", targetId: plan.Id.ToString(), targetName: plan.Name, siteSlug: Slug, details: details));

    private async Task Publish(string type, AlertSeverity severity, string title, string message, int planId, CancellationToken ct)
    {
        if (_bus == null) return;
        try
        {
            await _bus.PublishAsync(new AlertEvent
            {
                EventType = type,
                Source = ChangeAlerts.Source,
                Severity = severity,
                Title = title,
                Message = message,
                SourceUrl = ChangeAlerts.PlanUrl(planId),
                SiteSlug = Slug,
                Context = new Dictionary<string, string> { ["plan_id"] = planId.ToString() },
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not publish {Type}", type);
        }
    }
}

/// <summary>Arms and confirms the On-Site Agent's local revert for a plan (spec "Agent sites").</summary>
public interface IAgentRevertArmer
{
    /// <summary>Whether the site has an agent that can hold a revert, on a connection it can replay with.</summary>
    bool CanArm();

    /// <summary>Hands the agent the revert calls and a deadline. False when the agent cannot hold one (older agent).</summary>
    Task<bool> ArmAsync(ConfigPlan plan, PlanDocument doc, int preApplySnapshotId, TimeSpan window, CancellationToken ct);

    /// <summary>Replaces the armed revert once the apply has run, so it also deletes what the plan created.</summary>
    Task RearmAsync(ConfigPlan plan, PlanDocument doc, ConfigState after, DateTime deadline, CancellationToken ct);

    /// <summary>Tells the agent the window passed with every check healthy.</summary>
    Task ConfirmAsync(ConfigPlan plan, CancellationToken ct);

    /// <summary>Tells the agent to drop its revert: the server reverted, or the plan failed before it took effect.</summary>
    Task CancelAsync(ConfigPlan plan, CancellationToken ct);

    /// <summary>Acknowledges an agent's report so it stops resending.</summary>
    void AcknowledgeReport(int agentId, long planId);
}
