using NetworkOptimizer.Threats.Interfaces;
using NetworkOptimizer.Threats.Models;
using NetworkOptimizer.Threats.Waf;

namespace NetworkOptimizer.Threats.Blocking;

/// <summary>Where Automatic Blocking enforces its decisions.</summary>
public enum BlockTargetKind
{
    Gateway = 0,
    Waf = 1,
    Cloudflare = 2,

    /// <summary>
    /// The On-Site Agent on the gateway. Status only: it is the gateway target's fast path, never a
    /// separate setting or a target of its own.
    /// </summary>
    GatewayAgent = 3
}

/// <summary>The outcome of one sync to a target.</summary>
public sealed record BlockTargetResult(bool Ok, int Count, string? Error)
{
    public static BlockTargetResult Success(int count) => new(true, count, null);
    public static BlockTargetResult Failure(string error) => new(false, 0, error);
}

/// <summary>
/// A place a block list is enforced. Each sync sends the full desired set, so a missed or failed
/// sync heals on the next one.
/// </summary>
public interface IBlockTarget
{
    BlockTargetKind Kind { get; }

    /// <summary>
    /// True when the target keeps its list in memory and must be re-sent every cycle (the WAF
    /// loses its list on restart). Others are only sent when the set changes, or hourly.
    /// </summary>
    bool SyncEveryCycle { get; }

    Task<BlockTargetResult> SyncAsync(IReadOnlyList<ThreatBlock> desired, CancellationToken cancellationToken);
}

/// <summary>A target that also enforces the public block lists. Cloudflare never does: its edge has its own data.</summary>
public interface IFeedBlockTarget
{
    /// <summary>The list entries (IPs and CIDR ranges) to send with the next <see cref="IBlockTarget.SyncAsync"/>.</summary>
    IReadOnlyList<string> Feeds { get; set; }
}

/// <summary>
/// A site's netopt-waf ban list. Covers Cloudflare-proxied hosts, which a gateway block cannot. The
/// client reaches the site's WAF directly or through its agent (<see cref="ISiteHttpClientProvider"/>).
/// </summary>
public sealed class WafBlockTarget(WafClient client, IThreatSettingsAccessor settings, string? site) : IBlockTarget, IFeedBlockTarget
{
    // List entries outlive a missed sync by this much; the WAF is re-sent on change, on restart, and
    // every 30 minutes (ThreatBlockingService.WafResync).
    private static readonly TimeSpan FeedTtl = TimeSpan.FromHours(2);

    public BlockTargetKind Kind => BlockTargetKind.Waf;
    public bool SyncEveryCycle => false;
    public IReadOnlyList<string> Feeds { get; set; } = [];

    public async Task<BlockTargetResult> SyncAsync(IReadOnlyList<ThreatBlock> desired, CancellationToken cancellationToken)
    {
        var url = await settings.GetSettingAsync(WafSettingKeys.ForSite(WafSettingKeys.Url, site), cancellationToken);
        var token = await settings.GetDecryptedSettingAsync(WafSettingKeys.ForSite(WafSettingKeys.Token, site), cancellationToken);
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(token))
            return BlockTargetResult.Failure("Connect the WAF in Settings - Security & Alerts - Web Application Firewall first.");
        try
        {
            var feedExpiry = DateTimeOffset.UtcNow + FeedTtl;
            var own = desired.Select(b => b.SourceIp).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var bans = desired.Select(b => new WafBan(b.SourceIp, new DateTimeOffset(DateTime.SpecifyKind(b.ExpiresAt, DateTimeKind.Utc))))
                .Concat(Feeds.Where(f => !own.Contains(f)).Select(f => new WafBan(f, feedExpiry)))
                .ToList();
            return BlockTargetResult.Success(await client.PutBansAsync(url, token, bans, cancellationToken));
        }
        catch (WafClientException ex)
        {
            return BlockTargetResult.Failure(ex.Message);
        }
    }
}

/// <summary>
/// Gateway enforcement through a site's UniFi console: an address group (one per IP version) that
/// zone-based Block policies reference.
/// </summary>
public interface IGatewayBlocklistWriter
{
    /// <summary>Replaces the site's group members with <paramref name="ips"/> (null site = default).</summary>
    Task<BlockTargetResult> SyncMembersAsync(string? site, IReadOnlyList<string> ips, CancellationToken cancellationToken);

    /// <summary>
    /// Brings the site's per-zone Block policies in line with its zones after a zone is added or removed (in UniFi
    /// Network, by Set Up Zones, or by its Roll Back). True when it rewrote them; false when they already match, the
    /// gateway is not set up, or the zones could not be read.
    /// </summary>
    Task<bool> EnsureZonePoliciesAsync(string? site, CancellationToken cancellationToken) => Task.FromResult(false);

    /// <summary>
    /// Replaces the site's policies that name a Network List UniFi Network lacks for their IP version (gone, or retyped),
    /// and puts back the type of a retyped group. True when it rewrote anything (null site = default).
    /// </summary>
    Task<bool> RepairAsync(string? site, CancellationToken cancellationToken) => Task.FromResult(false);

    /// <summary>
    /// Replaces the site's public block list groups with <paramref name="entries"/> (IPs and CIDR ranges,
    /// blocked inbound) and, where outbound blocking is set up, its outbound groups with <paramref name="outbound"/>.
    /// </summary>
    Task<BlockTargetResult> SyncFeedsAsync(string? site, IReadOnlyList<string> entries, IReadOnlyList<string> outbound,
        CancellationToken cancellationToken);

    /// <summary>
    /// Makes the site's own outbound block <paramref name="ips"/>, whether or not it blocks the public lists outbound: a
    /// Network List and a Block policy from every internal zone to External, created with the first address. With no
    /// addresses they stay, empty, while <paramref name="keep"/>, and are removed otherwise.
    /// </summary>
    Task<BlockTargetResult> SyncOutboundAsync(string? site, IReadOnlyList<string> ips, bool keep, CancellationToken cancellationToken) =>
        Task.FromResult(BlockTargetResult.Success(0));

    /// <summary>
    /// Narrows the site's blocklist policies to new connections where they still match every state.
    /// Returns how many it changed; 0 when gateway blocking is not set up.
    /// </summary>
    Task<int> EnsureSourcePoliciesNewOnlyAsync(string? site, CancellationToken cancellationToken);

    /// <summary>
    /// Makes the site's exception Allow policies match <paramref name="exceptions"/>, ahead of the public
    /// list Block policies; none when the list is empty. <paramref name="outbound"/> when the site blocks
    /// the lists outbound. Count is the policies held.
    /// </summary>
    Task<BlockTargetResult> SyncExceptionsAsync(string? site, IReadOnlyList<BlockingException> exceptions, bool outbound,
        CancellationToken cancellationToken);
}

/// <summary>One address or range for a gateway agent, with when it stops being blocked.</summary>
public sealed record GatewayAgentEntry(string Address, DateTime ExpiresAt);

/// <summary>
/// Gateway enforcement through the On-Site Agent running on a site's gateway: the agent keeps the set
/// in its own ipsets, so a change takes effect in seconds and never reprovisions the gateway.
/// </summary>
public interface IGatewayAgentBlocklist
{
    /// <summary>
    /// Sends the set to the site's capable gateway agents (null site = default) when they do not hold it
    /// yet: <paramref name="entries"/> (the site's own blocks) and <paramref name="feeds"/> (public list
    /// entries) are blocked as sources, <paramref name="outbound"/> as destinations, and
    /// <paramref name="exceptions"/> let traffic through the lists alone. Returns false when the site has no
    /// connected agent that can enforce it.
    /// </summary>
    bool Push(string? site, bool enabled, IReadOnlyList<GatewayAgentEntry> entries, IReadOnlyList<GatewayAgentEntry> outbound,
        string fingerprint, IReadOnlyList<GatewayAgentEntry>? feeds = null, IReadOnlyList<BlockingException>? exceptions = null);

    /// <summary>Whether a gateway agent of the site has applied <paramref name="fingerprint"/> with its rules in place.</summary>
    bool IsEnforcing(string? site, string fingerprint);

    /// <summary>
    /// Since when every connected gateway agent of the site has reported its rules in place without a break, or null
    /// when one has not, or has not applied <paramref name="fingerprint"/>.
    /// </summary>
    DateTime? EnforcingSince(string? site, string fingerprint) => null;

    /// <summary>What is wrong with the site's connected gateway agent, or null when nothing is.</summary>
    string? Problem(string? site, string fingerprint);

    /// <summary>Whether the site has a connected gateway agent that can enforce its set.</summary>
    bool HasGatewayAgent(string? site);

    /// <summary>Whether every connected gateway agent of the site enforces exceptions; true when it has none.</summary>
    bool EnforcesExceptions(string? site);

    /// <summary>
    /// What the site's gateway agents were last sent, counted per set; null when the site does not block through a
    /// connected gateway agent. The Security Audit checks the gateway holds it.
    /// </summary>
    GatewayAgentSent? LastSent(string? site) => null;
}

/// <summary>
/// The entries a gateway agent was last sent, per family. <see cref="FeedsSplit"/> false means the public lists went
/// into the block set (an agent without exceptions), so the feed counts are 0.
/// </summary>
public sealed record GatewayAgentSent(bool FeedsSplit, int BlockV4, int BlockV6, int OutV4, int OutV6, int FeedV4, int FeedV6);

/// <summary>A site's gateway, through <see cref="IGatewayBlocklistWriter"/>.</summary>
public sealed class GatewayBlockTarget(IGatewayBlocklistWriter writer, string? site) : IBlockTarget
{
    public BlockTargetKind Kind => BlockTargetKind.Gateway;
    public bool SyncEveryCycle => false;

    public Task<BlockTargetResult> SyncAsync(IReadOnlyList<ThreatBlock> desired, CancellationToken cancellationToken) =>
        writer.SyncMembersAsync(site, desired.Select(b => b.SourceIp).ToList(), cancellationToken);
}
