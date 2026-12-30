using FluentAssertions;
using NetworkOptimizer.Core.Helpers;
using Xunit;

namespace NetworkOptimizer.Core.Tests.Helpers;

public class MacAddressUtilitiesTests
{
    [Theory]
    [InlineData("AA-BB-CC-DD-EE-FF")]
    [InlineData("aa:bb:cc:dd:ee:ff")]
    [InlineData(" AABBCCDDEEFF ")]
    public void Bare_EverySpellingComparesEqual(string mac) =>
        MacAddressUtilities.Bare(mac).Should().Be("aabbccddeeff");

    [Fact]
    public void Bare_NullIsEmpty() => MacAddressUtilities.Bare(null).Should().BeEmpty();
}
