using Microsoft.Playwright;
using Xunit;

namespace NetworkOptimizer.Web.BrowserTests;

/// <summary>
/// The overlay over the content area while the next page loads (wwwroot/js/page-load-overlay.js). The test page stands
/// in for the layout: Blazor changes the address first, then MainLayout sets data-page with the new page's first draw.
/// </summary>
[Collection(BrowserCollection.Name)]
public class PageLoadOverlayTests
{
    private const string Origin = "http://page-load.test";
    private readonly BrowserFixture _fx;

    public PageLoadOverlayTests(BrowserFixture fx) => _fx = fx;

    private const string Page = """
        <!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width"><link rel="stylesheet" href="/css/app.css"></head><body>
        <div class="app-container"><div class="sidebar"><a id="menu">Menu</a></div>
        <div class="main-content"><header class="top-bar">Bar</header>
        <main class="page-content"><article class="content" data-page="/audit"><span id="no-display-tz" hidden></span><div id="page" style="height:3000px">Audit</div></article></main>
        <footer class="app-footer">Footer</footer></div></div>
        <div id="components-reconnect-modal"></div>
        <script src="/js/page-load-overlay.js"></script>
        <script>
          const el = document.querySelector('.content');
          window.go = p => history.pushState(null, '', p);
          window.draw = p => { document.getElementById('page')?.remove(); el.dataset.page = p; const d = document.createElement('div'); d.id = 'page'; d.textContent = p; el.appendChild(d); };
          window.blank = p => { document.getElementById('page')?.remove(); el.dataset.page = p; };
          window.up = () => document.querySelectorAll('.page-load-overlay').length;
        </script></body></html>
        """;

    private async Task<IPage> OpenAsync(int width = 1280, int height = 800)
    {
        var page = await _fx.Browser!.NewPageAsync(new BrowserNewPageOptions { ViewportSize = new ViewportSize { Width = width, Height = height } });
        await page.RouteAsync($"{Origin}/**", async route =>
        {
            var path = new Uri(route.Request.Url).AbsolutePath.TrimStart('/');
            var file = Path.Combine(_fx.WebRoot, path.Replace('/', Path.DirectorySeparatorChar));
            if (path == "audit") await route.FulfillAsync(new RouteFulfillOptions { Body = Page, ContentType = "text/html" });
            else if (!File.Exists(file)) await route.FulfillAsync(new RouteFulfillOptions { Status = 404 });
            else await route.FulfillAsync(new RouteFulfillOptions { Body = await File.ReadAllTextAsync(file), ContentType = path.EndsWith(".css") ? "text/css" : "application/javascript" });
        });
        await page.GotoAsync($"{Origin}/audit");
        return page;
    }

    private static Task<int> UpAsync(IPage page) => page.EvaluateAsync<int>("window.up()");
    private static Task WaitUpAsync(IPage page) => page.WaitForFunctionAsync("window.up() === 1", null, new PageWaitForFunctionOptions { Timeout = 3000 });

    [BrowserFact]
    public async Task ASlowPage_IsCoveredUntilItDraws()
    {
        var page = await OpenAsync();
        await page.EvaluateAsync("go('/settings')");
        Assert.Equal(0, await UpAsync(page));
        await WaitUpAsync(page);
        await page.EvaluateAsync("draw('/settings')");
        Assert.Equal(0, await UpAsync(page));
        await page.CloseAsync();
    }

    [BrowserFact]
    public async Task AQuickPage_NeverShowsIt()
    {
        var page = await OpenAsync();
        await page.EvaluateAsync("go('/settings'); setTimeout(() => draw('/settings'), 80)");
        await page.WaitForTimeoutAsync(600);
        Assert.Equal(0, await UpAsync(page));
        await page.CloseAsync();
    }

    [BrowserFact]
    public async Task ATabOrFilterChange_NeverShowsIt()
    {
        var page = await OpenAsync();
        await page.EvaluateAsync("go('/audit?tab=2'); history.replaceState(null, '', '/audit?tab=3#x')");
        await page.WaitForTimeoutAsync(500);
        Assert.Equal(0, await UpAsync(page));
        await page.CloseAsync();
    }

    [BrowserFact]
    public async Task AnEmptyDraw_KeepsIt_UntilThePageIsThere()
    {
        var page = await OpenAsync();
        await page.EvaluateAsync("go('/settings')");
        await WaitUpAsync(page);
        await page.EvaluateAsync("blank('/settings')");
        await page.WaitForTimeoutAsync(50);
        Assert.Equal(1, await UpAsync(page));
        await page.EvaluateAsync("draw('/settings')");
        Assert.Equal(0, await UpAsync(page));
        await page.CloseAsync();
    }

    [BrowserFact]
    public async Task TheOldPageRefreshing_DoesNotEndIt()
    {
        var page = await OpenAsync();
        await page.EvaluateAsync("go('/settings')");
        await WaitUpAsync(page);
        await page.EvaluateAsync("document.querySelector('.content').appendChild(document.createElement('p'))");
        await page.WaitForTimeoutAsync(50);
        Assert.Equal(1, await UpAsync(page));
        await page.CloseAsync();
    }

    [BrowserFact]
    public async Task ASecondClick_AndARedirect_WaitForTheLastPage()
    {
        var page = await OpenAsync();
        await page.EvaluateAsync("go('/settings')");
        await WaitUpAsync(page);
        await page.EvaluateAsync("go('/alerts'); history.replaceState(null, '', '/monitoring')");
        await WaitUpAsync(page);
        await page.EvaluateAsync("draw('/monitoring')");
        Assert.Equal(0, await UpAsync(page));
        await page.CloseAsync();
    }

    [BrowserFact]
    public async Task TheFirstPageArriving_AfterASecondClick_KeepsItForTheSecond()
    {
        var page = await OpenAsync();
        await page.EvaluateAsync("go('/settings')");
        await WaitUpAsync(page);
        await page.EvaluateAsync("go('/alerts')");
        await page.EvaluateAsync("draw('/settings')");
        await WaitUpAsync(page);
        await page.WaitForTimeoutAsync(400);
        Assert.Equal(1, await UpAsync(page));
        await page.EvaluateAsync("draw('/alerts')");
        Assert.Equal(0, await UpAsync(page));
        await page.CloseAsync();
    }

    [BrowserTheory]
    [InlineData("document.querySelector('.app-container').remove()")]   // sign-in: a page with another layout
    [InlineData("document.getElementById('components-reconnect-modal').className = 'components-reconnect-show'")]
    public async Task AnotherLayout_OrADroppedConnection_EndsIt(string change)
    {
        var page = await OpenAsync();
        await page.EvaluateAsync("go('/settings')");
        await WaitUpAsync(page);
        await page.EvaluateAsync(change);
        await page.WaitForFunctionAsync("window.up() === 0", null, new PageWaitForFunctionOptions { Timeout = 2000 });
        await page.CloseAsync();
    }

    [BrowserTheory]
    [InlineData("/sites/caf%C3%A9", "/sites/café")]
    [InlineData("/settings/", "/settings")]
    public async Task TheSamePage_SpelledDifferently_EndsIt(string address, string drawn)
    {
        var page = await OpenAsync();
        await page.EvaluateAsync($"go('{address}')");
        await WaitUpAsync(page);
        await page.EvaluateAsync($"draw('{drawn}')");
        Assert.Equal(0, await UpAsync(page));
        await page.CloseAsync();
    }

    [BrowserFact]
    public async Task GoingBack_ToThePageStillOnScreen_EndsIt()
    {
        var page = await OpenAsync();
        await page.EvaluateAsync("go('/settings')");
        await WaitUpAsync(page);
        await page.EvaluateAsync("history.back()");
        await page.WaitForFunctionAsync("window.up() === 0", null, new PageWaitForFunctionOptions { Timeout = 2000 });
        await page.WaitForTimeoutAsync(450);
        Assert.Equal(0, await UpAsync(page));
        await page.CloseAsync();
    }

    [BrowserFact]
    public async Task APageThatNeverDraws_IsUncoveredInTheEnd()
    {
        var page = await OpenAsync();
        await page.Clock.InstallAsync();
        await page.ReloadAsync();
        await page.EvaluateAsync("go('/settings')");
        await page.Clock.RunForAsync(1000);
        Assert.Equal(1, await UpAsync(page));
        await page.Clock.RunForAsync(30000);
        Assert.Equal(0, await UpAsync(page));
        await page.CloseAsync();
    }

    [BrowserTheory]
    [InlineData(1280)]
    [InlineData(400)]
    public async Task ItCoversTheContentArea_NotTheMenuOrTheTopBar(int width)
    {
        var page = await OpenAsync(width);
        await page.EvaluateAsync("go('/settings')");
        await WaitUpAsync(page);
        var ok = await page.EvaluateAsync<string>("""
            (() => {
              const o = document.querySelector('.page-load-overlay').getBoundingClientRect(), bar = document.querySelector('.top-bar').getBoundingClientRect();
              const side = document.querySelector('.sidebar').getBoundingClientRect(), hit = document.elementFromPoint(o.left + 5, o.top + 5);
              const bad = [];
              if (o.top < bar.bottom - 0.5) bad.push('top bar');
              if (side.left >= 0 && o.left < side.right - 0.5) bad.push('menu');
              if (o.right > innerWidth + 0.5 || o.bottom > innerHeight + 0.5 || o.height < 300) bad.push('size ' + o.width + 'x' + o.height);
              if (!hit.closest('.page-load-overlay')) bad.push('clicks reach the old page');
              return bad.join(', ');
            })()
            """);
        Assert.Equal("", ok);
        await page.CloseAsync();
    }
}
