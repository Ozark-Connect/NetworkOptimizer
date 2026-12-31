using FluentAssertions;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

public class SiteSwitchUrlTests
{
    private const string Base = "https://example.com";

    [Theory]
    // A WAN key belongs to the site being left, on every page.
    [InlineData("/monitoring?tab=isp-health&wan=wan2", "/monitoring?tab=isp-health")]
    [InlineData("/wan-speedtest?wan=wan2", "/wan-speedtest")]
    // Monitoring: devices, clients, modules, and target IDs go; the time window and category stay.
    [InlineData("/monitoring?tab=performance&category=Transit&at=1700000000000&span=3600000&target=custom-abc&wan=wan1",
        "/monitoring?tab=performance&category=Transit&at=1700000000000&span=3600000")]
    // An investigation is the old site's search: it does not re-run on the new one.
    [InlineData("/monitoring?tab=performance&investigate=packet-loss&wan=wan1", "/monitoring?tab=performance")]
    [InlineData("/monitoring?tab=lan-health&link=aa:bb:cc:dd:ee:ff|3-11:22:33:44:55:66|1", "/monitoring?tab=lan-health")]
    // The LAN and All scopes are every site's: a LAN link keeps landing on LAN.
    [InlineData("/monitoring?tab=performance&category=Fabric&at=1700000000000&wan=lan",
        "/monitoring?tab=performance&category=Fabric&at=1700000000000&wan=lan")]
    [InlineData("/monitoring?tab=performance&category=Custom&wan=all", "/monitoring?tab=performance&category=Custom&wan=all")]
    [InlineData("/monitoring?tab=live&wan=wan,wan2", "/monitoring?tab=live")]
    [InlineData("/monitoring?tab=devices&device=aa:bb:cc:dd:ee:ff&at=1700000000000", "/monitoring?tab=devices&at=1700000000000")]
    [InlineData("/monitoring?tab=sfp&sfp=m1", "/monitoring?tab=sfp")]
    [InlineData("/monitoring?tab=setup&mifip=192.0.2.1&mitype=cm", "/monitoring?tab=setup&mitype=cm")]
    [InlineData("/monitoring?tab=setup&mifip=192.0.0.1&mitype=wmodem&miwan=WAN2", "/monitoring?tab=setup&mitype=wmodem")]
    // Network Tools: the probe host is the same everywhere, the vantage is not.
    [InlineData("/network-tools?target=198.51.100.7&from=wan2", "/network-tools?target=198.51.100.7")]
    [InlineData("/network-tools?from=server&target=198.51.100.7&run=trace#run-a-probe", "/network-tools?target=198.51.100.7#run-a-probe")]
    // Wi-Fi Optimizer: APs, clients, and roaming edges go; band and channel filters stay.
    [InlineData("/wifi-optimizer?tab=roaming&edge=ap1-ap2", "/wifi-optimizer?tab=roaming")]
    [InlineData("/wifi-optimizer?tab=channels&ap=aa:bb:cc:dd:ee:ff&band=5&channel=36", "/wifi-optimizer?tab=channels&band=5&channel=36")]
    [InlineData("/wifi-optimizer?tab=client&ap=aa:bb:cc:dd:ee:ff&band=5&client=aa:bb:cc:dd:ee:01", "/wifi-optimizer?tab=client&band=5")]
    [InlineData("/client-dashboard?view=device", "/client-dashboard")]
    [InlineData("/client-dashboard?ip=192.0.2.10&range=24h", "/client-dashboard?range=24h")]
    [InlineData("/client-dashboard?ip=192.0.2.10&wan=wan2#speed", "/client-dashboard#speed")]
    [InlineData("/alerts?tab=active&alert=12", "/alerts?tab=active")]
    [InlineData("/alerts?tab=rules&rule=42", "/alerts?tab=rules")]
    [InlineData("/audit?finding=0123456789abcdef", "/audit")]
    [InlineData("/audit?audit=42&finding=0123456789abcdef", "/audit")]
    // Issues Found goes with its findings; Network Reference is a place every site has.
    [InlineData("/audit#issues-found", "/audit")]
    [InlineData("/audit?site=branch-office#issues-found", "/audit?site=branch-office")]
    [InlineData("/audit?finding=0123456789abcdef#issues-found", "/audit")]
    [InlineData("/audit#network-reference", "/audit#network-reference")]
    [InlineData("/alerts?tab=active#issues-found", "/alerts?tab=active#issues-found")]
    [InlineData("/speedtest?result=5", "/speedtest")]
    // Live Traffic: clients, routes, resolvers, and LAN-device destinations go; apps and internet destinations stay.
    [InlineData("/monitoring/live-traffic?not-app=ICMP&client=NAS&route=Fiber%20WAN&not-resolver=Gateway",
        "/monitoring/live-traffic?not-app=ICMP")]
    [InlineData("/monitoring/live-traffic?dest=192.168.1.20&dest=youtube.com&not-dest=10.0.0.5",
        "/monitoring/live-traffic?dest=youtube.com")]
    [InlineData("/monitoring/live-traffic?dest=203.0.113.9&app=YouTube", "/monitoring/live-traffic?dest=203.0.113.9&app=YouTube")]
    [InlineData("/monitoring/live-traffic?route=LAN&not-route=Fiber%20WAN", "/monitoring/live-traffic?route=LAN")]   // LAN is every site's
    [InlineData("/monitoring/live-traffic?not-app=ICMP&route=LAN&dest=%5BAP%5D%20Living%20Room",
        "/monitoring/live-traffic?not-app=ICMP&route=LAN")]                                                       // a UniFi device by name
    [InlineData("/monitoring/live-traffic?dest=nas.lan&dest=printer.local&dest=rr4---sn-abc.googlevideo.com",
        "/monitoring/live-traffic?dest=rr4---sn-abc.googlevideo.com")]
    // Threat Intelligence filters name an outside source, which every site shares.
    [InlineData("/threats?ip=203.0.113.5&port=22", "/threats?ip=203.0.113.5&port=22")]
    public void StripSiteBoundParams_DropsOnlyWhatBelongsToTheOldSite(string url, string expected)
    {
        SiteSwitchService.StripSiteBoundParams(Base + url).Should().Be(Base + expected);
    }

    [Fact]
    public void StripSiteBoundParams_ParamNamedForAnotherPageIsKept()
    {
        // ?ip= is a client on Client Performance but an outside source on Threat Intelligence.
        SiteSwitchService.StripSiteBoundParams(Base + "/monitoring?tab=live&ip=192.0.2.10")
            .Should().Be(Base + "/monitoring?tab=live&ip=192.0.2.10");
    }

    [Theory]
    [InlineData("/change-control/plans/42")]
    [InlineData("/change-control/plans/42?site=branch-office")]
    public void StripSiteBoundParams_ReviewPlan_LandsOnChangeControl(string url)
    {
        // A plan ID is the old site's row; the new site opens Change Control instead.
        SiteSwitchService.StripSiteBoundParams(Base + url).Should().Be(Base + "/change-control");
    }

    [Theory]
    [InlineData("/monitoring/device/aa%3Abb%3Acc%3Add%3Aee%3A01", "")]
    [InlineData("/monitoring/device/aa%3Abb%3Acc%3Add%3Aee%3A01?range=24&tab=ports#port-statistics", "?range=24&tab=ports")]
    [InlineData("/monitoring/device/aa:bb:cc:dd:ee:01?at=1700000000000&span=900000", "?at=1700000000000&span=900000")]
    [InlineData("/monitoring/device/gateway?range=24", "?range=24")]
    public void StripSiteBoundParams_DevicePage_LandsOnTheNewSitesGateway(string url, string query)
    {
        SiteSwitchService.StripSiteBoundParams(Base + url).Should().Be(Base + "/monitoring/device/gateway" + query);
    }

    private static NetworkOptimizer.UniFi.DiscoveredDevice Device(string mac, NetworkOptimizer.Core.Enums.DeviceType type, int state = 1) =>
        new() { Mac = mac, Type = type, State = state };

    [Fact]
    public void SiteGatewayUrl_OpensTheGatewayInUse_WithTheQueryKept()
    {
        var url = SiteSwitchService.SiteGatewayUrl(Base + "/monitoring/device/gateway?range=24&tab=ports&site=branch-office",
        [
            Device("aa:bb:cc:dd:ee:01", NetworkOptimizer.Core.Enums.DeviceType.Switch),
            Device("aa:bb:cc:dd:ee:02", NetworkOptimizer.Core.Enums.DeviceType.Gateway, state: 0),
            Device("aa:bb:cc:dd:ee:03", NetworkOptimizer.Core.Enums.DeviceType.Gateway),
        ]);

        url.Should().Be(Base + "/monitoring/device/aa%3Abb%3Acc%3Add%3Aee%3A03?range=24&tab=ports&site=branch-office");
    }

    [Theory]
    [InlineData("", "&at=live&range=1")]
    [InlineData("?range=24", "&at=live&range=24")]
    [InlineData("?at=1700000000000&span=900000", "&at=1700000000000&span=900000")]
    public void SiteGatewayUrl_WithNoUniFiGateway_OpensDeviceStatsOnTheSameWindow(string query, string window)
    {
        SiteSwitchService.SiteGatewayUrl(Base + "/monitoring/device/gateway" + query, [Device("aa:bb:cc:dd:ee:01", NetworkOptimizer.Core.Enums.DeviceType.Switch)])
            .Should().Be(Base + "/monitoring?tab=devices" + window);
    }

    [Fact]
    public void SiteGatewayUrl_WaitsOnAnEmptyList() =>
        SiteSwitchService.SiteGatewayUrl(Base + "/monitoring/device/gateway", []).Should().BeNull();

    [Fact]
    public void StripSiteBoundParams_ChangeControlTabIsKept()
    {
        SiteSwitchService.StripSiteBoundParams(Base + "/change-control/snapshots").Should().Be(Base + "/change-control/snapshots");
    }

    [Fact]
    public void StripSiteBoundParams_PreservesFragment()
    {
        SiteSwitchService.StripSiteBoundParams(Base + "/settings?tab=monitoring&wan=wan2#thresholds")
            .Should().Be(Base + "/settings?tab=monitoring#thresholds");
    }
}
