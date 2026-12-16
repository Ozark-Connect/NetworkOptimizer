using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetworkOptimizer.Monitoring.Providers;

namespace NetworkOptimizer.Web.Tests.CableModem;

/// <summary>
/// Loopback HNAP modem: the two-phase HMAC login, HNAP_AUTH checks on every signed call, and
/// GetMultipleHNAPs answered from canned per-action responses. Port 443 is served over TLS when
/// <see cref="ServeTls"/> is set (refused otherwise); every other port is plain HTTP. Every
/// request is recorded with its headers and body, so tests can pin what goes on the wire.
/// </summary>
internal sealed class HnapTestDevice : IDeviceDialer, IAsyncDisposable
{
    internal const string Challenge = "CHALLENGE123";
    internal const string PublicKey = "pubkeyABC";
    internal const string Uid = "uid-0001";
    private const string SoapPrefix = "http://purenetworks.com/HNAP1/";

    private readonly TcpListener _plain = new(IPAddress.Loopback, 0);
    private readonly TcpListener _tls = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2 _certificate = CreateCertificate();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _acceptPlain;
    private readonly Task _acceptTls;
    private readonly ConcurrentBag<Task> _connections = new();
    private readonly ConcurrentDictionary<string, bool> _validKeys = new();

    public string Username { get; init; } = "admin";
    public string Password { get; init; } = "secret";

    /// <summary>Digests the firmware accepts for the login password, tried in order by a client.</summary>
    public HashSet<string> Digests { get; init; } = ["md5"];

    /// <summary>Whether port 443 answers with TLS; when false a connection there is refused.</summary>
    public bool ServeTls { get; init; } = true;

    /// <summary>Signed GetMultipleHNAPs responses carry a header line .NET refuses (S34 firmware).</summary>
    public bool MalformedHeaderOnSignedCalls { get; init; }

    /// <summary>Inner response objects by action name, e.g. "GetMotoStatusSoftware" -> {...}.</summary>
    public Dictionary<string, string> Actions { get; } = new();

    public ConcurrentQueue<HnapRequest> Requests { get; } = new();
    public ConcurrentQueue<(string Host, int Port)> Opens { get; } = new();

    public HnapTestDevice()
    {
        _plain.Start();
        _tls.Start();
        _acceptPlain = AcceptAsync(_plain, tls: false);
        _acceptTls = AcceptAsync(_tls, tls: true);
    }

    /// <summary>Forgets every signed-in key, as a modem reboot or another sign-in would.</summary>
    public void ExpireSessions() => _validKeys.Clear();

    public async ValueTask<Stream> DialAsync(string host, int port, CancellationToken ct)
    {
        Opens.Enqueue((host, port));
        if (port == 443 && !ServeTls)
            throw new SocketException((int)SocketError.ConnectionRefused);

        var listener = port == 443 ? _tls : _plain;
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct);
            return client.GetStream();
        }
        catch { client.Dispose(); throw; }
    }

    public Task<(string Host, int Port)> ResolveAsync(string host, int port) => throw new NotSupportedException();

    internal static string Hmac(string digest, string key, string message)
    {
        using HMAC hmac = digest == "md5"
            ? new HMACMD5(Encoding.UTF8.GetBytes(key))
            : new HMACSHA256(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(message)));
    }

    private (int Status, string Body, bool Malformed) Handle(HnapRequest request)
    {
        if (request.Method != "POST" || request.Path != "/HNAP1/")
            return (200, "<html></html>", false);

        var soapAction = request.Header("SOAPAction").Trim('"');
        var action = soapAction.StartsWith(SoapPrefix, StringComparison.Ordinal) ? soapAction[SoapPrefix.Length..] : soapAction;
        var body = JsonNode.Parse(request.Body)!.AsObject();

        if (action == "Login")
        {
            var login = body["Login"]!.AsObject();
            if ((string?)login["Action"] == "request")
            {
                var result = (string?)login["Username"] == Username ? "OK" : "FAILED";
                var reply = new JsonObject
                {
                    ["LoginResponse"] = new JsonObject
                    {
                        ["Challenge"] = Challenge,
                        ["Cookie"] = Uid,
                        ["PublicKey"] = PublicKey,
                        ["LoginResult"] = result,
                    },
                };
                return (200, reply.ToJsonString(), false);
            }

            foreach (var digest in Digests)
            {
                var privateKey = Hmac(digest, PublicKey + Password, Challenge);
                if ((string?)login["LoginPassword"] == Hmac(digest, privateKey, Challenge) && ValidAuth(request, privateKey, digest))
                {
                    _validKeys[privateKey] = true;
                    return (200, """{"LoginResponse":{"LoginResult":"OK"}}""", false);
                }
            }
            return (200, """{"LoginResponse":{"LoginResult":"FAILED"}}""", false);
        }

        if (action != "GetMultipleHNAPs")
            return (404, "", false);

        var cookieKey = request.Cookie("PrivateKey");
        var signed = cookieKey != null && _validKeys.ContainsKey(cookieKey)
            && Digests.Any(d => ValidAuth(request, cookieKey, d));
        var response = new JsonObject();
        if (signed)
        {
            foreach (var (name, _) in body["GetMultipleHNAPs"]!.AsObject())
            {
                if (Actions.TryGetValue(name, out var inner))
                    response[name + "Response"] = JsonNode.Parse(inner);
            }
        }
        response["GetMultipleHNAPsResult"] = signed ? "OK" : "UN-AUTH";
        return (200, new JsonObject { ["GetMultipleHNAPsResponse"] = response }.ToJsonString(), signed && MalformedHeaderOnSignedCalls);
    }

    private static bool ValidAuth(HnapRequest request, string privateKey, string digest)
    {
        var parts = request.Header("HNAP_AUTH").Split(' ');
        return parts.Length == 2 && parts[0] == Hmac(digest, privateKey, parts[1] + request.Header("SOAPAction"));
    }

    private async Task AcceptAsync(TcpListener listener, bool tls)
    {
        try
        {
            while (!_stop.IsCancellationRequested)
                _connections.Add(ServeAsync(await listener.AcceptTcpClientAsync(_stop.Token), tls));
        }
        catch (OperationCanceledException) { }
        // On Linux, stopping the listener can fail the pending accept before the token cancels it.
        catch (SocketException) when (_stop.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
    }

    private async Task ServeAsync(TcpClient client, bool tls)
    {
        try
        {
            using (client)
            {
                Stream stream = client.GetStream();
                if (tls)
                {
                    var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                    await ssl.AuthenticateAsServerAsync(_certificate);
                    stream = ssl;
                }

                await using (stream)
                {
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    var line = (await reader.ReadLineAsync(_stop.Token))!.Split(' ');
                    var headers = new List<(string Name, string Value)>();
                    while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } header)
                    {
                        var separator = header.IndexOf(':');
                        headers.Add((header[..separator], header[(separator + 1)..].Trim()));
                    }
                    var lengthHeader = headers.FirstOrDefault(h => h.Name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)).Value;
                    var length = lengthHeader != null ? int.Parse(lengthHeader) : 0;
                    var body = new char[length];
                    if (length > 0) await reader.ReadBlockAsync(body.AsMemory(), _stop.Token);

                    var request = new HnapRequest(tls, line[0], line[1], headers, new string(body));
                    Requests.Enqueue(request);

                    var (status, replyBody, malformed) = Handle(request);
                    var bytes = Encoding.UTF8.GetBytes(replyBody);
                    var head = $"HTTP/1.1 {status} Test\r\n" +
                               (malformed ? "   2.099998  |Content-type: text/html\r\n" : "") +
                               $"Content-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), _stop.Token);
                    await stream.WriteAsync(bytes, _stop.Token);
                    await stream.FlushAsync(_stop.Token);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or System.Security.Authentication.AuthenticationException) { }
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=modem.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _plain.Stop();
        _tls.Stop();
        await Task.WhenAll(_acceptPlain, _acceptTls);
        await Task.WhenAll(_connections);
        _stop.Dispose();
        _certificate.Dispose();
    }
}

/// <summary>One request as the test modem received it.</summary>
internal sealed record HnapRequest(bool Tls, string Method, string Path, List<(string Name, string Value)> Headers, string Body)
{
    public string Header(string name) =>
        Headers.FirstOrDefault(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value ?? "";

    public bool HasHeader(string name) => Headers.Any(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public string? Cookie(string name) =>
        Header("Cookie").Split(';', StringSplitOptions.TrimEntries)
            .FirstOrDefault(c => c.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];

    /// <summary>
    /// The request as a stable line for golden comparisons: method, path, and every header except
    /// the ones that vary per run (HNAP_AUTH carries a timestamp, Host carries the loopback port).
    /// </summary>
    public string Signature()
    {
        var stable = Headers
            .Where(h => !h.Name.Equals("HNAP_AUTH", StringComparison.OrdinalIgnoreCase)
                        && !h.Name.Equals("Host", StringComparison.OrdinalIgnoreCase))
            .Select(h => $"{h.Name}: {h.Value}");
        return $"{(Tls ? "https" : "http")} {Method} {Path} | {string.Join(" | ", stable)} | {Body}";
    }
}
