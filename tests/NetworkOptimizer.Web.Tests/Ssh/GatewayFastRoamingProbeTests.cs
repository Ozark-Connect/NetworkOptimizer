using FluentAssertions;
using NetworkOptimizer.Web.Services.Ssh;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Ssh;

public class GatewayFastRoamingProbeTests
{
    // UXG-Fiber output, UniFi OS 6.1.11.
    private const string Rules = "###ACL\nACL enabled\n\n#00 type 1 : ACTIVE\nETHER_TYPE: 0x88CC\nSVID: 4090\n\n" +
        "#01 type 1 : ACTIVE\nPORTS_SRC: 0 \nPORT_DST: 5 \nETHER_TYPE: 0x88B7\nSVID: 4090\n\n";

    private const string Filter = "###TC eth4\nfilter parent ffff: protocol 802.1Q pref 887 u32 chain 0 \n" +
        "filter parent ffff: protocol 802.1Q pref 887 u32 chain 0 fh 800: ht divisor 1 \n" +
        "filter parent ffff: protocol 802.1Q pref 887 u32 chain 0 fh 800::800 order 2048 key ht 800 bkt 0 terminal flowid ??? not_in_hw \n" +
        "  match 000088b7/0000ffff at -4\n  match 00137400/ffffffff at 0\n  match 01000000/ff000000 at 4\n" +
        "\taction order 1: mirred (Egress Redirect to device eth5) stolen\n \tindex 1 ref 1 bind 1\n";

    [Fact]
    public void RulePresent_WithNoFilter()
    {
        var state = GatewayFastRoamingProbe.Parse(Rules + "###TC eth4\n");

        state!.RulePresent.Should().BeTrue();
        state.ForwardedPairs.Should().BeEmpty();
    }

    [Fact]
    public void ForwardingFilter_IsReadPerInterface()
    {
        GatewayFastRoamingProbe.Parse(Rules + "###TC eth3\n" + Filter)!
            .ForwardedPairs.Should().Equal(("eth4", "eth5"));
    }

    [Fact]
    public void UnrelatedRedirect_IsNotAForward()
    {
        GatewayFastRoamingProbe.Parse(Rules + Filter.Replace("000088b7", "0000890d"))!.ForwardedPairs.Should().BeEmpty();
    }

    [Fact]
    public void TableWithoutTheRule_ReadsAsAbsent()
    {
        GatewayFastRoamingProbe.Parse("###ACL\r\nACL enabled\r\n\r\n#00 type 1 : ACTIVE\r\nETHER_TYPE: 0x88CC\r\n")!
            .RulePresent.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("###ACL\nsh: swconfig: not found\n###TC eth4\n")]
    [InlineData("###ACL\nACL enabled\n")]
    [InlineData("###ACL\nACL enabled\n#00 ethertype=88b7 dst=9\n")]
    [InlineData("###ACL\nUnknown attribute \"acl_table\"\n")]
    public void UnreadableTable_IsUnknown_NotAbsent(string? output) =>
        GatewayFastRoamingProbe.Parse(output).Should().BeNull();

    [Fact]
    public void Command_DropsUnsafeInterfaceNames()
    {
        GatewayFastRoamingProbe.BuildCommand(["eth4", "eth5; reboot"]).Should().Contain("dev eth4 ingress").And.NotContain("reboot");
    }
}
