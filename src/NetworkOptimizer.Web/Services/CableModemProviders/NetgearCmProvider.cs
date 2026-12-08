using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using NetworkOptimizer.Monitoring.Models;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Web.Services.Monitoring;

namespace NetworkOptimizer.Web.Services.CableModemProviders;

/// <summary>
/// Cable modem provider for Netgear DOCSIS modems. Scrapes the DocsisStatus status page and
/// parses downstream/upstream channel tables. One provider auto-detects across the family so a
/// user never has to know which page/auth their specific model uses. Confirmed against the
/// CM600, CM1000 (.asp) and CM700, CM2050V (.htm); other models are reached by the same
/// fallback without being individually verified.
///
/// Netgear is inconsistent about the page extension: some models serve
/// <c>DocsisStatus.asp</c> (e.g. CM600, CM1000) while others serve <c>DocsisStatus.htm</c>
/// (e.g. CM700, CM2050V) and return 404 for the .asp path. Model number does not reliably
/// predict which (CM600 and CM700 are both DOCSIS 3.0 yet differ), so the provider tries
/// the configured/default path and transparently falls back to the alternate extension.
///
/// Auth also varies. Most models gate the page behind HTTP Basic auth (the CM700, server
/// "NET-DK/1.0", additionally requires an anti-CSRF cookie it sets on the initial 401 to be
/// echoed back - the first request primes the cookie jar and FetchPageAsync retries once to
/// satisfy it). The CM2050V's .htm UI instead uses a form login: a GET to the root seeds an
/// <c>XSRF_TOKEN</c> cookie, credentials are POSTed to <c>/goform/Login</c>, and the session is
/// bound to the source IP. Newer CM1000 firmware (V7.01.01) gates its .asp page behind the Genie
/// login instead: <c>/GenieLogin.asp</c> carries a per-load <c>webToken</c>, credentials are
/// POSTed to <c>/goform/GenieLogin</c>, and the session is again bound to the source IP. The
/// fallback matrix tries Basic first (covers most models in one request) and the two form logins
/// last, remembering whichever works per config.
///
/// The pages also differ in how channel data is delivered: the .asp page renders the
/// downstream/upstream tables server-side, while the .htm page ships empty tables and a
/// JavaScript tagValueList that the browser expands client-side. The parser handles both - the
/// server-rendered tables first, then the tagValueList for any table left empty. The CM2050V's
/// .htm page carries four such tables: SC-QAM + OFDM downstream and ATDMA + OFDMA upstream, each
/// in its own Init function; all four are parsed.
/// </summary>
public sealed class NetgearCmProvider : ICableModemProvider
{
    /// <inheritdoc/>
    public string ProviderKey => "netgear";

    /// <inheritdoc/>
    public string DisplayName => "Netgear / Nighthawk CM (HTTP)";

    /// <inheritdoc/>
    public CmCredentialRequirement Credentials => CmCredentialRequirement.Optional;

    /// <inheritdoc/>
    public bool BlankUsernameMeansAdmin => false;

    private const string DefaultStatusPath = "/DocsisStatus.asp";
    private const string LoginPath = "/goform/Login";
    private const string GenieLoginPagePath = "/GenieLogin.asp";
    private const string GenieLoginDefaultAction = "/goform/GenieLogin";
    private const int TimeoutSeconds = 15;
    private const int MaxRetries = 3;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    // Some Netgear modems (e.g. CM600) allow only one web session at a time. When another
    // session is active, any page 302-redirects to MultiLogin.asp, which offers to log out
    // the existing session. These patterns pull the takeover token and RetailSessionId from
    // that page so polling can claim the session instead of failing.
    private static readonly Regex MultiLoginSessionRx =
        new(@"goform/MultiLogin\?session=([0-9A-Za-z]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RetailSessionRx =
        new("name=[\"']?RetailSessionId[\"']?\\s+value=[\"']?([0-9A-Za-z]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // CM700 (and similar) serve DocsisStatus.htm with empty channel tables that the browser
    // fills client-side from a JavaScript tagValueList: a leading channel count followed by
    // pipe-delimited per-channel fields. Capture the live single-quoted assignment for each
    // table; ParseTagValueTables strips the /* */ sample assignments first.
    private static readonly Regex BlockCommentRx = new(@"/\*.*?\*/", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex DsTagValueListRx =
        new(@"InitDsTableTagValue\s*\(\s*\)\s*\{.*?var\s+tagValueList\s*=\s*'([^']*)'",
            RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex UsTagValueListRx =
        new(@"InitUsTableTagValue\s*\(\s*\)\s*\{.*?var\s+tagValueList\s*=\s*'([^']*)'",
            RegexOptions.Singleline | RegexOptions.Compiled);
    // The CM2050V's .htm page carries two extra tables for the OFDM downstream and OFDMA
    // upstream channels, each in its own Init function. Anchoring on the distinct function
    // names keeps these separate from the SC-QAM/ATDMA tables above.
    private static readonly Regex DsOfdmTagValueListRx =
        new(@"InitDsOfdmTableTagValue\s*\(\s*\)\s*\{.*?var\s+tagValueList\s*=\s*'([^']*)'",
            RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex UsOfdmaTagValueListRx =
        new(@"InitUsOfdmaTableTagValue\s*\(\s*\)\s*\{.*?var\s+tagValueList\s*=\s*'([^']*)'",
            RegexOptions.Singleline | RegexOptions.Compiled);

    // The form-login page (.htm DOCSIS 3.1 models) bakes a per-load cache-buster id into its
    // form action (e.g. action="/goform/Login?id=1248795675"); we reuse it when present.
    private static readonly Regex LoginIdRx =
        new(@"goform/Login\?id=(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // NET-DK firmware (e.g. CM700) sets the anti-CSRF cookie on its initial 401. The raw-socket
    // fallback pulls it straight from the response bytes so a corrupted Set-Cookie header name
    // (the same byte-drop corruption that forces the raw path) can't hide it.
    private static readonly Regex XsrfCookieRx =
        new(@"XSRF_TOKEN=([^;\s]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// How an attempt authenticates to the status page.
    /// </summary>
    internal enum NetgearAuth
    {
        /// <summary>HTTP Basic (plus the CM700's anti-CSRF cookie and the CM600's MultiLogin takeover).</summary>
        Basic,

        /// <summary>The CM2050V's form login: POST to <c>/goform/Login</c>, served with the .htm page.</summary>
        FormLogin,

        /// <summary>The Genie form login (CM1000 V7.01.01): POST to <c>/goform/GenieLogin</c>, served with the .asp page.</summary>
        GenieLogin,
    }

    private readonly ILogger<NetgearCmProvider> _logger;

    /// <summary>
    /// Remembers the (status-page path, auth style) combination that last succeeded per
    /// CmConfiguration.Id so later polls go straight to it instead of re-probing the dead
    /// extension or wrong auth style every interval.
    /// </summary>
    private readonly ConcurrentDictionary<string, (string Path, NetgearAuth Auth)> _attemptCache = new();

    public NetgearCmProvider(ILogger<NetgearCmProvider> logger)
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
            _logger.LogWarning("Netgear CM poll requested but Host is empty (config {Id})", context.Id);
            return PollResult<CableModemStats>.Failed("No address is configured for this device.");
        }

        for (int attempt = 1; attempt <= MaxRetries; attempt++)
        {
            try
            {
                // Force the full path/credential matrix only on the final retry, so a cached
                // combo's transient blip recovers via the earlier retries without probing
                // (and logging) every other combo.
                var html = await FetchWithFallbackAsync(context, cancellationToken, fullMatrix: attempt == MaxRetries);
                if (html == null)
                {
                    _logger.LogWarning(
                        "Netgear CM at {Host} returned empty response (attempt {Attempt}/{Max})",
                        context.Host, attempt, MaxRetries);
                    if (attempt < MaxRetries)
                    {
                        await Task.Delay(RetryDelay, cancellationToken);
                        continue;
                    }
                    return PollResult<CableModemStats>.Failed($"No stats could be read from {context.Host}.");
                }

                var stats = ParseDocsisStatus(html, context);
                _logger.LogDebug(
                    "Netgear CM {Name} polled: {DsCount} DS channels, {UsCount} US channels",
                    context.Name, stats.DownstreamChannels.Count, stats.UpstreamChannels.Count);
                return PollResult<CableModemStats>.Ok(stats);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            // A refusal the login form states is not retried: another try only repeats it. Any
            // other 401 (a cached Basic or Genie combo) retries, so the final full matrix runs.
            catch (HttpRequestException ex) when (attempt < MaxRetries && ex is not SignInRefusedException)
            {
                _logger.LogDebug(
                    ex, "Transient error polling Netgear CM {Name} (attempt {Attempt}/{Max})",
                    context.Name, attempt, MaxRetries);
                await Task.Delay(RetryDelay, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error polling Netgear CM {Name} at {Host}", context.Name, context.Host);
                return PollResult<CableModemStats>.Failed(HttpFailureSummary.Describe(ex, context.Host));
            }
        }

        // Every retry is spent. The last attempt's own catch returns before this,
        // so reaching here means each one came back empty rather than throwing.
        return PollResult<CableModemStats>.Failed(
            $"No stats could be read from {context.Host}.");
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
            // A manual test should probe everything to find a working combo, so force the
            // full matrix regardless of any cached result.
            var html = await FetchWithFallbackAsync(context, cancellationToken, fullMatrix: true);
            if (html == null)
                return (false, "No response from cable modem");

            // Parse through the full pipeline so both the server-rendered table format
            // (.asp) and the JavaScript tagValueList format (.htm, e.g. CM700) are counted.
            var stats = ParseDocsisStatus(html, context);
            var dsCount = stats.DownstreamChannels.Count;
            var usCount = stats.UpstreamChannels.Count;

            if (dsCount == 0 && usCount == 0)
                return (false, "Connected but no DOCSIS channels found. Check the status page path.");

            return (true, $"Connected - {dsCount} downstream, {usCount} upstream channels detected");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            return (false, "Authentication failed - check username/password");
        }
        catch (Exception ex)
        {
            return (false, HttpFailureSummary.Describe(ex, context.Host));
        }
    }

    // Port 443 is HTTPS: the CM2000 and CM2500 firmware serve the web UI there.
    private static string BuildUrl(CmPollContext context, string path) => CmHttp.BaseUrl(context) + path;

    /// <summary>
    /// Fetch the DOCSIS status page, transparently falling back across both Netgear page
    /// extensions (.asp &lt;-&gt; .htm) AND auth styles (HTTP Basic, then the form logins for models
    /// that bind the web session to the source IP: POST to /goform/Login on the CM2050V, and to
    /// /goform/GenieLogin on CM1000 V7.01.01). Model number doesn't predict which combo a modem
    /// needs. A page is accepted only when it actually looks like a status page; a wrong combo
    /// that still returns HTTP 200 (e.g. a login/index page) advances to the next attempt, as
    /// does any HTTP/transport error. The last attempt's error propagates, so a
    /// genuine auth failure still surfaces. The winning combo is cached per config so later polls
    /// go straight to it.
    /// </summary>
    private async Task<string?> FetchWithFallbackAsync(
        CmPollContext context,
        CancellationToken cancellationToken,
        bool fullMatrix)
    {
        var attempts = ResolveAttempts(context, fullMatrix);
        var hasCreds = !string.IsNullOrEmpty(context.Username) && !string.IsNullOrEmpty(context.Password);

        for (int i = 0; i < attempts.Count; i++)
        {
            var (path, auth) = attempts[i];
            var url = BuildUrl(context, path);
            var isLast = i == attempts.Count - 1;
            try
            {
                var html = auth switch
                {
                    NetgearAuth.FormLogin => await FetchViaFormLoginAsync(url, context.Dialer, context.Username, context.Password, cancellationToken),
                    NetgearAuth.GenieLogin => await FetchViaGenieLoginAsync(url, context.Dialer, context.Username, context.Password, cancellationToken),
                    _ => await FetchPageAsync(url, context.Dialer, hasCreds ? context.Username : null, hasCreds ? context.Password : null, cancellationToken),
                };

                // Accept only a real DocsisStatus page. A wrong extension or auth style can still
                // return HTTP 200 with a login/index page (notably a Basic GET against a
                // form-login model), which must not be cached as the winning combo.
                if (IsStatusPage(html))
                {
                    if (context.Id > 0)
                        _attemptCache[context.CacheKey] = (path, auth);
                    return html;
                }

                if (isLast)
                    return html;

                _logger.LogDebug(
                    "Netgear CM {Name}: {Path} (auth={Auth}) returned a non-status page; trying next attempt",
                    context.Name, path, auth);
            }
            // A stated refusal ends the matrix: the modem that answered is a login-form model, so
            // no later path or auth style can succeed.
            catch (HttpRequestException ex) when (!isLast && ex is not SignInRefusedException)
            {
                // Advance on any HTTP status error (404/403/5xx) or transport error (connection
                // reset/closed, where StatusCode is null). Netgear firmware signals an
                // unavailable path inconsistently - the wrong extension 404s on some models and
                // closes the connection on others - so we don't gate on a specific code.
                _logger.LogDebug(
                    "Netgear CM {Name}: {Path} (auth={Auth}) failed ({Reason}); trying next attempt",
                    context.Name, path, auth,
                    ex.StatusCode is { } status ? $"HTTP {(int)status}" : ex.Message);
            }
        }

        return null;
    }

    /// <summary>
    /// Build the ordered list of (path, auth) attempts: the configured/default path and the
    /// alternate Netgear extension (.asp ↔ .htm) tried with HTTP Basic first (one request, covers
    /// most models), then the form logins for the models that need them: the CM2050V login on the
    /// .htm page and the Genie login on the .asp page. The login for the configured extension
    /// goes last, so when every attempt fails the error that surfaces is that model's. Form logins
    /// need credentials to POST, so they're only added when the config has them. The combo
    /// recorded as working for this config is moved to the front.
    /// </summary>
    internal List<(string Path, NetgearAuth Auth)> ResolveAttempts(CmPollContext context, bool fullMatrix)
    {
        var hasCreds = !string.IsNullOrEmpty(context.Username) && !string.IsNullOrEmpty(context.Password);

        // Fast path: a known-good combo is cached and we're not forcing a re-probe. Return only
        // that combo so a transient blip self-recovers on the next poll retry instead of probing
        // (and logging a 404 or connection error for) the wrong extension/auth. The poll loop
        // forces the full matrix on its final retry, so a combo that has genuinely stopped working
        // is still re-discovered.
        if (!fullMatrix && context.Id > 0 && _attemptCache.TryGetValue(context.CacheKey, out var cached))
            return new List<(string Path, NetgearAuth Auth)> { cached };

        var configured = string.IsNullOrWhiteSpace(context.StatusPagePath)
            ? DefaultStatusPath
            : context.StatusPagePath;

        var paths = new List<string> { configured };
        var alternate = AlternateNetgearPath(configured);
        if (alternate != null)
            paths.Add(alternate);

        // Basic-auth attempts first (the CM700 also wants an anti-CSRF cookie, primed in
        // FetchPageAsync). Then one form-login attempt per extension: /goform/Login on the .htm
        // page (CM2050V) and /goform/GenieLogin on the .asp page (CM1000 V7.01.01).
        var attempts = paths.Select(p => (Path: p, Auth: NetgearAuth.Basic)).ToList();
        if (hasCreds)
        {
            var logins = new List<(string Path, NetgearAuth Auth)>();
            var htmPath = paths.FirstOrDefault(p => p.EndsWith("DocsisStatus.htm", StringComparison.OrdinalIgnoreCase));
            if (htmPath != null)
                logins.Add((htmPath, NetgearAuth.FormLogin));
            var aspPath = paths.FirstOrDefault(p => p.EndsWith("DocsisStatus.asp", StringComparison.OrdinalIgnoreCase));
            // The Genie login runs over raw plain HTTP; no Genie firmware serves HTTPS.
            if (aspPath != null && BuildUrl(context, aspPath).StartsWith("http:", StringComparison.Ordinal))
                logins.Add((aspPath, NetgearAuth.GenieLogin));

            if (logins.Count == 2 && logins[0].Path == configured)
                logins.Reverse();
            attempts.AddRange(logins);
        }

        if (context.Id > 0 && _attemptCache.TryGetValue(context.CacheKey, out var lastGood))
        {
            var idx = attempts.FindIndex(a => a.Path == lastGood.Path && a.Auth == lastGood.Auth);
            if (idx > 0)
            {
                var item = attempts[idx];
                attempts.RemoveAt(idx);
                attempts.Insert(0, item);
            }
        }

        return attempts;
    }

    /// <summary>
    /// Returns the other Netgear DOCSIS status-page extension for a given path, or null if
    /// the path is not a recognized DocsisStatus page. CM600/CM1000 use <c>.asp</c>; CM700
    /// uses <c>.htm</c>, and model number does not reliably predict which.
    /// </summary>
    private static string? AlternateNetgearPath(string path)
    {
        if (path.EndsWith("DocsisStatus.asp", StringComparison.OrdinalIgnoreCase))
            return string.Concat(path.AsSpan(0, path.Length - 4), ".htm");
        if (path.EndsWith("DocsisStatus.htm", StringComparison.OrdinalIgnoreCase))
            return string.Concat(path.AsSpan(0, path.Length - 4), ".asp");
        return null;
    }

    /// <summary>
    /// True when a fetched page is a DocsisStatus page - either the server-rendered ds/us tables
    /// (.asp) or the client-side tagValueList Init functions (.htm) - rather than a login/index
    /// page returned when the wrong extension or auth style is tried. Both forms contain the
    /// "dsTable"/"usTable" token (as an element id, or inside InitDsTableTagValue/InitUsTableTagValue),
    /// which a login page does not.
    /// </summary>
    private static bool IsStatusPage(string? html) =>
        !string.IsNullOrEmpty(html)
        && (html.Contains("dsTable", StringComparison.OrdinalIgnoreCase)
            || html.Contains("usTable", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Fetch the status page via the form login observed on the CM2050V's .htm UI: GET the root
    /// to seed the <c>XSRF_TOKEN</c> cookie and reuse the form action's cache-buster id, POST the
    /// credentials to <c>/goform/Login</c>, then GET the status page on the same cookie jar. The
    /// modem binds the session to the source IP, so a single HttpClient/CookieContainer carries
    /// it across the three requests.
    /// </summary>
    private async Task<string?> FetchViaFormLoginAsync(
        string statusUrl,
        IDeviceDialer dialer,
        string? username,
        string? password,
        CancellationToken cancellationToken)
    {
        var baseUrl = new Uri(statusUrl).GetLeftPart(UriPartial.Authority);

        using var handler = new SocketsHttpHandler
        {
            ConnectCallback = DeviceHttp.Via(dialer),
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
            CookieContainer = new System.Net.CookieContainer(),
            UseCookies = true,
            AllowAutoRedirect = true,
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        };
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(TimeoutSeconds),
        };

        // Prime the XSRF_TOKEN cookie and reuse the form's cache-buster id. Non-fatal on failure -
        // we fall back to a generated id and rely on the cookie the POST itself would set.
        string? loginId = null;
        try
        {
            using var loginPage = await client.GetAsync($"{baseUrl}/", cancellationToken);
            if (loginPage.IsSuccessStatusCode)
            {
                var loginHtml = await loginPage.Content.ReadAsStringAsync(cancellationToken);
                var idMatch = LoginIdRx.Match(loginHtml);
                if (idMatch.Success)
                    loginId = idMatch.Groups[1].Value;
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogDebug(ex, "Netgear CM form login: could not pre-fetch login page at {BaseUrl}", baseUrl);
        }

        loginId ??= Random.Shared.Next(100_000_000, 999_999_999).ToString();

        var loginContent = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("loginName", username ?? "admin"),
            new KeyValuePair<string, string>("loginPassword", password ?? ""),
        });

        using (var loginResponse = await client.PostAsync($"{baseUrl}{LoginPath}?id={loginId}", loginContent, cancellationToken))
        {
            // Surface transport/HTTP errors (4xx/5xx) so the caller advances to the next combo.
            // Wrong credentials usually 200 back to the login page rather than erroring, so that
            // case isn't decided here - the status GET below plus the caller's IsStatusPage check
            // reject it.
            loginResponse.EnsureSuccessStatusCode();

            // The CM2000/CM2500/CM3000 answer every login with a 302: index.htm accepted,
            // Login.htm wrong password, ErrorMsg.htm a stale form id.
            var landed = loginResponse.RequestMessage?.RequestUri?.AbsolutePath ?? "";
            if (landed.EndsWith("/Login.htm", StringComparison.OrdinalIgnoreCase))
                throw new SignInRefusedException("The modem refused the username or password.");
            if (landed.EndsWith("/ErrorMsg.htm", StringComparison.OrdinalIgnoreCase))
                throw new HttpRequestException("The modem refused the login form.", null, System.Net.HttpStatusCode.Forbidden);
        }

        using var response = await client.GetAsync(statusUrl, cancellationToken);
        response.EnsureSuccessStatusCode();
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return string.IsNullOrWhiteSpace(content) ? null : content;
    }

    /// <summary>
    /// Fetch the status page via the Genie form login seen on CM1000 firmware V7.01.01. Every
    /// request is a raw HTTP/1.0 exchange (<see cref="LenientHttp"/>): the login answers with a
    /// 302 carrying bytes after its headers that strict clients reject. The modem sets no session
    /// cookie and binds the session to the source IP, so separate connections share it.
    /// <list type="number">
    /// <item>GET the status page. A session from an earlier poll may still be live, and then no
    /// login runs.</item>
    /// <item>GET <c>/GenieLogin.asp</c> and read its per-load <c>webToken</c> and form action. No
    /// Genie form means this is not a Genie model: the step-1 page is returned for the caller to
    /// reject.</item>
    /// <item>POST the credentials, then GET the status page again. If that is still not the status
    /// page, the modem refused the credentials, which surfaces as a 401.</item>
    /// </list>
    /// </summary>
    internal async Task<string?> FetchViaGenieLoginAsync(
        string statusUrl,
        IDeviceDialer dialer,
        string? username,
        string? password,
        CancellationToken cancellationToken)
    {
        var uri = new Uri(statusUrl);
        var host = uri.Host;
        var port = uri.Port > 0 ? uri.Port : 80;
        var statusPath = string.IsNullOrEmpty(uri.PathAndQuery) ? "/" : uri.PathAndQuery;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
        var ct = timeoutCts.Token;

        async Task<LenientHttp.RawHttpResponse> SendAsync(string method, string path, string? formBody)
        {
            var raw = await LenientHttp.RawHttpRequestAsync(
                dialer, host, port, method, path, authHeader: null, cookie: null, formBody, ct);
            // A connection closed or reset before any byte is a transport failure, not a page.
            if (raw.Length == 0)
                throw new HttpRequestException($"Netgear CM {method} {path} closed the connection without a response");
            return LenientHttp.ParseRawHttpResponse(raw, raw.Length);
        }

        try
        {
            var current = await SendAsync("GET", statusPath, null);
            if (current.StatusCode >= 400)
                throw RawStatusError(statusPath, current.StatusCode);
            if (current.StatusCode == 200 && IsStatusPage(current.Body))
                return current.Body;

            var loginPage = await SendAsync("GET", GenieLoginPagePath, null);
            if (loginPage.StatusCode != 200
                || !TryParseGenieLoginForm(loginPage.Body, out var action, out var webToken))
            {
                return string.IsNullOrWhiteSpace(current.Body) ? null : current.Body;
            }

            _logger.LogDebug("Netgear CM {Host}: signing in through the Genie login form", host);
            var form = string.Join("&",
                "loginUsername=" + Uri.EscapeDataString(username ?? ""),
                "loginPassword=" + Uri.EscapeDataString(password ?? ""),
                "login=1",
                "webToken=" + Uri.EscapeDataString(webToken));
            var actionPath = ResolveGenieAction(action);
            var loginResponse = await SendAsync("POST", actionPath, form);
            if (loginResponse.StatusCode >= 400)
                throw RawStatusError(actionPath, loginResponse.StatusCode);

            var after = await SendAsync("GET", statusPath, null);
            if (after.StatusCode >= 400)
                throw RawStatusError(statusPath, after.StatusCode);
            if (!IsStatusPage(after.Body))
            {
                throw new SignInRefusedException(
                    "Netgear CM Genie login did not open the status page; the credentials were refused");
            }

            return after.Body;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException($"Netgear CM Genie login at {host} timed out after {TimeoutSeconds}s");
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException)
        {
            throw new HttpRequestException($"Netgear CM Genie login at {host} failed: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Read the Genie login form: the <c>webToken</c> hidden input (its value is unquoted on the
    /// CM1000 and changes per page load) and the action of the form that holds it. Returns false
    /// when the page has no webToken, i.e. it is not a Genie login page.
    /// </summary>
    internal static bool TryParseGenieLoginForm(string? html, out string action, out string webToken)
    {
        action = GenieLoginDefaultAction;
        webToken = "";
        if (string.IsNullOrWhiteSpace(html))
            return false;

        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var tokenInput = doc.DocumentNode
            .SelectNodes("//input")
            ?.FirstOrDefault(n => string.Equals(n.GetAttributeValue("name", ""), "webToken", StringComparison.OrdinalIgnoreCase));
        // An unquoted value runs into a self-closing "/>", so strip that slash. A quoted value keeps
        // every character: a token may legitimately end in '/'.
        var valueAttr = tokenInput?.Attributes["value"];
        var value = valueAttr?.Value.Trim() ?? "";
        if (valueAttr?.QuoteType is AttributeValueQuote.None or AttributeValueQuote.WithoutValue)
            value = value.TrimEnd('/');
        if (string.IsNullOrEmpty(value))
            return false;
        webToken = value;

        // HtmlAgilityPack does not always nest inputs under an unclosed form, so take the form
        // that holds the input when it does, else the page's only Genie-looking form.
        var formNode = tokenInput!.Ancestors("form").FirstOrDefault()
            ?? doc.DocumentNode.SelectNodes("//form")?.FirstOrDefault(f =>
                f.GetAttributeValue("action", "").Contains("GenieLogin", StringComparison.OrdinalIgnoreCase));
        var formAction = formNode?.GetAttributeValue("action", "").Trim();
        if (!string.IsNullOrEmpty(formAction))
            action = formAction;

        return true;
    }

    /// <summary>
    /// Resolve a Genie form action (absolute path, relative path, or full URL) to the path and
    /// query to POST to, relative to the login page.
    /// </summary>
    internal static string ResolveGenieAction(string action)
    {
        var baseUri = new Uri("http://modem" + GenieLoginPagePath);
        return Uri.TryCreate(baseUri, action, out var resolved)
            ? resolved.PathAndQuery
            : GenieLoginDefaultAction;
    }

    private static HttpRequestException RawStatusError(string path, int status) =>
        new(
            $"Netgear CM raw fetch of {path} returned HTTP {status}",
            inner: null,
            statusCode: Enum.IsDefined(typeof(System.Net.HttpStatusCode), status)
                ? (System.Net.HttpStatusCode)status
                : null);

    /// <summary>
    /// Fetch a page, falling back to a lenient raw-socket reader when the modem returns a
    /// structurally malformed HTTP response that .NET's strict parser rejects. The NET-DK/1.0
    /// server on some Netgear modems (e.g. the CM700) intermittently drops the leading bytes of
    /// response header lines - "Content-Length" arrives as "ntent-Length", or a stray line loses
    /// its colon - which makes the HttpClient stack throw "Received an invalid header line" even
    /// though browsers parse the same bytes fine. There is no in-framework switch to relax that
    /// parsing (the old .NET Framework useUnsafeHeaderParsing has no modern HttpClient/
    /// SocketsHttpHandler equivalent - see dotnet/runtime#29927), so on exactly that failure we
    /// re-fetch over a raw connection from the dialer and parse the headers leniently. Modems that return RFC-compliant
    /// HTTP never throw it, so they never enter the raw path and are completely unaffected.
    /// </summary>
    private async Task<string?> FetchPageAsync(
        string url,
        IDeviceDialer dialer,
        string? username,
        string? password,
        CancellationToken cancellationToken)
    {
        try
        {
            return await FetchViaHttpClientAsync(url, dialer, username, password, cancellationToken);
        }
        // The raw reader speaks plain HTTP only.
        catch (HttpRequestException ex) when (LenientHttp.IsMalformedHttpResponse(ex) && url.StartsWith("http:", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug(
                ex, "Netgear CM {Url}: HttpClient rejected a malformed HTTP response; retrying via lenient raw-socket reader",
                url);
            return await FetchViaRawSocketAsync(url, dialer, username, password, cancellationToken);
        }
    }

    private async Task<string?> FetchViaHttpClientAsync(
        string url,
        IDeviceDialer dialer,
        string? username,
        string? password,
        CancellationToken cancellationToken)
    {
        // Follow redirects manually (AllowAutoRedirect = false) so the Basic auth header is
        // sent on EVERY hop. .NET drops the Authorization header when auto-following a
        // redirect, which breaks single-session modems (e.g. CM600) that 302 every page to
        // MultiLogin.asp when another session is active - the redirected request would 401.
        // The cookie jar keeps the session across the takeover (GET -> POST -> re-GET).
        using var handler = new SocketsHttpHandler
        {
            ConnectCallback = DeviceHttp.Via(dialer),
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
            CookieContainer = new System.Net.CookieContainer(),
            UseCookies = true,
            AllowAutoRedirect = false,
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        };
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(TimeoutSeconds),
        };

        if (!string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(password))
        {
            var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{username}:{password}"));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        }

        var response = await GetFollowingRedirectsAsync(client, url, cancellationToken);

        // Some Netgear modems (e.g. CM700, server "NET-DK/1.0") gate the status page behind HTTP
        // Basic auth AND an anti-CSRF cookie: the first request is answered with 401 plus
        // Set-Cookie: XSRF_TOKEN=..., and the Basic credentials are only accepted once that
        // cookie is echoed back. The first request primes the cookie jar (the CookieContainer
        // stores the cookie even on a 401), so retry once - the replayed XSRF_TOKEN now rides
        // along with the preemptive Basic header and the modem returns 200. Modems that don't
        // need this (e.g. CM600, which 200s/302s on the first request) never enter the retry.
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized
            && !string.IsNullOrEmpty(username)
            && handler.CookieContainer.GetCookies(new Uri(url)).Count > 0)
        {
            response.Dispose();
            response = await GetFollowingRedirectsAsync(client, url, cancellationToken);
        }

        response.EnsureSuccessStatusCode();
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        // If we landed on the single-session takeover page (rather than the status page),
        // claim the session and re-fetch. Modems without this behavior never hit this path,
        // so the normal flow is unchanged.
        if (IsMultiLoginPage(response.RequestMessage?.RequestUri, content))
        {
            if (await TryTakeOverSessionAsync(client, url, content, cancellationToken))
            {
                response = await GetFollowingRedirectsAsync(client, url, cancellationToken);
                response.EnsureSuccessStatusCode();
                content = await response.Content.ReadAsStringAsync(cancellationToken);
            }
        }

        return string.IsNullOrWhiteSpace(content) ? null : content;
    }

    /// <summary>
    /// GET a URL, following same-style redirects manually so the client's default headers
    /// (notably Basic auth) are re-sent on each hop - unlike HttpClient auto-redirect, which
    /// strips the Authorization header. Resolves relative Location values (e.g.
    /// "MultiLogin.asp"). Stops after a few hops to avoid loops.
    /// </summary>
    private static async Task<HttpResponseMessage> GetFollowingRedirectsAsync(
        HttpClient client,
        string url,
        CancellationToken cancellationToken)
    {
        var current = url;
        var response = await client.GetAsync(current, cancellationToken);

        for (int hop = 0; hop < 5
            && (int)response.StatusCode is >= 300 and < 400
            && response.Headers.Location != null; hop++)
        {
            var next = new Uri(new Uri(current), response.Headers.Location);
            response.Dispose();
            current = next.ToString();
            response = await client.GetAsync(current, cancellationToken);
        }

        return response;
    }

    /// <summary>
    /// True when a response is the Netgear single-session "MultiLogin" takeover page
    /// (another web session is active) rather than the requested status page.
    /// </summary>
    private static bool IsMultiLoginPage(Uri? finalUri, string content)
    {
        if (finalUri != null && finalUri.AbsolutePath.Contains("MultiLogin", StringComparison.OrdinalIgnoreCase))
            return true;
        return content.Contains("goform/MultiLogin", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Logs out the existing web session by POSTing the MultiLogin takeover form
    /// (<c>yes=yes&amp;Act=yes&amp;RetailSessionId=...</c> to
    /// <c>/goform/MultiLogin?session=...</c>). Returns true if the takeover was submitted.
    /// </summary>
    private async Task<bool> TryTakeOverSessionAsync(
        HttpClient client,
        string statusUrl,
        string multiLoginHtml,
        CancellationToken cancellationToken)
    {
        var sessionMatch = MultiLoginSessionRx.Match(multiLoginHtml);
        var retailMatch = RetailSessionRx.Match(multiLoginHtml);
        if (!sessionMatch.Success || !retailMatch.Success)
        {
            _logger.LogDebug("Netgear CM MultiLogin page seen but takeover tokens not found; cannot reclaim session");
            return false;
        }

        var authority = new Uri(statusUrl).GetLeftPart(UriPartial.Authority);
        var postUrl = $"{authority}/goform/MultiLogin?session={sessionMatch.Groups[1].Value}";
        var form = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("yes", "yes"),
            new KeyValuePair<string, string>("Act", "yes"),
            new KeyValuePair<string, string>("RetailSessionId", retailMatch.Groups[1].Value),
        });

        _logger.LogDebug("Netgear CM: another web session active; logging it out via MultiLogin to poll");
        var postResponse = await client.PostAsync(postUrl, form, cancellationToken);
        // The takeover POST returns a 302 redirect on success (we don't auto-follow it; the
        // caller re-fetches the status page). Treat any non-error status as accepted.
        return (int)postResponse.StatusCode < 400;
    }

    /// <summary>
    /// Fetch the status page over a raw connection from <paramref name="dialer"/> with a tolerant
    /// reader. Used only as a fallback when HttpClient rejects the modem's malformed HTTP (see
    /// <see cref="FetchPageAsync"/>). Replicates the NET-DK two-step HTTP Basic + anti-CSRF cookie
    /// handshake: the first GET primes the XSRF_TOKEN cookie the modem sets on its 401, and the
    /// second GET replays it alongside the preemptive Basic header. HTTP/1.0 with Connection: close
    /// keeps the response simple (no chunking, no keep-alive); the leniently parsed body is handed
    /// back to the normal parse pipeline. This path covers the Basic + XSRF modems (the only family
    /// observed to corrupt its HTTP); it does not re-implement the CM600 MultiLogin takeover, which
    /// runs on a different server that returns compliant HTTP and so never reaches here.
    /// </summary>
    internal async Task<string?> FetchViaRawSocketAsync(
        string url,
        IDeviceDialer dialer,
        string? username,
        string? password,
        CancellationToken cancellationToken)
    {
        var uri = new Uri(url);
        var host = uri.Host;
        var port = uri.Port > 0 ? uri.Port : 80;
        var pathAndQuery = string.IsNullOrEmpty(uri.PathAndQuery) ? "/" : uri.PathAndQuery;

        string? authHeader = null;
        if (!string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(password))
            authHeader = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes($"{username}:{password}"));

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
        var ct = timeoutCts.Token;

        try
        {
            // First request primes the XSRF_TOKEN cookie the NET-DK modem sets alongside its 401.
            var firstRaw = await LenientHttp.RawHttpGetAsync(dialer, host, port, pathAndQuery, authHeader, cookie: null, ct);
            var first = LenientHttp.ParseRawHttpResponse(firstRaw, firstRaw.Length);

            // Pull the cookie straight from the response header bytes so a corrupted Set-Cookie
            // header name can't hide it. Scope the search to the header region (not the body) so a
            // stray XSRF_TOKEN= occurrence in page content can't be mistaken for the real cookie.
            var (firstHeaderEnd, _) = LenientHttp.FindHeaderBodySplit(firstRaw, firstRaw.Length);
            var cookieMatch = XsrfCookieRx.Match(Encoding.Latin1.GetString(firstRaw, 0, firstHeaderEnd));
            var cookie = cookieMatch.Success ? "XSRF_TOKEN=" + cookieMatch.Groups[1].Value : null;

            // Replay the primed cookie unless the first request already returned the page. Gating on
            // "not 200" rather than "exactly 401" means a 401 whose status line was itself corrupted
            // (so it parsed as an unknown status) still gets the cookie retry instead of being
            // dropped - the presence of the anti-CSRF cookie is the real signal the modem wants it.
            var resp = first;
            if (cookie != null && first.StatusCode != 200)
            {
                var secondRaw = await LenientHttp.RawHttpGetAsync(dialer, host, port, pathAndQuery, authHeader, cookie, ct);
                resp = LenientHttp.ParseRawHttpResponse(secondRaw, secondRaw.Length);
            }

            if (resp.StatusCode >= 400)
                throw RawStatusError(pathAndQuery, resp.StatusCode);

            return string.IsNullOrWhiteSpace(resp.Body) ? null : resp.Body;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Our own timeout fired (not the caller's token); surface it as a transient HTTP error
            // so the poll loop's retry/fallback handling treats it like any other fetch failure.
            throw new HttpRequestException($"Netgear CM raw fetch of {pathAndQuery} timed out after {TimeoutSeconds}s");
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException)
        {
            throw new HttpRequestException($"Netgear CM raw fetch of {pathAndQuery} failed: {ex.Message}", ex);
        }
    }

    internal static CableModemStats ParseDocsisStatus(string html, CmPollContext context)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var stats = new CableModemStats
        {
            Timestamp = DateTime.UtcNow,
            DeviceHost = context.Host,
            DeviceName = context.Name,
            DeviceModel = "Netgear",
        };

        foreach (var row in ReadHeaderTable(doc, "dsTable"))
            stats.DownstreamChannels.Add(ReadDownstreamRow(row));
        foreach (var row in ReadHeaderTable(doc, "usTable"))
            stats.UpstreamChannels.Add(ReadUpstreamRow(row));

        // DOCSIS 3.1 tables: the .asp firmware renders them as d31dsTable/d31usTable, the .htm
        // firmware as dsOfdmTable/usOfdmaTable (usually empty there, filled by script below).
        // OFDM codeword counts run to the billions and would swamp the SC-QAM totals, so they
        // are left out, as on the script path.
        foreach (var row in ReadHeaderTable(doc, "d31dsTable").Concat(ReadHeaderTable(doc, "dsOfdmTable")))
        {
            var channel = ReadDownstreamRow(row);
            channel.Modulation = "OFDM";
            channel.Correctables = 0;
            channel.Uncorrectables = 0;
            stats.DownstreamChannels.Add(channel);
        }
        foreach (var row in ReadHeaderTable(doc, "d31usTable").Concat(ReadHeaderTable(doc, "usOfdmaTable")))
        {
            var channel = ReadUpstreamRow(row);
            channel.ChannelType = "OFDMA";
            stats.UpstreamChannels.Add(channel);
        }

        // Models that build the tables client-side (e.g. CM700 on DocsisStatus.htm) leave the
        // server-rendered tables empty, so fall back to the JavaScript tagValueList data.
        ParseTagValueTables(html, stats);

        return stats;
    }

    /// <summary>
    /// Read a table whose first row holds the column headers into one header-to-value map per
    /// data row. Rows whose cell count differs from the header row are skipped.
    /// </summary>
    private static List<Dictionary<string, string>> ReadHeaderTable(HtmlDocument doc, string id)
    {
        var result = new List<Dictionary<string, string>>();
        var rows = doc.DocumentNode.SelectSingleNode($"//table[@id='{id}']")?.SelectNodes(".//tr");
        if (rows is not { Count: >= 2 })
            return result;

        var headers = rows[0].SelectNodes(".//td | .//th")?.Select(c => NormalizeHeader(c.InnerText)).ToList() ?? new();
        for (int i = 1; i < rows.Count; i++)
        {
            var cells = rows[i].SelectNodes(".//td");
            if (cells == null || cells.Count != headers.Count)
                continue;

            var row = new Dictionary<string, string>();
            for (int j = 0; j < headers.Count; j++)
                row.TryAdd(headers[j], cells[j].InnerText.Trim());
            result.Add(row);
        }
        return result;
    }

    private static DsChannel ReadDownstreamRow(Dictionary<string, string> row)
    {
        var channel = new DsChannel();
        foreach (var (header, val) in row)
        {
            switch (header)
            {
                case "channel": if (channel.ChannelId == 0) channel.ChannelId = CmValues.ParseInt(val); break;
                case "channelid": channel.ChannelId = CmValues.ParseInt(val); break;
                case "lockstatus": channel.LockStatus = val; break;
                case "modulation": channel.Modulation = val; break;
                case "frequency": channel.Frequency = CmValues.ParseFrequencyHz(val); break;
                case "power": channel.Power = CmValues.ParseDouble(val); break;
                case "snr": case "snr/mer": channel.Snr = CmValues.ParseDouble(val); break;
                case "correctables": case "corrected": case "correctablecodewords": channel.Correctables = CmValues.ParseLong(val); break;
                case "uncorrectables": case "uncorrectablecodewords": channel.Uncorrectables = CmValues.ParseLong(val); break;
            }
        }
        return channel;
    }

    private static UsChannel ReadUpstreamRow(Dictionary<string, string> row)
    {
        var channel = new UsChannel();
        foreach (var (header, val) in row)
        {
            switch (header)
            {
                case "channel": if (channel.ChannelId == 0) channel.ChannelId = CmValues.ParseInt(val); break;
                case "channelid": channel.ChannelId = CmValues.ParseInt(val); break;
                case "lockstatus": channel.LockStatus = val; break;
                case "uschanneltype": case "channeltype": channel.ChannelType = val; break;
                // The .asp firmware heads the type column (ATDMA, TDMA) "Modulation".
                case "modulation": if (channel.ChannelType.Length == 0) channel.ChannelType = val; break;
                case "frequency": channel.Frequency = CmValues.ParseFrequencyHz(val); break;
                case "power": channel.Power = CmValues.ParseDouble(val); break;
                case "symbolrate": channel.SymbolRate = ParseSymbolRate(val); break;
            }
        }
        return channel;
    }

    /// <summary>
    /// Parse channel data from the JavaScript tagValueList assignments used by models that
    /// render the DOCSIS tables client-side (e.g. CM700). Only runs for tables the
    /// HtmlAgilityPack pass left empty, so it never overrides server-rendered data.
    /// </summary>
    private static void ParseTagValueTables(string html, CableModemStats stats)
    {
        // Each Init function keeps a sample assignment in a /* */ block ahead of the live one.
        html = BlockCommentRx.Replace(html, "");

        if (stats.DownstreamChannels.Count == 0)
        {
            var match = DsTagValueListRx.Match(html);
            if (match.Success)
            {
                // Per channel: Channel, Lock Status, Modulation, Channel ID, Frequency, Power,
                // SNR, and (on firmware that reports them) Correctables, UnCorrectables.
                foreach (var f in ChunkTagValues(match.Groups[1].Value))
                {
                    stats.DownstreamChannels.Add(new DsChannel
                    {
                        LockStatus = f[1],
                        Modulation = f[2],
                        ChannelId = CmValues.ParseInt(f[3]),
                        Frequency = CmValues.ParseFrequencyHz(f[4]),
                        Power = CmValues.ParseDouble(f[5]),
                        Snr = CmValues.ParseDouble(f[6]),
                        Correctables = f.Count > 7 ? CmValues.ParseLong(f[7]) : 0,
                        Uncorrectables = f.Count > 8 ? CmValues.ParseLong(f[8]) : 0,
                    });
                }
            }
        }

        if (stats.UpstreamChannels.Count == 0)
        {
            var match = UsTagValueListRx.Match(html);
            if (match.Success)
            {
                // Per channel: Channel, Lock Status, US Channel Type, Channel ID, Symbol Rate,
                // Frequency, Power.
                foreach (var f in ChunkTagValues(match.Groups[1].Value))
                {
                    stats.UpstreamChannels.Add(new UsChannel
                    {
                        LockStatus = f[1],
                        ChannelType = f[2],
                        ChannelId = CmValues.ParseInt(f[3]),
                        SymbolRate = ParseSymbolRate(f[4]),
                        Frequency = CmValues.ParseFrequencyHz(f[5]),
                        Power = CmValues.ParseDouble(f[6]),
                    });
                }
            }
        }

        // The CM2050V's .htm page carries two further tables - OFDM downstream and OFDMA upstream -
        // in their own Init functions. These are separate channels, so they're always appended
        // (a modem with these has its SC-QAM/ATDMA channels populated above already).
        var dsOfdm = DsOfdmTagValueListRx.Match(html);
        if (dsOfdm.Success && !stats.DownstreamChannels.Any(c => c.Modulation == "OFDM"))
        {
            // Per channel: Channel, Lock Status, Profile IDs, Channel ID, Frequency, Power, SNR/MER,
            // Active Subcarrier Range, Unerrored, Correctable, Uncorrectable codewords. The OFDM
            // codeword counts run to the billions and would swamp the SC-QAM correctable/
            // uncorrectable totals, so they are intentionally left out of the aggregates.
            foreach (var f in ChunkTagValues(dsOfdm.Groups[1].Value, minPerChannel: 7))
            {
                stats.DownstreamChannels.Add(new DsChannel
                {
                    LockStatus = f[1],
                    Modulation = "OFDM",
                    ChannelId = CmValues.ParseInt(f[3]),
                    Frequency = CmValues.ParseFrequencyHz(f[4]),
                    Power = CmValues.ParseDouble(f[5]),
                    Snr = CmValues.ParseDouble(f[6]),
                });
            }
        }

        var usOfdma = UsOfdmaTagValueListRx.Match(html);
        if (usOfdma.Success && !stats.UpstreamChannels.Any(c => c.ChannelType == "OFDMA"))
        {
            // Per channel: Channel, Lock Status, Profile IDs, Channel ID, Frequency, Power. OFDMA
            // has no fixed symbol rate.
            foreach (var f in ChunkTagValues(usOfdma.Groups[1].Value, minPerChannel: 6))
            {
                stats.UpstreamChannels.Add(new UsChannel
                {
                    LockStatus = f[1],
                    ChannelType = "OFDMA",
                    ChannelId = CmValues.ParseInt(f[3]),
                    Frequency = CmValues.ParseFrequencyHz(f[4]),
                    Power = CmValues.ParseDouble(f[5]),
                });
            }
        }
    }

    /// <summary>
    /// Split a Netgear tagValueList - a leading channel count followed by pipe-delimited
    /// per-channel fields - into one field list per channel. A trailing pipe leaves an empty
    /// token that is ignored. Returns nothing if the count is missing/invalid or the fields
    /// don't divide into per-channel groups of at least <paramref name="minPerChannel"/> columns
    /// (7 for the SC-QAM/ATDMA tables, fewer for the OFDMA upstream table).
    /// </summary>
    private static IEnumerable<List<string>> ChunkTagValues(string tagValueList, int minPerChannel = 7)
    {
        var tokens = tagValueList.Split('|');
        if (tokens.Length < 2 || !int.TryParse(tokens[0].Trim(), out var count) || count <= 0)
            yield break;

        var fields = tokens.Skip(1).ToList();
        while (fields.Count > 0 && string.IsNullOrEmpty(fields[^1]))
            fields.RemoveAt(fields.Count - 1);

        var perChannel = fields.Count / count;
        if (perChannel < minPerChannel)
            yield break;

        for (int c = 0; c < count; c++)
        {
            var start = c * perChannel;
            if (start + perChannel > fields.Count)
                yield break;
            // Trim each field to mirror the server-rendered path (InnerText.Trim()). Lock
            // status is matched exactly, so stray whitespace would otherwise zero out every
            // locked count and null the power/SNR averages.
            yield return fields.GetRange(start, perChannel).Select(f => f.Trim()).ToList();
        }
    }

    /// <summary>
    /// Normalize header text for matching: lowercase, strip whitespace, slashes, and non-alpha chars.
    /// E.g. "Lock Status" → "lockstatus", "SNR/MER" → "snr/mer", "Channel ID" → "channelid"
    /// </summary>
    private static string NormalizeHeader(string text)
    {
        return text.Trim().Replace(" ", "").Replace("\n", "").Replace("\r", "").ToLowerInvariant();
    }

    /// <summary>
    /// Parse symbol rate, stripping " Ksym/sec" suffix.
    /// </summary>
    private static long ParseSymbolRate(string text)
    {
        var cleaned = CmValues.StripUnits(text);
        return long.TryParse(cleaned, out var val) ? val : 0;
    }

    /// <summary>
    /// A login form's own refusal of the credentials (the form login landing on <c>/Login.htm</c>,
    /// or the Genie login that does not open the status page). Unlike any other 401 it is not
    /// retried and it ends the path/auth matrix.
    /// </summary>
    private sealed class SignInRefusedException(string message)
        : HttpRequestException(message, inner: null, statusCode: System.Net.HttpStatusCode.Unauthorized);
}
