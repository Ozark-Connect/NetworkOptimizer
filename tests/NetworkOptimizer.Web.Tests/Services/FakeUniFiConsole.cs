using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace NetworkOptimizer.Web.Tests.Services;

/// <summary>
/// A loopback HTTPS stand-in for a UniFi OS console's sign-in. <c>GET /login</c> answers 200 so the
/// client takes the UniFi OS endpoint, and <c>POST /api/auth/login</c> answers <see cref="LoginStatus"/>.
/// <see cref="LoginAttempts"/> counts the sign-ins that actually reached it.
/// </summary>
internal sealed class FakeUniFiConsole : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2 _certificate;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accept;
    private int _loginAttempts;

    public FakeUniFiConsole(HttpStatusCode loginStatus)
    {
        LoginStatus = loginStatus;
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=console.invalid", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        // Windows SChannel cannot serve TLS from an ephemeral key; a PFX round trip persists it.
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        _certificate = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
        _listener.Start();
        _accept = AcceptAsync();
    }

    public HttpStatusCode LoginStatus { get; set; }

    /// <summary>Answer as a standalone UniFi Network Server: no <c>/login</c>, sign-in at <c>/api/login</c>.</summary>
    public bool Standalone { get; init; }

    /// <summary>
    /// Answers a request before the sign-in defaults, or returns null to fall through to them. Lets a test
    /// script the console's API (502s, a web page, a 401 once its session is gone).
    /// </summary>
    public Func<FakeRequest, FakeResponse?>? Respond { get; set; }

    /// <summary>How long a sign-in takes to answer, so concurrent callers overlap as they do on a real console.</summary>
    public TimeSpan LoginDelay { get; set; }

    /// <summary>The session cookie the last successful sign-in issued.</summary>
    public string? SessionToken => Volatile.Read(ref _sessionToken);

    /// <summary>Forgets every session, as a console restart does.</summary>
    public void DropSessions() => Volatile.Write(ref _sessionToken, null);

    /// <summary>Sign-ins answered 429, the console's login attempt limit.</summary>
    public int LimitedLogins => Volatile.Read(ref _limitedLogins);

    /// <summary>
    /// Refuse a sign-in with 429 once more than this many reached the console within
    /// <see cref="LoginLimitWindow"/>, as a UniFi OS console does (it counts successful sign-ins too).
    /// </summary>
    public int? LoginLimit { get; set; }

    public TimeSpan LoginLimitWindow { get; set; } = TimeSpan.FromMinutes(2);

    private readonly System.Collections.Concurrent.ConcurrentQueue<DateTime> _loginTimes = new();
    private string? _sessionToken;
    private int _limitedLogins;
    private int _tokenCounter;

    public int LoginAttempts => Volatile.Read(ref _loginAttempts);

    /// <summary>Every request received, as "METHOD /path".</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Requests { get; } = new();

    public string Host => $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch { return; }
            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var tls = new SslStream(client.GetStream());
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, _stop.Token);
                var (method, path, cookie) = await ReadRequestAsync(tls);
                Requests.Enqueue($"{method} {path}");
                var request = new FakeRequest(method, path, cookie, SessionToken);
                var scripted = Respond?.Invoke(request);
                string? setCookie = null;
                FakeResponse answer;
                if (scripted != null)
                {
                    answer = scripted;
                }
                else
                {
                    var isLogin = (method, path, Standalone) is ("POST", "/api/auth/login", false) or ("POST", "/api/login", true);
                    var status = isLogin
                        ? await CountLoginAsync()
                        : (method, path, Standalone) switch
                        {
                            ("GET", "/login", false) => HttpStatusCode.OK,
                            ("POST", "/api/auth/logout", false) => HttpStatusCode.OK,
                            ("GET", "/manage/account/login", true) => HttpStatusCode.OK,
                            ("POST", "/api/logout", true) => HttpStatusCode.OK,
                            _ => HttpStatusCode.NotFound,
                        };
                    if (isLogin && status == HttpStatusCode.OK)
                    {
                        var token = $"t{Interlocked.Increment(ref _tokenCounter)}";
                        Volatile.Write(ref _sessionToken, token);
                        setCookie = $"TOKEN={token}; Path=/";
                    }
                    answer = new FakeResponse(status);
                }
                var body = Encoding.UTF8.GetBytes(answer.Body);
                var head = new StringBuilder()
                    .Append($"HTTP/1.1 {(int)answer.Status} {answer.Status}\r\n")
                    .Append($"Content-Type: {answer.ContentType}\r\n")
                    .Append($"Content-Length: {body.Length}\r\n");
                if (setCookie != null) head.Append($"Set-Cookie: {setCookie}\r\n");
                head.Append("Connection: close\r\n\r\n");
                await tls.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), _stop.Token);
                await tls.WriteAsync(body, _stop.Token);
                await tls.FlushAsync(_stop.Token);
            }
            catch
            {
                // A client that hangs up mid-request is not this stub's concern.
            }
        }
    }

    private async Task<HttpStatusCode> CountLoginAsync()
    {
        Interlocked.Increment(ref _loginAttempts);
        if (LoginDelay > TimeSpan.Zero)
            await Task.Delay(LoginDelay, _stop.Token);
        if (LoginLimit is { } limit)
        {
            var now = DateTime.UtcNow;
            _loginTimes.Enqueue(now);
            if (_loginTimes.Count(t => now - t < LoginLimitWindow) > limit)
            {
                Interlocked.Increment(ref _limitedLogins);
                return HttpStatusCode.TooManyRequests;
            }
        }
        return LoginStatus;
    }

    /// <summary>Reads the request line and headers, then drains a Content-Length body.</summary>
    private async Task<(string Method, string Path, string? Cookie)> ReadRequestAsync(Stream stream)
    {
        var buffer = new List<byte>();
        var one = new byte[1];
        while (!EndsWithBlankLine(buffer))
        {
            if (await stream.ReadAsync(one, _stop.Token) == 0)
                break;
            buffer.Add(one[0]);
        }

        var lines = Encoding.ASCII.GetString(buffer.ToArray()).Split("\r\n");
        var requestLine = lines[0].Split(' ');
        var length = lines
            .Where(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            .Select(l => int.Parse(l["Content-Length:".Length..].Trim()))
            .FirstOrDefault();
        var body = new byte[length];
        var read = 0;
        while (read < length)
        {
            var n = await stream.ReadAsync(body.AsMemory(read), _stop.Token);
            if (n == 0) break;
            read += n;
        }

        var cookie = lines
            .Where(l => l.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
            .Select(l => l["Cookie:".Length..].Trim())
            .FirstOrDefault();

        return (requestLine[0], requestLine.Length > 1 ? requestLine[1] : "", cookie);
    }

    private static bool EndsWithBlankLine(List<byte> b) =>
        b.Count >= 4 && b[^4] == '\r' && b[^3] == '\n' && b[^2] == '\r' && b[^1] == '\n';

    /// <summary>A canned API reply: the console's JSON, a proxy's 502, or a web page.</summary>
    public static FakeResponse Ok(string json = """{"meta":{"rc":"ok"},"data":[]}""") => new(HttpStatusCode.OK, json);

    /// <summary>The console's web UI, served to API calls while its Network application restarts.</summary>
    public static FakeResponse WebPage() => new(HttpStatusCode.OK, "<!DOCTYPE html><html><body>UniFi OS</body></html>", "text/html");

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        try { await _accept; } catch { }
        _certificate.Dispose();
        _stop.Dispose();
    }
}

/// <summary>One request the fake console received; <see cref="HasSession"/> is true when it carries the live session cookie.</summary>
internal sealed record FakeRequest(string Method, string Path, string? Cookie, string? LiveToken)
{
    public bool HasSession => LiveToken != null && Cookie != null && Cookie.Contains($"TOKEN={LiveToken}", StringComparison.Ordinal);
}

/// <summary>One scripted reply.</summary>
internal sealed record FakeResponse(HttpStatusCode Status, string Body = "{}", string ContentType = "application/json");