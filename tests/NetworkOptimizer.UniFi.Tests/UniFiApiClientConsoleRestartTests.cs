using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace NetworkOptimizer.UniFi.Tests;

/// <summary>
/// A console restarting or upgrading answers 502/503/504 or its web page. A sign-in cannot fix that, and the
/// console counts every sign-in, successful or not, toward its login attempt limit. These replay the shapes
/// seen during console upgrades and pin that the client signs in only when the session is gone, once.
/// </summary>
public sealed class UniFiApiClientConsoleRestartTests
{
    // A UniFi OS console refused the sixth sign-in in a few seconds with 429.
    private const int ConsoleLoginLimit = 5;

    private static UniFiApiClient NewClient(FakeUniFiConsole console) =>
        new(NullLogger<UniFiApiClient>.Instance, console.Host, "User1", "pw");

    private static int LoginPosts(FakeUniFiConsole console) =>
        console.Requests.Count(r => r == "POST /api/auth/login");

    private static async Task<UniFiApiClient> SignedInClientAsync(FakeUniFiConsole console)
    {
        var client = NewClient(console);
        (await client.LoginAsync()).Should().BeTrue();
        console.LoginAttempts.Should().Be(1);
        return client;
    }

    private static Task<System.Text.Json.JsonDocument?[]> ConcurrentReadsAsync(UniFiApiClient client, int count) =>
        Task.WhenAll(Enumerable.Range(0, count).Select(_ => client.GetSettingsRawAsync()));

    [Fact]
    public async Task ADirectConsoleRestart_SignsInNoMoreThanOnce_AndNeverHitsTheLimit()
    {
        var (console, script) = ConsoleRestartScript.Start(ConsoleLoginLimit);
        await using var _ = console;
        console.LoginDelay = TimeSpan.FromMilliseconds(200);
        using var client = await SignedInClientAsync(console);

        // The Network application stops: a burst of 503s.
        script.State = ConsoleState.ApiServiceUnavailable;
        for (var i = 0; i < 4; i++)
            (await client.GetSettingsRawAsync()).Should().BeNull();

        // Then 502s on several calls at once, as the dashboard, monitoring, and a rollout poll together.
        script.State = ConsoleState.ApiBadGateway;
        (await ConcurrentReadsAsync(client, 6)).Should().AllSatisfy(r => r.Should().BeNull());
        (await ConcurrentReadsAsync(client, 6)).Should().AllSatisfy(r => r.Should().BeNull());

        console.LoginAttempts.Should().Be(1, "no sign-in happens while the console answers 502/503/504");

        // The console restarted, so its sessions are gone; then the app comes back.
        console.DropSessions();
        script.State = ConsoleState.Up;
        var results = await ConcurrentReadsAsync(client, 6);

        results.Should().AllSatisfy(r => r.Should().NotBeNull());
        console.LoginAttempts.Should().Be(2, "one sign-in for the lost session, shared by every caller");
        console.LimitedLogins.Should().Be(0);
        foreach (var r in results) r?.Dispose();
    }

    [Fact]
    public async Task ANetworkAppRestart_KeepsTheSession_AndSignsInNever()
    {
        var (console, script) = ConsoleRestartScript.Start(ConsoleLoginLimit);
        await using var _ = console;
        using var client = await SignedInClientAsync(console);

        script.State = ConsoleState.ApiBadGateway;
        (await ConcurrentReadsAsync(client, 4)).Should().AllSatisfy(r => r.Should().BeNull());

        script.State = ConsoleState.Up;
        using var back = await client.GetSettingsRawAsync();

        back.Should().NotBeNull("the call works again the moment the app answers");
        console.LoginAttempts.Should().Be(1);
    }

    [Fact]
    public async Task A502OnADirectConsole_ReportsItReachable_AndKeepsItConnected()
    {
        // The console's own front answers while its Network application restarts: as a successful sign-in did,
        // the probe reports the console reachable, so the connection service keeps it connected.
        var (console, script) = ConsoleRestartScript.Start();
        await using var _ = console;
        using var client = await SignedInClientAsync(console);
        var probes = new List<bool>();
        client.AuthProbeCompleted += (ok, _) => probes.Add(ok);

        script.State = ConsoleState.ApiBadGateway;
        (await client.GetSettingsRawAsync()).Should().BeNull();

        probes.Should().Equal(true);
        client.LastLoginUnreachable.Should().BeFalse();
    }

    [Fact]
    public async Task AProxiedConsoleRestart_ReportsItUnreachable_WithoutASignIn()
    {
        // A UniFi OS Server behind a reverse proxy: every path answers the proxy's 502. The connection service
        // must still see the outage (it marks the console down on an unreachable probe), with no sign-in.
        var (console, script) = ConsoleRestartScript.Start(ConsoleLoginLimit);
        await using var _ = console;
        using var client = await SignedInClientAsync(console);
        var probes = new List<(bool Ok, string? Error)>();
        client.AuthProbeCompleted += (ok, error) => probes.Add((ok, error));

        script.State = ConsoleState.ProxyDown;
        (await ConcurrentReadsAsync(client, 5)).Should().AllSatisfy(r => r.Should().BeNull());

        probes.Should().ContainSingle().Which.Ok.Should().BeFalse();
        client.LastLoginUnreachable.Should().BeTrue();
        LoginPosts(console).Should().Be(1, "only the first sign-in, before the outage");
    }

    [Fact]
    public async Task ASignInAgainstADownProxy_IsNotPosted()
    {
        var (console, script) = ConsoleRestartScript.Start();
        await using var _ = console;
        script.State = ConsoleState.ProxyDown;
        using var client = NewClient(console);

        (await client.LoginAsync()).Should().BeFalse();

        LoginPosts(console).Should().Be(0, "the login page answered 502, so the console is not there to sign in to");
        client.LastLoginUnreachable.Should().BeTrue();
        client.PasswordRejected.Should().BeFalse();
        client.LastLoginError.Should().Contain("temporarily unavailable");
    }

    [Fact]
    public async Task ConcurrentSessionExpiries_SignInOnce()
    {
        var (console, _) = ConsoleRestartScript.Start(ConsoleLoginLimit);
        await using var __ = console;
        console.LoginDelay = TimeSpan.FromMilliseconds(200);
        using var client = await SignedInClientAsync(console);

        console.DropSessions();
        var results = await ConcurrentReadsAsync(client, 8);

        results.Should().AllSatisfy(r => r.Should().NotBeNull());
        console.LoginAttempts.Should().Be(2);
        foreach (var r in results) r?.Dispose();
    }

    [Fact]
    public async Task APermissionRefusedBackup_DoesNotSignIn()
    {
        var (console, _) = ConsoleRestartScript.Start();
        await using var __ = console;
        using var client = await SignedInClientAsync(console);

        (await client.TriggerConsoleBackupAsync()).Should().BeNull();

        console.LoginAttempts.Should().Be(1, "ACTION_FORBIDDEN is the account's role; a new session has the same role");
    }

    // Recovery paths below: normal console recovery, which the restart handling must leave unchanged.

    [Fact]
    public async Task ASessionExpiry_SignsInOnce_AndTheCallSucceeds()
    {
        var (console, _) = ConsoleRestartScript.Start();
        await using var __ = console;
        using var client = await SignedInClientAsync(console);

        console.DropSessions();
        using var result = await client.GetSettingsRawAsync();

        result.Should().NotBeNull();
        console.LoginAttempts.Should().Be(2);
    }

    [Fact]
    public async Task APasswordChangedOnTheConsole_IsRecognizedAsRejected_AndHeld()
    {
        var (console, _) = ConsoleRestartScript.Start();
        await using var __ = console;
        using var client = await SignedInClientAsync(console);

        console.DropSessions();
        console.LoginStatus = HttpStatusCode.Unauthorized;
        (await client.GetSettingsRawAsync()).Should().BeNull();
        (await client.GetSettingsRawAsync()).Should().BeNull();

        client.PasswordRejected.Should().BeTrue();
        console.LoginAttempts.Should().Be(2, "a rejected password waits RejectedPasswordRetryInterval");
    }

    [Theory]
    [InlineData(ConsoleState.ApiServiceUnavailable)]
    [InlineData(ConsoleState.ApiBadGateway)]
    [InlineData(ConsoleState.ApiWebPage)]
    public async Task AfterAnOutage_TheNextCallWorks_WithNoUserAction(ConsoleState outage)
    {
        var (console, script) = ConsoleRestartScript.Start();
        await using var _ = console;
        using var client = await SignedInClientAsync(console);

        script.State = outage;
        try { using var during = await client.GetSettingsRawAsync(); }
        catch (System.Text.Json.JsonException) { /* the web page is not JSON, as on a real console */ }

        script.State = ConsoleState.Up;
        using var after = await client.GetSettingsRawAsync();

        after.Should().NotBeNull();
    }
}
