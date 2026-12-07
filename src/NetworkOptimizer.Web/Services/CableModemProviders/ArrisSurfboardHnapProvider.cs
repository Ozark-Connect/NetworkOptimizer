using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using NetworkOptimizer.Monitoring.Models;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Web.Services.Monitoring;

namespace NetworkOptimizer.Web.Services.CableModemProviders;

/// <summary>
/// Cable modem provider for ARRIS Surfboard modems that use HNAP-over-HTTPS
/// (S33/S34 firmware families). Supports both SHA256 and MD5 HNAP login digests, and reads the
/// DOCSIS event log (GetCustomerStatusLog) where the firmware serves it.
/// </summary>
public sealed class ArrisSurfboardHnapProvider : ICableModemProvider, IDisposable
{
    /// <inheritdoc/>
    public string ProviderKey => "arris-surfboard-hnap";

    /// <inheritdoc/>
    public string DisplayName => "ARRIS Surfboard S33/S34 (HNAP)";

    /// <inheritdoc/>
    public CmCredentialRequirement Credentials => CmCredentialRequirement.Required;

    /// <inheritdoc/>
    public bool BlankUsernameMeansAdmin => true;

    private const string StatusPath = "/Cmconnectionstatus.html";
    private const string HnapPath = Hnap.Path;
    private const int TimeoutSeconds = 15;
    private const string LogAction = "GetCustomerStatusLog";

    /// <summary>How long to stop asking for the event log after the firmware did not serve it.</summary>
    private static readonly TimeSpan LogRetryAfter = TimeSpan.FromHours(1);

    private readonly ILogger<ArrisSurfboardHnapProvider> _logger;
    private readonly ISiteTimeZones _siteZones;
    private readonly ConcurrentDictionary<string, HnapSession> _sessions = new();
    private readonly ConcurrentDictionary<string, DateTime> _logUnavailableUntil = new();
    private readonly ConditionalWeakTable<HttpClient, CookieContainer> _cookieContainers = new();
    private readonly ConditionalWeakTable<HttpClient, IDeviceDialer> _dialers = new();

    public ArrisSurfboardHnapProvider(ILogger<ArrisSurfboardHnapProvider> logger, ISiteTimeZones siteZones)
    {
        _logger = logger;
        _siteZones = siteZones;
    }

    /// <inheritdoc/>
    public async Task<PollResult<CableModemStats>> PollAsync(
        CmPollContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(context.Host))
        {
            _logger.LogWarning("ARRIS Surfboard HNAP poll requested but Host is empty (config {Id})", context.Id);
            return PollResult<CableModemStats>.Failed("No address is configured for this device.");
        }

        try
        {
            var stats = await TryHnapAsync(context, cancellationToken);
            if (stats == null)
                return PollResult<CableModemStats>.Failed(
                    $"No stats could be read from {context.Host}.");

            _logger.LogDebug(
                "ARRIS Surfboard HNAP {Name} polled: {Model}, {DsCount} DS channels, {UsCount} US channels, {Events} log entries",
                context.Name, stats.DeviceModel,
                stats.DownstreamChannels.Count, stats.UpstreamChannels.Count, stats.Events.Count);

            return PollResult<CableModemStats>.Ok(stats);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _sessions.TryRemove(context.CacheKey, out _);
            _logger.LogWarning(ex, "Error polling ARRIS Surfboard HNAP {Name} at {Host}", context.Name, context.Host);
            return PollResult<CableModemStats>.Failed(HttpFailureSummary.Describe(ex, context.Host));
        }
    }

    /// <inheritdoc/>
    public async Task<(bool Success, string Message)> TestConnectionAsync(
        CmPollContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(context.Host))
            return (false, "Host is empty");

        try
        {
            var stats = await TryHnapAsync(context, cancellationToken);
            if (stats != null)
            {
                return (true, $"Connected to {stats.DeviceModel} (HNAP) - " +
                    $"{stats.DownstreamChannels.Count} downstream, {stats.UpstreamChannels.Count} upstream channels detected");
            }

            return (false, "Could not connect via ARRIS HNAP. Check host and credentials.");
        }
        catch (Exception ex)
        {
            return (false, HttpFailureSummary.Describe(ex, context.Host));
        }
    }

    private async Task<CableModemStats?> TryHnapAsync(CmPollContext context, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(context.Password))
            return null;

        using var client = CreateHttpClient(context.Dialer);
        var baseUrl = BuildBaseUrl(context);
        var endpoint = baseUrl + HnapPath;

        try
        {
            var session = await EnsureSessionAsync(client, endpoint, context, cancellationToken);
            if (session == null)
                return null;

            using var deviceResponse = await CallMultipleHnapsAsync(
                client,
                endpoint,
                session,
                ["GetArrisDeviceStatus"],
                cancellationToken);

            using var channelResponse = await CallMultipleHnapsAsync(
                client,
                endpoint,
                session,
                ["GetArrisDeviceStatus", "GetCustomerStatusDownstreamChannelInfo", "GetCustomerStatusUpstreamChannelInfo"],
                cancellationToken);

            if (channelResponse == null)
            {
                _sessions.TryRemove(context.CacheKey, out _);
                return null;
            }

            var stats = ParseHnap(deviceResponse, channelResponse, context);
            stats.Events = await ReadEventLogAsync(client, endpoint, session, context, stats.Timestamp, cancellationToken);
            return stats;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _sessions.TryRemove(context.CacheKey, out _);
            _logger.LogDebug(ex, "ARRIS Surfboard HNAP request failed for {Name} at {Host}", context.Name, context.Host);
            return null;
        }
    }

    /// <summary>
    /// The event log, best effort: a firmware that does not serve it, or a failed read, never fails
    /// the poll. After a miss the log is not asked for again for <see cref="LogRetryAfter"/>.
    /// </summary>
    private async Task<List<CmEvent>> ReadEventLogAsync(
        HttpClient client, string endpoint, HnapSession session, CmPollContext context,
        DateTime capturedAt, CancellationToken cancellationToken)
    {
        if (_logUnavailableUntil.TryGetValue(context.CacheKey, out var until) && DateTime.UtcNow < until)
            return [];

        try
        {
            using var response = await CallMultipleHnapsAsync(
                client, endpoint, session, [LogAction], cancellationToken, allowUnwrapped: true);
            var list = Hnap.Field(response, LogAction, "CustomerStatusLogList");
            if (list == null)
            {
                _logUnavailableUntil[context.CacheKey] = DateTime.UtcNow + LogRetryAfter;
                _logger.LogDebug("ARRIS Surfboard HNAP {Name}: no event log served", context.Name);
                return [];
            }

            _logUnavailableUntil.TryRemove(context.CacheKey, out _);
            return ParseCustomerStatusLog(list, capturedAt, _siteZones.Cached(context.SiteSlug));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logUnavailableUntil[context.CacheKey] = DateTime.UtcNow + LogRetryAfter;
            _logger.LogDebug(ex, "ARRIS Surfboard HNAP {Name}: event log read failed", context.Name);
            return [];
        }
    }

    /// <summary>
    /// CustomerStatusLogList: entries joined by "}-{", each "0^time^date^level^text". Older
    /// firmware writes "HH:mm:ss" and "D/M/YYYY" in separate fields, oldest first, with a numeric
    /// DOCSIS priority; S33v3 writes "MM/DD/YYYY HH:mm:ss" in one field, newest first, with a level
    /// name. Both are the modem's wall clock, read in the site's zone. A log whose dates fit neither
    /// order keeps its entries untimed, so none of them alerts.
    /// </summary>
    internal static List<CmEvent> ParseCustomerStatusLog(string? list, DateTime capturedAt, TimeZoneInfo? siteZone)
    {
        var events = new List<CmEvent>();
        var parts = new List<(int A, int B, int Year, TimeSpan Time)?>();
        var splitFields = 0;
        foreach (var entry in (list ?? "").Split("}-{"))
        {
            var fields = entry.Split('^');
            if (fields.Length < 5)
                continue;
            var text = string.Join('^', fields[4..]).Trim();
            if (text.Length == 0)
                continue;

            var level = fields[3].Trim();
            var message = CmEventLog.StripTrailer(text);
            events.Add(new CmEvent
            {
                Level = int.TryParse(level, NumberStyles.Integer, CultureInfo.InvariantCulture, out var priority)
                    && CmEventLog.PriorityName(priority) is { Length: > 0 } name ? name : level,
                Text = message,
                Raw = entry.Trim(),
                Kind = CmEventLog.Classify(message),
            });

            var date = fields[2].Trim();
            var time = fields[1].Trim();
            if (date.Length > 0)
                splitFields++;
            else if (time.IndexOf(' ') is var space and > 0)
                (date, time) = (time[..space], time[(space + 1)..].Trim());
            parts.Add(ParseDateParts(date, time));
        }

        // The field layout sets the default order; a component above 12 overrules it for the log.
        var dayFirst = splitFields * 2 > events.Count;
        if (parts.Any(p => p is { } x && (dayFirst ? x.B : x.A) > 12))
            dayFirst = !dayFirst;
        var orderKnown = !parts.Any(p => p is { } x && (dayFirst ? x.B : x.A) > 12);

        var stamps = parts.Select(p => orderKnown && p is { } x
            ? new CmEventLog.WallClock(x.Year, dayFirst ? x.B : x.A, dayFirst ? x.A : x.B, x.Time)
            : (CmEventLog.WallClock?)null).ToList();
        var (ordered, times) = CmEventLog.OldestFirst(events, CmEventLog.Resolve(stamps, capturedAt, siteZone));
        CmEventLog.AssignTimes(ordered, times);
        return ordered;
    }

    private static (int A, int B, int Year, TimeSpan Time)? ParseDateParts(string date, string time)
    {
        var d = date.Split('/');
        if (d.Length != 3
            || !int.TryParse(d[0], NumberStyles.None, CultureInfo.InvariantCulture, out var a)
            || !int.TryParse(d[1], NumberStyles.None, CultureInfo.InvariantCulture, out var b)
            || !int.TryParse(d[2], NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            || !TimeSpan.TryParseExact(time, [@"hh\:mm\:ss", @"h\:mm\:ss"], CultureInfo.InvariantCulture, out var tod))
            return null;
        return (a, b, year, tod);
    }

    private async Task<HnapSession?> EnsureSessionAsync(
        HttpClient client,
        string endpoint,
        CmPollContext context,
        CancellationToken cancellationToken)
    {
        if (_sessions.TryGetValue(context.CacheKey, out var cached))
        {
            ApplySession(client, endpoint[..^HnapPath.Length], cached);

            using var testResponse = await CallMultipleHnapsAsync(
                client,
                endpoint,
                cached,
                ["GetArrisDeviceStatus"],
                cancellationToken);

            if (testResponse != null)
                return cached;

            _sessions.TryRemove(context.CacheKey, out _);
        }

        var session = await LoginAsync(client, endpoint, context, cancellationToken);
        if (session != null)
            _sessions[context.CacheKey] = session;

        return session;
    }

    private async Task<HnapSession?> LoginAsync(
        HttpClient client,
        string endpoint,
        CmPollContext context,
        CancellationToken cancellationToken)
    {
        var username = string.IsNullOrWhiteSpace(context.Username) ? "admin" : context.Username;
        var password = context.Password ?? "";

        await SeedSessionAsync(client, endpoint[..^HnapPath.Length], cancellationToken);
        await ProbeDeviceStatusAsync(client, endpoint, cancellationToken);

        using var phase1Response = await PostHnapAsync(
            client, endpoint, "Login", Hnap.UnauthenticatedKey, Hnap.LoginPayload("request", username, ""), cancellationToken);

        // This firmware always sends the uid cookie with the challenge; without it there is no session.
        if (phase1Response == null || Hnap.ReadLogin(phase1Response) is not
            { PublicKey: { } publicKey, ChallengeText: { } challenge, Uid: { } uid })
            return null;

        // S33v3/S34 sign with SHA-256, older firmware with MD5; the firmware says nothing about which.
        foreach (var digest in new[] { Hnap.Digest.Sha256, Hnap.Digest.Md5 })
        {
            var (privateKey, loginPassword) = Hnap.DeriveKeys(digest, publicKey, password, challenge);
            var session = new HnapSession(privateKey, uid, digest);
            ApplySession(client, endpoint[..^HnapPath.Length], session);

            using var phase2Response = await PostHnapAsync(
                client, endpoint, "Login", privateKey, Hnap.LoginPayload("login", username, loginPassword), cancellationToken, digest: digest);

            if (phase2Response != null && Hnap.ReadLogin(phase2Response) is { } reply && Hnap.IsLoginAccepted(reply.Result))
                return session;
        }

        return null;
    }

    private async Task ProbeDeviceStatusAsync(HttpClient client, string endpoint, CancellationToken cancellationToken)
    {
        using var response = await PostHnapAsync(
            client,
            endpoint,
            "GetMultipleHNAPs",
            Hnap.UnauthenticatedKey,
            Hnap.MultiplePayload(["GetArrisDeviceStatus"]),
            cancellationToken);
    }

    private async Task SeedSessionAsync(HttpClient client, string baseUrl, CancellationToken cancellationToken)
    {
        try
        {
            await client.GetAsync(baseUrl + "/Login.html", cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogDebug(ex, "ARRIS Surfboard HNAP login page seed failed");
        }
    }

    private async Task<JsonDocument?> CallMultipleHnapsAsync(
        HttpClient client,
        string endpoint,
        HnapSession session,
        string[] actions,
        CancellationToken cancellationToken,
        bool allowUnwrapped = false)
    {
        var response = await PostHnapAsync(
            client, endpoint, "GetMultipleHNAPs", session.PrivateKey, Hnap.MultiplePayload(actions), cancellationToken, StatusPath, session.Digest);

        if (response == null)
            return null;

        if (Hnap.IsMultipleOk(response, actions, allowUnwrapped))
            return response;

        response.Dispose();
        return null;
    }

    private async Task<JsonDocument?> PostHnapAsync(
        HttpClient client,
        string endpoint,
        string action,
        string privateKey,
        object payload,
        CancellationToken cancellationToken,
        string refererPath = "/Login.html",
        Hnap.Digest digest = Hnap.Digest.Sha256)
    {
        var hnapAuth = Hnap.Auth(digest, action, privateKey);
        var soapAction = Hnap.SoapAction(action);

        using var content = CreateHnapContent(action, payload);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Content = content;
        request.Headers.TryAddWithoutValidation("HNAP_AUTH", hnapAuth);
        request.Headers.TryAddWithoutValidation("SOAPAction", soapAction);
        request.Headers.Referrer = new Uri(endpoint[..^HnapPath.Length] + refererPath);
        if (string.Equals(action, "Login", StringComparison.OrdinalIgnoreCase))
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");

        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug("ARRIS Surfboard HNAP POST {Action} returned {Status}", action, response.StatusCode);
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return JsonDocument.Parse(body);
        }
        catch (HttpRequestException ex)
        {
            if (string.Equals(action, "GetMultipleHNAPs", StringComparison.OrdinalIgnoreCase) &&
                ex.Message.Contains("invalid header name", StringComparison.OrdinalIgnoreCase))
            {
                var fallback = await PostHnapRawForMalformedHeadersAsync(
                    client,
                    endpoint,
                    action,
                    privateKey,
                    payload,
                    refererPath,
                    digest,
                    cancellationToken);
                if (fallback != null)
                    return fallback;
            }

            _logger.LogDebug(ex, "ARRIS Surfboard HNAP POST {Action} failed", action);
            return null;
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "ARRIS Surfboard HNAP POST {Action} returned invalid JSON", action);
            return null;
        }
    }

    private async Task<JsonDocument?> PostHnapRawForMalformedHeadersAsync(
        HttpClient client,
        string endpoint,
        string action,
        string privateKey,
        object payload,
        string refererPath,
        Hnap.Digest digest,
        CancellationToken cancellationToken)
    {
        var endpointUri = new Uri(endpoint);
        var baseUrl = endpoint[..^HnapPath.Length];
        var json = JsonSerializer.Serialize(payload);
        var bodyBytes = Encoding.UTF8.GetBytes(json);
        var soapAction = Hnap.SoapAction(action);
        var hnapAuth = Hnap.Auth(digest, action, privateKey);
        var cookieHeader = "";
        if (_cookieContainers.TryGetValue(client, out var cookies))
            cookieHeader = cookies.GetCookieHeader(new Uri(baseUrl));

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
        var rawToken = timeoutCts.Token;

        try
        {
            // Every client here comes from CreateHttpClient; without its dialer there is no safe way to dial.
            if (!_dialers.TryGetValue(client, out var dialer))
                return null;
            var raw = await dialer.DialAsync(endpointUri.Host, endpointUri.Port, rawToken);
            await using var stream = new SslStream(raw, false, (_, _, _, _) => true);
            await stream.AuthenticateAsClientAsync(endpointUri.Host);

            var requestBuilder = new StringBuilder()
                .Append("POST ").Append(endpointUri.PathAndQuery).Append(" HTTP/1.1\r\n")
                .Append("Host: ").Append(endpointUri.Host).Append("\r\n")
                .Append("User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36\r\n")
                .Append("Accept: application/json\r\n")
                .Append("Content-Type: application/json\r\n")
                .Append("SOAPAction: ").Append(soapAction).Append("\r\n")
                .Append("HNAP_AUTH: ").Append(hnapAuth).Append("\r\n")
                .Append("Referer: ").Append(baseUrl).Append(refererPath).Append("\r\n")
                .Append("Content-Length: ").Append(bodyBytes.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n")
                .Append("Connection: close\r\n");

            if (!string.IsNullOrWhiteSpace(cookieHeader))
                requestBuilder.Append("Cookie: ").Append(cookieHeader).Append("\r\n");

            requestBuilder.Append("\r\n");
            var headerBytes = Encoding.ASCII.GetBytes(requestBuilder.ToString());
            await stream.WriteAsync(headerBytes, rawToken);
            await stream.WriteAsync(bodyBytes, rawToken);
            await stream.FlushAsync(rawToken);

            using var memory = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, rawToken);
                if (read == 0)
                    break;
                memory.Write(buffer, 0, read);
            }

            var responseText = Encoding.UTF8.GetString(memory.ToArray());
            return ParseRawHnapResponse(responseText);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("ARRIS Surfboard HNAP malformed-header fallback POST {Action} timed out", action);
            return null;
        }
        catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or JsonException)
        {
            _logger.LogDebug(ex, "ARRIS Surfboard HNAP malformed-header fallback POST {Action} failed", action);
            return null;
        }
    }

    private static HttpContent CreateHnapContent(string action, object payload)
    {
        var json = JsonSerializer.Serialize(payload);
        if (string.Equals(action, "Login", StringComparison.OrdinalIgnoreCase))
            return new StringContent(json, Encoding.UTF8, "application/json");

        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(json));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    internal static JsonDocument? ParseRawHnapResponse(string responseText)
    {
        var jsonStart = responseText.IndexOf('{');
        var jsonEnd = responseText.LastIndexOf('}');
        if (jsonStart < 0 || jsonEnd <= jsonStart)
            return null;

        return JsonDocument.Parse(responseText[jsonStart..(jsonEnd + 1)]);
    }

    internal static CableModemStats ParseHnap(JsonDocument? deviceResponse, JsonDocument channelResponse, CmPollContext context)
    {
        var stats = new CableModemStats
        {
            Timestamp = DateTime.UtcNow,
            DeviceHost = context.Host,
            DeviceName = context.Name,
            DeviceModel = "ARRIS Surfboard HNAP",
        };

        ApplyDeviceModel(stats, deviceResponse);
        ApplyDeviceModel(stats, channelResponse);

        if (!channelResponse.RootElement.TryGetProperty("GetMultipleHNAPsResponse", out _))
            return stats;

        Hnap.ParseDownstreamRows(Hnap.Field(channelResponse, "GetCustomerStatusDownstreamChannelInfo", "CustomerConnDownstreamChannel"), stats);
        Hnap.ParseUpstreamRows(Hnap.Field(channelResponse, "GetCustomerStatusUpstreamChannelInfo", "CustomerConnUpstreamChannel"), stats);
        return stats;
    }

    private static void ApplyDeviceModel(CableModemStats stats, JsonDocument? response)
    {
        if (response == null || !response.RootElement.TryGetProperty("GetMultipleHNAPsResponse", out _))
            return;

        var model = Hnap.Field(response, "GetArrisDeviceStatus", "StatusSoftwareModelName");
        if (!string.IsNullOrWhiteSpace(model))
            stats.DeviceModel = model.StartsWith("ARRIS", StringComparison.OrdinalIgnoreCase) ? model : $"ARRIS {model}";
    }

    private HttpClient CreateHttpClient(IDeviceDialer dialer)
    {
        var cookies = new CookieContainer();
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = DeviceHttp.Via(dialer),
            CookieContainer = cookies,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            UseCookies = true,
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(TimeoutSeconds),
            DefaultRequestHeaders =
            {
                { "Accept", "application/json" },
                { "Cache-Control", "no-cache" },
                { "User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36" },
            },
        };

        _cookieContainers.Add(client, cookies);
        _dialers.Add(client, dialer);
        return client;
    }

    private static string BuildBaseUrl(CmPollContext context)
    {
        var port = context.Port is > 0 and not 80 ? context.Port : 443;
        var portSuffix = port == 443 ? "" : $":{port}";
        return $"https://{context.Host}{portSuffix}";
    }

    private void ApplySession(HttpClient client, string baseUrl, HnapSession session)
    {
        client.DefaultRequestHeaders.Remove("Cookie");

        if (!_cookieContainers.TryGetValue(client, out var cookies))
            return;

        var uri = new Uri(baseUrl);
        if (!string.IsNullOrWhiteSpace(session.Uid))
            cookies.Add(uri, new Cookie("uid", session.Uid, "/"));
        cookies.Add(uri, new Cookie("PrivateKey", session.PrivateKey, "/"));
    }

    public void Dispose()
    {
        _sessions.Clear();
        _logUnavailableUntil.Clear();
    }

    private sealed record HnapSession(string PrivateKey, string? Uid, Hnap.Digest Digest);
}
