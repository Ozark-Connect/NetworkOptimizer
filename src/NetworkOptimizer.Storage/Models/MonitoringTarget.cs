using System.ComponentModel.DataAnnotations;
using NetworkOptimizer.Core.Enums;

namespace NetworkOptimizer.Storage.Models;

public enum MonitoringTargetType
{
    Fabric = 0,
    Wan = 1,
    AccessIsp = 2,
    Transit = 3,
    Custom = 4,
    InternetService = 5
}

public enum DiscoveryMethod
{
    DirectRouter = 0,
    PathProxy = 1,
    /// <summary>User manually typed in the target IP for an ASN the tracer couldn't
    /// auto-resolve. Same evidence treatment as DirectRouter (we trust the user that
    /// the IP is on the path) but rendered with a small "user-added" badge.</summary>
    UserProvided = 2,
    /// <summary>Tracer couldn't find any responding hop in the ASN and couldn't fall
    /// back to a CDN path-proxy either. No MonitoringTarget row is created for this
    /// tier; the value exists so the cloud renderer can distinguish "we tried and
    /// failed" from "we never tried".</summary>
    Unresolved = 3,
    /// <summary>Target IP discovered from the gateway's ARP/neighbor table on the WAN
    /// interface (ip neigh show). This is the L2 neighbor - typically the OLT on GPON,
    /// CMTS on DOCSIS, or BNG on PPPoE. Closest upstream device; may not appear in
    /// traceroutes if it's L2-transparent.</summary>
    L2Neighbor = 4,
    /// <summary>A curated public endpoint (typically the ISP's own speedtest server) from our
    /// per-ASN fallback list, adopted as the access target when no first-mile router answers ICMP.
    /// Not discovered on the path - resolved and ping-selected from a hardcoded map.</summary>
    ConfiguredFallback = 5
}

/// <summary>
/// What paused a monitoring target. Stored as an int, so values are append-only. Only the
/// automatic origins may be undone automatically, and only by the counter that set them.
/// </summary>
public enum TargetPauseOrigin
{
    /// <summary>A person: the Pause or Remove button, Flaky Monitoring Targets, or a discovery review they saved.</summary>
    User = 1,
    /// <summary>Discovery's unanswered counter: no answer in several automatic runs.</summary>
    Unanswered = 2,
    /// <summary>Discovery's drift counter: off the path in several automatic runs.</summary>
    OffPath = 3,
    /// <summary>Discovery judged the hop customer premises in several automatic runs.</summary>
    CustomerPremises = 4,
    /// <summary>An automatic commit: the target's whole network left the path.</summary>
    NetworkLeftPath = 5,
    /// <summary>A confirmed change of access ISP reset the WAN's upstream targets.</summary>
    IspChange = 6,
}

/// <summary>Helpers for <see cref="TargetPauseOrigin"/>.</summary>
public static class TargetPauseOriginExtensions
{
    /// <summary>Whether Network Optimizer set this pause on its own, with no person deciding.</summary>
    public static bool IsAutomatic(this TargetPauseOrigin origin) =>
        origin is TargetPauseOrigin.Unanswered or TargetPauseOrigin.OffPath or TargetPauseOrigin.CustomerPremises
            or TargetPauseOrigin.NetworkLeftPath;
}

public class MonitoringTarget
{
    [Key]
    public int Id { get; set; }

    [Required, MaxLength(100)]
    public string TargetId { get; set; } = string.Empty;

    [Required, MaxLength(200)]
    public string Name { get; set; } = string.Empty;

    [Required, MaxLength(200)]
    public string Address { get; set; } = string.Empty;

    public ProbeMode ProbeMode { get; set; } = ProbeMode.Icmp;

    /// <summary>
    /// The probe mode this target originally answered to during tracer discovery.
    /// ProbeMode (above) is what ongoing monitoring uses and can drift during
    /// re-validation; DiscoveredProbeMode is the immutable record of "what worked
    /// when we first found this," so the re-validation diff can usefully say
    /// "AS3356 used to answer ICMP, now answers TCP/443." Null for targets that
    /// weren't created by the tracer.
    /// </summary>
    public ProbeMode? DiscoveredProbeMode { get; set; }

    public int? Port { get; set; }

    public MonitoringTargetType TargetType { get; set; }

    [MaxLength(50)]
    public string? DeviceMac { get; set; }

    public int? AsnNumber { get; set; }

    [MaxLength(200)]
    public string? AsnName { get; set; }

    [Required, MaxLength(100)]
    public string VantagePoint { get; set; } = "server";

    public int PollIntervalSeconds { get; set; } = 10;

    public int PingCount { get; set; } = 10;

    public bool Enabled { get; set; } = true;

    public bool AutoDiscovered { get; set; }

    public DiscoveryMethod? DiscoveryMethod { get; set; }

    /// <summary>
    /// The WAN this target measures, or <see cref="UnpinnedWan"/> when the probe is pinned to none
    /// - which measures the primary under failover and no single WAN under load balancing.
    /// <para>
    /// A pinned value is intent, not proof. An on-gateway agent binds its probe source, so its
    /// stamp always holds - which is why multi-WAN monitoring steers users onto one. Steering an
    /// on-LAN agent or the server takes gateway policy routing instead, and that re-routes when its
    /// WAN drops, so a failover window reads as the pinned WAN's latency when it is another's.
    /// Short of a kill switch on the policy, which costs the site its probes for the whole outage.
    /// </para>
    /// </summary>
    [MaxLength(50)]
    public string? WanInterface { get; set; }

    /// <summary>The <see cref="WanInterface"/> meaning "not pinned to a WAN" - stated, not inferred.</summary>
    public const string UnpinnedWan = "unpinned";

    /// <summary>
    /// Whether this target sits on the local network, resolved rather than guessed from the text of
    /// <see cref="Address"/>.
    /// <para>
    /// An address typed as a hostname says nothing on its own - "cloudkey.local" and
    /// "speedtest.example.net" read the same - so it is resolved once and the answer kept. Null
    /// means nobody has been able to resolve it yet, and readers fall back to testing the address
    /// itself, which is right for a literal IP and silent for everything else.
    /// </para>
    /// </summary>
    public bool? IsLocal { get; set; }

    /// <summary>
    /// Whether a WanInterface names no WAN. Null counts: rows predating the marker carry it, and
    /// every reader must treat the two the same.
    /// </summary>
    public static bool IsUnpinned(string? wanInterface) =>
        string.IsNullOrEmpty(wanInterface)
        || string.Equals(wanInterface, UnpinnedWan, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Multi-WAN monitoring context this target belongs to (loose reference to
    /// <see cref="WanContext.Id"/> in the same site database). Null = the
    /// implicit primary context: probed as always, no `wan` tag on its points.
    /// </summary>
    public int? WanContextId { get; set; }

    [MaxLength(255)]
    public string? PtrHostname { get; set; }

    [MaxLength(200)]
    public string? AutoLabel { get; set; }

    /// <summary>
    /// When the user dismissed the "flaky LAN target" advisory for this target (the hint shown
    /// on the LAN latency chart for non-gateway/non-AP fabric devices whose loss is usually a
    /// measurement artifact). Null = never dismissed, so the hint may still show. Set once and
    /// left; it only suppresses an advisory, so there's no un-dismiss path.
    /// </summary>
    public DateTime? LanFlakyHintDismissedAt { get; set; }

    /// <summary>
    /// When this target stopped describing anything real - its device left the UniFi device list,
    /// or moved to a different address and a replacement target took over.
    /// <para>
    /// Retired is not paused. A paused target is a live target the user chose not to probe, and
    /// resuming it is the obvious thing to offer; resuming a retired one would probe an address
    /// nothing answers on. The row survives because its measurements are filed under its TargetId
    /// and deleting it would orphan them - so readers exclude it, they do not remove it.
    /// </para>
    /// </summary>
    public DateTime? RetiredAt { get; set; }

    /// <summary>Why it was retired, in one line, for the badge tooltip. Null when it is live.</summary>
    [MaxLength(200)]
    public string? RetiredReason { get; set; }

    /// <summary>
    /// What <see cref="Enabled"/> was before retirement cleared it, so revival can put it back.
    /// <para>
    /// Retiring has to clear Enabled: a dozen readers treat that column as "is this row live" and
    /// would otherwise start counting retired rows as active. But Enabled is also where a user's
    /// pause lives, and overwriting it without keeping the old value silently un-paused a target
    /// whose device left and came back. Null means never retired.
    /// </para>
    /// </summary>
    public bool? EnabledBeforeRetire { get; set; }

    /// <summary>Whether this target still describes something real.</summary>
    public bool IsRetired => RetiredAt != null;

    /// <summary>
    /// When the user took this target off the Latency Targets list.
    /// <para>
    /// Hiding is a list filter and nothing more. The row is the only thing mapping a TargetId to a
    /// name, an address and a device, so readers rendering history must still resolve a hidden one
    /// - filter it where the list is drawn, never where a series is named, or hiding becomes
    /// deleting by another route.
    /// </para>
    /// </summary>
    public DateTime? HiddenAt { get; set; }

    /// <summary>Whether the user has taken this target off the list.</summary>
    public bool IsHidden => HiddenAt != null;

    /// <summary>
    /// When this Transit target was judged far: its RTT floor sits well above the site's other
    /// transit hops (a distant POP), so it would skew figures meant to read near transit.
    /// <para>
    /// A far target stays a probed Transit target with its own chart line and route. Aggregates
    /// and grades leave it out: the Transit RTT tiles, the WAN chart, ISP Health, and WAN outage
    /// evidence. Set and cleared by the far-transit sweep, every 10 minutes. Null means near.
    /// </para>
    /// </summary>
    public DateTime? FarTransitAt { get; set; }

    /// <summary>Whether this target is a far Transit hop (see <see cref="FarTransitAt"/>).</summary>
    public bool IsFarTransit => FarTransitAt != null && TargetType == MonitoringTargetType.Transit;

    /// <summary>
    /// Who or what paused this target, while it is paused. Null on a paused one whose pause predates
    /// the field: that origin is unknown, and nothing automatic may undo it. Null on a live target,
    /// unless a path enabled it without clearing the record: an admin's hold (<see cref="IsHeldAgainst"/>).
    /// </summary>
    public TargetPauseOrigin? PauseOrigin { get; set; }

    /// <summary>The person who paused it, or "Network Optimizer" for an automatic pause.</summary>
    [MaxLength(100)]
    public string? PausedBy { get; set; }

    /// <summary>When the current pause began. Null on a live target or an unknown pause.</summary>
    public DateTime? PausedAt { get; set; }

    /// <summary>Why it was paused, in one line, for the Latency Targets tooltip.</summary>
    [MaxLength(200)]
    public string? PauseReason { get; set; }

    /// <summary>
    /// An automatic pause an admin overrode by resuming the target. The counter behind that origin
    /// leaves the target alone until it sees it healthy once, so it does not re-pause it at once.
    /// </summary>
    public TargetPauseOrigin? ResumedOverOrigin { get; set; }

    /// <summary>Whether Network Optimizer paused this target on its own (not a person, not unknown).</summary>
    public bool IsAutomaticPause => !Enabled && PauseOrigin is { } o && o.IsAutomatic();

    /// <summary>Pauses the target and records who did it. Does not SaveChanges.</summary>
    public void MarkPaused(TargetPauseOrigin origin, string pausedBy, string? reason, DateTime nowUtc)
    {
        Enabled = false;
        PauseOrigin = origin;
        PausedBy = pausedBy.Length > 100 ? pausedBy[..100] : pausedBy;
        PausedAt = nowUtc;
        PauseReason = reason is { Length: > 200 } ? reason[..200] : reason;
        ResumedOverOrigin = null;
    }

    /// <summary>
    /// Resumes the target and clears its pause record. A person resuming an automatic pause leaves
    /// <see cref="ResumedOverOrigin"/> set, so that counter holds off until the target is healthy.
    /// </summary>
    public void MarkResumed(bool byUser)
    {
        var overridden = byUser && PauseOrigin is { } o && o.IsAutomatic() ? o : (TargetPauseOrigin?)null;
        Enabled = true;
        PauseOrigin = null;
        PausedBy = null;
        PausedAt = null;
        PauseReason = null;
        ResumedOverOrigin = overridden;
    }

    /// <summary>
    /// Whether an admin overrode an automatic pause by this origin: resumed through the app
    /// (<see cref="ResumedOverOrigin"/>), or enabled by a path that left the pause record behind.
    /// </summary>
    public bool IsHeldAgainst(TargetPauseOrigin origin) => Enabled && (ResumedOverOrigin == origin || PauseOrigin == origin);

    /// <summary>Ends an admin's hold against <paramref name="origin"/> once the target is seen healthy.</summary>
    public void ReleaseHold(TargetPauseOrigin origin)
    {
        if (ResumedOverOrigin == origin) ResumedOverOrigin = null;
        if (Enabled && PauseOrigin == origin)
        {
            PauseOrigin = null;
            PausedBy = null;
            PausedAt = null;
            PauseReason = null;
        }
    }

    public DateTime? LastVerified { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
