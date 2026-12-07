using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.UniFi;

namespace NetworkOptimizer.Web.Services.Monitoring;

/// <summary>One WAN as the outage evaluator needs it: identity, label, role, and link state.</summary>
/// <param name="WanKey">Normalized interface key ("wan", "wan2").</param>
/// <param name="Label">Display label from <see cref="GatewayWanHelper.FormatWanLabel"/> ("Acme Fiber WAN2").</param>
/// <param name="TreatAsPrimary">
/// Whether outage severity should treat this WAN as the primary. True when the console said so
/// AND when nothing has ever said (unknown role must over-alert about the connection the site
/// actually uses, not stay quiet); false only when the console recorded another WAN as primary.
/// </param>
/// <param name="CarriesTraffic">
/// Whether this WAN is carrying user traffic right now, which is what outage severity turns on.
/// True for the primary, and true for every WAN on a load-balancing site: under load balancing
/// each WAN carries live sessions, so losing a non-primary one drops real traffic rather than
/// only redundancy. False only for an idle failover backup.
/// </param>
/// <param name="ConsoleUp">The console's link state for the WAN, when a console was reachable; null when unknown.</param>
internal sealed record WanOutageWanInfo(string WanKey, string Label, bool TreatAsPrimary, bool CarriesTraffic, bool? ConsoleUp);

/// <summary>A target's place in the persisted trace map.</summary>
internal sealed record WanOutageHopInfo(int Depth, IReadOnlySet<string> AncestorIps);

/// <summary>
/// Everything the WAN outage evaluator needs from the site's database, loaded as one snapshot
/// and cached by the evaluator. <see cref="HopsByTargetId"/> is keyed by
/// <c>MonitoringTarget.TargetId</c>; targets absent from it have no trace-map position.
/// <see cref="CarrierModemMacByWan"/> maps a WAN key to the UniFi cellular modem carrying it.
/// </summary>
internal sealed record WanOutageContext(
    string PrimaryWanKey,
    IReadOnlyDictionary<string, WanOutageWanInfo> Wans,
    IReadOnlyDictionary<string, WanOutageHopInfo> HopsByTargetId,
    IReadOnlyDictionary<string, string> AccessNeighborIpByWan,
    IReadOnlyDictionary<string, string>? CarrierModemMacByWan = null)
{
    public static readonly WanOutageContext Empty = new(
        GatewayWanHelper.DefaultWanKey,
        new Dictionary<string, WanOutageWanInfo>(),
        new Dictionary<string, WanOutageHopInfo>(),
        new Dictionary<string, string>());
}

/// <summary>
/// Loads the per-site WAN context the outage evaluator classifies against: WAN roles and labels
/// from <see cref="Storage.Models.WanProfile"/>, trace-map positions from
/// <see cref="Storage.Models.UpstreamDiscovery"/>, and each WAN's first-hop neighbor from
/// <see cref="Storage.Models.WanDiscoveryContext"/>. Reads the owning site's database directly
/// (the evaluator lives outside the ambient site scope), and consults the console's WAN link
/// state only for the default site, where the console connection is local; a missing console
/// just leaves the link state unknown, it never blocks evaluation.
/// </summary>
public class WanOutageContextSource
{
    private readonly SiteDbContextFactory _dbFactory;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<WanOutageContextSource> _logger;

    public WanOutageContextSource(SiteDbContextFactory dbFactory, IServiceScopeFactory scopeFactory,
        ILogger<WanOutageContextSource> logger)
    {
        _dbFactory = dbFactory;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    internal virtual async Task<WanOutageContext> LoadAsync(string siteSlug, IReadOnlyCollection<string> wanKeysInUse,
        CancellationToken ct = default)
    {
        var isDefault = siteSlug == SiteManagementService.DefaultSiteSlug;
        await using var db = _dbFactory.CreateForSite(siteSlug, isDefault);

        var profiles = await db.WanProfiles.AsNoTracking().ToListAsync(ct);
        var discoveryContexts = await db.WanDiscoveryContexts.AsNoTracking().ToListAsync(ct);
        var hopRows = await db.UpstreamDiscoveries.AsNoTracking()
            .Where(u => u.IsActive && u.MonitoringTargetId != null)
            .Select(u => new { u.MonitoringTargetId, u.HopNumber, u.AncestorHopIps })
            .ToListAsync(ct);
        var targetIdByDbId = await db.MonitoringTargets.AsNoTracking()
            .Select(t => new { t.Id, t.TargetId })
            .ToDictionaryAsync(t => t.Id, t => t.TargetId, ct);

        // The primary WAN owns every unstamped (legacy/hand-added) target. When no console has
        // ever recorded the role, the conventional first group is the documented guess.
        var primaryKey = profiles.FirstOrDefault(p => p.IsPrimary == true) is { } primary
            ? KeyFromGroup(primary.WanNetworkgroup)
            : GatewayWanHelper.DefaultWanKey;

        // Recorded per WAN but a site-wide fact, so any row that has an answer speaks for the site.
        var loadBalances = profiles.Any(p => p.SiteLoadBalances == true);

        var consoleUp = isDefault ? await TryGetConsoleLinkStatesAsync(ct) : null;

        // Every WAN we know about, from any source: profiles, discovery contexts, and the WAN
        // keys the live targets are stamped with (a WAN can have targets before its profile row).
        var wans = new Dictionary<string, WanOutageWanInfo>(StringComparer.OrdinalIgnoreCase);
        var allKeys = profiles.Select(p => KeyFromGroup(p.WanNetworkgroup))
            .Concat(discoveryContexts.Select(d => GatewayWanHelper.WanInterfaceKeyFromKey(d.WanInterface)))
            .Concat(wanKeysInUse.Select(GatewayWanHelper.WanInterfaceKeyFromKey))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var key in allKeys)
        {
            var profile = profiles.FirstOrDefault(p =>
                string.Equals(KeyFromGroup(p.WanNetworkgroup), key, StringComparison.OrdinalIgnoreCase));
            var index = GatewayWanHelper.WanIndexFromKey(key);
            // Only an explicit "another WAN is primary" makes a WAN non-primary; an unknown
            // role must over-alert about the connection the site may actually be using.
            var treatAsPrimary = profile?.IsPrimary != false;
            wans[key] = new WanOutageWanInfo(
                key,
                GatewayWanHelper.FormatWanLabel(profile?.Name, index, null, null),
                treatAsPrimary,
                // Load balancing puts traffic on every WAN, so a backup's outage is a real
                // service loss there, not just lost redundancy. Unknown reads as failover:
                // that is the conventional setup, and the primary is covered either way.
                treatAsPrimary || loadBalances,
                consoleUp != null && consoleUp.TryGetValue(key, out var up) ? up : null);
        }

        var hops = new Dictionary<string, WanOutageHopInfo>();
        foreach (var group in hopRows.GroupBy(r => r.MonitoringTargetId!.Value))
        {
            if (!targetIdByDbId.TryGetValue(group.Key, out var targetId)) continue;
            var depths = group.Where(r => r.HopNumber > 0).Select(r => r.HopNumber).ToList();
            var ancestors = group
                .SelectMany(r => (r.AncestorHopIps ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            hops[targetId] = new WanOutageHopInfo(depths.Count > 0 ? depths.Min() : int.MaxValue, ancestors);
        }

        var accessNeighbors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dc in discoveryContexts.Where(d => !string.IsNullOrEmpty(d.L2NeighborIp)))
            accessNeighbors[GatewayWanHelper.WanInterfaceKeyFromKey(dc.WanInterface)] = dc.L2NeighborIp!;

        return new WanOutageContext(primaryKey, wans, hops, accessNeighbors, CarrierModems(siteSlug));
    }

    private readonly ConcurrentDictionary<string, (DateTime At, IReadOnlyDictionary<string, string>? Map)> _carrierModems =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _carrierModemGate = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan CarrierModemTtl = TimeSpan.FromMinutes(5);
    // A console that was not connected is asked again sooner: it usually connects shortly after start-up.
    private static readonly TimeSpan CarrierModemMissTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CarrierModemReadTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The UniFi cellular modem carrying each WAN, keyed by WAN key, as last read from the site's
    /// console. Never await the console here: the evaluator runs on an agent's tunnel read loop,
    /// and a console request that travels back over that tunnel waits on the loop it is blocking.
    /// A stale or missing answer starts a background read that a later call picks up. Null until a
    /// read lands or while the console is not connected: no rollout then quiets that WAN's alert.
    /// </summary>
    internal virtual IReadOnlyDictionary<string, string>? CarrierModems(string siteSlug)
    {
        var hasCache = _carrierModems.TryGetValue(siteSlug, out var cached);
        if (!hasCache || DateTime.UtcNow - cached.At >= (cached.Map == null ? CarrierModemMissTtl : CarrierModemTtl))
            _ = RefreshCarrierModemsAsync(siteSlug);
        return hasCache ? cached.Map : null;
    }

    /// <summary>
    /// Reads the carrier modems for a site off the caller's thread (fired from
    /// <see cref="CarrierModems"/>). Single-flight per site. A read that fails keeps the last
    /// answer and still advances the timestamp, so a console that is down is not asked on every pass.
    /// </summary>
    private async Task RefreshCarrierModemsAsync(string siteSlug)
    {
        var gate = _carrierModemGate.GetOrAdd(siteSlug, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0)) return;
        try
        {
            // Leave the caller's thread before the first console call, which can complete inline.
            await Task.Yield();
            var map = _carrierModems.TryGetValue(siteSlug, out var cached) ? cached.Map : null;
            try
            {
                using var cts = new CancellationTokenSource(CarrierModemReadTimeout);
                using var scope = _scopeFactory.CreateScope();
                var registry = scope.ServiceProvider.GetRequiredService<SiteConnectionRegistry>();
                if (registry.TryGetExisting(siteSlug, out var connection)
                    && connection.IsConnected && connection.Client is { } client)
                {
                    var devices = await client.GetDevicesAsync(cts.Token);
                    var networks = (await connection.GetNetworksAsync(cts.Token)).Where(n => n.IsWan && n.Enabled);
                    map = CellularModemCarriers.ModemMacByWanGroup(devices, networks.Select(n => ((string?)n.WanNetworkgroup, n.LanTunnelWanDevice)))
                        .ToDictionary(kv => KeyFromGroup(kv.Key), kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "WAN carrier modems unavailable for outage context; continuing without them");
            }
            _carrierModems[siteSlug] = (DateTime.UtcNow, map);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The console's per-WAN link state for the default site, via the cached
    /// <see cref="MonitoringPathView"/> WAN summary. Null (unknown) whenever the console is not
    /// connected or the read fails - the outage verdict never depends on it, it only lets the
    /// notification say "the console reports the link down" instead of describing an outage.
    /// </summary>
    private async Task<Dictionary<string, bool>?> TryGetConsoleLinkStatesAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var pathView = scope.ServiceProvider.GetRequiredService<MonitoringPathView>();
            var wans = await pathView.GetWansAsync(ct);
            return wans.ToDictionary(
                w => GatewayWanHelper.WanInterfaceKeyFromKey(w.WanInterface),
                w => w.Up,
                StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WAN link state unavailable for outage context; continuing without it");
            return null;
        }
    }

    private static string KeyFromGroup(string wanNetworkgroup) =>
        GatewayWanHelper.WanInterfaceKeyFromKey(wanNetworkgroup.ToLowerInvariant());
}
