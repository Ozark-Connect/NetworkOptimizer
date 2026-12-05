using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Monitoring.Probes;
using NetworkOptimizer.Web.Services.Monitoring;
using NetworkOptimizer.Web.Services.Monitoring.IspHealth;
using NetworkOptimizer.Web.Services.Monitoring.PathLocalization;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring.PathLocalization;

/// <summary>
/// A monitored access hop's own series decides it on a trace (spec 5.3), and an elevated one makes the
/// verdict the access network. The series must be over baseline for a run of windows, not one stray window.
/// </summary>
public class PathEpisodeAnchorTests
{
    private static readonly IspHealthOptions Options = new();
    private static readonly DateTime T0 = new(2026, 10, 29, 0, 0, 0, DateTimeKind.Utc);

    private const string Gw = "192.168.1.1";
    private const string Access = "100.64.0.1";
    private const string Transit = "198.51.100.3";
    private const string Dest = "203.0.113.80";

    private static DateTime Feed(TargetDegradation t, DateTime from, TimeSpan span, double rtt, int lostPerBurst = 0)
    {
        var at = from;
        for (; at < from + span; at += TimeSpan.FromSeconds(15))
            t.Record(at, rtt, 5, 5 - lostPerBurst, () => false);
        return at;
    }

    private static TracerouteResult Round(double destMin) => new()
    {
        Target = new ProbeTarget(Dest, ProbeMode.Icmp),
        Vantage = ProbeVantage.Server,
        ModeUsed = ProbeMode.Icmp,
        Timestamp = DateTime.UtcNow,
        Reached = true,
        Hops = new[] { (Gw, 0.5), (Access, 2.7), (Transit, 10.0), (Dest, destMin) }
            .Select((h, i) => new TraceHop
            {
                HopNumber = i + 1,
                Address = h.Item1,
                Probes = 5,
                Responses = 5,
                RttMinMs = h.Item2,
                RttAvgMs = h.Item2 + 0.5,
                RttMaxMs = h.Item2 + 1
            }).ToList()
    };

    private static AsnLookup? AsnOf(string ip) => ip switch
    {
        Access => new AsnLookup(64500, "Access ISP"),
        Transit => new AsnLookup(64501, "Transit"),
        Dest => new AsnLookup(64502, "Destination"),
        _ => null
    };

    /// <summary>The degraded destination's verdict, with the access hop decided by its tracker as the watcher does.</summary>
    private static TargetVerdict Verdict(TargetDegradation accessSeries, DateTime openedAt)
    {
        var target = new TargetTraces("dest", "Destination", Dest, Enumerable.Range(0, 3).Select(_ => Round(45)).ToList(), Round(32));
        var v = PathTraceAnalyzer.Analyze(new[] { target }, Array.Empty<TargetTraces>(), AsnOf,
            ip => ip == Access ? PathEpisodeWatcher.MonitoredAnchor(accessSeries, openedAt) : null, Options,
            accessHops: new HashSet<string> { Access });
        return v.Targets.Single();
    }

    [Fact]
    public void OneLossyWindow_InALongEpisode_IsNotTheAccessNetwork()
    {
        var access = new TargetDegradation("access", Options);
        var opened = Feed(access, T0, TimeSpan.FromHours(2), 2.7);
        var now = Feed(access, opened, TimeSpan.FromHours(3), 2.7);
        now = Feed(access, now, TimeSpan.FromMinutes(5), 2.7, lostPerBurst: 1);
        Feed(access, now, TimeSpan.FromHours(3), 2.7);

        PathEpisodeWatcher.MonitoredAnchor(access, opened).Should().BeFalse();
        var v = Verdict(access, opened);
        v.AccessLayer.Should().BeFalse();
        v.Label.Should().NotContain("access network");
        v.Hops.Single(h => h.Address == Access).Elevated.Should().BeFalse();
    }

    [Fact]
    public void ASustainedRun_IsTheAccessNetwork()
    {
        var access = new TargetDegradation("access", Options);
        var opened = Feed(access, T0, TimeSpan.FromHours(2), 2.7);
        var now = Feed(access, opened, TimeSpan.FromHours(1), 2.7);
        Feed(access, now, TimeSpan.FromMinutes(20), 2.7, lostPerBurst: 1);

        var v = Verdict(access, opened);
        v.AccessLayer.Should().BeTrue();
        v.OnsetIp.Should().Be(Access);
        v.Label.Should().Contain("it is the access network, not a path");
    }
}
