using System.Collections.Concurrent;
using NetworkOptimizer.AgentProtocol;
using NetworkOptimizer.Threats.Blocking;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Sends Automatic Blocking's gateway set to the On-Site Agents running on each site's gateway, and
/// tracks what each one reports it has applied. The blocking cycle pushes every minute; a set goes
/// out when an agent does not hold it yet, when it connects, and every few minutes regardless, which
/// renews the public list entries' time to live. An agent with <see cref="DeltaCapability"/> that confirmed
/// the last set gets only what changed (an unchanged set is a few bytes), and one that reconnects already
/// holding the current set (after a server or agent restart) is not sent it again.
/// </summary>
public sealed class GatewayAgentBlocklist : IGatewayAgentBlocklist
{
    /// <summary>The capability string, shared by agent and server.</summary>
    public const string Capability = "gateway-blocklist";

    /// <summary>The agent takes the public lists in their own set, with exceptions to them.</summary>
    public const string ExceptionsCapability = "gateway-blocklist-exceptions";

    /// <summary>The agent takes a change against the set it confirmed, not only whole sets.</summary>
    public const string DeltaCapability = "gateway-blocklist-delta";

    private static readonly TimeSpan ResendEvery = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan AckWait = TimeSpan.FromMinutes(2);

    private readonly AgentTunnelRegistry _registry;
    private readonly ILogger<GatewayAgentBlocklist> _logger;
    // The set each site should hold, keyed by site slug.
    private readonly ConcurrentDictionary<string, Desired> _desired = new();
    // When each agent was last sent a set, and which one.
    private readonly ConcurrentDictionary<int, (string Fingerprint, DateTime At)> _sent = new();
    // What each agent last reported.
    private readonly ConcurrentDictionary<int, GatewayBlocklistStatus> _status = new();
    // Since when each agent's rules have been in place without a break.
    private readonly ConcurrentDictionary<int, DateTime> _enforcingSince = new();
    // The set each agent has yet to confirm, and since when it has confirmed none: resends do not restart the wait.
    private readonly ConcurrentDictionary<int, (string Fingerprint, DateTime Since)> _awaiting = new();
    // The set each delta-capable agent was last sent (or was found holding): the base of its next change.
    private readonly ConcurrentDictionary<int, Desired> _base = new();

    private sealed record Desired(bool Enabled, IReadOnlyList<GatewayAgentEntry> Entries, IReadOnlyList<GatewayAgentEntry> Outbound,
        string Fingerprint, IReadOnlyList<GatewayAgentEntry> Feeds, IReadOnlyList<BlockingException> Exceptions);

    // Resolved on first use, never injected: the collection service depends (through the list lookup)
    // on the blocking service, which depends on this one, and a constructor cycle hangs startup.
    private readonly IServiceProvider _services;

    public GatewayAgentBlocklist(AgentTunnelRegistry registry, ILogger<GatewayAgentBlocklist> logger, IServiceProvider services)
    {
        _registry = registry;
        _logger = logger;
        _services = services;
    }

    private static string Slug(string? site) => string.IsNullOrEmpty(site) ? SiteManagementService.DefaultSiteSlug : site;

    private List<AgentTunnelConnection> Capable(string slug) =>
        _registry.GetForSite(slug).Where(c => c.OnGateway == true && c.HasCapability(Capability) && !c.IsStale).ToList();

    public bool Push(string? site, bool enabled, IReadOnlyList<GatewayAgentEntry> entries, IReadOnlyList<GatewayAgentEntry> outbound,
        string fingerprint, IReadOnlyList<GatewayAgentEntry>? feeds = null, IReadOnlyList<BlockingException>? exceptions = null)
    {
        var slug = Slug(site);
        var desired = new Desired(enabled, entries, outbound, fingerprint, feeds ?? [], exceptions ?? []);
        _desired[slug] = desired;
        var agents = Capable(slug);
        var now = DateTime.UtcNow;
        foreach (var agent in agents)
        {
            var applied = _status.TryGetValue(agent.AgentId, out var status) && status.Fingerprint == fingerprint && status.Ok;
            var sent = _sent.TryGetValue(agent.AgentId, out var last);
            if (applied && sent && last.Fingerprint == fingerprint && now - last.At < ResendEvery) continue;
            // An unanswered send is repeated each cycle only after a minute's wait, not on every call.
            if (!applied && sent && last.Fingerprint == fingerprint && now - last.At < TimeSpan.FromSeconds(55)) continue;
            Send(agent, desired, now);
        }
        return agents.Count > 0;
    }

    // An agent whose last report was good still counts while a newer set is on its way: its ack lands
    // a second after the push, so requiring the current fingerprint would never count a busy site.
    public bool IsEnforcing(string? site, string fingerprint) =>
        Capable(Slug(site)).Any(agent => _status.TryGetValue(agent.AgentId, out var s) && s.Ok && s.HookPresent
            && (s.Fingerprint == fingerprint
                || (_sent.TryGetValue(agent.AgentId, out var sent) && sent.Fingerprint == fingerprint
                    && DateTime.UtcNow - sent.At < AckWait)));

    public DateTime? EnforcingSince(string? site, string fingerprint)
    {
        DateTime? latest = null;
        foreach (var agent in Capable(Slug(site)))
        {
            if (!_status.TryGetValue(agent.AgentId, out var s) || !_enforcingSince.TryGetValue(agent.AgentId, out var since)) return null;
            var confirmed = s.Fingerprint == fingerprint
                || (_awaiting.TryGetValue(agent.AgentId, out var awaited) && awaited.Fingerprint == fingerprint
                    && DateTime.UtcNow - awaited.Since < AckWait);
            if (!s.Ok || !s.HookPresent || !confirmed) return null;
            if (latest == null || since > latest) latest = since;
        }
        return latest;
    }

    public bool HasGatewayAgent(string? site) => Capable(Slug(site)).Count > 0;

    public bool EnforcesExceptions(string? site) => Capable(Slug(site)).All(c => c.HasCapability(ExceptionsCapability));

    public GatewayAgentSent? LastSent(string? site)
    {
        var slug = Slug(site);
        if (!_desired.TryGetValue(slug, out var desired) || !desired.Enabled || Capable(slug).Count == 0) return null;
        var now = DateTime.UtcNow;
        var split = EnforcesExceptions(slug);
        // Counted as the agent applies them: it refuses what is not a public range and files mapped IPv4 as IPv4.
        (int V4, int V6) Count(IEnumerable<GatewayAgentEntry> entries)
        {
            var live = entries.Where(e => e.ExpiresAt > now)
                .Select(e => NetworkOptimizer.Core.Helpers.BlocklistEntry.Canonical(e.Address))
                .OfType<(string Text, bool IsV6)>()
                .ToList();
            var v6 = live.Count(e => e.IsV6);
            return (live.Count - v6, v6);
        }
        var block = Count(split ? desired.Entries : desired.Entries.Concat(desired.Feeds));
        var outbound = Count(desired.Outbound);
        var feeds = split ? Count(desired.Feeds) : (V4: 0, V6: 0);
        return new GatewayAgentSent(split, block.V4, block.V6, outbound.V4, outbound.V6, feeds.V4, feeds.V6);
    }

    public string? Problem(string? site, string fingerprint)
    {
        var now = DateTime.UtcNow;
        foreach (var agent in Capable(Slug(site)))
        {
            if (_status.TryGetValue(agent.AgentId, out var s) && !s.Ok)
                return string.IsNullOrWhiteSpace(s.Error) ? "Blocklist not applied" : s.Error;
            if (s is { HookPresent: false })
                return "Rules not in place";
            var awaited = _sent.TryGetValue(agent.AgentId, out var sent) && now - sent.At >= AckWait;
            if (s?.Fingerprint != fingerprint && awaited)
                return "Not confirming the current blocklist";
        }
        return null;
    }

    /// <summary>
    /// Sends a newly connected gateway agent its site's set, if there is one yet. A delta-capable agent
    /// first reports what it holds; <see cref="OnStatus"/> decides then, so a current agent is not sent it again.
    /// </summary>
    public void OnAgentConnected(AgentTunnelConnection connection)
    {
        Forget(connection.AgentId);
        if (connection.OnGateway != true || !connection.HasCapability(Capability)) return;
        if (connection.HasCapability(DeltaCapability)) return;
        if (_desired.TryGetValue(connection.SiteSlug, out var desired))
            Send(connection, desired, DateTime.UtcNow);
    }

    public void OnAgentDisconnected(AgentTunnelConnection connection) => Forget(connection.AgentId);

    private void Forget(int agentId)
    {
        _sent.TryRemove(agentId, out _);
        _status.TryRemove(agentId, out _);
        _enforcingSince.TryRemove(agentId, out _);
        _awaiting.TryRemove(agentId, out _);
        _base.TryRemove(agentId, out _);
    }

    /// <summary>
    /// Hands the devices an agent saw trying to reach an outbound-blocked address to Threat Intelligence,
    /// which tags, de-duplicates, and alerts on them with the site's next collection.
    /// </summary>
    public void OnHits(AgentTunnelConnection connection, GatewayBlocklistHits hits)
    {
        // Only the agent that enforces the blocklist can have seen its drops; any other agent of the
        // site sending them would be writing Threat events and alerts it has no business raising.
        if (connection.OnGateway != true || !connection.HasCapability(Capability))
        {
            _logger.LogWarning("Ignored gateway blocklist hits from agent {Agent} ({Site}): not a gateway agent with the blocklist",
                connection.AgentName, connection.SiteSlug);
            return;
        }
        if (hits.Hits.Count == 0 || _services.GetService<NetworkOptimizer.Threats.ThreatCollectionService>() is not { } collection) return;
        var drops = hits.Hits
            .Where(h => !string.IsNullOrWhiteSpace(h.ClientIp) && !string.IsNullOrWhiteSpace(h.DestIp))
            .Select(h => new NetworkOptimizer.Threats.Models.ThreatEvent
            {
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(h.LastUnixMs).UtcDateTime,
                SourceIp = h.ClientIp,
                SourceMac = string.IsNullOrEmpty(h.ClientMac) ? null : h.ClientMac,
                DestIp = h.DestIp,
                DestPort = h.DestPort,
                Protocol = h.Protocol,
                Action = NetworkOptimizer.Threats.Models.ThreatAction.Blocked,
                EventSource = NetworkOptimizer.Threats.Models.EventSource.TrafficFlow,
                Direction = "outgoing",
                Category = PublicListContact.Category,
                SignatureName = "",
                InnerAlertId = $"gateway-agent:{h.ClientIp}:{h.DestIp}:{h.Protocol}:{h.DestPort}:{h.FirstUnixMs}",
            })
            .ToList();
        collection.QueueGatewayDrops(connection.SiteSlug, drops);
    }

    /// <summary>
    /// Hands an outbound IPS alert from a site's gateway agent to Automatic Blocking, which decides on it at
    /// once. Runs off the tunnel's read loop: deciding reads the database.
    /// </summary>
    public void OnIpsAlert(AgentTunnelConnection connection, IpsAlert alert)
    {
        // Only the gateway writes the threat log; an alert from any other agent is not one.
        if (connection.OnGateway != true || !connection.HasCapability(IpsAlertLine.Capability))
        {
            _logger.LogWarning("Ignored an IPS alert from agent {Agent} ({Site}): not a gateway agent relaying IPS alerts",
                connection.AgentName, connection.SiteSlug);
            return;
        }
        if (_services.GetService<ThreatBlockingService>() is not { } blocking) return;
        var site = connection.SiteSlug == SiteManagementService.DefaultSiteSlug ? null : connection.SiteSlug;
        var normalized = new IpsOutboundAlert
        {
            ClientIp = alert.ClientIp,
            ClientMac = string.IsNullOrEmpty(alert.ClientMac) ? null : alert.ClientMac,
            RemoteIp = alert.RemoteIp,
            RemotePort = alert.RemotePort,
            Protocol = alert.Protocol,
            SignatureId = alert.SignatureId,
            Signature = alert.Signature,
            Category = alert.Category,
            UbntCategory = alert.UbntCategory,
            Severity = alert.Severity,
            Confidence = alert.Confidence,
            AttackTargets = alert.AttackTargets.ToList(),
            Hostname = string.IsNullOrEmpty(alert.Hostname) ? null : alert.Hostname,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(alert.TimestampUnixMs).UtcDateTime,
            FromAgent = true,
        };
        _ = Task.Run(async () =>
        {
            try
            {
                await blocking.OnIpsOutboundAlertAsync(site, normalized, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "IPS alert from agent {Agent} ({Site}) failed", connection.AgentName, connection.SiteSlug);
            }
        });
    }

    /// <summary>Records an agent's report of what it applied.</summary>
    public void OnStatus(AgentTunnelConnection connection, GatewayBlocklistStatus status)
    {
        var deltaAgent = connection.OnGateway == true && connection.HasCapability(Capability) && connection.HasCapability(DeltaCapability);
        // An empty fingerprint is an agent that holds no set it can vouch for (none yet, or its lists did
        // not match a change's count). Nothing is recorded: it gets the whole set now.
        if (deltaAgent && status.Fingerprint.Length == 0)
        {
            _status.TryRemove(connection.AgentId, out _);
            _enforcingSince.TryRemove(connection.AgentId, out _);
            _base.TryRemove(connection.AgentId, out _);
            if (_desired.TryGetValue(connection.SiteSlug, out var whole))
                Send(connection, whole, DateTime.UtcNow);
            return;
        }
        var previous = _status.TryGetValue(connection.AgentId, out var p) ? p : null;
        _status[connection.AgentId] = status;
        var answered = _awaiting.TryGetValue(connection.AgentId, out var awaited) && awaited.Fingerprint == status.Fingerprint
            && _awaiting.TryRemove(connection.AgentId, out _);
        if (status is not { Ok: true, HookPresent: true })
            _enforcingSince.TryRemove(connection.AgentId, out _);
        // An agent reports unasked when it has just put missing rules back: they were not in place until now.
        else if (!answered || !_enforcingSince.ContainsKey(connection.AgentId))
            _enforcingSince[connection.AgentId] = DateTime.UtcNow;
        // The report a delta-capable agent sends on connect: answer it now rather than at the next cycle.
        if (deltaAgent && !_sent.ContainsKey(connection.AgentId) && _desired.TryGetValue(connection.SiteSlug, out var current))
            Send(connection, current, DateTime.UtcNow);
        if (!status.Ok)
            _logger.LogWarning("Gateway blocklist on agent {Agent} ({Site}) failed: {Error}", connection.AgentName, connection.SiteSlug, status.Error);
        else if (!status.HookPresent)
        {
            // An agent sent "off" tears its rules down and reports no hooks: that is the wanted state.
            if (!(_desired.TryGetValue(connection.SiteSlug, out var desired) && !desired.Enabled))
                _logger.LogWarning("Gateway blocklist on agent {Agent} ({Site}): its rules are not in place", connection.AgentName, connection.SiteSlug);
        }
        else if (previous?.Fingerprint != status.Fingerprint)
            _logger.LogInformation("Gateway blocklist on agent {Agent} ({Site}): {V4} IPv4 and {V6} IPv6 entries applied",
                connection.AgentName, connection.SiteSlug, status.V4Entries, status.V6Entries);
    }

    private static IEnumerable<GatewayBlockEntry> Wire(IEnumerable<GatewayAgentEntry> entries, DateTime now) => entries
        .Select(e => (e.Address, Ttl: (e.ExpiresAt - now).TotalSeconds))
        .Where(e => e.Ttl >= 1)
        .Select(e => new GatewayBlockEntry { Address = e.Address, TtlSeconds = (int)Math.Min(int.MaxValue, Math.Ceiling(e.Ttl)) });

    private static GatewayBlockException ToWire(BlockingException e)
    {
        var wire = new GatewayBlockException
        {
            Inbound = e.Direction == ExceptionDirection.Inbound,
            Device = e.Device ?? "",
            Address = e.Address ?? "",
            PortFrom = e.PortFrom ?? 0,
            PortTo = e.PortTo ?? 0,
        };
        wire.Protocols.AddRange(e.Protocols);
        return wire;
    }

    private void Send(AgentTunnelConnection agent, Desired desired, DateTime now)
    {
        _awaiting.AddOrUpdate(agent.AgentId, (desired.Fingerprint, now), (_, a) => (desired.Fingerprint, a.Since));
        if (agent.HasCapability(DeltaCapability) && agent.HasCapability(ExceptionsCapability) && desired.Enabled
            && _status.TryGetValue(agent.AgentId, out var status) && status.Ok)
        {
            // An agent that reconnected holding the current set (a server or agent restart) is its own base.
            if (!_base.ContainsKey(agent.AgentId) && status.Fingerprint == desired.Fingerprint)
                _base[agent.AgentId] = desired;
            if (_base.TryGetValue(agent.AgentId, out var held) && held.Enabled && held.Fingerprint == status.Fingerprint)
            {
                if (_registry.TrySend(agent.AgentId, new ServerMessage { GatewayBlocklist = Delta(held, desired, now) }))
                {
                    _sent[agent.AgentId] = (desired.Fingerprint, now);
                    _base[agent.AgentId] = desired;
                }
                else _awaiting.TryRemove(agent.AgentId, out _);
                return;
            }
        }
        var message = new GatewayBlocklistSet { Enabled = desired.Enabled, Fingerprint = desired.Fingerprint };
        message.Entries.AddRange(Wire(desired.Entries, now));
        message.Outbound.AddRange(Wire(desired.Outbound, now));
        // An agent before exceptions holds the public lists with the site's own blocks, and enforces none.
        if (agent.HasCapability(ExceptionsCapability))
        {
            message.FeedsSplit = true;
            message.Feeds.AddRange(Wire(desired.Feeds, now));
            message.Exceptions.AddRange(desired.Exceptions.Select(ToWire));
        }
        else
        {
            message.Entries.AddRange(Wire(desired.Feeds, now));
        }
        // gRPC's default receive limit is 4 MB, and agents before this release keep it: a larger set
        // drops the tunnel on every send. The agent keeps enforcing its last set instead.
        if (message.CalculateSize() > MaxSetBytes)
        {
            _status[agent.AgentId] = new GatewayBlocklistStatus
            {
                Fingerprint = desired.Fingerprint,
                Ok = false,
                HookPresent = true,
                Error = $"The blocklist is too large to send ({message.Entries.Count:N0} entries); turn off a public block list",
            };
            _logger.LogWarning("Gateway blocklist for agent {Agent} ({Site}) not sent: {Bytes:N0} bytes is over the tunnel's limit",
                agent.AgentName, agent.SiteSlug, message.CalculateSize());
            _sent[agent.AgentId] = (desired.Fingerprint, now);
            return;
        }
        if (_registry.TrySend(agent.AgentId, new ServerMessage { GatewayBlocklist = message }))
        {
            _sent[agent.AgentId] = (desired.Fingerprint, now);
            if (agent.HasCapability(DeltaCapability)) _base[agent.AgentId] = desired;
        }
        else _awaiting.TryRemove(agent.AgentId, out _);
    }

    /// <summary>
    /// The change from <paramref name="held"/> to <paramref name="next"/> for an agent holding
    /// <paramref name="held"/>: blocks and exceptions whole (a handful), the public list and outbound entries
    /// as what was added and removed, and the time to live every kept list entry now has.
    /// </summary>
    private static GatewayBlocklistSet Delta(Desired held, Desired next, DateTime now)
    {
        var message = new GatewayBlocklistSet
        {
            Enabled = true,
            Fingerprint = next.Fingerprint,
            BaseFingerprint = held.Fingerprint,
            FeedsSplit = true,
            ListTtlSeconds = ListTtl(next, now),
            FeedsCount = next.Feeds.Count,
            OutboundCount = next.Outbound.Count,
        };
        message.Entries.AddRange(Wire(next.Entries, now));
        message.Exceptions.AddRange(next.Exceptions.Select(ToWire));
        var (feedsAdded, feedsRemoved) = Changes(held.Feeds, next.Feeds);
        var (outAdded, outRemoved) = Changes(held.Outbound, next.Outbound);
        message.Feeds.AddRange(Wire(feedsAdded, now));
        message.FeedsRemoved.AddRange(feedsRemoved);
        message.Outbound.AddRange(Wire(outAdded, now));
        message.OutboundRemoved.AddRange(outRemoved);
        return message;
    }

    internal static (List<GatewayAgentEntry> Added, List<string> Removed) Changes(
        IReadOnlyList<GatewayAgentEntry> held, IReadOnlyList<GatewayAgentEntry> next)
    {
        var before = held.Select(e => e.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var after = next.Select(e => e.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (next.Where(e => !before.Contains(e.Address)).ToList(), held.Select(e => e.Address).Where(a => !after.Contains(a)).ToList());
    }

    // Every list entry carries the same expiry (now + the feed time to live), so the latest one is all of them.
    private static int ListTtl(Desired next, DateTime now)
    {
        var latest = next.Feeds.Concat(next.Outbound).Select(e => e.ExpiresAt).DefaultIfEmpty(now).Max();
        return (int)Math.Clamp(Math.Ceiling((latest - now).TotalSeconds), 0, int.MaxValue);
    }

    private const int MaxSetBytes = 3_500_000;
}
