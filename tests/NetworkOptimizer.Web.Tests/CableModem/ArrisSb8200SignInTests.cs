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

    private static readonly string PhpStatusPage =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "CableModem", "Fixtures", "arris-sb8200-php-connection.html"));
    private static readonly string PhpEmptyStatusPage =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "CableModem", "Fixtures", "arris-sb8200-php-connection-empty.html"));

    /// <summary>
    /// The PHP firmware: PUT JSON login, <c>X-CSRF-Token</c> plus PHPSESSID, a status page whose
    /// tables fill only on its <c>more=1</c> POST, and a PUT logout. A wrong password answers 409.
    /// </summary>
    private static HttpTestDevice.Reply PhpFirmware(HttpTestDevice.Request r)
    {
        const string session = "PHPSESSID=0123abcd";
        var signedIn = r.Header("Cookie")?.Contains(session) == true;
        switch (r.Method, r.Path)
        {
            case ("PUT", "/actionHandler/ajaxSet_login.php"):
                return r.Body == """{"username":"admin","password":"secret","ipAddress":"192.0.2.10"}"""
                    ? new("", SetCookies: [$"{session}; path=/; secure; HttpOnly"], Headers: new Dictionary<string, string> { ["X-CSRF-Token"] = Token })
                    : new("Invalid Login Credentials!", 409);
            case ("PUT", "/actionHandler/ajaxSet_logout.php"):
                return new("");
            case (_, "/cmconnectionstatus.php") when signedIn && Query(r) == $"ct_{Token}":
                return r.Method == "POST" && r.Form.GetValueOrDefault("more") == "1" ? new(PhpStatusPage) : new(PhpEmptyStatusPage);
            case (_, "/cmconnectionstatus.php"):
                return new("", 401);
            default:
                return new("", 404);
        }
    }

    [Fact]
    public async Task PhpFirmware_SignsInPostsForTheTablesAndLogsOut()
    {
        await using var device = new HttpTestDevice(tls: true) { Respond = PhpFirmware };

        var result = await Provider().PollAsync(Context(device));

        result.Success.Should().BeTrue();
        result.Stats!.DownstreamChannels.Should().HaveCount(21);
        result.Stats.UpstreamChannels.Should().HaveCount(4);
        device.Requests.Select(r => $"{r.Method} {r.Target}").Should().Equal(
            "GET /cmconnectionstatus.html",
            $"GET /cmconnectionstatus.html?login_{Credentials}",
            $"GET /cmconnectionstatus.html?{Credentials}",
            "PUT /actionHandler/ajaxSet_login.php",
            $"GET /cmconnectionstatus.php?ct_{Token}",
            $"POST /cmconnectionstatus.php?ct_{Token}",
            "PUT /actionHandler/ajaxSet_logout.php");

        var login = device.Requests.Single(r => r.Path == "/actionHandler/ajaxSet_login.php");
        login.Header("X-Requested-With").Should().Be("XMLHttpRequest");
        login.Header("Content-Type").Should().StartWith("application/json");
        device.Requests.Single(r => r.Method == "POST").Form.Should().Contain("submit", "Please wait for a few seconds...");
        device.Requests.Single(r => r.Path == "/actionHandler/ajaxSet_logout.php").Body.Should().Be("""{"DoLogOut":1}""");
    }

    [Fact]
    public async Task PhpFirmware_SecondPollSignsInTheWayThatWorked()
    {
        await using var device = new HttpTestDevice(tls: true) { Respond = PhpFirmware };
        var provider = Provider();
        (await provider.PollAsync(Context(device))).Success.Should().BeTrue();
        device.Requests.Clear();

        var result = await provider.PollAsync(Context(device));

        result.Success.Should().BeTrue();
        device.Requests.First().Path.Should().Be("/actionHandler/ajaxSet_login.php");
        device.Requests.Should().NotContain(r => r.Path == "/logout.html");
    }

    [Fact]
    public async Task PhpFirmware_WrongPasswordFailsWithoutReadingTheStatusPage()
    {
        await using var device = new HttpTestDevice(tls: true) { Respond = PhpFirmware };

        var result = await Provider().PollAsync(Context(device) with { Password = "wrong" });

        result.Success.Should().BeFalse();
        result.FailureReason.Should().Be(ArrisSurfboardHttpProvider.RefusedMessage);
        device.Requests.Should().NotContain(r => r.Path == "/cmconnectionstatus.php" || r.Path == "/actionHandler/ajaxSet_logout.php");
        // The 409 identifies the PHP firmware: no CBN sign-in follows.
        device.Requests.Should().NotContain(r => r.Path == "/common_page/login.html" || r.Path.StartsWith("/xml/"));
    }

    [Fact]
    public async Task RememberedStyle_A503SendsNoOtherStyle_AndTheThirdMissForgetsIt()
    {
        var failing = false;
        await using var device = new HttpTestDevice(tls: true)
        {
            Respond = r => failing ? new("", 503) : UrlTokenFirmware(r),
        };
        var provider = Provider();
        (await provider.PollAsync(Context(device))).Success.Should().BeTrue();
        failing = true;

        for (var miss = 1; miss <= ArrisSurfboardHttpProvider.RememberedStyleMaxMisses; miss++)
        {
            device.Requests.Clear();
            (await provider.PollAsync(Context(device))).Success.Should().BeFalse();
            device.Requests.Where(IsStatus).Select(Query).Should().Equal($"login_{Credentials}");
            device.Requests.Should().NotContain(r => r.Path.StartsWith("/actionHandler") || r.Path == "/common_page/login.html");
        }

        // The modem now runs the cookie firmware: the forgotten style lets the next poll detect it.
        device.Respond = CredentialCookieFirmware;
        device.Requests.Clear();
        var result = await provider.PollAsync(Context(device));

        result.Success.Should().BeTrue(result.FailureReason);
        device.Requests.Where(IsStatus).Select(Query).Should().Equal("", $"login_{Credentials}", Credentials, "");
    }

    [Fact]
    public async Task PhpFirmware_TestConnectionSignsInAndLogsOutOnce()
    {
        await using var device = new HttpTestDevice(tls: true) { Respond = PhpFirmware };

        var (success, message) = await Provider().TestConnectionAsync(Context(device));

        success.Should().BeTrue(message);
        device.Requests.Count(r => r.Path == "/actionHandler/ajaxSet_logout.php").Should().Be(1);
        device.Requests.Should().NotContain(r => r.Path == "/logout.html");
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
