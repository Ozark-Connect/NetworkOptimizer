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

    // Two hex digits read as a MAC prefix once a separator is typed, in any separator, against a MAC stored in any form;
    // one digit, or two with no separator, stays text so a stray character cannot match the whole list.
    [Theory]
    [InlineData("aa-", "aa:bb:cc:dd:ee:ff", true)]
    [InlineData("aa:", "AABBCCDDEEFF", true)]
    [InlineData("AA.", "aa-bb-cc-dd-ee-ff", true)]
    [InlineData("a:", "AABBCCDDEEFF", false)]
    [InlineData("bb", "00:11:22:33:44:bb", true)]
    [InlineData("bc", "00:11:22:33:44:bb", false)]
    // The last four of a MAC, as read off a label, in any form.
    [InlineData("eeff", "aa:bb:cc:dd:ee:ff", true)]
    [InlineData("ee:ff", "AABBCCDDEEFF", true)]
    [InlineData("EE-FF", "aa:bb:cc:dd:ee:ff", true)]
    [InlineData("eef0", "aa:bb:cc:dd:ee:ff", false)]
    public void Matches_ShortMacPrefix_WithASeparator(string typed, string mac, bool expected) =>
        Assert.Equal(expected, new ClientSearch(typed).Matches("Device", mac, null));

    // A separator typed is one between the MAC's pairs, never the middle of a pair; none typed matches any run of digits.
    [Theory]
    [InlineData("15:a", false)]
    [InlineData("15-a", false)]
    [InlineData("7:1", false)]
    [InlineData("5a:", true)]
    [InlineData("71:5", true)]
    [InlineData("1:71", true)]
    [InlineData("0011.715a", true)]
    [InlineData("15a", true)]
    public void Matches_ASeparator_OnlyBetweenPairs(string typed, bool expected) =>
        Assert.Equal(expected, new ClientSearch(typed).Matches("Device", "00:11:71:5a:cc:dd", null));

    // Every way a reader types the last four of a MAC as it goes, each keystroke still finding the device.
    [Theory]
    [InlineData("0a")]
    [InlineData("0a:")]
    [InlineData("0a-")]
    [InlineData("0a:2")]
    [InlineData("0a-2")]
    [InlineData("0a2")]
    [InlineData("0a2b")]
    [InlineData("0a-2b")]
    [InlineData("0a:2b")]
    [InlineData("0A:2B")]
    [InlineData("0a.2b")]
    public void Matches_LastFourOfMac_AsTyped(string typed)
    {
        Assert.True(new ClientSearch(typed).Matches("Device", "aa:bb:cc:dd:0a:2b", null));
        Assert.True(new ClientSearch(typed).Matches("Device", "AA-BB-CC-DD-0A-2B", null));
        Assert.True(new ClientSearch(typed).Matches("Device", "aabbccdd0a2b", null));
    }
}
