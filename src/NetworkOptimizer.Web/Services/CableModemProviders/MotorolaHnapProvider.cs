using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using NetworkOptimizer.Monitoring.Models;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Web.Services.Monitoring;

namespace NetworkOptimizer.Web.Services.CableModemProviders;

/// <summary>
/// Cable modem provider for Motorola DOCSIS modems that use the HNAP protocol
/// (MB8611, MB8600; the MB7621 web UI is <see cref="MotorolaHttpProvider"/>). Communicates via JSON to the /HNAP1/ endpoint
/// with HMAC-MD5 authentication. The transport scheme is detected on first contact
/// and cached per configuration: HTTPS is tried first so modems already working over
/// TLS are unaffected, with HTTP as a fallback for modems whose HTTPS handshake .NET
/// cannot complete.
/// </summary>
public sealed class MotorolaHnapProvider : ICableModemProvider, IDisposable
{
    /// <inheritdoc/>
    public string ProviderKey => "motorola-hnap";

    /// <inheritdoc/>
    public string DisplayName => "Motorola (HNAP)";

    /// <inheritdoc/>
    public CmCredentialRequirement Credentials => CmCredentialRequirement.Required;

    /// <inheritdoc/>
    public bool BlankUsernameMeansAdmin => false;

    private const int TimeoutSeconds = 15;

    /// <summary>
    /// How long to suspend automatic login retries after a failed login. Newer Motorola
    /// firmware (e.g. 8611-19.2.x, 8600-19.3.x) bans the client after 3 failed attempts
    /// by silently dropping packets for 5 minutes, so retrying on every poll would keep
    /// the lockout tripped forever and every request would surface as a timeout.
    /// </summary>
    private static readonly TimeSpan LoginFailureBackoff = TimeSpan.FromMinutes(5);

    private readonly ILogger<MotorolaHnapProvider> _logger;

    /// <summary>
    /// Cached HNAP sessions keyed by CmConfiguration.Id.
    /// Each session holds the derived private key and cookies for reuse across polls.
    /// </summary>
    private readonly ConcurrentDictionary<string, HnapSession> _sessions = new();

    /// <summary>
    /// Per-config timestamps until which automatic login attempts are suspended
    /// after a login failure, to avoid tripping the modem's 3-strike lockout.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTime> _loginBackoffUntil = new();

    /// <summary>
    /// Per-config detected transport scheme: true = HTTPS, false = HTTP. Determined on
    /// first successful contact (a Test press or the first poll) and reused so later
    /// polls skip protocol detection. Re-detected after a process restart.
    /// </summary>
    private readonly ConcurrentDictionary<string, bool> _useHttps = new();

    public MotorolaHnapProvider(ILogger<MotorolaHnapProvider> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task<PollResult<CableModemStats>> PollAsync(
        CmPollContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(context.Host))
        {
            _logger.LogWarning("Motorola HNAP poll requested but Host is empty (config {Id})", context.Id);
            return PollResult<CableModemStats>.Failed("No address is configured for this device.");
        }

        if (_loginBackoffUntil.TryGetValue(context.CacheKey, out var backoffUntil))
        {
            if (DateTime.UtcNow < backoffUntil)
            {
                _logger.LogDebug(
                    "Motorola HNAP {Name}: skipping poll until {Until:HH:mm:ss} UTC after login failure",
                    context.Name, backoffUntil);
                return PollResult<CableModemStats>.Failed($"No stats could be read from {context.Host}.");
            }

            _loginBackoffUntil.TryRemove(context.CacheKey, out _);
        }

        try
        {
            using var client = CreateHttpClient(context.Dialer);

            var sessionInfo = await EnsureSessionAsync(client, context, cancellationToken);
            if (sessionInfo == null)
            {
                _logger.LogWarning("Motorola HNAP {Name} at {Host}: login failed", context.Name, context.Host);
                return PollResult<CableModemStats>.Failed($"No stats could be read from {context.Host}.");
            }

            var (session, baseUrl) = sessionInfo.Value;

            using var response = await CallMultipleHnapsAsync(
                client, baseUrl, session,
                ["GetMotoStatusDownstreamChannelInfo",
                 "GetMotoStatusUpstreamChannelInfo",
                 "GetMotoStatusConnectionInfo",
                 "GetMotoStatusSoftware"],
                cancellationToken);

            if (response == null)
            {
                _sessions.TryRemove(context.CacheKey, out _);
                _logger.LogWarning("Motorola HNAP {Name} at {Host}: GetMultipleHNAPs failed", context.Name, context.Host);
                return PollResult<CableModemStats>.Failed($"No stats could be read from {context.Host}.");
            }

            var stats = ParseResponse(response, context);

            _logger.LogDebug(
                "Motorola HNAP {Name} polled: {DsCount} DS channels, {UsCount} US channels",
                context.Name, stats.DownstreamChannels.Count, stats.UpstreamChannels.Count);

            return PollResult<CableModemStats>.Ok(stats);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _sessions.TryRemove(context.CacheKey, out _);
            _logger.LogWarning(ex, "Error polling Motorola HNAP {Name} at {Host}", context.Name, context.Host);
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
            using var client = CreateHttpClient(context.Dialer);

            var sessionInfo = await EnsureSessionAsync(client, context, cancellationToken);
            if (sessionInfo == null)
                return (false, "Could not log in over HTTP or HTTPS. Check the host and credentials; " +
                    "if there have been several failed logins, wait 5 minutes for the modem's lockout to clear.");

            var (session, baseUrl) = sessionInfo.Value;

            using var response = await CallMultipleHnapsAsync(
                client, baseUrl, session,
                ["GetMotoStatusDownstreamChannelInfo",
                 "GetMotoStatusUpstreamChannelInfo"],
                cancellationToken);

            if (response == null)
                return (false, "Connected but could not retrieve channel data.");

            var dsCount = CountChannels(response, "GetMotoStatusDownstreamChannelInfo", "MotoConnDownstreamChannel");
            var usCount = CountChannels(response, "GetMotoStatusUpstreamChannelInfo", "MotoConnUpstreamChannel");

            await LogoutAsync(client, baseUrl, cancellationToken);

            return (true, $"Connected via HNAP - {dsCount} downstream, {usCount} upstream channels detected");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (false, "Connection timed out. The modem may be in its 5-minute lockout after " +
                "failed login attempts (it drops packets while locked out). Wait 5 minutes and try again.");
        }
        catch (Exception ex)
        {
            return (false, HttpFailureSummary.Describe(ex, context.Host));
        }
    }

    /// <summary>
    /// Resolve a working session, detecting (and caching) the HTTP/HTTPS scheme the
    /// modem's HNAP endpoint speaks. Returns the session and the base URL that worked,
    /// or null if no scheme could log in.
    /// </summary>
    private async Task<SessionInfo?> EnsureSessionAsync(
        HttpClient client, CmPollContext context, CancellationToken cancellationToken)
    {
        // Fast path: reuse a cached session over the scheme we already detected.
        if (_useHttps.TryGetValue(context.CacheKey, out var knownScheme) &&
            _sessions.TryGetValue(context.CacheKey, out var cached))
        {
            var cachedUrl = BuildBaseUrl(context, knownScheme);
            using var testResponse = await CallMultipleHnapsAsync(
                client, cachedUrl, cached,
                ["GetMotoStatusConnectionInfo"],
                cancellationToken);

            if (testResponse != null)
                return new SessionInfo(cached, cachedUrl);

            _sessions.TryRemove(context.CacheKey, out _);
            _logger.LogDebug("Motorola HNAP session expired for {Name}, re-authenticating", context.Name);
        }

        // Detect the scheme the modem's HNAP endpoint speaks. HTTPS is tried first so
        // modems already working over TLS keep the exact same path they use today; HTTP
        // is the fallback for modems whose HTTPS handshake .NET can't complete (it stalls
        // until timeout, e.g. on macOS) - those modems also serve /HNAP1/ over plain HTTP.
        foreach (var useHttps in SchemesToTry(context.CacheKey))
        {
            var baseUrl = BuildBaseUrl(context, useHttps);

            HnapSession? session;
            try
            {
                session = await LoginAsync(client, baseUrl, context, cancellationToken);
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Request stalled on this scheme (e.g. an HTTPS handshake .NET can't
                // finish); move on and try the next candidate.
                _logger.LogDebug("Motorola HNAP {Name}: {Scheme} attempt timed out, trying next scheme",
                    context.Name, useHttps ? "HTTPS" : "HTTP");
                continue;
            }

            if (session != null)
            {
                _sessions[context.CacheKey] = session;
                _useHttps[context.CacheKey] = useHttps;
                return new SessionInfo(session, baseUrl);
            }

            // The endpoint answered on this scheme but auth failed (lockout backoff is
            // now set). The scheme is correct, so remember it and stop - retrying the
            // other scheme would just burn another failed login against the lockout.
            if (_loginBackoffUntil.ContainsKey(context.CacheKey))
            {
                _useHttps[context.CacheKey] = useHttps;
                return null;
            }

            // Otherwise this scheme never reached the HNAP endpoint (e.g. an HTTP->HTTPS
            // redirect); fall through and try the next scheme.
        }

        // Nothing worked and no scheme was confirmed - drop any stale cached scheme so
        // the next attempt probes both again.
        _useHttps.TryRemove(context.CacheKey, out _);
        return null;
    }

    /// <summary>
    /// Schemes to attempt for this config: the cached one if known, otherwise HTTPS
    /// first (so modems already working over TLS are unchanged) then HTTP.
    /// </summary>
    private bool[] SchemesToTry(string cacheKey) =>
        _useHttps.TryGetValue(cacheKey, out var scheme) ? [scheme] : [true, false];

    /// <summary>
    /// Two-phase HNAP login: request challenge, derive keys, authenticate.
    /// </summary>
    private async Task<HnapSession?> LoginAsync(
        HttpClient client, string baseUrl, CmPollContext context, CancellationToken cancellationToken)
    {
        var endpoint = baseUrl + Hnap.Path;
        var username = context.Username ?? "admin";
        var password = context.Password ?? "";

        // Phase 1 is unauthenticated; clear cookies left from any prior attempt (e.g. a
        // different scheme on this reused client) so the challenge request is sent clean.
        client.DefaultRequestHeaders.Remove("Cookie");

        // Phase 1: request challenge
        using var phase1Response = await PostHnapAsync(
            client, endpoint, "Login", Hnap.UnauthenticatedKey, Hnap.LoginPayload("request", username, ""), cancellationToken);

        if (phase1Response == null || Hnap.ReadLogin(phase1Response) is not { } challengeReply)
            return null;

        if (challengeReply.Result == "FAILED")
        {
            _loginBackoffUntil[context.CacheKey] = DateTime.UtcNow + LoginFailureBackoff;
            _logger.LogWarning(
                "Motorola HNAP {Name}: login locked out. Wait 5 minutes before retrying", context.Name);
            return null;
        }

        if (challengeReply.PublicKey == null || challengeReply.ChallengeText == null)
            return null;

        // Phase 2: authenticate with the derived password; the uid cookie is optional here.
        var (privateKey, loginPassword) = Hnap.DeriveKeys(
            Hnap.Digest.Md5, challengeReply.PublicKey, password, challengeReply.ChallengeText);

        var session = new HnapSession(privateKey, challengeReply.Uid);
        ApplySessionCookies(client, session);

        using var phase2Response = await PostHnapAsync(
            client, endpoint, "Login", privateKey, Hnap.LoginPayload("login", username, loginPassword), cancellationToken);

        if (phase2Response == null || Hnap.ReadLogin(phase2Response) is not { } authReply)
            return null;

        // Firmware returns OK on success or OK_CHANGED when a password change is being
        // forced; both grant a valid session. FAILED/AUTH_FAIL count toward the modem's
        // 3-strike lockout, so back off before retrying.
        var authResult = authReply.Result;
        if (!Hnap.IsLoginAccepted(authResult))
        {
            _loginBackoffUntil[context.CacheKey] = DateTime.UtcNow + LoginFailureBackoff;
            _logger.LogWarning(
                "Motorola HNAP {Name}: login authentication failed (result: {Result}). " +
                "Suspending retries for {Minutes} minutes to avoid the modem's failed-login lockout",
                context.Name, authResult, LoginFailureBackoff.TotalMinutes);
            return null;
        }

        _loginBackoffUntil.TryRemove(context.CacheKey, out _);
        _logger.LogDebug("Motorola HNAP {Name}: logged in successfully", context.Name);
        return session;
    }

    /// <summary>
    /// Call GetMultipleHNAPs with the specified actions.
    /// All Motorola status actions must be called this way.
    /// </summary>
    private async Task<JsonDocument?> CallMultipleHnapsAsync(
        HttpClient client, string baseUrl, HnapSession session,
        string[] actions, CancellationToken cancellationToken)
    {
        var endpoint = baseUrl + Hnap.Path;

        // Each poll uses a fresh HttpClient, so re-apply the session cookies here
        // rather than relying on the client that performed the login.
        ApplySessionCookies(client, session);

        var response = await PostHnapAsync(
            client, endpoint, "GetMultipleHNAPs", session.PrivateKey, Hnap.MultiplePayload(actions), cancellationToken);

        if (response == null)
            return null;

        if (Hnap.IsMultipleOk(response, actions))
            return response;

        response.Dispose();
        return null;
    }

    private async Task<JsonDocument?> PostHnapAsync(
        HttpClient client, string endpoint, string action, string privateKey,
        object payload, CancellationToken cancellationToken)
    {
        var hnapAuth = Hnap.Auth(Hnap.Digest.Md5, action, privateKey);
        var soapAction = Hnap.SoapAction(action);

        var json = JsonSerializer.Serialize(payload);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Content = content;
        request.Headers.TryAddWithoutValidation("HNAP_AUTH", hnapAuth);
        request.Headers.TryAddWithoutValidation("SOAPAction", soapAction);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");

        try
        {
            var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug("HNAP POST {Action} returned {Status}", action, response.StatusCode);
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return JsonDocument.Parse(body);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogDebug(ex, "HNAP POST {Action} failed", action);
            return null;
        }
        catch (JsonException ex)
        {
            // A non-JSON response (e.g. an HTML error/redirect page from the wrong
            // scheme) means this isn't a working HNAP endpoint; treat it as a failed
            // call so scheme detection falls through to the next candidate.
            _logger.LogDebug(ex, "HNAP POST {Action} returned non-JSON body", action);
            return null;
        }
    }

    private async Task LogoutAsync(HttpClient client, string baseUrl, CancellationToken cancellationToken)
    {
        try
        {
            await client.GetAsync($"{baseUrl}/Logout.html", cancellationToken);
        }
        catch
        {
            // Logout is best-effort
        }
    }

    internal static CableModemStats ParseResponse(JsonDocument response, CmPollContext context)
    {
        var stats = new CableModemStats
        {
            Timestamp = DateTime.UtcNow,
            DeviceHost = context.Host,
            DeviceName = context.Name,
            DeviceModel = "Motorola",
        };

        if (!response.RootElement.TryGetProperty("GetMultipleHNAPsResponse", out _))
            return stats;

        Hnap.ParseDownstreamRows(Hnap.Field(response, "GetMotoStatusDownstreamChannelInfo", "MotoConnDownstreamChannel"), stats);
        Hnap.ParseUpstreamRows(Hnap.Field(response, "GetMotoStatusUpstreamChannelInfo", "MotoConnUpstreamChannel"), stats);

        if (DeviceModel(
                Hnap.Field(response, "GetMotoStatusSoftware", "StatusSoftwareSfVer"),
                Hnap.Field(response, "GetMotoStatusSoftware", "StatusSoftwareCustomerVer")) is { } model)
            stats.DeviceModel = model;

        return stats;
    }

    /// <summary>
    /// The model from the software versions, which start with it ("8611-19.2.18"). MB8611 firmware
    /// puts it in the SfVer field and an ISP label ("Prod_19.2_d31") in CustomerVer; MB8600 has it in
    /// both. Null when neither version is set.
    /// </summary>
    internal static string? DeviceModel(string? sfVer, string? customerVer)
    {
        foreach (var version in new[] { sfVer, customerVer })
        {
            if (version == null) continue;
            if (version.StartsWith("8611", StringComparison.Ordinal))
                return "Motorola MB8611";
            if (version.StartsWith("8600", StringComparison.Ordinal))
                return "Motorola MB8600";
        }

        return string.IsNullOrWhiteSpace(customerVer) ? null : $"Motorola ({customerVer.Split('-')[0]})";
    }

    internal static int CountChannels(JsonDocument response, string action, string channelKey) =>
        Hnap.CountRows(Hnap.Field(response, action, channelKey));

    /// <summary>
    /// Build the base URL for the given scheme. A user-specified non-default port is
    /// honored; otherwise the standard port for the scheme is used (80 for HTTP, 443
    /// for HTTPS). HTTPS is attempted first; HTTP is the fallback used when .NET cannot
    /// complete a modem's HTTPS handshake (it stalls until the request times out, even
    /// though the modem's TLS is otherwise standard and a browser connects fine). The
    /// HTML web UI redirects HTTP to HTTPS, but the /HNAP1/ endpoint answers over HTTP.
    /// </summary>
    internal static string BuildBaseUrl(CmPollContext context, bool useHttps)
    {
        if (useHttps)
        {
            var httpsPort = context.Port is > 0 and not 80 ? context.Port : 443;
            var httpsSuffix = httpsPort == 443 ? "" : $":{httpsPort}";
            return $"https://{context.Host}{httpsSuffix}";
        }

        var port = context.Port is > 0 and not 443 ? context.Port : 80;
        var portSuffix = port == 80 ? "" : $":{port}";
        return $"http://{context.Host}{portSuffix}";
    }

    private static void ApplySessionCookies(HttpClient client, HnapSession session)
    {
        // The modem expects PrivateKey and uid cookies
        var cookieValues = new List<string>();
        cookieValues.Add($"PrivateKey={session.PrivateKey}");
        if (session.Uid != null)
            cookieValues.Add($"uid={session.Uid}");

        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", string.Join("; ", cookieValues));
    }

    private HttpClient CreateHttpClient(IDeviceDialer dialer)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = DeviceHttp.Via(dialer),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            // Accept the modem's self-signed cert when the HTTPS fallback is used.
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            UseCookies = false,
            // Don't follow redirects: a modem that only serves its UI over HTTPS will
            // 301 an HTTP request, and following it would land on the HTTPS path .NET
            // may not be able to complete. A 301 instead reads as "wrong scheme" so
            // detection moves on to HTTPS.
            AllowAutoRedirect = false,
        };

        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(TimeoutSeconds),
            DefaultRequestHeaders =
            {
                { "Accept", "application/json" },
                { "Connection", "keep-alive" },
                { "Cache-Control", "no-cache" },
            },
        };
    }

    public void Dispose()
    {
        _sessions.Clear();
        _loginBackoffUntil.Clear();
        _useHttps.Clear();
    }

    private sealed record HnapSession(string PrivateKey, string? Uid);

    /// <summary>A logged-in session together with the base URL (scheme) that worked.</summary>
    private readonly record struct SessionInfo(HnapSession Session, string BaseUrl);
}
