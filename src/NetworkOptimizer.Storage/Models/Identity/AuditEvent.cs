namespace NetworkOptimizer.Storage.Models.Identity;

/// <summary>
/// A single append-only audit record. Stored in the main DB (not per-site DBs) with
/// <see cref="SiteSlug"/> as a filterable column, so cross-site actions (user admin, federation,
/// licensing) and site-scoped actions share one timeline (design doc 05). Secrets never appear:
/// redaction happens at event construction via an allowlist of loggable fields.
/// </summary>
public class AuditEvent
{
    public long Id { get; set; }

    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Actor user id, or null for system/anonymous actors.</summary>
    public string? ActorUserId { get; set; }

    /// <summary>Actor name snapshot (survives user deletion/rename).</summary>
    public string? ActorName { get; set; }

    /// <summary>How the actor authenticated (password | totp | passkey | oidc:&lt;scheme&gt; | saml:&lt;scheme&gt; | system | recovery).</summary>
    public string? ActorAuthMethod { get; set; }

    public string? SourceIp { get; set; }

    /// <summary>Truncated user-agent string.</summary>
    public string? UserAgent { get; set; }

    /// <summary>One of <see cref="AuditCategories"/>.</summary>
    public string Category { get; set; } = "";

    /// <summary>Dotted verb (e.g. <c>auth.login.success</c>, <c>sqm.applied</c>). See <see cref="AuditActions"/>.</summary>
    public string Action { get; set; } = "";

    public string? TargetType { get; set; }
    public string? TargetId { get; set; }

    /// <summary>Target name snapshot.</summary>
    public string? TargetName { get; set; }

    /// <summary>Site slug when the action is site-scoped; null for cross-site actions.</summary>
    public string? SiteSlug { get; set; }

    /// <summary>One of <see cref="AuditOutcomes"/>.</summary>
    public string Outcome { get; set; } = AuditOutcomes.Success;

    /// <summary>Correlates with app logs (request id / circuit id).</summary>
    public string? CorrelationId { get; set; }

    /// <summary>Structured detail JSON; config changes carry a field-level, secret-redacted before/after diff.</summary>
    public string? DetailsJson { get; set; }
}

/// <summary>Audit event categories (design doc 05).</summary>
public static class AuditCategories
{
    public const string Auth = "auth";
    public const string User = "user";
    public const string Rbac = "rbac";
    public const string Federation = "federation";
    public const string Settings = "settings";
    public const string Site = "site";
    public const string Action = "action";
    public const string License = "license";
    public const string Agent = "agent";
    public const string Audit = "audit";
}

/// <summary>Audit outcomes.</summary>
public static class AuditOutcomes
{
    public const string Success = "Success";
    public const string Denied = "Denied";
    public const string Failure = "Failure";
}

/// <summary>
/// Canonical dotted audit action verbs (design doc 05 coverage checklist). Constants keep call
/// sites consistent and greppable.
/// </summary>
public static class AuditActions
{
    // AuthN
    public const string LoginSuccess = "auth.login.success";
    public const string LoginFailed = "auth.login.failed";
    public const string Lockout = "auth.lockout";
    public const string Logout = "auth.logout";
    public const string SessionRevoked = "auth.session.revoked";
    public const string SignedOutEverywhere = "auth.session.signed_out_everywhere";
    public const string MfaEnrolled = "auth.mfa.enrolled";
    public const string MfaRemoved = "auth.mfa.removed";
    /// <summary>A saved authenticator secret or recovery codes were encrypted under the credential key (system, at startup).</summary>
    public const string MfaSecretsEncrypted = "auth.mfa.secrets_encrypted";
    public const string PasskeyRegistered = "auth.passkey.registered";
    public const string PasskeyRemoved = "auth.passkey.removed";
    public const string PasskeyRenamed = "auth.passkey.renamed";
    public const string RecoveryCodeUsed = "auth.recovery_code.used";
    public const string RecoveryCodesRegenerated = "auth.recovery_code.regenerated";
    public const string PasswordChanged = "auth.password.changed";
    public const string PasswordReset = "auth.password.reset";
    public const string BreakGlassUsed = "auth.break_glass.used";
    public const string FederatedLoginRejected = "auth.federated.rejected";
    /// <summary>A signed-in user verified again before a sensitive action (Outcome Success, Failure, or Denied when locked out).</summary>
    public const string StepUpVerified = "auth.step_up.verified";
    // Nothing writes this since the legacy session bridge was removed; kept so stored events keep their name.
    public const string BridgeExchange = "auth.bridge.exchanged";

    // Identity admin
    public const string UserCreated = "user.created";
    public const string UserJitCreated = "user.jit_created";
    public const string UserDisabled = "user.disabled";
    public const string UserEnabled = "user.enabled";
    public const string UserDeleted = "user.deleted";
    public const string ExternalLinked = "user.external.linked";
    public const string ExternalUnlinked = "user.external.unlinked";

    // RBAC
    public const string RoleGranted = "rbac.role.granted";
    public const string RoleRevoked = "rbac.role.revoked";
    public const string MembershipChanged = "rbac.membership.changed";
    public const string LastAdminRefused = "rbac.last_admin.refused";

    // Federation
    public const string ProviderCreated = "federation.provider.created";
    public const string ProviderUpdated = "federation.provider.updated";
    public const string ProviderEnabled = "federation.provider.enabled";
    public const string ProviderDisabled = "federation.provider.disabled";
    public const string IdpResyncConflict = "federation.resync.conflict";

    // Settings / product actions
    public const string SettingsChanged = "settings.changed";
    public const string SqmApplied = "sqm.applied";
    public const string SqmReverted = "sqm.reverted";
    public const string SqmLearningStarted = "sqm.learning.started";
    public const string SqmLearningStopped = "sqm.learning.stopped";
    public const string SqmLearningCleared = "sqm.learning.cleared";
    public const string OptimizerApplied = "optimizer.applied";
    public const string PerfTweakApplied = "perftweak.applied";
    public const string AuditScanRun = "audit_scan.run";
    public const string WanSteeringChanged = "wan_steering.changed";
    public const string AlertRuleChanged = "alert_rule.changed";
    public const string MonitoringSetupChanged = "monitoring_setup.changed";

    // Threat Intelligence - Automatic Blocking
    /// <summary>A source was blocked on the gateway, WAF, or Cloudflare. Usually the system actor.</summary>
    public const string ThreatSourceBlocked = "threat_block.added";
    /// <summary>A block ended: released by a user, or expired (system actor).</summary>
    public const string ThreatSourceUnblocked = "threat_block.released";
    /// <summary>A blocking target was set up (console objects or a Cloudflare list created).</summary>
    public const string ThreatBlockingTargetSetUp = "threat_block.target.set_up";
    /// <summary>A blocking target's console objects were removed.</summary>
    public const string ThreatBlockingTargetRemoved = "threat_block.target.removed";

    // Threat Intelligence - WAN Flood Protection
    /// <summary>The gateway agent dropped a flood source or port, or limited a port. System actor.</summary>
    public const string WanFloodDropApplied = "wan_flood.drop.applied";
    /// <summary>A drop or limit ended at its time to live. System actor.</summary>
    public const string WanFloodDropExpired = "wan_flood.drop.expired";
    /// <summary>A user ended a drop or limit early.</summary>
    public const string WanFloodDropReleased = "wan_flood.drop.released";
    /// <summary>The gateway agent put back rules a provision removed. System actor.</summary>
    public const string WanFloodRulesReapplied = "wan_flood.rules.reapplied";
    /// <summary>A per-source table filled and its rules were removed, or were restored. System actor.</summary>
    public const string WanFloodTableFull = "wan_flood.table_full";

    // Device health checks
    public const string HealthCheckChanged = "health_check.changed";
    public const string HealthCheckTested = "health_check.tested";
    /// <summary>A health check ran its remedy on a device (restart, kill, reboot). System actor.</summary>
    public const string HealthCheckRemedyRun = "health_check.remedy.run";

    // Device restart (Dashboard Device Status)
    public const string DeviceRestartRequested = "device_restart.requested";
    public const string DeviceRestartCancelled = "device_restart.cancelled";
    /// <summary>The executor sent a restart or PoE power-cycle, skipped one already done, moved one, or gave up. System actor.</summary>
    public const string DeviceRestartRun = "device_restart.run";
    /// <summary>The device's SNMP agent was turned off and on to bring missing interface counters back. System actor.</summary>
    public const string DeviceSnmpRestarted = "device_snmp.restarted";

    /// <summary>A cellular modem's radio was power-cycled to force a fresh tower selection.</summary>
    public const string CellularRadioReset = "cellular_radio.reset";
    public const string DbRestored = "db.restored";
    public const string DbExported = "db.exported";
    /// <summary>The credential key was shown to a user to keep apart from the backups.</summary>
    public const string CredentialKeyDisclosed = "credential_key.disclosed";
    public const string PerfTweakRemoved = "perftweak.removed";
    public const string SpeedTestRun = "speedtest.run";
    public const string SpeedTestDeleted = "speedtest.deleted";
    public const string SiteChanged = "site.changed";
    public const string ScheduleChanged = "schedule.changed";

    // Firmware Rollout
    public const string FirmwareRolloutSettingsChanged = "firmware_rollout.settings.changed";
    public const string FirmwareRolloutScheduled = "firmware_rollout.scheduled";
    public const string FirmwareRolloutStarted = "firmware_rollout.started";
    public const string FirmwareRolloutPaused = "firmware_rollout.paused";
    public const string FirmwareRolloutResumed = "firmware_rollout.resumed";
    public const string FirmwareRolloutAborted = "firmware_rollout.aborted";
    public const string FirmwareRolloutPostponed = "firmware_rollout.postponed";
    public const string FirmwareRolloutRescheduled = "firmware_rollout.rescheduled";
    public const string FirmwareRolloutSoakEnded = "firmware_rollout.soak_ended";
    public const string FirmwareRolloutUniFiAutoUpdateDisabled = "firmware_rollout.unifi_auto_update.disabled";
    public const string FirmwareRolloutRollback = "firmware_rollout.rollback";
    /// <summary>A rollout restarted UniFi Network or rebooted the console because UniFi OS did not route to Network. System actor.</summary>
    public const string FirmwareRolloutNetworkRecovery = "firmware_rollout.network_recovery";
    public const string FirmwareSharedBuildAdded = "firmware_rollout.shared_build.added";

    // AP Agent (the telemetry agent deployed onto an access point, not the on-site Agent)
    public const string ApAgentDeployed = "ap_agent.deployed";
    public const string ApAgentRemoved = "ap_agent.removed";
    public const string ApAgentRestarted = "ap_agent.restarted";
    public const string ApAgentSettingsChanged = "ap_agent.settings.changed";

    /// <summary>A client was asked to move to a different access point over 802.11v.</summary>
    public const string ApAgentClientSteered = "ap_agent.client.steered";

    // Wi-Fi Optimizer: the operator's answers to what it reports
    public const string WiFiIssueAcknowledged = "wifi.issue.acknowledged";
    public const string WiFiIssueRestored = "wifi.issue.restored";
    public const string WiFiRadioKept = "wifi.radio.kept";

    // ISP Health: the operator's answers to its findings
    public const string IspFindingAcknowledged = "isp.finding.acknowledged";
    public const string IspFindingRestored = "isp.finding.restored";
    public const string LanHealthExclusionSaved = "lan_health.exclusion.saved";
    public const string LanHealthExclusionRemoved = "lan_health.exclusion.removed";
    public const string LanHealthRepairMarked = "lan_health.repair.marked";
    public const string WiFiRadioReleased = "wifi.radio.released";

    /// <summary>Recommended channels were written to access points in UniFi Network.</summary>
    public const string WiFiChannelPlanApplied = "wifi.channel_plan.applied";

    /// <summary>A client's alias was set or cleared in UniFi Network.</summary>
    public const string ClientRenamed = "client.renamed";

    /// <summary>A client's fixed IP (DHCP reservation) was set or removed in UniFi Network.</summary>
    public const string ClientFixedIpChanged = "client.fixed_ip.changed";

    // Console support file
    public const string SupportFileGenerated = "support_file.generated";

    // License / agent
    public const string LicenseChanged = "license.changed";
    public const string AgentEnrolled = "agent.enrolled";
    public const string AgentRemoved = "agent.removed";
    public const string AgentGatewayInstallRun = "agent.gateway_install.run";
    public const string AgentGatewayInstallCanceled = "agent.gateway_install.canceled";

    // Meta
    public const string ChangeControlSnapshotTaken = "change_control.snapshot.taken";
    public const string ChangeControlSnapshotPinned = "change_control.snapshot.pinned";
    public const string ChangeControlSnapshotUnpinned = "change_control.snapshot.unpinned";
    public const string ChangeControlYamlDownloaded = "change_control.yaml.downloaded";
    public const string ChangeControlSecretsExported = "change_control.secrets.exported";
    public const string ChangeControlSecretRevealed = "change_control.secret.revealed";
    public const string ChangeControlPlanSaved = "change_control.plan.saved";
    public const string ChangeControlPlanSubmitted = "change_control.plan.submitted";
    public const string ChangeControlPlanApproved = "change_control.plan.approved";
    public const string ChangeControlPlanApplied = "change_control.plan.applied";
    public const string ChangeControlPlanReverted = "change_control.plan.reverted";
    public const string ChangeControlPlanCancelled = "change_control.plan.cancelled";
    public const string ChangeControlLockoutOverridden = "change_control.lockout.overridden";
    /// <summary>Network Optimizer ran set-inform over SSH on a device still offline after a re-address.</summary>
    public const string ChangeControlDeviceInformSet = "change_control.device.inform_set";
    public const string ChangeControlBaselineSet = "change_control.baseline.set";
    public const string ChangeControlSettingsChanged = "change_control.settings.changed";
    public const string ChangeControlDevicesAdopted = "change_control.devices.adopted";
    /// <summary>Clients reconnected (wireless rejoin, PoE port power-cycle) after a re-address.</summary>
    public const string ChangeControlClientsReconnected = "change_control.clients.reconnected";
    public const string ChangeControlDeviceForgotten = "change_control.device.forgotten";
    public const string ChangeControlTemplateSaved = "change_control.template.saved";
    public const string ChangeControlTemplateDeleted = "change_control.template.deleted";
    public const string HopLocationSet = "network_tools.hop_location.set";
    public const string HopLocationCleared = "network_tools.hop_location.cleared";
    public const string ChangeControlConsoleBackupDownloaded = "change_control.console_backup.downloaded";
    public const string ChangeControlAttentionDismissed = "change_control.attention.dismissed";
    public const string ChangeControlAttentionRestored = "change_control.attention.restored";
    public const string ChangeControlChangeRecomputed = "change_control.change.recomputed";
    public const string ChangeControlNatRuleNumbered = "change_control.nat_rule.numbered";
    public const string LiveTrafficCustomAppSaved = "live_traffic.custom_app.saved";
    public const string LiveTrafficCustomAppMoved = "live_traffic.custom_app.moved";
    public const string LiveTrafficCustomAppDeleted = "live_traffic.custom_app.deleted";
    public const string MigrationPerformed = "audit.migration";
    public const string Pruned = "audit.pruned";
}
