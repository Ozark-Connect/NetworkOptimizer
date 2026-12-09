using FluentAssertions;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>The port state that drops LAN Health's topology cache when the console's ports change.</summary>
public class LanHealthPortStateTests
{
    private static List<UniFiDeviceResponse> Site(int speed = 2500, bool autoneg = true, bool up = true, int uplinkSpeed = 2500, string name = "Gateway") =>
    [
        new()
        {
            Mac = "AA:BB:CC:DD:EE:01", Name = name,
            PortTable = [new SwitchPort { PortIdx = 3, Speed = speed, Autoneg = autoneg, Up = up }, new SwitchPort { PortIdx = 1, Speed = 1000, Up = true }],
        },
        new()
        {
            Mac = "aa:bb:cc:dd:ee:02", Name = "AP",
            Uplink = new UplinkInfo { UplinkMac = "aa:bb:cc:dd:ee:01", Speed = uplinkSpeed },
        },
    ];

    [Fact]
    public void SameState_IsEqual_RegardlessOfOrderAndMacCase()
    {
        var reordered = Site();
        reordered.Reverse();
        reordered[1].Mac = "aa:bb:cc:dd:ee:01";
        LanHealthEngine.PortState(reordered).Should().Be(LanHealthEngine.PortState(Site()));
    }

    [Fact]
    public void NameChange_IsNotAPortChange() =>
        LanHealthEngine.PortState(Site(name: "Renamed")).Should().Be(LanHealthEngine.PortState(Site()));

    [Theory]
    [InlineData(1000, true, true, 2500)]
    [InlineData(2500, false, true, 2500)]
    [InlineData(2500, true, false, 2500)]
    [InlineData(2500, true, true, 1000)]
    public void SpeedNegotiationLinkOrUplinkChange_Differs(int speed, bool autoneg, bool up, int uplinkSpeed) =>
        LanHealthEngine.PortState(Site(speed, autoneg, up, uplinkSpeed)).Should().NotBe(LanHealthEngine.PortState(Site()));
}
