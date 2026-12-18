using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;
using static NetworkOptimizer.Storage.Services.MonitoringInfluxClient;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>
/// Which incidents take a speed test out of the norm comparison, and the per-test receive error check that decides
/// whether an hour-wide Error burst does.
/// </summary>
public class LanHealthSpeedTestMarkingTests
{
    private const string GatewayMac = "aa:bb:cc:00:00:01";
    private const string SwitchMac = "aa:bb:cc:00:00:02";
    private static readonly DateTime Hour = new(2026, 1, 1, 20, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime TestAt = Hour.AddMinutes(43);

    private static LinkSpeedTest Test(bool errorsDuring = false, int durationSeconds = 10) =>
        new(TestAt, 9000, 8100, 0, "10000|3|ServerToDevice|4|False", "ServerToDevice", 9800, 9900, false,
            DurationSeconds: durationSeconds, ErrorsDuring: errorsDuring);

    private static LinkIncident HourWide(IncidentKind kind) => new() { Start = Hour, End = Hour.AddHours(1), Kind = kind };

    private static LinkIncident At(IncidentKind kind, DateTime at) => new() { Start = at, End = at.AddSeconds(5), Kind = kind };

    [Fact]
    public void DiscardBurst_NeverMarks_ATestAtLineRateMakesItsOwn()
    {
        LanHealthReportBuilder.MarksSpeedTest(HourWide(IncidentKind.DiscardBurst), Test(errorsDuring: true)).Should().BeFalse();
    }

    [Fact]
    public void ErrorBurst_WithoutErrorsDuringTheTest_DoesNotMark()
    {
        LanHealthReportBuilder.MarksSpeedTest(HourWide(IncidentKind.ErrorBurst), Test(errorsDuring: false)).Should().BeFalse();
    }

    [Fact]
    public void ErrorBurst_WithErrorsDuringTheTest_Marks()
    {
        LanHealthReportBuilder.MarksSpeedTest(HourWide(IncidentKind.ErrorBurst), Test(errorsDuring: true)).Should().BeTrue();
    }

    [Fact]
    public void ErrorBurst_InAnotherHour_DoesNotMark()
    {
        var earlier = new LinkIncident { Start = Hour.AddHours(-2), End = Hour.AddHours(-1), Kind = IncidentKind.ErrorBurst };
        LanHealthReportBuilder.MarksSpeedTest(earlier, Test(errorsDuring: true)).Should().BeFalse();
    }

    [Fact]
    public void ExplainedIncident_NeverMarks()
    {
        var drop = At(IncidentKind.Drop, TestAt);
        drop.Explained = ExplainReason.DeviceRebooted;
        LanHealthReportBuilder.MarksSpeedTest(drop, Test()).Should().BeFalse();
    }

    [Theory]
    [InlineData(IncidentKind.Drop)]
    [InlineData(IncidentKind.Relink)]
    [InlineData(IncidentKind.Outage)]
    [InlineData(IncidentKind.LossBurst)]
    [InlineData(IncidentKind.SpeedChange)]
    public void TimedIncident_WithinAMinute_Marks(IncidentKind kind)
    {
        LanHealthReportBuilder.MarksSpeedTest(At(kind, TestAt.AddSeconds(-30)), Test()).Should().BeTrue();
    }

    [Fact]
    public void TimedIncident_TenMinutesAway_DoesNotMark()
    {
        LanHealthReportBuilder.MarksSpeedTest(At(IncidentKind.Drop, TestAt.AddMinutes(-10)), Test()).Should().BeFalse();
    }

    [Fact]
    public void Span_CoversBothDirectionsOfAMergedResult_AMinuteBefore_AndTwoAfter()
    {
        var (start, end) = Test(durationSeconds: 10).Span;
        start.Should().Be(TestAt.AddSeconds(-70));
        end.Should().Be(TestAt.AddSeconds(130));
    }

    [Fact]
    public void Span_ReachesAPortTableReadingNinetySecondsAfterTheTest()
    {
        // The UniFi port table can show a test's errors at the second inform after it ends.
        var (_, end) = Test(durationSeconds: 10).Span;
        end.Should().BeOnOrAfter(TestAt.AddSeconds(10 + 89));
    }

    // ---- ReceiveErrorsRose reads the same counter per end as the hourly Error burst ----

    private static LinkRecord Trunk() => new()
    {
        Id = $"{GatewayMac}|5-{SwitchMac}|9",
        Kind = LinkKind.FabricWired,
        Upstream = new LinkEnd { DeviceMac = GatewayMac, DeviceName = "Gateway", DeviceType = DeviceType.Gateway, PortIdx = 5, IfName = "eth4", PortName = "Port 5" },
        Downstream = new LinkEnd { DeviceMac = SwitchMac, DeviceName = "Switch", DeviceType = DeviceType.Switch, PortIdx = 9, IfName = "Port 9" },
        SpeedMbps = 10000,
        FullDuplex = true,
    };

    private static PortFieldStats Rise(string mac, string ifName, string portId, string field, double first, double last) =>
        new(TestAt, mac, ifName, portId, field, first, last, Math.Min(first, last), Math.Max(first, last), null);

    private static bool Rose(params PortFieldStats[] ports) =>
        LanHealthEvidenceBuilder.ReceiveErrorsRose(Trunk(), ports, new Dictionary<(string, string), int>());

    [Fact]
    public void GatewayPortTableErrorsRising_Rose()
    {
        Rose(Rise(GatewayMac, "eth4", "pt:5", InfluxFieldNames.PortRxErrors, 3, 4)).Should().BeTrue();
    }

    [Fact]
    public void GatewaySnmpErrorsIn_IsNeverRead()
    {
        Rose(Rise(GatewayMac, "eth4", "eth4", "errors_in", 3, 9)).Should().BeFalse();
    }

    [Fact]
    public void SwitchEndErrorsInRising_Rose()
    {
        Rose(Rise(SwitchMac, "Port 9", "9", "errors_in", 0, 2)).Should().BeTrue();
    }

    [Fact]
    public void FlatCounters_DidNotRise()
    {
        Rose(Rise(GatewayMac, "eth4", "pt:5", InfluxFieldNames.PortRxErrors, 4, 4),
            Rise(SwitchMac, "Port 9", "9", "errors_in", 2, 2)).Should().BeFalse();
    }

    [Fact]
    public void AnotherPortsErrors_AreNotThisLinks()
    {
        Rose(Rise(GatewayMac, "eth2", "pt:3", InfluxFieldNames.PortRxErrors, 0, 5)).Should().BeFalse();
    }
}
