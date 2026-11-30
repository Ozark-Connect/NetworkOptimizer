using System.Collections.Concurrent;
using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services.Firmware;
using NetworkOptimizer.Web.Services.Monitoring;
using NetworkOptimizer.Web.Services.Monitoring.RebootReason;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

/// <summary>
/// A boot the device's own uptime confirms is recorded even when the probe finds no reason for it, as
/// Unknown: LAN Health and the chart see the reboot, no alert fires, and a later reason or UniFi Network
/// event replaces it.
/// </summary>
public class DeviceRebootUnknownRecordTests
{
    private const string Mac = "aa:bb:cc:dd:ee:ff";
    private const string Firmware = "7.5.10";

    private sealed class ScriptedProbe : DeviceRebootProbe
    {
        public ScriptedProbe() : base(null!, NullLogger<DeviceRebootProbe>.Instance) { }

        public Func<DeviceRebootProbeResult> Next { get; set; } = () => DeviceRebootProbeResult.Nothing;
        public int Calls;

        public override Task<DeviceRebootProbeResult> ProbeAsync(string deviceMac, string host, DeviceType deviceType,
            bool firmwareChanged, bool firmwareKnownUnchanged = false, bool trustDeviceClock = false,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(Next());
        }
    }

    private sealed record Written(string Category, string Summary, string Source, DateTime BootedAt, string? Firmware);

    private sealed class CapturingInflux : MonitoringInfluxClient
    {
        public CapturingInflux() : base(null!, null!, NullLogger<MonitoringInfluxClient>.Instance) { }

        public List<Written> Writes { get; } = [];
        public List<DeviceRebootPoint> Stored { get; } = [];

        public override Task WriteDeviceRebootAsync(string deviceMac, string deviceType, string category, string summary,
            string? detail, string source, DateTime bootedAt, string? firmwareVersion = null, int classifierVersion = 0)
        {
            lock (Writes) Writes.Add(new Written(category, summary, source, bootedAt, firmwareVersion));
            return Task.CompletedTask;
        }

        public override Task<IReadOnlyList<DeviceRebootPoint>> QueryDeviceRebootsInRangeAsync(DateTime from, DateTime to, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DeviceRebootPoint>>(Stored.Where(p => p.BootedAt >= from && p.BootedAt < to).ToList());
    }

    private readonly ScriptedProbe _probe = new();
    private readonly CapturingInflux _influx = new();
    private readonly CapturingBus _bus = new();
    private readonly DeviceRebootTracker _tracker;
    private readonly DateTime _bootedAt;

    public DeviceRebootUnknownRecordTests()
    {
        var now = DateTime.UtcNow;
        _bootedAt = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc).AddMinutes(-2);
        _tracker = new DeviceRebootTracker(_probe, _influx,
            new DeviceRebootAlertEvaluator(_bus, NullLogger<DeviceRebootAlertEvaluator>.Instance),
            NullLogger<DeviceRebootTracker>.Instance);
    }

    private static readonly DeviceRebootReason PowerLoss = new(RebootCategory.PowerLoss, "Power loss", "Power was removed",
        RebootReasonSource.ConsoleRebootLog);

    private long Uptime(DateTime now) => (long)(now - _bootedAt).TotalSeconds;

    /// <summary>The device answered over SSH: its /proc/uptime puts the boot where the sample did.</summary>
    private DeviceRebootProbeResult Answered(DeviceRebootReason? reason) => new(reason, Uptime(DateTime.UtcNow));

    /// <summary>One monitoring uptime sample for the current boot, then waits for the probe it starts.</summary>
    private async Task SampleAsync(int probesExpected)
    {
        var now = DateTime.UtcNow;
        _tracker.RecordUptimeSample(Mac, "Switch Access", DeviceType.Switch, "192.0.2.4", Uptime(now), Firmware, now);
        var inFlight = Field<ConcurrentDictionary<string, byte>>("_inFlight");
        var until = DateTime.UtcNow.AddSeconds(5);
        while ((_probe.Calls < probesExpected || !inFlight.IsEmpty) && DateTime.UtcNow < until)
            await Task.Delay(10);
        _probe.Calls.Should().Be(probesExpected);
    }

    /// <summary>The hourly re-probe, without waiting the hour.</summary>
    private void HourPasses() => Field<ConcurrentDictionary<string, DateTime>>("_lastProbeAttempt").Clear();

    private DeviceRebootReason? CurrentReason() => _tracker.GetReasonForReportedUptime(Mac, Uptime(DateTime.UtcNow), DateTime.UtcNow);

    private T Field<T>(string name) =>
        (T)typeof(DeviceRebootTracker).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_tracker)!;

    private void SetRecord(DateTime bootedAt, DeviceRebootReason? reason, string firmware = Firmware) =>
        Field<ConcurrentDictionary<string, DeviceRebootTracker.DeviceBootRecord>>("_records")[Mac.Replace(":", "")] =
            new DeviceRebootTracker.DeviceBootRecord(bootedAt, reason, firmware);

    [Fact]
    public async Task HappyPath_AReasonFound_IsStoredAndAlerted()
    {
        _probe.Next = () => Answered(PowerLoss);

        await SampleAsync(probesExpected: 1);

        var written = _influx.Writes.Should().ContainSingle().Subject;
        written.Should().BeEquivalentTo(new Written("PowerLoss", "Power loss", "ConsoleRebootLog", _bootedAt, Firmware),
            o => o.Excluding(w => w.BootedAt));
        written.BootedAt.Should().BeCloseTo(_bootedAt, TimeSpan.FromSeconds(2));
        _bus.Published.Should().ContainSingle();
        CurrentReason()!.Category.Should().Be(RebootCategory.PowerLoss);
    }

    [Fact]
    public async Task NoEvidence_ButTheDeviceAnswered_IsRecordedAsUnknown_WithoutAnAlert()
    {
        _probe.Next = () => Answered(null);

        await SampleAsync(probesExpected: 1);

        var written = _influx.Writes.Should().ContainSingle().Subject;
        written.Category.Should().Be("Unknown");
        written.Source.Should().Be("DeviceState");
        written.BootedAt.Should().BeCloseTo(_bootedAt, TimeSpan.FromSeconds(2));
        written.Firmware.Should().Be(Firmware, "Firmware Rollout's witness settles a step only on a boot naming its target version");
        _bus.Published.Should().BeEmpty();
        CurrentReason()!.Category.Should().Be(RebootCategory.Unknown);
    }

    [Fact]
    public async Task NoAnswer_RecordsNothing()
    {
        _probe.Next = () => DeviceRebootProbeResult.Nothing;

        await SampleAsync(probesExpected: 1);

        _influx.Writes.Should().BeEmpty("without the device's own uptime the boot is not confirmed");
        CurrentReason().Should().BeNull();
    }

    [Fact]
    public async Task ABootTheDeviceRefutes_RecordsNothing()
    {
        // An SNMP service restart: the device has been up for ten days.
        _probe.Next = () => new DeviceRebootProbeResult(null, (long)TimeSpan.FromDays(10).TotalSeconds);

        await SampleAsync(probesExpected: 1);

        _influx.Writes.Should().BeEmpty();
        _bus.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task AnUnknownBoot_IsProbedAgain_AndARepeatOfNothingWritesNothing()
    {
        _probe.Next = () => Answered(null);
        await SampleAsync(probesExpected: 1);

        HourPasses();
        await SampleAsync(probesExpected: 2);

        _influx.Writes.Should().ContainSingle();
        CurrentReason()!.Category.Should().Be(RebootCategory.Unknown);
    }

    [Fact]
    public async Task ASeededUnknownRecord_IsProbedAgain()
    {
        SetRecord(_bootedAt, DeviceRebootReason.Unknown(RebootReasonSource.DeviceState));
        _probe.Next = () => Answered(PowerLoss);

        await SampleAsync(probesExpected: 1);

        CurrentReason()!.Category.Should().Be(RebootCategory.PowerLoss);
    }

    [Fact]
    public async Task AReasonFoundLater_OverwritesTheUnknownPoint_AndAlerts()
    {
        _probe.Next = () => Answered(null);
        await SampleAsync(probesExpected: 1);

        _probe.Next = () => Answered(PowerLoss);
        HourPasses();
        await SampleAsync(probesExpected: 2);

        _influx.Writes.Should().HaveCount(2);
        _influx.Writes[1].Category.Should().Be("PowerLoss");
        _influx.Writes[1].BootedAt.Should().Be(_influx.Writes[0].BootedAt, "the reason replaces the Unknown point, not a second reboot beside it");
        _bus.Published.Should().ContainSingle();
    }

    [Fact]
    public async Task AUniFiRestartEvent_ReplacesARecentUnknown()
    {
        _probe.Next = () => Answered(null);
        await SampleAsync(probesExpected: 1);

        await _tracker.ApplyUniFiEventFallbackAsync(Mac, "EVT_SW_Restarted", "Admin", DateTime.UtcNow);

        CurrentReason()!.Category.Should().Be(RebootCategory.CommandedReboot);
        _influx.Writes.Should().HaveCount(2);
        _influx.Writes[1].Category.Should().Be("CommandedReboot");
        _influx.Writes[1].BootedAt.Should().Be(_influx.Writes[0].BootedAt);
    }

    [Fact]
    public async Task AUniFiRestartEvent_LeavesAnOldBootsUnknownAlone()
    {
        // The event is for a restart that has yet to show in the uptime, not the boot three hours ago.
        var oldBoot = DateTime.UtcNow.AddHours(-3);
        SetRecord(oldBoot, DeviceRebootReason.Unknown(RebootReasonSource.DeviceState));

        await _tracker.ApplyUniFiEventFallbackAsync(Mac, "EVT_SW_Restarted", "Admin", DateTime.UtcNow);

        _influx.Writes.Should().BeEmpty();
        _tracker.GetReasonForReportedUptime(Mac, (long)(DateTime.UtcNow - oldBoot).TotalSeconds, DateTime.UtcNow)!
            .Category.Should().Be(RebootCategory.Unknown);
    }

    [Fact]
    public async Task AUniFiRestartEvent_StillFillsABootWithNoRecord()
    {
        _probe.Next = () => DeviceRebootProbeResult.Nothing;
        await SampleAsync(probesExpected: 1);

        await _tracker.ApplyUniFiEventFallbackAsync(Mac, "EVT_SW_Restarted", null, DateTime.UtcNow);

        _influx.Writes.Should().ContainSingle().Which.Category.Should().Be("CommandedReboot");
    }

    [Fact]
    public async Task AProbeFindingNothing_KeepsTheUniFiEventsUnknown()
    {
        _probe.Next = () => DeviceRebootProbeResult.Nothing;
        await SampleAsync(probesExpected: 1);
        await _tracker.ApplyUniFiEventFallbackAsync(Mac, "EVT_SW_RestartedUnknown", null, DateTime.UtcNow);

        _probe.Next = () => Answered(null);
        HourPasses();
        await SampleAsync(probesExpected: 2);

        _influx.Writes.Should().ContainSingle().Which.Source.Should().Be("UniFiEvent");
        CurrentReason()!.Summary.Should().Be("Restarted, reason not reported");
    }

    [Fact]
    public async Task NetworkOptimizersOwnRestart_WithNoEvidence_IsRecordedAsIts()
    {
        _tracker.ExpectPlannedRestart(Mac, new PlannedRestart(RebootCategory.CommandedReboot,
            "Restarted by Network Optimizer, for Admin", _bootedAt.AddSeconds(-10), DateTime.UtcNow.AddMinutes(5)));
        _probe.Next = () => Answered(null);

        await SampleAsync(probesExpected: 1);

        _influx.Writes.Should().ContainSingle().Which.Category.Should().Be("CommandedReboot");
        CurrentReason()!.Detail.Should().Be("Restarted by Network Optimizer, for Admin");
    }

    /// <summary>A sample from a USW-Flex-Mini, which has no SSH; waits until <paramref name="writesExpected"/> writes land.</summary>
    private async Task SampleFlexMiniAsync(int writesExpected, string? host = "192.0.2.16")
    {
        var now = DateTime.UtcNow;
        _tracker.RecordUptimeSample(Mac, "Switch Office", DeviceType.Switch, host, Uptime(now), "2.1.6", now, model: "USMINI");
        var until = DateTime.UtcNow.AddSeconds(2);
        while (_influx.Writes.Count < writesExpected && DateTime.UtcNow < until)
            await Task.Delay(10);
        await Task.Delay(50);
    }

    [Fact]
    public async Task ADeviceWithNoSsh_IsRecordedAsUnknownFromItsUptime_WithoutAProbe()
    {
        await SampleFlexMiniAsync(writesExpected: 1);

        _probe.Calls.Should().Be(0);
        var written = _influx.Writes.Should().ContainSingle().Subject;
        written.Category.Should().Be("Unknown");
        written.BootedAt.Should().BeCloseTo(_bootedAt, TimeSpan.FromSeconds(2));
        written.Firmware.Should().Be("2.1.6");
        _bus.Published.Should().BeEmpty();
        CurrentReason()!.Category.Should().Be(RebootCategory.Unknown);
    }

    [Fact]
    public async Task ADeviceWithNoSsh_AndNoAddress_IsStillRecorded()
    {
        await SampleFlexMiniAsync(writesExpected: 1, host: null);

        _influx.Writes.Should().ContainSingle().Which.Category.Should().Be("Unknown");
    }

    [Fact]
    public async Task ADeviceWithNoSsh_IsRecordedOncePerBoot()
    {
        await SampleFlexMiniAsync(writesExpected: 1);
        HourPasses();
        await SampleFlexMiniAsync(writesExpected: 2);

        _influx.Writes.Should().ContainSingle();
    }

    [Fact]
    public async Task ADeviceWithNoSsh_SeededFromHistory_IsNotRewritten()
    {
        SetRecord(_bootedAt, DeviceRebootReason.Unknown(RebootReasonSource.DeviceState), firmware: "2.1.6");

        await SampleFlexMiniAsync(writesExpected: 1);

        _influx.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task ADeviceWithNoSsh_ThatNetworkOptimizerRestarted_IsRecordedAsIts()
    {
        _tracker.ExpectPlannedRestart(Mac, new PlannedRestart(RebootCategory.PowerCycle,
            "Power cycled by Network Optimizer, for Admin", _bootedAt.AddSeconds(-10), DateTime.UtcNow.AddMinutes(5)));

        await SampleFlexMiniAsync(writesExpected: 1);

        _influx.Writes.Should().ContainSingle().Which.Category.Should().Be("PowerCycle");
        CurrentReason()!.Detail.Should().Be("Power cycled by Network Optimizer, for Admin");
    }

    [Fact]
    public async Task ADeviceWithSsh_AndNoAddress_IsStillNotRecorded()
    {
        var now = DateTime.UtcNow;
        _tracker.RecordUptimeSample(Mac, "Switch Access", DeviceType.Switch, null, Uptime(now), Firmware, now);
        await Task.Delay(100);

        _probe.Calls.Should().Be(0);
        _influx.Writes.Should().BeEmpty("a model with SSH only records a boot its own uptime confirms");
    }

    [Fact]
    public async Task FirmwareRolloutWitness_SeesAnUnknownBootOnTheTargetVersion()
    {
        _influx.Stored.Add(new MonitoringInfluxClient.DeviceRebootPoint
        {
            DeviceMac = "aabbccddeeff", Category = "Unknown", Summary = "Reason unavailable", Source = "DeviceState",
            FirmwareVersion = Firmware, BootedAt = _bootedAt,
        });
        var witness = new InfluxRolloutRebootWitness(_influx, NullLogger<InfluxRolloutRebootWitness>.Instance);

        var booted = await witness.FirstBootSinceAsync(Mac, _bootedAt.AddMinutes(-5));

        booted.Should().NotBeNull();
        booted!.FirmwareVersion.Should().Be(Firmware);
        booted.BootedAt.Should().Be(_bootedAt);
    }
}
