using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Moq;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Components.Shared.GuestWifi;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Authorization;
using NetworkOptimizer.Web.Services.ChangeControl;
using NetworkOptimizer.Web.Services.ClientIcons;
using NetworkOptimizer.Web.Services.GuestWifi;
using NetworkOptimizer.Web.Services.Identity;
using Xunit;
using Page = NetworkOptimizer.Web.Components.Pages.GuestWifi;

namespace NetworkOptimizer.Web.Tests.GuestWifi;

/// <summary>The Guest Wi-Fi page's real markup. Set GUEST_WIFI_RENDER_DIR to keep the HTML for screenshots.</summary>
public class GuestWifiPageRenderTests
{
    private static readonly GuestNetwork Lake = new("lake", "Lakehouse Guest", true, false);
    private static readonly GuestNetwork Boat = new("boat", "Boathouse Guest", false, true);

    private static readonly LandingPageStyle Style = new("Welcome to the Lakehouse", "Enjoy your stay. Here is how to get online.",
        "#14505f", "#FFFFFF", "#1d2b30", "#2b8a9e", 100, 25, 128, "center", "logo1", null, null);

    private static readonly GuestWifiDetails Details = new(
    [
        new() { Network = Lake, Security = "Open", LandingPagePassword = "sunny-dock-42", AccessLasts = TimeSpan.FromDays(2), QrText = WifiQrCode.Open("Lakehouse Guest", false) },
        new() { Network = Boat, Security = "WPA2", Encrypted = true, WifiPassword = "paddle-first-88", QrText = WifiQrCode.WithPassword("Boathouse Guest", "paddle-first-88", false) },
    ], Style);

    [Fact]
    public async Task Page_ShowsTheBannerNumbersDetailsAndGuests()
    {
        await using var renderer = Create();
        await renderer.RenderAsync<SamplePage>(new());
        var html = await renderer.HtmlAsync();
        await KeepAsync("page.html", html);

        Assert.Contains("Lakehouse Guest is not encrypted", html);
        Assert.Matches("""href="/audit\?finding=[^"]*"[^>]*>View Finding<""", html);
        Assert.Contains("Wi-Fi password failed (4)", html);
        Assert.Contains("No limit", html);
        Assert.Contains("/client-dashboard?mac=", html);
        // Masked until someone asks.
        Assert.DoesNotMatch("""guest-secret"[^>]*>\s*sunny-dock-42""", html);

        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "aria-label", "Show the landing page password");
        Assert.Matches("""guest-secret"[^>]*>\s*sunny-dock-42""", await renderer.HtmlAsync());
    }

    [Fact]
    public async Task Guests_FilterFromPillsHeadersAndSearch()
    {
        await using var renderer = Create();
        await renderer.RenderAsync<SamplePage>(new());

        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "aria-label", "Hide Wi-Fi Network Lakehouse Guest");
        var html = await renderer.HtmlAsync();
        Assert.Matches("""is-exclude[^>]*>\s*Not Wi-Fi Network\s*<b>Lakehouse Guest</b>""", html);
        Assert.DoesNotContain("Galaxy S26", html);

        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "id", "guests-column-Status");
        html = await renderer.HtmlAsync();
        await KeepAsync("filter.html", html);
        Assert.Contains("role=\"dialog\" aria-label=\"Filter by Status\"", html);
        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "class", "lt-fpop-backdrop");

        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "class", "lt-clear");
        await renderer.RaiseAsync("oninput", new ChangeEventArgs { Value = "never" }, "aria-label", "Filter guests");
        html = await renderer.HtmlAsync();
        Assert.Contains("Galaxy S26", html);
        Assert.DoesNotContain("Pixel 11", html);

        await renderer.RaiseAsync("oninput", new ChangeEventArgs { Value = "nobody here" }, "aria-label", "Filter guests");
        Assert.Contains("No guests match.", await renderer.HtmlAsync());
    }

    [Fact]
    public async Task ANetworkTab_NarrowsTheWholePage()
    {
        await using var renderer = Create();
        await renderer.RenderAsync<SamplePage>(new());
        await renderer.RaiseAsync("onclick", new MouseEventArgs(), "data-network", "boat");
        var html = await renderer.HtmlAsync();
        Assert.DoesNotContain("Galaxy S26", html);
        Assert.DoesNotContain("landing page password", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Pixel 11", html);
    }

    [Theory]
    [InlineData(0, "print.html")]
    [InlineData(1, "print-wifi.html")]
    public async Task ThePrintCard_TakesTheLandingPageStyle_AndHidesThePassword(int network, string file)
    {
        await using var renderer = Create();
        await renderer.RenderAsync<GuestPrintDialog>(new() { ["Network"] = Details.Networks[network], ["Style"] = Style });
        var html = await renderer.HtmlAsync();
        await KeepAsync(file, html);
        var password = network == 0 ? "sunny-dock-42" : "paddle-first-88";
        Assert.Contains("Welcome to the Lakehouse", html);
        Assert.Contains("--card-bg: #14505f", html);
        Assert.Contains("/api/guest-wifi/landing-page/images/logo?file=logo1&amp;site=", html);
        Assert.Contains(password, html);

        await renderer.RaiseAsync("onchange", new ChangeEventArgs { Value = false }, "type", "checkbox");
        html = await renderer.HtmlAsync();
        await KeepAsync("plain-" + file, html);
        Assert.DoesNotContain("--card-bg", html);
        Assert.DoesNotContain("Welcome to the Lakehouse", html);
    }

    [Theory]
    [InlineData("Boathouse Guest", true, """<a class="device-name-link" href="/guest-wifi?guest=aa%3Abb%3Acc%3Add%3Aee%3A01&amp;network=boat&amp;site=main" data-tooltip="View in Guest Wi-Fi" data-tooltip-hover-only>Boathouse Guest</a>""")]
    [InlineData("Boathouse Guest", false, """<a href="/guest-wifi?guest=aa%3Abb%3Acc%3Add%3Aee%3A01&amp;site=main" data-tooltip="SSID: View in Guest Wi-Fi">Boathouse Guest</a>""")]
    [InlineData("Home", true, "Home")]
    [InlineData("Home", false, """<span data-tooltip="SSID">Home</span>""")]
    public async Task AClientsSsid_LinksOnlyAGuestNetwork_AndNamesItFromAHistoryRow(string ssid, bool inTable, string markup)
    {
        await using var renderer = Create();
        await renderer.RenderAsync<ClientSsid>(new() { ["Ssid"] = ssid, ["Mac"] = "aa:bb:cc:dd:ee:01", ["InTable"] = inTable });
        Assert.Equal(markup, Regex.Replace(await renderer.HtmlAsync(), "<!--!-->", "").Trim());
    }

    /// <summary>A registry whose main site has read its guest networks.</summary>
    private static GuestWifiRegistry Registry()
    {
        static void Set(object on, string field, object value) =>
            on.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(on, value);
        var collector = (GuestWifiCollector)RuntimeHelpers.GetUninitializedObject(typeof(GuestWifiCollector));
        Set(collector, "_networks", new List<GuestNetwork> { Lake, Boat });
        var registry = (GuestWifiRegistry)RuntimeHelpers.GetUninitializedObject(typeof(GuestWifiRegistry));
        Set(registry, "_instances", new System.Collections.Concurrent.ConcurrentDictionary<string, GuestWifiCollector> { ["main"] = collector });
        return registry;
    }

    private static async Task KeepAsync(string file, string html)
    {
        if (Environment.GetEnvironmentVariable("GUEST_WIFI_RENDER_DIR") is { Length: > 0 } dir)
            await File.WriteAllTextAsync(Path.Combine(dir, file), Regex.Replace(html, "<!--!-->", ""));
    }

    private static InteractiveRenderer Create()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var site = new SiteContextService(new HttpContextAccessor(), new SiteDatabasePaths(Path.Combine(Path.GetTempPath(), "gw.db")));
        site.OverrideSite("main");
        services.AddSingleton(site);
        services.AddSingleton(Mock.Of<IJSRuntime>());
        services.AddSingleton(Mock.Of<IClientIcons>());
        services.AddSingleton(Mock.Of<IGuestWifiService>());
        services.AddSingleton(Registry());
        services.AddSingleton(Mock.Of<IChangeControlService>());
        services.AddSingleton(Mock.Of<IUserPreferences>());
        services.AddSingleton(Mock.Of<Microsoft.AspNetCore.Mvc.ViewFeatures.IFileVersionProvider>());
        services.AddSingleton<NavigationManager>(new Navigation());
        services.AddSingleton((UniFiConnectionService)RuntimeHelpers.GetUninitializedObject(typeof(UniFiConnectionService)));
        services.AddSingleton(new CircuitLink());
        services.AddSingleton<PullToRefreshState>();
        services.AddSingleton(Mock.Of<ApexCharts.IApexChartService>());
        var time = new Mock<IDisplayTimeZone>();
        time.SetupGet(t => t.Zone).Returns(TimeZoneInfo.Utc);
        time.SetupGet(t => t.Format).Returns(DisplayFormat.Fallback);
        services.AddSingleton(time.Object);
        AddAuthorization(services);
        return new InteractiveRenderer(services.BuildServiceProvider());
    }

    private static void AddAuthorization(IServiceCollection services)
    {
        services.AddAuthorizationCore(o =>
        {
            foreach (var policy in new[] { Policies.SiteViewer, Policies.SiteOperator, Policies.SiteAdmin }) o.AddPolicy(policy, b => b.RequireAssertion(_ => true));
        });
        services.AddCascadingAuthenticationState();
        var state = new Mock<AuthenticationStateProvider>();
        state.Setup(s => s.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(new(new System.Security.Claims.ClaimsIdentity("test"))));
        services.AddSingleton(state.Object);
    }

    private sealed class Navigation : NavigationManager
    {
        public Navigation() => Initialize("http://localhost/", "http://localhost/guest-wifi");
    }

    /// <summary>The page with a week of guests in hand, as after its first load.</summary>
    private sealed class SamplePage : Page
    {
        protected override void OnInitialized()
        {
            Set("_details", Details);
            Set("_detailsRead", true);
            Set("_findings", new List<GuestWifiFinding> { new("lake", "/audit?finding=abc") });
            Set("_activity", Activity());
            typeof(Page).GetMethod("Rebuild", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(this, null);
        }

        private void Set(string field, object value) =>
            typeof(Page).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(this, value);
    }

    private static GuestWifiActivity Activity()
    {
        var now = DateTime.UtcNow;
        var attempts = new List<GuestWifiConnection>();
        var signIns = new List<GuestWifiSignIn>();
        var online = new List<GuestOnline>();
        void Attempt(int n, string name, GuestNetwork net, string ap, DateTime at, string status = "SUCCESS") => attempts.Add(new()
        {
            EventId = Guid.NewGuid().ToString(), ClientMac = MacOf(n), ClientName = name, ClientIp = $"192.0.2.{n + 10}", WlanId = net.Id, ApName = ap, At = at,
            Status = status, Success = status == "SUCCESS",
        });
        void SignIn(int n, string name, DateTime at, double hours, long bytes, bool returning) => signIns.Add(new()
        {
            SignInId = Guid.NewGuid().ToString(), ClientMac = MacOf(n), ClientName = name, WlanId = Lake.Id, StartedAt = at, EndsAt = at.AddHours(hours), Bytes = bytes, IsReturning = returning,
        });

        Attempt(1, "Guest iPhone", Lake, "Dock", now.AddHours(-2));
        SignIn(1, "Guest iPhone", now.AddHours(-2), 48, 212_000_000, false);
        Attempt(2, "Guest MacBook", Lake, "Great Room", now.AddHours(-5));
        SignIn(2, "Guest MacBook", now.AddHours(-5), 48, 1_900_000_000, true);
        Attempt(3, "Galaxy S26", Lake, "Great Room", now.AddMinutes(-40));
        for (var i = 0; i < 4; i++) Attempt(4, "Pixel 11", Boat, "Boathouse", now.AddMinutes(-30 + i), "WPA_AUTHENTICATION_FAILURE");
        Attempt(5, "Guest iPad", Boat, "Boathouse", now.AddHours(-7));
        Attempt(6, "Work Laptop", Lake, "Great Room", now.AddHours(-54));
        SignIn(6, "Work Laptop", now.AddHours(-54), 48, 3_200_000_000, false);
        foreach (var (n, name, net) in new[] { (1, "Guest iPhone", Lake), (2, "Guest MacBook", Lake), (5, "Guest iPad", Boat) })
            online.Add(new(MacOf(n), name, $"192.0.2.{n + 10}", net.Id, null, net == Lake ? true : null, 640_000_000, now.AddHours(-7)));
        for (var n = 7; n < 40; n++)
        {
            var at = now.AddHours(-3 - n * 3.9);
            Attempt(n, $"Guest Phone {n}", Lake, n % 2 == 0 ? "Dock" : "Great Room", at);
            SignIn(n, $"Guest Phone {n}", at, 48, n * 7_000_000, n % 3 == 0);
        }
        foreach (var a in attempts.Where(a => a.WlanId == Lake.Id && a.ClientMac != MacOf(3))) a.Security = a.ClientIp!.EndsWith('7') ? "Open" : "Enhanced Open";
        return new GuestWifiActivity([Lake, Boat], attempts.OrderBy(a => a.At).ToList(), signIns, new Dictionary<string, DateTime> { [MacOf(5)] = now.AddDays(-6) },
            online, new Dictionary<string, string>(), now.AddDays(-3), false);
    }

    private static string MacOf(int n) => $"aa:bb:cc:dd:ee:{n:x2}";
}
