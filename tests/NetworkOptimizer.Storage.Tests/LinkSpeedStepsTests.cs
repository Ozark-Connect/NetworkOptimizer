using FluentAssertions;
using NetworkOptimizer.Storage.Services;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

public class LinkSpeedStepsTests
{
    private static readonly DateTime At = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static (string, DateTime, int) Row(string series, int minute, int value) => (series, At.AddMinutes(minute), value);

    private static IEnumerable<(int Minute, int Mbps)> Steps((string, DateTime, int)[] firsts, (string, DateTime, int)[] changes) =>
        MonitoringInfluxClient.LinkSpeedSteps(firsts, changes).Select(s => ((int)(s.At - At).TotalMinutes, s.Mbps));

    [Fact]
    public void Rises_add_up_from_the_first_reading_in_time_order()
    {
        Steps([Row("a", 0, 5000)], [Row("a", 90, 4900), Row("a", 30, -4900)]).Should().Equal((0, 5000), (30, 100), (90, 5000));
    }

    [Fact]
    public void Two_series_of_one_port_are_one_line()
    {
        // The port was renamed: the new series starts at the speed the old one ended on.
        Steps([Row("old", 0, 1000), Row("new", 60, 100)], [Row("old", 30, -900), Row("new", 80, 900)])
            .Should().Equal((0, 1000), (30, 100), (80, 1000));
    }

    [Fact]
    public void A_zero_reading_is_no_link_speed()
    {
        Steps([Row("a", 0, 1000)], [Row("a", 10, -1000), Row("a", 20, 1000)]).Should().Equal((0, 1000));
    }
}
