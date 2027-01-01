using FluentAssertions;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.WiFi.Tests;

public class WiFiAnalysisHelpersTests
{
    public class UtilizationByRadio
    {
        // Shape of a stat/report/5minutes.ap response: every row names its AP in "ap".
        private const string TwoApReport = """
            [
              { "time": 1762500000000, "ap": "AA:BB:CC:DD:EE:01", "o": "ap", "ng-cu_total": 70, "na-cu_total": 10 },
              { "time": 1762500300000, "ap": "AA:BB:CC:DD:EE:01", "o": "ap", "ng-cu_total": 90, "na-cu_total": 20 },
              { "time": 1762500000000, "ap": "aa:bb:cc:dd:ee:02", "o": "ap", "ng-cu_total": 30 },
              { "time": 1762500300000, "ap": "aa:bb:cc:dd:ee:02", "o": "ap", "ng-cu_total": 50 },
              { "time": 1762500300000, "ng-cu_total": 99 }
            ]
            """;

        [Fact]
        public void OneReportForTwoAps_SplitsPerApAndBand()
        {
            using var doc = System.Text.Json.JsonDocument.Parse(TwoApReport);
            var rows = Providers.UniFiLiveDataProvider.ParseApMetrics(doc.RootElement);

            rows.Select(r => r.ApMac).Should().Equal("AA:BB:CC:DD:EE:01", "AA:BB:CC:DD:EE:01", "aa:bb:cc:dd:ee:02", "aa:bb:cc:dd:ee:02", null);

            var byRadio = WiFiAnalysisHelpers.UtilizationByRadio(rows);
            byRadio.Should().HaveCount(3, "a row with no AP cannot be attributed");
            byRadio[("aa:bb:cc:dd:ee:01", RadioBand.Band2_4GHz)].Should().Be((80.0, 90.0));
            byRadio[("aa:bb:cc:dd:ee:01", RadioBand.Band5GHz)].Should().Be((15.0, 20.0));
            byRadio[("aa:bb:cc:dd:ee:02", RadioBand.Band2_4GHz)].Should().Be((40.0, 50.0));
        }

        [Fact]
        public void ClientCount_IsTheIntervalAverageRounded_AndNullWithNoReading()
        {
            using var doc = System.Text.Json.JsonDocument.Parse(
                """[ { "time": 1762500000000, "ap": "aa:bb:cc:dd:ee:01", "ng-num_sta": 4.6, "na-num_sta": 0 } ]""");
            var row = Providers.UniFiLiveDataProvider.ParseApMetrics(doc.RootElement).Single();

            row.ByBand[RadioBand.Band2_4GHz].ClientCount.Should().Be(5);
            row.ByBand[RadioBand.Band5GHz].ClientCount.Should().Be(0);
            row.ByBand[RadioBand.Band6GHz].ClientCount.Should().BeNull();
        }
    }

    public class SortByIp
    {
        [Fact]
        public void ReturnsEmptyList_WhenInputIsEmpty()
        {
            var result = WiFiAnalysisHelpers.SortByIp(new List<AccessPointSnapshot>());
            result.Should().BeEmpty();
        }

        [Fact]
        public void ReturnsSingleAp_WhenOnlyOneAp()
        {
            var ap = CreateAp("AP1", "192.168.1.1");
            var result = WiFiAnalysisHelpers.SortByIp(new[] { ap });
            result.Should().ContainSingle().Which.Should().Be(ap);
        }

        [Fact]
        public void SortsNumericallNotLexicographically()
        {
            // Lexicographic: 192.168.1.10 < 192.168.1.2 (because "1" < "2")
            // Numeric: 192.168.1.2 < 192.168.1.10
            var ap2 = CreateAp("AP2", "192.168.1.2");
            var ap10 = CreateAp("AP10", "192.168.1.10");

            var result = WiFiAnalysisHelpers.SortByIp(new[] { ap10, ap2 });

            result[0].Ip.Should().Be("192.168.1.2");
            result[1].Ip.Should().Be("192.168.1.10");
        }

        [Fact]
        public void SortsAcrossOctets()
        {
            var ap1 = CreateAp("AP1", "10.0.0.1");
            var ap2 = CreateAp("AP2", "192.168.1.1");
            var ap3 = CreateAp("AP3", "172.16.0.1");

            var result = WiFiAnalysisHelpers.SortByIp(new[] { ap2, ap1, ap3 });

            result[0].Ip.Should().Be("10.0.0.1");
            result[1].Ip.Should().Be("172.16.0.1");
            result[2].Ip.Should().Be("192.168.1.1");
        }

        [Fact]
        public void SortsAGatewayByItsLanAddress()
        {
            var ap = CreateAp("AP1", "192.168.1.20");
            var gateway = CreateAp("Gateway", "203.0.113.5");
            gateway.DisplayIp = "192.168.1.1";

            WiFiAnalysisHelpers.SortByIp(new[] { ap, gateway }).Should().Equal(gateway, ap);
        }

        [Fact]
        public void PlacesNullIpsAtEnd()
        {
            var apWithIp = CreateAp("AP1", "192.168.1.1");
            var apNullIp = CreateAp("AP2", null);

            var result = WiFiAnalysisHelpers.SortByIp(new[] { apNullIp, apWithIp });

            result[0].Should().Be(apWithIp);
            result[1].Should().Be(apNullIp);
        }

        [Fact]
        public void PlacesInvalidIpsAtEnd()
        {
            var apWithIp = CreateAp("AP1", "192.168.1.1");
            var apInvalidIp = CreateAp("AP2", "not-an-ip");

            var result = WiFiAnalysisHelpers.SortByIp(new[] { apInvalidIp, apWithIp });

            result[0].Should().Be(apWithIp);
            result[1].Should().Be(apInvalidIp);
        }

        [Fact]
        public void PlacesIpv6AtEnd()
        {
            var apV4 = CreateAp("AP1", "192.168.1.1");
            var apV6 = CreateAp("AP2", "2001:db8::1");

            var result = WiFiAnalysisHelpers.SortByIp(new[] { apV6, apV4 });

            result[0].Should().Be(apV4);
            result[1].Should().Be(apV6);
        }

        private static AccessPointSnapshot CreateAp(string name, string? ip) => new()
        {
            Name = name,
            Ip = ip ?? "",
            Mac = "00:11:22:33:44:55"
        };
    }

    public class FilterOutMeshPairs
    {
        [Fact]
        public void ReturnsSameList_WhenLessThanTwoAps()
        {
            var ap = CreateAp("AP1", "aa:bb:cc:dd:ee:01");
            var input = new List<AccessPointSnapshot> { ap };

            var result = WiFiAnalysisHelpers.FilterOutMeshPairs(input, RadioBand.Band5GHz, 36);

            result.Should().ContainSingle().Which.Should().Be(ap);
        }

        [Fact]
        public void ReturnsEmptyList_WhenInputIsEmpty()
        {
            var result = WiFiAnalysisHelpers.FilterOutMeshPairs(
                new List<AccessPointSnapshot>(), RadioBand.Band5GHz, 36);

            result.Should().BeEmpty();
        }

        [Fact]
        public void ReturnsAllAps_WhenNoMeshRelationships()
        {
            var ap1 = CreateAp("AP1", "aa:bb:cc:dd:ee:01");
            var ap2 = CreateAp("AP2", "aa:bb:cc:dd:ee:02");
            var input = new List<AccessPointSnapshot> { ap1, ap2 };

            var result = WiFiAnalysisHelpers.FilterOutMeshPairs(input, RadioBand.Band5GHz, 36);

            result.Should().HaveCount(2);
            result.Should().Contain(ap1);
            result.Should().Contain(ap2);
        }

        [Fact]
        public void ReturnsEmptyList_WhenAllApsAreMeshPairs()
        {
            var parentMac = "aa:bb:cc:dd:ee:01";
            var childMac = "aa:bb:cc:dd:ee:02";

            var parent = CreateAp("Parent", parentMac);
            var child = CreateMeshChild("Child", childMac, parentMac, RadioBand.Band5GHz, 36);

            var input = new List<AccessPointSnapshot> { parent, child };

            var result = WiFiAnalysisHelpers.FilterOutMeshPairs(input, RadioBand.Band5GHz, 36);

            result.Should().BeEmpty();
        }

        [Fact]
        public void ReturnsNonMeshAps_WhenMixedWithMeshPairs()
        {
            var parentMac = "aa:bb:cc:dd:ee:01";
            var childMac = "aa:bb:cc:dd:ee:02";
            var standaloneMac = "aa:bb:cc:dd:ee:03";

            var parent = CreateAp("Parent", parentMac);
            var child = CreateMeshChild("Child", childMac, parentMac, RadioBand.Band5GHz, 36);
            var standalone = CreateAp("Standalone", standaloneMac);

            var input = new List<AccessPointSnapshot> { parent, child, standalone };

            var result = WiFiAnalysisHelpers.FilterOutMeshPairs(input, RadioBand.Band5GHz, 36);

            result.Should().ContainSingle().Which.Mac.Should().Be(standaloneMac);
        }

        [Fact]
        public void IsCaseInsensitiveForMacAddresses()
        {
            var parentMac = "AA:BB:CC:DD:EE:01"; // uppercase
            var childMac = "aa:bb:cc:dd:ee:02"; // lowercase

            var parent = CreateAp("Parent", parentMac);
            var child = CreateMeshChild("Child", childMac, parentMac.ToLowerInvariant(), RadioBand.Band5GHz, 36);

            var input = new List<AccessPointSnapshot> { parent, child };

            var result = WiFiAnalysisHelpers.FilterOutMeshPairs(input, RadioBand.Band5GHz, 36);

            result.Should().BeEmpty();
        }

        [Fact]
        public void DoesNotFilterMeshPairs_WhenBandDoesNotMatch()
        {
            var parentMac = "aa:bb:cc:dd:ee:01";
            var childMac = "aa:bb:cc:dd:ee:02";

            var parent = CreateAp("Parent", parentMac);
            var child = CreateMeshChild("Child", childMac, parentMac, RadioBand.Band2_4GHz, 6); // Different band

            var input = new List<AccessPointSnapshot> { parent, child };

            // Filtering for 5GHz should not affect 2.4GHz mesh pairs
            var result = WiFiAnalysisHelpers.FilterOutMeshPairs(input, RadioBand.Band5GHz, 36);

            result.Should().HaveCount(2);
        }

        [Fact]
        public void DoesNotFilterMeshPairs_WhenChannelDoesNotMatch()
        {
            var parentMac = "aa:bb:cc:dd:ee:01";
            var childMac = "aa:bb:cc:dd:ee:02";

            var parent = CreateAp("Parent", parentMac);
            var child = CreateMeshChild("Child", childMac, parentMac, RadioBand.Band5GHz, 44); // Different channel

            var input = new List<AccessPointSnapshot> { parent, child };

            // Filtering for channel 36 should not affect channel 44 mesh pairs
            var result = WiFiAnalysisHelpers.FilterOutMeshPairs(input, RadioBand.Band5GHz, 36);

            result.Should().HaveCount(2);
        }

        [Fact]
        public void FiltersMeshPairs_OnDerivedMloLinkBand()
        {
            // The child self-reports only its 5 GHz STA link; the 6 GHz MLO link is derived from
            // the parent's downlink_table. Sharing the 6 GHz channel is the backhaul, not
            // co-channel interference.
            var parentMac = "aa:bb:cc:dd:ee:01";
            var childMac = "aa:bb:cc:dd:ee:02";

            var parent = CreateAp("Parent", parentMac);
            var child = CreateMeshChild("Child", childMac, parentMac, RadioBand.Band5GHz, 40);
            child.MeshUplinkIsMlo = true;
            child.MeshUplinkLinks =
            [
                new MeshLinkInfo { Band = RadioBand.Band6GHz, Channel = 5 },
                new MeshLinkInfo { Band = RadioBand.Band5GHz, Channel = 40 },
            ];

            var input = new List<AccessPointSnapshot> { parent, child };

            WiFiAnalysisHelpers.FilterOutMeshPairs(input, RadioBand.Band6GHz, 5).Should().BeEmpty();
            WiFiAnalysisHelpers.FilterOutMeshPairs(input, RadioBand.Band5GHz, 40).Should().BeEmpty();
            // A 6 GHz channel the backhaul does not occupy still counts as interference.
            WiFiAnalysisHelpers.FilterOutMeshPairs(input, RadioBand.Band6GHz, 37).Should().HaveCount(2);
        }

        private static AccessPointSnapshot CreateAp(string name, string mac) => new()
        {
            Name = name,
            Mac = mac,
            Ip = "192.168.1.1",
            IsMeshChild = false
        };

        private static AccessPointSnapshot CreateMeshChild(
            string name,
            string mac,
            string parentMac,
            RadioBand uplinkBand,
            int uplinkChannel) => new()
        {
            Name = name,
            Mac = mac,
            Ip = "192.168.1.2",
            IsMeshChild = true,
            MeshParentMac = parentMac,
            MeshUplinkBand = uplinkBand,
            MeshUplinkChannel = uplinkChannel
        };
    }

    public class HourByRadio
    {
        private const string Report = """
            [
              { "time": 1762500000000, "ap": "AA:BB:CC:DD:EE:01", "na-cu_total": 10, "na-tx_retries": 50, "na-wifi_tx_attempts": 100 },
              { "time": 1762500300000, "ap": "AA:BB:CC:DD:EE:01", "na-cu_total": 20, "na-tx_retries": 900, "na-wifi_tx_attempts": 9900, "ng-cu_total": 40 },
              { "time": 1762500300000, "ap": "AA:BB:CC:DD:EE:01", "6e-tx_retries": 0, "6e-wifi_tx_attempts": 0 }
            ]
            """;

        [Fact]
        public void Retries_are_weighed_by_attempts_so_an_idle_five_minutes_is_only_the_peak()
        {
            using var doc = System.Text.Json.JsonDocument.Parse(Report);
            var hours = WiFiAnalysisHelpers.HourByRadio(Providers.UniFiLiveDataProvider.ParseApMetrics(doc.RootElement));

            hours[("aa:bb:cc:dd:ee:01", RadioBand.Band5GHz)].Should().Be(new RadioHour(15, 20, 9.5, 50));
        }

        [Fact]
        public void A_radio_with_no_attempts_has_no_retry_rate()
        {
            using var doc = System.Text.Json.JsonDocument.Parse(Report);
            var hours = WiFiAnalysisHelpers.HourByRadio(Providers.UniFiLiveDataProvider.ParseApMetrics(doc.RootElement));

            hours[("aa:bb:cc:dd:ee:01", RadioBand.Band2_4GHz)].Should().Be(new RadioHour(40, 40, null, null));
            hours.Should().NotContainKey(("aa:bb:cc:dd:ee:01", RadioBand.Band6GHz));
        }
    }
}
