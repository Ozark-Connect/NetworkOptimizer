using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

public class ClientSearchTests
{
    [Theory]
    [InlineData("office", true)]
    [InlineData("printer office", true)]
    [InlineData("office laptop", false)]
    [InlineData("192.0.2.1", true)]
    [InlineData("aabbcc", true)]
    [InlineData("AA-BB-CC-DD", true)]
    [InlineData("cisco systems", true)]
    [InlineData("nora", false)]
    [InlineData("  ", true)]
    public void Matches_NameWordsAddressMacAndVendor(string typed, bool expected) =>
        Assert.Equal(expected, new ClientSearch(typed).Matches("Office Printer", "aa:bb:cc:dd:ee:ff", "Cisco Systems, Inc", "192.0.2.10"));
}
