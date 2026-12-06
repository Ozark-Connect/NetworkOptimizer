using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Monitoring;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

/// <summary>
/// A path-end host's rows on the other WANs, which Pause and Resume in Latency Targets offer to change
/// with it; transit and access hops never pair up.
/// </summary>
public class PathEndTwinsTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private int _id;

    private MonitoringTarget Row(string address, string wan, MonitoringTargetType type = MonitoringTargetType.InternetService,
        DiscoveryMethod? method = DiscoveryMethod.PathProxy, bool enabled = true, ProbeMode mode = ProbeMode.Icmp) => new()
    {
        Id = ++_id, TargetId = $"t{_id}", Name = "Host " + address, Address = address, TargetType = type,
        DiscoveryMethod = method, Enabled = enabled, ProbeMode = mode, WanInterface = wan,
    };

    [Fact]
    public void A_path_end_host_pairs_with_its_rows_on_other_wans_only()
    {
        var wan1 = Row("192.0.2.10", "wan");
        var wan2 = Row("192.0.2.10", "wan2");
        var otherHost = Row("192.0.2.11", "wan2");
        var tcp = Row("192.0.2.10", "wan2", method: null, mode: ProbeMode.Tcp);   // a hand-made target
        var removed = Row("192.0.2.10", "wan3");
        removed.HiddenAt = Now;

        PathEndTwins.Of(wan1, [wan1, wan2, otherHost, tcp, removed]).Should().Equal(wan2);
    }

    [Fact]
    public void A_transit_hop_never_pairs()
    {
        var wan1 = Row("198.51.100.1", "wan", MonitoringTargetType.Transit, DiscoveryMethod.DirectRouter);
        var wan2 = Row("198.51.100.1", "wan2", MonitoringTargetType.Transit, DiscoveryMethod.DirectRouter);

        PathEndTwins.Of(wan1, [wan1, wan2]).Should().BeEmpty();
    }

    [Fact]
    public void Pause_on_all_wans_records_the_persons_pause_on_every_row()
    {
        var wan1 = Row("192.0.2.10", "wan");
        var wan2 = Row("192.0.2.10", "wan2");
        var wan3 = Row("192.0.2.10", "wan3", enabled: false);   // already paused: left as it is

        var changed = MonitoringTargetService.SetEnabledOnAllWans(wan1, [wan1, wan2, wan3], enabled: false, "alice", Now);

        changed.Should().BeEquivalentTo([wan1, wan2]);
        foreach (var r in changed)
        {
            r.Enabled.Should().BeFalse();
            r.PauseOrigin.Should().Be(TargetPauseOrigin.User);
            r.PausedBy.Should().Be("alice");
        }
    }

    [Fact]
    public void Resume_on_all_wans_resumes_every_paused_row_and_holds_against_a_counter()
    {
        var wan1 = Row("192.0.2.10", "wan", enabled: false);
        wan1.MarkPaused(TargetPauseOrigin.User, "alice", null, Now);
        var wan2 = Row("192.0.2.10", "wan2", enabled: false);
        wan2.MarkPaused(TargetPauseOrigin.Unanswered, TargetPauseRecord.SystemActor, "no answer", Now);

        MonitoringTargetService.SetEnabledOnAllWans(wan1, [wan1, wan2], enabled: true, "alice", Now);

        wan1.Enabled.Should().BeTrue();
        wan2.Enabled.Should().BeTrue();
        wan2.ResumedOverOrigin.Should().Be(TargetPauseOrigin.Unanswered, "a person resumed over the counter, so it holds");
    }
}
