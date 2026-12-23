using System.Net.Sockets;
using FluentAssertions;
using NetworkOptimizer.Core.Helpers;
using Xunit;

namespace NetworkOptimizer.Core.Tests.Helpers;

public class IpRangeSetTests
{
    private static IpRangeSet Set(params string[] entries) => IpRangeSet.TryParse(entries)!;

    [Theory]
    [InlineData("192.0.2.0/24", "192.0.2.77", true)]
    [InlineData("192.0.2.0/24", "192.0.2.10-192.0.2.20", true)]
    [InlineData("192.0.2.9/24", "192.0.2.0/24", true)]
    [InlineData("192.0.2.0/25", "192.0.2.0/24", false)]
    [InlineData("192.0.2.0/24", "198.51.100.1", false)]
    [InlineData("2001:db8::/32", "2001:db8:1::/48", true)]
    [InlineData("0.0.0.0/0", "2001:db8::1", false)]
    public void Contains_ComparesAddressesRangesAndCidrs(string outer, string inner, bool expected) =>
        Set(outer).Contains(Set(inner)).Should().Be(expected);

    [Fact]
    public void AdjacentEntries_MergeIntoOneRange() =>
        Set("192.0.2.0/25", "192.0.2.128/25").Contains(Set("192.0.2.0/24")).Should().BeTrue();

    [Theory]
    [InlineData("host.example")]
    [InlineData("192.0.2.0/33")]
    [InlineData("192.0.2.9-192.0.2.1")]
    [InlineData("192.0.2.1-2001:db8::1")]
    [InlineData("")]
    public void TryParse_AnUnreadableEntry_FailsTheWholeList(string bad) =>
        IpRangeSet.TryParse(["192.0.2.1", bad]).Should().BeNull();

    [Fact]
    public void Except_LeavesBothEndsOfACutRange()
    {
        var left = Set("192.0.2.0/24").Except(Set("192.0.2.64-192.0.2.127"));

        left.Contains(Set("192.0.2.0-192.0.2.63", "192.0.2.128-192.0.2.255")).Should().BeTrue();
        left.Overlaps(Set("192.0.2.64-192.0.2.127")).Should().BeFalse();
        Set("192.0.2.0/24").Except(Set("192.0.0.0/16")).IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void IntersectAndOnly_KeepTheSharedPart()
    {
        Set("192.0.2.0/24").Intersect(Set("192.0.2.200-198.51.100.1")).Contains(Set("192.0.2.200-192.0.2.255")).Should().BeTrue();
        Set("192.0.2.0/24").Intersect(Set("198.51.100.0/24")).IsEmpty.Should().BeTrue();
        Set("192.0.2.1", "2001:db8::1").Only(AddressFamily.InterNetworkV6).Overlaps(Set("192.0.2.1")).Should().BeFalse();
    }

    [Fact]
    public void AddressSpaceEnds_DoNotOverflow() =>
        Set("0.0.0.0/0").Except(Set("255.255.255.255", "0.0.0.0")).Contains(Set("0.0.0.1-255.255.255.254")).Should().BeTrue();

    [Fact]
    public void EveryOperation_MatchesPlainSets()
    {
        var random = new Random(7);
        for (var round = 0; round < 2000; round++)
        {
            var (a, plainA) = Some();
            var (b, plainB) = Some();
            a.Contains(b).Should().Be(plainB.IsSubsetOf(plainA));
            a.Overlaps(b).Should().Be(plainA.Overlaps(plainB));
            Members(a.Except(b)).Should().Equal(plainA.Except(plainB).Order());
            Members(a.Intersect(b)).Should().Equal(plainA.Intersect(plainB).Order());
            Members(a.Union(b)).Should().Equal(plainA.Union(plainB).Order());
        }

        (IpRangeSet, HashSet<int>) Some()
        {
            var ranges = Enumerable.Range(0, random.Next(0, 5)).Select(_ => (Low: random.Next(0, 24), Size: random.Next(0, 6))).ToList();
            return (IpRangeSet.TryParse(ranges.Select(r => $"192.0.2.{r.Low}-192.0.2.{r.Low + r.Size}"))!,
                ranges.SelectMany(r => Enumerable.Range(r.Low, r.Size + 1)).ToHashSet());
        }

        static IEnumerable<int> Members(IpRangeSet set) => Enumerable.Range(0, 32).Where(i => set.Overlaps(Set($"192.0.2.{i}")));
    }

    [Theory]
    [InlineData("aa:bb:cc:dd:ee:ff", true)]
    [InlineData("00:11:22:33:44:55", false)]
    [InlineData("A6-11-22-33-44-55", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsLocallyAdministered_ReadsThePrivateBit(string? mac, bool expected) =>
        MacAddressUtilities.IsLocallyAdministered(mac).Should().Be(expected);

    [Fact]
    public void Normalize_GivesLowerCaseWithColons() =>
        MacAddressUtilities.Normalize(" AA-BB-CC-DD-EE-FF ").Should().Be("aa:bb:cc:dd:ee:ff");
}
