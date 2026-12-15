using FluentAssertions;
using NetworkOptimizer.Storage.Services;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

/// <summary>A mesh backhaul is stored under its parent and band, in fields no client reader reads.</summary>
public class MeshBackhaulInfluxPointTests
{
    private static readonly DateTime At = new(2026, 12, 15, 6, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ABackhaulCarriesNoClientField()
    {
        var line = MonitoringInfluxClient.BuildMeshBackhaulPoint("AA-BB-CC-00-00-01", "5GHZ", "aa:bb:cc:00:00:02", -42,
            6725600, 5765000, At).ToLineProtocol();

        line.Should().StartWith("wifi_client,band=5ghz,device_mac=aa:bb:cc:00:00:01 ")
            .And.Contain("backhaul_child_mac=\"aa:bb:cc:00:00:02\"").And.Contain("backhaul_signal_dbm=-42")
            .And.Contain("backhaul_tx_rate_kbps=6725600i").And.Contain("backhaul_rx_rate_kbps=5765000i");
        // Client counts, Wi-Fi PHY by band, and the client rollups read the client fields: a backhaul carries none.
        FieldKeys(line).Should().BeEquivalentTo("backhaul_child_mac", "backhaul_signal_dbm", "backhaul_tx_rate_kbps", "backhaul_rx_rate_kbps");
    }

    private static IEnumerable<string> FieldKeys(string line) =>
        line.Split(' ')[1].Split(',').Select(f => f[..f.IndexOf('=')]);

    [Fact]
    public void AZeroRateIsLeftOut()
    {
        var line = MonitoringInfluxClient.BuildMeshBackhaulPoint("aa:bb:cc:00:00:01", "6ghz", "aa:bb:cc:00:00:02", null,
            2401000, 0, At).ToLineProtocol();

        line.Should().Contain("backhaul_tx_rate_kbps=2401000i").And.NotContain("backhaul_rx_rate_kbps").And.NotContain("signal");
    }
}
