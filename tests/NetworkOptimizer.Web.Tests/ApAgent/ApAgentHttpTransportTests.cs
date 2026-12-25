using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.ApAgent;
using Xunit;

namespace NetworkOptimizer.Web.Tests.ApAgent;

/// <summary>
/// AP Agent replies are gzipped only across a site's tunnel, and the byte cap still holds on what
/// they decompress to.
/// </summary>
public class ApAgentHttpTransportTests
{
    [Theory]
    [InlineData("127.0.0.1", ApAgentHttpTransport.TunnelHttpClientName)]
    [InlineData("192.0.2.10", ApAgentHttpTransport.HttpClientName)]
    [InlineData("ap.example.test", ApAgentHttpTransport.HttpClientName)]
    public async Task TheClientFollowsTheRoute(string host, string expected)
    {
        var factory = new Factory(_ => new StubHandler());

        await Transport(factory).SendAsync(host, 8899, null, "/health", TimeSpan.FromSeconds(5), 1024);

        factory.Names.Should().Equal(expected);
    }

    [Fact]
    public async Task ATunnelledReplyIsRequestedAndReadAsGzip()
    {
        var json = "{\"filler\":\"" + new string('x', 5000) + "\"}";
        var (result, request) = await ExchangeAsync(json, maxBytes: 64 * 1024);

        request.Should().Contain("Accept-Encoding: gzip");
        result.IsUsable.Should().BeTrue();
        result.Body.Should().Be(json);
    }

    [Fact]
    public async Task TheCapCountsDecompressedBytes()
    {
        var (result, _) = await ExchangeAsync(new string('x', 200_000), maxBytes: 64 * 1024);

        result.Truncated.Should().BeTrue("a small compressed reply can still expand past the cap");
        result.IsUsable.Should().BeFalse();
    }

    /// <summary>One request against a loopback server that answers with a gzipped body.</summary>
    private static async Task<(ApAgentHttpResult Result, string Request)> ExchangeAsync(string body, long maxBytes)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var served = ServeOnceAsync(listener, body);

        var factory = new Factory(name => ApAgentHttpTransport.CreateHandler(name == ApAgentHttpTransport.TunnelHttpClientName));
        var result = await Transport(factory).SendAsync("127.0.0.1", port, null, "/clients", TimeSpan.FromSeconds(10), maxBytes);
        return (result, await served);
    }

    private static async Task<string> ServeOnceAsync(TcpListener listener, string body)
    {
        using var client = await listener.AcceptTcpClientAsync();
        var stream = client.GetStream();
        var request = new StringBuilder();
        var buffer = new byte[4096];
        while (!request.ToString().Contains("\r\n\r\n"))
        {
            var read = await stream.ReadAsync(buffer);
            if (read == 0) break;
            request.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(Encoding.UTF8.GetBytes(body));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Encoding: gzip\r\nContent-Length: {packed.Length}\r\n\r\n"));
        await stream.WriteAsync(packed.ToArray());
        return request.ToString();
    }

    private static ApAgentHttpTransport Transport(IHttpClientFactory factory)
    {
        var provider = new ServiceCollection().BuildServiceProvider();
        var routing = new SiteTunnelRouting(provider, new SiteAgentCoverage(provider), NullLogger<SiteTunnelRouting>.Instance);
        return new ApAgentHttpTransport(factory, routing, NullLogger<ApAgentHttpTransport>.Instance);
    }

    private sealed class Factory(Func<string, HttpMessageHandler> handlerFor) : IHttpClientFactory
    {
        public List<string> Names { get; } = [];

        public HttpClient CreateClient(string name)
        {
            Names.Add(name);
            return new HttpClient(handlerFor(name));
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
    }
}
