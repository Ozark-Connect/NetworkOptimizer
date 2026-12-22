using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Monitoring.Models;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Web.Services.OntProviders;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

public class AttBgw720OntProviderTests
{
    // A live BGW720's /seBatch reply for the ANI path, serial number replaced.
    private const string FullReply = """
        [
          {
            "action": "Get",
            "status": 200,
            "requested_path": "Device.XPON.ONU.1.ANI.1.",
            "response": [
              {
                "path": "Device.XPON.ONU.1.ANI.1.",
                "parameters": { "LastChange": 6455, "PONMode": "G-PON", "Status": "Up", "Alias": "cpe-ANI-1" }
              },
              {
                "path": "Device.XPON.ONU.1.ANI.1.TC.ONUActivation.",
                "parameters": { "VendorID": "WNCB", "ONUID": 21, "ONUState": "O5", "SerialNumber": "WNCB00000001" }
              },
              {
                "path": "Device.XPON.ONU.1.ANI.1.TC.GEM.",
                "parameters": { "PortNumberOfEntries": 6 }
              },
              {
                "path": "Device.XPON.ONU.1.ANI.1.TC.PM.PHY.",
                "parameters": {
                  "CorrectedFECBytes": 0, "PSBdHECErrorCount": 0, "HeaderHECErrorCount": 0,
                  "CorrectedFECCodewords": 0, "TotalFECCodewords": 0, "UncorrectableFECCodewords": 0
                }
              },
              {
                "path": "Device.XPON.ONU.1.ANI.1.Transceiver.1.",
                "parameters": {
                  "PONMode": "G-PON", "Voltage": 3393, "Bias": 7420, "Temperature": 32, "TxPower": 29, "RxPower": -169,
                  "VendorName": "NOKIA", "VendorPartNumber": "3FE46899-STCA", "Connector": "SC",
                  "NominalBitRateUpstream": 1244160, "NominalBitRateDownstream": 2488320
                }
              }
            ]
          }
        ]
        """;

    [Fact]
    public void ParseStats_FullReply_MapsAndConvertsUnits()
    {
        var stats = AttBgw720OntProvider.ParseStats(FullReply);

        stats.Should().NotBeNull();
        stats!.DeviceModel.Should().Be("BGW720");
        stats.RxPowerDbm.Should().BeApproximately(-16.9, 0.0001);
        stats.TxPowerDbm.Should().BeApproximately(2.9, 0.0001);
        stats.TemperatureC.Should().Be(32);
        stats.VoltageV.Should().BeApproximately(3.393, 0.0001);
        stats.BiasMa.Should().BeApproximately(7.42, 0.0001);
        stats.PonType.Should().Be("GPON");
        stats.PonLinkStatus.Should().Be(PonLinkState.Operation);
        stats.LinkState.Should().Be("Connected (O5)");
        stats.OperationalStatus.Should().Be("Up");
        stats.LinkUptimeSeconds.Should().Be(6455);
        stats.VendorName.Should().Be("NOKIA");
        stats.VendorPn.Should().Be("3FE46899-STCA");
        stats.VendorSn.Should().Be("WNCB00000001");
        stats.FecErrors.Should().Be(0);
        stats.BipErrors.Should().BeNull("the BGW720 reports no BIP counter");
        stats.OltVendor.Should().BeNull("VendorID names the ONU, not the OLT");
    }

    [Fact]
    public void ParseStats_FullReply_FillsPonDetail()
    {
        var pon = AttBgw720OntProvider.ParseStats(FullReply)!.Pon;

        pon.Should().NotBeNull();
        pon!.PloamStateRaw.Should().Be(5);
        pon.PonLinkStatus.Should().Be("operation");
        pon.OnuId.Should().Be(21);
        pon.GemPorts.Should().Be(6);
        pon.BiasMa.Should().BeApproximately(7.42, 0.0001);
        pon.FecErrors.Should().Be(0);
        pon.FecCorrectedWords.Should().Be(0);
        pon.HecUncorrected.Should().Be(0);
        pon.SfpUptimeS.Should().BeNull("LastChange restarts with the link and must not read as a reboot");
        pon.OltVendorId.Should().BeNull();
    }

    [Fact]
    public void ParseStats_ErrorCounters_EachLandOnTheirOwnField()
    {
        var stats = AttBgw720OntProvider.ParseStats(FullReply
            .Replace("\"UncorrectableFECCodewords\": 0", "\"UncorrectableFECCodewords\": 11")
            .Replace("\"CorrectedFECCodewords\": 0", "\"CorrectedFECCodewords\": 22")
            .Replace("\"HeaderHECErrorCount\": 0", "\"HeaderHECErrorCount\": 33"))!;

        stats.FecErrors.Should().Be(11);
        stats.Pon!.FecErrors.Should().Be(11);
        stats.Pon.FecCorrectedWords.Should().Be(22);
        stats.Pon.HecUncorrected.Should().Be(33);
    }

    [Fact]
    public void ParseStats_LinkDown_ReportsStateWithoutUptime()
    {
        var stats = AttBgw720OntProvider.ParseStats(FullReply
            .Replace("\"Status\": \"Up\"", "\"Status\": \"Down\"")
            .Replace("\"ONUState\": \"O5\"", "\"ONUState\": \"O2-3\""))!;

        stats.OperationalStatus.Should().Be("Down");
        stats.PonLinkStatus.Should().Be(PonLinkState.Standby);
        stats.LinkUptimeSeconds.Should().BeNull("LastChange then counts the time the link has been down");
    }

    [Theory]
    [InlineData("XGS-PON", "XGS-PON")]
    [InlineData("G-PON", "GPON")]
    [InlineData("Unknown", null)]
    public void ParseStats_PonMode_UsesTheSharedSpelling(string ponMode, string? expected)
    {
        AttBgw720OntProvider.ParseStats(FullReply.Replace("\"G-PON\"", $"\"{ponMode}\""))!
            .PonType.Should().Be(expected);
    }

    [Fact]
    public void ParseStats_TemperatureSentinel_IsNoReading()
    {
        var stats = AttBgw720OntProvider.ParseStats(FullReply.Replace("\"Temperature\": 32", "\"Temperature\": -274"))!;

        stats.TemperatureC.Should().BeNull();
        stats.Pon!.TemperatureC.Should().BeNull();
        stats.RxPowerDbm.Should().NotBeNull();
    }

    [Fact]
    public void ParseStats_NumbersAsStrings_StillRead()
    {
        var stats = AttBgw720OntProvider.ParseStats(FullReply
            .Replace("\"RxPower\": -169", "\"RxPower\": \"-169\"")
            .Replace("\"ONUID\": 21", "\"ONUID\": \"21\""))!;

        stats.RxPowerDbm.Should().BeApproximately(-16.9, 0.0001);
        stats.Pon!.OnuId.Should().Be(21);
    }

    [Fact]
    public void ParseStats_NoTransceiver_KeepsTheLinkState()
    {
        var stats = AttBgw720OntProvider.ParseStats(FullReply.Replace("Transceiver.1.", "Transceiver.9."));

        stats.Should().NotBeNull();
        stats!.PonLinkStatus.Should().Be(PonLinkState.Operation);
        stats.RxPowerDbm.Should().BeNull();
        stats.TemperatureC.Should().BeNull();
    }

    [Theory]
    [InlineData("<html>Login</html>")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("[null]")]
    [InlineData("""{"error":"denied"}""")]
    [InlineData("""[{"action":"Get","status":200,"response":null}]""")]
    [InlineData("""[{"action":"Get","status":200,"response":[{"path":"Device.XPON.ONU.1.ANI.1."}]}]""")]
    public void ParseStats_NoUsableStats_ReturnsNull(string reply)
    {
        AttBgw720OntProvider.ParseStats(reply).Should().BeNull();
    }

    [Fact]
    public void ParseStats_RefusedRead_ReturnsNull()
    {
        AttBgw720OntProvider.ParseStats(FullReply.Replace("\"status\": 200", "\"status\": 403")).Should().BeNull();
    }

    [Fact]
    public async Task PollAsync_PostsTheBatchRequestAsPlainJson()
    {
        var (port, request) = ServeOnce("200 OK", FullReply);

        var result = await NewProvider().PollAsync(Context(port));

        result.Stats.Should().NotBeNull();
        result.Stats!.DeviceName.Should().Be("TestOnt");
        result.Stats.DeviceHost.Should().Be("127.0.0.1");
        var sent = await request;
        sent.Should().StartWith("POST /seBatch HTTP/1.1\r\n");
        sent.Should().Contain("Content-Type: application/json\r\n");
        sent.Should().Contain("Content-Length: ");
        sent.Should().EndWith("""[{"action":"Get","path":"Device.XPON.ONU.1.ANI.1."}]""");
    }

    [Fact]
    public async Task PollAsync_HttpError_FailsWithAReason()
    {
        var (port, _) = ServeOnce("404 Not Found", "");

        var result = await NewProvider().PollAsync(Context(port));

        result.Stats.Should().BeNull();
        result.FailureReason.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task TestConnectionAsync_ReportsOptics()
    {
        var (port, _) = ServeOnce("200 OK", FullReply);

        var (success, message) = await NewProvider().TestConnectionAsync(Context(port));

        success.Should().BeTrue();
        message.Should().StartWith("Connected (HTTP)").And.Contain("RX:");
    }

    [Fact]
    public async Task TestConnectionAsync_NotABgw720_Fails()
    {
        var (port, _) = ServeOnce("200 OK", "<html></html>");

        var (success, message) = await NewProvider().TestConnectionAsync(Context(port));

        success.Should().BeFalse();
        message.Should().Contain("127.0.0.1");
    }

    private static AttBgw720OntProvider NewProvider() => new(NullLogger<AttBgw720OntProvider>.Instance);

    private static OntPollContext Context(int port) => new() { Id = 1, Name = "TestOnt", Host = "127.0.0.1", Port = port };

    /// <summary>Answers one request with a fixed reply and hands back the request as it was sent.</summary>
    private static (int Port, Task<string> Request) ServeOnce(string status, string body)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return (((IPEndPoint)listener.LocalEndpoint).Port, ServeAsync());

        async Task<string> ServeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                using var client = await listener.AcceptTcpClientAsync(timeout.Token);
                var stream = client.GetStream();
                var buffer = new byte[8192];
                var request = "";
                while (!IsComplete(request))
                {
                    var read = await stream.ReadAsync(buffer, timeout.Token);
                    if (read == 0) break;
                    request += Encoding.ASCII.GetString(buffer, 0, read);
                }

                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\n" +
                    $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"), timeout.Token);
                return request;
            }
            finally
            {
                listener.Stop();
            }
        }

        static bool IsComplete(string request)
        {
            var headerEnd = request.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (headerEnd < 0) return false;
            var length = request[..headerEnd].Split("\r\n")
                .Where(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                .Select(l => int.Parse(l["Content-Length:".Length..]))
                .FirstOrDefault();
            return request.Length >= headerEnd + 4 + length;
        }
    }
}
