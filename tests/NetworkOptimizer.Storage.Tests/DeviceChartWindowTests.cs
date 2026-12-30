using FluentAssertions;
using NetworkOptimizer.Storage.Services;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

public class DeviceChartWindowTests
{
    [Theory]
    [InlineData(1, 24)] // the point budget, finer than five minutes already
    [InlineData(6, 144)]
    [InlineData(24, 300)]
    [InlineData(48, 1152)] // over a day keeps the budget
    [InlineData(168, 4032)]
    [InlineData(720, 17280)]
    public void Up_to_a_day_a_point_never_covers_more_than_five_minutes(int hours, int seconds) =>
        MonitoringInfluxClient.DeviceChartWindow(TimeSpan.FromHours(hours)).Should().Be(TimeSpan.FromSeconds(seconds));
}
