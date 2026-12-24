using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;

namespace NetworkOptimizer.Web.BrowserTests;

/// <summary>
/// The "?" and gear tooltips (App.razor's page script): Blazor keeps the icon across a re-render and swaps only its
/// text, so a tooltip already built has to take the new text without a page reload. Tippy is a stand-in that holds
/// what the script gives it, so the test needs no CDN.
/// </summary>
[Collection(BrowserCollection.Name)]
public class IconTooltipRefreshTests
{
    private const string Origin = "http://icon-tooltip.test";
    private readonly BrowserFixture _fx;

    public IconTooltipRefreshTests(BrowserFixture fx) => _fx = fx;

    private const string TippyStub = """
        window.tippy = function (el, opts) {
          var popper = document.createElement('div');
          var tip = {
            reference: el, props: opts, popper: popper, state: { isVisible: false }, unmounted: 0,
            setContent: function (c) { tip.props = Object.assign({}, tip.props, { content: c }); popper.innerHTML = c; },
            show: function () { tip.state.isVisible = true; }, hide: function () { tip.state.isVisible = false; },
            unmount: function () { tip.unmounted++; tip.hide(); }, destroy: function () { delete el._tippy; }
          };
          popper.innerHTML = opts.content;
          el._tippy = tip;
          return tip;
        };
        window.tippy.setDefaultProps = function () {};
        window.tippy.hideAll = function () {};
        """;

    private const string Icons = """
        <span class="tooltip-wrapper"><span class="tooltip-icon" id="block">?</span><span class="tooltip-content"><strong>Settings Hint</strong><br><span id="text">Old text</span> <a href="#s">Configure</a></span></span>
        <span class="tooltip-icon" id="attr" data-tooltip="Old text">?</span>
        """;

    /// <summary>App.razor's inline script that builds the tooltips, with Razor's doubled @ undone.</summary>
    private string PageScript()
    {
        var razor = File.ReadAllText(Path.Combine(_fx.WebRoot, "..", "App.razor"));
        var script = Regex.Matches(razor, @"<script>(.*?)</script>", RegexOptions.Singleline)
            .Select(m => m.Groups[1].Value).Single(s => s.Contains("function initTooltips()"));
        return script.Replace("@@", "@");
    }

    private async Task<IPage> OpenAsync()
    {
        var page = await _fx.Browser!.NewPageAsync();
        var html = $"<!doctype html><html><body>{Icons}<script>{TippyStub}</script><script>{PageScript()}</script></body></html>";
        await page.RouteAsync($"{Origin}/**", route => route.Request.Url.EndsWith("/page.html")
            ? route.FulfillAsync(new RouteFulfillOptions { Body = html, ContentType = "text/html" })
            : route.FulfillAsync(new RouteFulfillOptions { Status = 404 }));
        await page.GotoAsync($"{Origin}/page.html");
        await page.WaitForFunctionAsync("document.getElementById('block')._tippy && document.getElementById('attr')._tippy");
        return page;
    }

    private static Task WaitForContentAsync(IPage page, string id, string text) =>
        page.WaitForFunctionAsync("([id, t]) => document.getElementById(id)._tippy.props.content.includes(t)",
            new object[] { id, text }, new PageWaitForFunctionOptions { Timeout = 3000 });

    [BrowserFact]
    public async Task ABlockTooltip_TakesItsNewText_WhenOnlyTheTextChanges()
    {
        var page = await OpenAsync();
        await page.EvaluateAsync("document.getElementById('text').firstChild.data = 'New text'");
        await WaitForContentAsync(page, "block", "New text");
        Assert.DoesNotContain("Old text", await page.EvaluateAsync<string>("document.getElementById('block')._tippy.props.content"));
        await page.CloseAsync();
    }

    [BrowserFact]
    public async Task AnAttributeTooltip_StillTakesItsNewText()
    {
        var page = await OpenAsync();
        await page.EvaluateAsync("document.getElementById('attr').dataset.tooltip = 'New <b>text</b>'");
        await WaitForContentAsync(page, "attr", "New &lt;b&gt;text&lt;/b&gt;");
        await page.CloseAsync();
    }

    [BrowserFact]
    public async Task AnOpenBlockTooltip_StaysOpen_AndItsLinkStillClosesIt()
    {
        var page = await OpenAsync();
        await page.EvaluateAsync("document.getElementById('block')._tippy.show(); document.getElementById('text').firstChild.data = 'New text'");
        await WaitForContentAsync(page, "block", "New text");
        Assert.True(await page.EvaluateAsync<bool>("document.getElementById('block')._tippy.state.isVisible"));
        await page.EvaluateAsync("document.getElementById('block')._tippy.popper.querySelector('a').click()");
        Assert.Equal(1, await page.EvaluateAsync<int>("document.getElementById('block')._tippy.unmounted"));
        await page.CloseAsync();
    }

    [BrowserFact]
    public async Task UnchangedText_IsNotSetAgain()
    {
        var page = await OpenAsync();
        await page.EvaluateAsync("""
            window.sets = 0;
            ['block', 'attr'].forEach(id => { const t = document.getElementById(id)._tippy, set = t.setContent; t.setContent = c => { window.sets++; set(c); }; });
            """);
        await page.WaitForTimeoutAsync(1300);
        Assert.Equal(0, await page.EvaluateAsync<int>("window.sets"));
        await page.CloseAsync();
    }
}
