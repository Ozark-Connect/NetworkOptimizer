using FluentAssertions;
using NetworkOptimizer.Agent;
using Xunit;

namespace NetworkOptimizer.AgentProtocol.Tests;

/// <summary>The chip counter pass: a port answered without its MAC MIB sends no counters, never 0s.</summary>
public class SwitchPortFollowerTests
{
    // swconfig output from an RTL8372 gateway: port 0 answers a short PHY block, port 4 the MAC MIB.
    private const string ShortBlock = """
        Port 0 MIB counters
        RX_Count_T0                         : 0
        RX_ERR_T0                           : 0
        RX_CRC_T0                           : 0
        TX_rxGoodPkt                        : 805433466
        TX_rxSymbol                         : 0
        TX_rxCRC                            : 0
        RX_rxGoodPkt                        : 1351107583
        RX_rxSymbol                         : 1
        RX_rxCRC                            : 1
        """;

    private const string MacMib = """
        Port 4 MIB counters
        ifOutDiscards                           : 7
        dot1dTpPortInDiscards                   : 0
        dot3StatsLateCollisions                 : 2
        dot3StatsSymbolErrors                   : 0
        dot3InPauseFrames                       : 5
        dot3OutPauseFrames                      : 0
        tx_etherStatsCRCAlignErrors             : 3
        rx_etherStatsCRCAlignErrors             : 11
        """;

    private static SwitchPortFollower Follower(string port0Mib, string port4Mib) =>
        new(_ => { }, (args, _) => args switch
        {
            "dev switch0 port 0 get link" => "port:0 link:up speed:10000baseT full-duplex",
            "dev switch0 port 4 get link" => "port:4 link:up speed:1000baseT full-duplex txflow rxflow auto",
            "dev switch0 port 0 get mib" => port0Mib,
            "dev switch0 port 4 get mib" => port4Mib,
            _ => null,
        }, new Dictionary<int, string> { [0] = "eth4", [4] = "eth0" });

    private static List<SwitchPortCounters> Counters(SwitchPortFollower f)
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        f.PollLinks(new SwitchPortLinkBatch(), now);
        var batch = new SwitchPortLinkBatch();
        f.PollCounters(batch, now);
        return batch.Counters.ToList();
    }

    [Fact]
    public void AShortPhyBlock_SendsTheLinkOnly_MarkedNoMacMib()
    {
        var eth4 = Counters(Follower(ShortBlock, MacMib)).Single(c => c.IfName == "eth4");

        eth4.NoMacMib.Should().BeTrue();
        eth4.Up.Should().BeTrue();
        eth4.SpeedMbps.Should().Be(10000);
        eth4.RxCrcErrors.Should().Be(0);
        eth4.OutDiscards.Should().Be(0);
    }

    [Fact]
    public void TheMacMib_SendsEveryCounter()
    {
        var eth0 = Counters(Follower(ShortBlock, MacMib)).Single(c => c.IfName == "eth0");

        eth0.NoMacMib.Should().BeFalse();
        eth0.RxCrcErrors.Should().Be(11);
        eth0.TxCrcErrors.Should().Be(3);
        eth0.OutDiscards.Should().Be(7);
        eth0.LateCollisions.Should().Be(2);
        eth0.RxPauseFrames.Should().Be(5);
        eth0.SpeedMbps.Should().Be(1000);
    }

    [Fact]
    public void AMacMibWithZeroCounters_IsStillAReading()
    {
        var clean = MacMib.Replace(": 11", ": 0").Replace(": 7", ": 0");
        var eth0 = Counters(Follower(ShortBlock, clean)).Single(c => c.IfName == "eth0");

        eth0.NoMacMib.Should().BeFalse("a MAC MIB reading 0 is a clean port, not a missing source");
        eth0.RxCrcErrors.Should().Be(0);
    }

    [Fact]
    public void NoMibAnswer_SendsNothingForThePort()
    {
        Counters(Follower("", MacMib)).Should().ContainSingle().Which.IfName.Should().Be("eth0");
    }
}
