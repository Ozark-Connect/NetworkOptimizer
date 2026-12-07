using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

public class AgentProbeResultSinkSnmpUnheardTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly UniFiDeviceResponse Switch = new() { Mac = "AA:BB:CC:DD:EE:FF" };

    private static MonitoringLiveStats LiveStats() => new(NullLogger<MonitoringLiveStats>.Instance, null!);

    [Fact]
    public void NeverHeardSwitch_IsNotUnheard_UntilTheHandoverGapPasses()
    {
        // Right after a restart the switch's batch may simply not have arrived yet.
        var since = new ConcurrentDictionary<string, DateTime>();
        var stats = LiveStats();

        AgentProbeResultSink.WhySnmpUnheard(since, "site", stats, Switch, T0).Should().BeNull();
        AgentProbeResultSink.WhySnmpUnheard(since, "site", stats, Switch, T0.AddMinutes(3)).Should().BeNull();
        AgentProbeResultSink.WhySnmpUnheard(since, "site", stats, Switch, T0.Add(PortTableCounterRecorder.HandoverGap))
            .Should().NotBeNull();
    }

    [Fact]
    public void SwitchHeardDuringTheWait_IsNeverUnheard()
    {
        var since = new ConcurrentDictionary<string, DateTime>();
        var stats = LiveStats();
        AgentProbeResultSink.WhySnmpUnheard(since, "site", stats, Switch, T0).Should().BeNull();

        stats.RecordSnmpSeen("aa:bb:cc:dd:ee:ff", T0.AddSeconds(20));
        AgentProbeResultSink.WhySnmpUnheard(since, "site", stats, Switch, T0.AddMinutes(4)).Should().BeNull();
    }

    [Fact]
    public void HeardSwitch_GoingQuietForTheGap_IsUnheard()
    {
        var since = new ConcurrentDictionary<string, DateTime>();
        var stats = LiveStats();
        stats.RecordSnmpSeen("aa:bb:cc:dd:ee:ff", T0);

        AgentProbeResultSink.WhySnmpUnheard(since, "site", stats, Switch, T0.AddMinutes(3)).Should().BeNull();
        AgentProbeResultSink.WhySnmpUnheard(since, "site", stats, Switch, T0.AddMinutes(5)).Should().NotBeNull();
    }

    [Fact]
    public void WaitIsPerSite()
    {
        var since = new ConcurrentDictionary<string, DateTime>();
        AgentProbeResultSink.WhySnmpUnheard(since, "a", LiveStats(), Switch, T0);
        AgentProbeResultSink.WhySnmpUnheard(since, "b", LiveStats(), Switch, T0.AddMinutes(10)).Should().BeNull();
    }
}
