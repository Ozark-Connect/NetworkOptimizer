using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.Monitoring.Models;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.CableModemProviders;
using Xunit;

namespace NetworkOptimizer.Web.Tests.CableModem;

/// <summary>
/// The shared HNAP core against known vectors and real captures, and the parts of the Motorola and
/// ARRIS providers built on it (fixtures: MB8611, S33, S33v2, S33v3 web UI captures).
/// </summary>
public class HnapProviderTests
{
    private static JsonDocument Fixture(string name) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "CableModem", "Fixtures", name)));

    private static readonly CmPollContext Context = new() { Id = 1, Name = "Cable Modem", Host = "192.0.2.10" };

    private static Hnap.Digest Digest(string name) => name == "md5" ? Hnap.Digest.Md5 : Hnap.Digest.Sha256;

    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    [Theory]
    [InlineData("md5", "2CA4EB7C7A278C4FFE493701E9FD4C3C", "3268B15626AD60D620AD58A7E8E0BAA7")]
    [InlineData("sha256",
        "61708DAF3E0EE9E33FCCA8DF3125FE6570BC3A8B8C1496EC4A4FBDD114A64804",
        "D1579B7D62B227E2473E7D14EA62534CEF96409D92E629752C264BC9FF371AD4")]
    public void DeriveKeys_MatchesKnownVectors(string digest, string privateKey, string loginPassword)
    {
        Hnap.DeriveKeys(Digest(digest), "pubkeyABC", "secret", "CHALLENGE123").Should().Be((privateKey, loginPassword));
    }

    [Theory]
    [InlineData("md5", "9B08C91BCC0BF1BFB22CDA8E045B1C21 1700000000000")]
    [InlineData("sha256", "58C17EB0C2A46A2E5ACB29746123F48D879BE2B77066F9BC0AB2477F073C8FB6 1700000000000")]
    public void Auth_SignsTimestampAndQuotedSoapAction(string digestName, string expected)
    {
        var digest = Digest(digestName);
        var privateKey = Hnap.DeriveKeys(digest, "pubkeyABC", "secret", "CHALLENGE123").PrivateKey;
        Hnap.Auth(digest, "GetMultipleHNAPs", privateKey, 1_700_000_000_000).Should().Be(expected);
    }

    [Fact]
    public void Auth_WrapsTheTimestampAtTwoTrillion()
    {
        Hnap.Auth(Hnap.Digest.Md5, "Login", "key", 2_000_000_000_123).Should().EndWith(" 123");
    }

    [Fact]
    public void Payloads_SerializeInTheFieldOrderTheWebUiSends()
    {
        JsonSerializer.Serialize(Hnap.LoginPayload("request", "admin", "")).Should().Be(
            """{"Login":{"Action":"request","Username":"admin","LoginPassword":"","Captcha":"","PrivateLogin":"LoginPassword"}}""");
        JsonSerializer.Serialize(Hnap.MultiplePayload(["A", "B"])).Should().Be("""{"GetMultipleHNAPs":{"A":"","B":""}}""");
    }

    [Fact]
    public void IsMultipleOk_AcceptsTheUnwrappedFormOnlyWhenAllowed()
    {
        using var unwrapped = Fixture("arris-s33-hnap-device-status-unwrapped.json");
        using var wrapped = Fixture("arris-s33-hnap-channels.json");

        Hnap.IsMultipleOk(unwrapped, ["GetArrisDeviceStatus"]).Should().BeFalse();
        Hnap.IsMultipleOk(unwrapped, ["GetArrisDeviceStatus"], allowUnwrapped: true).Should().BeTrue();
        Hnap.IsMultipleOk(unwrapped, ["GetArrisDeviceStatus", "Other"], allowUnwrapped: true).Should().BeFalse();
        Hnap.IsMultipleOk(wrapped, ["GetCustomerStatusDownstreamChannelInfo", "GetCustomerStatusUpstreamChannelInfo"]).Should().BeTrue();
    }

    [Fact]
    public void Field_ReadsWrappedAndUnwrappedReplies()
    {
        using var unwrapped = Fixture("arris-s33v3-hnap-device-status-unwrapped.json");
        Hnap.Field(unwrapped, "GetArrisDeviceStatus", "StatusSoftwareModelName").Should().Be("S33v3");
        Hnap.Field(unwrapped, "GetArrisDeviceStatus", "Missing").Should().BeNull();
        Hnap.Field(null, "GetArrisDeviceStatus", "StatusSoftwareModelName").Should().BeNull();
    }

    [Theory]
    [InlineData("arris-s33-hnap-channels.json", 32, 740_000_000L, 4)]
    [InlineData("arris-s33v2-hnap-channels.json", 26, 567_000_000L, 5)]
    [InlineData("arris-s33v3-hnap-channels.json", 33, 525_000_000L, 6)]
    [InlineData("arris-sb8200-hnap-channels.json", 33, 237_000_000L, 4)]
    public void ParseHnap_ReadsRealS33Tables(string fixture, int downstream, long firstFrequency, int upstream)
    {
        using var channels = Fixture(fixture);

        var stats = ArrisSurfboardHnapProvider.ParseHnap(null, channels, Context);

        stats.DownstreamChannels.Should().HaveCount(downstream);
        stats.DownstreamChannels[0].Frequency.Should().Be(firstFrequency);
        stats.UpstreamChannels.Should().HaveCount(upstream);
        stats.UpstreamChannels.Should().OnlyContain(c => c.Frequency > 0 && c.SymbolRate > 0);
    }

    [Fact]
    public void ParseHnap_ReadsTheRealSb8200HnapCapture()
    {
        using var device = Fixture("arris-sb8200-hnap-device-status.json");
        using var channels = Fixture("arris-sb8200-hnap-channels.json");

        var stats = ArrisSurfboardHnapProvider.ParseHnap(device, channels, Context);

        stats.DeviceModel.Should().Be("ARRIS SB8200");
        stats.DownstreamChannels[0].Should().BeEquivalentTo(new
        {
            ChannelId = 21,
            LockStatus = "Locked",
            Modulation = "QAM256",
            Frequency = 237_000_000L,
            Power = 9.0,
            Snr = 41.0,
            Correctables = 12359L,
            Uncorrectables = 59750L,
        });
        stats.DownstreamChannels[^1].Should().BeEquivalentTo(new { ChannelId = 159, Modulation = "OFDM PLC", Frequency = 300_000_000L });
        stats.UpstreamChannels[^1].Should().BeEquivalentTo(new
        {
            ChannelId = 4,
            ChannelType = "SC-QAM",
            Frequency = 17_600_000L,
            Power = 28.3,
            SymbolRate = 6_400_000L,
        });
    }

    [Fact]
    public void ArrisLog_Sb8200HnapFirmware_ReadsTheSplitFieldLog()
    {
        using var log = Fixture("arris-sb8200-hnap-log.json");
        var list = Hnap.Field(log, "GetCustomerStatusLog", "CustomerStatusLogList");
        // The capture's modem clock read 14:24:57 on 18 May; read here as UTC.
        var capturedAt = new DateTime(2026, 5, 18, 14, 25, 0, DateTimeKind.Utc);

        var events = ArrisSurfboardHnapProvider.ParseCustomerStatusLog(list, capturedAt, TimeZoneInfo.Utc);

        events.Should().HaveCount(100).And.OnlyContain(e => e.Time != null);
        events[0].Time.Should().Be(new DateTime(2026, 5, 18, 13, 58, 0, DateTimeKind.Utc));
        events[0].Text.Should().Be("Started Unicast Maintenance Ranging - No Response received - T3 time-out");
        events[^1].Time.Should().Be(new DateTime(2026, 5, 18, 14, 22, 27, DateTimeKind.Utc));
        events[^1].Level.Should().Be("Warning");
        events.Select(e => e.Time).Should().BeInAscendingOrder();
    }

    [Fact]
    public void Motorola_ParseResponse_ReadsTheRealMb8611Capture()
    {
        using var status = Fixture("motorola-mb8611-hnap-status.json");

        var stats = MotorolaHnapProvider.ParseResponse(status, Context);

        stats.DownstreamChannels.Should().NotBeEmpty();
        stats.DownstreamChannels[0].Should().BeEquivalentTo(new
        {
            ChannelId = 20,
            LockStatus = "Locked",
            Modulation = "QAM256",
            Frequency = 543_000_000L,
            Power = 1.4,
            Snr = 45.1,
        });
        stats.UpstreamChannels.Should().NotBeEmpty();
        MotorolaHnapProvider.CountChannels(status, "GetMotoStatusDownstreamChannelInfo", "MotoConnDownstreamChannel")
            .Should().Be(stats.DownstreamChannels.Count);
    }

    [Fact]
    public void Motorola_ParseResponse_ReadsTheModelFromTheRealMb8611SoftwareReply()
    {
        using var software = Fixture("motorola-mb8611-hnap-software.json");

        MotorolaHnapProvider.ParseResponse(software, Context).DeviceModel.Should().Be("Motorola MB8611");
    }

    [Theory]
    [InlineData("8611-19.2.18", "Prod_19.2_d31", "Motorola MB8611")]
    [InlineData("8600-19.3.15", "8600-19.3.15", "Motorola MB8600")]
    [InlineData(null, "8611-19.2.18", "Motorola MB8611")]
    [InlineData(null, "Prod_19.2_d31", "Motorola (Prod_19.2_d31)")]
    [InlineData("7621-5.7.1.5", "7621-5.7.1.5", "Motorola (7621)")]
    [InlineData(null, null, null)]
    [InlineData("8611-19.2.18", null, "Motorola MB8611")]
    public void Motorola_DeviceModel_PrefersTheVersionThatNamesTheModel(string? sfVer, string? customerVer, string? expected)
    {
        MotorolaHnapProvider.DeviceModel(sfVer, customerVer).Should().Be(expected);
    }

    [Theory]
    [InlineData(0, true, "https://192.0.2.10")]
    [InlineData(80, true, "https://192.0.2.10")]
    [InlineData(8443, true, "https://192.0.2.10:8443")]
    [InlineData(0, false, "http://192.0.2.10")]
    [InlineData(443, false, "http://192.0.2.10")]
    [InlineData(8080, false, "http://192.0.2.10:8080")]
    public void Motorola_BuildBaseUrl_KeepsTheSchemeDefaultPort(int port, bool https, string expected)
    {
        MotorolaHnapProvider.BuildBaseUrl(Context with { Port = port }, https).Should().Be(expected);
    }

    [Fact]
    public void ArrisLog_SplitFieldFirmware_ReadsDayMonthOldestFirstInTheSiteZone()
    {
        using var log = Fixture("arris-s33-hnap-log.json");
        var list = Hnap.Field(log, "GetCustomerStatusLog", "CustomerStatusLogList");
        // The capture was taken at 17:27 UTC; its newest entry reads 13:27:40 on the modem (US Eastern).
        var capturedAt = new DateTime(2026, 5, 7, 17, 28, 0, DateTimeKind.Utc);

        var events = ArrisSurfboardHnapProvider.ParseCustomerStatusLog(list, capturedAt, NewYork);

        events.Should().HaveCount(100);
        events[0].Time.Should().Be(new DateTime(2026, 5, 7, 2, 56, 4, DateTimeKind.Utc));
        events[^1].Time.Should().Be(new DateTime(2026, 5, 7, 17, 27, 40, DateTimeKind.Utc));
        events[^1].Level.Should().Be("Critical");
        events.Select(e => e.Raw).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void ArrisLog_CombinedFieldFirmware_ReadsMonthDayAndReversesNewestFirst()
    {
        using var log = Fixture("arris-s33v3-hnap-log.json");
        var list = Hnap.Field(log, "GetCustomerStatusLog", "CustomerStatusLogList");
        var capturedAt = new DateTime(2026, 8, 29, 18, 31, 38, DateTimeKind.Utc);

        var events = ArrisSurfboardHnapProvider.ParseCustomerStatusLog(list, capturedAt, NewYork);

        events.Should().HaveCount(100);
        events[^1].Time.Should().Be(new DateTime(2026, 8, 29, 14, 30, 59, DateTimeKind.Utc));
        events[^1].Level.Should().Be("Notice");
        events.Where(e => e.Time != null).Select(e => e.Time).Should().BeInAscendingOrder();
        // The pre-sync 12/31/1969 stamps after each reboot are shown but never timed.
        events.Where(e => e.Time == null).Should().HaveCount(8).And.OnlyContain(e => e.Raw.Contains("12/31/1969"));
        var t3 = events.Last(e => e.Text == "No Ranging Response received - T3 time-out");
        t3.Kind.Should().Be(CmEventKinds.T3Timeout);
        t3.Level.Should().Be("Critical");
        t3.Raw.Should().Contain("CM-MAC=");
    }

    [Fact]
    public void ArrisLog_DatesThatFitNeitherOrder_StayUntimed()
    {
        const string list = "0^10:00:00^13/14/2026^3^first}-{0^11:00:00^1/2/2026^3^second";

        var events = ArrisSurfboardHnapProvider.ParseCustomerStatusLog(list, DateTime.UtcNow, null);

        events.Select(e => e.Text).Should().Equal("first", "second");
        events.Should().OnlyContain(e => e.Time == null);
    }

    [Fact]
    public void ArrisLog_ADayAbove12OverrulesTheLayoutDefault()
    {
        const string list = "0^10:00:00^5/20/2026^3^entry";

        var events = ArrisSurfboardHnapProvider.ParseCustomerStatusLog(list, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc), null);

        events.Single().Time.Should().Be(new DateTime(2026, 5, 20, 10, 0, 0, DateTimeKind.Utc));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    public void ArrisLog_EmptyOrUnreadable_IsEmpty(string? list)
    {
        ArrisSurfboardHnapProvider.ParseCustomerStatusLog(list, DateTime.UtcNow, null).Should().BeEmpty();
    }

    [Fact]
    public async Task ArrisPoll_ReadsTheEventLogTheFirmwareServes()
    {
        await using var device = new HnapTestDevice { Digests = ["sha256"] };
        device.Actions["GetArrisDeviceStatus"] = """{"StatusSoftwareModelName":"S33","GetArrisDeviceStatusResult":"OK"}""";
        device.Actions["GetCustomerStatusDownstreamChannelInfo"] = """{"CustomerConnDownstreamChannel":"1^Locked^256QAM^37^189000000^ 2.9^40.9^0^0^","GetCustomerStatusDownstreamChannelInfoResult":"OK"}""";
        device.Actions["GetCustomerStatusUpstreamChannelInfo"] = """{"CustomerConnUpstreamChannel":"1^Locked^SC-QAM^2^6400000^24000000^34.5^","GetCustomerStatusUpstreamChannelInfoResult":"OK"}""";
        device.Actions["GetCustomerStatusLog"] = """{"CustomerStatusLogList":"0^01/02/2026 03:04:05^^Critical^No Ranging Response received - T3 time-out;CM-MAC=00:11:22:33:44:55;","GetCustomerStatusLogResult":"OK"}""";
        var zones = new Mock<ISiteTimeZones>();
        var provider = new ArrisSurfboardHnapProvider(NullLogger<ArrisSurfboardHnapProvider>.Instance, zones.Object);

        var result = await provider.PollAsync(Context with { Dialer = device, Username = "admin", Password = "secret" });

        result.Success.Should().BeTrue(result.FailureReason);
        result.Stats!.Events.Should().ContainSingle().Which.Kind.Should().Be(CmEventKinds.T3Timeout);
        result.Stats.Events[0].Time.Should().Be(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        zones.Verify(z => z.Cached(""), Times.Once);
    }
}
