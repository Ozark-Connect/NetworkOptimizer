using System.Text.Json;
using FluentAssertions;
using NetworkOptimizer.Threats.Models;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

/// <summary>The IP drill-down counts compacted rows by their occurrences.</summary>
public class ThreatIpDrilldownTests
{
    private const string Ip = "192.0.2.10";
    private static readonly DateTime T0 = new(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
    private int _id;

    private ThreatEvent Event(int minutes, string dst, int port, string sig, ThreatAction action, string src = Ip,
        string proto = "TCP", string? domain = null) => new()
    {
        Id = ++_id,
        Timestamp = T0.AddMinutes(minutes),
        SourceIp = src,
        DestIp = dst,
        DestPort = port,
        Protocol = proto,
        SignatureName = sig,
        Category = "test",
        Severity = 2,
        Action = action,
        Domain = domain,
        EventSource = EventSource.TrafficFlow
    };

    // Folds rows the way compaction does: same peer, port, signature, and action in one row.
    private static List<ThreatEvent> Compact(List<ThreatEvent> raw) => raw
        .GroupBy(e => (e.SourceIp, e.DestIp, e.DestPort, e.Protocol, e.SignatureName, e.Action, e.Domain))
        .Select(g =>
        {
            var first = g.OrderBy(e => e.Timestamp).First();
            first.Occurrences = g.Count();
            first.LastSeen = g.Count() > 1 ? g.Max(e => e.Timestamp) : null;
            return first;
        })
        .ToList();

    private List<ThreatEvent> Raw() =>
    [
        Event(1, "203.0.113.5", 443, "HTTPS out", ThreatAction.Blocked, domain: "example.com"),
        Event(2, "203.0.113.5", 443, "HTTPS out", ThreatAction.Blocked, domain: "example.com"),
        Event(3, "203.0.113.5", 443, "HTTPS out", ThreatAction.Blocked, domain: "example.com"),
        Event(4, "203.0.113.6", 80, "HTTP out", ThreatAction.Detected),
        Event(5, "203.0.113.6", 81, "HTTP out", ThreatAction.Detected),
        Event(6, "203.0.113.6", 81, "HTTP out", ThreatAction.Detected),
        Event(7, "203.0.113.7", 0, "ICMP", ThreatAction.Blocked, proto: "ICMP"),
        Event(8, Ip, 22, "SSH in", ThreatAction.Blocked, src: "198.51.100.9"),
        Event(40, Ip, 22, "SSH in", ThreatAction.Blocked, src: "198.51.100.9"),
    ];

    [Fact]
    public void Compacted_rows_give_the_same_drilldown_as_raw_rows()
    {
        var raw = ThreatDashboardService.BuildIpDrilldown(Ip, Raw());
        var compacted = Compact(Raw());
        compacted.Should().HaveCountLessThan(Raw().Count);

        var folded = ThreatDashboardService.BuildIpDrilldown(Ip, compacted);

        JsonSerializer.Serialize(folded).Should().Be(JsonSerializer.Serialize(raw));
        folded.TotalEvents.Should().Be(9);
        folded.BlockedCount.Should().Be(6);
        folded.AsSourceCount.Should().Be(7);
        folded.AsDestCount.Should().Be(2);
        folded.LastSeen.Should().Be(T0.AddMinutes(40));
    }
}
