using FluentAssertions;
using NetworkOptimizer.Storage.Services;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

public class DeviceChartWindowTests
{
    [Theory]
    [InlineData(1, 24)] // the point budget, finer than two minutes already
    [InlineData(6, 120)]
    [InlineData(24, 120)]
    [InlineData(48, 1152)] // over a day keeps the budget
    [InlineData(168, 4032)]
    [InlineData(720, 17280)]
    public void Up_to_a_day_a_point_never_covers_more_than_two_minutes(int hours, int seconds) =>
        MonitoringInfluxClient.DeviceChartWindow(TimeSpan.FromHours(hours)).Should().Be(TimeSpan.FromSeconds(seconds));

    [Theory]
    [InlineData(15, 120)]
    [InlineData(16, 300)]
    public void A_site_with_many_devices_gets_a_point_every_five_minutes(int devices, int seconds) =>
        MonitoringInfluxClient.DeviceChartWindow(TimeSpan.FromHours(24), devices).Should().Be(TimeSpan.FromSeconds(seconds));
}
