using FluentAssertions;
using NetworkOptimizer.Storage.Services;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

/// <summary>A raw port read narrowed to one port's series reads that port only, never the whole device.</summary>
public class LanPortRawFluxTests
{
    private static readonly DateTime From = new(2026, 1, 1, 16, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void PortKeys_FilterOnIfNameOrPortId()
    {
        var flux = MonitoringInfluxClient.LanPortRawFlux("b", "AA:BB:CC:00:00:01", From, From.AddHours(1), ["pt_rx_errors"], ["eth4", "pt:5"]);

        flux.Should().Contain("r.if_name == \"eth4\" or r.port_id == \"eth4\" or r.if_name == \"pt:5\" or r.port_id == \"pt:5\"");
    }

    [Fact]
    public void WithoutPortKeys_ReadsEveryPort()
    {
        var flux = MonitoringInfluxClient.LanPortRawFlux("b", "aa:bb:cc:00:00:01", From, From.AddHours(1), ["pt_rx_errors"], null);

        flux.Should().NotContain("r.if_name");
        flux.Should().NotContain("r.port_id");
    }
}
