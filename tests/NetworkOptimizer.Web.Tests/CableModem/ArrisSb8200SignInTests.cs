using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Web.Services.CableModemProviders;
using Xunit;

namespace NetworkOptimizer.Web.Tests.CableModem;

/// <summary>
/// The SB8200 sign-in styles in <see cref="ArrisSurfboardHttpProvider"/>, each modeled on the login
/// script of a captured firmware (captures published by solentlabs/cable_modem_monitor, MIT).
/// </summary>
public class ArrisSb8200SignInTests
{
    private const string Token = "ddgFdG7bqJDDJIBXNfyMSPfDdgjG8PC";
    private const string LoginPage = "<html><body><form>Username: <input id=username> Password: <input id=password type=password></form></body></html>";
    private static readonly string Credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:secret"));
    private static readonly string StatusPage =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "CableModem", "Fixtures", "arris-sb8200-connection.html"));

    private static CmPollContext Context(HttpTestDevice device) => new()
    {
        Id = 1, Name = "CM1", Host = "192.0.2.10", Dialer = device, Username = "admin", Password = "secret",
    };

    private static ArrisSurfboardHttpProvider Provider() => new(NullLogger<ArrisSurfboardHttpProvider>.Instance);

    private static bool IsStatus(HttpTestDevice.Request r) => r.Path == "/cmconnectionstatus.html";

    private static string Query(HttpTestDevice.Request r) => r.Target.Contains('?') ? r.Target[(r.Target.IndexOf('?') + 1)..] : "";

    /// <summary>Firmware whose script sends <c>?login_{b64}</c> and then <c>?ct_{token}</c>.</summary>
    private static HttpTestDevice.Reply UrlTokenFirmware(HttpTestDevice.Request r)
    {
        if (!IsStatus(r))
            return new("", r.Path == "/logout.html" ? 200 : 404);
        var query = Query(r);
        if (query == $"login_{Credentials}" && r.Header("Authorization") == $"Basic {Credentials}")
            return new(Token);
        return query == $"ct_{Token}" ? new(StatusPage) : new(LoginPage);
    }

    /// <summary>Firmware whose script sends <c>?{b64}</c> and then the <c>credential</c> cookie.</summary>
    private static HttpTestDevice.Reply CredentialCookieFirmware(HttpTestDevice.Request r)
    {
        if (!IsStatus(r))
            return new("", r.Path == "/logout.html" ? 200 : 404);
        var query = Query(r);
        if (query == Credentials && r.Header("Authorization") == $"Basic {Credentials}")
            return new(Token);
        if (query.Length == 0 && r.Header("Cookie")?.Contains($"credential={Token}") == true)
            return new(StatusPage);
        return new(LoginPage);
    }

    [Fact]
    public async Task UrlTokenFirmware_SignsInAndReadsTheStatusPage()
    {
        await using var device = new HttpTestDevice(tls: true) { Respond = UrlTokenFirmware };

        var result = await Provider().PollAsync(Context(device));

        result.Success.Should().BeTrue();
        result.Stats!.DownstreamChannels.Should().HaveCount(34);
        device.Requests.Select(r => r.Target).Should().Equal(
            "/cmconnectionstatus.html",
            $"/cmconnectionstatus.html?login_{Credentials}",
            $"/cmconnectionstatus.html?ct_{Token}",
            "/logout.html");
    }

    [Fact]
    public async Task CredentialCookieFirmware_SendsTheTokenAsTheCredentialCookie()
    {
        await using var device = new HttpTestDevice(tls: true) { Respond = CredentialCookieFirmware };

        var result = await Provider().PollAsync(Context(device));

        result.Success.Should().BeTrue();
        result.Stats!.UpstreamChannels.Should().HaveCount(5);
        var status = device.Requests.Where(IsStatus).ToList();
        status.Select(Query).Should().Equal("", $"login_{Credentials}", Credentials, "");
        status[^1].Header("Cookie").Should().Contain($"credential={Token}");
    }

    [Fact]
    public async Task CredentialCookieFirmware_SecondPollStartsWithTheStyleThatWorked()
    {
        await using var device = new HttpTestDevice(tls: true) { Respond = CredentialCookieFirmware };
        var provider = Provider();
        (await provider.PollAsync(Context(device))).Success.Should().BeTrue();
        device.Requests.Clear();

        var result = await provider.PollAsync(Context(device));

        result.Success.Should().BeTrue();
        device.Requests.Where(IsStatus).Select(Query).Should().Equal(Credentials, "");
    }

    [Fact]
    public async Task FirmwareWithoutSignIn_ReadsThePlainPageAndSkipsLogout()
    {
        await using var device = new HttpTestDevice(tls: true)
        {
            Respond = r => IsStatus(r) ? new(StatusPage) : new("", 404),
        };

        var result = await Provider().PollAsync(Context(device));

        result.Success.Should().BeTrue();
        result.Stats!.DownstreamChannels.Should().HaveCount(34);
        device.Requests.Select(r => r.Target).Should().Equal("/cmconnectionstatus.html");
    }

    [Fact]
    public async Task WrongPassword_TriesEachStyleOnceAndFails()
    {
        await using var device = new HttpTestDevice(tls: true)
        {
            Respond = r => IsStatus(r) ? new(LoginPage) : new("", 404),
        };

        var result = await Provider().PollAsync(Context(device) with { Password = "wrong" });

        result.Success.Should().BeFalse();
        device.Requests.Where(IsStatus).Select(Query).Should().HaveCount(3);
    }

    [Fact]
    public async Task NoHttps_FallsThroughToTheSb6183Page()
    {
        // A plain-HTTP device fails the TLS handshake, so the SB8200 step stops after one attempt.
        var sb6183 = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "CableModem", "Fixtures", "arris-sb6183-connection.html"));
        await using var device = new HttpTestDevice
        {
            Respond = r => r.Path == "/RgConnect.asp" ? new(sb6183) : new("", 404),
        };

        var result = await Provider().PollAsync(Context(device));

        result.Success.Should().BeTrue();
        result.Stats!.DeviceModel.Should().Be("ARRIS SB6183");
        result.Stats.DownstreamChannels.Should().HaveCount(16);
    }
}
