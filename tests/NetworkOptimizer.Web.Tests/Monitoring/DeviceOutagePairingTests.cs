using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Alerts.Models;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Monitoring.Probes;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services.ChangeControl;
using NetworkOptimizer.Web.Services.Monitoring;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

/// <summary>
/// One device outage seen by both the fabric target and UniFi's device state: one offline alert, and
/// the recovery that closes that alert, whichever path sees the device return first.
/// </summary>
public class DeviceOutagePairingTests
{
    private const string Mac = "aa:bb:cc:dd:ee:ff";
    private const int Disconnected = 0;
    private const int Connected = 1;
    private const int Upgrading = 4;

    private sealed class Site
    {
        public readonly CapturingBus Bus = new();
        private readonly MonitoringAlertEvaluator _targets;
        private readonly DeviceStateAlertEvaluator _devices;
        private readonly MonitoringTarget _target = new()
        {
            TargetId = "fabric-1", Name = "Device", Address = "192.0.2.10", Enabled = true,
            TargetType = MonitoringTargetType.Fabric, DeviceMac = Mac,
        };

        public Site(IServiceScopeFactory? stored = null)
        {
            var dedup = new DeviceOfflineDeduplicator();
            var transitions = new DeviceTransitionTracker();
            var wan = new WanOutageEvaluator(Bus, NullLogger<WanOutageEvaluator>.Instance,
                new WanOutageContextSource(null!, null!, NullLogger<WanOutageContextSource>.Instance));
            _targets = new MonitoringAlertEvaluator(Bus, NullLogger<MonitoringAlertEvaluator>.Instance,
                transitions, wan, dedup, scopeFactory: stored);
            _devices = new DeviceStateAlertEvaluator(Bus, transitions, dedup,
                NullLogger<DeviceStateAlertEvaluator>.Instance, scopeFactory: stored, fabric: _targets);
        }

        public string[] Events => Bus.Published.Select(e => e.EventType).ToArray();

        public async Task ProbeAsync(bool answers, int times = 3)
        {
            for (var i = 0; i < times; i++)
                await _targets.EvaluateAsync(_target, new PingProbeResult
                {
                    Target = new ProbeTarget(_target.Address, ProbeMode.Icmp), Vantage = ProbeVantage.Server,
                    Sent = 5, Received = answers ? 5 : 0, Timestamp = DateTime.UtcNow,
                });
        }

        public async Task UniFiAsync(int state, int times = 2)
        {
            for (var i = 0; i < times; i++)
                await _devices.EvaluateAsync(Mac, "Device", "192.0.2.10", DeviceType.Gateway, state, DateTime.UtcNow);
        }

        public Task RecoverAsync(bool probeFirst) => probeFirst
            ? Then(() => ProbeAsync(true), () => UniFiAsync(Connected))
            : Then(() => UniFiAsync(Connected), () => ProbeAsync(true));

        private static async Task Then(Func<Task> first, Func<Task> second)
        {
            await first();
            await second();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UniFiAnnouncedTheOutage_DeviceRecoveredClosesIt(bool probeRecoversFirst)
    {
        var site = new Site();
        await site.ProbeAsync(false, times: 1);
        await site.UniFiAsync(Disconnected);
        await site.ProbeAsync(false);

        await site.RecoverAsync(probeRecoversFirst);

        Assert.Equal(["device.offline", "device.recovered"], site.Events);
        // What Site Health reads: the outage has an end.
        var start = DateTime.UtcNow;
        var history = site.Bus.Published.Select((e, i) => new AlertHistoryEntry
        {
            EventType = e.EventType, DeviceId = e.DeviceId, TriggeredAt = start.AddMinutes(i),
        }).ToList();
        Assert.Equal(start.AddMinutes(1), ChangeIncidents.ConditionEnd(history[0], history));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TargetAnnouncedTheOutage_TargetRecoveredClosesIt(bool probeRecoversFirst)
    {
        var site = new Site();
        await site.ProbeAsync(false);
        await site.UniFiAsync(Disconnected);

        await site.RecoverAsync(probeRecoversFirst);

        Assert.Equal(["monitoring.target_offline", "monitoring.target_recovered"], site.Events);
    }

    [Fact]
    public async Task UniFiAnnouncedTheOutage_ThenUpgrading_StillCloses()
    {
        var site = new Site();
        await site.ProbeAsync(false, times: 1);
        await site.UniFiAsync(Disconnected);
        await site.ProbeAsync(false);

        await site.ProbeAsync(true);
        await site.UniFiAsync(Upgrading);
        await site.UniFiAsync(Connected);

        Assert.Equal(["device.offline", "device.recovered"], site.Events);
    }

    [Theory]
    [InlineData("device.offline", "device.recovered", true)]
    [InlineData("device.offline", "device.recovered", false)]
    [InlineData("monitoring.target_offline", "monitoring.target_recovered", true)]
    [InlineData("monitoring.target_offline", "monitoring.target_recovered", false)]
    public async Task OpenBeforeARestart_ClosedByItsOwnRecovery(string open, string recovery, bool probeRecoversFirst)
    {
        var site = new Site(OpenAlertTestScope.With(
            OpenAlertTestScope.Alert(open, Mac, TimeSpan.FromMinutes(5), context: ("target_id", "fabric-1"))));

        await site.RecoverAsync(probeRecoversFirst);

        Assert.Equal([recovery], site.Events);
    }

    /// <summary>Both alerts stored open (raised more than the window apart): each one gets its own recovery.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothAlertsOpen_BothClose(bool probeRecoversFirst)
    {
        var site = new Site(OpenAlertTestScope.With(
            OpenAlertTestScope.Alert("monitoring.target_offline", Mac, TimeSpan.FromMinutes(20), context: ("target_id", "fabric-1")),
            OpenAlertTestScope.Alert("device.offline", Mac, TimeSpan.FromMinutes(10))));

        await site.RecoverAsync(probeRecoversFirst);

        Assert.Equal(["device.recovered", "monitoring.target_recovered"], site.Events.Order());
    }

    /// <summary>A second outage gets no recovery left over from the first.</summary>
    [Fact]
    public async Task SecondOutageInsideTheWindow_PublishesNoUnpairedRecovery()
    {
        var site = new Site();
        await site.ProbeAsync(false);
        await site.ProbeAsync(true);
        await site.ProbeAsync(false);
        await site.ProbeAsync(true);

        Assert.Equal(["monitoring.target_offline", "monitoring.target_recovered"], site.Events);
    }
}
