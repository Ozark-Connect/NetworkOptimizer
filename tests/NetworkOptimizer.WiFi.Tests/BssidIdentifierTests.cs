using FluentAssertions;
using Xunit;

namespace NetworkOptimizer.WiFi.Tests;

public class BssidIdentifierTests
{
    public class IdentifyByBssid
    {
        [Fact]
        public void ReturnsNull_WhenBssidIsNull()
        {
            BssidIdentifier.IdentifyByBssid(null).Should().BeNull();
        }

        [Fact]
        public void ReturnsNull_WhenBssidIsEmpty()
        {
            BssidIdentifier.IdentifyByBssid("").Should().BeNull();
        }

        [Fact]
        public void ReturnsXboxWiFiDirect_ForMatchingBssid_ColonSeparator()
        {
            BssidIdentifier.IdentifyByBssid("62:45:AA:BB:CC:DD").Should().Be("Xbox Wi-Fi Direct");
        }

        [Fact]
        public void ReturnsXboxWiFiDirect_ForMatchingBssid_DashSeparator()
        {
            BssidIdentifier.IdentifyByBssid("62-45-AA-BB-CC-DD").Should().Be("Xbox Wi-Fi Direct");
        }

        [Fact]
        public void ReturnsXboxWiFiDirect_ForMatchingBssid_NoSeparator()
        {
            BssidIdentifier.IdentifyByBssid("6245AABBCCDD").Should().Be("Xbox Wi-Fi Direct");
        }

        [Fact]
        public void ReturnsXboxWiFiDirect_ForMatchingBssid_DotSeparator()
        {
            BssidIdentifier.IdentifyByBssid("6245.AABB.CCDD").Should().Be("Xbox Wi-Fi Direct");
        }

        [Fact]
        public void ReturnsXboxWiFiDirect_ForMatchingBssid_LowerCase()
        {
            BssidIdentifier.IdentifyByBssid("62:45:aa:bb:cc:dd").Should().Be("Xbox Wi-Fi Direct");
        }

        [Fact]
        public void ReturnsNull_ForUnknownBssid()
        {
            BssidIdentifier.IdentifyByBssid("AA:BB:CC:DD:EE:FF").Should().BeNull();
        }

        [Fact]
        public void ReturnsNull_ForInvalidBssidLength()
        {
            BssidIdentifier.IdentifyByBssid("62:45:AA").Should().BeNull();
        }

        [Fact]
        public void ReturnsNull_ForBssidTooLong()
        {
            BssidIdentifier.IdentifyByBssid("62:45:AA:BB:CC:DD:EE").Should().BeNull();
        }
    }

    public class GetDisplayName
    {
        [Fact]
        public void ReturnsSsid_WhenSsidIsProvided()
        {
            BssidIdentifier.GetDisplayName("MyNetwork", "62:45:AA:BB:CC:DD").Should().Be("MyNetwork");
        }

        [Fact]
        public void ReturnsHiddenWithIdentifier_ForKnownBssid()
        {
            BssidIdentifier.GetDisplayName(null, "62:45:AA:BB:CC:DD").Should().Be("(Hidden: Xbox Wi-Fi Direct)");
        }

        [Fact]
        public void ReturnsHiddenWithIdentifier_ForKnownBssid_EmptySsid()
        {
            BssidIdentifier.GetDisplayName("", "62:45:AA:BB:CC:DD").Should().Be("(Hidden: Xbox Wi-Fi Direct)");
        }

        [Fact]
        public void ReturnsHidden_ForUnknownBssid()
        {
            BssidIdentifier.GetDisplayName(null, "AA:BB:CC:DD:EE:FF").Should().Be("(Hidden)");
        }

        [Fact]
        public void ReturnsHidden_ForNullBssid()
        {
            BssidIdentifier.GetDisplayName(null, null).Should().Be("(Hidden)");
        }

        [Fact]
        public void ReturnsSsid_EvenWhenBssidIsNull()
        {
            BssidIdentifier.GetDisplayName("MyNetwork", null).Should().Be("MyNetwork");
        }
    }

    public class WiFiAware
    {
        [Theory]
        [InlineData("50:6F:9A:01:00:00")]
        [InlineData("50:6f:9a:01:ab:cd")]
        public void IdentifiesNanClusterId(string bssid)
        {
            BssidIdentifier.GetDisplayName(null, bssid).Should().Be("(Hidden: Wi-Fi Aware)");
        }

        [Fact]
        public void OtherWiFiAllianceAddresses_StayUnidentified()
        {
            BssidIdentifier.GetDisplayName(null, "50:6F:9A:02:00:00").Should().Be("(Hidden)");
        }
    }

    public class WiFiDirect
    {
        private static readonly Dictionary<string, string> Clients =
            BssidIdentifier.IndexClientNames(new (string?, string?)[]
            {
                ("00:11:22:33:44:55", "Living Room TV"),
                ("aa:bb:cc:dd:ee:00", "Laptop"),
            });

        [Fact]
        public void ClientMac_ClearsLocallyAdministeredBit()
        {
            BssidIdentifier.WiFiDirectClientMac("02:11:22:33:44:55").Should().Be("00:11:22:33:44:55");
        }

        [Theory]
        [InlineData("00:11:22:33:44:55")] // universal address
        [InlineData("03:11:22:33:44:55")] // multicast
        [InlineData("not-a-mac")]
        [InlineData("ZZ:11:22:33:44:55")]
        [InlineData(null)]
        public void ClientMac_IsNull_ForNonLocalUnicast(string? bssid)
        {
            BssidIdentifier.WiFiDirectClientMac(bssid).Should().BeNull();
        }

        [Theory]
        [InlineData("02:11:22:33:44:55")]
        [InlineData("02-11-22-33-44-55")]
        [InlineData("021122334455")]
        public void NamesHiddenBssid_AfterTheClientItDerivesFrom(string bssid)
        {
            BssidIdentifier.GetDisplayName(null, bssid, Clients).Should().Be("(Hidden: Wi-Fi Direct, Living Room TV)");
        }

        [Fact]
        public void LocalBssid_WithNoMatchingClient_StaysHidden()
        {
            BssidIdentifier.GetDisplayName(null, "02:99:88:77:66:55", Clients).Should().Be("(Hidden)");
        }

        [Fact]
        public void ClientMacItself_IsNotWiFiDirect()
        {
            BssidIdentifier.GetDisplayName(null, "00:11:22:33:44:55", Clients).Should().Be("(Hidden)");
        }

        [Fact]
        public void OtherOctetsMustMatchExactly()
        {
            BssidIdentifier.GetDisplayName(null, "02:11:22:33:44:56", Clients).Should().Be("(Hidden)");
        }

        [Fact]
        public void BroadcastSsid_Wins()
        {
            BssidIdentifier.GetDisplayName("DIRECT-ab-TV", "02:11:22:33:44:55", Clients).Should().Be("DIRECT-ab-TV");
        }

        [Fact]
        public void KnownPrefix_WinsOverClientMatch()
        {
            var clients = BssidIdentifier.IndexClientNames(new (string?, string?)[] { ("60:45:aa:bb:cc:dd", "Console") });
            BssidIdentifier.GetDisplayName(null, "62:45:AA:BB:CC:DD", clients).Should().Be("(Hidden: Xbox Wi-Fi Direct)");
        }

        [Fact]
        public void NoClients_KeepsTwoArgumentBehavior()
        {
            BssidIdentifier.GetDisplayName(null, "02:11:22:33:44:55", null).Should().Be("(Hidden)");
        }

        [Fact]
        public void IndexClientNames_SkipsBlankNamesAndBadMacs_FirstNameWins()
        {
            var index = BssidIdentifier.IndexClientNames(new (string?, string?)[]
            {
                ("00:11:22:33:44:55", "First"),
                ("00-11-22-33-44-55", "Second"),
                ("aa:bb:cc:dd:ee:ff", " "),
                ("bad", "Bad"),
                (null, "NoMac"),
            });
            index.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, string>("00:11:22:33:44:55", "First"));
        }
    }
}
