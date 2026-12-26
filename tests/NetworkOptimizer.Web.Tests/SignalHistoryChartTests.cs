using FluentAssertions;
using NetworkOptimizer.Web.Models;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

public class SignalHistoryChartTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static SignalHistoryEntry Reading(double seconds, int signal, string? band = "na") => new()
    {
        Timestamp = Start.AddSeconds(seconds),
        SignalDbm = signal,
        Band = band,
        Channel = 44,
        ApName = "AP1"
    };

    private static List<SignalHistoryEntry> Wave(int seconds, int step = 5) =>
        Enumerable.Range(0, seconds / step).Select(i => Reading(i * step, -60 + (int)(12 * Math.Sin(i * 0.37)) - i * 7 % 5)).ToList();

    [Theory]
    [InlineData(5)]
    [InlineData(30)]
    [InlineData(300)]
    public void OlderPointsStayPutAsTheWindowSlides(int slideSeconds)
    {
        var data = Wave(5400);
        List<SignalChartPoint> Window(double from) => SignalHistoryChart.Pick(
            data.Where(d => d.Timestamp >= Start.AddSeconds(from) && d.Timestamp < Start.AddSeconds(from + 3600)), 1, 60);

        var before = Window(600);
        var after = Window(600 + slideSeconds);

        // Inside both windows, two slots clear of either edge: a slot's pick reads its neighbors.
        var low = Start.AddSeconds(600 + slideSeconds + 180);
        var high = Start.AddSeconds(600 + 3600 - 180);
        List<long> Middle(List<SignalChartPoint> p) => p.Where(x => x.Timestamp >= low && x.Timestamp <= high).Select(x => x.X).ToList();
        Middle(before).Should().HaveCountGreaterThan(40).And.Equal(Middle(after));
    }

    [Fact]
    public void KeepsAboutTheTargetAndTheNewestReading()
    {
        var points = SignalHistoryChart.Pick(Wave(3600), 1, 60);

        points.Count.Should().BeInRange(55, 63);
        points[^1].Timestamp.Should().Be(Start.AddSeconds(3595));
        points.Select(p => p.X).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
    }

    [Fact]
    public void ABandChangeMeetsAtTheSwitch()
    {
        var points = SignalHistoryChart.Pick([Reading(0, -60), Reading(300, -61), Reading(600, -70, "ng"), Reading(900, -71, "ng")], 1, 60);

        points.Select(p => p.SignalOn("na")).Should().Equal(-60, -61, -70, null);
        points.Select(p => p.SignalOn("ng")).Should().Equal(null, null, -70, -71);
        points.Select(p => p.SignalOn("6e")).Should().OnlyContain(v => v == null);
    }

    [Fact]
    public void AShortStayOnAnotherBandSurvivesInACrowdedSlot()
    {
        var data = Wave(3600);
        data[400].Band = "ng";

        var points = SignalHistoryChart.Pick(data, 24, 60);

        // The return to 5 GHz is drawn in 2.4 GHz's color, never under a second 5 GHz line.
        var stay = points.FindIndex(p => p.Band == "ng");
        points[stay].Timestamp.Should().Be(data[400].Timestamp);
        points[stay + 1].Should().Match<SignalChartPoint>(p => p.Band == "ng" && p.SignalOn("na") == null);
        points[stay + 2].SignalOn("ng").Should().NotBeNull();
    }

    [Fact]
    public void AReadingWithNoBandTakesItsNeighbors()
    {
        SignalHistoryChart.Pick([Reading(0, -60, null), Reading(300, -61, "6e"), Reading(600, -62, null)], 1, 60)
            .Should().OnlyContain(p => p.Band == "6e" && p.LeftBand == null);
        SignalHistoryChart.Pick([Reading(0, -60, null)], 1, 60)
            .Should().ContainSingle().Which.SignalOn(null).Should().Be(-60);
    }

    [Fact]
    public void ALoadedRowGivesWayToTheLiveReadingsAroundIt()
    {
        var live = Enumerable.Range(0, 60).Select(i => Reading(100 + i * 5, -70)).ToList();
        live.RemoveAll(l => l.Timestamp > Start.AddSeconds(200) && l.Timestamp < Start.AddSeconds(320));

        var merged = SignalHistoryChart.Merge(
            [Reading(0, -50, "ng"), Reading(150, -50, "ng"), Reading(260, -50, "ng"), Reading(395, -50, "ng"), Reading(600, -50, "ng")],
            live, Start);

        // 150 and 395 sit among live readings; 260 sits in a pause in them.
        merged.Where(m => m.Band == "ng").Select(m => m.Timestamp).Should()
            .Equal(Start, Start.AddSeconds(260), Start.AddSeconds(600));
        merged.Select(m => m.Timestamp).Should().BeInAscendingOrder();
    }

    [Fact]
    public void AllKeepsEveryReading_AndPlotsAOneReadingStayTwice()
    {
        var points = SignalHistoryChart.All([Reading(0, -60), Reading(300, -70, "ng"), Reading(600, -61), Reading(900, -62)], 24);

        points.Select(p => (p.Timestamp - Start).TotalSeconds).Should().Equal(0, 300, 301, 600, 900);
        points[1].SignalOn("na").Should().Be(-70);
        points[2].SignalOn("na").Should().BeNull();
        points[3].SignalOn("ng").Should().Be(-61);
        points[4].SignalOn("ng").Should().BeNull();
    }

    [Fact]
    public void NoReadingsGiveNoPoints() => SignalHistoryChart.Pick([], 0, 60).Should().BeEmpty();

    [Fact]
    public void ARetryFigureCarriesToTheReadingsInItsWindow_OnTheSameRadioOnly()
    {
        SignalHistoryEntry With(double seconds, double? pct, string band = "na")
        {
            var entry = Reading(seconds, -60, band);
            (entry.ApMac, entry.TxRetryPct) = ("aa:bb:cc:dd:ee:01", pct);
            return entry;
        }
        var entries = new[] { With(-5, null), With(10, null), With(20, null, "ng"), With(30, 9), With(299, null), With(300, null) };

        SignalHistoryChart.CarryRetries(entries, [With(0, 4)], TimeSpan.FromMinutes(5));

        entries.Select(e => e.TxRetryPct).Should().Equal(null, 4, null, 9, 4, null);
    }

    [Fact]
    public void ACarriedRetryFigureKeepsItsOwnAge_AndGivesWayToTheRightOne()
    {
        SignalHistoryEntry With(double seconds, double? pct = null)
        {
            var entry = Reading(seconds, -60);
            (entry.ApMac, entry.TxRetryPct) = ("aa:bb:cc:dd:ee:01", pct);
            return entry;
        }
        var window = TimeSpan.FromMinutes(5);
        var live = new[] { With(290), With(310), With(420) };

        // Logged rows that were given the first bucket's figure sit seconds before the newer readings.
        var log = new[] { With(200), With(299) };
        SignalHistoryChart.CarryRetries(log, [With(0, 10)], window);
        SignalHistoryChart.CarryRetries(live, log, window);
        live.Select(e => e.TxRetryPct).Should().Equal(10, null, null);

        // The next load has the second bucket's figure, on a logged row only.
        log = [With(299), With(305)];
        SignalHistoryChart.CarryRetries(log, [With(0, 10), With(300, 50)], window);
        SignalHistoryChart.CarryRetries(live, log, window);
        live.Select(e => e.TxRetryPct).Should().Equal(10, 50, 50);

        // Readings that feed each other never stretch a figure past its window.
        var history = new List<SignalHistoryEntry> { With(0, 10) };
        for (var s = 5; s <= 600; s += 5)
        {
            history.Add(With(s));
            SignalHistoryChart.CarryRetries(history, history, window);
        }
        history.Count(e => e.TxRetryPct.HasValue).Should().Be(60);
    }

    private static (DateTime, DateTime)[] Offline(double from, double to) => [(Start.AddSeconds(from), Start.AddSeconds(to))];

    [Fact]
    public void AnOfflineStretchBreaksTheLineOnce_AndAQuietGapDoesNot()
    {
        // A quiet gap from 600 to 3,000. Then a disconnect at 3,400, with one late row before the real gap.
        var data = new[] { 0, 300, 600, 3000, 3300, 3600, 7200, 7500 }.Select(s => Reading(s, -60)).ToList();

        foreach (var points in new[] { SignalHistoryChart.All(data, 24, Offline(3400, 7100)), SignalHistoryChart.Pick(data, 24, 4, Offline(3400, 7100)) })
        {
            var gap = points.Should().ContainSingle(p => p.Signal == null).Subject;
            (gap.Timestamp - Start).TotalSeconds.Should().Be(5400);
            SignalHistoryChart.BandLines.Should().OnlyContain(b => gap.SignalOn(b.Band) == null);
            var at = points.IndexOf(gap);
            (points[at - 1].Timestamp - Start).TotalSeconds.Should().Be(3600);
            (points[at + 1].Timestamp - Start).TotalSeconds.Should().Be(7200);
        }
    }

    [Theory]
    [InlineData(610, 640)]    // a blip under a minute
    [InlineData(610, 700)]    // too little of the gap between two readings
    [InlineData(10, 1190)]    // readings ran on through it
    public void ADropTheReadingsDoNotShowLeavesTheLineJoined(double from, double to) =>
        SignalHistoryChart.All([Reading(0, -60), Reading(300, -60), Reading(600, -60), Reading(900, -60), Reading(1200, -60)], 24, Offline(from, to))
            .Should().OnlyContain(p => p.Signal != null);

    private static double[] BreakHours(IEnumerable<SignalChartPoint> points) =>
        points.Where(p => p.Signal == null).Select(p => (p.Timestamp - Start).TotalHours).ToArray();

    [Fact]
    public void BeforeTheConsolesEvents_AGapLongerThanItsPointSpacingBreaksTheLine()
    {
        // On for an hour or two at a time, days apart. The events start at hour 600.
        var data = new[] { 0, 1, 2, 50, 51, 210, 420, 428, 436, 640 }.Select(h => Reading(h * 3600, -70)).ToList();

        BreakHours(SignalHistoryChart.Pick(data, 720, 240, null, Start.AddHours(600))).Should().Equal(26, 130.5, 315, 538);
        // Once the events cover it, a gap alone breaks nothing.
        BreakHours(SignalHistoryChart.Pick(data, 720, 240, null, Start)).Should().BeEmpty();
    }

    [Fact]
    public void DailyPointsStayJoined_UnlessADayIsMissing()
    {
        SignalHistoryEntry Day(int day)
        {
            var entry = Reading(day * 86400, -70);
            entry.IsDaily = true;
            return entry;
        }
        // The last reading is the first of the hours that follow the days.
        SignalHistoryEntry[] data = [Day(0), Day(1), Day(2), Day(5), Day(6), Reading(7 * 86400, -70)];

        BreakHours(SignalHistoryChart.Pick(data, 720, 240, null, Start.AddDays(20))).Should().Equal(84);
    }

    [Fact]
    public void AReadingAloneAfterABreakStaysOnePointOnItsOwnBand()
    {
        var points = SignalHistoryChart.All([Reading(0, -60), Reading(300, -60), Reading(4000, -70, "ng")], 24, Offline(320, 3900));

        points.Where(p => p.Band == "ng").Should().ContainSingle().Which.SignalOn("na").Should().BeNull();
    }

    [Fact]
    public void TheRetryLineJoinsAcrossAMissingFigure_ButNotAcrossABreak()
    {
        SignalHistoryEntry With(double seconds, double? pct)
        {
            var entry = Reading(seconds, -60);
            entry.TxRetryPct = pct;
            return entry;
        }
        var points = SignalHistoryChart.All(
            [With(0, 2), With(300, null), With(600, 6), With(900, null), With(5000, null), With(5300, 8), With(5600, 9)], 24, Offline(1000, 4900));

        points.Select(p => p.TxRetryLine).Should().Equal(2, 4, 6, null, null, null, 8, 9);
        points[1].TxRetryPct.Should().BeNull();
    }
}
