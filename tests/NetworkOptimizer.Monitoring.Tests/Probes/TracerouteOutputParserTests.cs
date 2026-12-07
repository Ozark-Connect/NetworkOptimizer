using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Monitoring.Probes;
using Xunit;

namespace NetworkOptimizer.Monitoring.Tests.Probes;

public class TracerouteOutputParserTests
{
    private static readonly ProbeTarget Target = new("203.0.113.10", ProbeMode.Icmp);
    private static readonly ProbeVantage Vantage = ProbeVantage.Server;

    [Fact]
    public void Parse_StandardLinuxOutput_ExtractsHopsWithRtts()
    {
        var output = """
            traceroute to 203.0.113.10 (203.0.113.10), 30 hops max, 60 byte packets
             1  10.0.0.1 (10.0.0.1)  1.234 ms  1.345 ms  1.456 ms
             2  192.0.2.1 (192.0.2.1)  5.6 ms  5.7 ms  5.8 ms
             3  cr1.example.net (198.51.100.1)  10.1 ms  10.2 ms  10.3 ms
             4  * * *
             5  203.0.113.10 (203.0.113.10)  20.5 ms  20.6 ms  20.7 ms
            """;

        var r = TracerouteOutputParser.Parse(output, Target, Vantage, ProbeMode.Icmp);

        r.Hops.Should().HaveCount(5);
        r.Reached.Should().BeTrue();

        r.Hops[0].Address.Should().Be("10.0.0.1");
        r.Hops[0].RttAvgMs.Should().BeApproximately(1.345, 0.01);
        r.Hops[0].Responses.Should().Be(3);

        r.Hops[2].Hostname.Should().Be("cr1.example.net");
        r.Hops[2].Address.Should().Be("198.51.100.1");

        r.Hops[3].Responded.Should().BeFalse();
        r.Hops[3].Address.Should().BeNull();

        r.Hops[4].Address.Should().Be("203.0.113.10");
    }

    [Fact]
    public void Parse_Ipv6Output_ExtractsAddressesAndHostnames()
    {
        var target = new ProbeTarget("2001:db8:ffff::8888", ProbeMode.Icmp);
        var output = """
            traceroute to 2001:db8:ffff::8888 (2001:db8:ffff::8888), 30 hops max, 80 byte packets
             1  lo0.cr1.example.net (2001:db8:1:1::51)  2.627 ms  2.357 ms  2.396 ms
             2  2001:db8:2:1::202c (2001:db8:2:1::202c)  2.191 ms  2.121 ms  2.206 ms
             3  2001:db8:3::51ed (2001:db8:3::51ed)  4.193 ms 2001:db8:3::8935 (2001:db8:3::8935)  3.782 ms  4.041 ms
             4  * * *
             5  2001:DB8:FFFF:0::8888 (2001:DB8:FFFF:0::8888)  4.5 ms  4.6 ms  4.7 ms
            """;

        var r = TracerouteOutputParser.Parse(output, target, Vantage, ProbeMode.Icmp);

        r.Hops.Should().HaveCount(5);
        r.Hops[0].Hostname.Should().Be("lo0.cr1.example.net");
        r.Hops[0].Address.Should().Be("2001:db8:1:1::51");
        r.Hops[1].Address.Should().Be("2001:db8:2:1::202c");
        r.Hops[2].Address.Should().Be("2001:db8:3::51ed");
        r.Hops[2].Responses.Should().Be(3);
        r.Hops[3].Responded.Should().BeFalse();
        r.Reached.Should().BeTrue();
        r.ResolvedAddress.Should().BeNull();
    }

    [Fact]
    public void Parse_NoHopLines_ReportsWhatTheBinarySaid()
    {
        var target = new ProbeTarget("dns.example", ProbeMode.Icmp, SourceInterface: "eth9");
        var r = TracerouteOutputParser.Parse("connect: Network is unreachable\n", target, Vantage, ProbeMode.Icmp);

        r.Hops.Should().BeEmpty();
        r.ErrorMessage.Should().Be("connect: Network is unreachable");
        TracerouteOutputParser.NoIpv6RouteOnBind(r, target).Should().BeTrue();
    }

    [Theory]
    [InlineData("dns.example", null)]         // not bound: the default route was tried, nothing to retry
    [InlineData("203.0.113.10", "eth9")]       // an address picks its own family
    public void NoIpv6RouteOnBind_OnlyABoundName(string address, string? bind)
    {
        var target = new ProbeTarget(address, ProbeMode.Icmp, SourceInterface: bind);
        var r = TracerouteOutputParser.Parse("connect: Network is unreachable\n", target, Vantage, ProbeMode.Icmp);

        TracerouteOutputParser.NoIpv6RouteOnBind(r, target).Should().BeFalse();
    }

    [Fact]
    public void Parse_HopsAnswered_HasNoErrorMessage()
    {
        var r = TracerouteOutputParser.Parse(
            "traceroute to 203.0.113.10 (203.0.113.10), 30 hops max\n 1  203.0.113.10  1.0 ms\n", Target, Vantage, ProbeMode.Icmp);

        r.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public void Parse_Ipv6NumericOutput_ExtractsAddressesWithoutParens()
    {
        var target = new ProbeTarget("2001:db8:ffff::8888", ProbeMode.Icmp);
        var output = """
            traceroute to 2001:db8:ffff::8888 (2001:db8:ffff::8888), 3 hops max, 80 byte packets
             1  2001:db8:1:1::51  2.104 ms  1.861 ms  1.951 ms
             2  2001:db8:ffff::8888  2.183 ms  2.160 ms  2.163 ms
            """;

        var r = TracerouteOutputParser.Parse(output, target, Vantage, ProbeMode.Icmp);

        r.Hops[0].Address.Should().Be("2001:db8:1:1::51");
        r.Hops[0].RttMinMs.Should().BeApproximately(1.861, 0.001);
        r.Hops[1].Address.Should().Be("2001:db8:ffff::8888");
        r.Reached.Should().BeTrue();
    }

    [Fact]
    public void Parse_BusyBoxOutput_ExtractsHopsWithoutParens()
    {
        // busybox traceroute often emits "ip rtt rtt rtt" without parenthesized hostname.
        var output = """
            traceroute to 1.1.1.1 (1.1.1.1), 30 hops max
             1  10.0.0.1  1.2 ms  1.3 ms  1.4 ms
             2  *  *  *
             3  1.1.1.1  3.0 ms  3.1 ms  3.2 ms
            """;

        var r = TracerouteOutputParser.Parse(output, new ProbeTarget("1.1.1.1", ProbeMode.Icmp), Vantage, ProbeMode.Icmp);

        r.Hops.Should().HaveCount(3);
        r.Hops[0].Address.Should().Be("10.0.0.1");
        r.Hops[1].Responded.Should().BeFalse();
        r.Hops[2].Address.Should().Be("1.1.1.1");
        r.Reached.Should().BeTrue();
    }

    [Fact]
    public void Parse_EmptyOutput_ReturnsErrorResult()
    {
        var r = TracerouteOutputParser.Parse("", Target, Vantage, ProbeMode.Icmp);

        r.Hops.Should().BeEmpty();
        r.Reached.Should().BeFalse();
        r.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Parse_BackHops_ReadsReturnCountsAndFillsInTheUnprintedOnes()
    {
        // --back prints a count only where the return differs from the forward hop count, so a
        // hop without one came home by as many hops as it went out.
        var output = """
            traceroute to 203.0.113.10 (203.0.113.10), 30 hops max, 60 byte packets
             1  10.0.0.1 (10.0.0.1)  1.2 ms  1.3 ms  1.4 ms
             2  192.0.2.1 (192.0.2.1)  5.6 ms '-4'  5.7 ms '-4'  5.8 ms '-5'
             3  192.0.2.9 (192.0.2.9)  7.1 ms '-12'  7.2 ms  7.3 ms
             4  * * *
             5  203.0.113.10 (203.0.113.10)  20.5 ms '-9'  20.6 ms '-9'  20.7 ms '-9'
            """;

        var r = TracerouteOutputParser.Parse(output, Target, Vantage, ProbeMode.Icmp, backHopsReported: true);

        r.Hops[0].ReturnHops.Should().Be(1);
        r.Hops[1].ReturnHops.Should().Be(4);
        r.Hops[1].Responses.Should().Be(3);
        r.Hops[1].RttMinMs.Should().BeApproximately(5.6, 0.01);
        // One odd reply among symmetric ones does not make the hop asymmetric.
        r.Hops[2].ReturnHops.Should().Be(3);
        r.Hops[3].ReturnHops.Should().BeNull();
        r.Hops[4].ReturnHops.Should().Be(9);
        r.Reached.Should().BeTrue();
    }

    [Fact]
    public void Parse_WithoutBack_LeavesReturnHopsUnknown()
    {
        var output = " 1  10.0.0.1 (10.0.0.1)  1.2 ms  1.3 ms";

        var r = TracerouteOutputParser.Parse(output, Target, Vantage, ProbeMode.Icmp);

        r.Hops[0].ReturnHops.Should().BeNull();
    }

    [Theory]
    [InlineData(55, 10)]
    [InlineData(64, 1)]
    [InlineData(120, 9)]
    [InlineData(250, 6)]
    [InlineData(null, null)]
    [InlineData(0, null)]
    public void ReturnHopsFromReplyTtl_CountsFromTheNearestInitialTtl(int? ttl, int? expected)
    {
        TraceHop.ReturnHopsFromReplyTtl(ttl).Should().Be(expected);
    }

    [Fact]
    public void Parse_HostnameTarget_ReadsTheResolvedAddressAndReachesIt()
    {
        var output = """
            traceroute to speedtest.example (203.0.113.10), 30 hops max, 60 byte packets
             1  10.0.0.1 (10.0.0.1)  1.2 ms
             2  203.0.113.10 (203.0.113.10)  20.5 ms
            """;

        var r = TracerouteOutputParser.Parse(output, new ProbeTarget("speedtest.example", ProbeMode.Icmp), Vantage, ProbeMode.Icmp);

        r.ResolvedAddress.Should().Be("203.0.113.10");
        r.Reached.Should().BeTrue();
    }
}
