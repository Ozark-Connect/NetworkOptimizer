using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Moq;
using NetworkOptimizer.Audit.Services;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Components.Shared;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.ClientIcons;
using NetworkOptimizer.Web.Services.Monitoring;
using NetworkOptimizer.Web.Services.Monitoring.BandwidthHogs;
using Xunit;
using static NetworkOptimizer.Web.Services.ClientDashboardService;

namespace NetworkOptimizer.Web.Tests.Components;

/// <summary>The All Clients card's real markup. Set ALL_CLIENTS_RENDER_DIR to keep the HTML for screenshots.</summary>
public class AllClientsCardRenderTests
{
    [Fact]
    public async Task Card_LinksRowsShowsRatesAndSorts()
    {
        await using var renderer = Create();
        await renderer.RenderAsync<SampleCard>(new() { ["Title"] = "All Clients" });
        var html = await renderer.HtmlAsync();
        await KeepAsync("card.html", html);

        Assert.Contains("/client-dashboard?mac=aa%3Abb%3Acc%3Add%3Aee%3A01&amp;ip=192.0.2.11", html);
        // The viewer's own row opens the page as their device, never by an address the page would then reload to replace.
        Assert.Matches("""href="/client-dashboard\?view=device"[^>]*>Backup Server<""", html);
        // The Gateway's own VPN and Teleport clients are listed, and open nothing.
        Assert.Contains("Away Phone", html);
        Assert.Contains("Away Laptop", html);
        Assert.DoesNotContain("ip=198.51.100.", html);
        Assert.Equal(4, html.Split("all-clients-no-page").Length - 1);
        Assert.Contains("Smart TV", html);
        Assert.Contains("Shares its switch port", html);
        // A wired client's port speed once, a Wi-Fi client's own rate each way.
        Assert.Matches("""all-clients-link[^>]*>\s*<span data-tooltip="Negotiated link speed"[^>]*>10 Gbps</span>\s*</td>""", html);
        Assert.Matches("""all-clients-link(?:(?!</td>).)*to device(?:(?!</td>).)*2\.9 Gbps(?:(?!</td>).)*from device(?:(?!</td>).)*2\.2 Gbps""", html.ReplaceLineEndings(" "));
        Assert.Contains("Page 1 of 2", html);
        Assert.Contains(">30 days<", html);
        Assert.Matches(@"sort-asc[^>]*>\s*Name\s*<", html);
        Assert.Matches("""Type\s*(?:<!--!-->)*<span class="tooltip-icon tooltip-icon-sm" data-tooltip="Derived from""", html);

        await renderer.RaiseAsync("oninput", new ChangeEventArgs { Value = "printer" }, "aria-label", "Filter clients");
        Assert.Contains("client-offline", await renderer.HtmlAsync());
        await renderer.RaiseAsync("oninput", new ChangeEventArgs { Value = "" }, "aria-label", "Filter clients");

        // VPN clients come through the gateway; the Tailscale device through its exit node, by its client name and icon.
        Assert.Matches("""all-clients-device-icon[^>]*>(?:<!--!-->)*<span class="filter-pill-text">Site Gateway""", html);
        Assert.DoesNotContain("server-tailnet", html);

        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "aria-label", "Show offline clients");
        html = await renderer.HtmlAsync();
        Assert.Contains("Printer", html);
        Assert.DoesNotContain("Office Laptop", html);
        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "aria-label", "Show online clients");
        html = await renderer.HtmlAsync();
        Assert.DoesNotContain("Printer", html);

        Assert.Contains("tailscale-icon", html);
        Assert.Contains("teleport-icon", html);
        Assert.Contains("vpn-shield-icon", html);

        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "id", "all-clients-pick-Via");
        html = await renderer.HtmlAsync();
        await KeepAsync("device.html", html);
        Assert.Contains("""aria-label="Filter by Network Device""" + "\"", html);
        Assert.Contains("Rack Switch Aggregation", html);
        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "class", "lt-fpop-backdrop");

        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "id", "all-clients-pick-Type");
        await renderer.RaiseAsync("oninput", new ChangeEventArgs { Value = "smart tv" }, "aria-label", "Search Type");
        await renderer.RaiseAsync("onchange", new ChangeEventArgs { Value = true }, "type", "checkbox");
        await KeepAsync("type.html", await renderer.HtmlAsync());
        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "class", "lt-fpop-backdrop");
        Assert.DoesNotContain("lt-fpop", await renderer.HtmlAsync());
        html = await renderer.HtmlAsync();
        await KeepAsync("filtered.html", html);
        Assert.Contains("Living Room TV", html);
        Assert.DoesNotContain("Office Laptop", html);

        await renderer.RaiseAsync("oninput", new ChangeEventArgs { Value = "nothing like it" }, "aria-label", "Filter clients");
        Assert.Contains("No clients match.", await renderer.HtmlAsync());
    }

    [Fact]
    public async Task Values_FilterOnClick_HideOnRequest_AndClear()
    {
        await using var renderer = Create();
        await renderer.RenderAsync<SampleCard>(new());

        // The first pill is the first row's Via; its type is unknown and draws no pill.
        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "class", "filter-pill  ");
        var html = await renderer.HtmlAsync();
        Assert.Matches("""lt-chip[^>]*>\s*Network Device\s*<b>Office AP</b>""", html);
        Assert.DoesNotContain("Living Room TV", html);

        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "aria-label", "Hide Network IoT");
        html = await renderer.HtmlAsync();
        await KeepAsync("chips.html", html);
        Assert.DoesNotContain("all-clients-tabs-clear", html);
        Assert.Matches("""is-exclude[^>]*>\s*Not Network\s*<b>IoT</b>""", html);
        Assert.Contains("Office Laptop", html);
        Assert.DoesNotContain("Sensor 01", html);

        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "class", "lt-clear");
        html = await renderer.HtmlAsync();
        Assert.DoesNotContain("lt-chip", html);
        Assert.Contains("Living Room TV", html);
    }

    [Fact]
    public async Task ABandBadge_FiltersOnClick_AndTheFiltersButtonOpensThePicks()
    {
        await using var renderer = Create();
        await renderer.RenderAsync<SampleCard>(new());
        Assert.Contains("aria-controls=\"all-clients-picks\" aria-expanded=\"false\"", await renderer.HtmlAsync());

        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "aria-controls", "all-clients-picks");
        var html = await renderer.HtmlAsync();
        await KeepAsync("open.html", html);
        Assert.Contains("class=\"all-clients-picks is-open\"", html);
        Assert.Contains("all-clients-pick-Network", html);
        Assert.Contains("all-clients-pick-Band", html);

        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "class", "filter-pill band-badge band-6ghz ");
        html = await renderer.HtmlAsync();
        await KeepAsync("band.html", html);
        Assert.Matches("""lt-chip[^>]*>\s*Band\s*<b>6 GHz</b>""", html);
        Assert.Contains("Office Laptop", html);
        Assert.DoesNotContain("Living Room TV", html);
        Assert.DoesNotContain("File Server", html);
    }

    [Fact]
    public async Task ColumnFilterIcon_OpensThatColumnsEditor_AndNeverSorts()
    {
        await using var renderer = Create();
        await renderer.RenderAsync<SampleCard>(new());

        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "id", "all-clients-column-Network");
        var html = await renderer.HtmlAsync();
        Assert.Contains("role=\"dialog\" aria-label=\"Filter by Network\"", html);
        Assert.Matches("id=\"all-clients-column-Network\"[^>]*aria-expanded=\"true\"", html);
        Assert.Matches(@"sort-asc[^>]*>\s*Name\s*<", html);

        // A column that only hides values opens on those.
        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "aria-label", "Hide Network IoT");
        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "id", "all-clients-column-Network");
        html = await renderer.HtmlAsync();
        Assert.Matches("""time-btn active"[^>]*>Exclude<""", html);
        Assert.Contains("id=\"all-clients-column-Network\" class=\"column-filter-btn is-active\"", html);
    }

    [Fact]
    public async Task NameFilter_OpensFromItsHeader_AndHasNoButtonInTheFilterRow()
    {
        await using var renderer = Create();
        await renderer.RenderAsync<SampleCard>(new());
        Assert.DoesNotContain("all-clients-pick-Name", await renderer.HtmlAsync());

        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "id", "all-clients-column-Name");
        await renderer.RaiseAsync("oninput", new ChangeEventArgs { Value = "doorbell" }, "aria-label", "Search Name");
        await renderer.RaiseAsync("onchange", new ChangeEventArgs { Value = true }, "type", "checkbox");
        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "class", "lt-fpop-backdrop");
        var html = await renderer.HtmlAsync();
        Assert.Matches("""lt-chip[^>]*>\s*Name\s*<b>Doorbell</b>""", html);
        Assert.DoesNotContain("Office Laptop", html);
    }

    [Fact]
    public async Task APreset_BringsBackEveryFilterItWasSavedWith()
    {
        await using var renderer = Create();
        await renderer.RenderAsync<SampleCard>(new());
        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "aria-label", "Show online clients");
        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "aria-label", "Hide Network IoT");
        await renderer.RaiseAsync("oninput", new ChangeEventArgs { Value = "laptop" }, "aria-label", "Filter clients");
        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "aria-label", "Save these filters to a preset");
        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "data-slot", "2");
        Assert.Contains("Online, Not Network IoT, Search", await renderer.HtmlAsync());

        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "class", "lt-clear");
        Assert.Contains("Sensor 01", await renderer.HtmlAsync());

        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "data-slot", "2");
        var html = await renderer.HtmlAsync();
        Assert.Matches("""is-exclude[^>]*>\s*Not Network\s*<b>IoT</b>""", html);
        Assert.Contains("value=\"laptop\"", html);
        Assert.Contains("Office Laptop", html);
        Assert.DoesNotContain("Sensor 01", html);
        Assert.DoesNotContain("File Server", html);
    }

    [Fact]
    public async Task TheTabsAlone_ShowClear_SaveToAPreset_AndTheLitSlotTurnsThemOff()
    {
        await using var renderer = Create();
        await renderer.RenderAsync<SampleCard>(new());
        Assert.DoesNotContain("lt-clear\"", await renderer.HtmlAsync());

        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "aria-label", "Show offline clients");
        var html = await renderer.HtmlAsync();
        await KeepAsync("tabs.html", html);
        // Without chips, Clear ends the tabs' row and takes no row of its own.
        Assert.Contains("all-clients-tabs-clear", html);
        Assert.DoesNotContain("lt-filterbar", html);

        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "aria-label", "Save these filters to a preset");
        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "data-slot", "1");
        html = await renderer.HtmlAsync();
        Assert.Matches("is-active\" aria-pressed=\"true\" data-tooltip=\"[^\"]*1: Offline[^\"]*Click again to clear[^\"]*\" data-tooltip-html", html);
        Assert.DoesNotContain("Office Laptop", html);

        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "data-slot", "1");
        html = await renderer.HtmlAsync();
        Assert.Contains("aria-pressed=\"false\" data-tooltip=\"1: Offline\"", html);
        Assert.Contains("Office Laptop", html);
        Assert.DoesNotContain("lt-clear\"", html);

        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "data-slot", "1");
        Assert.DoesNotContain("Office Laptop", await renderer.HtmlAsync());

        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "class", "lt-clear");
        Assert.Contains("Office Laptop", await renderer.HtmlAsync());
    }

    [Fact]
    public async Task ANetworkDevice_OpensDeviceDetailsFromItsCard_AndAnExitNodeOrASharedNameDoesNot()
    {
        var console = Unused<UniFiConnectionService>();
        typeof(UniFiConnectionService).GetField("_cachedDevices", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(console, new List<NetworkOptimizer.UniFi.DiscoveredDevice>
        {
            new() { Mac = "00:11:22:33:44:01", Name = "Office AP" },
            new() { Mac = "00:11:22:33:44:02", Name = "Site Gateway" },
            new() { Mac = "00:11:22:33:44:03", Name = "Living Room AP" },
            new() { Mac = "00:11:22:33:44:04", Name = "Living Room AP" },
        });
        await using var renderer = Create(console);
        await renderer.RenderAsync<SampleCard>(new());
        var html = await renderer.HtmlAsync();
        await KeepAsync("device-card.html", html);

        static string Card(string mac, string name) =>
            $"""data-filter-hint="" data-client-link="{System.Text.RegularExpressions.Regex.Escape(MonitoringLinks.Device(mac))}" data-client-name="View Device Details"[^>]*>(?:(?!</button>).)*>{name}<""";
        html = html.ReplaceLineEndings(" ");
        Assert.Matches(Card("00:11:22:33:44:01", "Office AP"), html);
        Assert.Matches(Card("00:11:22:33:44:02", "Site Gateway"), html);
        foreach (var name in new[] { "Living Room AP", "File Server", "IoT" })
            Assert.DoesNotMatch($"data-client-link[^>]*>(?:(?!</button>).)*>{name}<", html);
    }

    [Fact]
    public async Task APointerOnTheTable_HoldsTheOrder_OnlyOnceTheRatesHaveCome()
    {
        await using var renderer = Create();
        LateCard? card = null;
        await renderer.RenderAsync<LateCard>(new() { [nameof(LateCard.Ready)] = (Action<LateCard>)(c => card = c) });
        async Task<string> FirstAsync() => System.Text.RegularExpressions.Regex.Match(
            await renderer.HtmlAsync(), """<tbody>.*?<a href="[^"]*"[^>]*>([^<]+)</a>""", System.Text.RegularExpressions.RegexOptions.Singleline).Groups[1].Value;
        Assert.Equal("A Client With a Really Long Descriptive Name", await FirstAsync());

        await renderer.RaiseAsync("onpointerenter", new PointerEventArgs { PointerType = "mouse" }, "class", "card-body");
        await card!.ArriveAsync(Sample.Live.ToDictionary(p => p.Key, p => p.Value with { WanDownBps = 0 }));
        Assert.Equal("A Client With a Really Long Descriptive Name", await FirstAsync());
        await card.ArriveAsync(Sample.Live);
        Assert.Equal("Office Laptop", await FirstAsync());

        // From here the rows keep their places, whatever the rates do, a refresh that brings none included.
        await card.ArriveAsync(new Dictionary<string, HogClient>());
        Assert.Equal("Office Laptop", await FirstAsync());
        await card.ArriveAsync(Sample.Live.ToDictionary(p => p.Key, p => p.Value with { WanDownBps = 1_000_000_000 - p.Value.WanDownBps }));
        Assert.Equal("Office Laptop", await FirstAsync());
    }

    /// <summary>The card sorted by WAN download, as it is before its first live rates.</summary>
    private sealed class LateCard : SampleCard
    {
        [Parameter] public Action<LateCard>? Ready { get; set; }

        protected override void OnParametersSet()
        {
            Set("_sort", AllClientsSort.WanDown);
            Set("_descending", true);
            base.OnParametersSet();
            Ready?.Invoke(this);
        }

        protected override IReadOnlyDictionary<string, HogClient> FirstLive => new Dictionary<string, HogClient>();

        public Task ArriveAsync(IReadOnlyDictionary<string, HogClient> live) => InvokeAsync(() =>
        {
            Set("_live", live);
            Rebuild();
            StateHasChanged();
        });
    }

    private static async Task KeepAsync(string file, string html)
    {
        if (Environment.GetEnvironmentVariable("ALL_CLIENTS_RENDER_DIR") is { Length: > 0 } dir)
            await File.WriteAllTextAsync(Path.Combine(dir, file), html);
    }

    [Theory]
    [InlineData(false, "Loading clients...")]
    [InlineData(true, null)]
    public async Task WithNoConsoleYet_NeverSaysThereAreNoClients(bool initialized, string? shown)
    {
        var console = Unused<UniFiConnectionService>();
        typeof(UniFiConnectionService).GetProperty(nameof(UniFiConnectionService.IsInitialized))!.SetValue(console, initialized);
        await using var renderer = Create(console);

        await renderer.RenderAsync<AllClientsCard>(new());
        var html = await renderer.HtmlAsync();

        Assert.DoesNotContain("No clients found", html);
        if (shown != null) Assert.Contains(shown, html);
        else Assert.DoesNotContain("all-clients-card", html);
    }

    private static InteractiveRenderer Create(UniFiConnectionService? console = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var site = new SiteContextService(new HttpContextAccessor(), new SiteDatabasePaths(Path.Combine(Path.GetTempPath(), "ac.db")));
        site.OverrideSite("main");
        services.AddSingleton(site);
        services.AddSingleton(Mock.Of<IJSRuntime>());
        services.AddSingleton(Mock.Of<IClientIcons>());
        services.AddSingleton(Mock.Of<Microsoft.AspNetCore.Mvc.ViewFeatures.IFileVersionProvider>());
        services.AddSingleton(Mock.Of<NetworkOptimizer.Web.Services.Identity.IUserPreferences>());
        services.AddSingleton(Mock.Of<IIeeeOuiDatabase>());
        services.AddSingleton<NavigationManager>(new Navigation());
        // Used only once the page is live, which this renderer never is.
        services.AddSingleton(Unused<ClientDashboardService>());
        services.AddSingleton(console ?? Unused<UniFiConnectionService>());
        services.AddSingleton(Unused<BandwidthHogsService>());
        services.AddSingleton(Mock.Of<NetworkOptimizer.Web.Services.Monitoring.LiveTraffic.ILiveTrafficService>());
        services.AddSingleton(Unused<LiveWanScope>());
        services.AddSingleton(Unused<SiteSpeedTestTargetResolver>());
        services.AddSingleton(new CircuitLink());
        services.AddSingleton(Unused<MonitoringLiveStats>());
        return new InteractiveRenderer(services.BuildServiceProvider());
    }

    private static T Unused<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private sealed class Navigation : NavigationManager
    {
        public Navigation() => Initialize("http://localhost/", "http://localhost/client-dashboard/all");
    }

    /// <summary>The card with rates and types in hand, as after its first refresh.</summary>
    private class SampleCard : AllClientsCard
    {
        protected override void OnParametersSet()
        {
            Set("_live", FirstLive);
            Set("_icons", new ClientIconMap("main", Sample.Clients.Where(c => c.Mac != null).ToDictionary(c => c.Mac!, _ => "sample"), categoryByMac: Sample.Types, gatewayUrl: "/images/devices/ucg-fiber.png"));
            Set("_gatewayName", "Site Gateway");
            Set("_clients", Sample.Clients);
            Set("_ownIp", "198.51.100.7");
            Set("_tunnels", new Dictionary<string, NetworkOptimizer.Web.Services.Monitoring.LiveTraffic.TunnelClientRates>
            {
                ["198.51.100.7"] = new(48_200_000, 3_100_000, null, null, "server-tailnet", "192.0.2.14"),
                ["198.51.100.10"] = new(6_400_000, 420_000, 6_100_000, 400_000),
            });
            Set("_loaded", true);
            Set("_liveRead", true);
            Rebuild();
        }

        protected virtual IReadOnlyDictionary<string, HogClient> FirstLive => Sample.Live;

        protected void Rebuild() =>
            typeof(AllClientsCard).GetMethod("Rebuild", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(this, null);

        protected void Set(string field, object value) =>
            typeof(AllClientsCard).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(this, value);
    }

    private static class Sample
    {
        public static readonly List<SelectableClient> Clients = new();
        public static readonly Dictionary<string, HogClient> Live = new();
        public static readonly Dictionary<string, ClientDeviceCategory> Types = new();

        static Sample()
        {
            Add("Office Laptop", ClientDeviceCategory.Laptop, new() { Band = "6", SignalDbm = -48, LinkDownKbps = 2_882_400, LinkUpKbps = 2_161_800, Network = "Management", Ssid = "Office", ViaDevice = "Office AP", DownBps = 412_300_000, UpBps = 18_200_000, WanDownBps = 388_000_000, WanUpBps = 12_400_000 });
            Add("Living Room TV", ClientDeviceCategory.SmartTV, new() { Band = "5", SignalDbm = -61, LinkDownKbps = 866_700, LinkUpKbps = 780_000, Network = "IoT", Ssid = "Home Devices", ViaDevice = "Living Room AP", DownBps = 24_800_000, UpBps = 310_000, WanDownBps = 24_600_000, WanUpBps = 290_000 });
            Add("Doorbell", ClientDeviceCategory.Camera, new() { Band = "2.4", SignalDbm = -74, LinkDownKbps = 72_200, LinkUpKbps = 65_000, Network = "IoT", Ssid = "Home Devices", ViaDevice = "Living Room AP", DownBps = 42_000, UpBps = 2_100_000, WanDownBps = 0, WanUpBps = 0 });
            Add("File Server", ClientDeviceCategory.NAS, new() { IsWired = true, ViaPort = "Port 26", ViaPortName = "SFP+ 2", LinkDownKbps = 10_000_000, LinkUpKbps = 10_000_000, ViaDevice = "Rack Switch Aggregation", Network = "Management", DownBps = 1_240_000_000, UpBps = 2_310_000_000, WanDownBps = 0, WanUpBps = 84_000 });
            Add("Hypervisor Guest", ClientDeviceCategory.Server, new() { IsWired = true, ViaPort = "Port 7", LinkDownKbps = 2_500_000, LinkUpKbps = 2_500_000, ViaDevice = "Rack Switch Aggregation", Network = "Management", PortClientCount = 3, WanDownBps = 1_200_000, WanUpBps = 96_000 });
            Add("A Client With a Really Long Descriptive Name", ClientDeviceCategory.Unknown, new() { Band = "5", SignalDbm = -83, Network = "VPN", Ssid = "An SSID of Thirty-Two Characters", ViaDevice = "Office AP", DownBps = 0, UpBps = 0, WanDownBps = 0, WanUpBps = 0 });
            Add("Printer", ClientDeviceCategory.Printer, null, online: false);
            Clients.Add(new SelectableClient("198.51.100.7", "Backup Server", false, Vpn: HopType.Tailscale));
            Clients.Add(new SelectableClient("198.51.100.8", "Away Laptop", false, Vpn: HopType.Teleport));
            Clients.Add(new SelectableClient("198.51.100.9", "Admin Tunnel", false, Vpn: HopType.Vpn));
            Clients.Add(new SelectableClient("198.51.100.10", "Away Phone", false, Vpn: HopType.Vpn, VpnProtocol: "WireGuard"));
            Clients.Add(new SelectableClient("198.51.100.11", "Away Tablet", false, Vpn: HopType.Vpn, VpnProtocol: "OpenVPN"));
            for (var i = 0; i < 22; i++)
                Add($"Sensor {i + 1:00}", ClientDeviceCategory.IoTGeneric, new() { Band = "2.4", SignalDbm = -55 - i, Network = "IoT", Ssid = "Home Devices", ViaDevice = "Office AP", DownBps = 900 * i, UpBps = 400 * i, WanDownBps = 0, WanUpBps = 0 });
        }

        private static void Add(string name, ClientDeviceCategory type, HogClient? live, bool online = true)
        {
            var mac = $"aa:bb:cc:dd:ee:{Clients.Count + 1:x2}";
            Clients.Add(new SelectableClient($"192.0.2.{Clients.Count + 11}", name, live?.IsWired ?? true, mac, online));
            if (live != null) Live[mac] = live;
            if (type != ClientDeviceCategory.Unknown) Types[mac] = type;
        }
    }
}
