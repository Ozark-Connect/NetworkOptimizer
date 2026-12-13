using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.Storage.Interfaces;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

/// <summary>
/// The background reconnect during a console restart or upgrade, for a direct UniFi OS console (the
/// gateway itself) and a UniFi OS Server behind a reverse proxy. A console counts every sign-in, successful
/// or not, toward its login attempt limit, so a reconnect that signs in on every 10 s try reaches it within
/// minutes. These pin that the outage costs at most one sign-in and that recovery still needs no user action.
/// The recovery tests at the end pin normal console recovery, which the restart handling leaves unchanged.
/// </summary>
public sealed class UniFiConnectionServiceConsoleRestartTests
{
    private const string SiteSlug = "test-site";

    // A UniFi OS console refused the sixth sign-in in a couple of minutes with 429.
    private const int ConsoleLoginLimit = 5;

    private static UniFiConnectionService NewService(FakeUniFiConsole console)
    {
        var settings = new UniFiConnectionSettings
        {
            ControllerUrl = console.Host,
            Username = "User1",
            Password = "encrypted",
            IsConfigured = true,
            RememberCredentials = true,
        };
        var repository = new Mock<IUniFiRepository>();
        repository.Setup(r => r.GetUniFiConnectionSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(settings);
        var credentials = new Mock<ICredentialProtectionService>();
        credentials.Setup(c => c.Decrypt(It.IsAny<string>())).Returns("pw");
        credentials.Setup(c => c.EncryptForSite(It.IsAny<string>(), It.IsAny<string>())).Returns("encrypted");

        var services = new ServiceCollection();
        services.AddSingleton(new SiteContextService(new HttpContextAccessor(),
            new SiteDatabasePaths(Path.Combine(Path.GetTempPath(), "unifi-restart-tests.db"))));
        services.AddScoped(_ => repository.Object);

        return new UniFiConnectionService(NullLogger<UniFiConnectionService>.Instance, NullLoggerFactory.Instance,
            services.BuildServiceProvider(), credentials.Object, SiteSlug);
    }

    private static async Task WaitForInitializedAsync(UniFiConnectionService service)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!service.IsInitialized && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        service.IsInitialized.Should().BeTrue();
    }

    private static int LoginPosts(FakeUniFiConsole console) =>
        console.Requests.Count(r => r == "POST /api/auth/login");

    private static UniFiConnectionConfig SavedConfig(FakeUniFiConsole console, string password) => new()
    {
        ControllerUrl = console.Host,
        Username = "User1",
        Password = password,
    };

    [Fact]
    public async Task ADirectConsoleServingItsWebPage_IsSignedInToOnce_AndConnectsWhenBack()
    {
        var (console, script) = ConsoleRestartScript.Start(ConsoleLoginLimit);
        await using var _ = console;
        script.State = ConsoleState.ApiWebPage;
        var service = NewService(console);
        try
        {
            await WaitForInitializedAsync(service);
            service.IsConnected.Should().BeFalse();

            // Two minutes of background tries while the Network application starts.
            for (var i = 0; i < 12; i++)
                await service.AutoReconnectTickAsync();
            script.State = ConsoleState.ApiBadGateway;
            for (var i = 0; i < 3; i++)
                await service.AutoReconnectTickAsync();

            console.LoginAttempts.Should().Be(1, "the first sign-in is kept while the console says it is restarting");

            script.State = ConsoleState.Up;
            await service.AutoReconnectTickAsync();

            service.IsConnected.Should().BeTrue("the first try after the console is back connects, as before");
            console.LoginAttempts.Should().Be(1);
            console.LimitedLogins.Should().Be(0);
        }
        finally { service.DisposeOwned(); }
    }

    [Fact]
    public async Task AKeptSessionTheConsoleForgot_SignsInAgain_InTheSameTry()
    {
        var (console, script) = ConsoleRestartScript.Start(ConsoleLoginLimit);
        await using var _ = console;
        script.State = ConsoleState.ApiWebPage;
        var service = NewService(console);
        try
        {
            await WaitForInitializedAsync(service);
            console.LoginAttempts.Should().Be(1);

            // The console finished restarting and dropped every session.
            console.DropSessions();
            script.State = ConsoleState.Up;
            await service.AutoReconnectTickAsync();

            service.IsConnected.Should().BeTrue();
            console.LoginAttempts.Should().Be(2);
        }
        finally { service.DisposeOwned(); }
    }

    [Fact]
    public async Task AKeptSession_ChecksTheConsoleOnEachTry_SoTheConnectionAlertStillCountsTheOutage()
    {
        var (console, script) = ConsoleRestartScript.Start(ConsoleLoginLimit);
        await using var _ = console;
        script.State = ConsoleState.ApiWebPage;
        var service = NewService(console);
        try
        {
            await WaitForInitializedAsync(service);
            console.LoginAttempts.Should().Be(1);

            script.State = ConsoleState.ProxyDown;
            var rootChecks = console.Requests.Count(r => r == "GET /");
            for (var i = 0; i < 3; i++)
                await service.AutoReconnectTickAsync();

            console.Requests.Count(r => r == "GET /").Should().Be(rootChecks + 3,
                "each try reports the console's state as the sign-in it replaces did");
            console.LoginAttempts.Should().Be(1);
        }
        finally { service.DisposeOwned(); }
    }

    [Fact]
    public async Task AKeptSession_DetectsTheApiPathAgain_WhenItWasChosenWhileTheConsoleRestarted()
    {
        var (console, script) = ConsoleRestartScript.Start(ConsoleLoginLimit);
        await using var _ = console;
        // The Network application is down (502) and the console answers other paths with its web page,
        // so the standalone probe looks like it succeeded.
        console.Respond = request => request.Path.StartsWith("/api/s/", StringComparison.Ordinal)
            ? FakeUniFiConsole.WebPage()
            : script.Respond(request);
        script.State = ConsoleState.ApiBadGateway;
        var service = NewService(console);
        try
        {
            await WaitForInitializedAsync(service);
            service.IsConnected.Should().BeFalse();

            script.State = ConsoleState.Up;
            await service.AutoReconnectTickAsync();

            service.IsConnected.Should().BeTrue("the kept session finds the UniFi OS path once the API answers");
            console.LoginAttempts.Should().Be(1);
        }
        finally { service.DisposeOwned(); }
    }

    [Fact]
    public async Task AProxiedConsoleRestart_SignsInOnce_AndConnectsWhenBack()
    {
        var (console, script) = ConsoleRestartScript.Start(ConsoleLoginLimit);
        await using var _ = console;
        script.State = ConsoleState.ProxyDown;
        var service = NewService(console);
        try
        {
            await WaitForInitializedAsync(service);
            for (var i = 0; i < 5; i++)
                await service.AutoReconnectTickAsync();

            LoginPosts(console).Should().Be(0, "the proxy answered 502 for the login page, so no sign-in is sent");

            // The proxy reaches the console again; its Network application is still starting.
            script.State = ConsoleState.ApiWebPage;
            for (var i = 0; i < 6; i++)
                await service.AutoReconnectTickAsync();
            script.State = ConsoleState.Up;
            await service.AutoReconnectTickAsync();

            service.IsConnected.Should().BeTrue();
            LoginPosts(console).Should().Be(1);
            console.LimitedLogins.Should().Be(0);
        }
        finally { service.DisposeOwned(); }
    }

    [Fact]
    public async Task AConnectedConsoleBehindAProxy_IsMarkedDownWhenItsProxyAnswers502_AndRecoversOnItsOwn()
    {
        var (console, script) = ConsoleRestartScript.Start(ConsoleLoginLimit);
        await using var _ = console;
        var service = NewService(console);
        try
        {
            await WaitForInitializedAsync(service);
            service.IsConnected.Should().BeTrue();
            var client = service.Client!;

            script.State = ConsoleState.ProxyDown;
            (await client.GetSettingsRawAsync()).Should().BeNull();

            service.IsConnected.Should().BeFalse("the connection service still sees the outage");

            script.State = ConsoleState.Up;
            await service.AutoReconnectTickAsync();

            service.IsConnected.Should().BeTrue();
            console.LimitedLogins.Should().Be(0);
        }
        finally { service.DisposeOwned(); }
    }

    // Recovery paths below: normal console recovery, which the restart handling must leave unchanged.

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task NewCredentialsSaved_SignInAtOnce_ThroughAHold(HttpStatusCode hold)
    {
        await using var console = new FakeUniFiConsole(hold);
        var service = NewService(console);
        try
        {
            await WaitForInitializedAsync(service);
            (await service.ReconnectAsync()).Should().BeFalse();
            var before = console.LoginAttempts;
            before.Should().Be(1, "the hold kept the reconnect from signing in");

            console.LoginStatus = HttpStatusCode.OK;
            (await service.ConnectAsync(SavedConfig(console, "new-pw"))).Should().BeTrue();

            console.LoginAttempts.Should().Be(before + 1);
            service.IsConnected.Should().BeTrue();
        }
        finally { service.DisposeOwned(); }
    }

    [Fact]
    public async Task APasswordChangedOnTheConsole_IsRejected_AndRecoversWhenTheNewOneIsSaved()
    {
        var (console, _) = ConsoleRestartScript.Start();
        await using var __ = console;
        var service = NewService(console);
        try
        {
            await WaitForInitializedAsync(service);
            var client = service.Client!;

            console.DropSessions();
            console.LoginStatus = HttpStatusCode.Unauthorized;
            (await client.GetSettingsRawAsync()).Should().BeNull();
            client.PasswordRejected.Should().BeTrue();

            console.LoginStatus = HttpStatusCode.OK;
            (await service.ConnectAsync(SavedConfig(console, "new-pw"))).Should().BeTrue();
            service.IsConnected.Should().BeTrue();
        }
        finally { service.DisposeOwned(); }
    }

    [Fact]
    public async Task ASessionExpiry_SignsInOnce_AndStaysConnected()
    {
        var (console, _) = ConsoleRestartScript.Start();
        await using var __ = console;
        var service = NewService(console);
        try
        {
            await WaitForInitializedAsync(service);
            var before = console.LoginAttempts;

            console.DropSessions();
            using var result = await service.Client!.GetSettingsRawAsync();

            result.Should().NotBeNull();
            console.LoginAttempts.Should().Be(before + 1);
            service.IsConnected.Should().BeTrue();
        }
        finally { service.DisposeOwned(); }
    }

    [Theory]
    [InlineData(ConsoleState.ApiServiceUnavailable)]
    [InlineData(ConsoleState.ApiBadGateway)]
    [InlineData(ConsoleState.ProxyDown)]
    public async Task AfterAnOutage_TheConsoleIsConnected_WithNoUserAction(ConsoleState outage)
    {
        var (console, script) = ConsoleRestartScript.Start();
        await using var _ = console;
        var service = NewService(console);
        try
        {
            await WaitForInitializedAsync(service);
            var client = service.Client!;

            script.State = outage;
            (await client.GetSettingsRawAsync()).Should().BeNull();
            await service.AutoReconnectTickAsync();

            script.State = ConsoleState.Up;
            await service.AutoReconnectTickAsync();
            using var after = await service.Client!.GetSettingsRawAsync();

            service.IsConnected.Should().BeTrue();
            after.Should().NotBeNull();
        }
        finally { service.DisposeOwned(); }
    }
}
