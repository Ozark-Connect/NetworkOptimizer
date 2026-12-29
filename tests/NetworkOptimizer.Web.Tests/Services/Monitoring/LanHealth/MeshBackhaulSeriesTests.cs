using FluentAssertions;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using NetworkOptimizer.WiFi.Models;
using Xunit;
using Row = NetworkOptimizer.Storage.Services.MonitoringInfluxClient.MeshUplinkWindow;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

public class MeshBackhaulSeriesTests
{
    private static readonly DateTime From = new(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly Dictionary<string, double> Parent = new() { ["na"] = -41, ["6e"] = -56 };

    private static LinkRecord Link(LinkKind kind, string? radio = "na", int? channel = null) => new()
    {
        Id = "mesh", Kind = kind, MeshRadio = radio, MeshChannel = channel,
        Upstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:10" },
        Downstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:20" },
    };

    private static IReadOnlyList<MeshBackhaulLine> Build(LinkRecord link, params Row[] rows) =>
        MeshBackhaulSeries.Build(link, rows, From, From.AddHours(3), Hour);

    [Fact]
    public void EachEndsLine_IsWhatItSends_ReadAtTheOtherEnd()
    {
        var lines = Build(Link(LinkKind.FabricMeshMlo),
            new Row(From, 0, "na", false, 1_900_000, 2_100_000, -43, Parent),
            new Row(From, 1, "6e", false, 4_400_000, 1_600_000, -55, Parent),
            new Row(From, -1, null, false, 6_300_000, 3_700_000, -43, Parent));

        lines.Select(l => (l.Band, l.FromChild)).Should().Equal(
            (RadioBand.Band6GHz, false), (RadioBand.Band6GHz, true), (RadioBand.Band5GHz, false), (RadioBand.Band5GHz, true));
        lines[0].SpeedBps[0].Value.Should().Be(1_600_000_000, "the child's receive rate is what the parent sends");
        lines[0].SignalDbm[0].Value.Should().Be(-55, "the parent's signal is heard at the child");
        lines[1].SpeedBps[0].Value.Should().Be(4_400_000_000);
        lines[1].SignalDbm[0].Value.Should().Be(-56, "the child's signal is heard at the parent");
    }

    [Fact]
    public void AWindowWithNoReading_OrALinkThatChangedBand_IsAGap()
    {
        var lines = Build(Link(LinkKind.FabricMeshMlo),
            new Row(From, 0, "na", false, 1_900_000, 2_100_000, -43, Parent),
            new Row(From.AddHours(1), 0, "6e", true, 3_000_000, 3_000_000, -50, Parent),
            new Row(From.AddHours(2), -1, null, false, 6_300_000, 3_700_000, -43, Parent));

        lines.Should().HaveCount(2).And.OnlyContain(l => l.Band == RadioBand.Band5GHz);
        lines[0].SpeedBps.Select(p => p.Value).Should().Equal(2_100_000_000, null, null);
        lines[0].SpeedBps.Select(p => p.At).Should().Equal(From, From.AddHours(1), From.AddHours(2));
    }

    [Theory]
    [InlineData("na", null, RadioBand.Band5GHz)]
    [InlineData(null, 6, RadioBand.Band2_4GHz)]
    [InlineData(null, 40, RadioBand.Band5GHz)]
    [InlineData(null, null, RadioBand.Unknown)]
    public void ASingleRadioUplink_UsesItsOwnFields(string? radio, int? channel, RadioBand band)
    {
        var lines = Build(Link(LinkKind.FabricMesh, radio, channel), new Row(From, -1, null, false, 720_000, 650_000, -60, new Dictionary<string, double>()));

        lines.Should().HaveCount(2).And.OnlyContain(l => l.Band == band);
        lines[1].SignalDbm.Should().OnlyContain(p => p.Value == null, "the parent reported nothing");
    }

    [Fact]
    public void ZeroReadings_DrawNothing() =>
        Build(Link(LinkKind.FabricMesh), new Row(From, -1, null, false, 0, 0, 0, new Dictionary<string, double>())).Should().BeEmpty();

    [Theory]
    [InlineData(0.25, 2)]
    [InlineData(3, 2)]
    [InlineData(6, 5)]
    [InlineData(24, 10)]
    [InlineData(48, 10)]
    [InlineData(168, 60)]
    [InlineData(720, 360)]
    public void ADevicePageWindow_AveragesToSuitItsLength_NeverUnderTheReadingInterval(double hours, int minutes) =>
        MeshBackhaulSeries.Window(TimeSpan.FromHours(hours)).Should().Be(TimeSpan.FromMinutes(minutes));
}
