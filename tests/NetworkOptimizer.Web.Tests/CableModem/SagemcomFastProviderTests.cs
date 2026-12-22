using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Monitoring.Models;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Web.Services.CableModemProviders;
using NetworkOptimizer.Web.Tests.Firmware;
using Xunit;

namespace NetworkOptimizer.Web.Tests.CableModem;

/// <summary>
/// The Sagemcom F@ST /cgi/json-req API, against an unmodified reply captured from a Cogeco F@ST 3896.
/// </summary>
public class SagemcomFastProviderTests
{
    private const string Password = "test-password";

    private static readonly string Captured = File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "CableModem", "Fixtures", "sagemcom-fast3896-cogeco.json"));

    private static CmPollContext Context(int port = 443) => new()
    {
        Id = 1,
        Name = "Cable Modem",
        Host = "192.0.2.10",
        Port = port,
        Password = Password,
    };

    private static CableModemStats ParseCaptured() =>
        SagemcomFastProvider.Parse(JsonDocument.Parse(Captured).RootElement, Context());

    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static SagemcomFastProvider Provider(TimeProvider? time = null) =>
        new(NullLogger<SagemcomFastProvider>.Instance, time ?? TimeProvider.System);

    [Fact]
    public void Parse_ReadsEveryChannelAndTheDeviceDetails()
    {
        var stats = ParseCaptured();

        stats.LockedDsChannels.Should().Be(26);
        stats.LockedUsChannels.Should().Be(4);
        stats.DeviceModel.Should().Be("Sagemcom F3896");
        stats.FirmwareVersion.Should().Be("sw18.83.15.16v-38");
        stats.UptimeSeconds.Should().Be(4_244_270);
        stats.DocsisState!.State.Should().Be("OPERATIONAL");
    }

    [Fact]
    public void Parse_ScQamDownstream()
    {
        ParseCaptured().DownstreamChannels.Single(c => c.ChannelId == 1).Should().BeEquivalentTo(new
        {
            Modulation = "QAM256",
            Frequency = 411_000_000L,
            Power = 1.2,
            Snr = 41.0,
            Correctables = 3306L,
            Uncorrectables = 147L,
        });
    }

    // The modem writes these rows' modulation as "16-QAM4K-QAM2K-QAM".
    [Fact]
    public void Parse_WideDownstreamChannelsAreOfdm()
    {
        var ofdm = ParseCaptured().DownstreamChannels.Where(c => c.IsOfdm()).ToList();

        ofdm.Select(c => c.ChannelId).Should().BeEquivalentTo([159, 160]);
        ofdm.Single(c => c.ChannelId == 159).Correctables.Should().Be(3_242_772_565);
    }

    [Fact]
    public void Parse_Upstream()
    {
        var channels = ParseCaptured().UpstreamChannels;

        channels.Single(c => c.ChannelId == 1).Should().BeEquivalentTo(new
        {
            ChannelType = "ATDMA",
            Frequency = 36_604_000L,
            Power = 39.3,
            SymbolRate = 5_120_000L,
        });
        channels.Single(c => c.IsOfdma()).Should().BeEquivalentTo(new
        {
            ChannelType = "OFDMA",
            Frequency = 60_487_500L,
            Power = 32.7,
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("41.500Mhz")]
    public void BandCenterHz_NotABand_IsZero(string? band) =>
        SagemcomFastProvider.BandCenterHz(band).Should().Be(0);

    /// <summary>Answers like the modem: checks every auth-key and refuses a wrong one.</summary>
    private static HttpTestDevice Modem(string password = Password)
    {
        const string nonce = "987654";
        return new HttpTestDevice(tls: true)
        {
            Respond = http =>
            {
                var request = ApiRequest(http);
                var method = Method(request);

                var expected = SagemcomFastProvider.AuthKey(
                    "admin", SagemcomFastProvider.Sha512Hex(password), method == "logIn" ? "" : nonce,
                    request.GetProperty("id").GetInt32(), request.GetProperty("cnonce").GetInt32());
                if (request.GetProperty("auth-key").GetString() != expected)
                    return new("""{"reply":{"error":{"code":16777223,"description":"XMO_AUTHENTICATION_ERR"},"actions":[]}}""");

                // The real modem's replies are not valid JSON at depth 0.
                if (method == "logIn")
                    request.GetProperty("actions")[0].GetProperty("parameters").GetProperty("session-options")
                        .GetProperty("capability-depth").GetInt32().Should().Be(2);

                return new(method switch
                {
                    "logIn" => """{"reply":{"error":{"description":"XMO_REQUEST_NO_ERR"},"actions":[{"id":0,"error":{"description":"XMO_NO_ERR"},"callbacks":[{"parameters":{"id":4321,"nonce":"987654"}}]}]}}""",
                    "getValue" when request.GetProperty("session-id").GetInt32() == 4321 => Captured,
                    _ => """{"reply":{"error":{"description":"XMO_REQUEST_NO_ERR"},"actions":[]}}""",
                });
            },
        };
    }

    private static JsonElement ApiRequest(HttpTestDevice.Request http) =>
        JsonDocument.Parse(http.Form["req"]).RootElement.GetProperty("request");

    private static string Method(JsonElement request) =>
        request.GetProperty("actions")[0].GetProperty("method").GetString()!;

    private static IEnumerable<string> Methods(HttpTestDevice device) =>
        device.Requests.Select(r => Method(ApiRequest(r)));

    // A fixed vector, computed apart from this code, so a change to the signing cannot pass by
    // agreeing with itself.
    [Fact]
    public void AuthKey_MatchesTheWebUi() =>
        SagemcomFastProvider.AuthKey("admin", SagemcomFastProvider.Sha512Hex(Password), "987654", 1, 12345)
            .Should().Be("ee43bb9807cc6da997b8bb2571be3870413ec34971c68e39e24804d06bf214f86c0dc89c762cb81617ac75685611bc756ee74712df3a7ce7f76a9183b58aef60");

    [Fact]
    public async Task Poll_SignsInReadsAndSignsOut()
    {
        await using var device = Modem();

        var result = await Provider().PollAsync(Context() with { Dialer = device });

        result.Success.Should().BeTrue(result.FailureReason);
        result.Stats!.DownstreamChannels.Should().HaveCount(26);
        Methods(device).Should().Equal("logIn", "getValue", "logOut");
    }

    [Fact]
    public async Task Poll_RefusedSignIn_IsHeldUntilTheCredentialsChange()
    {
        await using var device = Modem(password: "another-password");
        var provider = Provider();
        var context = Context() with { Dialer = device };

        var first = await provider.PollAsync(context);
        var held = await provider.PollAsync(context);

        first.FailureReason.Should().Contain("rejected the sign-in");
        held.FailureReason.Should().Be(first.FailureReason);
        Methods(device).Should().Equal("logIn");

        var corrected = await provider.PollAsync(context with { Password = "another-password" });
        corrected.Success.Should().BeTrue(corrected.FailureReason);
    }

    /// <summary>From now on, answers every sign-in with <paramref name="error"/>.</summary>
    private static void RefuseWith(HttpTestDevice device, string error) =>
        device.Respond = _ => new($$$"""{"reply":{"error":{"description":"{{{error}}}"},"actions":[]}}""");

    [Fact]
    public async Task Poll_RefusedSignIn_IsSentAgainAfterTheHold()
    {
        await using var device = Modem(password: "another-password");
        var time = new FakeTimeProvider(Start);
        var provider = Provider(time);
        var context = Context() with { Dialer = device };

        await provider.PollAsync(context);
        time.Advance(SagemcomFastProvider.RefusedSignInHold - TimeSpan.FromSeconds(1));
        await provider.PollAsync(context);
        Methods(device).Should().Equal("logIn");

        time.Advance(TimeSpan.FromSeconds(1));
        await provider.PollAsync(context);
        Methods(device).Should().Equal("logIn", "logIn");
    }

    [Fact]
    public async Task TestConnection_BypassesTheHold()
    {
        await using var device = Modem(password: "another-password");
        var provider = Provider();
        var context = Context() with { Dialer = device };

        await provider.PollAsync(context);
        (await provider.TestConnectionAsync(context)).Success.Should().BeFalse();

        Methods(device).Should().Equal("logIn", "logIn");
    }

    // A refusal can be passing, so credentials that worked get one more try before the hold.
    [Fact]
    public async Task Poll_RefusalOfCredentialsThatWorked_HoldsOnTheSecondInARow()
    {
        await using var device = Modem();
        var accepts = device.Respond;
        var provider = Provider();
        var context = Context() with { Dialer = device };

        // One refusal, then a good sign-in: the count starts over.
        (await provider.PollAsync(context)).Success.Should().BeTrue();
        RefuseWith(device, "XMO_AUTHENTICATION_ERR");
        (await provider.PollAsync(context)).FailureReason.Should().Contain("rejected the sign-in");
        device.Respond = accepts;
        (await provider.PollAsync(context)).Success.Should().BeTrue();

        RefuseWith(device, "XMO_AUTHENTICATION_ERR");
        device.Requests.Clear();
        await provider.PollAsync(context);
        await provider.PollAsync(context);
        await provider.PollAsync(context);

        Methods(device).Should().Equal("logIn", "logIn");
    }

    [Fact]
    public async Task Poll_Lockout_IsHeldAtOnceForCredentialsThatWorked()
    {
        await using var device = Modem();
        var provider = Provider();
        var context = Context() with { Dialer = device };

        (await provider.PollAsync(context)).Success.Should().BeTrue();
        RefuseWith(device, "XMO_LOGIN_RETRY_ERR");
        device.Requests.Clear();
        await provider.PollAsync(context);
        var held = await provider.PollAsync(context);

        held.FailureReason.Should().Contain("locked sign-in");
        Methods(device).Should().Equal("logIn");
    }

    // Only a refusal the modem states is held; anything else says nothing about the password.
    [Theory]
    [InlineData("XMO_REQUEST_NO_ERR")]
    [InlineData("XMO_INTERNAL_ERR")]
    [InlineData("XMO_MAX_SESSION_COUNT_ERR")]
    public async Task Poll_ErrorThatIsNotARefusal_IsRetriedOnTheNextPoll(string error)
    {
        await using var device = Modem();
        RefuseWith(device, error);
        var provider = Provider();
        var context = Context() with { Dialer = device };

        await provider.PollAsync(context);
        var second = await provider.PollAsync(context);

        second.FailureReason.Should().NotContain("password");
        Methods(device).Should().Equal("logIn", "logIn");
    }

    // Port 80 is the Settings default, and this modem only redirects there.
    [Fact]
    public async Task Poll_OnPort80_FollowsTheHttpsRedirectBeforeSigningIn()
    {
        await using var https = Modem();
        await using var http = new HttpTestDevice
        {
            Respond = _ => new("", 301, Location: "https://192.0.2.10" + SagemcomFastProvider.ApiPath),
        };

        var result = await Provider().PollAsync(Context(port: 80) with { Dialer = new PortDialer(new() { [80] = http, [443] = https }) });

        result.Success.Should().BeTrue(result.FailureReason);
        http.Requests.Should().ContainSingle().Which.Method.Should().Be("GET");
        Methods(https).Should().Equal("logIn", "getValue", "logOut");
    }
}
