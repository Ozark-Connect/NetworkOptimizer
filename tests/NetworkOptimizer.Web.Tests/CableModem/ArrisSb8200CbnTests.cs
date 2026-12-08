using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Web.Services.CableModemProviders;
using Xunit;

namespace NetworkOptimizer.Web.Tests.CableModem;

/// <summary>
/// The SB8200v3 AC01 (CBN) firmware in <see cref="ArrisSb8200Cbn"/>. Fixtures and the sign-in flow
/// derive from a capture published by solentlabs/cable_modem_monitor (MIT); the encryption vectors
/// come from running that capture's own CryptoJS.
/// </summary>
public class ArrisSb8200CbnTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "CableModem", "Fixtures", name));

    private static XDocument Xml(int fun) => XDocument.Parse(Fixture($"arris-sb8200-cbn-fun{fun}.xml"));

    private static readonly CmPollContext Context = new() { Id = 1, Name = "CM1", Host = "192.0.2.10" };

    [Theory]
    [InlineData("1234567890", "admin", "SFM6U0I4MjAwdjM6ODBmZDM5ZjI3MzE3OGQ0MDc4MDFhMmU1MjQ3Y2YzYjE=")]
    [InlineData("1234567890", "p@ss w0rd!", "SFM6U0I4MjAwdjM6NTJjMTkyYjA2ZGQ2NGZlMzM4OTIwNWM5ZGJjZTg4OWI=")]
    [InlineData("987654321", "admin", "SFM6U0I4MjAwdjM6Y2MwMjU3NzY2ZDQxNzgwMDA3MzM2Njc2ODkxMjM1OWY=")]
    public void Encrypt_MatchesTheFirmwareScript(string sessionToken, string text, string expected) =>
        ArrisSb8200Cbn.Encrypt(text, sessionToken, "SB8200v3").Should().Be(expected);

    [Fact]
    public void Parse_ReadsEveryTableOfTheCapture()
    {
        var stats = ArrisSb8200Cbn.Parse(Xml(1), Xml(10), Xml(19), Xml(9), Xml(11), Xml(6), Context);

        stats.DeviceModel.Should().Be("ARRIS SB8200v3");
        stats.FirmwareVersion.Should().Be("AC01.02.003_072823_8200.03.07.735.CT");
        stats.UptimeSeconds.Should().Be(16 * 3600 + 32 * 60 + 45);
        stats.DocsisState!.State.Should().Be("Operational");

        stats.DownstreamChannels.Should().HaveCount(34);
        stats.DownstreamChannels.Should().OnlyContain(c => c.LockStatus == "Locked");
        var first = stats.DownstreamChannels[0];
        (first.ChannelId, first.Modulation, first.Frequency, first.Power, first.Snr, first.Correctables, first.Uncorrectables)
            .Should().Be((32, "QAM256", 489_000_000L, (double?)8.3, (double?)40, 0L, 0L));

        stats.DownstreamChannels.Where(c => c.Modulation == "OFDM")
            .Select(c => (c.ChannelId, c.Frequency, c.Power, c.Snr, c.Correctables, c.Uncorrectables))
            .Should().Equal(
                (193, 150_000_000L, (double?)11.5, (double?)43, 214_440_999L, 0L),
                (194, 900_000_000L, 8.0, 43, 253_970_970L, 0L));

        stats.UpstreamChannels.Select(c => (c.ChannelId, c.LockStatus, c.ChannelType, c.Modulation, c.Frequency, c.Power, c.SymbolRate))
            .Should().Equal(
                (18, "Locked", "SC-QAM", "QAM64", 22_800_000L, 34.0, 5_120_000L),
                (20, "Locked", "SC-QAM", "QAM64", 35_600_000L, 34.0, 5_120_000L),
                (19, "Locked", "SC-QAM", "QAM64", 29_200_000L, 34.0, 5_120_000L),
                (17, "Locked", "SC-QAM", "QAM64", 16_400_000L, 34.0, 5_120_000L));
    }

    [Fact]
    public void Parse_SkipsTheRowsTheStatusPageSkips()
    {
        var downstream = XDocument.Parse("""
            <downstream_table><downstream><freq>0</freq><pow>0</pow><snr>0</snr><mod>256QAM</mod><chid>0</chid><IsLocked>0</IsLocked></downstream>
            <downstream><freq>495000000</freq><pow>1.5</pow><snr>38</snr><mod>256QAM</mod><chid>5</chid><IsLocked>0</IsLocked></downstream></downstream_table>
            """);
        var ofdm = XDocument.Parse("""
            <downstreamOFDM_table><downstream><dsid>193</dsid><plcFrequency>0</plcFrequency><ofdmIsLocked>0</ofdmIsLocked><ofdmIsActive>0</ofdmIsActive></downstream></downstreamOFDM_table>
            """);
        var ofdma = XDocument.Parse("""
            <upstreamOFDMA_table><us_num>2</us_num>
            <upstream><usid>9</usid><centerFreq>30000000</centerFreq><repPower1_6>40.5</repPower1_6><ofdmaLocked>1</ofdmaLocked><Power>ON</Power><STATE>ENABLED</STATE></upstream>
            <upstream><usid>10</usid><centerFreq>60000000</centerFreq><repPower1_6>0</repPower1_6><ofdmaLocked>0</ofdmaLocked><Power>OFF</Power></upstream></upstreamOFDMA_table>
            """);

        var stats = ArrisSb8200Cbn.Parse(null, downstream, null, ofdm, null, ofdma, Context);

        stats.DeviceModel.Should().Be("ARRIS SB8200");
        stats.DownstreamChannels.Select(c => (c.ChannelId, c.LockStatus)).Should().Equal((5, "Not Locked"));
        var ofdmaChannel = stats.UpstreamChannels.Should().ContainSingle().Subject;
        (ofdmaChannel.ChannelId, ofdmaChannel.LockStatus, ofdmaChannel.Frequency, ofdmaChannel.Power)
            .Should().Be((9, "Locked", 30_000_000L, 40.5));
        ofdmaChannel.IsOfdma().Should().BeTrue();
    }

    /// <summary>
    /// A CBN modem: the login page sets <c>sessionToken</c>, and every getter or setter call must carry
    /// the current one as its <c>token</c> field and is answered with a new one. The sign-in is
    /// decrypted here independently of <see cref="ArrisSb8200Cbn.Encrypt"/>.
    /// </summary>
    private sealed class CbnModem
    {
        private const string Sid = "2801118720";
        private readonly object _gate = new();
        private int _generation;
        private bool _signedIn;

        public string Password { get; set; } = "secret";

        /// <summary>The sign-in reply for wrong credentials; Login.js treats any reply without "successful" as a refusal.</summary>
        public string RefusalReply { get; init; } = "";

        public List<string> Calls { get; } = new();

        private string Current => $"tok{_generation}";

        private HttpTestDevice.Reply Rotate(string body)
        {
            _generation++;
            return new(body, SetCookies: [$"sessionToken={Current}; path=/"]);
        }

        public HttpTestDevice.Reply Respond(HttpTestDevice.Request r)
        {
            lock (_gate)
            {
                if (r.Method == "GET" && r.Path == "/common_page/login.html")
                    return Rotate("<html>login</html>");
                if (r.Method != "POST" || r.Path is not ("/xml/getter.xml" or "/xml/setter.xml"))
                    return new("", 404);

                var token = r.Form.GetValueOrDefault("token");
                if (token != Current || r.Header("Cookie")?.Contains($"sessionToken={Current}") != true)
                    return new("", 403);

                var fun = r.Form.GetValueOrDefault("fun") ?? "";
                Calls.Add($"{(r.Path == "/xml/getter.xml" ? "get" : "set")}{fun}");

                if (r.Path == "/xml/setter.xml" && fun == "15")
                {
                    _signedIn = Decrypt(r.Form["Username"], token) == "admin" && Decrypt(r.Form["Password"], token) == Password;
                    return Rotate(_signedIn ? $"successful;SID={Sid}" : RefusalReply);
                }
                if (r.Path == "/xml/setter.xml" && fun == "16")
                {
                    _signedIn = false;
                    return Rotate("");
                }

                if (fun == "1" && !_signedIn)
                    return Rotate("<GlobalSettings><AccessLevel>1</AccessLevel><HwModel>SB8200v3</HwModel></GlobalSettings>");
                if (!_signedIn || r.Header("Cookie")?.Contains($"SID={Sid}") != true)
                    return new("", 403);
                return Rotate(Fixture($"arris-sb8200-cbn-fun{fun}.xml"));
            }
        }

        private static string Decrypt(string field, string token)
        {
            var envelope = Encoding.UTF8.GetString(Convert.FromBase64String(field));
            envelope.Should().StartWith("HS:SB8200v3:");
            var key = Encoding.UTF8.GetBytes(token);
            using var aes = Aes.Create();
            aes.Key = SHA256.HashData(key);
            var plain = aes.DecryptCbc(Convert.FromHexString(envelope["HS:SB8200v3:".Length..]), MD5.HashData(key));
            return Encoding.UTF8.GetString(plain);
        }
    }

    private static CmPollContext SignedInContext(HttpTestDevice device) =>
        Context with { Dialer = device, Username = "admin", Password = "secret" };

    private static ArrisSurfboardHttpProvider Provider() => new(NullLogger<ArrisSurfboardHttpProvider>.Instance);

    [Fact]
    public async Task CbnFirmware_SignsInReadsEveryTableAndLogsOut()
    {
        var modem = new CbnModem();
        await using var device = new HttpTestDevice(tls: true) { Respond = modem.Respond };

        var result = await Provider().PollAsync(SignedInContext(device));

        result.Success.Should().BeTrue(result.FailureReason);
        result.Stats!.DeviceModel.Should().Be("ARRIS SB8200v3");
        result.Stats.DownstreamChannels.Should().HaveCount(34);
        result.Stats.UpstreamChannels.Should().HaveCount(4);
        modem.Calls.Should().Equal("get1", "set15", "get1", "get19", "get9", "get10", "get11", "get6", "set16");

        var login = device.Requests.Single(r => r.Form.GetValueOrDefault("fun") == "15");
        login.Header("X-Requested-With").Should().Be("XMLHttpRequest");
        login.Header("Referer").Should().EndWith("/common_page/login.html");
    }

    [Fact]
    public async Task CbnFirmware_SecondPollStartsWithTheCbnSignIn()
    {
        var modem = new CbnModem();
        await using var device = new HttpTestDevice(tls: true) { Respond = modem.Respond };
        var provider = Provider();
        (await provider.PollAsync(SignedInContext(device))).Success.Should().BeTrue();
        device.Requests.Clear();

        var result = await provider.PollAsync(SignedInContext(device));

        result.Success.Should().BeTrue();
        device.Requests.First().Path.Should().Be("/common_page/login.html");
    }

    [Fact]
    public async Task CbnFirmware_WrongPasswordReadsNoTables()
    {
        var modem = new CbnModem { Password = "other" };
        await using var device = new HttpTestDevice(tls: true) { Respond = modem.Respond };

        var result = await Provider().PollAsync(SignedInContext(device));

        result.Success.Should().BeFalse();
        result.FailureReason.Should().Be(ArrisSurfboardHttpProvider.RefusedMessage);
        modem.Calls.Should().Equal("get1", "set15");
    }

    private static readonly DateTime Start = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    private static ArrisSurfboardHttpProvider Provider(TimeProvider time) =>
        new(NullLogger<ArrisSurfboardHttpProvider>.Instance, time);

    [Fact]
    public async Task CbnFirmware_RefusedSignIn_IsNotSentAgainDuringTheHold()
    {
        var modem = new CbnModem { Password = "other" };
        await using var device = new HttpTestDevice(tls: true) { Respond = modem.Respond };
        var time = new Firmware.FakeTimeProvider(Start);
        var provider = Provider(time);

        (await provider.PollAsync(SignedInContext(device))).FailureReason.Should().Be(ArrisSurfboardHttpProvider.RefusedMessage);
        var sent = device.Requests.Count;

        time.Advance(TimeSpan.FromMinutes(14));
        var held = await provider.PollAsync(SignedInContext(device));

        held.FailureReason.Should().Be(ArrisSurfboardHttpProvider.RefusedMessage);
        device.Requests.Should().HaveCount(sent);
        modem.Calls.Count(c => c == "set15").Should().Be(1);

        // After the hold, only the CBN style is tried: the firmware is known.
        time.Advance(TimeSpan.FromMinutes(2));
        device.Requests.Clear();
        (await provider.PollAsync(SignedInContext(device))).Success.Should().BeFalse();
        modem.Calls.Count(c => c == "set15").Should().Be(2);
        device.Requests.Should().NotContain(r => r.Path == "/cmconnectionstatus.html" || r.Path.StartsWith("/actionHandler"));
    }

    [Fact]
    public async Task CbnFirmware_OneRefusalOfCredentialsThatWorked_SignsInAgainOnTheNextPoll()
    {
        var modem = new CbnModem();
        await using var device = new HttpTestDevice(tls: true) { Respond = modem.Respond };
        var provider = Provider(new Firmware.FakeTimeProvider(Start));

        (await provider.PollAsync(SignedInContext(device))).Success.Should().BeTrue();
        modem.Password = "other";
        (await provider.PollAsync(SignedInContext(device))).FailureReason.Should().Be(ArrisSurfboardHttpProvider.RefusedMessage);
        modem.Password = "secret";

        (await provider.PollAsync(SignedInContext(device))).Success.Should().BeTrue();
        modem.Calls.Count(c => c == "set15").Should().Be(3);
    }

    [Fact]
    public async Task CbnFirmware_SecondRefusalInARowOfCredentialsThatWorked_Holds()
    {
        var modem = new CbnModem();
        await using var device = new HttpTestDevice(tls: true) { Respond = modem.Respond };
        var provider = Provider(new Firmware.FakeTimeProvider(Start));

        (await provider.PollAsync(SignedInContext(device))).Success.Should().BeTrue();
        modem.Password = "other";
        await provider.PollAsync(SignedInContext(device));
        await provider.PollAsync(SignedInContext(device));
        var sent = modem.Calls.Count(c => c == "set15");

        (await provider.PollAsync(SignedInContext(device))).FailureReason.Should().Be(ArrisSurfboardHttpProvider.RefusedMessage);
        modem.Calls.Count(c => c == "set15").Should().Be(sent);
    }

    [Fact]
    public async Task CbnFirmware_MaxAttemptReached_HoldsSixtyMinutes()
    {
        var modem = new CbnModem { Password = "other", RefusalReply = "MaxAttemptReached" };
        await using var device = new HttpTestDevice(tls: true) { Respond = modem.Respond };
        var time = new Firmware.FakeTimeProvider(Start);
        var provider = Provider(time);

        (await provider.PollAsync(SignedInContext(device))).FailureReason.Should().Be(ArrisSurfboardHttpProvider.LockedOutMessage);

        time.Advance(TimeSpan.FromMinutes(59));
        (await provider.PollAsync(SignedInContext(device))).FailureReason.Should().Be(ArrisSurfboardHttpProvider.LockedOutMessage);
        modem.Calls.Count(c => c == "set15").Should().Be(1);

        time.Advance(TimeSpan.FromMinutes(2));
        await provider.PollAsync(SignedInContext(device));
        modem.Calls.Count(c => c == "set15").Should().Be(2);
    }

    [Fact]
    public async Task CbnFirmware_ChangedPassword_BypassesTheHold()
    {
        var modem = new CbnModem { Password = "right" };
        await using var device = new HttpTestDevice(tls: true) { Respond = modem.Respond };
        var provider = Provider(new Firmware.FakeTimeProvider(Start));
        (await provider.PollAsync(SignedInContext(device))).Success.Should().BeFalse();

        var result = await provider.PollAsync(SignedInContext(device) with { Password = "right" });

        result.Success.Should().BeTrue(result.FailureReason);
        modem.Calls.Count(c => c == "set15").Should().Be(2);
    }

    [Fact]
    public async Task CbnFirmware_TestConnection_BypassesTheHold()
    {
        var modem = new CbnModem { Password = "other" };
        await using var device = new HttpTestDevice(tls: true) { Respond = modem.Respond };
        var provider = Provider(new Firmware.FakeTimeProvider(Start));
        (await provider.PollAsync(SignedInContext(device))).Success.Should().BeFalse();

        var (success, message) = await provider.TestConnectionAsync(SignedInContext(device));

        success.Should().BeFalse();
        message.Should().Be(ArrisSurfboardHttpProvider.RefusedMessage);
        modem.Calls.Count(c => c == "set15").Should().Be(2);
    }
}
