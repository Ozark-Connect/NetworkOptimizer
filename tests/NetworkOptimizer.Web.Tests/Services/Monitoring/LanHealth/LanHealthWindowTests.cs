using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

public class LanHealthWindowTests
{
    private static readonly DateTime Now = new(2026, 1, 20, 12, 34, 0, DateTimeKind.Utc);
    private static readonly DateTime Hour = new(2026, 1, 20, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Earliest = Now.AddDays(-90);

    [Fact]
    public void ALiveWindow_RunsThroughTheHourInProgress()
    {
        var w = new LanHealthWindow(48);
        w.IsPast.Should().BeFalse();
        w.EndAt(Now).Should().Be(Hour.AddHours(1));
        w.StartAt(Now).Should().Be(Hour.AddHours(-47));
    }

    [Fact]
    public void Shift_StepsHalfAWindow_AndComesBackToLive()
    {
        var back = new LanHealthWindow(168).Shift(true, Now, Earliest);
        back.Should().Be(new LanHealthWindow(168, Hour.AddHours(1 - 84)));
        back.Shift(false, Now, Earliest).Should().Be(new LanHealthWindow(168));
        new LanHealthWindow(168).Shift(false, Now, Earliest).Should().Be(new LanHealthWindow(168));
    }

    [Fact]
    public void Shift_StopsAtTheFirstStoredHour()
    {
        var earliest = Now.AddDays(-9);
        var w = new LanHealthWindow(168).Shift(true, Now, earliest);
        w.StartAt(Now).Should().Be(Hour.AddDays(-9));
        w.Shift(true, Now, earliest).Should().Be(w);
        // Less history than the window: it stays live rather than starting before the data.
        new LanHealthWindow(168).Shift(true, Now, Now.AddDays(-2)).Should().Be(new LanHealthWindow(168));
    }

    [Fact]
    public void Between_WidensToWholeHours()
    {
        LanHealthWindow.Between(Hour.AddDays(-5).AddMinutes(20), Hour.AddDays(-4).AddMinutes(10), Now, Earliest)
            .Should().Be(new LanHealthWindow(25, Hour.AddDays(-4).AddHours(1)));
        LanHealthWindow.Between(Hour.AddDays(-5), Hour.AddDays(-4), Now, Earliest).Should().Be(new LanHealthWindow(24, Hour.AddDays(-4)));
    }

    [Fact]
    public void Between_ReachingNow_IsLive()
    {
        LanHealthWindow.Between(Hour.AddHours(-10), Now, Now, Earliest).Should().Be(new LanHealthWindow(11));
        LanHealthWindow.Between(Hour.AddHours(-10), Now.AddDays(3), Now, Earliest).Should().Be(new LanHealthWindow(11));
        LanHealthWindow.Between(Now.AddDays(1), Now.AddDays(3), Now, Earliest).Should().Be(new LanHealthWindow(1));
    }

    [Fact]
    public void Between_HoldsToTheStoredHoursAndTheLongestRead()
    {
        LanHealthWindow.Between(Now.AddDays(-200), Hour.AddDays(-85), Now, Earliest)!.Value.StartAt(Now).Should().Be(Hour.AddDays(-90));
        LanHealthWindow.Between(Now.AddDays(-80), Hour.AddDays(-10), Now, Earliest).Should().Be(new LanHealthWindow(LanHealthWindow.MaxHours, Hour.AddDays(-10)));
        LanHealthWindow.Between(Hour, Hour, Now, Earliest).Should().BeNull();
        LanHealthWindow.Between(Hour, Hour.AddHours(-1), Now, Earliest).Should().BeNull();
    }

    [Fact]
    public void Bounded_ClampsWhatCameFromOutside()
    {
        new LanHealthWindow(100_000).Bounded(Now).Should().Be(new LanHealthWindow(LanHealthWindow.MaxHours));
        new LanHealthWindow(0, Now.AddDays(1)).Bounded(Now).Should().Be(new LanHealthWindow(1));
        new LanHealthWindow(24, Now.AddDays(-400)).Bounded(Now).StartAt(Now).Should().Be(Hour.AddDays(-90));
    }

    [Theory]
    [InlineData(24, 1)]
    [InlineData(48, 1)]
    [InlineData(168, 3)]
    [InlineData(336, 6)]
    [InlineData(720, 12)]
    public void Bucket_KeepsTheTimelineToAbout60Columns(int hours, int bucketHours)
    {
        var bucket = new LanHealthWindow(hours).Bucket;
        bucket.Should().Be(TimeSpan.FromHours(bucketHours));
        (hours / bucket.TotalHours).Should().BeLessThanOrEqualTo(60);
    }

    [Theory]
    [InlineData(24, "24h")]
    [InlineData(48, "48h")]
    [InlineData(60, "60h")]
    [InlineData(72, "3d")]
    [InlineData(168, "7d")]
    [InlineData(190, "8d")]
    [InlineData(720, "30d")]
    public void RangeLabel_NamesTheSpan(int hours, string label) => LanHealthEngine.RangeLabel(hours).Should().Be(label);

    [Fact]
    public void APastWindow_LeavesOutTheLinksSpeedNow_AndKeepsItsDrops()
    {
        var link = new LinkRecord
        {
            Id = "sw-ap", Kind = LinkKind.FabricWired, SpeedMbps = 1000, ClientsBehind = 5, DevicesBehind = 1,
            Upstream = new LinkEnd { DeviceMac = "aa:bb:cc:dd:ee:01", DeviceName = "Switch", PortIdx = 1 },
            Downstream = new LinkEnd { DeviceMac = "aa:bb:cc:dd:ee:02", DeviceName = "AP" },
        };
        var from = Hour.AddDays(-10);
        var rows = Enumerable.Range(0, 24).Select(i =>
        {
            var h = from.AddHours(i);
            var drops = Enumerable.Range(0, 3).Select(n => new LinkIncident { Start = h.AddMinutes(5 + n), End = h.AddMinutes(5 + n).AddSeconds(3), Kind = IncidentKind.Drop }).ToList();
            return new LanHealthLinkHour
            {
                LinkId = link.Id, HourStart = h, Kind = (int)link.Kind, SpeedMinMbps = 2500, SpeedMaxMbps = 2500, Drops = 3,
                IncidentsJson = LanHealthIncidentJson.Serialize(drops),
            };
        }).ToList();
        LanHealthReport Build(bool past) => LanHealthReportBuilder.Build([link], new Dictionary<string, List<LanHealthLinkHour>> { [link.Id] = rows },
            new Dictionary<string, List<LanHealthLinkHour>>(), [], false, null, FindingText.Utc, from, from.AddHours(24), past: past);

        Build(false).Findings.Should().Contain(f => f.Detector == Detectors.SpeedDownshift);
        Build(true).Findings.Should().NotContain(f => f.Detector == Detectors.SpeedDownshift).And.Contain(f => f.Detector == Detectors.LinkDrops);
    }
}
