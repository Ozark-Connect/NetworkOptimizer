using Microsoft.AspNetCore.Components.Web;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Components.Shared.Monitoring.LiveTraffic;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.ClientIcons;
using NetworkOptimizer.Web.Services.Monitoring.BandwidthHogs;
using NetworkOptimizer.Web.Services.Monitoring.LiveTraffic;
using Xunit;
using static NetworkOptimizer.Web.Services.ClientDashboardService;

namespace NetworkOptimizer.Web.Tests.Services;

public class AllClientsTableTests
{
    private const string Mac = "aa:bb:cc:dd:ee:ff";

    private static AllClientsRow Row(string name, string? ip = null, bool wired = false, bool online = true,
        ClientDeviceCategory type = ClientDeviceCategory.Unknown, HogClient? live = null) =>
        new(null, ip, name, wired, online, type, null, live);

    private static List<AllClientsRow> Build(SelectableClient[] clients, Dictionary<string, HogClient>? live = null) =>
        AllClientsTable.Build(clients, live ?? new(), ClientIconMap.Empty, _ => null);

    [Fact]
    public void Build_KeepsTheOnlineEntry_OfAClientWhoseAddressChanged()
    {
        var rows = Build([new("192.0.2.9", "Laptop", false, "AA-BB-CC-DD-EE-FF", IsOnline: false), new("192.0.2.10", "Laptop", false, Mac)]);

        var row = Assert.Single(rows);
        Assert.Equal("192.0.2.10", row.Ip);
        Assert.True(row.IsOnline);
    }

    [Fact]
    public void Build_AddsAMapClientOnlyWhenItHasNoAddress()
    {
        var rows = Build([], new()
        {
            [Mac] = new HogClient { Name = "New Phone" },
            ["00:11:22:33:44:55"] = new HogClient { Name = "Known elsewhere", Ip = "192.0.2.10" },
        });

        Assert.Equal("New Phone", Assert.Single(rows).Name);
    }

    [Fact]
    public void Build_GivesAnOfflineClientNoRates()
    {
        var rows = Build([new("192.0.2.10", "Laptop", false, Mac, IsOnline: false)], new() { [Mac] = new HogClient { DownBps = 5, Ip = "192.0.2.10" } });

        Assert.Null(Assert.Single(rows).Live);
    }

    [Theory]
    [InlineData(false, "192.0.2.10")]
    [InlineData(true, Mac)]
    public void ListKey_IsTheAddressInAPicker_AndTheClientInAllClients(bool everyClient, string expected) =>
        Assert.Equal(expected, ListKey("192.0.2.10", Mac, everyClient));

    [Theory]
    [InlineData("168", "1 week")]
    [InlineData("0", "All time")]
    [InlineData("5", "30 days")]
    [InlineData(null, "30 days")]
    public void TimeSlider_RestoresASavedStop_ElseTheDefault(string? saved, string expected) =>
        Assert.Equal(expected, TimeSliderStops.All[TimeSliderStops.IndexOf(saved, 720)].label);

    [Fact]
    public void Filter_KeepsAnyPickedValueOfAColumn_AndDropsHiddenOnes()
    {
        var rows = new[]
        {
            Row("a", type: ClientDeviceCategory.Camera, live: new HogClient { Network = "IoT", ViaDevice = "Office AP" }),
            Row("b", type: ClientDeviceCategory.Laptop, live: new HogClient { Network = "Management", ViaDevice = "Office AP" }),
            Row("c", type: ClientDeviceCategory.Laptop, live: new HogClient { Network = "VPN", ViaDevice = "Yard AP" }),
            Row("offline", online: false),
        };
        string Names(params AllClientsFilter[] filters) =>
            string.Join(",", AllClientsTable.Filter(rows, null, null, filters).Select(r => r.Name));

        Assert.Equal("a,b", Names(new(AllClientsField.Network, "iot"), new(AllClientsField.Network, "Management")));
        Assert.Equal("b", Names(new(AllClientsField.Via, "Office AP"), new(AllClientsField.Network, "Management")));
        Assert.Equal("c,offline", Names(new AllClientsFilter(AllClientsField.Via, "Office AP", Exclude: true)));
        Assert.Equal("b,c,offline", Names(new AllClientsFilter(AllClientsField.Type, ClientDeviceCategory.Camera.GetDisplayName(), Exclude: true)));
        Assert.Equal("", Names(new AllClientsFilter(AllClientsField.Network, "Renamed since")));
    }

    [Fact]
    public void Filter_ByBand_CountsAndKeepsOnlyClientsOnIt()
    {
        var rows = new[]
        {
            Row("Laptop", live: new HogClient { Band = "6" }),
            Row("Camera", live: new HogClient { Band = "2.4" }),
            Row("Desk", wired: true, live: new HogClient()),
            Row("Away", online: false),
        };

        Assert.Equal(["Laptop"], AllClientsTable.Filter(rows, null, null, [new(AllClientsField.Band, "6 GHz")]).Select(r => r.Name));
        Assert.Equal(["Laptop", "Desk", "Away"], AllClientsTable.Filter(rows, null, null, [new(AllClientsField.Band, "2.4 GHz", Exclude: true)]).Select(r => r.Name));
        Assert.Equal([("2.4 GHz", 1), ("6 GHz", 1)], AllClientsTable.Facets(rows, null, null, [], AllClientsField.Band).Select(f => (f.Value, f.Count)).Order());
    }

    /// <summary>An open tab saves its filters by the field's number, so an update must never renumber them.</summary>
    [Fact]
    public void FilterFields_KeepTheirNumbers() =>
        Assert.Equal([0, 1, 2, 3, 4], new[] { AllClientsField.Type, AllClientsField.Network, AllClientsField.Via, AllClientsField.Name, AllClientsField.Band }.Select(f => (int)f));

    [Fact]
    public void Filter_FindsAWiredClientByPortNumberOrPortName()
    {
        var rows = new[] { Row("Desk", wired: true, live: new HogClient { ViaPort = "Port 7", ViaPortName = "Studio Drop" }), Row("Other") };

        Assert.Equal("Desk", Assert.Single(AllClientsTable.Filter(rows, null, "port 7")).Name);
        Assert.Equal("Desk", Assert.Single(AllClientsTable.Filter(rows, null, "studio")).Name);
    }

    [Theory]
    [InlineData(7, "Studio Drop", "Port 7", "Studio Drop")]
    [InlineData(7, "Port 7", "Port 7", null)]
    [InlineData(7, null, "Port 7", null)]
    [InlineData(null, "Studio Drop", "Studio Drop", null)]
    [InlineData(null, " ", null, null)]
    public void PortLabel_NamesThePortByNumber(int? number, string? name, string? port, string? portName) =>
        Assert.Equal((port, portName), BandwidthHogsService.PortLabel(number, name));

    [Fact]
    public void Filter_CombinesConnectionTypeAndSearch()
    {
        var rows = new[]
        {
            Row("Office Camera", wired: true, type: ClientDeviceCategory.Camera),
            Row("Yard Camera", type: ClientDeviceCategory.Camera),
            Row("Office Laptop", type: ClientDeviceCategory.Laptop, live: new HogClient { Network = "Management", Band = "5" }),
        };

        Assert.Equal(["Yard Camera"], AllClientsTable.Filter(rows, false, null, [new(AllClientsField.Type, "Camera")]).Select(r => r.Name));
        Assert.Equal(["Office Laptop"], AllClientsTable.Filter(rows, null, "management laptop").Select(r => r.Name));
        Assert.Equal(["Office Laptop"], AllClientsTable.Filter(rows, null, "5 GHz").Select(r => r.Name));
        Assert.Equal(["Office Camera"], AllClientsTable.Filter(rows, null, "wired").Select(r => r.Name));
    }

    [Fact]
    public void Filter_IgnoresAConnectionNoClientHas()
    {
        var rows = new[] { Row("Laptop", type: ClientDeviceCategory.Laptop) };

        Assert.Single(AllClientsTable.Filter(rows, wired: true, null));
    }

    [Fact]
    public void Facets_CountUnderTheOtherFilters_AndKeepHiddenValues()
    {
        var rows = new[]
        {
            Row("a", type: ClientDeviceCategory.Laptop, live: new HogClient { ViaDevice = "Office AP" }),
            Row("b", type: ClientDeviceCategory.Laptop, live: new HogClient { ViaDevice = "Yard AP" }),
            Row("c", live: new HogClient { ViaDevice = "Office AP" }),
            Row("d", type: ClientDeviceCategory.Printer, live: new HogClient { ViaDevice = "Yard AP" }),
        };
        AllClientsFilter[] filters = [new(AllClientsField.Via, "Office AP"), new(AllClientsField.Type, "Laptop")];

        Assert.Equal([("Laptop", 1, 0), ("Unknown", 1, 0), ("Printer", 0, 1)],
            AllClientsTable.Facets(rows, null, null, filters, AllClientsField.Type).Select(f => (f.Value, f.Count, f.Rank)));
        Assert.Equal(["c"], AllClientsTable.Filter(rows, null, null, [new(AllClientsField.Type, "Unknown")]).Select(r => r.Name));
    }

    [Fact]
    public void Facets_ListEveryName_HoweverManyClients()
    {
        var rows = Enumerable.Range(0, 450).Select(i => Row($"Client {i:000}", online: i % 2 == 0)).ToList();

        Assert.Equal(450, AllClientsTable.Facets(rows, null, null, [], AllClientsField.Name, online: true).Count);
    }

    [Theory]
    [InlineData(HopType.Tailscale, "Tailscale")]
    [InlineData(HopType.Teleport, "Teleport")]
    [InlineData(HopType.Vpn, "VPN")]
    public void ATunnelClient_ShowsItsKind_AndIsNeitherWiredNorWifi(HopType kind, string type)
    {
        var rows = Build([new("192.0.2.10", "Laptop", false, Mac), new("192.0.2.11", "Desk", true, "00:11:22:33:44:55"),
            new("198.51.100.7", "Away", true, Vpn: kind)]);

        Assert.Equal(type, rows.Single(r => r.Name == "Away").TypeName);
        Assert.Equal(["Laptop"], AllClientsTable.Filter(rows, wired: false, null).Select(r => r.Name));
        Assert.Equal(["Desk"], AllClientsTable.Filter(rows, wired: true, null).Select(r => r.Name));
        Assert.Equal(["Away"], AllClientsTable.Filter(rows, null, "vpn").Select(r => r.Name));
        Assert.DoesNotContain(AllClientsTable.Filter(rows, null, "wi-fi"), r => r.Name == "Away");
    }

    [Fact]
    public void Filter_KeepsOnlineOrOffline_AndIgnoresAPickNobodyMatches()
    {
        var rows = new[] { Row("on"), Row("off", online: false) };

        Assert.Equal(["on"], AllClientsTable.Filter(rows, null, null, online: true).Select(r => r.Name));
        Assert.Equal(["off"], AllClientsTable.Filter(rows, null, null, online: false).Select(r => r.Name));
        Assert.Equal(["on"], AllClientsTable.Filter([rows[0]], null, null, online: false).Select(r => r.Name));
    }

    [Theory]
    [InlineData(HopType.Vpn, true, 0d)]
    [InlineData(HopType.Tailscale, true, null)]
    [InlineData(HopType.Vpn, false, null)]
    public void ATunnelClientWithNoFlows_IsIdleOnlyWhereTheGatewaySeesThemAll(HopType kind, bool ratesArrive, double? down)
    {
        var tunnels = ratesArrive ? new Dictionary<string, TunnelClientRates>() : null;
        var rows = AllClientsTable.Build([new("198.51.100.7", "Away", false, Vpn: kind)], new Dictionary<string, HogClient>(),
            ClientIconMap.Empty, _ => null, tunnels);

        Assert.Equal(down, rows.Single().Live?.DownBps);
    }

    [Fact]
    public void ATunnelClient_ComesThroughTheGateway_OrTheExitNodeItUses()
    {
        var tunnels = new Dictionary<string, TunnelClientRates> { ["198.51.100.7"] = new(1, 1, null, null), ["198.51.100.8"] = new(1, 1, null, null, "nas-tailnet", "192.0.2.14"), ["198.51.100.9"] = new(1, 1, 0, 0) };
        var rows = AllClientsTable.Build([new("192.0.2.14", "NAS", true, Mac), new("198.51.100.7", "wireguard", false, Vpn: HopType.Vpn),
            new("198.51.100.8", "phone", false, Vpn: HopType.Tailscale), new("198.51.100.9", "laptop", false, Vpn: HopType.Tailscale)],
            new Dictionary<string, HogClient>(), ClientIconMap.Empty, _ => null, tunnels, "Gateway");

        Assert.Equal("Gateway", rows.Single(r => r.Name == "wireguard").Live?.ViaDevice);
        Assert.Equal("NAS", rows.Single(r => r.Name == "phone").Live?.ViaDevice);
        Assert.Null(rows.Single(r => r.Name == "laptop").Live?.ViaDevice);
        Assert.Equal(0, rows.Single(r => r.Name == "wireguard").Live?.WanDownBps);
        Assert.Null(rows.Single(r => r.Name == "phone").Live?.WanDownBps);
    }

    [Fact]
    public void AVpnServerClient_IsTypedByItsProtocol_AndStillFoundAsVpn()
    {
        var rows = Build([new("198.51.100.7", "Away", false, Vpn: HopType.Vpn, VpnProtocol: "WireGuard")]);

        Assert.Equal("WireGuard", rows.Single().TypeName);
        Assert.Single(AllClientsTable.Filter(rows, null, "vpn"));
        Assert.Single(AllClientsTable.Filter(rows, null, null, [new(AllClientsField.Type, "WireGuard")]));
    }

    [Fact]
    public void AddTailscale_ListsOfflineDevicesByIPv4_AndSkipsAListedAddress()
    {
        var clients = new List<SelectableClient> { new("192.0.2.10", "Laptop", false, Mac) };

        AddTailscale(clients,
        [
            new() { Name = "listed", Addresses = ["192.0.2.10"] },
            new() { Name = "server", Addresses = ["2001:db8::7", "198.51.100.7"], Online = true },
            new() { Name = "phone", Addresses = ["198.51.100.8"] },
            new() { Name = "no address" },
        ]);

        Assert.Equal([("server", "198.51.100.7", true), ("phone", "198.51.100.8", false)],
            clients.Where(c => c.Vpn == HopType.Tailscale).Select(c => (c.Name, c.Ip, c.IsOnline)));
    }

    [Fact]
    public void ValueFilters_KeepAValueInOneKind_AndMoveAChipAcross()
    {
        var filters = new List<AllClientsFilter> { new(AllClientsField.Type, "Laptop"), new(AllClientsField.Type, "Printer", true), new(AllClientsField.Network, "IoT") };

        ValueFilters<AllClientsField>.Toggle(filters, new AllClientsFilter(AllClientsField.Type, "printer"));
        Assert.Equal(["Laptop", "printer"], ValueFilters<AllClientsField>.Selected(filters, AllClientsField.Type, false).Order());

        ValueFilters<AllClientsField>.SwitchKind(filters, AllClientsField.Type, true, (f, v, ex) => new AllClientsFilter(f, v, ex));
        Assert.Empty(ValueFilters<AllClientsField>.Selected(filters, AllClientsField.Type, false));

        ValueFilters<AllClientsField>.Toggle(filters, new AllClientsFilter(AllClientsField.Type, "LAPTOP", true));
        ValueFilters<AllClientsField>.Clear(filters, AllClientsField.Type, true, ["Printer"]);
        Assert.Equal([new(AllClientsField.Network, "IoT")], filters);
    }

    [Fact]
    public void Sort_OrdersAddressesByNumber()
    {
        var rows = new[] { Row("a", "192.0.2.10"), Row("b", "192.0.2.9"), Row("c") };

        Assert.Equal(["b", "a", "c"], AllClientsTable.Sort(rows, AllClientsSort.Ip, false).Select(r => r.Name));
    }

    [Theory]
    [InlineData(true, new[] { "busy", "idle", "offline", "unknown" })]
    [InlineData(false, new[] { "idle", "busy", "offline", "unknown" })]
    public void Sort_KeepsClientsWithNoRateLast_EitherWay(bool descending, string[] expected)
    {
        var rows = new[]
        {
            Row("offline", online: false), Row("unknown", live: new HogClient()),
            Row("idle", live: new HogClient { WanDownBps = 0 }), Row("busy", live: new HogClient { WanDownBps = 9 }),
        };

        Assert.Equal(expected, AllClientsTable.Sort(rows, AllClientsSort.WanDown, descending).Select(r => r.Name));
    }

    [Theory]
    [InlineData(AllClientsSort.Name)]
    [InlineData(AllClientsSort.Ip)]
    public void Sort_FollowsTheColumn_WhetherAClientIsOnlineOrNot(AllClientsSort sort)
    {
        var rows = new[] { Row("c", "192.0.2.3"), Row("b", "192.0.2.2", online: false), Row("a", "192.0.2.1") };

        Assert.Equal(["a", "b", "c"], AllClientsTable.Sort(rows, sort, false).Select(r => r.Name));
        Assert.Equal(["c", "b", "a"], AllClientsTable.Sort(rows, sort, true).Select(r => r.Name));
    }

    [Fact]
    public void StartsDescending_OnlyForSignalLinkSpeedAndRates()
    {
        Assert.Equal([AllClientsSort.Signal, AllClientsSort.WanDown, AllClientsSort.WanUp, AllClientsSort.Down, AllClientsSort.Up, AllClientsSort.LinkSpeed],
            Enum.GetValues<AllClientsSort>().Where(AllClientsTable.StartsDescending));
    }

    [Fact]
    public void OrderHold_KeepsPlacesUnderThePointer_UntilTheQueryChanges()
    {
        var hold = new LiveOrderHold();
        hold.Apply(["a", "b"], s => s, "q");
        hold.PointerIn(new PointerEventArgs { PointerType = "mouse" });

        Assert.Equal(["a", "b", "c"], hold.Apply(["c", "b", "a"], s => s, "q"));
        Assert.Equal(["c", "b", "a"], hold.Apply(["c", "b", "a"], s => s, "other"));
    }

    [Fact]
    public void Spot_FollowsThePagesRows_WhenTheListGrowsOrShrinks()
    {
        // Two rows a page, on page 2: c and d.
        var spot = AllClientsTable.Spot(["a", "b", "c", "d", "e"], page: 2, pageSize: 2)!;

        Assert.Equal(3, AllClientsTable.PageHolding(spot, ["a", "a1", "b", "b1", "c", "d", "e"], 2));
        Assert.Equal(1, AllClientsTable.PageHolding(spot, ["a", "c", "e"], 2));
        // Its own rows are gone: the next one after them, else the nearest before.
        Assert.Equal(2, AllClientsTable.PageHolding(spot, ["a", "b", "e"], 2));
        Assert.Equal(2, AllClientsTable.PageHolding(spot, ["x", "a", "b"], 2));
        Assert.Equal(1, AllClientsTable.PageHolding(spot, [], 2));
    }

    [Fact]
    public void Spot_IsNothingOnTheFirstPage_AndReadsAPagePastTheEndAsTheLast()
    {
        Assert.Null(AllClientsTable.Spot(["a", "b", "c"], page: 1, pageSize: 2));
        Assert.Null(AllClientsTable.Spot([], page: 4, pageSize: 2));
        Assert.Equal(["c", "b", "a"], AllClientsTable.Spot(["a", "b", "c"], page: 9, pageSize: 2));
    }
}
