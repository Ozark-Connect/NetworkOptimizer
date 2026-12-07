using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.CableModemProviders;
using Xunit;

namespace NetworkOptimizer.Web.Tests.CableModem;

/// <summary>
/// Every request the ARRIS and Motorola HNAP providers send, in seven scenarios, byte for byte
/// against <c>Fixtures/hnap-wire-golden.txt</c>: headers in order, cookies, bodies, signatures, and
/// the ports dialed. Captured before the providers moved onto the shared HNAP core, so the move
/// cannot change what a modem sees. Set HNAP_WIRE_DUMP to a file path to write the actual lines.
/// </summary>
public class HnapWireGoldenTests
{
    [Fact]
    public async Task WireMatchesTheGolden()
    {
        var lines = new List<string>();

        async Task Run(string title, HnapTestDevice device, Func<HnapTestDevice, Task<string>> act)
        {
            await using (device)
            {
                var result = await act(device);
                lines.Add($"### {title} => {result}");
                foreach (var r in device.Requests) lines.Add(r.Signature());
                foreach (var o in device.Opens) lines.Add($"open {o.Host}:{o.Port}");
            }
        }

        CmPollContext Ctx(HnapTestDevice d, string? user = "admin", string pw = "secret", int port = 0) => new()
        { Id = 1, SiteSlug = "s", Name = "CM", Host = "192.0.2.10", Username = user, Password = pw, Port = port, Dialer = d };

        void Moto(HnapTestDevice d)
        {
            d.Actions["GetMotoStatusDownstreamChannelInfo"] = """{"MotoConnDownstreamChannel":"1^Locked^QAM256^20^567.0^ 3.1^41.2^12^0^|+|2^Locked^OFDM PLC^33^690.0^ 1.5^39.8^9000^3^","GetMotoStatusDownstreamChannelInfoResult":"OK"}""";
            d.Actions["GetMotoStatusUpstreamChannelInfo"] = """{"MotoConnUpstreamChannel":"1^Locked^SC-QAM^1^5120^35.6^44.0^|+|2^Locked^OFDMA^9^0^29.8^39.5^","GetMotoStatusUpstreamChannelInfoResult":"OK"}""";
            d.Actions["GetMotoStatusConnectionInfo"] = """{"MotoConnSystemUpTime":"1 days 02h:03m:04s","GetMotoStatusConnectionInfoResult":"OK"}""";
            d.Actions["GetMotoStatusSoftware"] = """{"StatusSoftwareCustomerVer":"8611-19.2.18","GetMotoStatusSoftwareResult":"OK"}""";
        }

        void Arris(HnapTestDevice d)
        {
            d.Actions["GetArrisDeviceStatus"] = """{"StatusSoftwareModelName":"S34","GetArrisDeviceStatusResult":"OK"}""";
            d.Actions["GetCustomerStatusDownstreamChannelInfo"] = """{"CustomerConnDownstreamChannel":"1^Locked^256QAM^37^189000000^ 2.9^40.9^0^0^","GetCustomerStatusDownstreamChannelInfoResult":"OK"}""";
            d.Actions["GetCustomerStatusUpstreamChannelInfo"] = """{"CustomerConnUpstreamChannel":"1^Locked^SC-QAM^2^6400000^24000000^34.5^","GetCustomerStatusUpstreamChannelInfoResult":"OK"}""";
        }

        var moto = new MotorolaHnapProvider(NullLogger<MotorolaHnapProvider>.Instance);
        var d1 = new HnapTestDevice(); Moto(d1);
        await Run("moto tls poll+poll", d1, async d =>
        {
            var a = await moto.PollAsync(Ctx(d)); var b = await moto.PollAsync(Ctx(d));
            return $"{a.Success}/{a.Stats?.DeviceModel}/{a.Stats?.DownstreamChannels.Count}/{a.Stats?.UpstreamChannels.Count} {b.Success}";
        });

        var moto2 = new MotorolaHnapProvider(NullLogger<MotorolaHnapProvider>.Instance);
        var d2 = new HnapTestDevice { ServeTls = false }; Moto(d2);
        await Run("moto http fallback test", d2, async d => (await moto2.TestConnectionAsync(Ctx(d))).ToString());

        var moto3 = new MotorolaHnapProvider(NullLogger<MotorolaHnapProvider>.Instance);
        var d3 = new HnapTestDevice(); Moto(d3);
        await Run("moto wrong pw poll+poll", d3, async d =>
        {
            var a = await moto3.PollAsync(Ctx(d, pw: "nope")); var b = await moto3.PollAsync(Ctx(d, pw: "nope"));
            return $"{a.Success} {a.FailureReason} | {b.Success} {b.FailureReason}";
        });

        var moto4 = new MotorolaHnapProvider(NullLogger<MotorolaHnapProvider>.Instance);
        var d4 = new HnapTestDevice(); Moto(d4);
        await Run("moto expired session", d4, async d =>
        {
            await moto4.PollAsync(Ctx(d)); d.ExpireSessions(); var b = await moto4.PollAsync(Ctx(d));
            return $"{b.Success}";
        });

        var arris = new ArrisSurfboardHnapProvider(NullLogger<ArrisSurfboardHnapProvider>.Instance, Mock.Of<ISiteTimeZones>());
        var d5 = new HnapTestDevice { Digests = ["sha256"] }; Arris(d5);
        await Run("arris sha256 poll+poll", d5, async d =>
        {
            var a = await arris.PollAsync(Ctx(d, user: "")); var b = await arris.PollAsync(Ctx(d, user: ""));
            return $"{a.Success}/{a.Stats?.DeviceModel}/{a.Stats?.DownstreamChannels.Count}/{a.Stats?.UpstreamChannels.Count} {b.Success}";
        });

        var arris2 = new ArrisSurfboardHnapProvider(NullLogger<ArrisSurfboardHnapProvider>.Instance, Mock.Of<ISiteTimeZones>());
        var d6 = new HnapTestDevice { Digests = ["md5"] }; Arris(d6);
        await Run("arris md5 test", d6, async d => (await arris2.TestConnectionAsync(Ctx(d))).ToString());

        var arris3 = new ArrisSurfboardHnapProvider(NullLogger<ArrisSurfboardHnapProvider>.Instance, Mock.Of<ISiteTimeZones>());
        var d7 = new HnapTestDevice { Digests = ["sha256"], MalformedHeaderOnSignedCalls = true }; Arris(d7);
        await Run("arris malformed header poll", d7, async d =>
        {
            var a = await arris3.PollAsync(Ctx(d));
            return $"{a.Success}/{a.Stats?.DeviceModel}/{a.Stats?.DownstreamChannels.Count} {a.FailureReason}";
        });

        if (Environment.GetEnvironmentVariable("HNAP_WIRE_DUMP") is { Length: > 0 } dump)
            File.WriteAllLines(dump, lines);
        var golden = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "CableModem", "Fixtures", "hnap-wire-golden.txt"));
        lines.Should().Equal(golden);
    }
}
