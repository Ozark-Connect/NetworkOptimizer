using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;

namespace NetworkOptimizer.Web.BrowserTests;

/// <summary>
/// The Device Details and Device Stats charts (wwwroot/js/device-health-charts.js) on a new time range. Every
/// ApexCharts update redraws the whole chart, so a range change sends the date caption, the data, and the event marks as
/// one update per chart.
/// </summary>
[Collection(BrowserCollection.Name)]
public class DeviceChartRedrawTests
{
    private const string Origin = "http://device-charts.test";
    private readonly BrowserFixture _fx;

    public DeviceChartRedrawTests(BrowserFixture fx) => _fx = fx;

    private static string Card(string cls) => $"<div class=\"chart-card\"><div class=\"{cls}\" style=\"width:900px\"></div></div>";

    private static string Html(string options) => $$"""
        <!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="css/app.css"><script src="js/display-time.js"></script></head>
        <body><div id="c"><div class="time-range-selector">
          <button data-shift="back">back</button><button data-shift="forward">forward</button>
          <button data-range="1">1h</button><button data-range="6">6h</button><button data-range="24">24h</button><button data-range="168">7d</button></div>
        <div class="health-filter-badges"></div>
        {{Card("health-temp-chart")}}{{Card("health-cpu-chart")}}{{Card("health-mem-chart")}}{{Card("health-fan-chart")}}
        <div class="health-custom-charts"></div><div class="health-check-charts"></div></div>
        <script type="module">
          const m = await import('/js/device-health-charts.js');
          await m.mount('c', { invokeMethodAsync: () => Promise.resolve() }, {{options}});
          const proto = Object.getPrototypeOf(Apex._chartInstances[0].chart), update = proto.update;
          window.draws = {};
          proto.update = function (...a) { const id = this.w.globals.chartID; draws[id] = (draws[id] || 0) + 1; return update.apply(this, a); };
          window.ready = true;
        </script></body></html>
        """;

    /// <summary>One gateway or two devices, with a restart early in the window and an alert late in it, whatever its length.</summary>
    private static string Payload(int hours, bool two)
    {
        var to = DateTime.UtcNow;
        var span = TimeSpan.FromHours(hours);
        string At(double share) => (to - span + span * share).ToString("o");
        object Device(string mac, string name) => new
        {
            mac, name, isGateway = false,
            data = Enumerable.Range(0, 60).Select(i => new { time = At(i / 59.0), cpu = 20 + i % 7, mem = 60 + i % 3, temp = 50 + i % 4, fan = 1600 + i }),
            custom = new { c1 = Enumerable.Range(0, 60).Select(i => new { time = At(i / 59.0), value = 40 + i % 5 }) },
            @checks = new { k1 = Enumerable.Range(0, 60).Select(i => new { time = At(i / 59.0), value = 12 + i % 3 }) },
        };
        var first = Device("aa:bb:cc:dd:ee:01", "Device 1");
        return JsonSerializer.Serialize(new
        {
            devices = two ? [first, Device("aa:bb:cc:dd:ee:02", "Device 2")] : new[] { first },
            customFields = new[] { new { fieldName = "c1", description = "Fan Duty" } },
            healthChecks = new[] { new { fieldName = "k1", name = "Root Disk", op = ">", threshold = 80, unit = "%" } },
            events = new[]
            {
                new { time = At(0.2), key = "aa:bb:cc:dd:ee:01", kind = "reboot", severity = "Info", title = "Restarted" },
                new { time = At(0.8), key = "aa:bb:cc:dd:ee:01", kind = "alert", severity = "Warning", title = "High temperature" },
            },
        });
    }

    private async Task<IPage> OpenAsync(string options, bool two)
    {
        var page = await _fx.Browser!.NewPageAsync(new BrowserNewPageOptions { ViewportSize = new ViewportSize { Width = 1280, Height = 1600 } });
        var apex = ApexChartsRoot();
        await page.RouteAsync($"{Origin}/**", async route =>
        {
            var uri = new Uri(route.Request.Url);
            var path = uri.AbsolutePath.TrimStart('/');
            if (path == "page.html") { await route.FulfillAsync(new RouteFulfillOptions { Body = Html(options), ContentType = "text/html" }); return; }
            if (path.StartsWith("api/", StringComparison.Ordinal))
            {
                var hours = Regex.Match(uri.Query, @"rangeHours=(\d+)");
                var body = path.EndsWith("device-health-chart", StringComparison.Ordinal) ? Payload(hours.Success ? int.Parse(hours.Groups[1].Value) : 1, two) : "{}";
                await route.FulfillAsync(new RouteFulfillOptions { Body = body, ContentType = "application/json" });
                return;
            }
            const string lib = "_content/Blazor-ApexCharts/";
            var file = path.StartsWith(lib, StringComparison.Ordinal) ? Path.Combine(apex, path[lib.Length..]) : Path.Combine(_fx.WebRoot, path);
            if (!File.Exists(file)) { await route.FulfillAsync(new RouteFulfillOptions { Status = 404 }); return; }
            await route.FulfillAsync(new RouteFulfillOptions { Body = await File.ReadAllTextAsync(file), ContentType = path.EndsWith(".css") ? "text/css" : "application/javascript" });
        });
        await page.GotoAsync($"{Origin}/page.html");
        await page.WaitForFunctionAsync("window.ready === true");
        await page.WaitForTimeoutAsync(500);
        return page;
    }

    // The chart library ships in its package, not in wwwroot. The version is the one the Web project references.
    private string ApexChartsRoot()
    {
        var version = Regex.Match(File.ReadAllText(Path.Combine(_fx.WebRoot, "..", "NetworkOptimizer.Web.csproj")), "\"Blazor-ApexCharts\" Version=\"([^\"]+)\"").Groups[1].Value;
        var packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } set ? set
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        return Path.Combine(packages, "blazor-apexcharts", version, "staticwebassets");
    }

    private static async Task PickAsync(IPage page, string range)
    {
        await page.EvaluateAsync("() => { window.draws = {}; }");
        await page.ClickAsync($"[data-range='{range}']");
        await page.WaitForTimeoutAsync(700);
    }

    private static Task<string> DrawsAsync(IPage page) =>
        page.EvaluateAsync<string>("() => Object.values(draws).sort().join(',')");

    [BrowserFact]
    public async Task NewRange_DrawsEachChartOnce_WithItsCaptionAndMarks()
    {
        var page = await OpenAsync("{ device: 'aa:bb:cc:dd:ee:01', user: 'u1' }", two: false);

        foreach (var range in new[] { "24", "168", "1", "6" })
        {
            await PickAsync(page, range);
            Assert.Equal("1,1,1,1,1,1", await DrawsAsync(page));
            Assert.Equal(12, await page.EvaluateAsync<int>("() => document.querySelectorAll('.apexcharts-xaxis-annotation-label').length"));
        }
        await page.CloseAsync();
    }

    [BrowserFact]
    public async Task DeviceStats_KeepsOnlyTheChosenDevice_OnANewRange()
    {
        var page = await OpenAsync("{ user: 'u1' }", two: true);
        const string lines = "() => [...document.querySelectorAll('.health-cpu-chart .apexcharts-series')].map(s => s.getAttribute('seriesName')).join(',')";
        Assert.Equal("Device-1,Device-2", (await page.EvaluateAsync<string>(lines)).Replace('x', '-'));

        await page.ClickAsync(".health-filter-badges button:has-text('Device 2')");
        await page.WaitForTimeoutAsync(400);
        var one = await page.EvaluateAsync<string>(lines);
        await PickAsync(page, "24");

        Assert.Equal(one, await page.EvaluateAsync<string>(lines));
        Assert.Equal("1,1,1,1,1,1", await DrawsAsync(page));
        Assert.DoesNotContain(",", one);
        await page.CloseAsync();
    }

    [BrowserFact]
    public async Task ForwardArrow_IsOffWhileTheWindowEndsNow()
    {
        var page = await OpenAsync("{ device: 'aa:bb:cc:dd:ee:01', user: 'u1' }", two: false);
        Task<bool> Off() => page.IsDisabledAsync("[data-shift='forward']");

        Assert.True(await Off());
        await page.ClickAsync("[data-shift='back']");
        Assert.False(await Off());
        await page.ClickAsync("[data-shift='forward']");
        Assert.True(await Off());

        await page.ClickAsync("[data-shift='back']");
        await PickAsync(page, "24");
        Assert.True(await Off());
        await page.CloseAsync();
    }

    /// <summary>A picked range that ends now holds its place, so time passes it and there is a newer window to step to.</summary>
    [BrowserFact]
    public async Task ForwardArrow_ComesBackOnceTimePassesAFixedEnd()
    {
        var page = await _fx.Browser!.NewPageAsync();
        await page.RouteAsync($"{Origin}/**", route => route.FulfillAsync(new RouteFulfillOptions
        {
            Body = route.Request.Url.Contains("chart-window.js") ? File.ReadAllText(Path.Combine(_fx.WebRoot, "js", "chart-window.js")) : "<div id=\"c\"><button data-shift=\"forward\">forward</button></div>",
            ContentType = route.Request.Url.Contains("chart-window.js") ? "application/javascript" : "text/html",
        }));
        await page.Clock.InstallAsync(new() { TimeDate = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc) });
        await page.GotoAsync($"{Origin}/arrow.html");
        // Stopped, or a slow machine's own seconds count too.
        await page.Clock.PauseAtAsync(new DateTime(2026, 1, 1, 12, 5, 0, DateTimeKind.Utc));
        await page.EvaluateAsync("async () => { window.w = await import('/js/chart-window.js'); w.syncForwardArrow(document.getElementById('c'), new Date()); }");
        Assert.True(await page.IsDisabledAsync("button"));

        await page.Clock.RunForAsync(59_000);
        Assert.True(await page.IsDisabledAsync("button"));
        await page.Clock.RunForAsync(2_000);
        Assert.False(await page.IsDisabledAsync("button"));

        // Stepped forward by half of an hour-long window with ten minutes to go, it stops at now.
        Assert.Equal(600_000, await page.EvaluateAsync<double>("() => w.shiftDelta(new Date(Date.now() - 600000), 'forward', 1800000)"));
        Assert.Equal(-1_800_000, await page.EvaluateAsync<double>("() => w.shiftDelta(new Date(), 'back', 1800000)"));
        await page.CloseAsync();
    }
}
