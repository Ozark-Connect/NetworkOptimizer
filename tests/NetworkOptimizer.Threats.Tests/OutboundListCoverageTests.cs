using FluentAssertions;
using NetworkOptimizer.Threats.Blocking;
using Xunit;

namespace NetworkOptimizer.Threats.Tests;

/// <summary>Which reads find a device's allowed contact with a listed address, as the lists and exceptions change.</summary>
public class OutboundListCoverageTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Applied = T0.AddMinutes(2);

    private static OutboundListCoverage Cycle(OutboundListCoverage? last, DateTime at, string[] entries, params BlockingException[] exceptions) =>
        OutboundListCoverage.Next(last, PublicListMatcher.Empty, entries, exceptions, at, at.AddMinutes(2));

    private static BlockingException Out(string? device = null, string? address = null, int? port = null, int? to = null) => new()
    {
        Id = "x",
        Direction = ExceptionDirection.Outbound,
        Device = device,
        Address = address,
        Protocol = port == null ? ExceptionProtocol.Any : ExceptionProtocol.Tcp,
        PortFrom = port,
        PortTo = to ?? port,
    };

    [Fact]
    public void NewEntry_IsLookedUp_UntilTheAgentHoldsIt()
    {
        var c = Cycle(Cycle(null, T0, ["203.0.113.5"]), T0.AddMinutes(10), ["203.0.113.5", "203.0.113.6"]);

        c.Reads(T0).Should().BeNull("nothing was blocked yet");
        c.Reads(T0.AddMinutes(5))!.Single().DestinationIps.Should().Equal("203.0.113.6");
        c.Reads(T0.AddMinutes(11))!.Single().DestinationIps.Should().Equal("203.0.113.6");
        c.Reads(T0.AddMinutes(12)).Should().BeEmpty();
    }

    [Fact]
    public void EntryThatLeftAndCameBack_IsNew()
    {
        var c = Cycle(Cycle(Cycle(null, T0, ["203.0.113.5"]), T0.AddMinutes(10), []), T0.AddMinutes(20), ["203.0.113.5"]);

        c.Reads(T0.AddMinutes(15))!.Single().DestinationIps.Should().Equal("203.0.113.5");
    }

    [Theory]
    [InlineData("203.0.113.6/31", 2)]
    [InlineData("203.0.113.0/24", 256)]
    [InlineData("203.0.113.7/32", 1)]
    public void SmallRange_IsWrittenOut(string range, int addresses)
    {
        var c = Cycle(Cycle(null, T0, []), T0.AddMinutes(10), [range]);

        var reads = c.Reads(T0.AddMinutes(5))!;
        reads.Should().OnlyContain(r => r.DestinationIps!.Length <= OutboundListCoverage.AddressesPerRead && r.DestinationIps.All(a => !a.Contains('/')));
        reads.SelectMany(r => r.DestinationIps!).Distinct().Should().HaveCount(addresses).And.OnlyContain(a => a.StartsWith("203.0.113."));
    }

    [Theory]
    [InlineData("203.0.112.0/23")]
    [InlineData("2001:db8::/32")]
    public void LargeRange_NeedsEveryFlow_UntilTheAgentHoldsIt(string range)
    {
        var c = Cycle(Cycle(null, T0, []), T0.AddMinutes(10), [range]);

        c.Reads(T0.AddMinutes(11)).Should().BeNull();
        c.Reads(T0.AddMinutes(12)).Should().BeEmpty();
    }

    [Fact]
    public void TooManyNewAddresses_AcrossCycles_NeedEveryFlow()
    {
        string[] Many(int n) => Enumerable.Range(0, n).Select(i => $"203.0.{i / 250}.{i % 250 + 1}").ToArray();
        var first = Cycle(Cycle(null, T0, []), T0.AddMinutes(10), Many(OutboundListCoverage.MaxNewAddresses));
        first.Reads(T0.AddMinutes(9)).Should().HaveCount(OutboundListCoverage.MaxNewAddresses / OutboundListCoverage.AddressesPerRead);

        var second = Cycle(first, T0.AddMinutes(11), Many(OutboundListCoverage.MaxNewAddresses + 1));
        second.Reads(T0.AddMinutes(12)).Should().BeNull();
        second.Reads(T0.AddMinutes(13)).Should().BeEmpty();
    }

    [Fact]
    public void ForgottenChange_StillNeedsEveryFlow_ForARangeFromBeforeIt()
    {
        var c = Cycle(Cycle(null, T0, []), T0.AddMinutes(10), ["203.0.113.5"]);
        c = Cycle(c, T0.AddMinutes(90), ["203.0.113.5"]);

        c.Reads(T0.AddMinutes(11)).Should().BeNull();
        c.Reads(T0.AddMinutes(12)).Should().BeEmpty();
    }

    [Fact]
    public void Exceptions_AreLookedUpByWhatNamesTheFewestFlows()
    {
        var c = Cycle(null, T0, [], Out(address: "203.0.113.9", port: 443), Out(device: "192.0.2.5", port: 22067),
            Out(device: "192.0.2.6", port: 443), Out(device: "192.0.2.7"), Out(port: 7600, to: 7602));

        var reads = c.Reads(Applied)!;
        reads.Should().HaveCount(3).And.OnlyContain(r => r.Direction == null, "a contact is judged by zone, and the console's direction can differ");
        reads.Single(r => r.DestinationIps != null).DestinationIps.Should().Equal("203.0.113.9");
        reads.Single(r => r.DestinationPorts != null).DestinationPorts.Should().Equal("7600", "7601", "7602", "22067");
        reads.Single(r => r.SourceIps != null).SourceIps.Should().BeEquivalentTo("192.0.2.6", "192.0.2.7");
    }

    [Fact]
    public void ExceptionNothingNarrows_NeedsEveryFlow()
    {
        Cycle(null, T0, [], Out(device: "192.0.0.0/16")).Reads(Applied).Should().BeNull();
        Cycle(null, T0, [], Out(port: 1024, to: 65535)).Reads(Applied).Should().BeNull();
    }

    [Fact]
    public void RemovedException_IsLookedUp_UntilTheAgentDropsIt()
    {
        var c = Cycle(Cycle(null, T0, [], Out(port: 22067)), T0.AddMinutes(10), []);
        c = Cycle(c, T0.AddMinutes(11), []);

        c.Reads(T0.AddMinutes(11))!.Single().DestinationPorts.Should().Equal("22067");
        c.Reads(T0.AddMinutes(12)).Should().BeEmpty();
    }

    [Fact]
    public void IPv6_IsAskedForInBothWritings() =>
        Cycle(Cycle(null, T0, []), T0.AddMinutes(10), ["2001:db8::1"]).Reads(T0.AddMinutes(5))!.Single()
            .DestinationIps.Should().Equal("2001:db8::1", "2001:db8:0:0:0:0:0:1");
}
