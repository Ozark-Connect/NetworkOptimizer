using FluentAssertions;
using NetworkOptimizer.WiFi.Helpers;
using Xunit;

namespace NetworkOptimizer.WiFi.Tests.Helpers;

public class SatisfactionReasonsTests
{
    // Real AP readings (mca-dump): satisfaction, satisfaction_reason, satisfaction_subscores.
    public static TheoryData<int, int, int?[], string> ApReadings => new()
    {
        { 60, 1024, [-1, 100, -1, 100, 100, -1, -1, -1, 100, 100, 60, 100, 100, 100, 100, 100], "DNS Timeout: 60%" },
        { 80, 1024, [-1, 100, -1, 100, 100, -1, -1, -1, 100, 100, 80, 100, 100, 100, 100, 100], "DNS Timeout: 80%" },
        { 99, 2048, [-1, 100, -1, 100, 100, -1, -1, -1, 100, 100, 100, 99, 100, 100, 100, 100], "High DNS Latency: 99%" },
        { 96, 8, [-1, 100, -1, 96, 100, -1, -1, -1, 100, 100, 100, 100, 100, 100, 100, 100], "High TCP Latency: 96%" },
        { 99, 2, [-1, 99, -1, 100, 100, -1, -1, -1, 100, 100, 100, 100, 100, 100, 100, 100], "Low PHY Rate: 99%" },
    };

    [Theory]
    [MemberData(nameof(ApReadings))]
    public void ApReading_SubscoresNameTheSameReasonsAsTheBits(int satisfaction, int bits, int?[] subscores, string expected)
    {
        SatisfactionReasons.BitsFrom(subscores).Should().Be(bits);
        subscores.Where(s => s >= 0).Min().Should().Be(satisfaction);

        SatisfactionReasons.Lines(SatisfactionReasons.From(bits, subscores)).Should().Be(expected);
        SatisfactionReasons.From(bits, null).Should().ContainSingle()
            .Which.Name.Should().Be(expected.Split(':')[0]);
    }

    [Theory]
    [InlineData(0, "Weak Signal")]
    [InlineData(1, "Low PHY Rate")]
    [InlineData(2, "High TCP Packet Loss")]
    [InlineData(3, "High TCP Latency")]
    [InlineData(4, "High Wi-Fi Retries")]
    [InlineData(5, "Poor Stream Efficiency")]
    [InlineData(6, "Sleepy Client")]
    [InlineData(7, "High Wi-Fi Latency")]
    [InlineData(8, "DHCP Timeout")]
    [InlineData(9, "ARP Timeout")]
    [InlineData(10, "DNS Timeout")]
    [InlineData(11, "High DNS Latency")]
    public void EachBit_NamesUniFisReason(int bit, string name) =>
        SatisfactionReasons.From(1 << bit, null).Should().ContainSingle().Which.Name.Should().Be(name);

    [Fact]
    public void UnnamedBits_AreNeverShown()
    {
        SatisfactionReasons.From(1 << 12 | 1 << 15, null).Should().BeEmpty();

        var subscores = new int?[16];
        Array.Fill(subscores, 100);
        subscores[13] = 40;
        SatisfactionReasons.From(null, subscores).Should().BeEmpty();
    }

    [Fact]
    public void NoReason_IsEmpty()
    {
        SatisfactionReasons.From(null, null).Should().BeEmpty();
        SatisfactionReasons.From(0, null).Should().BeEmpty();
    }

    [Fact]
    public void Subscores_OutrankTheBits_AndSortLowestFirst()
    {
        var subscores = new int?[] { -1, 100, -1, 100, 95, -1, -1, -1, 100, 100, 60, 100 };

        var reasons = SatisfactionReasons.From(bits: 2, subscores);

        reasons.Select(r => (r.Name, r.Score)).Should().Equal(("DNS Timeout", 60), ("High Wi-Fi Retries", 95));
        SatisfactionReasons.Lines(reasons).Should().Be("DNS Timeout: 60%\nHigh Wi-Fi Retries: 95%");
    }

    [Fact]
    public void BitsWithoutScores_KeepBitOrder() =>
        SatisfactionReasons.Lines(SatisfactionReasons.From(1024 | 2, null)).Should().Be("Low PHY Rate\nDNS Timeout");

    [Fact]
    public void ShortOrNullEntries_AreNotReasons()
    {
        SatisfactionReasons.From(null, [null, 50]).Should().ContainSingle().Which.Should().Be(new SatisfactionReasons.Reason(1, "Low PHY Rate", 50));
        SatisfactionReasons.BitsFrom([null, 50]).Should().Be(2);
    }

    [Fact]
    public void Format_StoresNothing_WhenEveryReasonIsFine()
    {
        SatisfactionReasons.Format([-1, 100, -1, 100]).Should().BeNull();
        SatisfactionReasons.Format(null).Should().BeNull();
    }

    [Fact]
    public void Format_RoundTrips_ThroughParse()
    {
        int?[] subscores = [-1, 100, null, 100, 100, -1, -1, -1, 100, 100, 60, 100, 100, 100, 100, 100];

        var stored = SatisfactionReasons.Format(subscores);

        stored.Should().Be("-1,100,-1,100,100,-1,-1,-1,100,100,60,100,100,100,100,100");
        SatisfactionReasons.Parse(stored).Should().Equal(subscores.Select(s => s ?? -1).Cast<int?>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Parse_Empty_IsNull(string? stored) => SatisfactionReasons.Parse(stored).Should().BeNull();

    [Fact]
    public void Parse_KeepsIndices_PastAnUnreadableEntry() =>
        SatisfactionReasons.Parse("100,x,60").Should().Equal(100, null, 60);
}
