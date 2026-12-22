using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using NetworkOptimizer.Monitoring.Providers;

namespace NetworkOptimizer.Web.Tests.CableModem;

/// <summary>
/// Loopback plain-HTTP device. Every request is recorded with its headers and form body, and
/// answered by <see cref="Respond"/>, so tests can pin a provider's exact wire behavior.
/// </summary>
internal sealed class HttpTestDevice : IDeviceDialer, IAsyncDisposable
{
    internal sealed record Request(string Method, string Target, Dictionary<string, string> Headers, Dictionary<string, string> Form, string Body)
    {
        /// <summary>The path without the query string.</summary>
        public string Path => Target.Split('?')[0];

        public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
    }

    internal sealed record Reply(
        string Body, int Status = 200, IReadOnlyList<string>? SetCookies = null, string? Location = null,
        IReadOnlyDictionary<string, string>? Headers = null);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accept;
    private readonly ConcurrentBag<Task> _connections = new();

    public ConcurrentQueue<Request> Requests { get; } = new();
    public Func<Request, Reply> Respond { get; set; } = _ => new Reply("", 404);

    private readonly bool _tls;

    private static readonly Lazy<X509Certificate2> TlsCertificate = new(() =>
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    });

    /// <param name="tls">Serve HTTPS with a self-signed certificate, as modems do.</param>
    public HttpTestDevice(bool tls = false)
    {
        _tls = tls;
        _listener.Start();
        _accept = AcceptAsync();
    }

    public async ValueTask<Stream> DialAsync(string host, int port, CancellationToken ct)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)_listener.LocalEndpoint).Port, ct);
            return client.GetStream();
        }
        catch { client.Dispose(); throw; }
    }

    public Task<(string Host, int Port)> ResolveAsync(string host, int port) => throw new NotSupportedException();

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
                _connections.Add(ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
        }
        catch (OperationCanceledException) { }
        // On Linux, stopping the listener can fail the pending accept before the token cancels it.
        catch (SocketException) when (_stop.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                Stream stream = client.GetStream();
                if (_tls)
                {
                    var ssl = new SslStream(stream);
                    await ssl.AuthenticateAsServerAsync(TlsCertificate.Value);
                    stream = ssl;
                }
                await using var owned = stream;
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var line = (await reader.ReadLineAsync(_stop.Token) ?? "").Split(' ');
                if (line.Length < 3)
                    return;
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } header)
                {
                    var separator = header.IndexOf(':');
                    if (separator < 0)
                        return; // Not HTTP (a TLS handshake on a plain device): drop the connection.
                    headers[header[..separator]] = header[(separator + 1)..].Trim();
                }
                var length = headers.TryGetValue("Content-Length", out var raw) ? int.Parse(raw) : 0;
                var body = new char[length];
                if (length > 0) await reader.ReadBlockAsync(body.AsMemory(), _stop.Token);
                var form = new Dictionary<string, string>();
                foreach (var field in new string(body).Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var pair = field.Split('=', 2);
                    form[WebUtility.UrlDecode(pair[0])] = WebUtility.UrlDecode(pair.ElementAtOrDefault(1) ?? "");
                }

                var request = new Request(line[0], line[1], headers, form, new string(body));
                Requests.Enqueue(request);
                var reply = Respond(request);
                var bytes = Encoding.UTF8.GetBytes(reply.Body);
                var head = new StringBuilder($"HTTP/1.1 {reply.Status} Test\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n");
                foreach (var cookie in reply.SetCookies ?? [])
                    head.Append($"Set-Cookie: {cookie}\r\n");
                if (reply.Location != null)
                    head.Append($"Location: {reply.Location}\r\n");
                foreach (var (name, value) in reply.Headers ?? new Dictionary<string, string>())
                    head.Append($"{name}: {value}\r\n");
                head.Append("\r\n");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), _stop.Token);
                await stream.WriteAsync(bytes, _stop.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or AuthenticationException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        await _accept;
        await Task.WhenAll(_connections);
        _stop.Dispose();
    }
}

/// <summary>Routes each connection to the device serving its port.</summary>
internal sealed class PortDialer(Dictionary<int, IDeviceDialer> byPort) : IDeviceDialer
{
    public ValueTask<Stream> DialAsync(string host, int port, CancellationToken ct) => byPort[port].DialAsync(host, port, ct);

    public Task<(string Host, int Port)> ResolveAsync(string host, int port) => throw new NotSupportedException();
}
