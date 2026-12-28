using FluentAssertions;
using NetworkOptimizer.Storage.Services;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

public class ThroughputWindowAssemblyTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    // [tx_mean, rx_mean, tx_max, rx_max, link speed, has a rate]
    private static double[] Rated(double tx) => [tx, 1, tx * 2, 1, 1000, 1];
    private static double[] ReadOnly() => [0, 0, 0, 0, 1000, 0];

    private static Dictionary<DateTime, double[]> Windows(params (int Index, double[] Row)[] rows) =>
        rows.ToDictionary(r => T0 + r.Index * Window, r => r.Row);

    [Fact]
    public void CountersRefreshedOnceAMinute_LeaveNoEmptyWindow()
    {
        var byTime = Windows((0, ReadOnly()), (1, Rated(10)), (2, ReadOnly()), (3, Rated(30)));

        var points = MonitoringInfluxClient.AssembleThroughputWindows(byTime, Window);

        points.Select(p => p.TxMeanBps).Should().Equal(10, 10, 30, 30);
        points.Select(p => p.TxPeakBps).Should().Equal(20, 20, 60, 60);
    }

    [Fact]
    public void ARateNeverCrossesAWindowWithNoReads()
    {
        var byTime = Windows((0, Rated(10)), (1, ReadOnly()), (4, Rated(30)));

        MonitoringInfluxClient.AssembleThroughputWindows(byTime, Window)
            .Select(p => p.Time).Should().Equal(T0, T0 + 4 * Window);
    }

    [Fact]
    public void ARateReachesBackFiveMinutesAtMost()
    {
        var rows = Enumerable.Range(0, 20).Select(i => (i, ReadOnly())).Append((20, Rated(30))).ToArray();

        MonitoringInfluxClient.AssembleThroughputWindows(Windows(rows), Window)
            .Select(p => p.Time).Min().Should().Be(T0 + 10 * Window);
    }

    [Fact]
    public void WithoutFilling_OnlyRatedWindowsAreDrawn()
    {
        var byTime = Windows((0, ReadOnly()), (1, Rated(10)), (2, ReadOnly()));

        MonitoringInfluxClient.AssembleThroughputWindows(byTime, null).Should().ContainSingle();
    }
}
