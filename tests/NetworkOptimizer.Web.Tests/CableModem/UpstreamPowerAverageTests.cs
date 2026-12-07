using FluentAssertions;
using NetworkOptimizer.Monitoring.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests.CableModem;

/// <summary>
/// The upstream power average behind the Cable Modem Stats card, the upstream power alert, and
/// ISP Health: OFDMA power is on a vendor basis of its own, so it counts only without SC-QAM.
/// </summary>
public class UpstreamPowerAverageTests
{
    private static UsChannel Channel(string type, double power, string lockStatus = "Locked") =>
        new() { ChannelType = type, Power = power, LockStatus = lockStatus };

    private static CableModemStats Stats(params UsChannel[] upstream)
    {
        var stats = new CableModemStats();
        stats.UpstreamChannels.AddRange(upstream);
        return stats;
    }

    [Fact]
    public void LockedScQam_LeavesOfdmaOut()
    {
        Stats(Channel("ATDMA", 40), Channel("SC-QAM", 42), Channel("OFDMA", 55))
            .UpstreamPowerAvgDbmv.Should().Be(41);
    }

    [Fact]
    public void OnlyOfdmaLocked_AveragesTheOfdmaChannels()
    {
        Stats(Channel("OFDMA", 44), Channel("OFDMA", 46), Channel("ATDMA", 40, "Not Locked"))
            .UpstreamPowerAvgDbmv.Should().Be(45);
    }

    [Fact]
    public void NoLockedChannel_IsNull()
    {
        Stats(Channel("ATDMA", 40, "Not Locked")).UpstreamPowerAvgDbmv.Should().BeNull();
        Stats().UpstreamPowerAvgDbmv.Should().BeNull();
    }

    [Fact]
    public void LockedOfdma_StillCountsAsALockedChannel()
    {
        Stats(Channel("ATDMA", 40), Channel("OFDMA", 55)).LockedUsChannels.Should().Be(2);
    }
}
