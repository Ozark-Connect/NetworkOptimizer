using FluentAssertions;
using NetworkOptimizer.Web.Services.Ssh;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Ssh;

/// <summary>
/// Parser coverage for the Smart Queues shaper probe. The samples are what a UniFi gateway
/// actually emits: an htb root class when the shaper is running, the kernel's own multiqueue
/// classes when it is not (the exact output from the report in #1083), and iproute2's message
/// when UniFi never created the ingress device at all.
/// </summary>
public class GatewayShaperProbeTests
{
    private static readonly ShaperProbeTarget PppoeWan =
        new("Fiber", "ppp0", "ifbppp0", DownRateMbps: 894, UpRateMbps: 550);

    [Fact]
    public void BuildCommand_AsksEveryInterfaceInOneTrip()
    {
        var command = GatewayShaperProbe.BuildCommand(new[] { "ppp0", "ifbppp0", "eth7" });

        command.Should().Contain("###TC ppp0");
        command.Should().Contain("tc class show dev ppp0 2>&1");
        command.Should().Contain("###TC ifbppp0");
        command.Should().Contain("tc class show dev eth7 2>&1");
        command.Should().Contain("tc qdisc show dev ifbppp0 2>&1");
        command.Should().EndWith("true");
    }

    [Fact]
    public void Parse_CakeDownloadRoot_CountsAsShaped()
    {
        // Adaptive SQM's opt-in CAKE download shaper: no classes on the ifb, a cake root qdisc.
        const string output = """
            ###TC ppp0
            class htb 1:1 root rate 550Mbit ceil 550Mbit burst 2750b cburst 2750b
            qdisc htb 1: root refcnt 2 r2q 10 default 0x10 direct_packets_stat 0
            ###TC ifbppp0
            qdisc cake ca4e: root refcnt 2 bandwidth 935Mbit besteffort dual-dsthost nat nowash ingress no-ack-filter no-split-gso rtt 100ms noatm overhead 50 mpu 84
            """;

        var state = GatewayShaperProbe.Parse(output, new[] { PppoeWan }).Should().ContainSingle().Subject;

        state.Ingress.HasRootHtb.Should().BeFalse();
        state.Ingress.HasRootCake.Should().BeTrue();
        state.Ingress.IsShaped.Should().BeTrue();
        state.Egress.IsShaped.Should().BeTrue();
        state.Egress.HasRootCake.Should().BeFalse();
    }

    [Theory]
    [InlineData("qdisc htb 1: root refcnt 2 r2q 10 default 0x10 direct_packets_stat 0")]
    [InlineData("qdisc cake 8001: root refcnt 2 bandwidth unlimited besteffort triple-isolate")]
    [InlineData("qdisc noqueue 0: root refcnt 2")]
    public void Parse_RootQdiscWithoutARateLimit_IsNotShaped(string qdiscLine)
    {
        // The htb qdisc line alone (no root class) and an unlimited cake shape nothing.
        var output = $"###TC ppp0\n{qdiscLine}\n###TC ifbppp0\n{qdiscLine}\n";

        var state = GatewayShaperProbe.Parse(output, new[] { PppoeWan }).Should().ContainSingle().Subject;

        state.Egress.IsShaped.Should().BeFalse();
        state.Ingress.IsShaped.Should().BeFalse();
    }

    [Fact]
    public void Parse_ShapedWan_ReadsBothDirections()
    {
        const string output = """
            ###TC ppp0
            class htb 1:1 root rate 550Mbit ceil 550Mbit burst 2750b cburst 2750b
            ###TC ifbppp0
            class htb 1:1 root rate 894Mbit ceil 894Mbit burst 111750b cburst 111750b
            """;

        var state = GatewayShaperProbe.Parse(output, new[] { PppoeWan }).Should().ContainSingle().Subject;

        state.WanName.Should().Be("Fiber");
        state.Egress.DeviceFound.Should().BeTrue();
        state.Egress.HasRootHtb.Should().BeTrue();
        state.Ingress.DeviceFound.Should().BeTrue();
        state.Ingress.HasRootHtb.Should().BeTrue();
        state.DownRateMbps.Should().Be(894);
        state.UpRateMbps.Should().Be(550);
    }

    [Fact]
    public void Parse_WifiQosTreeOnTheWan_LimitsFarAboveTheUploadRate()
    {
        // A gateway with built-in Wi-Fi after a Wi-Fi change: its QoS tree replaced the 6 Mbps upload root.
        const string output = """
            ###TC eth1
            class htb 1:1000 parent 1:1 leaf 1000: prio 0 rate 2500Mbit ceil 2500Mbit burst 127500b cburst 127500b
            class htb 1:10 parent 1:1 leaf 10: prio 0 rate 512Kbit ceil 2500Mbit burst 125Kb cburst 127500b
            class htb 1:1 root rate 2500Mbit ceil 2500Mbit burst 127500b cburst 127500b
            class htb 1000:1 root rate 2500Mbit ceil 2500Mbit burst 127500b cburst 127500b
            ###TC ifbeth1
            class htb 1:1 root rate 53Mbit ceil 53Mbit burst 1490b cburst 1490b
            class htb 1:2 parent 1:1 leaf 2: prio 7 rate 64bit ceil 53Mbit burst 1500b cburst 1490b
            """;
        var target = new ShaperProbeTarget("Fiber", "eth1", "ifbeth1", 53, 6);

        var state = GatewayShaperProbe.Parse(output, new[] { target }).Should().ContainSingle().Subject;

        state.Egress.RootHtbLimitMbps.Should().Be(2500);
        state.Egress.LimitsFarAbove(state.UpRateMbps).Should().BeTrue();
        state.Ingress.RootHtbLimitMbps.Should().Be(53);
        state.Ingress.LimitsFarAbove(state.DownRateMbps).Should().BeFalse();
    }

    [Theory]
    [InlineData("class htb 1:1 root rate 6Mbit ceil 6Mbit burst 1b", 6.0)]
    [InlineData("class htb 1:1 root rate 1500Kbit ceil 1500Kbit burst 1b", 1.5)]
    [InlineData("class htb 1:1 root rate 10Gbit ceil 10Gbit burst 1b", 10_000.0)]
    [InlineData("class htb 1000:1 root rate 2500Mbit ceil 2500Mbit\nclass htb 1:1 root rate 6Mbit ceil 6Mbit", 6.0)]
    [InlineData("class mq :1 root", null)]
    public void Parse_ReadsTheRootLimitInMbps(string lines, double? expected)
    {
        var state = GatewayShaperProbe.Parse($"###TC ppp0\n{lines}\n###TC ifbppp0\n", new[] { PppoeWan }).Single();

        state.Egress.RootHtbLimitMbps.Should().Be(expected);
    }

    [Fact]
    public void Parse_MultiqueueOnly_IsNotShaped()
    {
        // A physical WAN port left unshaped: the kernel's own mq classes and nothing else.
        const string output = """
            ###TC eth6
            class mq :1 root
            class mq :2 root
            class mq :3 root
            class mq :4 root
            ###TC ifbeth6
            class mq :1 root
            """;

        var target = new ShaperProbeTarget("Fiber", "eth6", "ifbeth6", 900, 500);

        var state = GatewayShaperProbe.Parse(output, new[] { target }).Should().ContainSingle().Subject;

        state.Egress.DeviceFound.Should().BeTrue();
        state.Egress.HasRootHtb.Should().BeFalse();
        state.Ingress.HasRootHtb.Should().BeFalse();
    }

    [Fact]
    public void Parse_EmptySection_IsAFoundButUnshapedDevice()
    {
        // An interface with no classful qdisc lists nothing at all - that is an answer, not a gap.
        const string output = """
            ###TC ppp0
            ###TC ifbppp0
            """;

        var state = GatewayShaperProbe.Parse(output, new[] { PppoeWan }).Should().ContainSingle().Subject;

        state.Egress.DeviceFound.Should().BeTrue();
        state.Egress.HasRootHtb.Should().BeFalse();
        state.Ingress.DeviceFound.Should().BeTrue();
        state.Ingress.HasRootHtb.Should().BeFalse();
    }

    [Fact]
    public void Parse_MissingIfbDevice_IsReportedAsNotFound()
    {
        const string output = """
            ###TC ppp0
            class htb 1:1 root rate 550Mbit ceil 550Mbit
            ###TC ifbppp0
            Cannot find device "ifbppp0"
            """;

        var state = GatewayShaperProbe.Parse(output, new[] { PppoeWan }).Should().ContainSingle().Subject;

        state.Egress.HasRootHtb.Should().BeTrue();
        state.Ingress.DeviceFound.Should().BeFalse();
        state.Ingress.HasRootHtb.Should().BeFalse();
    }

    [Fact]
    public void Parse_SeveralWansInOneOutput_KeepsThemApart()
    {
        const string output = """
            ###TC ppp0
            class htb 1:1 root rate 550Mbit ceil 550Mbit
            ###TC ifbppp0
            class htb 1:1 root rate 894Mbit ceil 894Mbit
            ###TC eth7
            class mq :1 root
            ###TC ifbeth7
            Cannot find device "ifbeth7"
            """;

        var second = new ShaperProbeTarget("Cable", "eth7", "ifbeth7", 500, 20);

        var states = GatewayShaperProbe.Parse(output, new[] { PppoeWan, second });

        states.Should().HaveCount(2);
        states[0].Egress.HasRootHtb.Should().BeTrue();
        states[1].Egress.HasRootHtb.Should().BeFalse();
        states[1].Ingress.DeviceFound.Should().BeFalse();
    }

    [Fact]
    public void Parse_TruncatedOutput_DropsTheWanRatherThanGuessing()
    {
        // Only the egress section came back. Treating the absent ifb section as "no shaper"
        // would turn a truncated read into a finding.
        const string output = """
            ###TC ppp0
            class htb 1:1 root rate 550Mbit ceil 550Mbit
            """;

        GatewayShaperProbe.Parse(output, new[] { PppoeWan }).Should().BeEmpty();
    }

    [Theory]
    [InlineData("eth6", true)]
    [InlineData("eth6.100", true)]
    [InlineData("ifbppp0", true)]
    [InlineData("", false)]
    [InlineData("eth6; rm -rf /", false)]
    [InlineData("$(reboot)", false)]
    [InlineData("eth6 && reboot", false)]
    public void IsValidInterfaceName_RejectsAnythingWithShellMeaning(string name, bool expected)
    {
        GatewayShaperProbe.IsValidInterfaceName(name).Should().Be(expected);
    }
}
