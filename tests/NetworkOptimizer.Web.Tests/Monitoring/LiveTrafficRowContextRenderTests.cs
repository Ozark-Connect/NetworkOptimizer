using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Components.Shared.Monitoring.LiveTraffic;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Monitoring.LiveTraffic;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

/// <summary>
/// The rows inherit <c>Context</c> from <see cref="LiveTrafficPieces"/>. When Razor tag discovery cannot see that
/// parameter, a host's <c>Context="Feed.RowContext"</c> compiles as a string and the row throws on render.
/// </summary>
public class LiveTrafficRowContextRenderTests
{
    [Fact]
    public async Task ClientLiveDnsCard_PassesRowContextTyped()
    {
        var row = new LiveDnsRow(DateTime.UtcNow, "Laptop", "192.0.2.10", "example.com", "A", "Gateway", "192.0.2.1",
            Bypass: false, Encrypted: false, RCode: "NOERROR", LatencyMs: 12, Answered: true);
        var service = new Mock<ILiveTrafficService>();
        service.Setup(s => s.GetViewAsync(It.IsAny<LiveTrafficQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LiveTrafficView { State = LiveTrafficState.Live, Dns = [row], DnsActive = true });
        using var feed = new ClientLiveFeed(service.Object, f => f(), "aa:bb:cc:dd:ee:ff", "Laptop", ["192.0.2.10"], NullLogger.Instance);
        await feed.RefreshAsync();
        Assert.NotNull(feed.View);

        var services = new ServiceCollection();
        services.AddLogging();
        var site = new SiteContextService(new HttpContextAccessor(), new SiteDatabasePaths(Path.Combine(Path.GetTempPath(), "lt.db")));
        site.OverrideSite("main");
        services.AddSingleton(site);
        var displayTime = new Mock<IDisplayTimeZone>();
        displayTime.SetupGet(d => d.Zone).Returns(TimeZoneInfo.Utc);
        displayTime.SetupGet(d => d.Format).Returns(NetworkOptimizer.Core.Helpers.DisplayFormat.Fallback);
        displayTime.SetupGet(d => d.BrowserFormat).Returns(NetworkOptimizer.Core.Helpers.DisplayFormat.Fallback);
        services.AddSingleton(displayTime.Object);
        await using var sp = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(sp, sp.GetRequiredService<ILoggerFactory>());

        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.RenderComponentAsync<ClientLiveDnsCard>(
                ParameterView.FromDictionary(new Dictionary<string, object?> { ["Feed"] = feed }));
            await root.QuiescenceTask;
            return root.ToHtmlString();
        });

        Assert.Contains("example.com", html);
    }
}
