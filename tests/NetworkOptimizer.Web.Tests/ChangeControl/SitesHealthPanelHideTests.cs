using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Components.Shared;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.ChangeControl;
using NetworkOptimizer.Web.Services.ChangeControl.SiteHealth;
using NetworkOptimizer.Web.Services.Identity;
using Xunit;

namespace NetworkOptimizer.Web.Tests.ChangeControl;

/// <summary>
/// The Dashboard Sites card with hidden sites, rendered from the real component. Set SITES_RENDER_DIR to
/// keep the HTML for screenshots.
/// </summary>
public class SitesHealthPanelHideTests
{
    private static readonly DateTime HiddenAt = DateTime.UtcNow.AddDays(-3);

    private static SiteHealthSummary Site(string name, double? health, bool online = true) => new()
    {
        SiteId = name[^1], Slug = name.ToLowerInvariant().Replace(' ', '-'), Name = name, Online = online,
        Connection = online ? "Console up" : "Console unreachable", CreatedAt = DateTime.UtcNow.AddDays(-90),
        UnreachableSince = online ? null : DateTime.UtcNow.AddHours(-2),
        Health = new SiteHealthSeries { Average = health, Latest = health },
    };

    private static readonly List<SiteHealthSummary> Sites =
        [Site("Site 8", null, online: false), Site("Site 9", null, online: false), Site("Site 1", 95.6), Site("Site 2", 97.2), Site("Site 3", 98.8)];

    [Theory]
    [InlineData("less")]
    [InlineData("more")]
    public async Task HiddenSites_LeaveTheCardAndItsCounts(string view)
    {
        var html = await RenderAsync(view, ["site-8", "site-9", "site-3"], newTroubleSince: null);

        html.Should().Contain("3 hidden").And.Contain("Site 1").And.Contain("Site 2");
        html.Should().NotContain("Site 3").And.NotContain("Site 8").And.NotContain("Site 9").And.NotContain("New issue");
        html.Should().NotContain("1 down").And.NotContain("2 down");
        html.Should().Contain("96.4", "the average covers the sites shown");
    }

    [Theory]
    [InlineData("less")]
    [InlineData("more")]
    public async Task HiddenSite_WithNewTrouble_ComesBack(string view)
    {
        var html = await RenderAsync(view, ["site-8", "site-9"], newTroubleSince: HiddenAt.AddDays(1));

        html.Should().Contain("Site 9").And.Contain("New issue").And.Contain("1 down").And.Contain("1 hidden");
        html.Should().NotContain("Site 8");
    }

    [Theory]
    [InlineData("less")]
    [InlineData("more")]
    public async Task HiddenSite_ShowsWhileTheUserIsOnIt(string view)
    {
        var html = await RenderAsync(view, ["site-8", "site-3"], newTroubleSince: null, current: "site-3");

        html.Should().Contain("Site 3").And.Contain("1 hidden").And.Contain("Unhide Site 3 on Dashboard");
        html.Should().NotContain("Site 8").And.NotContain("Unhide Site 1").And.NotContain("New issue");
        html.Should().Contain("97.2", "the average covers the sites shown");
    }

    [Fact]
    public async Task HiddenSite_WhoseTroublePredatesTheHide_StaysHidden()
    {
        var html = await RenderAsync("less", ["site-9"], newTroubleSince: HiddenAt.AddHours(-1));
        html.Should().NotContain("Site 9").And.Contain("1 hidden");
    }

    [Fact]
    public async Task NothingHidden_ShowsEverySite()
    {
        var html = await RenderAsync("less", [], newTroubleSince: DateTime.UtcNow.AddHours(-1));
        html.Should().Contain("2 down").And.Contain("Site 8").And.NotContain("New issue").And.NotContain(" hidden<");
    }

    private static async Task<string> RenderAsync(string view, string[] hidden, DateTime? newTroubleSince, string current = "site-1", [CallerMemberName] string name = "")
    {
        var fleet = new Mock<IChangeControlFleetService>();
        fleet.Setup(f => f.GetSiteHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Sites);
        fleet.Setup(f => f.GetNewTroubleSinceAsync("site-9", It.IsAny<CancellationToken>())).ReturnsAsync(newTroubleSince);
        var management = new Mock<ISiteManagementService>();
        management.Setup(m => m.IsMultiSiteEnabledAsync()).ReturnsAsync(true);
        var agents = new Mock<IAgentEnrollmentService>();
        agents.Setup(a => a.GetAllAgentsAsync()).ReturnsAsync([]);
        var prefs = new Mock<IUserPreferences>();
        prefs.Setup(p => p.GetAsync("dashboard.sites.view")).ReturnsAsync(view);
        prefs.Setup(p => p.GetAsync("dashboard.sites.hidden")).ReturnsAsync(JsonSerializer.Serialize(hidden.ToDictionary(s => s, _ => HiddenAt)));
        var time = new Mock<IDisplayTimeZone>();
        time.SetupGet(d => d.Zone).Returns(TimeZoneInfo.Utc);
        time.SetupGet(d => d.Format).Returns(NetworkOptimizer.Core.Helpers.DisplayFormat.Fallback);

        var services = new ServiceCollection();
        services.AddLogging();
services.AddSingleton(new NetworkOptimizer.Web.Services.CircuitLink());
        services.AddSingleton(fleet.Object);
        services.AddSingleton(management.Object);
        services.AddSingleton(agents.Object);
        services.AddSingleton(prefs.Object);
        services.AddSingleton(time.Object);
        services.AddSingleton((AgentTunnelRegistry)RuntimeHelpers.GetUninitializedObject(typeof(AgentTunnelRegistry)));
        services.AddSingleton<SiteRegistryChangeNotifier>();
        var site = new SiteContextService(new HttpContextAccessor(), new SiteDatabasePaths(Path.Combine(Path.GetTempPath(), "sites-panel.db")));
        site.OverrideSite(current);
        services.AddSingleton(site);
        await using var sp = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(sp, sp.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<SitesHealthPanel>()).ToHtmlString());

        if (Environment.GetEnvironmentVariable("SITES_RENDER_DIR") is { Length: > 0 } dir)
            await File.WriteAllTextAsync(Path.Combine(dir, $"{name}-{view}.html"), html);
        return html;
    }
}
