using System.Net;
using System.Text;

namespace NetworkOptimizer.Web.Services.ApAgent;

/// <summary>One AP Agent HTTP reply, read under a byte cap.</summary>
/// <param name="Status">HTTP status code.</param>
/// <param name="Body">Response body, truncated at the cap.</param>
/// <param name="Truncated">True when the cap cut the body short, so it must not be parsed.</param>
/// <param name="ClockOffset">
/// The agent's clock minus ours, from the reply's Date header (second precision). Null when the
/// reply carried none.
/// </param>
public sealed record ApAgentHttpResult(int Status, string Body, bool Truncated, TimeSpan? ClockOffset = null)
{
    /// <summary>Whether the reply is a complete 2xx that is safe to parse.</summary>
    public bool IsUsable => Status is >= 200 and < 300 && !Truncated;
}

/// <summary>
/// The one way the server reaches an AP Agent. Home sites dial the access point directly; agent
/// sites go through the site's tunnel proxy, which is the same machinery already carrying SSH and
/// the console API. Every AP Agent caller routes through here so there is a single reach path.
/// </summary>
public sealed class ApAgentHttpTransport
{
    /// <summary>Named client registered with redirects off, since the agent never sends one.</summary>
    public const string HttpClientName = "ApAgent";

    /// <summary>As <see cref="HttpClientName"/>, but asks for gzip: used through a site's tunnel.</summary>
    public const string TunnelHttpClientName = "ApAgentTunnel";

    /// <summary>The handler behind each named client.</summary>
    public static HttpMessageHandler CreateHandler(bool viaTunnel) => new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = viaTunnel ? DecompressionMethods.GZip : DecompressionMethods.None,
    };

    // Never gzip for an AP dialed directly: it would cost the AP CPU to save LAN bytes. A routed
    // host is loopback only when it is the site's tunnel proxy.
    private static string ClientNameFor(string host)
        => IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip) ? TunnelHttpClientName : HttpClientName;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SiteTunnelRouting _tunnelRouting;
    private readonly ILogger<ApAgentHttpTransport> _logger;

    /// <summary>Creates the transport.</summary>
    public ApAgentHttpTransport(
        IHttpClientFactory httpClientFactory,
        SiteTunnelRouting tunnelRouting,
        ILogger<ApAgentHttpTransport> logger)
    {
        _httpClientFactory = httpClientFactory;
        _tunnelRouting = tunnelRouting;
        _logger = logger;
    }

    /// <summary>Resolves the host and port to dial for one access point on one site.</summary>
    public Task<(string Host, int Port)> RouteAsync(string siteSlug, string apHost)
        => _tunnelRouting.RouteAsync(siteSlug, apHost, ApAgentPaths.AgentPort);

    /// <summary>
    /// Issues one request and reads at most <paramref name="maxBytes"/> of the reply. The cap is
    /// load-bearing: /radios is tens of kilobytes on a healthy AP and nothing bounds what a broken
    /// one returns. It counts decompressed bytes.
    /// </summary>
    public Task<ApAgentHttpResult> SendAsync(
        string host,
        int port,
        string? token,
        string path,
        TimeSpan timeout,
        long maxBytes,
        CancellationToken ct = default)
        => SendAsync(host, port, token, path, timeout, maxBytes, null, ct);

    /// <summary>
    /// Sends to an agent, POSTing <paramref name="jsonBody"/> when one is given and GETting
    /// otherwise. The agent's only mutating route needs a body; everything else reads.
    /// </summary>
    public async Task<ApAgentHttpResult> SendAsync(
        string host,
        int port,
        string? token,
        string path,
        TimeSpan timeout,
        long maxBytes,
        string? jsonBody,
        CancellationToken ct = default)
    {
        using var client = _httpClientFactory.CreateClient(ClientNameFor(host));
        client.Timeout = timeout;

        var method = jsonBody is null ? HttpMethod.Get : HttpMethod.Post;

        using var request = new HttpRequestMessage(method, $"http://{host}:{port}{path}");
        if (jsonBody is not null)
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

        if (!string.IsNullOrEmpty(token))
        {
            request.Headers.TryAddWithoutValidation(
                "Authorization", ApAgentRequestSigner.Sign(token, method.Method, CanonicalPath(path), jsonBody));
        }

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var clockOffset = response.Headers.Date is { } agentNow ? agentNow - DateTimeOffset.UtcNow : (TimeSpan?)null;
        var (body, truncated) = await ReadBoundedAsync(response, maxBytes, ct);

        // A refused signature is a misconfiguration that will not clear on its own, so it is never
        // the debug-level noise the other failures are. Callers only see an unusable result.
        if ((int)response.StatusCode == 401)
        {
            if (IsClockSkewed(clockOffset))
            {
                _logger.LogWarning(
                    "AP Agent at {Host}:{Port} refused {Method} {Path} as unauthorized - the access point's clock is {Offset} off from this server's, check NTP on the access point",
                    host, port, method.Method, path, clockOffset);
            }
            else
            {
                _logger.LogWarning(
                    "AP Agent at {Host}:{Port} refused {Method} {Path} as unauthorized - the access point's token or the request signature is wrong",
                    host, port, method.Method, path);
            }
        }

        return new ApAgentHttpResult((int)response.StatusCode, body, truncated, clockOffset);
    }

    /// <summary>
    /// How far the agent accepts a signed request's timestamp from its own clock (hmacSkew in
    /// src/apagent/hmacauth.go). Keep the two equal.
    /// </summary>
    public static readonly TimeSpan SignatureClockTolerance = TimeSpan.FromMinutes(5);

    /// <summary>Whether a measured clock offset alone is enough for the agent to refuse our signatures.</summary>
    public static bool IsClockSkewed(TimeSpan? clockOffset)
        => clockOffset is { } offset && offset.Duration() > SignatureClockTolerance;

    private static async Task<(string Body, bool Truncated)> ReadBoundedAsync(
        HttpResponseMessage response, long maxBytes, CancellationToken ct)
    {
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffered = new MemoryStream();
        var chunk = new byte[16 * 1024];

        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct);
            if (read == 0) break;
            if (buffered.Length + read > maxBytes)
                return (string.Empty, true);
            buffered.Write(chunk, 0, read);
        }

        return (System.Text.Encoding.UTF8.GetString(buffered.GetBuffer(), 0, (int)buffered.Length), false);
    }

    /// <summary>
    /// The path in the form the agent signs against: decoded, and without the query. Go hands its
    /// handler an unescaped path and no query, so signing a MAC's percent-encoded colons or a
    /// trailing "?since=7" produces a signature the agent can never arrive at.
    /// </summary>
    internal static string CanonicalPath(string path) => Uri.UnescapeDataString(path.Split('?')[0]);
}
