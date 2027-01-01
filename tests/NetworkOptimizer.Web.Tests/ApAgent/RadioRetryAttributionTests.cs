using FluentAssertions;
using NetworkOptimizer.Web.Services.ApAgent;
using Xunit;
using Point = NetworkOptimizer.Storage.Services.MonitoringInfluxClient.ClientRetryPoint;

namespace NetworkOptimizer.Web.Tests;

public class RadioRetryAttributionTests
{
    private static readonly DateTime At = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static IEnumerable<Point> Client(string mac, params (long Retries, long Attempts)[] counters) =>
        counters.Select((c, i) => new Point(At.AddMinutes(i), "aa:bb:cc:dd:ee:01", "5ghz", mac, c.Retries, c.Attempts));

    [Fact]
    public void The_top_client_is_measured_from_the_rise_never_the_running_total()
    {
        // A's huge totals rise by little; B's rise is where the hour's retries came from.
        var top = RadioRetryAttribution.TopClient(
            Client("a", (900_000, 9_000_000), (900_050, 9_001_000)).Concat(Client("b", (0, 0), (200, 400), (450, 1_000))))!;

        top.Mac.Should().Be("b");
        top.SharePct.Should().Be(90);
        top.RadioPct.Should().Be(25);
        top.PctWithout.Should().Be(5);
    }

    [Fact]
    public void A_counter_that_restarted_is_left_out()
    {
        var top = RadioRetryAttribution.TopClient(
            Client("a", (5_000, 9_000), (10, 50), (110, 1_050)).Concat(Client("b", (0, 0), (0, 0), (20, 1_000))))!;

        (top.Mac, top.RadioPct, top.PctWithout).Should().Be(("a", 6.0, 2.0));
    }

    [Fact]
    public void Others_that_barely_sent_cannot_clear_the_radio()
    {
        RadioRetryAttribution.TopClient(Client("a", (0, 0), (300, 1_000)).Concat(Client("b", (0, 0), (0, 499))))!
            .PctWithout.Should().BeNull();
    }

    [Fact]
    public void No_retries_means_no_client()
    {
        RadioRetryAttribution.TopClient([]).Should().BeNull();
        RadioRetryAttribution.TopClient(Client("a", (5, 100), (5, 900))).Should().BeNull();
    }
}
