using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.Web.Services.Gates;

namespace NetworkOptimizer.Web.Services.ChangeControl;

/// <summary>
/// Change Control for the site in context (spec "RBAC"): Viewer reads everything (secrets always
/// redacted); Operator pins, downloads redacted YAML, edits and builds plans, and applies them (or
/// submits them when approvals are on); Site Admin exports secrets, sets the Baseline, approves, and
/// changes Change Control's settings.
/// </summary>
[MutatingService(SiteScoped = true)]
public interface IChangeControlService
{
    /// <summary>Changes in a range, newest first. NO's own changes are left out unless the setting shows them.</summary>
    [RequireRole(Roles.Viewer)]
    Task<List<ChangeRowView>> GetChangesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default);

    /// <summary>A change's detail: field diffs, impact, before/after numbers, incidents after.</summary>
    [RequireRole(Roles.Viewer)]
    Task<ChangeDetailView?> GetChangeDetailAsync(int changeId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes in the two hours before an incident, for Alerts &amp; Schedule - Incidents. Empty for an
    /// incident a config change cannot cause (<see cref="ChangeIncidents"/>).
    /// </summary>
    [RequireRole(Roles.Viewer)]
    Task<List<ChangeRowView>> GetChangesBeforeAsync(int incidentId, CancellationToken cancellationToken = default);

    /// <summary>The Snapshots tab.</summary>
    [RequireRole(Roles.Viewer)]
    Task<SnapshotListView> GetSnapshotsAsync(CancellationToken cancellationToken = default);

    /// <summary>Compares two snapshots; a null side is the live config ("Now").</summary>
    [RequireRole(Roles.Viewer)]
    Task<CompareView> CompareAsync(int? fromSnapshotId, int? toSnapshotId, CancellationToken cancellationToken = default);

    /// <summary>The timeline lanes for this site.</summary>
    [RequireRole(Roles.Viewer)]
    Task<List<TimelineLane>> GetLanesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default);

    /// <summary>
    /// Rebuilds a recorded change from its two snapshots with the current diff engine, replacing the rows an
    /// older build recorded. Refused for a person's change, whose attribution came from the AUDIT log.
    /// </summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.ChangeControlChangeRecomputed, TargetType = "config_change")]
    Task<int> RecomputeChangeAsync(int changeId, CancellationToken cancellationToken = default);

    /// <summary>Takes a snapshot now.</summary>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.ChangeControlSnapshotTaken, TargetType = "config_snapshot")]
    Task<int?> TakeSnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>Pins a snapshot so retention never thins it.</summary>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.ChangeControlSnapshotPinned, TargetType = "config_snapshot")]
    Task PinSnapshotAsync(int snapshotId, CancellationToken cancellationToken = default);

    /// <summary>Unpins a snapshot.</summary>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.ChangeControlSnapshotUnpinned, TargetType = "config_snapshot")]
    Task UnpinSnapshotAsync(int snapshotId, CancellationToken cancellationToken = default);

    /// <summary>Two snapshots (null: the live config) as YAML for Compare, secrets redacted, the second in the first's object order.</summary>
    [RequireRole(Roles.Operator)]
    Task<(string From, string To)> CompareYamlAsync(int? fromSnapshotId, int? toSnapshotId, IReadOnlyCollection<string>? collections = null, CancellationToken cancellationToken = default);

    /// <summary>A snapshot (null: the live config) as YAML, secrets redacted.</summary>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.ChangeControlYamlDownloaded, TargetType = "config_snapshot")]
    Task<string> DownloadYamlAsync(int? snapshotId, IReadOnlyCollection<string>? collections = null, CancellationToken cancellationToken = default);

    /// <summary>A snapshot (null: live) as YAML with secrets in clear text. Admin only, audited.</summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.ChangeControlSecretsExported, TargetType = "config_snapshot")]
    Task<string> DownloadYamlWithSecretsAsync(int? snapshotId, CancellationToken cancellationToken = default);

    /// <summary>The comparison as text, for Download Diff.</summary>
    [RequireRole(Roles.Viewer)]
    Task<string> DownloadDiffAsync(int? fromSnapshotId, int? toSnapshotId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Edit tab: the YAML of one collection to start from, per-collection object counts, and the
    /// editor's completion schema (JSON, see <see cref="YamlConverter.EditSchema"/>). FileYaml is the same
    /// collection as Download writes it, which an uploaded file's edit marks are measured against.
    /// </summary>
    [RequireRole(Roles.Operator)]
    Task<(string Yaml, Dictionary<string, int> Counts, string Schema, string FileYaml)> GetEditBaseAsync(int? snapshotId, string collection, CancellationToken cancellationToken = default);

    /// <summary>Edit tab's Add: a new object of the collection as YAML, from the Console's create defaults (see <see cref="NewObjects"/>).</summary>
    [RequireRole(Roles.Operator)]
    Task<string> GetNewObjectYamlAsync(int? snapshotId, string collection, CancellationToken cancellationToken = default);

    /// <summary>
    /// Edit tab: the value behind a masked secret (<see cref="YamlConverter.SecretToken"/>) in the
    /// state the edit started from, as a YAML scalar; null when the token leads nowhere. Admin only,
    /// and every reveal is audited with the secret's path.
    /// </summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.ChangeControlSecretRevealed, TargetType = "config_secret")]
    Task<string?> RevealSecretAsync(int? snapshotId, string token, CancellationToken cancellationToken = default);

    /// <summary>Edit tab: a new value from the passphrase engine or the random generator.</summary>
    [RequireRole(Roles.Operator)]
    Task<string> GenerateSecretAsync(Secrets.SecretKind kind, CancellationToken cancellationToken = default);

    /// <summary>Edit tab: checks edited files as they are typed, and counts the objects they change.</summary>
    [RequireRole(Roles.Operator)]
    Task<YamlValidation> ValidateYamlAsync(int? snapshotId, IReadOnlyDictionary<string, string> filesByCollection, CancellationToken cancellationToken = default);

    /// <summary>Settings tab: bytes kept for snapshots and for console backups.</summary>
    [RequireRole(Roles.Viewer)]
    Task<(long SnapshotBytes, long ConsoleBackupBytes)> GetStorageAsync(CancellationToken cancellationToken = default);

    /// <summary>Settings tab: the Change Control alert rules and whether each is on.</summary>
    [RequireRole(Roles.Viewer)]
    Task<List<(string Name, string EventType, bool Enabled)>> GetAlertRulesAsync(CancellationToken cancellationToken = default);

    /// <summary>Builds a Roll Back plan to a snapshot.</summary>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.ChangeControlPlanSaved, TargetType = "config_plan")]
    Task<int> BuildRollbackToSnapshotAsync(int snapshotId, CancellationToken cancellationToken = default);

    /// <summary>Builds a Roll Back plan for one change (its objects only).</summary>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.ChangeControlPlanSaved, TargetType = "config_plan")]
    Task<int> BuildRollbackOfChangeAsync(int changeId, CancellationToken cancellationToken = default);

    /// <summary>Builds a plan from edited YAML files.</summary>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.ChangeControlPlanSaved, TargetType = "config_plan")]
    Task<int> BuildEditPlanAsync(int? snapshotId, IReadOnlyDictionary<string, string> filesByCollection, int? replaces = null, CancellationToken cancellationToken = default);

    /// <summary>Builds a Return to Baseline plan.</summary>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.ChangeControlPlanSaved, TargetType = "config_plan")]
    Task<int> BuildReturnToBaselineAsync(CancellationToken cancellationToken = default);

    /// <summary>Builds a plan that applies a template's objects to this site (creates and updates, no deletes).</summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.ChangeControlPlanSaved, TargetType = "config_plan")]
    Task<int> BuildApplyTemplateAsync(int templateId, CancellationToken cancellationToken = default);

    /// <summary>Replace Device pickers: devices in the latest snapshot, and devices live now.</summary>
    [RequireRole(Roles.Operator)]
    Task<ReplaceDevicesView> GetReplaceDevicesAsync(CancellationToken cancellationToken = default);

    /// <summary>The port, radio, and settings mapping from one device to its replacement, with the user's choices applied.</summary>
    [RequireRole(Roles.Operator)]
    Task<ReplacementProposal> GetReplacementAsync(string oldMac, string newMac, IReadOnlyDictionary<string, string>? choices, IReadOnlyCollection<string>? acks, CancellationToken cancellationToken = default);

    /// <summary>Builds the Replace Device plan.</summary>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.ChangeControlPlanSaved, TargetType = "config_plan")]
    Task<int> BuildReplacePlanAsync(string oldMac, string newMac, IReadOnlyDictionary<string, string>? choices, IReadOnlyCollection<string>? acks, CancellationToken cancellationToken = default);

    /// <summary>The re-cabling sheet as PDF.</summary>
    [RequireRole(Roles.Operator)]
    Task<byte[]> GetRecablingPdfAsync(string oldMac, string newMac, IReadOnlyDictionary<string, string>? choices, IReadOnlyCollection<string>? acks, CancellationToken cancellationToken = default);

    /// <summary>Devices waiting for adoption, marked when their MAC is in this site's latest snapshot or the chosen restore source.</summary>
    [RequireRole(Roles.Operator)]
    Task<List<MigrateDeviceView>> GetPendingAdoptionsAsync(string? sourceSiteSlug, int? snapshotId, CancellationToken cancellationToken = default);

    /// <summary>Adopts pending devices. Returns why UniFi refused, or null.</summary>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.ChangeControlDevicesAdopted, TargetType = "device")]
    Task<string?> AdoptAsync(IReadOnlyList<string> macs, CancellationToken cancellationToken = default);

    /// <summary>Forgets a device in UniFi (the old device after a replacement). Returns why UniFi refused, or null.</summary>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.ChangeControlDeviceForgotten, TargetType = "device")]
    Task<string?> ForgetDeviceAsync(string mac, CancellationToken cancellationToken = default);

    /// <summary>Snapshots of a site the caller can see, as restore sources.</summary>
    [RequireRole(Roles.Admin)]
    Task<List<RestoreSnapshotView>> GetRestoreSnapshotsAsync(string sourceSiteSlug, CancellationToken cancellationToken = default);

    /// <summary>Builds a plan restoring a snapshot (from this or another visible site) onto this site.</summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.ChangeControlPlanSaved, TargetType = "config_plan")]
    Task<int> BuildRestoreAsync(string sourceSiteSlug, int snapshotId, bool deleteMissing, bool devicesOnly, CancellationToken cancellationToken = default);

    /// <summary>The Set Up Zones board for the choices so far, optionally with the Security Audit check.</summary>
    [RequireRole(Roles.Operator)]
    Task<ZoneSetupView> GetZoneSetupAsync(ZoneChoices choices, bool runChecks, CancellationToken cancellationToken = default);

    /// <summary>Builds the zone setup plan.</summary>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.ChangeControlPlanSaved, TargetType = "config_plan")]
    Task<int> BuildZonePlanAsync(ZoneChoices choices, int? replaces = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fix it for me: builds the plan that fixes a Security Audit finding (DnsFixes.Types, IpsFixes.Types,
    /// ModemAccessFix.Type, GuestWifiFix.Type). <paramref name="target"/> is the finding's network id, or the modem address or Wi-Fi network id it is about. Throws when there is nothing to fix or the fix is refused.
    /// </summary>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.ChangeControlPlanSaved, TargetType = "config_plan")]
    Task<int> BuildAuditFixPlanAsync(string issueType, string? target = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Builds a plan that translates a legacy-firewall snapshot's rules into zone policies on this
    /// zone-based site. Rules the translation cannot prove stop at Review Plan.
    /// </summary>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.ChangeControlPlanSaved, TargetType = "config_plan")]
    Task<int> BuildLegacyTranslationAsync(int snapshotId, CancellationToken cancellationToken = default);

    /// <summary>Re-address Networks dry run: the moves, every rewrite, static clients, and Network Optimizer settings that move.</summary>
    [RequireRole(Roles.Admin)]
    Task<ReaddressView> GetReaddressAsync(ReaddressChoices choices, CancellationToken cancellationToken = default);

    /// <summary>Shortens DHCP leases on the networks a re-address moves, ahead of it, applying at once.</summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.ChangeControlPlanApplied, TargetType = "config_plan")]
    Task<LeaseLowerResult> LowerLeaseTimesAsync(ReaddressChoices choices, CancellationToken cancellationToken = default);

    /// <summary>After a re-address: reconnects clients still on an old address so they ask DHCP again.</summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.ChangeControlClientsReconnected, TargetType = "site")]
    Task<ReconnectResult> ReconnectClientsAsync(bool powerCycle, CancellationToken cancellationToken = default);

    /// <summary>Builds the Re-address Networks plan.</summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.ChangeControlPlanSaved, TargetType = "config_plan")]
    Task<int> BuildReaddressPlanAsync(ReaddressChoices choices, int? replaces = null, CancellationToken cancellationToken = default);

    /// <summary>The UniFi console backups (.unf) Network Optimizer keeps for this site.</summary>
    [RequireRole(Roles.Admin)]
    Task<List<ConsoleBackupRecord>> GetConsoleBackupsAsync(CancellationToken cancellationToken = default);

    /// <summary>One kept console backup's file, decrypted, for download. Null when it is gone.</summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.ChangeControlConsoleBackupDownloaded, TargetType = "console_backup")]
    Task<(string FileName, byte[] Content)?> DownloadConsoleBackupAsync(int backupId, CancellationToken cancellationToken = default);

    /// <summary>A plan for Review Plan.</summary>
    [RequireRole(Roles.Viewer)]
    Task<PlanView?> GetPlanAsync(int planId, CancellationToken cancellationToken = default);

    /// <summary>Whether the site's gateway is provisioning: true while any adopted gateway is not connected, null with no gateway or no device list.</summary>
    [RequireRole(Roles.Viewer)]
    Task<bool?> GetGatewayProvisioningAsync(CancellationToken cancellationToken = default);

    /// <summary>Plans in progress and recent ones, newest first.</summary>
    [RequireRole(Roles.Viewer)]
    Task<List<PlanSummaryView>> GetPlansAsync(bool inProgressOnly, CancellationToken cancellationToken = default);

    /// <summary>Saves acknowledgements, accepted regressions, and the typed confirmation (Save Draft).</summary>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.ChangeControlPlanSaved, TargetType = "config_plan")]
    Task SavePlanAsync(int planId, PlanAcknowledgements acks, DateTime? scheduledForUtc, bool applyOnApproval, CancellationToken cancellationToken = default);

    /// <summary>Submits a plan for Site Admin approval.</summary>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.ChangeControlPlanSubmitted, TargetType = "config_plan")]
    Task SubmitPlanAsync(int planId, CancellationToken cancellationToken = default);

    /// <summary>Approves a plan.</summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.ChangeControlPlanApproved, TargetType = "config_plan")]
    Task ApprovePlanAsync(int planId, CancellationToken cancellationToken = default);

    /// <summary>Applies a plan now. Returns why it did not, or null.</summary>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.ChangeControlPlanApplied, TargetType = "config_plan")]
    Task<string?> ApplyPlanAsync(int planId, CancellationToken cancellationToken = default);

    /// <summary>Discards a plan that has not applied.</summary>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.ChangeControlPlanCancelled, TargetType = "config_plan")]
    Task CancelPlanAsync(int planId, CancellationToken cancellationToken = default);

    /// <summary>Reverts an applied plan to the snapshot pinned before it.</summary>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.ChangeControlPlanReverted, TargetType = "config_plan")]
    Task<string?> RevertPlanAsync(int planId, CancellationToken cancellationToken = default);

    /// <summary>An applied plan's before/after report as PDF, or null when not built yet.</summary>
    [RequireRole(Roles.Viewer)]
    Task<byte[]?> GetPlanReportPdfAsync(int planId, CancellationToken cancellationToken = default);

    /// <summary>Change Control settings for the site.</summary>
    [RequireRole(Roles.Viewer)]
    Task<ChangeControlSettings> GetSettingsAsync(CancellationToken cancellationToken = default);

    /// <summary>Saves Change Control settings.</summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.ChangeControlSettingsChanged, TargetType = "change_control")]
    Task SaveSettingsAsync(ChangeControlSettings settings, CancellationToken cancellationToken = default);

    /// <summary>Marks a snapshot as the Baseline (null clears it).</summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.ChangeControlBaselineSet, TargetType = "config_snapshot")]
    Task SetBaselineAsync(int? snapshotId, CancellationToken cancellationToken = default);

    /// <summary>Takes a snapshot of the live config and marks it as the Baseline (Accept as Baseline).</summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.ChangeControlBaselineSet, TargetType = "config_snapshot")]
    Task AcceptLiveAsBaselineAsync(CancellationToken cancellationToken = default);

    /// <summary>Uses a template as the Baseline (null clears it).</summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.ChangeControlBaselineSet, TargetType = "config_template")]
    Task SetBaselineTemplateAsync(int? templateId, CancellationToken cancellationToken = default);

    /// <summary>Drift from the Baseline.</summary>
    [RequireRole(Roles.Viewer)]
    Task<DriftView> GetDriftAsync(CancellationToken cancellationToken = default);

    /// <summary>Whether the caller is a Site Admin here (for showing admin-only controls).</summary>
    [RequireRole(Roles.Viewer)]
    Task<bool> IsSiteAdminAsync(CancellationToken cancellationToken = default);
}
