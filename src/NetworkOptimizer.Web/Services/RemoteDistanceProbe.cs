using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Monitoring.Probes;
using NetworkOptimizer.Threats.Blocking;
using NetworkOptimizer.Web.Services.Monitoring;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Measures how far a flagged address is from a site, from the site's own network: its gateway agent, else its
/// other agent, or this server where it measures for the site. A site with none of them gets no answer.
/// </summary>
public sealed class RemoteDistanceProbe : IRemoteDistanceProbe
{
    // Anycast resolvers with an instance near almost every network: the site's own access latency.
    private static readonly string[] NearbyV4 = ["1.1.1.1", "8.8.8.8"];
    private static readonly string[] NearbyV6 = ["2606:4700:4700::1111", "2001:4860:4860::8888"];

    private const int ProbeCount = 3;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan KeepFor = TimeSpan.FromHours(1);
    // The console's alerts are handled one after another inside threat collection, so a burst must not hold it up.
    private const int MaxPerWindow = 10;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    private readonly AgentTunnelRegistry _registry;
    private readonly AgentProbeService _agentProbe;
    private readonly LocalProbeExecutor _local;
    private readonly SiteAgentCoverage _coverage;
    private readonly ILogger<RemoteDistanceProbe> _logger;
    private readonly ConcurrentDictionary<string, (double? ExtraMs, DateTime At)> _measured = new();
    private readonly Dictionary<string, Queue<DateTime>> _recent = new();

    public RemoteDistanceProbe(AgentTunnelRegistry registry, AgentProbeService agentProbe, LocalProbeExecutor local,
        SiteAgentCoverage coverage, ILogger<RemoteDistanceProbe> logger)
    {
        _registry = registry;
        _agentProbe = agentProbe;
        _local = local;
        _coverage = coverage;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<double?> ExtraRttMsAsync(string? site, string address, int port, string protocol, CancellationToken ct)
    {
        if (!IPAddress.TryParse(address, out var ip)) return null;
        var slug = string.IsNullOrEmpty(site) ? SiteManagementService.DefaultSiteSlug : site;
        var now = DateTime.UtcNow;
        foreach (var old in _measured.Where(kv => now - kv.Value.At > KeepFor).Select(kv => kv.Key).ToList())
            _measured.TryRemove(old, out _);
        var key = $"{slug}|{ip}";
        if (_measured.TryGetValue(key, out var known)) return known.ExtraMs;
        var (executor, onGateway) = Vantage(slug);
        if (executor == null || !Admit(slug, now)) return null;

        var modes = new List<ProbeTarget> { new(address, ProbeMode.Icmp) };
        // Cloud servers mostly drop ping, so the flagged port is tried too, from the gateway only: a connection from
        // a host behind it passes CyberSecure and would raise the same alert again.
        if (onGateway && port is > 0 and <= 65535 && protocol.Equals("tcp", StringComparison.OrdinalIgnoreCase))
            modes.Add(new(address, ProbeMode.Tcp, port));

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Deadline);
        var nearby = ip.AddressFamily == AddressFamily.InterNetworkV6 ? NearbyV6 : NearbyV4;
        var baseline = FirstRttAsync(executor, nearby.Select(a => new ProbeTarget(a, ProbeMode.Icmp)), deadline.Token);
        var remote = FirstRttAsync(executor, modes, deadline.Token);
        await Task.WhenAll(baseline, remote);
        ct.ThrowIfCancellationRequested();

        var extra = Extra(await remote, await baseline);
        // No nearby answer is a fault on the site's side, not a fact about the address: measured again next time.
        if (await baseline != null) _measured[key] = (extra, now);
        _logger.LogInformation("Distance from {Site} to {Address}: {Remote} ms, nearby {Nearby} ms", slug, address,
            (await remote)?.ToString("F0") ?? "no answer", (await baseline)?.ToString("F0") ?? "no answer");
        return extra;
    }

    /// <summary>The remote round trip past the nearby one, never negative; null when either did not answer.</summary>
    internal static double? Extra(double? remoteMs, double? nearbyMs) =>
        remoteMs is { } r && nearbyMs is { } n ? Math.Max(0, r - n) : null;

    private (IProbeExecutor? Executor, bool OnGateway) Vantage(string slug)
    {
        var agents = _registry.GetForSite(slug).Where(c => !c.IsStale).ToList();
        if (agents.FirstOrDefault(c => c.OnGateway == true) is { } gateway)
            return (new AgentProbeExecutor(_agentProbe, slug, _logger, gateway.AgentId), true);
        if (!_coverage.AgentOwnsPathMeasurement(slug)) return (_local, false);
        return agents.Count > 0 ? (new AgentProbeExecutor(_agentProbe, slug, _logger), false) : (null, false);
    }

    private bool Admit(string slug, DateTime now)
    {
        lock (_recent)
        {
            if (!_recent.TryGetValue(slug, out var recent)) _recent[slug] = recent = new Queue<DateTime>();
            while (recent.Count > 0 && now - recent.Peek() > Window) recent.Dequeue();
            if (recent.Count >= MaxPerWindow) return false;
            recent.Enqueue(now);
            return true;
        }
    }

    // The best round trip of the first target to answer, or null when none does before the deadline.
    private async Task<double?> FirstRttAsync(IProbeExecutor executor, IEnumerable<ProbeTarget> targets, CancellationToken ct)
    {
        var pending = targets.Select(t => RttAsync(executor, t, ct)).ToList();
        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending);
            if (await done is { } rtt) return rtt;
            pending.Remove(done);
        }
        return null;
    }

    private async Task<double?> RttAsync(IProbeExecutor executor, ProbeTarget target, CancellationToken ct)
    {
        try
        {
            var result = await executor.PingAsync(target, ProbeCount, TimeSpan.FromSeconds(1), ct).WaitAsync(ct);
            return result.Received > 0 ? result.RttMinMs : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Distance probe to {Target} failed", target);
            return null;
        }
    }
}
