using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.CableModemProviders;
using Xunit;

namespace NetworkOptimizer.Web.Tests.CableModem;

/// <summary>
/// The Motorola MB7621 HTML web UI, against pages reduced from a real MB7621 capture
/// (firmware 7621-5.7.1.5) and a loopback modem that signs in like it.
/// </summary>
public class MotorolaHttpProviderTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "CableModem", "Fixtures", name));

    private static readonly CmPollContext Context = new() { Id = 1, Name = "Cable Modem", Host = "192.0.2.10" };

    [Fact]
    public void ParseConnection_ReadsTheRealMb7621Tables()
    {
        var stats = MotorolaHttpProvider.ParseConnection(Fixture("motorola-mb7621-connection.html"), Context);

        stats.DownstreamChannels.Should().HaveCount(24);
        stats.DownstreamChannels[0].Should().BeEquivalentTo(new
        {
            ChannelId = 29, LockStatus = "Locked", Modulation = "QAM256", Frequency = 759_000_000L,
            Power = -1.9, Snr = 41.6, Correctables = 13L, Uncorrectables = 0L,
        });
        stats.UpstreamChannels.Should().HaveCount(4, "the four unused Not Locked slots at 0 MHz are dropped");
        stats.UpstreamChannels[0].Should().BeEquivalentTo(new
        {
            ChannelId = 1, LockStatus = "Locked", ChannelType = "ATDMA", Frequency = 17_600_000L, Power = 36.2, SymbolRate = 5_120_000L,
        });
        stats.UptimeSeconds.Should().Be(9 * 86400L + 19 * 3600 + 29 * 60 + 48);
        stats.DocsisState!.State.Should().Be("Operational");
    }

    [Fact]
    public void ParseSoftware_NamesTheModelFromTheSoftwareVersion()
    {
        MotorolaHttpProvider.ParseSoftware(Fixture("motorola-mb7621-swinfo.html"))
            .Should().Be(("Motorola MB7621", "7621-5.7.1.5"));
        MotorolaHttpProvider.ParseSoftware("<table><tr><td>Software Version</td><td>X1.2</td></tr></table>")
            .Should().Be(("Motorola", "X1.2"));
    }

    [Fact]
    public void ParseEventLog_ReadsTheRealLogInTheSiteZone()
    {
        var chicago = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");
        var capturedAt = new DateTime(2026, 3, 26, 12, 0, 0, DateTimeKind.Utc);

        var events = MotorolaHttpProvider.ParseEventLog(Fixture("motorola-mb7621-eventlog.html"), capturedAt, chicago);

        events.Should().NotBeEmpty();
        var first = events.First(e => e.Time != null);
        first.Level.Should().Be("Critical");
        first.Time.Should().Be(new DateTime(2026, 2, 23, 12, 35, 36, DateTimeKind.Utc));
        first.Level.Should().Be("Critical");
        first.Text.Should().Be("SYNC Timing Synchronization failure - Failed to acquire QAM/QPSK symbol timing");
        first.Raw.Should().StartWith("Mon Feb 23 06:35:36 2026 SYNC Timing").And.Contain("CM-MAC=");
        events.Where(e => e.Raw.StartsWith("Time Not Established")).Should().NotBeEmpty().And.OnlyContain(e => e.Time == null);
        // After the reboot the modem stamped two entries at 17:47, four hours behind the 21:45 entries
        // above them: the shared out-of-order rule keeps those table-only.
        events.Where(e => e.Time == null && !e.Raw.StartsWith("Time Not Established"))
            .Select(e => e.Raw[..24]).Should().Equal("Mon Mar 16 17:47:08 2026", "Mon Mar 16 17:47:09 2026");
        events.Last().Time.Should().Be(new DateTime(2026, 3, 24, 1, 32, 40, DateTimeKind.Utc));
        events.Last().Level.Should().Be("Error");
    }

    [Theory]
    [InlineData("motorola", "bW90b3JvbGE=")]
    [InlineData("p@ss w!rd", "cEBzcyUyMHclMjFyZA==")]
    [InlineData("", "")]
    public void EncodePassword_MatchesTheSignInPageScript(string password, string expected)
    {
        MotorolaHttpProvider.EncodePassword(password).Should().Be(expected);
        if (password.Length > 0)
            Encoding.ASCII.GetString(Convert.FromBase64String(expected)).Should().NotContain(" ");
    }

    [Fact]
    public void ReadEncodesPassword_FollowsTheSignInPageFlag()
    {
        MotorolaHttpProvider.ReadEncodesPassword(Fixture("motorola-mb7621-login.html")).Should().BeTrue();
        MotorolaHttpProvider.ReadEncodesPassword("<script>var isEncryptPswd = 0;</script>").Should().BeFalse();
        MotorolaHttpProvider.ReadEncodesPassword(null).Should().BeTrue();
    }

    [Fact]
    public void IsLoginPage_RecognizesTheRealSignInPage()
    {
        MotorolaHttpProvider.IsLoginPage(Fixture("motorola-mb7621-login.html")).Should().BeTrue();
        MotorolaHttpProvider.IsLoginPage(Fixture("motorola-mb7621-connection.html")).Should().BeFalse();
    }

    /// <summary>An MB7621: the session follows the client, any page asked for without one is the sign-in page.</summary>
    private sealed class Modem
    {
        public string Password { get; init; } = "motorola";

        /// <summary>Answer signed-out requests with a 302 to the sign-in page instead of serving it.</summary>
        public bool RedirectsSignedOut { get; init; }

        public bool SignedIn { get; private set; }

        public HttpTestDevice.Reply Answer(HttpTestDevice.Request request)
        {
            switch (request.Method, request.Path)
            {
                case ("GET", "/"):
                    return RedirectsSignedOut ? new("", 302, Location: "/login.asp") : new(Fixture("motorola-mb7621-login.html"));
                case ("GET", "/login.asp"):
                    return new(Fixture("motorola-mb7621-login.html"));
                case ("POST", "/goform/login"):
                    SignedIn = request.Form.GetValueOrDefault("loginUsername") == "admin"
                        && request.Form.GetValueOrDefault("loginPassword") == MotorolaHttpProvider.EncodePassword(Password);
                    return new("", 302, Location: "/login.asp");
                case ("GET", "/logout.asp"):
                    SignedIn = false;
                    return new("<html>logged out</html>");
                case ("GET", "/MotoConnection.asp"):
                    return Page("motorola-mb7621-connection.html");
                case ("GET", "/MotoSwInfo.asp"):
                    return Page("motorola-mb7621-swinfo.html");
                case ("GET", "/MotoSnmpLog.asp"):
                    return Page("motorola-mb7621-eventlog.html");
                default:
                    return new("", 404);
            }
        }

        private HttpTestDevice.Reply Page(string fixture) =>
            SignedIn ? new(Fixture(fixture))
            : RedirectsSignedOut ? new("", 302, Location: "/login.asp")
            : new(Fixture("motorola-mb7621-login.html"));
    }

    private static MotorolaHttpProvider Provider() =>
        new(NullLogger<MotorolaHttpProvider>.Instance, Mock.Of<ISiteTimeZones>());

    [Fact]
    public async Task Poll_SignsInReadsAndSignsOut_ReadingTheSoftwarePageOnce()
    {
        var modem = new Modem();
        await using var device = new HttpTestDevice { Respond = modem.Answer };
        var provider = Provider();
        var context = Context with { Dialer = device, Port = 80, Username = "admin", Password = "motorola" };

        var first = await provider.PollAsync(context);
        var second = await provider.PollAsync(context);

        first.Success.Should().BeTrue(first.FailureReason);
        second.Success.Should().BeTrue(second.FailureReason);
        first.Stats!.DeviceModel.Should().Be("Motorola MB7621");
        first.Stats.FirmwareVersion.Should().Be("7621-5.7.1.5");
        first.Stats.DownstreamChannels.Should().HaveCount(24);
        first.Stats.Events.Should().NotBeEmpty();
        second.Stats!.DeviceModel.Should().Be("Motorola MB7621");
        modem.SignedIn.Should().BeFalse();
        device.Requests.Select(r => $"{r.Method} {r.Path}").Should().Equal(
            "GET /", "POST /goform/login", "GET /MotoConnection.asp", "GET /MotoSwInfo.asp", "GET /MotoSnmpLog.asp", "GET /logout.asp",
            "POST /goform/login", "GET /MotoConnection.asp", "GET /MotoSnmpLog.asp", "GET /logout.asp");
    }

    [Fact]
    public async Task Poll_WrongPassword_FailsWithTheSignInMessageAndSignsOut()
    {
        var modem = new Modem { Password = "other" };
        await using var device = new HttpTestDevice { Respond = modem.Answer };

        var result = await Provider().PollAsync(Context with { Dialer = device, Port = 80, Username = "admin", Password = "motorola" });

        result.Success.Should().BeFalse();
        result.FailureReason.Should().Be("The Motorola modem rejected the sign-in. Check the username and password.");
        device.Requests.Select(r => $"{r.Method} {r.Path}").Should().Equal(
            "GET /", "POST /goform/login", "GET /MotoConnection.asp", "GET /logout.asp");
    }

    [Theory]
    [InlineData("motorola", true)]
    [InlineData("other", false)]
    public async Task Poll_ModemThatRedirectsSignedOutRequests_ReadsTheSignInPageAndReportsARejection(string modemPassword, bool succeeds)
    {
        var modem = new Modem { Password = modemPassword, RedirectsSignedOut = true };
        await using var device = new HttpTestDevice { Respond = modem.Answer };

        var result = await Provider().PollAsync(Context with { Dialer = device, Port = 80, Username = "admin", Password = "motorola" });

        result.Success.Should().Be(succeeds, result.FailureReason);
        if (!succeeds)
            result.FailureReason.Should().Be("The Motorola modem rejected the sign-in. Check the username and password.");
        device.Requests.Select(r => $"{r.Method} {r.Path}").Take(3).Should().Equal("GET /", "GET /login.asp", "POST /goform/login");
    }

    [Fact]
    public async Task Poll_BlankUsername_SignsInAsAdmin()
    {
        var modem = new Modem();
        await using var device = new HttpTestDevice { Respond = modem.Answer };

        var result = await Provider().PollAsync(Context with { Dialer = device, Port = 80, Username = "", Password = "motorola" });

        result.Success.Should().BeTrue(result.FailureReason);
    }

    [Fact]
    public async Task TestConnection_ReportsTheModelAndChannels()
    {
        var modem = new Modem();
        await using var device = new HttpTestDevice { Respond = modem.Answer };

        var (ok, message) = await Provider().TestConnectionAsync(Context with { Dialer = device, Port = 80, Username = "admin", Password = "motorola" });

        ok.Should().BeTrue(message);
        message.Should().Be("Connected to Motorola MB7621 - 24 downstream, 4 upstream channels detected");
    }
}
