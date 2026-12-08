using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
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
/// The Technicolor CGA provider against a loopback gateway. The authenticated scenarios pin the
/// exact requests the provider sends, so a refactor cannot change what a modem sees.
/// </summary>
public class TechnicolorCgaWireTests
{
    private const string Salt = "xv93kz3c3g8n";
    private const string SaltWebUi = "m5LevuF9k0WT";
    private const string Token = "tok123";

    private const string StaDocsis = """
        {"error":"ok","data":{
          "downstream":[{"channelid":"1","locked":"Locked","FFT":"256QAM","CentralFrequency":"602000000","power":"1.7","SNR":"37.0"}],
          "upstream":[{"channelidup":"1","locked":"Locked","ChannelType":"SC-QAM","FFT":"32QAM","CentralFrequency":"51000000","power":"43.3","SymbolRate":"5120000"}]
        }}
        """;

    private const string ModemDocsis = """
        {"error":"ok","message":"all values retrieved","data":{
          "DSTbl":[{"__id":"1","ChannelID":"1","Frequency":"442 MHz","PowerLevel":"5.6 dBmV","SNRLevel":"41.2 dB","Modulation":"256-QAM","Correcteds":"67","Uncorrectables":"0","LockStatus":"Locked","ChannelType":"SC-QAM"}],
          "USTbl":[{"__id":"1","ChannelID":"1","Frequency":"37.2 MHz","PowerLevel":"42.3 dBmV","ChannelType":"SC-QAM","SymbolRate":"5120000","Modulation":"32-qam","LockStatus":"Locked"}]
        }}
        """;

    /// <summary>A CGA gateway: which accounts its login accepts, and which firmware family it is.</summary>
    private sealed class Gateway
    {
        public string Password { get; init; } = "secret";
        public HashSet<string> Accounts { get; init; } = ["admin"];
        /// <summary>CGA4233 firmware: the CSRF token comes as an auth cookie, DOCSIS data under /api/v1/modem/.</summary>
        public bool ModemFamily { get; init; }
        public string? MenuRtConfUser1 { get; init; }
        public string? Technician { get; init; }
        public string? LogTbl { get; init; }
        public bool SessionValid { get; set; }

        /// <summary>Sign-ins for any account but admin answer 503, as a gateway that is busy or restarting.</summary>
        public bool LanLoginUnavailable { get; set; }

        public HttpTestDevice.Reply Answer(HttpTestDevice.Request request)
        {
            var authed = SessionValid && request.Header("X-CSRF-TOKEN") == Token;
            switch (request.Method, request.Path)
            {
                case ("POST", "/api/v1/session/login"):
                    var user = request.Form.GetValueOrDefault("username") ?? "";
                    if (LanLoginUnavailable && user != "admin")
                        return new("", 503);
                    if (!Accounts.Contains(user))
                        return new("""{"error":"error","message":"MSG_LOGIN_1","data":{"failedAttempts":1}}""");
                    if (request.Form.GetValueOrDefault("password") == "seeksalthash")
                        return new($$"""{"error":"ok","salt":"{{Salt}}","saltwebui":"{{SaltWebUi}}"}""");
                    if (request.Form.GetValueOrDefault("password") != Hash(Password))
                        return new("""{"error":"error","message":"MSG_LOGIN_1","data":{"failedAttempts":1}}""");
                    SessionValid = true;
                    return ModemFamily
                        ? new("""{"error":"ok","message":"MSG_LOGIN_1"}""", SetCookies: [$"auth={Token}; path=/"])
                        : new($$"""{"error":"ok","message":"MSG_LOGIN_1","token":"{{Token}}"}""");
                case ("GET", "/api/v1/session/menu"):
                    if (authed) return new("""{"error":"ok","message":"Menu OK","data":{}}""");
                    return MenuRtConfUser1 == null
                        ? new("""{"error":"error","message":"Unauthorized"}""", 401)
                        : new("{\"error\":\"warn\",\"message\":\"Menu Not Found\",\"data\":{\"login\":false,\"rtConf\":"
                              + "{\"DeviceMode\":\"Bridge\",\"User1\":\"" + MenuRtConfUser1 + "\",\"User2\":\"admin\"}}}");
                case ("GET", "/api/v1/system/ModelName"):
                    return authed
                        ? new("""{"error":"ok","data":{"ModelName":"CGA437AORB"}}""")
                        : new("""{"error":"error","message":"Unauthorized"}""", 401);
                case ("GET", "/api/v1/sta_docsis_status"):
                    if (ModemFamily) return new("", 404);
                    return authed ? new(StaDocsis) : new("""{"error":"error","message":"Unauthorized"}""", 401);
                case ("GET", "/api/v1/modem/exUSTbl,exDSTbl,USTbl,DSTbl,ErrTbl"):
                    return authed ? new(ModemDocsis) : new("""{"error":"error","message":"Unauthorized"}""", 401);
                case ("GET", "/api/v1/modem/LogTbl"):
                    if (LogTbl == null) return new("", 404);
                    return authed ? new(LogTbl) : new("""{"error":"error","message":"Unauthorized access!"}""", 401);
                case ("GET", "/api/v1/technician"):
                    return Technician == null ? new("", 404) : new(Technician);
                default:
                    return new("", 404);
            }
        }
    }

    internal static string Hash(string password)
    {
        var first = Convert.ToHexStringLower(Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes(Salt), 1000, HashAlgorithmName.SHA256, 16));
        return Convert.ToHexStringLower(Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(first), Encoding.UTF8.GetBytes(SaltWebUi), 1000, HashAlgorithmName.SHA256, 16));
    }

    private static readonly TimeZoneInfo Brussels = TimeZoneInfo.FindSystemTimeZoneById("Europe/Brussels");

    private static string Technician() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "CableModem", "Fixtures", "technicolor-cga437aorb-technician.json"));

    private static TechnicolorCgaProvider Provider(TimeZoneInfo? siteZone = null)
    {
        var zones = new Mock<ISiteTimeZones>();
        zones.Setup(z => z.Cached(It.IsAny<string>())).Returns(siteZone);
        return new(NullLogger<TechnicolorCgaProvider>.Instance, zones.Object);
    }

    private static CmPollContext Context(HttpTestDevice device, string? username = null, string? password = "secret", string? path = null) => new()
    {
        Id = 1,
        SiteSlug = "default",
        Name = "Cable Modem",
        Host = "192.0.2.10",
        Port = 80,
        Dialer = device,
        Username = username,
        Password = password,
        StatusPagePath = path,
    };

    private static async Task<HttpTestDevice> Device(Gateway gateway)
    {
        var device = new HttpTestDevice();
        device.Respond = gateway.Answer;
        await Task.CompletedTask;
        return device;
    }

    /// <summary>One line per request: method, target, and every header and field a gateway checks.</summary>
    private static string[] Wire(HttpTestDevice device) => device.Requests.Select(r =>
    {
        var target = Regex.Replace(r.Target, @"_=\d+", "_=TS");
        var form = r.Form.Count == 0 ? "" : " form[" + string.Join(",", r.Form.Select(kv =>
            $"{kv.Key}={(kv.Key == "password" && kv.Value.Length == 32 ? "HASH" : kv.Value)}")) + "]";
        return $"{r.Method} {target}{form} csrf={r.Header("X-CSRF-TOKEN") ?? "-"} cookie={r.Header("Cookie") ?? "-"} " +
               $"xrw={r.Header("X-Requested-With") ?? "-"} ref={r.Header("Referer") ?? "-"} ua={(r.Header("User-Agent")?.StartsWith("Mozilla/5.0") == true ? "browser" : "-")}";
    }).ToArray();

    [Fact]
    public async Task Poll_StaFamily_LogsInOnceAndReusesTheSession()
    {
        var gateway = new Gateway();
        await using var device = await Device(gateway);
        var provider = Provider();

        var first = await provider.PollAsync(Context(device));
        var second = await provider.PollAsync(Context(device));

        first.Success.Should().BeTrue(first.FailureReason);
        second.Success.Should().BeTrue(second.FailureReason);
        first.Stats!.DeviceModel.Should().Be("Technicolor CGA437AORB");
        first.Stats.DownstreamChannels.Should().ContainSingle();
        Wire(device).Should().Equal(
            "POST /api/v1/session/login form[username=admin,password=seeksalthash,logout=true] csrf=- cookie=cwd=No xrw=XMLHttpRequest ref=http://192.0.2.10/ ua=browser",
            "POST /api/v1/session/login form[username=admin,password=HASH,logout=true] csrf=- cookie=cwd=No xrw=XMLHttpRequest ref=http://192.0.2.10/ ua=browser",
            "GET /api/v1/session/menu csrf=tok123 cookie=cwd=No xrw=XMLHttpRequest ref=http://192.0.2.10/ ua=browser",
            "GET /api/v1/sta_device_info csrf=tok123 cookie=cwd=No xrw=XMLHttpRequest ref=http://192.0.2.10/ ua=browser",
            "GET /api/v1/system/ModelName csrf=tok123 cookie=cwd=No xrw=XMLHttpRequest ref=http://192.0.2.10/ ua=browser",
            "GET /api/v1/sta_docsis_status?_=TS csrf=tok123 cookie=cwd=No xrw=XMLHttpRequest ref=http://192.0.2.10/ ua=browser",
            "GET /api/v1/sta_docsis_status?_=TS csrf=tok123 cookie=cwd=No xrw=XMLHttpRequest ref=http://192.0.2.10/ ua=browser");
    }

    [Fact]
    public async Task Poll_ModemFamily_TakesTheTokenFromTheAuthCookieAndFallsBackToTheModemTables()
    {
        var gateway = new Gateway { ModemFamily = true };
        await using var device = await Device(gateway);

        var result = await Provider().PollAsync(Context(device, username: "admin"));

        result.Success.Should().BeTrue(result.FailureReason);
        result.Stats!.DownstreamChannels.Should().ContainSingle().Which.Frequency.Should().Be(442_000_000);
        Wire(device).Should().Equal(
            "POST /api/v1/session/login form[username=admin,password=seeksalthash,logout=true] csrf=- cookie=cwd=No xrw=XMLHttpRequest ref=http://192.0.2.10/ ua=browser",
            "POST /api/v1/session/login form[username=admin,password=HASH,logout=true] csrf=- cookie=cwd=No xrw=XMLHttpRequest ref=http://192.0.2.10/ ua=browser",
            "GET /api/v1/session/menu csrf=tok123 cookie=cwd=No; auth=tok123 xrw=XMLHttpRequest ref=http://192.0.2.10/ ua=browser",
            "GET /api/v1/sta_device_info csrf=tok123 cookie=cwd=No; auth=tok123 xrw=XMLHttpRequest ref=http://192.0.2.10/ ua=browser",
            "GET /api/v1/system/ModelName csrf=tok123 cookie=cwd=No; auth=tok123 xrw=XMLHttpRequest ref=http://192.0.2.10/ ua=browser",
            "GET /api/v1/sta_docsis_status?_=TS csrf=tok123 cookie=cwd=No; auth=tok123 xrw=XMLHttpRequest ref=http://192.0.2.10/ ua=browser",
            "GET /api/v1/modem/exUSTbl,exDSTbl,USTbl,DSTbl,ErrTbl?_=TS csrf=tok123 cookie=cwd=No; auth=tok123 xrw=XMLHttpRequest ref=http://192.0.2.10/ ua=browser");
    }

    [Fact]
    public async Task Poll_ExpiredSession_LogsInAgainOnce()
    {
        var gateway = new Gateway();
        await using var device = await Device(gateway);
        var provider = Provider();
        (await provider.PollAsync(Context(device))).Success.Should().BeTrue();
        var before = device.Requests.Count;

        gateway.SessionValid = false;
        var result = await provider.PollAsync(Context(device));

        result.Success.Should().BeTrue(result.FailureReason);
        Wire(device).Skip(before).Select(l => l.Split(" csrf=")[0]).Should().Equal(
            "GET /api/v1/sta_docsis_status?_=TS",
            "GET /api/v1/modem/exUSTbl,exDSTbl,USTbl,DSTbl,ErrTbl?_=TS",
            "POST /api/v1/session/login form[username=admin,password=seeksalthash,logout=true]",
            "POST /api/v1/session/login form[username=admin,password=HASH,logout=true]",
            "GET /api/v1/session/menu",
            "GET /api/v1/sta_device_info",
            "GET /api/v1/system/ModelName",
            "GET /api/v1/sta_docsis_status?_=TS");
    }

    [Fact]
    public async Task Poll_WrongPassword_FailsAfterTheLoginAttempt()
    {
        var gateway = new Gateway { Password = "other" };
        await using var device = await Device(gateway);

        var result = await Provider().PollAsync(Context(device));

        result.Success.Should().BeFalse();
        Wire(device).Select(l => l.Split(" csrf=")[0]).Should().Equal(
            "POST /api/v1/session/login form[username=admin,password=seeksalthash,logout=true]",
            "POST /api/v1/session/login form[username=admin,password=HASH,logout=true]");
    }

    [Fact]
    public async Task Poll_ExplicitUsername_IsSentAsTyped()
    {
        var gateway = new Gateway { Accounts = ["user"] };
        await using var device = await Device(gateway);

        var result = await Provider().PollAsync(Context(device, username: "user"));

        result.Success.Should().BeTrue(result.FailureReason);
        device.Requests.Where(r => r.Method == "POST").Select(r => r.Form["username"]).Should().Equal("user", "user");
    }

    [Fact]
    public async Task Poll_NoPassword_ReadsTheTechnicianReportWithoutSigningIn()
    {
        var gateway = new Gateway { Technician = Technician() };
        await using var device = await Device(gateway);

        var result = await Provider(Brussels).PollAsync(Context(device, password: null));

        result.Success.Should().BeTrue(result.FailureReason);
        Wire(device).Should().Equal(
            "GET /api/v1/technician?_=TS csrf=- cookie=cwd=No xrw=XMLHttpRequest ref=http://192.0.2.10/ ua=browser");
        var stats = result.Stats!;
        stats.DeviceModel.Should().Be("Technicolor CGA");
        stats.DownstreamChannels.Select(c => c.Frequency).Should().Equal(442_000_000, 458_000_000, 190_000_000);
        stats.UpstreamChannels.Select(c => (c.ChannelType, c.Modulation)).Should().Equal(
            ("SC-QAM", "32-qam"), ("SC-QAM", "32-qam"), ("OFDMA", "16-qam"));
        stats.Events.Select(e => e.Kind).Should().Equal(
            CmEventKinds.T4Timeout, CmEventKinds.RangingFailure, CmEventKinds.T3Timeout);
        // Wall-clock CET stamps: 06:21:14 local is 05:21:14 UTC.
        stats.Events[0].Time.Should().Be(new DateTime(2026, 11, 5, 5, 21, 14, DateTimeKind.Utc));
    }

    [Fact]
    public async Task Poll_NoPassword_UsesTheConfiguredPath()
    {
        var gateway = new Gateway { Technician = Technician() };
        await using var device = await Device(gateway);
        device.Respond = r => r.Path == "/custom" ? new HttpTestDevice.Reply(Technician()) : new HttpTestDevice.Reply("", 404);

        var result = await Provider().PollAsync(Context(device, password: "", path: "/custom"));

        result.Success.Should().BeTrue(result.FailureReason);
        device.Requests.Select(r => r.Path).Should().Equal("/custom");
    }

    [Fact]
    public async Task TestConnection_NoPasswordAndNoTechnicianReport_AsksForThePassword()
    {
        var gateway = new Gateway();
        await using var device = await Device(gateway);

        var (success, message) = await Provider().TestConnectionAsync(Context(device, password: null));

        success.Should().BeFalse();
        message.Should().Be("Password is required for the Technicolor web interface");
        device.Requests.Select(r => r.Path).Should().Equal("/api/v1/technician");
    }

    [Fact]
    public async Task Poll_BlankUsernameRefused_SignsInWithTheGatewayLanAccountAndRemembersIt()
    {
        var gateway = new Gateway { Accounts = ["user"], MenuRtConfUser1 = "user" };
        await using var device = await Device(gateway);
        var provider = Provider();

        (await provider.PollAsync(Context(device))).Success.Should().BeTrue();
        gateway.SessionValid = false;
        (await provider.PollAsync(Context(device))).Success.Should().BeTrue();

        Wire(device).Select(l => l.Split(" csrf=")[0]).Should().Equal(
            "POST /api/v1/session/login form[username=admin,password=seeksalthash,logout=true]",
            "GET /api/v1/session/menu",
            "POST /api/v1/session/login form[username=user,password=seeksalthash,logout=true]",
            "POST /api/v1/session/login form[username=user,password=HASH,logout=true]",
            "GET /api/v1/session/menu",
            "GET /api/v1/sta_device_info",
            "GET /api/v1/system/ModelName",
            "GET /api/v1/sta_docsis_status?_=TS",
            "GET /api/v1/sta_docsis_status?_=TS",
            "GET /api/v1/modem/exUSTbl,exDSTbl,USTbl,DSTbl,ErrTbl?_=TS",
            "POST /api/v1/session/login form[username=user,password=seeksalthash,logout=true]",
            "POST /api/v1/session/login form[username=user,password=HASH,logout=true]",
            "GET /api/v1/session/menu",
            "GET /api/v1/sta_device_info",
            "GET /api/v1/system/ModelName",
            "GET /api/v1/sta_docsis_status?_=TS");
    }

    [Fact]
    public async Task Poll_DefaultAdminRefused_TriesTheGatewayLanAccount()
    {
        var gateway = new Gateway { Accounts = ["user"], MenuRtConfUser1 = "user" };
        await using var device = await Device(gateway);

        var result = await Provider().PollAsync(Context(device, username: "admin"));

        result.Success.Should().BeTrue(result.FailureReason);
        device.Requests.Where(r => r.Method == "POST").Select(r => r.Form["username"]).Should().Equal("admin", "user", "user");
    }

    [Fact]
    public async Task Poll_LanAccountRejectsThePassword_IsNotTriedAgainUntilThePasswordChanges()
    {
        var gateway = new Gateway { Accounts = ["user"], MenuRtConfUser1 = "user", Password = "right" };
        await using var device = await Device(gateway);
        var provider = Provider();

        (await provider.PollAsync(Context(device, password: "wrong"))).Success.Should().BeFalse();
        (await provider.PollAsync(Context(device, password: "wrong"))).Success.Should().BeFalse();
        var afterWrong = device.Requests.Count;
        (await provider.PollAsync(Context(device, password: "right"))).Success.Should().BeTrue();

        // One attempt on the LAN account for the wrong password, then the default's refusal only.
        device.Requests.Take(afterWrong).Where(r => r.Method == "POST")
            .Select(r => $"{r.Form["username"]}:{(r.Form["password"] == "seeksalthash" ? "salt" : "hash")}")
            .Should().Equal("admin:salt", "user:salt", "user:hash", "admin:salt");
        device.Requests.Skip(afterWrong).Where(r => r.Method == "POST").Select(r => r.Form["username"])
            .Should().Equal("admin", "user", "user");
    }

    [Fact]
    public async Task Poll_LanAccountFallbackFailed_DoesNotRememberTheAccount()
    {
        var gateway = new Gateway { Accounts = ["user"], MenuRtConfUser1 = "user", Password = "right" };
        await using var device = await Device(gateway);
        var provider = Provider();

        (await provider.PollAsync(Context(device, password: "wrong"))).Success.Should().BeFalse();
        var before = device.Requests.Count;
        (await provider.PollAsync(Context(device, password: "other"))).Success.Should().BeFalse();

        device.Requests.Skip(before).First(r => r.Method == "POST").Form["username"].Should().Be("admin");
    }

    [Fact]
    public async Task Poll_TypedUsernameRefused_IsNotReplaced()
    {
        var gateway = new Gateway { Accounts = ["user"], MenuRtConfUser1 = "user" };
        await using var device = await Device(gateway);

        var result = await Provider().PollAsync(Context(device, username: "tech"));

        result.Success.Should().BeFalse();
        Wire(device).Select(l => l.Split(" csrf=")[0]).Should().Equal(
            "POST /api/v1/session/login form[username=tech,password=seeksalthash,logout=true]");
    }

    [Fact]
    public async Task Poll_DefaultRefusedAndNoLanAccountOffered_Fails()
    {
        var gateway = new Gateway { Accounts = ["user"] };
        await using var device = await Device(gateway);

        var result = await Provider().PollAsync(Context(device));

        result.Success.Should().BeFalse();
        Wire(device).Select(l => l.Split(" csrf=")[0]).Should().Equal(
            "POST /api/v1/session/login form[username=admin,password=seeksalthash,logout=true]",
            "GET /api/v1/session/menu");
    }

    [Fact]
    public void ParseEventLog_ReadsCtimeStampsInTheSiteZoneOldestFirst()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(Technician());
        var capturedAt = new DateTime(2026, 11, 28, 20, 22, 55, DateTimeKind.Utc);

        var events = TechnicolorCgaProvider.ParseEventLog(doc.RootElement, capturedAt, Brussels);

        events.Should().HaveCount(3);
        events.Select(e => e.Level).Should().AllBe("Critical");
        events[1].Text.Should().Be("Unicast Maintenance Ranging attempted - No response - Retries exhausted");
        events[1].Raw.Should().StartWith("Fri Nov 27 23:47:28 2026 Unicast").And.Contain("CM-MAC=");
        events[2].Time.Should().Be(new DateTime(2026, 11, 27, 22, 47, 28, DateTimeKind.Utc));
    }

    [Fact]
    public void ParseEventLog_NewestFirstLogIsReversed()
    {
        const string log = """
            {"data":{"LogTbl":[
              {"time":"Fri Nov 27 23:47:28 2026\n","level":"5","text":"newer"},
              {"time":"Thu Nov  5 06:21:14 2026\n","level":"9","text":"older"}
            ]}}
            """;
        using var doc = System.Text.Json.JsonDocument.Parse(log);

        var events = TechnicolorCgaProvider.ParseEventLog(doc.RootElement, new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc), null);

        events.Select(e => (e.Text, e.Level)).Should().Equal(("older", "9"), ("newer", "Warning"));
        events.Should().OnlyContain(e => e.Time != null);
    }

    [Fact]
    public void ParseDocsis_RealCga437aTch4Reply_TakesCodewordsFromTheErrorTable()
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "CableModem", "Fixtures", "technicolor-cga437atch4-modem.json"));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var context = new CmPollContext { Id = 1, Name = "Cable Modem", Host = "192.0.2.10" };

        var stats = TechnicolorCgaProvider.ParseDocsis(doc.RootElement, context, "CGA437ATCH4");

        stats.DownstreamChannels.Should().HaveCount(25);
        stats.DownstreamChannels[0].Should().BeEquivalentTo(new
        {
            ChannelId = 5, LockStatus = "Locked", Modulation = "256-QAM", Frequency = 298_000_000L,
            Power = 6.1, Snr = 42.7, Correctables = 69L, Uncorrectables = 0L,
        });
        stats.DownstreamChannels[^1].Should().BeEquivalentTo(new
        {
            ChannelId = 159, Frequency = 189_000_000L, Correctables = 2_471_879_577L, Uncorrectables = 144L,
        });
        // The OFDM row's modulation is its FFT profile list, so the channel type marks it.
        stats.DownstreamChannels.Where(c => c.IsOfdm()).Select(c => c.ChannelId).Should().Equal(159);
        (stats.OfdmCorrectables, stats.OfdmUncorrectables).Should().Be((2_471_879_577L, 144L));
        stats.UpstreamChannels.Should().HaveCount(5);
        stats.UpstreamChannels[0].Should().BeEquivalentTo(new { ChannelId = 1, Frequency = 31_800_000L, Power = 46.3, SymbolRate = 5_120_000L });
        stats.UpstreamChannels[^1].ChannelType.Should().Be("OFDMA");
    }

    [Fact]
    public void ParseDocsis_UnkeyedErrorTableThatDoesNotLineUp_IsIgnored()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""
            {"data":{"DSTbl":[{"ChannelID":"1","Frequency":"298 MHz"},{"ChannelID":"2","Frequency":"306 MHz"}],
                     "ErrTbl":[{"Correcteds":"5","Uncorrectables":"1"}]}}
            """);

        var stats = TechnicolorCgaProvider.ParseDocsis(doc.RootElement, new CmPollContext { Id = 1, Name = "Cable Modem", Host = "192.0.2.10" }, "CGA");

        stats.DownstreamChannels.Should().OnlyContain(c => c.Correctables == 0 && c.Uncorrectables == 0);
    }

    [Fact]
    public void ParseDocsis_ErrorTableJoinsByKey_AcrossGapsInTheChannelIds()
    {
        // As in the #1467 excerpt: DSTbl ids skip, and the OFDM row's ErrTbl id is exDSTbl.ChannelIndex.
        using var doc = System.Text.Json.JsonDocument.Parse("""
            {"data":{"DSTbl":[{"__id":"1","ChannelID":"1","Frequency":"442 MHz"},{"__id":"3","ChannelID":"3","Frequency":"458 MHz"}],
                     "exDSTbl":[{"__id":"1","ChannelID":"162","ChannelIndex":"17","CentralFrequency":"190 MHz"}],
                     "ErrTbl":[{"__id":"1","Correcteds":"67","Uncorrectables":"0"},{"__id":"2","Correcteds":"9","Uncorrectables":"9"},
                               {"__id":"3","Correcteds":"70","Uncorrectables":"1"},{"__id":"17","Correcteds":"3161439781","Uncorrectables":"349"}]}}
            """);

        var stats = TechnicolorCgaProvider.ParseDocsis(doc.RootElement, new CmPollContext { Id = 1, Name = "Cable Modem", Host = "192.0.2.10" }, "CGA");

        stats.DownstreamChannels.Select(c => (c.ChannelId, c.Correctables, c.Uncorrectables)).Should().Equal(
            (1, 67L, 0L), (3, 70L, 1L), (162, 3_161_439_781L, 349L));
    }

    [Fact]
    public async Task Poll_TransportErrorDuringTheLanAccountFallback_DoesNotBlockTheNextPoll()
    {
        var gateway = new Gateway { Accounts = ["user"], MenuRtConfUser1 = "user", LanLoginUnavailable = true };
        await using var device = await Device(gateway);
        var provider = Provider();

        (await provider.PollAsync(Context(device))).Success.Should().BeFalse();
        gateway.LanLoginUnavailable = false;

        var result = await provider.PollAsync(Context(device));

        result.Success.Should().BeTrue(result.FailureReason);
    }

    [Fact]
    public async Task Poll_TypedAdminResolvedToTheLanAccount_IsRememberedForTheNextSignIn()
    {
        var gateway = new Gateway { Accounts = ["user"], MenuRtConfUser1 = "user" };
        await using var device = await Device(gateway);
        var provider = Provider();
        (await provider.PollAsync(Context(device, username: "admin"))).Success.Should().BeTrue();
        gateway.SessionValid = false;
        var before = device.Requests.Count;

        (await provider.PollAsync(Context(device, username: "admin"))).Success.Should().BeTrue();

        device.Requests.Skip(before).Where(r => r.Method == "POST").Select(r => r.Form["username"]).Should().Equal("user", "user");
    }

    [Fact]
    public async Task Poll_NoPassword_ATechnicianReplyWithNoChannelsFailsThePoll()
    {
        var gateway = new Gateway { Technician = """{"error":"ok","data":{}}""" };
        await using var device = await Device(gateway);

        var result = await Provider().PollAsync(Context(device, password: null));

        result.Success.Should().BeFalse();
    }

    [Fact]
    public void ParseEventLog_NoLogTable_IsEmpty()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""{"error":"ok","data":{"DSTbl":[]}}""");
        TechnicolorCgaProvider.ParseEventLog(doc.RootElement, DateTime.UtcNow, null).Should().BeEmpty();
    }
}
