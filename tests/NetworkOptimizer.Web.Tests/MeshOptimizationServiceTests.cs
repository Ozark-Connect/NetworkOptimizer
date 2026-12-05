using FluentAssertions;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>
/// The parsing and wording behind Re-pair Uplink on an MLO backhaul, where each link is its own
/// vwiresta interface and one of them can be down while the other carries the association.
/// </summary>
public class MeshOptimizationServiceTests
{
    private const string ParentMld = "aa:bb:cc:dd:ee:00";
    private const string OtherMld = "00:11:22:33:44:00";

    private const string BothLinksUp =
        "#sta vwiresta4\n" +
        "bssid=aa:bb:cc:dd:ee:03\nfreq=0\nssid=vwire-0000\nwpa_state=COMPLETED\n" +
        "ap_mld_addr=aa:bb:cc:dd:ee:00\nmlo_ap_mld=aa:bb:cc:dd:ee:00\nmlo_num_links=2\n" +
        "#sta vwiresta7\n" +
        "bssid=aa:bb:cc:dd:ee:02\nfreq=5200\nssid=vwire-0000\nwpa_state=COMPLETED\n" +
        "ap_mld_addr=aa:bb:cc:dd:ee:00\nmlo_ap_mld=aa:bb:cc:dd:ee:00\nmlo_num_links=2\n";

    private const string FiveGhzDown =
        "#sta vwiresta4\n" +
        "bssid=aa:bb:cc:dd:ee:03\nfreq=5975\nwpa_state=COMPLETED\n" +
        "ap_mld_addr=aa:bb:cc:dd:ee:00\nmlo_ap_mld=aa:bb:cc:dd:ee:00\n" +
        "#sta vwiresta7\n" +
        "bssid=00:00:00:00:00:00\nfreq=0\nwpa_state=COMPLETED\n";

    [Fact]
    public void ParseStaLinks_BothLinksUp_ReadsEachInterface()
    {
        var links = MeshOptimizationService.ParseStaLinks(BothLinksUp);

        links.Should().HaveCount(2);
        links[0].Should().Be(new MeshOptimizationService.StaLink("vwiresta4", "aa:bb:cc:dd:ee:03", ParentMld));
        links[1].Should().Be(new MeshOptimizationService.StaLink("vwiresta7", "aa:bb:cc:dd:ee:02", ParentMld));
        MeshOptimizationService.DownLinks(links).Should().BeEmpty();
    }

    [Fact]
    public void ParseStaLinks_AllZeroBssid_IsADownLink()
    {
        var links = MeshOptimizationService.ParseStaLinks(FiveGhzDown);

        links[1].Bssid.Should().BeNull();
        MeshOptimizationService.ParentMld(links).Should().Be(ParentMld);
        MeshOptimizationService.DownLinks(links).Should().Equal("vwiresta7");
    }

    [Fact]
    public void DownLinks_InterfaceTheBackhaulDoesNotUse_IsNotDown()
    {
        // An MLO child can hold an interface on a band it does not link on: status reads no BSSID.
        var links = MeshOptimizationService.ParseStaLinks(
            "#sta vwiresta4\nbssid=aa:bb:cc:dd:ee:03\nwpa_state=COMPLETED\nmlo_ap_mld=aa:bb:cc:dd:ee:00\n" +
            "#sta vwiresta9\nwpa_state=DISCONNECTED\n");

        links[1].Should().Be(new MeshOptimizationService.StaLink("vwiresta9", null, null));
        MeshOptimizationService.DownLinks(links).Should().BeEmpty();
    }

    [Fact]
    public void DownLinks_NonMloParent_ReportsNothing()
    {
        // A non-MLO child can carry a second, idle vwiresta interface: that is not a down link.
        var links = MeshOptimizationService.ParseStaLinks(
            "#sta vwiresta0\nbssid=aa:bb:cc:dd:ee:02\nfreq=5200\nwpa_state=COMPLETED\n" +
            "#sta vwiresta1\nwpa_state=SCANNING\n");

        MeshOptimizationService.ParentMld(links).Should().BeNull();
        MeshOptimizationService.DownLinks(links).Should().BeEmpty();
    }

    [Fact]
    public void DownLinks_NoLinkUp_ReportsNothing()
    {
        var links = MeshOptimizationService.ParseStaLinks(
            "#sta vwiresta4\nwpa_state=SCANNING\n#sta vwiresta7\nwpa_state=SCANNING\n");

        MeshOptimizationService.DownLinks(links).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Failed to connect to non-global ctrl_ifname: vwiresta4  error: No such file or directory")]
    [InlineData("#sta eth0; reboot\nbssid=aa:bb:cc:dd:ee:02\n")]
    public void ParseStaLinks_NoValidInterface_ReturnsEmpty(string? output)
    {
        MeshOptimizationService.ParseStaLinks(output).Should().BeEmpty();
    }

    [Fact]
    public void ParseOfferedLinks_ParentBeaconsOnTheDownLink_MapsItsBand()
    {
        const string output =
            "#sta vwiresta4\n#bss\nfreq=5975\nage=12\nap_mld_addr=aa:bb:cc:dd:ee:00\n" +
            "#sta vwiresta7\n" +
            "#bss\nfreq=5640\nage=12\nap_mld_addr=00:11:22:33:44:00\n" +
            "#bss\nfreq=5200\nage=12\nap_mld_addr=AA:BB:CC:DD:EE:00\n";

        var offered = MeshOptimizationService.ParseOfferedLinks(output, ["vwiresta7"], ParentMld);

        offered.Should().ContainKey("vwiresta7").WhoseValue.Should().Be(RadioBand.Band5GHz);
        offered.Should().NotContainKey("vwiresta4");
    }

    [Fact]
    public void ParseOfferedLinks_ParentAbsentFromTheDownLinksScan_OffersNothing()
    {
        // The child shares one band with this parent: the idle interface sees only other parents.
        const string output =
            "#sta vwiresta7\n#bss\nfreq=5640\nap_mld_addr=00:11:22:33:44:00\n#bss\nfreq=5500\n";

        MeshOptimizationService.ParseOfferedLinks(output, ["vwiresta7"], ParentMld).Should().BeEmpty();
        MeshOptimizationService.ParseOfferedLinks(null, ["vwiresta7"], OtherMld).Should().BeEmpty();
    }

    [Fact]
    public void ParseOfferedLinks_StaleScanEntry_OffersNothing()
    {
        // The cache keeps a BSS long after it stops beaconing: only a fresh entry is the parent's link.
        const string output = "#sta vwiresta7\n#bss\nfreq=5200\nage=478\nap_mld_addr=aa:bb:cc:dd:ee:00\n";

        MeshOptimizationService.ParseOfferedLinks(output, ["vwiresta7"], ParentMld).Should().BeEmpty();
    }

    [Theory]
    [InlineData("AP 1", "AP 1 is re-pairing and dropped offline. It can take a few minutes to return.")]
    [InlineData(null, "The AP is re-pairing and dropped offline. It can take a few minutes to return.")]
    [InlineData(" ", "The AP is re-pairing and dropped offline. It can take a few minutes to return.")]
    public void OfflineMessage_NamesTheAp(string? apName, string expected)
    {
        MeshOptimizationService.OfflineMessage(apName).Should().Be(expected);
    }

    [Fact]
    public void BuildMessage_Moved_KeepsTheExistingWording()
    {
        MeshOptimizationService.BuildMessage(true, false, [], [], " (6 GHz -41 dBm, 5 GHz -36 dBm)")
            .Should().Be("Moved to a stronger parent (6 GHz -41 dBm, 5 GHz -36 dBm).");
        MeshOptimizationService.BuildMessage(false, false, [], [], " (-52 dBm)")
            .Should().Be("Already on the best parent (-52 dBm).");
    }

    [Fact]
    public void BuildMessage_Restored_NamesTheBand()
    {
        MeshOptimizationService.BuildMessage(false, true, [RadioBand.Band5GHz], [], " (6 GHz -41 dBm, 5 GHz -36 dBm)")
            .Should().Be("Restored the 5 GHz link to the same parent (6 GHz -41 dBm, 5 GHz -36 dBm).");
    }

    [Fact]
    public void BuildMessage_RestoredWithNoFreshScanEntry_OmitsTheBand()
    {
        MeshOptimizationService.BuildMessage(false, true, [], [], "")
            .Should().Be("Restored the missing link to the same parent.");
    }

    [Fact]
    public void BuildMessage_LinkStillDown_IsAppendedToTheOutcome()
    {
        MeshOptimizationService.BuildMessage(true, false, [], [RadioBand.Band5GHz], " (6 GHz -41 dBm)")
            .Should().Be("Moved to a stronger parent (6 GHz -41 dBm). The 5 GHz link is still down. Run Re-pair Uplink again.");
        MeshOptimizationService.BuildMessage(false, false, [], [RadioBand.Band5GHz, RadioBand.Band2_4GHz], "")
            .Should().Be("Already on the best parent. The 5 GHz and 2.4 GHz links are still down. Run Re-pair Uplink again.");
    }
}
