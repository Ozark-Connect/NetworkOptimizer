using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Ssh;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

public class ClientDashboardServiceTests
{
    [Theory]
    [InlineData(1, 30)]
    [InlineData(6, 120)]
    [InlineData(24, 600)]
    [InlineData(168, 3600)]
    [InlineData(720, 3600)]
    public void ThroughputHistoryWindow_KeepsEachRangeNearAChartsWorthOfPoints(int hours, int expectedSeconds)
    {
        var window = ClientDashboardService.ThroughputHistoryWindow(TimeSpan.FromHours(hours));

        window.Should().Be(TimeSpan.FromSeconds(expectedSeconds));
        (TimeSpan.FromHours(hours) / window).Should().BeLessThanOrEqualTo(720);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(24, true)]
    [InlineData(168, false)]
    [InlineData(720, false)]
    public void Throughput_history_reads_the_live_samples_for_a_day_at_most(int hours, bool peaks) =>
        ClientDashboardService.ThroughputHistoryHasPeaks(TimeSpan.FromHours(hours)).Should().Be(peaks);

    [Fact]
    public void ResolveClientIp_UsesLastOrFixedAddressWhenCurrentAddressIsMissing()
    {
        ClientDashboardService.ResolveClientIp(new UniFiClientResponse
        {
            LastIp = "10.0.0.21",
            FixedIp = "10.0.0.20"
        }).Should().Be("10.0.0.21");

        ClientDashboardService.ResolveClientIp(new UniFiClientResponse
        {
            FixedIp = "10.0.0.20"
        }).Should().Be("10.0.0.20");
    }

    [Fact]
    public void ResolveClientIp_PrefersCurrentAddressOverFallbacks()
    {
        var client = new UniFiClientResponse
        {
            Ip = "10.0.0.22",
            LastIp = "10.0.0.21",
            FixedIp = "10.0.0.20"
        };

        ClientDashboardService.ResolveClientIp(client).Should().Be("10.0.0.22");
    }

    [Fact]
    public void ResolveClientIp_UsesV2LookupWhenStatStaHasNoAddress()
    {
        var client = new UniFiClientResponse { Mac = "44:a7:f4:32:28:e0" };
        var lookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["44:A7:F4:32:28:E0"] = "10.0.0.21"
        };

        ClientDashboardService.ResolveClientIp(client, lookup).Should().Be("10.0.0.21");
        ClientDashboardService.ClientMatchesIp(client, "10.0.0.21", lookup).Should().BeTrue();
    }

    [Fact]
    public void ResolveClientIp_DoesNotReplaceAStatStaAddressWithStaleV2Data()
    {
        var client = new UniFiClientResponse
        {
            Mac = "44:a7:f4:32:28:e0",
            Ip = "10.0.0.22"
        };
        var lookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [client.Mac] = "10.0.0.21"
        };

        ClientDashboardService.ResolveClientIp(client, lookup).Should().Be("10.0.0.22");
    }

    [Fact]
    public void ClientDetailMatchesIp_UsesV2BestAddress()
    {
        var client = new UniFiClientDetailResponse { Mac = "02:00:00:00:00:03", LastIp = "10.0.0.3" };

        ClientDashboardService.ClientDetailMatchesIp(client, "10.0.0.3").Should().BeTrue();
    }

    [Fact]
    public void MapClientDetailToIdentity_PreservesMetadataAndRequestedAddress()
    {
        var client = new UniFiClientDetailResponse
        {
            Mac = "f4:4d:ad:05:58:36",
            DisplayName = "Work Mac",
            Hostname = "work-mac",
            Type = "WIRED",
            NetworkName = "Trusted",
            Oui = "Apple"
        };

        var identity = ClientDashboardService.MapClientDetailToIdentity(client, "fd00::1234");

        identity.Mac.Should().Be(client.Mac);
        identity.DisplayName.Should().Be("Work Mac");
        identity.Ip.Should().Be("fd00::1234");
        identity.IsWired.Should().BeTrue();
        identity.NetworkName.Should().Be("Trusted");
        identity.IsOffline.Should().BeFalse();
    }

    [Fact]
    public void TryGetMacFromNeighborOutput_MapsExactIpv6Neighbor()
    {
        var output = """
            fd00::1234 dev br2 lladdr f4:4d:ad:05:58:36 REACHABLE
            fd00::5678 dev br2 lladdr 44:a7:f4:32:28:e0 STALE
            """;

        GatewayNeighborTable.TryGetMacFromNeighborOutput(output, "fd00::1234")
            .Should().Be("f4:4d:ad:05:58:36");
    }

    [Theory]
    [InlineData("")]
    [InlineData("fd00::1234 dev br2 FAILED")]
    [InlineData("fd00::5678 dev br2 lladdr f4:4d:ad:05:58:36 REACHABLE")]
    public void TryGetMacFromNeighborOutput_RejectsMissingOrDifferentEntries(string output)
    {
        GatewayNeighborTable.TryGetMacFromNeighborOutput(output, "fd00::1234")
            .Should().BeNull();
    }

    [Fact]
    public void MacEquals_IsCaseInsensitive()
    {
        ClientDashboardService.MacEquals("F4:4D:AD:05:58:36", "f4:4d:ad:05:58:36")
            .Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("0.0.0.0")]
    [InlineData("not-an-address")]
    public void ResolveClientIp_IgnoresUnusableCurrentAddresses(string current)
    {
        var client = new UniFiClientResponse { Ip = current, LastIp = "10.0.0.21" };
        ClientDashboardService.ResolveClientIp(client).Should().Be("10.0.0.21");
    }

    [Fact]
    public void ResolveClientIp_ActiveAddressBeatsLastAndFixedAddresses()
    {
        var client = new UniFiClientResponse { Mac = "02:00:00:00:00:01", LastIp = "10.0.0.20", FixedIp = "10.0.0.19" };
        var active = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [client.Mac] = "10.0.0.21" };
        ClientDashboardService.ResolveClientIp(client, active).Should().Be("10.0.0.21");
        ClientDashboardService.ClientMatchesIp(client, "10.0.0.20", active).Should().BeFalse();
    }

    [Theory]
    [InlineData("2001:db8::1", "2001:0DB8:0:0:0:0:0:1")]
    [InlineData("10.0.0.21", "::ffff:10.0.0.21")]
    public void ClientMatchesIp_UsesNumericAddressEquality(string stored, string requested)
    {
        var client = new UniFiClientResponse { Mac = "02:00:00:00:00:01", Ip = stored };
        ClientDashboardService.ClientMatchesIp(client, requested).Should().BeTrue();
    }

    [Fact]
    public void TryGetMacFromNeighborOutput_NormalizesIpv6AndWhitespace()
    {
        GatewayNeighborTable.TryGetMacFromNeighborOutput(
            "2001:db8::1\tdev br0 lladdr 02:AA:00:00:00:01 STALE", "2001:0DB8:0:0:0:0:0:1")
            .Should().Be("02:aa:00:00:00:01");
    }

    [Theory]
    [InlineData("fd00::1 dev br0 lladdr 02:00:00:00:00:01 FAILED", "fd00::1")]
    [InlineData("fd00::1 dev br0 lladdr 02:00:00:00:00:01 INCOMPLETE", "fd00::1")]
    [InlineData("fd00::1 dev br0 lladdr invalid REACHABLE", "fd00::1")]
    [InlineData("fe80::1 dev br0 lladdr 02:00:00:00:00:01 REACHABLE", "fe80::1")]
    [InlineData("10.0.0.1 dev br0 lladdr 02:00:00:00:00:01 REACHABLE", "10.0.0.1")]
    [InlineData("::ffff:10.0.0.1 dev br0 lladdr 02:00:00:00:00:01 REACHABLE", "::ffff:10.0.0.1")]
    public void TryGetMacFromNeighborOutput_RejectsUnusableNeighbors(string output, string requested)
    {
        GatewayNeighborTable.TryGetMacFromNeighborOutput(output, requested).Should().BeNull();
    }

    [Fact]
    public void TryGetMacFromNeighborOutput_RejectsAmbiguousAddressOwnership()
    {
        var output = "fd00::1 dev br0 lladdr 02:00:00:00:00:01 REACHABLE\n"
            + "fd00:0:0:0:0:0:0:1 dev br1 lladdr 02:00:00:00:00:02 STALE";
        GatewayNeighborTable.TryGetMacFromNeighborOutput(output, "fd00::1").Should().BeNull();
    }

}

/// <summary>
/// Client Performance for a VPN client (Tailscale, Teleport, remote-user VPN): it has no UniFi MAC, so its Client WAN
/// Test results are found by source IP, as its LAN results already were.
/// </summary>
public class ClientDashboardVpnWanResultsTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);
    private readonly Microsoft.Data.Sqlite.SqliteConnection _connection = new("DataSource=:memory:");
    private readonly NetworkOptimizer.Storage.Models.NetworkOptimizerDbContext _db;

    public ClientDashboardVpnWanResultsTests()
    {
        _connection.Open();
        _db = new NetworkOptimizer.Storage.Models.NetworkOptimizerDbContext(
            new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<NetworkOptimizer.Storage.Models.NetworkOptimizerDbContext>()
                .UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private static NetworkOptimizer.Storage.Models.Iperf3Result Row(string host, int minutes,
        NetworkOptimizer.Storage.Models.SpeedTestDirection direction = NetworkOptimizer.Storage.Models.SpeedTestDirection.OpenSpeedTestWan) => new()
    {
        DeviceHost = host,
        Direction = direction,
        Success = true,
        TestTime = T0.AddMinutes(minutes),
    };

    [Fact]
    public void A_vpn_clients_wan_results_are_found_by_its_address_newest_first()
    {
        _db.Iperf3Results.AddRange(
            Row("100.64.5.6", 0),
            Row("100.64.5.6", 10),
            Row("100.64.5.7", 5),
            Row("100.64.5.6", 20, NetworkOptimizer.Storage.Models.SpeedTestDirection.BrowserToServer),
            Row("100.64.5.6", -600));
        _db.SaveChanges();

        var rows = ClientDashboardService.WanResultsByHost(_db.Iperf3Results, "100.64.5.6", T0.AddMinutes(-60), T0.AddMinutes(60)).ToList();

        rows.Select(r => r.TestTime).Should().Equal(T0.AddMinutes(10), T0);
        rows.Should().OnlyContain(r => r.DeviceHost == "100.64.5.6"
            && r.Direction == NetworkOptimizer.Storage.Models.SpeedTestDirection.OpenSpeedTestWan,
            "another client's rows, LAN rows, and rows outside the range stay out");
    }
}
