using FluentAssertions;
using NetworkOptimizer.WiFi.Models;
using NetworkOptimizer.WiFi.Providers;
using Xunit;

namespace NetworkOptimizer.WiFi.Tests;

/// <summary>Daily points stand in for the days the console kept no hours of.</summary>
public class DailyHistoryFillTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = Start.AddDays(30);

    private static ClientWiFiMetrics At(DateTimeOffset at) => new() { Timestamp = at, Signal = -60 };

    [Fact]
    public void DaysFillUpToTheFirstHour()
    {
        var hours = new List<ClientWiFiMetrics> { At(Start.AddDays(23)), At(Start.AddDays(23).AddHours(1)) };
        var fillEnd = DailyHistoryFill.End(hours, Start, End);
        fillEnd.Should().Be(Start.AddDays(23));

        var all = DailyHistoryFill.Prepend(hours, [At(Start.AddDays(24)), At(Start.AddDays(2)), At(Start.AddDays(1))], fillEnd!.Value);

        all.Select(m => (m.Timestamp - Start).TotalDays).Should().BeInAscendingOrder().And.HaveCount(4);
        all.Select(m => m.IsDailyFill).Should().Equal(true, true, false, false);
    }

    [Fact]
    public void HoursThatReachTheStartNeedNoDays() =>
        DailyHistoryFill.End([At(Start.AddHours(20))], Start, End).Should().BeNull();

    [Fact]
    public void NoHoursAtAllFillsTheWholeRange() =>
        DailyHistoryFill.End([], Start, End).Should().Be(End);
}
