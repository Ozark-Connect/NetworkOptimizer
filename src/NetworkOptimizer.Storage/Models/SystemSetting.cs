using System.ComponentModel.DataAnnotations;

namespace NetworkOptimizer.Storage.Models;

/// <summary>
/// Key-value storage for system-wide settings
/// </summary>
public class SystemSetting
{
    [Key]
    [MaxLength(100)]
    public string Key { get; set; } = string.Empty;

    [MaxLength(2000)]
    public string? Value { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Well-known setting keys
/// </summary>
public static class SystemSettingKeys
{
    public const string Iperf3Duration = "iperf3.duration_seconds";
    public const string Iperf3Port = "iperf3.port";
    public const string SpeedTestInfluxBackfillPrefix = "speedtest.influx_backfill.v1.";

    /// <summary>One row per interface whose SNMP counters carry a step offset: prefix + "{mac}/{ifName}".</summary>
    public const string CounterStepOffsetsPrefix = "snmp.counter_step.v1.";

    /// <summary>One row per Influx rollup, the range it has covered: prefix + the cursor's name.</summary>
    public const string RollupCursorPrefix = "rollup.cursor.v1.";

    // Per-device-type parallel stream settings
    public const string Iperf3GatewayParallelStreams = "iperf3.gateway_parallel_streams";
    public const string Iperf3UniFiParallelStreams = "iperf3.unifi_parallel_streams";
    public const string Iperf3OtherParallelStreams = "iperf3.other_parallel_streams";

    // Local iperf3 availability (server-side)
    public const string Iperf3LocalAvailable = "iperf3.local_available";
    public const string Iperf3LocalVersion = "iperf3.local_version";
    public const string Iperf3LocalLastChecked = "iperf3.local_last_checked";

    // Multi-site management
    public const string MultiSiteEnabled = "multisite.enabled";

    // Licensing: stable anonymous id this installation sends with license checks
    // (created on first activation), and the license server base URL override
    // (default https://licensing.ozarkconnect.net; editable for testing).
    public const string LicensingInstallationId = "licensing.installation_id";
    public const string LicensingServerUrl = "licensing.server_url";

    // Internal bookkeeping: JSON map of site slug -> UTC timestamp when the site
    // lost license coverage, anchoring the uncovered-site grace countdown.
    public const string LicensingUncoveredSince = "licensing.uncovered_since";

    // Personal-use declaration ("true" when the admin declares personal, non-commercial use)
    // and the JSON list of site ids on its free-tier slots. The slots count only while declared.
    public const string LicensingPersonalUse = "licensing.personal_use";
    public const string LicensingFreeTierSites = "licensing.free_tier_sites";

    // Per-site Client Speed Test target override (agent sites only): an IP/host or a
    // full URL the browser should hit for the LAN speed test, used when the agent's
    // auto-detected LAN IP isn't its client-facing address (e.g. behind a reverse
    // proxy). The path trace anchors at the agent's real LAN IP, with this override
    // (when an IP) as a fallback anchor if that misses the topology.
    public const string ClientSpeedTestTargetOverride = "clientspeedtest.target_override";

    // Per-site: last detected answer to "does this site's agent run on the UniFi
    // gateway itself" (AgentOnGatewayDetector). Seeds the in-memory cache after a
    // restart so speed-test surfaces gate correctly before the site's console
    // connection comes back up.
    public const string AgentOnGateway = "agent.on_gateway";

    // Per-AGENT counterpart of the above, for the questions that are about one agent rather than
    // the site: a site has one gateway and only one of its agents may be sitting on it. Serves the
    // same purpose - a verdict that survives a restart, so the answer is right before the site's
    // console (which on an agent site reconnects through the agent's own tunnel) is back up.
    public static string AgentOnGatewayFor(int agentId) => $"agent.on_gateway.{agentId}";

    // Per-agent capability list from the last hello (comma-joined, e.g. "conntrack-accounting").
    // Persisted for the #1108 durability lesson: the tunnel is behind the thing being asked
    // about, so restarts must answer from persistence before the agent reconnects.
    public static string AgentCapabilitiesFor(int agentId) => $"agent.capabilities.{agentId}";

    // Per-site: the Bandwidth Hogs card's "add a gateway agent" suggestion was dismissed.
    // Lives in the site DB's SystemSettings, never AdminSettings (install-wide single row).
    public const string BandwidthHogsGatewayAgentSuggestedDismissed = "bandwidthHogs.gatewayAgentSuggested.dismissed";

    // UI preferences (legacy - no longer used)
    public const string SponsorshipBannerDismissed = "ui.sponsorship_banner_dismissed";

    // Sponsorship nag system - progressive tiered display
    public const string SponsorshipLastShownLevel = "ui.sponsorship_last_shown_level";
    public const string SponsorshipLastNagTime = "ui.sponsorship_last_nag_time";
    public const string SponsorshipAlreadySponsor = "ui.sponsorship_already_sponsor";

    // PWA install banner
    public const string PwaBannerDismissed = "ui.pwa_banner_dismissed";

    // Channel recommendation disclaimer
    public const string ChannelDisclaimerDismissed = "ui.channel_disclaimer_dismissed";

    // ISP Health hint pointing at where the expected ISP plan speeds are configured
    // (UniFi Network > Settings > Internet > Expected ISP Speeds). Global, not per-site:
    // once the operator knows where the setting lives, they know it for every site.
    public const string IspPlanSpeedHintDismissed = "ui.isp_plan_speed_hint_dismissed";

    // Performance Tweaks: the GPON stick compatibility notice on the SGMII+ cards. Full key is this + ":" + site slug.
    public const string PerfTweaksGponNoticeDismissed = "ui.perftweaks_gpon_notice_dismissed";

    // Dashboard layout preferences
    public const string DashboardLayout = "ui.dashboard_layout";

    // Monitoring Live View map order ("3d-first" or "2d-first")
    public const string MonitoringLiveMapOrder = "ui.monitoring_live_map_order";

    // "results ready" banner for the scheduled upstream re-discovery. Set to "true"
    // when the user dismisses it; auto-cleared once the underlying review flag clears
    // (user committed), so the next scheduled run's results re-arm the banner.
    public const string UpstreamDiscoveryResultsReadyDismissed = "ui.upstream_discovery_results_ready_dismissed";

    // Per-WAN consecutive-miss counters for upstream re-discovery removed-detection. The full
    // key is this prefix + WanInterface; the value is a JSON map of ASN identity -> {"c":count,"t":utc}
    // (a legacy bare-int count reads as gate-eligible).
    public const string UpstreamAbsentAsnCountsPrefix = "upstream.absent_asn_counts.";

    // An early re-discovery a Path Map path shift asked for. The full key is this prefix + the WAN's
    // interface key, or "primary"; the value is when it was asked for (round-trip "o" format).
    public const string UpstreamShiftRediscoveryRequestedPrefix = "upstream.shift_rediscovery_requested.";

    // When a path shift last started an early re-discovery, same key shape: at most one a day.
    public const string UpstreamShiftRediscoveryRanPrefix = "upstream.shift_rediscovery_ran.";

    // Per-WAN "seen but declined" access-ISP change memory. The full key is this prefix +
    // WanInterface; the value is the new access ASN the user said was NOT a provider switch,
    // so the same detected change doesn't re-prompt on every discovery run. Cleared when a
    // later ISP change is confirmed (fresh baseline).
    public const string UpstreamDeclinedAccessAsnPrefix = "upstream.declined_access_asn.";

    // Per-WAN share of candidates that failed the reachability gate in the last committed discovery
    // run. The full key is this prefix + WanInterface; the value is a fraction (0-1, invariant).
    public const string UpstreamUnreachableSharePrefix = "upstream.unreachable_share.";

    // Per-WAN count of automatic discovery runs discarded as degraded, with the time it last
    // advanced. The full key is this prefix + WanInterface; the value is {"c":count,"t":utc}.
    public const string UpstreamDegradedRunsPrefix = "upstream.degraded_runs.";

    // Per-WAN count of automatic runs each monitored target went unanswered in. The full key is
    // this prefix + WanInterface; the value is a JSON map of address -> {"c":count,"t":utc}, or null.
    public const string UpstreamUnansweredRunsPrefix = "upstream.unanswered_runs.";

    // Legacy (written by v2.11.x): per-WAN targets the unanswered counter paused ("paused"), or that an
    // admin resumed after it did ("kept"), as a JSON map of address -> mark. Now kept on the target row
    // (MonitoringTarget.PauseOrigin); the counter folds any value left here into the rows and clears it.
    public const string UpstreamUnansweredPausedPrefix = "upstream.unanswered_paused.";

    // Per-WAN count of automatic runs each transit target was judged off the path in while its ASN
    // stayed on it. The full key is this prefix + WanInterface; the value is a JSON map of
    // address -> {"c":count,"t":utc}, or null.
    public const string UpstreamDriftRunsPrefix = "upstream.drift_runs.";

    // Per-WAN count of automatic runs each saved access hop was judged customer premises in. The
    // full key is this prefix + WanInterface; the value is a JSON map of address -> {"c":count,"t":utc}.
    public const string UpstreamCustomerPremisesRunsPrefix = "upstream.cpe_runs.";

    // Per-WAN RTT each transit target last measured while on the path, the drift counter's reference
    // when no same-router hop is on the trace. The full key is this prefix + WanInterface; the value
    // is a JSON map of address -> ms, or null.
    public const string UpstreamOnPathRttPrefix = "upstream.onpath_rtt.";

    // Map / Satellite settings
    public const string MapboxApiKey = "map.mapbox_token";

    // Channel outcome memory: end of the window the collector last aggregated (UTC, round-trip format)
    public const string ChannelMemoryCollectionWatermark = "wifi.channel_memory_watermark";

    // When the site's APs were first heard at their current location, after a move (UTC, round-trip
    // format); absent when the site never moved. Channel memory from before it is ignored.
    public const string ChannelMemorySiteMovedAt = "wifi.site_moved_at";

    // Per-site: UCI MACs (comma-joined, lowercase) whose automatically created cable modem
    // config the user deleted. Automatic creation never recreates these.
    public const string UciAutoCreateDismissed = "cable_modem.uci_dismissed";
}
