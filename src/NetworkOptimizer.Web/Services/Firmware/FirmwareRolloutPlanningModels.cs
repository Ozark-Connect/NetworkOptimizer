using System.Text.Json;
using System.Text.Json.Serialization;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi;

namespace NetworkOptimizer.Web.Services.Firmware;

/// <summary>
/// Timing and offline-budget class a device falls into for upgrade estimates.
/// </summary>
public enum FirmwareDeviceClass
{
    /// <summary>Modern AP (U6/U7 era): short, tight reboot window.</summary>
    AccessPoint,
    /// <summary>Older AP generation (UAP/AC era): consistently slower cycles.</summary>
    OlderAccessPoint,
    /// <summary>Switch: ~8 minute cycles across SKUs.</summary>
    Switch,
    /// <summary>Network-firmware-only gateway (UXG class): comparable to switches.</summary>
    GatewayNetworkOnly,
    /// <summary>Cloud Gateway running UniFi OS (UDM/UDR/UCG): slowest, console down during the cycle.</summary>
    CloudGatewayUniFiOs,
    /// <summary>Cellular modem (U5G-Max, LTE): download + apply + reconnect to console.</summary>
    CellularModem
}

/// <summary>
/// Point-in-time snapshot of one device as the planner sees it. MACs are normalized
/// lowercase-with-colons; depth is frozen at plan time because mesh reparenting makes
/// the live topology dynamic.
/// </summary>
public class PlannerDevice
{
    /// <summary>Normalized (lowercase, colon-separated) device MAC.</summary>
    public required string Mac { get; init; }

    /// <summary>Display name; falls back to the friendly model name upstream.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Raw SKU code (e.g. U7PRO) - the timing-store key.</summary>
    public string Model { get; init; } = string.Empty;

    /// <summary>
    /// The model with its color variant folded in, and the key for anything about a MODEL rather
    /// than a device: exclusions, per-model channels, and canary pairing. A black U7-Pro-XG has its
    /// own console code, so keying those on the raw one left two of the same AP unpaired - and a
    /// site with one of each got no canary at all, because neither model had a second device.
    /// </summary>
    public string ModelFamily => UniFiProductDatabase.GetModelFamily(Model, DisplayModel);

    /// <summary>Friendly model name (e.g. "U7 Pro") for display and generation heuristics.</summary>
    public string DisplayModel { get; init; } = string.Empty;

    /// <summary>Effective device type (UniFi re-classification already applied).</summary>
    public DeviceType Type { get; init; }

    /// <summary>
    /// The gateway carrying the site's traffic. On an HA pair the standby upgrades first, so
    /// the active unit's reboot fails over to a unit already on the new firmware.
    /// </summary>
    public bool IsActiveGateway { get; init; }

    /// <summary>
    /// Disconnected from the Console at plan time, so it covers nothing while others upgrade.
    /// Opt-in rather than "connected" so a snapshot that never set it counts the device as up.
    /// </summary>
    public bool Offline { get; init; }

    /// <summary>Whether the console offers an upgrade for this device.</summary>
    /// <remarks>Cleared during the gather when the planned channel offers nothing newer.</remarks>
    public bool Upgradable { get; set; }

    /// <summary>Firmware version currently running.</summary>
    public string? FromVersion { get; init; }

    /// <summary>Target version the console reports (UpgradeToFirmware).</summary>
    /// <remarks>Set during the gather, once the console has staged this device's channel.</remarks>
    public string? ToVersion { get; set; }

    /// <summary>Normalized parent MAC, null for the root or when unknown.</summary>
    public string? UplinkMac { get; init; }

    /// <summary>Local port index of this device's own uplink (wired only).</summary>
    public int? UplinkLocalPort { get; init; }

    /// <summary>Remote port index on the parent that bounds this device.</summary>
    public int? UplinkRemotePort { get; init; }

    /// <summary>True when the uplink is a wireless mesh backhaul.</summary>
    public bool WirelessUplink { get; init; }

    /// <summary>Mesh STA interface (vwiresta*) when this is a mesh child, else null.</summary>
    public string? MeshUplinkInterface { get; init; }

    /// <summary>Device IP for SSH-path commands and mesh re-pair.</summary>
    public string? IpAddress { get; init; }
}

/// <summary>
/// Answers "would taking these two APs down together strand roaming clients".
/// Built from AP placements (propagation) corroborated by UniFi roaming edges;
/// a null oracle means no placement or roaming data exists (uniform-density fallback).
/// </summary>
public interface IApNeighborOracle
{
    /// <summary>True when the two APs overlap (interfere) or share a real roaming edge.</summary>
    bool AreNeighbors(string macA, string macB);

    /// <summary>Whether real placement data backed this oracle (surfaces in plan notes).</summary>
    bool HasPlacementData { get; }

    /// <summary>
    /// How many APs actually have placements. Coverage answers are only as good as this: two placed
    /// APs on a fleet of forty say nothing about the other thirty-eight, and silence from the oracle
    /// about an unplaced pair is absence of data, not evidence they do not overlap.
    /// </summary>
    int PlacedApCount { get; }
}

/// <summary>
/// Everything the planner consumes, frozen at plan time. Pure input - no live services.
/// </summary>
public class RolloutPlanningInput
{
    public required IReadOnlyList<PlannerDevice> Devices { get; init; }
    public required FirmwareRolloutSettings Settings { get; init; }
    public required FirmwareTimingEstimator Estimator { get; init; }

    /// <summary>The console's current device firmware channel (super_fwupdate.firmware_channel).</summary>
    public string CurrentConsoleChannel { get; init; } = FirmwareChannels.Release;

    /// <summary>Null when neither placements nor roaming data exist.</summary>
    public IApNeighborOracle? Neighbors { get; init; }

    /// <summary>
    /// Whether the console actually has each update waiting. A surface that is already current is
    /// not a step, however the settings are set: reserving time for it overstates the plan.
    /// </summary>
    public bool NetworkAppUpdateAvailable { get; init; } = true;

    public bool UniFiOsUpdateAvailable { get; init; } = true;

    /// <summary>
    /// What each console surface runs now and is aiming at, read on the channel the plan commits
    /// to. Carried into the plan so a scheduled rollout can show its console rows before it starts;
    /// without it they are blank until the step executes and names its own target.
    /// </summary>
    public string? NetworkAppFromVersion { get; init; }

    /// <inheritdoc cref="NetworkAppFromVersion"/>
    public string? NetworkAppToVersion { get; init; }

    /// <inheritdoc cref="NetworkAppFromVersion"/>
    public string? UniFiOsFromVersion { get; init; }

    /// <inheritdoc cref="NetworkAppFromVersion"/>
    public string? UniFiOsToVersion { get; init; }

    /// <summary>Direct .deb URL for the SSH fallback Network app install.</summary>
    public string? NetworkAppDownloadUrl { get; init; }

    /// <summary>Direct firmware image URL for the SSH fallback UniFi OS install.</summary>
    public string? UniFiOsDownloadUrl { get; init; }

    /// <summary>Publish date of the UniFi OS build the plan targets, when the console gave one.</summary>
    public DateTime? UniFiOsPublishedAt { get; init; }

    /// <summary>True when the UniFi OS target was chosen by hand (<see cref="RolloutBuildPin"/>).</summary>
    public bool UniFiOsPinned { get; init; }

    /// <summary>True when the Network application target was chosen by hand.</summary>
    public bool NetworkAppPinned { get; init; }

    /// <summary>True when the console is a self-hosted UniFi OS Server (uses the all.deb package).</summary>
    public bool IsStandaloneConsole { get; init; }

    /// <summary>
    /// Devices excluded on top of the settings' own exclusion sets. Autopilot's release-ripeness
    /// gate holds a device back here rather than by editing the site's stored exclusions.
    /// </summary>
    public IReadOnlyCollection<string> AdditionalExcludedMacs { get; init; } = [];

    /// <summary>
    /// Devices no stored exclusion applies to: the ones a hand-picked build names. Naming a device
    /// overrides a standing rule for that one plan; the rule itself is left as stored.
    /// </summary>
    public IReadOnlyCollection<string> ExclusionExemptMacs { get; init; } = [];
}

/// <summary>Release channel string constants as the UniFi API spells them.</summary>
public static class FirmwareChannels
{
    public const string Release = "release";
    public const string ReleaseCandidate = "release-candidate";
    public const string Beta = "beta";
}

/// <summary>
/// Spacing knobs resolved from the profile preset plus any advanced JSON overrides.
/// </summary>
public class ResolvedSpacing
{
    public int ApGapSeconds { get; init; }
    public int SwitchGapSeconds { get; init; }
    public int GatewayGapSeconds { get; init; }
    public int MaxApParallelism { get; init; }
    public int MaxSwitchParallelism { get; init; }

    /// <summary>
    /// Share of the site's APs that may upgrade together when real placement data backs the
    /// coverage answer. A large site stops being throttled to a handful at a time when the oracle
    /// can prove the set is neighbor-free.
    /// </summary>
    public int ApCoveragePercent { get; init; }

    /// <summary>
    /// Share of the site's APs that may upgrade together when no placement data says which ones
    /// overlap, so a small site keeps most of its coverage up. The flat cap still bounds it.
    /// </summary>
    public double ApUnplacedPercent { get; init; }

    /// <summary>
    /// How many waves may be in flight together. A device's cool-down only holds up waves it has a
    /// topology relationship with, so this is the ceiling on how much of the site moves at once.
    /// Two or more on every preset: one settling device should never stall the whole rollout.
    /// </summary>
    public int MaxWaveOverlap { get; init; }

    /// <summary>
    /// Whether the coverage rules apply: neighbor APs in separate waves, a share of each switch's
    /// APs left up, and never every AP at once. Fast drops them, for a site that would rather lose
    /// Wi-Fi once for a few minutes than in small pieces for an hour.
    /// </summary>
    public bool KeepCoverage { get; init; } = true;

    /// <summary>
    /// Whether mesh APs at the same depth share waves instead of going one at a time. Same-depth
    /// devices are never on each other's uplink path, so this trades coverage, never reachability.
    /// Under the coverage rules a mesh wave stays within the flat AP cap and holds one child per parent.
    /// </summary>
    public bool PackMeshAps { get; init; }

    /// <inheritdoc cref="RolloutPlanDocument.ReleaseAfterBackSeconds"/>
    public int ReleaseAfterBackSeconds { get; init; }

    /// <summary>
    /// Stands in for "no limit" on a parallelism knob. Finite, so the sums the planner and
    /// executor take over it cannot overflow.
    /// </summary>
    public const int Unlimited = 1000;

    /// <summary>
    /// Fast's release point. Below the post-upgrade check's settle, so the check keeps running
    /// after the next wave starts rather than gating it.
    /// </summary>
    public const int FastReleaseAfterBackSeconds = 120;

    /// <summary>Advanced-override JSON shape; every field optional on top of the preset.</summary>
    private class Overrides
    {
        [JsonPropertyName("apGapSeconds")] public int? ApGapSeconds { get; set; }
        [JsonPropertyName("switchGapSeconds")] public int? SwitchGapSeconds { get; set; }
        [JsonPropertyName("gatewayGapSeconds")] public int? GatewayGapSeconds { get; set; }
        [JsonPropertyName("maxApParallelism")] public int? MaxApParallelism { get; set; }
        [JsonPropertyName("maxSwitchParallelism")] public int? MaxSwitchParallelism { get; set; }
        [JsonPropertyName("maxWaveOverlap")] public int? MaxWaveOverlap { get; set; }
        [JsonPropertyName("apCoveragePercent")] public int? ApCoveragePercent { get; set; }
        [JsonPropertyName("apUnplacedPercent")] public double? ApUnplacedPercent { get; set; }
    }

    public static ResolvedSpacing For(FirmwareSpacingProfile profile, string? advancedJson)
    {
        var (apGap, swGap, gwGap, apPar, swPar, waveOverlap, apPct, apUnplacedPct) = profile switch
        {
            FirmwareSpacingProfile.Conservative => (60, 90, 120, 3, 4, 4, 10, 100.0 / 3),
            FirmwareSpacingProfile.Fast => (0, 15, 60, Unlimited, Unlimited, Unlimited, 100, 100.0),
            _ => (30, 45, 60, 6, 8, 6, 20, 50.0),
        };
        var fast = profile == FirmwareSpacingProfile.Fast;

        Overrides? o = null;
        if (!string.IsNullOrWhiteSpace(advancedJson))
        {
            try { o = JsonSerializer.Deserialize<Overrides>(advancedJson); }
            catch (JsonException) { }
        }

        return new ResolvedSpacing
        {
            ApGapSeconds = Math.Max(0, o?.ApGapSeconds ?? apGap),
            SwitchGapSeconds = Math.Max(0, o?.SwitchGapSeconds ?? swGap),
            GatewayGapSeconds = Math.Max(0, o?.GatewayGapSeconds ?? gwGap),
            MaxApParallelism = Math.Max(1, o?.MaxApParallelism ?? apPar),
            MaxSwitchParallelism = Math.Max(1, o?.MaxSwitchParallelism ?? swPar),
            MaxWaveOverlap = Math.Max(1, o?.MaxWaveOverlap ?? waveOverlap),
            ApCoveragePercent = Math.Clamp(o?.ApCoveragePercent ?? apPct, 1, 100),
            ApUnplacedPercent = Math.Clamp(o?.ApUnplacedPercent ?? apUnplacedPct, 1, 100),
            KeepCoverage = !fast,
            PackMeshAps = profile != FirmwareSpacingProfile.Conservative,
            ReleaseAfterBackSeconds = fast ? FastReleaseAfterBackSeconds : 0,
        };
    }
}

/// <summary>Exclusion sets parsed from FirmwareRolloutSettings.ExclusionsJson.</summary>
public class RolloutExclusions
{
    public HashSet<string> Macs { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Skus { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> DeviceTypes { get; } = new(StringComparer.OrdinalIgnoreCase);

    private class Shape
    {
        [JsonPropertyName("macs")] public List<string>? Macs { get; set; }
        [JsonPropertyName("skus")] public List<string>? Skus { get; set; }
        [JsonPropertyName("deviceTypes")] public List<string>? DeviceTypes { get; set; }
    }

    public static RolloutExclusions Parse(string? json)
    {
        var result = new RolloutExclusions();
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            var shape = JsonSerializer.Deserialize<Shape>(json);
            foreach (var m in shape?.Macs ?? []) result.Macs.Add(MacNormalizer.Normalize(m));
            foreach (var s in shape?.Skus ?? []) result.Skus.Add(s);
            foreach (var t in shape?.DeviceTypes ?? []) result.DeviceTypes.Add(t);
        }
        catch (JsonException) { }
        return result;
    }

    /// <summary>
    /// Whether a device is excluded. A stored SKU is matched on the model FAMILY at both ends, so a
    /// rule excluding a model covers the same hardware in another color, and rules written against
    /// a raw console code before this keep working.
    /// </summary>
    public bool Excludes(PlannerDevice d) =>
        Macs.Contains(d.Mac) || MatchesSku(d) ||
        DeviceTypes.Contains(FirmwareDeviceTypes.Code(d.Type)) || DeviceTypes.Contains(d.Type.ToString());

    private bool MatchesSku(PlannerDevice d)
    {
        if (Skus.Count == 0) return false;
        if (Skus.Contains(d.Model)) return true;

        var family = d.ModelFamily;
        return Skus.Any(s => string.Equals(
            UniFiProductDatabase.GetModelFamily(s), family, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>Maps the effective device type to the UniFi short code stored on steps.</summary>
public static class FirmwareDeviceTypes
{
    public static string Code(DeviceType type) => type switch
    {
        DeviceType.AccessPoint => "uap",
        DeviceType.Switch => "usw",
        DeviceType.Gateway => "ugw",
        _ => type.ToString().ToLowerInvariant(),
    };

    /// <summary>
    /// Reads a stored step's type code back. The executor needs the type to pick a device's
    /// offline budget, and the step row is all it has once the plan is persisted.
    /// </summary>
    public static DeviceType Parse(string? code) => code?.ToLowerInvariant() switch
    {
        "uap" => DeviceType.AccessPoint,
        "usw" => DeviceType.Switch,
        "ugw" => DeviceType.Gateway,
        _ => Enum.TryParse<DeviceType>(code, ignoreCase: true, out var parsed) ? parsed : DeviceType.Unknown,
    };
}

/// <summary>Lowercase-with-colons MAC normalization (the planner-wide key space).</summary>
public static class MacNormalizer
{
    public static string Normalize(string mac)
    {
        if (string.IsNullOrEmpty(mac)) return string.Empty;
        var bare = mac.Replace(":", "").Replace("-", "").ToLowerInvariant();
        if (bare.Length != 12) return mac.Trim().ToLowerInvariant().Replace('-', ':');
        return string.Join(':', Enumerable.Range(0, 6).Select(i => bare.Substring(i * 2, 2)));
    }
}

/// <summary>
/// The serializable plan document persisted as FirmwareRolloutPlan.PlanJson - waves,
/// per-step ETAs, channel groups, mesh re-pairs, and the assumptions the UI surfaces.
/// </summary>
public class RolloutPlanDocument
{
    /// <summary>Reads a stored plan document; an empty or unreadable one reads as a new, empty document.</summary>
    public static RolloutPlanDocument Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new RolloutPlanDocument();
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<RolloutPlanDocument>(json) ?? new RolloutPlanDocument();
        }
        catch (System.Text.Json.JsonException)
        {
            return new RolloutPlanDocument();
        }
    }

    /// <summary>
    /// Why the health check holds the plan's current start, or null. Read from
    /// <see cref="HealthPostponeReason"/> only while the plan still waits for the start the hold set.
    /// </summary>
    public string? HealthHoldReasonFor(DateTime? scheduledStartAt) =>
        HealthPostponeReason is { } reason && HealthPostponedStartAt is { } heldTo && scheduledStartAt == heldTo ? reason : null;

    public List<PlanChannelGroup> ChannelGroups { get; set; } = [];
    public List<PlanWave> Waves { get; set; } = [];
    public List<PlanMeshRepair> MeshRepairs { get; set; } = [];

    /// <summary>Change Control snapshot pinned before the rollout started, for a config restore after a firmware revert.</summary>
    public int? ConfigSnapshotId { get; set; }

    /// <summary>Whether the post-upgrade config check has run, so a resume does not re-hold on the same findings.</summary>
    public bool ConfigChecked { get; set; }

    /// <summary>Whether any step was rolled back, so the page offers the pinned config snapshot.</summary>
    public bool FirmwareReverted { get; set; }

    /// <summary>Whether the UniFi Network application updates first (wave 0 timeline entry).</summary>
    public bool IncludesUniFiNetworkUpdate { get; set; }
    public int UniFiNetworkUpdateSeconds { get; set; }

    /// <summary>Whether the gateway step includes the UniFi OS cycle on a Cloud Gateway.</summary>
    public bool IncludesUniFiOsUpdate { get; set; }

    /// <summary>Estimated console cycle, in seconds; 0 when no UniFi OS step runs.</summary>
    public int UniFiOsUpdateSeconds { get; set; }

    /// <summary>When the UniFi OS step starts, relative to the rollout's start.</summary>
    public int UniFiOsStartOffsetSeconds { get; set; }

    /// <summary>
    /// MAC of the device that IS the console, so the map can mark it while a console step runs.
    /// Only a Cloud Gateway is its own console; on a site whose console is a Cloud Key or a
    /// self-hosted install this stays null, and the console steps have nothing on the map to mark.
    /// </summary>
    public string? ConsoleMac { get; set; }

    /// <summary>
    /// The console device's own name and model code, so its rows read like every device row rather
    /// than as a generic console. Absent on plans built before this was captured; the report falls
    /// back to naming it a Cloud Gateway.
    /// </summary>
    public string? ConsoleName { get; set; }

    /// <summary>Console model code, resolved to a product name where the catalog knows it.</summary>
    public string? ConsoleModel { get; set; }

    /// <summary>
    /// The site's own timezone, as the console reports it. Times are shown on the viewer's clock,
    /// and this is what the site-local reading beside them is built from, where the two differ.
    /// </summary>
    public string? TimeZoneId { get; set; }

    public int TotalEstimatedSeconds { get; set; }

    /// <summary>
    /// The most APs and switches that may be upgrading at once across every wave in flight. The
    /// planner sizes waves against these; the executor holds the same line when it overlaps them,
    /// because waves that each fit can breach the cap together. Zero on plans built before wave
    /// overlap existed, which is read as "no limit beyond one wave at a time".
    /// </summary>
    public int MaxApsInFlight { get; set; }

    /// <inheritdoc cref="MaxApsInFlight"/>
    public int MaxSwitchesInFlight { get; set; }

    /// <summary>
    /// When a wave was last commanded. The gap between waves is measured from it as well as from
    /// the last settle, and with waves overlapping it is the only one of the two that spaces their
    /// starts - so it has to survive a restart mid-rollout.
    /// </summary>
    public DateTime? LastWaveCommandedAt { get; set; }

    /// <summary>
    /// When the start passed its checks. The plan stays Scheduled or Announced until the console's
    /// own phase is commanded, which can take minutes; the page shows the run from this instead.
    /// </summary>
    public DateTime? StartingAt { get; set; }

    /// <summary>
    /// Every AP on the site at plan time, upgrading or not. The executor holds a wave that would
    /// take the last one still up. Empty on plans built before that check, which skip it.
    /// </summary>
    public List<string> SiteApMacs { get; set; } = [];

    /// <summary>
    /// When the executor started holding a wave because it would take the last AP still up.
    /// Persisted so the timeout that skips the wave survives a restart.
    /// </summary>
    public DateTime? LastApHoldSince { get; set; }

    /// <summary>
    /// Whether the executor holds a wave that would take the last AP still up
    /// (<see cref="ResolvedSpacing.KeepCoverage"/>). True on every plan built before Fast could
    /// turn it off.
    /// </summary>
    public bool KeepCoverage { get; set; } = true;

    /// <summary>
    /// Seconds after a device is seen back on its new build that its cool-down stops holding the
    /// waves related to it. Zero holds them for the whole cool-down. Canaries and gateways always
    /// hold for the whole cool-down, and the post-upgrade check runs to the end either way.
    /// </summary>
    public int ReleaseAfterBackSeconds { get; set; }

    /// <summary>Human-readable assumptions and fallbacks used (shown in the preview).</summary>
    public List<string> Notes { get; set; } = [];

    /// <summary>
    /// Highest wave a Site Admin has approved, when the plan runs with per-wave approval. Zero
    /// means nothing is approved yet; the setting is off for most plans and this stays unused.
    /// </summary>
    public int ApprovedThroughWave { get; set; }

    /// <summary>
    /// The wave a paused plan is waiting on. Set alongside the Paused status so a resume knows
    /// which wave it is releasing, and cleared when it is released.
    /// </summary>
    public int? WaitingApprovalWave { get; set; }

    /// <summary>
    /// Why the start-time health check last held this plan, for the banner on Firmware Rollout. Null when it
    /// never held the plan.
    /// </summary>
    public string? HealthPostponeReason { get; set; }

    /// <summary>What held the start, alongside <see cref="HealthPostponeReason"/>.</summary>
    public RolloutHealthSource? HealthPostponeSource { get; set; }

    /// <summary>
    /// The start the health hold moved the plan to. The banner shows only while the plan still waits for this
    /// start, so any later reschedule (Set Time, Advance 24h, Postpone) retires it without clearing anything.
    /// </summary>
    public DateTime? HealthPostponedStartAt { get; set; }

    /// <summary>
    /// The start the fixed pre-start reminder has already gone out for. Keyed to the start rather
    /// than a boolean so postponing re-arms it, and persisted because the reminder window is
    /// crossed once but the tick that watches for it runs every 30 seconds.
    /// </summary>
    public DateTime? ReminderSentForStartAt { get; set; }

    /// <summary>
    /// On an aborted autopilot plan: the admin saved autopilot again afterwards, so this plan no
    /// longer counts as the site refusing its target set. Persisted here because the aborted plan
    /// stays the newest in history and the refusal gate reads it on every check.
    /// </summary>
    public bool RefusalCleared { get; set; }

    /// <summary>
    /// Image URLs for the versions devices were on BEFORE the rollout, resolved at plan time. The
    /// console catalog carries latest-only, so a rollback has nowhere else to read these from once
    /// the upgrade has happened. Entries with no URL record that the version was unresolvable.
    /// </summary>
    public List<PlanPriorVersion> PriorVersions { get; set; } = [];

    /// <summary>
    /// The exact image each device is being upgraded to, captured per channel at plan time. The
    /// executor commands these by URL, so a per-model or per-type channel override needs no console
    /// channel change mid-rollout and cannot be undone by someone changing it in UniFi Network.
    /// </summary>
    public List<PlanTargetImage> TargetImages { get; set; } = [];

    /// <summary>Progress of the UniFi Network application update that runs ahead of wave 1.</summary>
    public RolloutConsoleStepState NetworkAppUpdate { get; set; } = new();

    /// <summary>Progress of the UniFi OS update that runs after every device step.</summary>
    public RolloutConsoleStepState UniFiOsUpdate { get; set; } = new();

    /// <summary>
    /// The per-model channels a rollout for a hand-added device build raised, put back when the plan
    /// ends. Empty when nothing was raised, and once restored.
    /// </summary>
    public List<RaisedModelChannel> RaisedModelChannels { get; set; } = [];

    /// <summary>Console channels this rollout has already set.</summary>
    public RolloutConsoleChannels ConsoleChannels { get; set; } = new();

    /// <summary>Time this rollout could not see the site, which no deadline counts.</summary>
    public RolloutVisibility Visibility { get; set; } = new();
}

/// <summary>
/// The rollout's own sight of the site, persisted because it outlives the process: a server that
/// was down saw nothing, and that gap has to be charged as blind time on the pass after it comes
/// back rather than to whatever device happened to be mid-cycle.
/// </summary>
public class RolloutVisibility
{
    /// <summary>End of the last pass. The gap from here to the next pass is time nothing was watched.</summary>
    public DateTime? LastTickAt { get; set; }

    /// <summary>Start of the blind spell in progress, or null while the site is visible.</summary>
    public DateTime? BlindSince { get; set; }

    /// <summary>Whether the spell in progress is this server's own outage rather than a quiet console.</summary>
    public bool BlindIsVantage { get; set; }

    /// <summary>Blind spells that have ended.</summary>
    public List<RolloutBlindInterval> Blind { get; set; } = [];

    /// <summary>Whether this blind spell has already been announced, so it is announced once.</summary>
    public bool LostAnnounced { get; set; }
}

/// <summary>One stretch of time the rollout had no sight of the site.</summary>
public class RolloutBlindInterval
{
    public DateTime From { get; set; }
    public DateTime To { get; set; }

    /// <summary>
    /// True when this stretch was this server's own doing - a dropped agent tunnel, or a process
    /// that was not running - rather than the console going quiet. The console-level update budgets
    /// only exclude these, because a console that stays quiet is what they measure.
    /// </summary>
    public bool Vantage { get; set; }
}

/// <summary>
/// The console-level channels a rollout put in force, recorded so a resume neither sets one twice
/// nor loses track of what it changed. A null field means that surface was left alone.
/// </summary>
public class RolloutConsoleChannels
{
    /// <summary>Channel the UniFi Network application was moved to, when this rollout moved it.</summary>
    public string? NetworkAppChannel { get; set; }

    /// <summary>Channel UniFi OS was moved to, when this rollout moved it.</summary>
    public string? UniFiOsChannel { get; set; }
}

/// <summary>
/// One console-level update's progress. Persisted inside the plan document because a console
/// update outlives any in-memory state: it takes the API down with it, and a server restart
/// during one must never fire the trigger a second time.
/// </summary>
public class RolloutConsoleStepState
{
    /// <summary>Whether the install has been commanded. The resume guard.</summary>
    public bool Triggered { get; set; }

    /// <summary>
    /// When an SSH install was sent and has not returned yet. The command blocks while the gateway
    /// downloads the image, so this is what shows the step as upgrading in the meantime. Display
    /// only: <see cref="Triggered"/> stays the resume guard.
    /// </summary>
    public DateTime? SendingAt { get; set; }

    /// <summary>When it was commanded, which the recovery budget runs from.</summary>
    public DateTime? TriggeredAt { get; set; }

    /// <summary>Whether there is anything left to wait for.</summary>
    public bool Settled { get; set; }

    /// <summary>
    /// How it ended: "updated", "nothing-to-update", "refused", "unchanged", "stuck", or "skipped".
    /// </summary>
    public string? Outcome { get; set; }

    /// <summary>Version the install was aiming at, where the console named one.</summary>
    public string? TargetVersion { get; set; }

    /// <summary>Version this surface was running when the plan was made.</summary>
    public string? FromVersion { get; set; }

    /// <summary>Direct download URL for the SSH fallback path, captured at plan time.</summary>
    public string? Url { get; set; }

    /// <summary>Why the install did not go ahead, when it was tried and refused; shown in the report.</summary>
    public string? Error { get; set; }

    /// <summary>True when the install was started over SSH, so its log on the console says how it ended.</summary>
    public bool ViaSsh { get; set; }

    /// <summary>
    /// Publish date of <see cref="TargetVersion"/>, captured at plan time. The console's own
    /// pending build can be a different one when the target came from another site's console.
    /// </summary>
    public DateTime? PublishedAt { get; set; }

    /// <summary>
    /// True when an admin chose <see cref="TargetVersion"/> by hand. It installs over SSH by
    /// <see cref="Url"/> only: the console's API trigger installs its own newest build.
    /// </summary>
    public bool Pinned { get; set; }

    /// <summary>
    /// When the SSH retry ran because the console took the command and never installed it.
    /// Null until then; it runs once.
    /// </summary>
    public DateTime? SshRetriedAt { get; set; }

    /// <summary>Resource stats captured before the update was triggered.</summary>
    public string? PreStatsJson { get; set; }

    /// <summary>Resource stats captured after the update settled.</summary>
    public string? PostStatsJson { get; set; }

    /// <summary>First tick the console stopped answering after the trigger.</summary>
    public DateTime? WentDownAt { get; set; }

    /// <summary>When the console answered again on its new version.</summary>
    public DateTime? BackAt { get; set; }

    /// <summary>
    /// UniFi OS only: first probe of the current stretch in which Network was running and UniFi OS
    /// was not routing to it. Null whenever the last probe saw anything else.
    /// </summary>
    public DateTime? NetworkUnroutedSince { get; set; }

    /// <summary>UniFi OS only: when the rollout restarted UniFi Network to get it routed. Runs once.</summary>
    public DateTime? NetworkRestartedAt { get; set; }

    /// <summary>UniFi OS only: when the rollout rebooted the console because a Network restart did not get it routed. Runs once.</summary>
    public DateTime? ConsoleRebootedAt { get; set; }

    /// <summary>Wave this phase runs in: 0 for the application, after the last device for UniFi OS.</summary>
    public int Wave { get; set; }
}

/// <summary>
/// One device's pre-rollout image, cached so a rollback can be run without the release feed
/// having to answer at the moment somebody needs it.
/// </summary>
public class PlanTargetImage
{
    /// <summary>Normalized device MAC.</summary>
    public string Mac { get; set; } = string.Empty;

    /// <summary>Version this image installs.</summary>
    public string? Version { get; set; }

    /// <summary>
    /// Direct image URL from the catalog of the channel this device is planned on, captured while
    /// that channel was staged. Commanding it by URL is what lets one rollout install different
    /// channels on different models without the console having to be on each in turn.
    /// </summary>
    public string? Url { get; set; }

    /// <summary>
    /// True when an admin chose this build by hand. It installs by URL only: the console's own
    /// upgrade would install its newest build instead.
    /// </summary>
    public bool Pinned { get; set; }
}

/// <summary>
/// A build an admin added by hand and asked to roll out. The plan installs exactly this version,
/// even when the console or the shared catalog offers a newer one.
/// </summary>
/// <param name="Kind">The surface the build is for.</param>
/// <param name="Target">Device model or hardware platform; null for the Network application.</param>
/// <param name="Version">The version to install.</param>
/// <param name="Url">
/// The image or package URL. Null only for the Network build the console itself offers, which its
/// own update installs.
/// </param>
/// <param name="Models">Every device model the image is for; null means <paramref name="Target"/> alone.</param>
/// <param name="ModelUrls">Per-model install URLs for the same image, where a model has its own; others use <paramref name="Url"/>.</param>
/// <param name="Macs">The only devices that take the build; null means every device of its models.</param>
public sealed record RolloutBuildPin(
    FirmwareUrlKind Kind,
    string? Target,
    string Version,
    string? Url,
    IReadOnlyList<string>? Models = null,
    IReadOnlyDictionary<string, string>? ModelUrls = null,
    IReadOnlyList<string>? Macs = null)
{
    /// <summary>The device models the pin covers.</summary>
    public IReadOnlyList<string> DeviceModels => Models is { Count: > 0 } ? Models : Target is { Length: > 0 } t ? [t] : [];

    /// <summary>True when the pin applies to this device: its model is covered and, when scoped, its MAC is listed.</summary>
    public bool Covers(string? mac, string? model) =>
        model != null
        && DeviceModels.Contains(model, StringComparer.OrdinalIgnoreCase)
        && (Macs is not { Count: > 0 } || (mac != null && Macs.Contains(mac, StringComparer.OrdinalIgnoreCase)));

    /// <summary>The URL a device of this model installs from.</summary>
    public string? UrlFor(string? model) =>
        model != null && ModelUrls != null && ModelUrls.TryGetValue(model, out var url) ? url : Url;
}

/// <summary>A per-model channel entry a rollout changed, and the entry it replaced.</summary>
public class RaisedModelChannel
{
    /// <summary>Model code, the key in the per-model channel settings.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>The channel the rollout set.</summary>
    public string Channel { get; set; } = string.Empty;

    /// <summary>The entry before the rollout; null when the model had none.</summary>
    public string? Previous { get; set; }
}

public class PlanPriorVersion
{
    /// <summary>Normalized device MAC.</summary>
    public string Mac { get; set; } = string.Empty;

    /// <summary>Version the device was on before the rollout.</summary>
    public string? Version { get; set; }

    /// <summary>Direct image URL, or null when the feed carries no such build (RC and EA are not public).</summary>
    public string? Url { get; set; }

    /// <summary>Why the URL is missing, when it is.</summary>
    public string? UnavailableReason { get; set; }
}

public class PlanWave
{
    public int Number { get; set; }
    public string Channel { get; set; } = string.Empty;
    public int StartOffsetSeconds { get; set; }
    public List<PlanWaveStep> Steps { get; set; } = [];

    /// <summary>
    /// Earlier waves this one may run alongside, so a device's cool-down does not hold up devices it
    /// has no relationship with. Computed at plan time because only the planner knows the topology
    /// the test needs. Empty means wait for everything before it, which is what plans built before
    /// this existed carry - and the safe default.
    /// </summary>
    public List<int> MayOverlapWaves { get; set; } = [];
}

public class PlanWaveStep
{
    public string Mac { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string DisplayModel { get; set; } = string.Empty;
    public string DeviceType { get; set; } = string.Empty;
    public string? FromVersion { get; set; }
    public string? ToVersion { get; set; }
    public bool IsCanary { get; set; }
    public bool HeldForCanary { get; set; }
    public bool IsMeshParticipant { get; set; }

    /// <summary>Whether the device uplinked over a wireless mesh backhaul when the plan was built.</summary>
    public bool WirelessUplink { get; set; }

    /// <summary>
    /// Normalized MAC of the device's parent when the plan was built, null when unknown. The
    /// executor compares it with the live uplink to tell a mesh device that has re-meshed.
    /// </summary>
    public string? UplinkMac { get; set; }

    public int EstimatedDowntimeSeconds { get; set; }
    public int OfflineBudgetSeconds { get; set; }
    public int EtaOffsetSeconds { get; set; }
}

public class PlanChannelGroup
{
    public string Channel { get; set; } = string.Empty;
    public bool RequiresConsoleChange { get; set; }
    public int FirstWave { get; set; }
    public int LastWave { get; set; }
    public int DeviceCount { get; set; }
}

public class PlanMeshRepair
{
    public string ChildMac { get; set; } = string.Empty;
    public string ChildName { get; set; } = string.Empty;
    public string? ChildIp { get; set; }
    public string? ParentMac { get; set; }
    public string? Iface { get; set; }

    /// <summary>Re-pair is enqueued once every wave up to and including this one completed.</summary>
    public int AfterWave { get; set; }
}

/// <summary>Planner output: the document plus persistable step rows.</summary>
public class RolloutPlanResult
{
    public required RolloutPlanDocument Document { get; init; }
    public required List<FirmwareRolloutStep> Steps { get; init; }
}

/// <summary>Coarse site classification for the no-history quiet-window fallback.</summary>
public enum SiteUsageProfile
{
    Home,
    Business
}

/// <summary>A proposed rollout start window.</summary>
public class QuietWindowProposal
{
    public DayOfWeek Day { get; init; }
    public int Hour { get; init; }

    /// <summary>Next occurrence of the window in site-local time.</summary>
    public DateTime StartLocal { get; init; }

    /// <summary>The same instant in UTC, which is what a schedule is stored and compared in.</summary>
    public DateTime StartUtc { get; init; }

    /// <summary>The timezone those local hours belong to, so callers do not assume the server's.</summary>
    public string TimeZoneId { get; init; } = TimeZoneInfo.Local.Id;

    /// <summary>Mean busy fraction over the rollout duration (0 = idle history, 1 = saturated).</summary>
    public double BusyScore { get; init; }

    /// <summary>True when no usable history existed and the heuristic fallback picked the window.</summary>
    public bool UsedFallback { get; init; }

    /// <summary>What the proposal was based on, for the wizard ("7-day usage history", "home-profile default", ...).</summary>
    public string Basis { get; init; } = string.Empty;
}
