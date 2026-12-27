using Microsoft.AspNetCore.Components.Web;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Web.Components.Shared.Monitoring.LiveTraffic;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.ClientIcons;
using NetworkOptimizer.Web.Services.Monitoring.BandwidthHogs;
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
            string.Join(",", AllClientsTable.Filter(rows, null, null, null, filters).Select(r => r.Name));

        Assert.Equal("a,b", Names(new(AllClientsField.Network, "iot"), new(AllClientsField.Network, "Management")));
        Assert.Equal("b", Names(new(AllClientsField.Via, "Office AP"), new(AllClientsField.Network, "Management")));
        Assert.Equal("c,offline", Names(new AllClientsFilter(AllClientsField.Via, "Office AP", Exclude: true)));
        Assert.Equal("b,c,offline", Names(new AllClientsFilter(AllClientsField.Type, ClientDeviceCategory.Camera.GetDisplayName(), Exclude: true)));
        Assert.Equal("", Names(new AllClientsFilter(AllClientsField.Network, "Renamed since")));
    }

    [Fact]
    public void Filter_FindsAWiredClientByPortNumberOrPortName()
    {
        var rows = new[] { Row("Desk", wired: true, live: new HogClient { ViaPort = "Port 7", ViaPortName = "Studio Drop" }), Row("Other") };

        Assert.Equal("Desk", Assert.Single(AllClientsTable.Filter(rows, null, null, "port 7")).Name);
        Assert.Equal("Desk", Assert.Single(AllClientsTable.Filter(rows, null, null, "studio")).Name);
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

        Assert.Equal(["Yard Camera"], AllClientsTable.Filter(rows, false, ClientDeviceCategory.Camera, null).Select(r => r.Name));
        Assert.Equal(["Office Laptop"], AllClientsTable.Filter(rows, null, null, "management laptop").Select(r => r.Name));
        Assert.Equal(["Office Laptop"], AllClientsTable.Filter(rows, null, null, "5 GHz").Select(r => r.Name));
        Assert.Equal(["Office Camera"], AllClientsTable.Filter(rows, null, null, "wired").Select(r => r.Name));
    }

    [Fact]
    public void Filter_IgnoresAPickNoClientHas()
    {
        var rows = new[] { Row("Laptop", type: ClientDeviceCategory.Laptop) };

        Assert.Single(AllClientsTable.Filter(rows, wired: true, ClientDeviceCategory.Camera, null));
    }

    [Fact]
    public void PresentTypes_ListsByNameWithUnknownLast()
    {
        var types = AllClientsTable.PresentTypes(
            [Row("a"), Row("b", type: ClientDeviceCategory.Printer), Row("c", type: ClientDeviceCategory.Laptop), Row("d", type: ClientDeviceCategory.Laptop)]);

        Assert.Equal([(ClientDeviceCategory.Laptop, 2), (ClientDeviceCategory.Printer, 1), (ClientDeviceCategory.Unknown, 1)], types);
    }

    [Fact]
    public void Sort_OrdersAddressesByNumber()
    {
        var rows = new[] { Row("a", "192.0.2.10"), Row("b", "192.0.2.9"), Row("c") };

        Assert.Equal(["b", "a", "c"], AllClientsTable.Sort(rows, AllClientsSort.Ip, false).Select(r => r.Name));
    }

    [Theory]
    [InlineData(true, new[] { "busy", "idle", "unknown", "offline" })]
    [InlineData(false, new[] { "idle", "busy", "unknown", "offline" })]
    public void Sort_KeepsUnknownRatesThenOfflineLast_EitherWay(bool descending, string[] expected)
    {
        var rows = new[]
        {
            Row("offline", online: false), Row("unknown", live: new HogClient()),
            Row("idle", live: new HogClient { WanDownBps = 0 }), Row("busy", live: new HogClient { WanDownBps = 9 }),
        };

        Assert.Equal(expected, AllClientsTable.Sort(rows, AllClientsSort.WanDown, descending).Select(r => r.Name));
    }

    [Fact]
    public void StartsDescending_OnlyForSignalAndRates()
    {
        Assert.Equal([AllClientsSort.Signal, AllClientsSort.WanDown, AllClientsSort.WanUp, AllClientsSort.Down, AllClientsSort.Up],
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
}
