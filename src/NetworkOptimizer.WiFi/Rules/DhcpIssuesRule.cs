using System.Collections.Concurrent;
using NetworkOptimizer.WiFi.Helpers;
using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.WiFi.Rules;

/// <summary>
/// Rule that detects clients without IP addresses, indicating DHCP issues
/// such as pool exhaustion or server unreachability.
/// A client counts only after it has gone without an IP for <see cref="Grace"/>: a restarted UniFi
/// Network application lists its clients before it has learned their IPs again.
/// </summary>
public class DhcpIssuesRule : IWiFiOptimizerRule
{
    /// <summary>
    /// How long a client must stay without an IP before it counts. After a Network application update,
    /// clients have gone over ten minutes without one.
    /// </summary>
    internal static readonly TimeSpan Grace = TimeSpan.FromMinutes(15);

    /// <summary>A sighting older than this starts the clock again: the gap says nothing about the time between.</summary>
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(30);

    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, (DateTimeOffset First, DateTimeOffset Last)> _withoutIp =
        new(StringComparer.OrdinalIgnoreCase);

    public DhcpIssuesRule() : this(TimeProvider.System) { }

    internal DhcpIssuesRule(TimeProvider time) => _time = time;

    public string RuleId => "WIFI-DHCP-ISSUES-001";

    public HealthIssue? Evaluate(WiFiOptimizerContext ctx)
    {
        var now = _time.GetUtcNow();
        foreach (var (mac, seen) in _withoutIp)
            if (now - seen.Last > StaleAfter) _withoutIp.TryRemove(mac, out _);

        if (ctx.Clients.Count == 0)
            return null;

        // Connected but no DHCP lease, for at least the grace period
        var clientsWithoutIp = new List<WirelessClientSnapshot>();
        foreach (var c in ctx.Clients)
        {
            if (!c.IsAuthorized) continue;
            if (!string.IsNullOrEmpty(c.Ip)) { _withoutIp.TryRemove(c.Mac, out _); continue; }
            var seen = _withoutIp.AddOrUpdate(c.Mac, (now, now), (_, s) => (s.First, now));
            if (now - seen.First >= Grace) clientsWithoutIp.Add(c);
        }

        if (clientsWithoutIp.Count == 0)
            return null;

        return new HealthIssue
        {
            Severity = HealthIssueSeverity.Warning,
            Dimensions = { HealthDimension.ClientSatisfaction },
            Title = "DHCP Issues Detected",
            Class = HealthIssueClass.Measured,
            Key = HealthIssueKeys.For(RuleId),
            Description = $"{clientsWithoutIp.Count} client(s) connected but failed to get an IP address. " +
                "This typically indicates connectivity issues such as weak signal or interference.",
            AffectedClientMac = clientsWithoutIp.Count == 1 ? clientsWithoutIp[0].Mac : null,
            Recommendation = "If these clients have good signal, check that the network's DHCP range isn't full. " +
                "In UniFi Network: Settings > Networks > (Network) > DHCP Range.",
            ScoreImpact = -10,
            ShowOnOverview = false
        }.WithLinks(clientsWithoutIp.Take(5).Select(c => new IssueLink(c.Name, IssueLinks.ClientPerformance(c.Mac)))
            .Concat(clientsWithoutIp.Count > 5
                ? new[] { new IssueLink($"+{clientsWithoutIp.Count - 5} more", IssueLinks.Clients()) }
                : Array.Empty<IssueLink>()));
    }
}
