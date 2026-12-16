using FluentAssertions;
using NetworkOptimizer.Core.Helpers;
using Xunit;

namespace NetworkOptimizer.Core.Tests;

public class RouterInterfaceNamesTests
{
    [Theory]
    [InlineData("ae1013-0.icr01.sn6.ntwk.msn.net", "ae1013-0", "Link bundle")]
    [InlineData("be26.ear01.dfw33.ntwk.msn.net", "be26", "Link bundle")]
    [InlineData("ae-0.r24.dllstx09.us.bb.gin.ntt.net", "ae-0", "Link bundle")]
    [InlineData("xe-0-0-23-2.a01.miamfl02.us.ce.gin.ntt.net", "xe-0-0-23-2", "10G port")]
    [InlineData("te-0-2-0-0.bbr01.example.net", "te-0-2-0-0", "10G port")]
    [InlineData("hu0-0-0-1.core1.example.net", "hu0-0-0-1", "100G port")]
    [InlineData("et-1-0-0.cr1.example.net", "et-1-0-0", "Ethernet port")]
    [InlineData("ge-1-0-0.edge1.example.net", "ge-1-0-0", "1G port")]
    [InlineData("lag-101.ear1.littlerock2.level3.net", "lag-101", "Link bundle")]
    [InlineData("if-ae-2-2.tcore1.example.net", "ae-2-2", "Link bundle")]
    // The interface after the router's own name, in the same label.
    [InlineData("dalsbprj01-ae2.rd.dl.cox.net", "ae2", "Link bundle")]
    [InlineData("lo0.cr1.example.net", "lo0", "Loopback")]
    public void Describe_NamesTheInterface(string hostname, string token, string label) =>
        RouterInterfaceNames.Describe(hostname).Should().Be((token, label));

    [Theory]
    // A prefix with no number is a word, not an interface.
    [InlineData("be.example.net")]
    [InlineData("edge.dallas1.example.net")]
    [InlineData("cgnat-gw01.lit.cox.net")]
    // Only the first label names an interface; the router and site labels never do.
    [InlineData("router1.ae2.example.net")]
    [InlineData("example.net")]
    [InlineData("")]
    [InlineData(null)]
    public void Describe_NothingWithoutAnInterface(string? hostname) =>
        RouterInterfaceNames.Describe(hostname).Should().BeNull();
}
