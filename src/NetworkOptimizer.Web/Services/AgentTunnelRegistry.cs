using System.Collections.Concurrent;
using System.Threading.Channels;
using NetworkOptimizer.AgentProtocol;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Tracks live agent tunnel connections. Each connected agent gets an outbound
/// message channel that the tunnel handler drains to its gRPC response stream,
/// so any server code can push a message to a connected agent without touching
/// the stream directly. One connection per agent: a reconnect replaces (and
/// drops) the previous connection.
/// </summary>
public class AgentTunnelRegistry
{
    private readonly ConcurrentDictionary<int, AgentTunnelConnection> _connections = new();

    // Last time each agent had an open tunnel (stamped on connect and on drop).
    // Bridges the brief gap while a previously-connected tunnel reconnects, so a
    // real reconnect doesn't flap the online status - without letting a tunnel
    // that never connected count as live.
    private readonly ConcurrentDictionary<int, DateTime> _lastTunnelActivity = new();

    // Whether this server bound the agent tunnel listener. When it did, an agent
    // that only ever REST-heartbeats has a dead or unpublished tunnel (e.g. the
    // gRPC path isn't reverse-proxied) and its tunnel-dependent features are all
    // down, so heartbeat freshness alone must NOT read as online.
    private readonly bool _tunnelEnabled;

    // How long after a tunnel drops an agent still counts as live, covering the
    // agent's dial-out backoff so a genuine reconnect doesn't blink the status
    // offline. Sized just over the agent heartbeat interval (30s) plus a dial
    // attempt; a tunnel down longer than this is a real outage, not a reconnect.
    private static readonly TimeSpan TunnelReconnectGrace = TimeSpan.FromSeconds(75);

    // Reconnect times per agent, oldest first. A first connect after this server starts is not a
    // reconnect, so a server restart never makes every agent look unstable.
    private readonly ConcurrentDictionary<int, Queue<DateTime>> _reconnects = new();
    private const int MaxReconnectsKept = 32;

    // When each site last lost a registered tunnel, for WaitForReconnectAsync.
    private readonly ConcurrentDictionary<string, DateTime> _lastDropBySite = new();

    /// <summary>Window <see cref="IsUnstable"/> counts reconnects over.</summary>
    public static readonly TimeSpan UnstableWindow = TimeSpan.FromMinutes(15);

    /// <summary>Reconnects within <see cref="UnstableWindow"/> that mark a tunnel as unstable.</summary>
    public const int UnstableReconnects = 3;

    /// <summary>The usual cause of an unstable tunnel, shared by every surface that flags one.</summary>
    public const string UnstableCause = "A reverse proxy read timeout or keep-alive setting usually causes this.";

    /// <summary>The agent README's proxy settings, which is what fixes an unstable tunnel.</summary>
    public const string ReverseProxyHelpUrl =
        "https://github.com/Ozark-Connect/NetworkOptimizer/blob/main/src/NetworkOptimizer.Agent/README.md#reverse-proxy";

    /// <summary>The pinned agent connection help issue.</summary>
    public const string AgentConnectionHelpUrl = "https://github.com/Ozark-Connect/NetworkOptimizer/issues/1154";

    public AgentTunnelRegistry(AgentTunnelOptions tunnelOptions)
    {
        _tunnelEnabled = tunnelOptions.Enabled;
    }

    /// <summary>Registers a new live connection, displacing any stale one for the same agent.</summary>
    public AgentTunnelConnection Register(int agentId, string siteSlug, string agentName)
    {
        var connection = new AgentTunnelConnection(agentId, siteSlug, agentName);
        AgentTunnelConnection? displaced = null;
        _connections.AddOrUpdate(agentId, connection, (_, old) =>
        {
            displaced = old;
            return connection;
        });
        // The agent has abandoned the old stream, but a proxy may never pass that on to us.
        // Left running, its watchdog flags it stale 45s later and takes the console off the new one.
        displaced?.Drop();
        var now = DateTime.UtcNow;
        if (_lastTunnelActivity.ContainsKey(agentId))
        {
            var times = _reconnects.GetOrAdd(agentId, _ => new Queue<DateTime>());
            lock (times)
            {
                times.Enqueue(now);
                while (times.Count > MaxReconnectsKept) times.Dequeue();
            }
        }
        _lastTunnelActivity[agentId] = now;
        try
        {
            AgentConnected?.Invoke(agentId);
        }
        catch
        {
            // A subscriber's failure must never fail the tunnel's connect.
        }
        return connection;
    }

    /// <summary>
    /// Raised with the agent id when a tunnel connects or reconnects. The tunnel records the
    /// hello's version before it registers, so a handler reads the agent's current version.
    /// Raised on the tunnel's thread: handlers must return quickly and not throw.
    /// </summary>
    public event Action<int>? AgentConnected;

    /// <summary>
    /// Removes a connection if it is still the current one for its agent.
    /// A reconnect may already have replaced it; in that case this is a no-op.
    /// </summary>
    /// <returns>False when a newer connection had already replaced this one.</returns>
    public bool Unregister(AgentTunnelConnection connection)
    {
        connection.Complete();
        if (!IsCurrent(connection))
            return false;
        // Stamp the drop time so the reconnect grace is measured from when the
        // tunnel actually went away, not from when it first connected.
        var now = DateTime.UtcNow;
        _lastTunnelActivity[connection.AgentId] = now;
        // A tunnel reaped after going silent is an outage, not a reconnect: dials keep failing fast.
        if (!connection.IsStale) _lastDropBySite[connection.SiteSlug] = now;
        return ((ICollection<KeyValuePair<int, AgentTunnelConnection>>)_connections)
            .Remove(new KeyValuePair<int, AgentTunnelConnection>(connection.AgentId, connection));
    }

    /// <summary>
    /// When the site has no registered tunnel because one dropped within <paramref name="window"/>, waits
    /// until a tunnel registers or the window ends. True when the site has a tunnel at the end. A site that
    /// never had a tunnel, or lost it longer ago, returns at once, so a real outage still fails fast.
    /// </summary>
    public async Task<bool> WaitForReconnectAsync(string siteSlug, TimeSpan window, CancellationToken ct)
    {
        if (GetForSite(siteSlug).Count > 0) return true;
        if (!_lastDropBySite.TryGetValue(siteSlug, out var dropped)) return false;
        var deadline = dropped + window;
        while (true)
        {
            // One clock read: checking the deadline and then reading the clock again can leave a negative
            // delay, which Task.Delay throws on.
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return false;
            await Task.Delay(left < ReconnectPoll ? left : ReconnectPoll, ct);
            if (GetForSite(siteSlug).Count > 0) return true;
        }
    }

    private static readonly TimeSpan ReconnectPoll = TimeSpan.FromMilliseconds(200);

    /// <summary>Whether the agent holds an open tunnel, or lost one within <paramref name="window"/>.</summary>
    public bool ConnectedWithin(int agentId, TimeSpan window) =>
        IsConnected(agentId)
        || (_lastTunnelActivity.TryGetValue(agentId, out var last) && DateTime.UtcNow - last < window);

    /// <summary>Whether the agent currently holds an open tunnel.</summary>
    public bool IsConnected(int agentId) => _connections.ContainsKey(agentId);

    /// <summary>
    /// Whether this is still the agent's registered connection. A superseded one speaks for nothing:
    /// its silence or teardown says nothing about the tunnel that replaced it.
    /// </summary>
    public bool IsCurrent(AgentTunnelConnection connection) =>
        _connections.TryGetValue(connection.AgentId, out var current) && ReferenceEquals(current, connection);

    /// <summary>
    /// Whether an agent counts as online for status displays. An open tunnel is
    /// authoritative and instant. When this server offers no tunnel at all, a
    /// fresh REST heartbeat is the best signal and keeps the agent online. But
    /// when the server DOES offer a tunnel, a heartbeat-only agent has a dead or
    /// unpublished tunnel (e.g. the gRPC path isn't reverse-proxied) with every
    /// tunnel-dependent feature down - reporting it online off REST heartbeats
    /// alone would be dishonest - so only an open tunnel, or the brief grace
    /// while a previously-connected one reconnects, counts. The single definition
    /// every status surface (site dropdown, All Sites, Multi-Site settings)
    /// shares, so they can't disagree on what "online" means.
    /// </summary>
    public bool IsAgentLive(NetworkOptimizer.Storage.Models.SiteAgent agent)
    {
        if (IsConnected(agent.Id))
            return true;
        if (_tunnelEnabled)
            return _lastTunnelActivity.TryGetValue(agent.Id, out var last)
                && DateTime.UtcNow - last < TunnelReconnectGrace;
        return AgentEnrollmentService.IsOnline(agent.LastSeenAt);
    }

    /// <summary>How many times the agent's tunnel reconnected within <paramref name="window"/>.</summary>
    public int ReconnectsWithin(int agentId, TimeSpan window)
    {
        if (!_reconnects.TryGetValue(agentId, out var times))
            return 0;
        var since = DateTime.UtcNow - window;
        lock (times)
            return times.Count(t => t >= since);
    }

    /// <summary>
    /// Whether the agent's tunnel keeps dropping and reconnecting. A reconnect inside the grace
    /// never shows as offline, so this is the only signal for a proxy that severs the tunnel on a
    /// timer (a read timeout or keep-alive setting).
    /// </summary>
    public bool IsUnstable(int agentId) => ReconnectsWithin(agentId, UnstableWindow) >= UnstableReconnects;

    /// <summary>The reconnect count over <see cref="UnstableWindow"/>, then the usual cause.</summary>
    public string DescribeUnstable(int agentId) =>
        $"Reconnected {ReconnectsWithin(agentId, UnstableWindow)} times in the last {(int)UnstableWindow.TotalMinutes} minutes. {UnstableCause}";

    /// <summary>
    /// Whether we've heard from the agent recently by any means - open tunnel or a
    /// fresh REST heartbeat. Deliberately looser than <see cref="IsAgentLive"/>,
    /// which requires a working tunnel: this is the reachability signal used to
    /// pick a site's LAN speed-test target, since that test hits the agent's own
    /// nginx directly rather than the tunnel, so a heartbeat-only agent is still a
    /// candidate. It does NOT verify the agent actually hosts a speed test (LAN
    /// testing is an opt-in agent flag the server has no signal for yet); the
    /// resolver's on-gateway check is the only capability gate today.
    /// </summary>
    public bool IsReachable(NetworkOptimizer.Storage.Models.SiteAgent agent) =>
        IsConnected(agent.Id) || AgentEnrollmentService.IsOnline(agent.LastSeenAt);

    /// <summary>Live connections for a site (normally zero or one per agent).</summary>
    public List<AgentTunnelConnection> GetForSite(string siteSlug) =>
        _connections.Values.Where(c => c.SiteSlug == siteSlug).ToList();

    /// <summary>
    /// The connection a site-local dial (console, SSH, device endpoints) goes through: the site's
    /// first agent, as always, unless it has gone silent (or <paramref name="usable"/> rejects it)
    /// and another has not. A recovered agent takes new dials back as soon as it qualifies again.
    /// With nothing better, the first agent, so its caller still sees why it cannot dial.
    /// Null when the site has no agent.
    /// </summary>
    public AgentTunnelConnection? PickForSite(string siteSlug, Func<AgentTunnelConnection, bool>? usable = null)
    {
        var connections = GetForSite(siteSlug);
        return connections.FirstOrDefault(c => !c.IsStale && (usable == null || usable(c)))
            ?? connections.FirstOrDefault(c => !c.IsStale)
            ?? connections.FirstOrDefault();
    }

    /// <summary>Whether another of this connection's site agents is registered and not silent.</summary>
    public bool HasOtherLiveForSite(AgentTunnelConnection connection) =>
        GetForSite(connection.SiteSlug).Any(c => !ReferenceEquals(c, connection) && !c.IsStale);

    /// <summary>All live connections across sites.</summary>
    public List<AgentTunnelConnection> GetAll() => _connections.Values.ToList();

    /// <summary>
    /// Queues a message for a connected agent. Returns false when the agent has
    /// no open tunnel (callers treat that as "will get config on next connect").
    /// </summary>
    public bool TrySend(int agentId, ServerMessage message) =>
        _connections.TryGetValue(agentId, out var connection) && connection.TrySend(message);
}

/// <summary>One live agent tunnel. Created by the registry, drained by the tunnel handler.</summary>
public sealed class AgentTunnelConnection
{
    // Wait (not drop) when full: proxy byte streams ride this channel, and
    // dropping a frame would corrupt them. Proxy senders use SendAsync for
    // real backpressure; TrySend (config pushes) may fail when the channel is
    // full or completed, which is fine - the periodic refresh retries.
    private readonly Channel<ServerMessage> _outbound = Channel.CreateBounded<ServerMessage>(
        new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.Wait });

    internal AgentTunnelConnection(int agentId, string siteSlug, string agentName)
    {
        AgentId = agentId;
        SiteSlug = siteSlug;
        AgentName = agentName;
        ConnectedAt = DateTime.UtcNow;
        LastMessageAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Port this agent serves its LAN speed test page on, as announced in its hello. Zero for an
    /// agent old enough not to say, which the callers read as the 3000 those agents serve. Lives on
    /// the connection rather than the agent row because it only means anything while the agent is
    /// connected - a target is never composed for an offline one.
    /// </summary>
    public int SpeedTestPort { get; internal set; }

    /// <summary>
    /// Whether this agent serves a LAN speed test page, as it stated in its hello. Null for an
    /// agent that does not say, which leaves the server to work it out as it always has.
    /// </summary>
    public bool? ServesSpeedTest { get; internal set; }

    /// <summary>
    /// Whether this agent can bind a probe to a source address or interface, as it stated in its
    /// hello. Null for an agent old enough not to say, which the interface-bind offer reads as no:
    /// a bind an agent cannot honor fails every probe that depends on it.
    /// </summary>
    public bool? SupportsSourceBind { get; internal set; }

    /// <summary>
    /// Every address this agent's host holds, as the agent reported it. Empty from an agent that
    /// predates the field, where <see cref="LanIp"/> alone is all there is.
    /// </summary>
    public IReadOnlyList<string> LocalIps { get; internal set; } = Array.Empty<string>();

    /// <summary>
    /// Whether this agent runs on the site's gateway, as its installer recorded and its hello
    /// reported. NULL is an agent (or an agent.json) predating the flag, and the ONLY value that
    /// sends the server to the IP-correlation detector - true and false are both authoritative
    /// (#1108). Never collapse null to false: that would misclassify every pre-flag gateway
    /// install on its first upgraded hello.
    /// </summary>
    public bool? OnGateway { get; internal set; }

    /// <summary>
    /// When this connection, as the site's collector, was first sent its SNMP config; null until then, and
    /// again once it is pushed as a non-collector. The other agents keep polling until a grace has passed
    /// since it, so a handover overlaps rather than leaving a gap.
    /// </summary>
    public DateTime? CollectorSnmpSince { get; internal set; }

    /// <summary>As <see cref="CollectorSnmpSince"/>, for the site's primary-WAN and fabric probe targets.</summary>
    public DateTime? CollectorProbesSince { get; internal set; }

    /// <summary>The last probe config this agent was sent carried the site's primary-WAN and fabric targets.</summary>
    public bool HoldsSiteTargets { get; internal set; }

    /// <summary>The targets in the last probe config this agent was sent.</summary>
    public IReadOnlySet<string> ProbedTargetIds { get; internal set; } = new HashSet<string>();

    /// <summary>The targets left out of that config because the agent runs on the gateway they name.</summary>
    public IReadOnlySet<string> OwnGatewayTargetIds { get; internal set; } = new HashSet<string>();

    private long _probeIssued, _probeSent, _snmpIssued, _snmpSent;

    /// <summary>Numbers a probe push at its start, before it reads the registry.</summary>
    internal long BeginProbePush() => Interlocked.Increment(ref _probeIssued);

    /// <summary>
    /// False when a probe push that started later has already been sent: this one read an older registry
    /// and must not overwrite it.
    /// </summary>
    internal bool CommitProbePush(long seq) => Commit(ref _probeSent, seq);

    /// <summary>Numbers an SNMP push at its start.</summary>
    internal long BeginSnmpPush() => Interlocked.Increment(ref _snmpIssued);

    /// <summary>As <see cref="CommitProbePush"/>, for SNMP config.</summary>
    internal bool CommitSnmpPush(long seq) => Commit(ref _snmpSent, seq);

    private static bool Commit(ref long sent, long seq)
    {
        while (true)
        {
            var current = Volatile.Read(ref sent);
            if (seq < current) return false;
            if (Interlocked.CompareExchange(ref sent, seq, current) == current) return true;
        }
    }

    /// <summary>Feature capabilities from the hello (e.g. "conntrack-accounting"). Empty from older agents.</summary>
    public IReadOnlyList<string> Capabilities { get; internal set; } = Array.Empty<string>();

    /// <summary>The conntrack accounting capability string, shared by agent and server.</summary>
    public const string ConntrackCapability = "conntrack-accounting";

    /// <summary>Per-flow Live Traffic under a viewer's lease (agent: ConntrackRunner.LiveTrafficCapability).</summary>
    public const string LiveTrafficCapability = "live-traffic";

    /// <summary>Live DNS capture on the gateway (agent: DnsCapture.Capability).</summary>
    public const string LiveDnsCapability = "live-dns";

    /// <summary>Times connection handshakes for Live Traffic's round trips (agent: ConntrackEventSocket.Capability).</summary>
    public const string FlowLatencyCapability = "flow-latency";

    /// <summary>The UCI inform capture capability string, shared by agent and server.</summary>
    public const string UciInformCapability = "uci-inform";

    public bool HasCapability(string capability) =>
        Capabilities.Contains(capability, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Addresses to recognise this agent's host by: everything it reported, or the single address
    /// it chose when it reported nothing. Never empty of meaning - a caller can compare all of
    /// these without caring which agent version answered.
    /// </summary>
    public IReadOnlyList<string> HostAddresses =>
        LocalIps.Count > 0
            ? LocalIps
            : string.IsNullOrWhiteSpace(LanIp) ? Array.Empty<string>() : new[] { LanIp! };

    /// <summary>
    /// The LAN address this agent announced in its hello. Per connection rather than per site,
    /// which is what a multi-agent site needs: the enrollment registry answers with one agent's
    /// address for the whole site, so anything deciding about THIS agent - where its probes leave
    /// from, whether it is the box a target points at - has to ask the connection.
    /// </summary>
    public string? LanIp { get; internal set; }

    public int AgentId { get; }
    public string SiteSlug { get; }
    /// <summary>The agent's name; a rename updates it on the live connection.</summary>
    public string AgentName { get; internal set; }
    public DateTime ConnectedAt { get; }
    public DateTime LastMessageAt { get; internal set; }

    /// <summary>
    /// How long a tunnel may go silent before it counts as black-holed (agents
    /// heartbeat every 30s and the server re-pushes configs every 60s, so a
    /// healthy tunnel is never this quiet). A black-holed tunnel stays
    /// REGISTERED until the 90s watchdog reaps it, so every consumer that asks
    /// "is the agent there?" must use <see cref="IsStale"/> rather than mere
    /// registration - the proxy's open gate, the console connect/wait paths,
    /// and the config-refresh reconnect guard all share this single definition
    /// so they can't disagree about the dead-but-registered window.
    /// </summary>
    public static readonly TimeSpan StaleThreshold = TimeSpan.FromSeconds(45);

    /// <summary>True when nothing has arrived past <see cref="StaleThreshold"/>: dead-but-registered.</summary>
    public bool IsStale => DateTime.UtcNow - LastMessageAt > StaleThreshold;

    private readonly CancellationTokenSource _dropCts = new();

    /// <summary>Cancelled when the server force-drops this connection (license enforcement).</summary>
    internal CancellationToken DropToken => _dropCts.Token;

    /// <summary>
    /// Force-terminates the tunnel from the server side: cancels the handler's
    /// read/write loops and completes the outbound channel. The agent's own
    /// dial-out backoff governs reconnect attempts.
    /// </summary>
    internal void Drop()
    {
        try { _dropCts.Cancel(); } catch (ObjectDisposedException) { }
        Complete();
    }

    /// <summary>Server-to-agent messages awaiting the stream pump.</summary>
    internal ChannelReader<ServerMessage> Outbound => _outbound.Reader;

    internal bool TrySend(ServerMessage message) => _outbound.Writer.TryWrite(message);

    /// <summary>Queues with backpressure. False once the connection is torn down.</summary>
    internal async ValueTask<bool> SendAsync(ServerMessage message, CancellationToken ct)
    {
        try
        {
            await _outbound.Writer.WriteAsync(message, ct);
            return true;
        }
        catch (ChannelClosedException)
        {
            return false;
        }
    }

    internal void Complete() => _outbound.Writer.TryComplete();
}
