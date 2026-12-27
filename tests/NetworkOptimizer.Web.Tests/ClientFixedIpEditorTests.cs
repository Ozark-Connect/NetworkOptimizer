using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Moq;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Components.Shared;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Authorization;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>The fixed IP field tells a saved address from the current one it fills in as a suggestion.</summary>
public class ClientFixedIpEditorTests
{
    private const string Mac = "aa:bb:cc:dd:ee:ff";
    private readonly Mock<IClientSettingsService> _settings = new();

    private sealed class SignedIn : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity("test"))));
    }

    private async Task<InteractiveRenderer> OpenAsync(string? fixedIp, string currentIp = "192.0.2.24")
    {
        _settings.Setup(s => s.GetFixedIpAsync(Mac)).ReturnsAsync(fixedIp);
        _settings.Setup(s => s.SetFixedIpAsync(Mac, It.IsAny<string?>())).ReturnsAsync((string _, string? ip) => string.IsNullOrEmpty(ip) ? null : ip);
        var site = new SiteContextService(new HttpContextAccessor(), new SiteDatabasePaths(Path.Combine(Path.GetTempPath(), "fixedip.db")));
        site.OverrideSite("main");
        var services = new ServiceCollection().AddLogging().AddSingleton(site).AddSingleton(_settings.Object)
            .AddSingleton<IJSRuntime, NullJsRuntime>().AddSingleton<AuthenticationStateProvider, SignedIn>().AddCascadingAuthenticationState()
            .AddAuthorizationCore(o => o.AddPolicy(Policies.SiteAdmin, p => p.RequireAuthenticatedUser())).BuildServiceProvider();
        var page = new InteractiveRenderer(services);
        await page.RenderAsync<ClientFixedIpEditor>(new() { ["Mac"] = Mac, ["CurrentIp"] = currentIp });
        await page.RaiseAsync("onclick", new MouseEventArgs(), "aria-label", "Set fixed IP in UniFi Network");
        return page;
    }

    [Fact]
    public async Task NoFixedIp_OpensOnTheCurrentIp_AsASuggestion()
    {
        await using var page = await OpenAsync(null);
        var html = await page.HtmlAsync();

        html.Should().Contain("value=\"192.0.2.24\"").And.Contain("is-suggestion").And.Contain("is-unset");
        html.Should().Contain("data-tooltip=\"No fixed IP\"").And.Contain(AppIcon.Paths("unlock"));
    }

    [Fact]
    public async Task AFixedIp_OpensLocked()
    {
        await using var page = await OpenAsync("192.0.2.50");
        var html = await page.HtmlAsync();

        html.Should().Contain("value=\"192.0.2.50\"").And.NotContain("is-suggestion").And.NotContain("is-unset");
        html.Should().Contain("data-tooltip=\"Fixed IP\"").And.Contain(AppIcon.Paths("lock"));
    }

    [Fact]
    public async Task AFixedIpEqualToTheCurrentIp_IsStillLocked()
    {
        await using var page = await OpenAsync("192.0.2.24");

        (await page.HtmlAsync()).Should().Contain("data-tooltip=\"Fixed IP\"").And.NotContain("is-suggestion");
    }

    [Fact]
    public async Task ChangingTheSuggestion_MakesItTheUsersValue_AndStaysUnlockedUntilSaved()
    {
        await using var page = await OpenAsync(null);

        await page.RaiseAsync("oninput", new ChangeEventArgs { Value = "192.0.2.60" });

        (await page.HtmlAsync()).Should().NotContain("is-suggestion").And.Contain("is-unset").And.Contain("data-tooltip=\"No fixed IP\"");
    }

    [Fact]
    public async Task SavingTheSuggestion_ReservesIt_AndTheFieldOpensLockedNextTime()
    {
        await using var page = await OpenAsync(null);

        await page.RaiseAsync("onclick", new MouseEventArgs(), "aria-label", "Save");
        _settings.Verify(s => s.SetFixedIpAsync(Mac, "192.0.2.24"), Times.Once);
        _settings.Setup(s => s.GetFixedIpAsync(Mac)).ReturnsAsync("192.0.2.24");
        await page.RaiseAsync("onclick", new MouseEventArgs(), "aria-label", "Set fixed IP in UniFi Network");

        (await page.HtmlAsync()).Should().Contain("data-tooltip=\"Fixed IP\"").And.NotContain("is-suggestion");
    }

    [Fact]
    public async Task Cancel_SavesNothing()
    {
        await using var page = await OpenAsync(null);

        await page.RaiseAsync("onclick", new MouseEventArgs(), "aria-label", "Cancel");

        _settings.Verify(s => s.SetFixedIpAsync(It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
        (await page.HtmlAsync()).Should().NotContain("<input");
    }
}