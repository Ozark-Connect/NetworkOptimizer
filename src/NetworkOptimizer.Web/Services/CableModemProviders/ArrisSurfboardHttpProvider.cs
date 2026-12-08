using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using NetworkOptimizer.Monitoring.Models;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Web.Services.Monitoring;

namespace NetworkOptimizer.Web.Services.CableModemProviders;

/// <summary>
/// Cable modem provider for ARRIS Surfboard modems (SB8200, SB6183, SB6141, T25).
/// Supports the SB8200 over HTTPS (each firmware's sign-in, see <see cref="Sb8200SignIn"/>), the SB6183
/// simple page fetch (HTTP), and the SB6141's transposed signal page (HTTP, channels as columns).
/// Auto-detects model by trying SB8200 HTTPS first, then SB6183 HTTP, then SB6141 HTTP. The SB6141
/// step is gated on page content, and a detected SB6141 is remembered per config.
/// </summary>
public sealed class ArrisSurfboardHttpProvider : ICableModemProvider, IDisposable
{
    /// <inheritdoc/>
    public string ProviderKey => "arris-surfboard";

    /// <inheritdoc/>
    public string DisplayName => "ARRIS Surfboard (HTTP)";

    /// <inheritdoc/>
    public CmCredentialRequirement Credentials => CmCredentialRequirement.Optional;

    /// <inheritdoc/>
    public bool BlankUsernameMeansAdmin => false;

    private const string Sb8200StatusPath = "/cmconnectionstatus.html";
    private const string Sb8200PhpStatusPath = "/cmconnectionstatus.php";
    private const string Sb8200PhpLoginPath = "/actionHandler/ajaxSet_login.php";
    private const string Sb8200PhpLogoutPath = "/actionHandler/ajaxSet_logout.php";
    private const string Sb6183StatusPath = "/RgConnect.asp";
    private const string Sb6141SignalPath = "/cmSignalData.htm";
    private const string Sb6141IndexPath = "/indexData.htm";
    private const string Sb6141HelpPath = "/cmHelpData.htm";
    private const int TimeoutSeconds = 15;

    private static readonly Regex Sb6141ModelRx = new(@"Model Name:\s*([^<\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Sb6141FirmwareRx = new(@"Firmware Name:\s*([^<\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UpstreamModulationRx = new(@"(\d+)\s*-?\s*QAM|QPSK|BPSK", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ILogger<ArrisSurfboardHttpProvider> _logger;

    /// <summary>
    /// SB8200 sign-in styles, as each firmware's own login script does it. Every poll logs out, so
    /// a session never outlives its poll; only the style that worked is remembered.
    /// </summary>
    internal enum Sb8200SignIn
    {
        /// <summary>No sign-in: the status page is served as is.</summary>
        None,

        /// <summary>GET <c>?login_{base64}</c>; the body is a token sent back as <c>?ct_{token}</c>.</summary>
        UrlToken,

        /// <summary>GET <c>?{base64}</c>; the body is a token sent back as the <c>credential</c> cookie.</summary>
        CredentialCookie,

        /// <summary>
        /// The PHP firmware: PUT JSON to <c>/actionHandler/ajaxSet_login.php</c>; the <c>X-CSRF-Token</c>
        /// reply header goes back as <c>?ct_{token}</c> on <c>/cmconnectionstatus.php</c>, beside the
        /// PHPSESSID cookie. Its channel tables are filled only by the page's own <c>more=1</c> POST.
        /// </summary>
        PhpSession,

        /// <summary>
        /// The SB8200v3 AC01 firmware: an encrypted sign-in and XML channel tables over
        /// <c>/xml/getter.xml</c> (<see cref="ArrisSb8200Cbn"/>).
        /// </summary>
        Cbn,
    }

    /// <summary>What one SB8200 sign-in style found.</summary>
    internal enum Sb8200Outcome
    {
        /// <summary>Signed in (or needed no sign-in) and read the stats.</summary>
        Ok,

        /// <summary>The modem does not speak this style: a 404, no login page, no model, no token.</summary>
        NotThisFirmware,

        /// <summary>The modem stated that it refused the credentials.</summary>
        Refused,

        /// <summary>The modem stated that it locked sign-in after too many failed attempts.</summary>
        LockedOut,

        /// <summary>A transport failure, a timeout, or a 5xx: the modem said nothing about the credentials.</summary>
        Failed,
    }

    internal const string RefusedMessage = "The ARRIS modem rejected the sign-in. Check the username and password.";
    internal const string LockedOutMessage =
        "The ARRIS modem locked sign-in after too many failed attempts. Check the password, then try again later.";

    /// <summary>How long polls wait after a stated refusal before sending the same credentials again.</summary>
    internal static readonly TimeSpan RefusedHold = TimeSpan.FromMinutes(15);

    /// <summary>How long polls wait after the modem locked sign-in. The firmware does not state its lock time.</summary>
    internal static readonly TimeSpan LockedOutHold = TimeSpan.FromMinutes(60);

    /// <summary>Consecutive polls the remembered style may miss before the next poll detects the style again.</summary>
    internal const int RememberedStyleMaxMisses = 3;

    // The PHP firmware takes about ten seconds to answer its more=1 POST (capture: 10.2 s).
    private const int PhpChannelPostTimeoutSeconds = 45;

    private sealed record Sb8200Attempt(CableModemStats? Stats, Sb8200SignIn Style, Sb8200Outcome Outcome);

    private sealed record SignInHold(string CredentialHash, DateTimeOffset Until, string Message);

    /// <summary>The sign-in style that last worked or was refused, keyed by <see cref="CmPollContext.CacheKey"/>.</summary>
    private readonly ConcurrentDictionary<string, Sb8200SignIn> _sb8200Styles = new();

    /// <summary>Consecutive polls in which the remembered style missed, keyed by <see cref="CmPollContext.CacheKey"/>.</summary>
    private readonly ConcurrentDictionary<string, int> _sb8200StyleMisses = new();

    /// <summary>A stated refusal being held, keyed by <see cref="CmPollContext.CacheKey"/>.</summary>
    private readonly ConcurrentDictionary<string, SignInHold> _signInHolds = new();

    // Credentials each modem has accepted, and refusals of them since: one refusal of credentials
    // that worked is retried on the next poll, as a refusal can be passing (another session).
    private readonly ConcurrentDictionary<string, string> _acceptedCredentials = new();
    private readonly ConcurrentDictionary<string, int> _acceptedRefusals = new();

    private readonly TimeProvider _time;

    /// <summary>
    /// Configs whose modem served the SB6141 signal page, keyed by <see cref="CmPollContext.CacheKey"/>.
    /// Their polls go straight to the SB6141 pages and skip the SB8200 and SB6183 probes.
    /// </summary>
    private readonly ConcurrentDictionary<string, bool> _sb6141Configs = new();

    public ArrisSurfboardHttpProvider(ILogger<ArrisSurfboardHttpProvider> logger)
        : this(logger, TimeProvider.System)
    {
    }

    internal ArrisSurfboardHttpProvider(ILogger<ArrisSurfboardHttpProvider> logger, TimeProvider time)
    {
        _logger = logger;
        _time = time;
    }

    /// <inheritdoc/>
    public async Task<PollResult<CableModemStats>> PollAsync(
        CmPollContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(context.Host))
        {
            _logger.LogWarning("ARRIS Surfboard poll requested but Host is empty (config {Id})", context.Id);
            return PollResult<CableModemStats>.Failed("No address is configured for this device.");
        }

        // A stated refusal is held: the same credentials are not sent again until the hold ends.
        if (_signInHolds.TryGetValue(context.CacheKey, out var hold)
            && hold.CredentialHash == CredentialHash(context)
            && _time.GetUtcNow() < hold.Until)
        {
            return PollResult<CableModemStats>.Failed(hold.Message);
        }

        try
        {
            if (_sb6141Configs.ContainsKey(context.CacheKey))
            {
                var cached = await TrySb6141Async(context, cancellationToken);
                if (cached != null)
                    return PollResult<CableModemStats>.Ok(cached);

                _sb6141Configs.TryRemove(context.CacheKey, out _);
                _logger.LogDebug("ARRIS SB6141 {Name}: cached page format failed, re-detecting", context.Name);
            }

            // Try SB8200 (HTTPS with token auth) first
            var attempt = await TrySb8200Async(context, cancellationToken);
            if (attempt.Outcome is Sb8200Outcome.Refused or Sb8200Outcome.LockedOut)
            {
                // The modem answered as an SB8200, so the SB6183 and SB6141 fallbacks do not apply.
                return PollResult<CableModemStats>.Failed(HoldRefusal(context, attempt.Outcome));
            }

            if (attempt is { Outcome: Sb8200Outcome.Ok, Stats: { } } sb8200)
            {
                var stats = sb8200.Stats;
                _logger.LogDebug(
                    "ARRIS SB8200 {Name} polled: {DsCount} DS channels, {UsCount} US channels",
                    context.Name, stats.DownstreamChannels.Count, stats.UpstreamChannels.Count);

                // Logout to free the session
                if (UsesLogoutPage(sb8200.Style))
                    await LogoutAsync(context, cancellationToken);
                return PollResult<CableModemStats>.Ok(stats);
            }

            // Fall back to SB6183 (HTTP, no auth)
            CableModemStats? sb6183Stats = null;
            var html = await TrySb6183Async(context, cancellationToken);
            if (html != null)
            {
                // A Status Page Path set to the SB6141 signal page lands here; parse it by content.
                if (IsSb6141SignalPage(html))
                    return PollResult<CableModemStats>.Ok(await CompleteSb6141Async(html, context, cancellationToken));

                sb6183Stats = ParseSb6183(html, context);
                if (HasChannels(sb6183Stats))
                    return Sb6183Ok(sb6183Stats, context);
            }

            // An SB6183 page with no channels may be another model's 200 on an unknown path, so the
            // SB6141 gets a turn before that empty result is reported as before.
            var sb6141Stats = await TrySb6141Async(context, cancellationToken);
            if (sb6141Stats != null)
                return PollResult<CableModemStats>.Ok(sb6141Stats);

            if (sb6183Stats != null)
                return Sb6183Ok(sb6183Stats, context);

            _logger.LogWarning("ARRIS Surfboard {Name} at {Host}: SB8200, SB6183, and SB6141 fetch failed",
                context.Name, context.Host);
            return PollResult<CableModemStats>.Failed($"No stats could be read from {context.Host}.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error polling ARRIS Surfboard {Name} at {Host}", context.Name, context.Host);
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

        // Test Connection always sends the credentials: it clears any hold.
        _signInHolds.TryRemove(context.CacheKey, out _);

        try
        {
            // Try SB8200 first
            var attempt = await TrySb8200Async(context, cancellationToken);
            if (attempt.Outcome is Sb8200Outcome.Refused or Sb8200Outcome.LockedOut)
                return (false, HoldRefusal(context, attempt.Outcome));

            if (attempt is { Outcome: Sb8200Outcome.Ok, Stats: { } } sb8200)
            {
                if (sb8200.Style == Sb8200SignIn.None)
                    return (true, "Connected to ARRIS SB8200 (HTTPS)");
                if (UsesLogoutPage(sb8200.Style))
                    await LogoutAsync(context, cancellationToken);
                return (true, "Connected to ARRIS SB8200 (HTTPS with token auth)");
            }

            // Try SB6183
            var html = await TrySb6183Async(context, cancellationToken);
            if (html != null)
            {
                if (IsSb6141SignalPage(html))
                    return (true, "Connected to ARRIS SB6141 (HTTP)");
                if (HasChannels(ParseSb6183(html, context)))
                    return (true, "Connected to ARRIS SB6183 (HTTP)");
            }

            // Try SB6141, then report an SB6183 page without channels as before
            if (await TrySb6141Async(context, cancellationToken) != null)
                return (true, "Connected to ARRIS SB6141 (HTTP)");
            if (html != null)
                return (true, "Connected to ARRIS SB6183 (HTTP)");

            return (false, "Could not connect via HTTPS (SB8200) or HTTP (SB6183, SB6141). Check host and credentials.");
        }
        catch (Exception ex)
        {
            return (false, HttpFailureSummary.Describe(ex, context.Host));
        }
    }

    /// <summary>
    /// Attempt the SB8200 over HTTPS. A remembered style is the only one tried; after
    /// <see cref="RememberedStyleMaxMisses"/> consecutive misses it is forgotten. Without one, the page
    /// is tried without sign-in, then with each sign-in style, stopping at the first style that is not
    /// <see cref="Sb8200Outcome.NotThisFirmware"/>.
    /// </summary>
    private async Task<Sb8200Attempt> TrySb8200Async(CmPollContext context, CancellationToken cancellationToken)
    {
        var statusPath = string.IsNullOrWhiteSpace(context.StatusPagePath)
            ? Sb8200StatusPath
            : context.StatusPagePath;

        var port = context.Port > 0 ? context.Port : 443;
        var portSuffix = port == 443 ? "" : $":{port}";
        var baseUrl = $"https://{context.Host}{portSuffix}";
        var statusUrl = baseUrl + statusPath;

        // Once a firmware is identified, credentials are never sent in another firmware's style.
        var remembered = _sb8200Styles.TryGetValue(context.CacheKey, out var known);
        var styles = remembered
            ? new List<Sb8200SignIn> { known }
            : new List<Sb8200SignIn>
            {
                Sb8200SignIn.None, Sb8200SignIn.UrlToken, Sb8200SignIn.CredentialCookie, Sb8200SignIn.PhpSession, Sb8200SignIn.Cbn,
            };

        var attempt = new Sb8200Attempt(null, styles[0], Sb8200Outcome.NotThisFirmware);
        foreach (var style in styles)
        {
            attempt = await TryStyleAsync(style, baseUrl, statusPath, statusUrl, context, cancellationToken);
            if (attempt.Outcome != Sb8200Outcome.NotThisFirmware)
                break;
        }

        if (attempt.Outcome is Sb8200Outcome.Ok or Sb8200Outcome.Refused or Sb8200Outcome.LockedOut)
        {
            if (context.Id > 0)
                _sb8200Styles[context.CacheKey] = attempt.Style;
            _sb8200StyleMisses.TryRemove(context.CacheKey, out _);
            if (attempt.Outcome == Sb8200Outcome.Ok)
            {
                _signInHolds.TryRemove(context.CacheKey, out _);
                _acceptedCredentials[context.CacheKey] = CredentialHash(context);
                _acceptedRefusals.TryRemove(context.CacheKey, out _);
            }
        }
        else if (remembered && _sb8200StyleMisses.AddOrUpdate(context.CacheKey, 1, (_, n) => n + 1) >= RememberedStyleMaxMisses)
        {
            _sb8200Styles.TryRemove(context.CacheKey, out _);
            _sb8200StyleMisses.TryRemove(context.CacheKey, out _);
            _logger.LogDebug("ARRIS SB8200 {Name}: the remembered sign-in style missed {Count} polls; detecting again",
                context.Name, RememberedStyleMaxMisses);
        }

        return attempt;
    }

    /// <summary>One sign-in style, with a fresh cookie jar so one style's cookies never reach the next.</summary>
    private async Task<Sb8200Attempt> TryStyleAsync(
        Sb8200SignIn style, string baseUrl, string statusPath, string statusUrl,
        CmPollContext context, CancellationToken cancellationToken)
    {
        var cookies = new CookieContainer();
        using var client = CreateHttpClient(context.Dialer, ignoreSslErrors: true, cookies,
            style == Sb8200SignIn.PhpSession ? PhpChannelPostTimeoutSeconds : TimeoutSeconds);
        try
        {
            if (style == Sb8200SignIn.Cbn)
            {
                var (cbnStats, cbnOutcome) = await ArrisSb8200Cbn.PollAsync(client, cookies, baseUrl, context, _logger, cancellationToken);
                return new(cbnStats, style, cbnOutcome);
            }

            var (html, outcome) = style == Sb8200SignIn.PhpSession
                ? await FetchSb8200PhpAsync(client, baseUrl, statusPath, context, cancellationToken)
                : await FetchSb8200Async(client, cookies, statusUrl, style, context, cancellationToken);
            if (html == null)
                return new(null, style, outcome);

            var stats = ParseSb8200(html, context);
            // Without sign-in, an auth firmware may serve the page shell with no channel rows.
            if (style == Sb8200SignIn.None && !HasChannels(stats))
                return new(null, style, Sb8200Outcome.NotThisFirmware);
            return new(stats, style, Sb8200Outcome.Ok);
        }
        catch (Exception ex) when (ex is HttpRequestException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // No HTTPS here (an SB6183 or SB6141), or a timeout: the other styles would fail the same way.
            _logger.LogDebug(ex, "ARRIS SB8200 request failed for {Host}", context.Host);
            return new(null, style, Sb8200Outcome.Failed);
        }
    }

    /// <summary>A non-success reply that states nothing about the credentials: a 5xx is a failure, anything else another firmware.</summary>
    internal static Sb8200Outcome MissFor(HttpStatusCode status) =>
        (int)status >= 500 ? Sb8200Outcome.Failed : Sb8200Outcome.NotThisFirmware;

    /// <summary>Hold a stated refusal for this modem and these credentials, and return its message.</summary>
    private string HoldRefusal(CmPollContext context, Sb8200Outcome outcome)
    {
        var (length, message) = outcome == Sb8200Outcome.LockedOut
            ? (LockedOutHold, LockedOutMessage)
            : (RefusedHold, RefusedMessage);

        // A lockout always holds. A first refusal of credentials the modem has accepted does not.
        if (outcome == Sb8200Outcome.Refused
            && _acceptedCredentials.TryGetValue(context.CacheKey, out var accepted)
            && accepted == CredentialHash(context)
            && _acceptedRefusals.AddOrUpdate(context.CacheKey, 1, (_, n) => n + 1) == 1)
        {
            _logger.LogWarning("ARRIS SB8200 {Name} at {Host}: {Message} These credentials worked before, so the next poll signs in again.",
                context.Name, context.Host, message);
            return message;
        }

        _signInHolds[context.CacheKey] = new SignInHold(CredentialHash(context), _time.GetUtcNow() + length, message);
        _logger.LogWarning("ARRIS SB8200 {Name} at {Host}: {Message} Not signing in again for {Minutes} minutes.",
            context.Name, context.Host, message, length.TotalMinutes);
        return message;
    }

    private static string CredentialHash(CmPollContext context) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes($"{context.Username ?? "admin"}\n{context.Password ?? ""}")));

    /// <summary>
    /// Sign in with <paramref name="style"/> and fetch the status page. Returns the page, or null and
    /// why when the sign-in or the fetch fails or the modem answers with its login page.
    /// </summary>
    private async Task<(string? Html, Sb8200Outcome Outcome)> FetchSb8200Async(
        HttpClient client, CookieContainer cookies, string statusUrl, Sb8200SignIn style,
        CmPollContext context, CancellationToken cancellationToken)
    {
        var url = statusUrl;
        if (style != Sb8200SignIn.None)
        {
            var (token, signIn) = await AuthenticateAsync(client, statusUrl, style, context, cancellationToken);
            if (token == null)
                return (null, signIn);

            if (style == Sb8200SignIn.UrlToken)
            {
                url = $"{statusUrl}?ct_{token}";
            }
            else
            {
                try
                {
                    cookies.Add(new Uri(statusUrl), new Cookie("credential", token));
                }
                catch (CookieException)
                {
                    return (null, Sb8200Outcome.NotThisFirmware);
                }
            }
        }

        using var response = await client.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return (null, MissFor(response.StatusCode));

        var html = await response.Content.ReadAsStringAsync(cancellationToken);
        return string.IsNullOrWhiteSpace(html) || IsAuthPage(html)
            ? (null, Sb8200Outcome.NotThisFirmware)
            : (html, Sb8200Outcome.Ok);
    }

    /// <summary>
    /// The PHP firmware, as its login script and status page do it: PUT the credentials, GET the
    /// status page with the token, POST <c>more=1</c> when its tables are empty, then log out in the
    /// same session. Every request but the <c>more=1</c> POST keeps the 15 s timeout.
    /// </summary>
    private async Task<(string? Html, Sb8200Outcome Outcome)> FetchSb8200PhpAsync(
        HttpClient client, string baseUrl, string statusPath, CmPollContext context, CancellationToken cancellationToken)
    {
        using var shortCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        shortCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));

        var (token, signIn) = await AuthenticatePhpAsync(client, baseUrl, context, shortCts.Token);
        if (token == null)
            return (null, signIn);

        try
        {
            // A Status Page Path set for the .html firmware does not apply here.
            var path = statusPath.EndsWith(".php", StringComparison.OrdinalIgnoreCase) ? statusPath : Sb8200PhpStatusPath;
            var url = $"{baseUrl}{path}?ct_{token}";

            string html;
            using (var response = await client.GetAsync(url, shortCts.Token))
            {
                if (!response.IsSuccessStatusCode)
                    return (null, MissFor(response.StatusCode));
                html = await response.Content.ReadAsStringAsync(shortCts.Token);
            }

            if (!HasChannels(ParseSb8200(html, context)))
            {
                // The page's "Show Downstream and Upstream Channel status" form; the firmware takes
                // about ten seconds to answer it, so it runs on the client's longer timeout.
                using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["more"] = "1",
                    ["submit"] = "Please wait for a few seconds...",
                });
                using var response = await client.PostAsync(url, form, cancellationToken);
                if (!response.IsSuccessStatusCode)
                    return (null, MissFor(response.StatusCode));
                html = await response.Content.ReadAsStringAsync(cancellationToken);
            }

            return string.IsNullOrWhiteSpace(html) || IsAuthPage(html)
                ? (null, Sb8200Outcome.NotThisFirmware)
                : (html, Sb8200Outcome.Ok);
        }
        finally
        {
            using var logoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            logoutCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
            try
            {
                await LogoutPhpAsync(client, baseUrl, logoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Logout is best-effort
            }
        }
    }

    /// <summary>
    /// PHP firmware sign-in: PUT JSON <c>{username, password, ipAddress}</c>. The token is the
    /// <c>X-CSRF-Token</c> reply header; the firmware answers a wrong password with 409.
    /// </summary>
    private async Task<(string? Token, Sb8200Outcome Outcome)> AuthenticatePhpAsync(
        HttpClient client, string baseUrl, CmPollContext context, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(new
        {
            username = context.Username ?? "admin",
            password = context.Password ?? "",
            ipAddress = context.Host,
        });

        using var request = new HttpRequestMessage(HttpMethod.Put, baseUrl + Sb8200PhpLoginPath)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");

        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogDebug("ARRIS SB8200 sign-in (PhpSession) returned {Status} for {Host}",
                response.StatusCode, context.Host);
            return (null, response.StatusCode == HttpStatusCode.Conflict ? Sb8200Outcome.Refused : MissFor(response.StatusCode));
        }

        var token = response.Headers.TryGetValues("X-CSRF-Token", out var values) ? values.FirstOrDefault()?.Trim() : null;
        if (string.IsNullOrEmpty(token) || !IsBareToken(token))
        {
            _logger.LogDebug("ARRIS SB8200 sign-in (PhpSession) returned no token for {Host}", context.Host);
            return (null, Sb8200Outcome.NotThisFirmware);
        }

        return (token, Sb8200Outcome.Ok);
    }

    /// <summary>PHP firmware logout, in the signed-in session. Best-effort.</summary>
    private static async Task LogoutPhpAsync(HttpClient client, string baseUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, baseUrl + Sb8200PhpLogoutPath)
            {
                Content = new StringContent("{\"DoLogOut\":1}", Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            using var _ = await client.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // Logout is best-effort
        }
    }

    /// <summary>The styles whose session ends with a GET of <c>/logout.html</c>.</summary>
    private static bool UsesLogoutPage(Sb8200SignIn style) =>
        style is Sb8200SignIn.UrlToken or Sb8200SignIn.CredentialCookie;

    /// <summary>A session token: 1-256 characters, no whitespace, no markup.</summary>
    private static bool IsBareToken(string token) =>
        token.Length is > 0 and <= 256 && !token.Any(c => char.IsWhiteSpace(c) || c == '<');

    /// <summary>
    /// Attempt SB6183 fetch via plain HTTP (no auth required).
    /// </summary>
    private async Task<string?> TrySb6183Async(CmPollContext context, CancellationToken cancellationToken)
    {
        var statusPath = string.IsNullOrWhiteSpace(context.StatusPagePath)
            ? Sb6183StatusPath
            : context.StatusPagePath;

        var port = context.Port > 0 ? context.Port : 80;
        var portSuffix = port == 80 ? "" : $":{port}";
        var url = $"http://{context.Host}{portSuffix}{statusPath}";

        try
        {
            using var client = CreateHttpClient(context.Dialer, ignoreSslErrors: false);
            var response = await client.GetAsync(url, cancellationToken);

            if (!response.IsSuccessStatusCode)
                return null;

            var html = await response.Content.ReadAsStringAsync(cancellationToken);
            return string.IsNullOrWhiteSpace(html) ? null : html;
        }
        catch (HttpRequestException)
        {
            // Expected when host doesn't support plain HTTP
            return null;
        }
    }

    private PollResult<CableModemStats> Sb6183Ok(CableModemStats stats, CmPollContext context)
    {
        _logger.LogDebug(
            "ARRIS SB6183 {Name} polled: {DsCount} DS channels, {UsCount} US channels",
            context.Name, stats.DownstreamChannels.Count, stats.UpstreamChannels.Count);
        return PollResult<CableModemStats>.Ok(stats);
    }

    private static bool HasChannels(CableModemStats stats) =>
        stats.DownstreamChannels.Count > 0 || stats.UpstreamChannels.Count > 0;

    /// <summary>
    /// Attempt the SB6141 (HTTP, no auth): fetch <c>/cmSignalData.htm</c> and accept it only when it is
    /// the SB6141 signal page. Returns the parsed stats, or null when this is not an SB6141.
    /// </summary>
    private async Task<CableModemStats?> TrySb6141Async(CmPollContext context, CancellationToken cancellationToken)
    {
        string? html;
        try
        {
            html = await FetchSb6141PageAsync(context, Sb6141SignalPath, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogDebug(ex, "ARRIS SB6141 signal page fetch failed for {Host}", context.Host);
            return null;
        }

        if (html == null || !IsSb6141SignalPage(html))
            return null;

        return await CompleteSb6141Async(html, context, cancellationToken);
    }

    /// <summary>
    /// Read the SB6141's status and help pages to go with an already fetched signal page, parse all
    /// three, and remember the format for this config. The two extra pages are optional.
    /// </summary>
    private async Task<CableModemStats> CompleteSb6141Async(
        string signalHtml, CmPollContext context, CancellationToken cancellationToken)
    {
        var indexHtml = await TryFetchOptionalSb6141PageAsync(context, Sb6141IndexPath, cancellationToken);
        var helpHtml = await TryFetchOptionalSb6141PageAsync(context, Sb6141HelpPath, cancellationToken);

        var stats = ParseSb6141(signalHtml, indexHtml, helpHtml, context);
        if (context.Id > 0)
            _sb6141Configs[context.CacheKey] = true;

        _logger.LogDebug(
            "ARRIS SB6141 {Name} polled: {DsCount} DS channels, {UsCount} US channels",
            context.Name, stats.DownstreamChannels.Count, stats.UpstreamChannels.Count);
        return stats;
    }

    private async Task<string?> TryFetchOptionalSb6141PageAsync(
        CmPollContext context, string path, CancellationToken cancellationToken)
    {
        try
        {
            return await FetchSb6141PageAsync(context, path, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogDebug(ex, "ARRIS SB6141 {Path} fetch failed for {Host}; continuing without it", path, context.Host);
            return null;
        }
    }

    /// <summary>
    /// GET one SB6141 page over plain HTTP. Its NET-DK/1.0 server is the one that corrupts header
    /// lines on the Netgear CM700, so a response HttpClient rejects as malformed is re-read through
    /// <see cref="LenientHttp"/>. Returns null on a non-success status or an empty body.
    /// </summary>
    private async Task<string?> FetchSb6141PageAsync(CmPollContext context, string path, CancellationToken cancellationToken)
    {
        var port = context.Port > 0 ? context.Port : 80;
        var portSuffix = port == 80 ? "" : $":{port}";
        var url = $"http://{context.Host}{portSuffix}{path}";

        try
        {
            using var client = CreateHttpClient(context.Dialer, ignoreSslErrors: false);
            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return null;

            var html = await response.Content.ReadAsStringAsync(cancellationToken);
            return string.IsNullOrWhiteSpace(html) ? null : html;
        }
        catch (HttpRequestException ex) when (LenientHttp.IsMalformedHttpResponse(ex))
        {
            _logger.LogDebug(ex, "ARRIS SB6141 {Url}: malformed HTTP response; retrying via lenient raw-socket reader", url);
            return await FetchSb6141PageRawAsync(context.Dialer, context.Host, port, path, cancellationToken);
        }
    }

    private static async Task<string?> FetchSb6141PageRawAsync(
        IDeviceDialer dialer, string host, int port, string path, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));

        try
        {
            var raw = await LenientHttp.RawHttpGetAsync(dialer, host, port, path, authHeader: null, cookie: null, timeoutCts.Token);
            var response = LenientHttp.ParseRawHttpResponse(raw, raw.Length);
            if (response.StatusCode is < 200 or >= 300)
                return null;
            return string.IsNullOrWhiteSpace(response.Body) ? null : response.Body;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException($"ARRIS SB6141 raw fetch of {path} timed out after {TimeoutSeconds}s");
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException)
        {
            throw new HttpRequestException($"ARRIS SB6141 raw fetch of {path} failed: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// True when a page is the SB6141 signal page: transposed tables headed "Bonding Channel Value"
    /// plus the separate "Signal Stats (Codewords)" table. Both are required so a page from another
    /// model is never diverted to this parser.
    /// </summary>
    internal static bool IsSb6141SignalPage(string html) =>
        html.Contains("Bonding Channel Value", StringComparison.OrdinalIgnoreCase)
        && html.Contains("Signal Stats (Codewords)", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// SB8200 sign-in: GET the status URL with base64 <c>user:password</c> as the query (after
    /// <c>login_</c> for <see cref="Sb8200SignIn.UrlToken"/>) and as a Basic auth header. The body is
    /// the session token; anything that is not a bare token (empty, or a page) is a failed sign-in.
    /// No capture of these firmwares holds a refused sign-in, so no reply here counts as a stated
    /// refusal: a miss moves on to the next style as before.
    /// </summary>
    private async Task<(string? Token, Sb8200Outcome Outcome)> AuthenticateAsync(
        HttpClient client,
        string statusUrl,
        Sb8200SignIn style,
        CmPollContext context,
        CancellationToken cancellationToken)
    {
        var username = context.Username ?? "admin";
        var password = context.Password ?? "";
        var base64Creds = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));

        var loginUrl = style == Sb8200SignIn.UrlToken ? $"{statusUrl}?login_{base64Creds}" : $"{statusUrl}?{base64Creds}";

        using var request = new HttpRequestMessage(HttpMethod.Get, loginUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", base64Creds);

        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogDebug("ARRIS SB8200 sign-in ({Style}) returned {Status} for {Host}",
                style, response.StatusCode, context.Host);
            return (null, MissFor(response.StatusCode));
        }

        var token = (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();
        if (!IsBareToken(token))
        {
            _logger.LogDebug("ARRIS SB8200 sign-in ({Style}) returned no token for {Host}", style, context.Host);
            return (null, Sb8200Outcome.NotThisFirmware);
        }

        return (token, Sb8200Outcome.Ok);
    }

    /// <summary>
    /// Logout after polling to free the session slot on the modem.
    /// </summary>
    private async Task LogoutAsync(CmPollContext context, CancellationToken cancellationToken)
    {
        var port = context.Port > 0 ? context.Port : 443;
        var portSuffix = port == 443 ? "" : $":{port}";
        var logoutUrl = $"https://{context.Host}{portSuffix}/logout.html";

        try
        {
            using var client = CreateHttpClient(context.Dialer, ignoreSslErrors: true);
            await client.GetAsync(logoutUrl, cancellationToken);
        }
        catch
        {
            // Logout is best-effort
        }
    }

    /// <summary>
    /// Detect if the response is an auth/login page rather than the status data.
    /// SB8200 shows "Password:" text when auth is required.
    /// </summary>
    private static bool IsAuthPage(string html)
    {
        return html.Contains("Password:", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parse SB8200 HTML. DS table is the second table, US table is the third.
    /// The HTML often contains malformed extra &lt;/tr&gt; tags after "Bonded Channels" text.
    /// </summary>
    internal CableModemStats ParseSb8200(string html, CmPollContext context)
    {
        // Fix malformed HTML: strip extra </tr> after "Bonded Channels"
        html = FixMalformedHtml(html);

        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var stats = new CableModemStats
        {
            Timestamp = DateTime.UtcNow,
            DeviceHost = context.Host,
            DeviceName = context.Name,
            DeviceModel = "ARRIS SB8200",
        };

        var tables = doc.DocumentNode.SelectNodes("//table");
        if (tables == null || tables.Count < 3)
        {
            _logger.LogDebug("ARRIS SB8200 {Name}: expected 3+ tables, found {Count}",
                context.Name, tables?.Count ?? 0);
            return stats;
        }

        // SB8200: tables[1] = downstream, tables[2] = upstream
        ParseDownstreamTable(tables[1], stats);
        ParseUpstreamTable(tables[2], stats);

        return stats;
    }

    /// <summary>
    /// Parse SB6183 HTML. DS table is the third table, US table is the fourth.
    /// </summary>
    internal CableModemStats ParseSb6183(string html, CmPollContext context)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var stats = new CableModemStats
        {
            Timestamp = DateTime.UtcNow,
            DeviceHost = context.Host,
            DeviceName = context.Name,
            DeviceModel = "ARRIS SB6183",
        };

        var tables = doc.DocumentNode.SelectNodes("//table");
        if (tables == null || tables.Count < 4)
        {
            _logger.LogDebug("ARRIS SB6183 {Name}: expected 4+ tables, found {Count}",
                context.Name, tables?.Count ?? 0);
            return stats;
        }

        // SB6183: tables[2] = downstream, tables[3] = upstream
        ParseDownstreamTable(tables[2], stats);
        ParseUpstreamTable(tables[3], stats);

        return stats;
    }

    /// <summary>
    /// Parse the SB6141 pages. <c>/cmSignalData.htm</c> holds three transposed tables (Downstream,
    /// Upstream, Signal Stats (Codewords)) with one channel per column. <c>/indexData.htm</c> gives the
    /// registration status and uptime, <c>/cmHelpData.htm</c> the model and firmware; either may be null.
    /// </summary>
    internal static CableModemStats ParseSb6141(string signalHtml, string? indexHtml, string? helpHtml, CmPollContext context)
    {
        var stats = new CableModemStats
        {
            Timestamp = DateTime.UtcNow,
            DeviceHost = context.Host,
            DeviceName = context.Name,
            DeviceModel = "ARRIS SB6141",
        };

        var doc = new HtmlDocument();
        doc.LoadHtml(signalHtml);
        var tables = ReadTransposedTables(doc);

        // The page lists bonded channels only and has no lock column, so a listed channel is locked.
        if (FindTable(tables, "Downstream") is { } ds)
        {
            var codewords = FindTable(tables, "Signal Stat") is { } cw ? CodewordsByChannel(cw) : new();
            var ids = Row(ds, "Channel ID");
            for (int i = 0; i < ids.Count; i++)
            {
                var frequency = CmValues.ParseFrequencyHz(Cell(ds, "Frequency", i));
                if (frequency == 0)
                    continue;

                var channelId = CmValues.ParseInt(ids[i]);
                codewords.TryGetValue(channelId, out var counts);
                stats.DownstreamChannels.Add(new DsChannel
                {
                    ChannelId = channelId,
                    LockStatus = "Locked",
                    Modulation = Cell(ds, "Downstream Modulation", i),
                    Frequency = frequency,
                    Power = CmValues.ParseDouble(Cell(ds, "Power Level", i)),
                    Snr = CmValues.ParseDouble(Cell(ds, "Signal to Noise Ratio", i)),
                    Correctables = counts.Correctables,
                    Uncorrectables = counts.Uncorrectables,
                });
            }
        }

        if (FindTable(tables, "Upstream") is { } us)
        {
            var ids = Row(us, "Channel ID");
            for (int i = 0; i < ids.Count; i++)
            {
                var frequency = CmValues.ParseFrequencyHz(Cell(us, "Frequency", i));
                if (frequency == 0)
                    continue;

                var ranging = Cell(us, "Ranging Status", i);
                stats.UpstreamChannels.Add(new UsChannel
                {
                    ChannelId = CmValues.ParseInt(ids[i]),
                    LockStatus = ranging.Equals("Success", StringComparison.OrdinalIgnoreCase) ? "Locked" : ranging,
                    Frequency = frequency,
                    Power = CmValues.ParseDouble(Cell(us, "Power Level", i)),
                    SymbolRate = ParseSymbolRatePerSecond(Cell(us, "Symbol Rate", i)),
                    Modulation = HighestOrderModulation(Cell(us, "Upstream Modulation", i)),
                });
            }
        }

        if (!string.IsNullOrWhiteSpace(indexHtml))
            ApplySb6141Status(indexHtml, stats);

        if (!string.IsNullOrWhiteSpace(helpHtml))
        {
            if (Sb6141ModelRx.Match(helpHtml) is { Success: true } model)
                stats.DeviceModel = "ARRIS " + model.Groups[1].Value.Trim();
            if (Sb6141FirmwareRx.Match(helpHtml) is { Success: true } firmware)
                stats.FirmwareVersion = firmware.Groups[1].Value.Trim();
        }

        return stats;
    }

    /// <summary>
    /// Read each table that has a header row into its title (first header cell) and a map of row
    /// label to value cells. Only a table's own rows are read, so the note table nested inside the
    /// downstream Power Level label adds no row, and the label is the cell's own text without it.
    /// </summary>
    private static List<(string Title, Dictionary<string, List<string>> Rows)> ReadTransposedTables(HtmlDocument doc)
    {
        var result = new List<(string, Dictionary<string, List<string>>)>();
        foreach (var table in doc.DocumentNode.SelectNodes("//table") ?? Enumerable.Empty<HtmlNode>())
        {
            var rows = table.SelectNodes("./tbody/tr | ./tr");
            var title = rows?.FirstOrDefault()?.SelectSingleNode("./th") is { } th ? CleanCell(th) : null;
            if (rows == null || string.IsNullOrEmpty(title))
                continue;

            var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows.Skip(1))
            {
                var cells = row.SelectNodes("./td");
                if (cells == null || cells.Count < 2)
                    continue;

                var label = CleanText(string.Concat(cells[0].ChildNodes
                    .Where(n => n.NodeType == HtmlNodeType.Text)
                    .Select(n => n.InnerText)));
                if (label.Length > 0)
                    map.TryAdd(label, cells.Skip(1).Select(CleanCell).ToList());
            }

            result.Add((title, map));
        }

        return result;
    }

    private static Dictionary<string, List<string>>? FindTable(
        List<(string Title, Dictionary<string, List<string>> Rows)> tables, string titlePrefix) =>
        tables.FirstOrDefault(t => t.Title.StartsWith(titlePrefix, StringComparison.OrdinalIgnoreCase)).Rows;

    private static List<string> Row(Dictionary<string, List<string>> table, string label) =>
        table.TryGetValue(label, out var cells) ? cells : new List<string>();

    private static string Cell(Dictionary<string, List<string>> table, string label, int index)
    {
        var cells = Row(table, label);
        return index < cells.Count ? cells[index] : "";
    }

    /// <summary>
    /// Map channel ID to its codeword counters. Joined by ID rather than column, so a channel
    /// missing from either table cannot shift the others.
    /// </summary>
    private static Dictionary<int, (long Correctables, long Uncorrectables)> CodewordsByChannel(
        Dictionary<string, List<string>> table)
    {
        var result = new Dictionary<int, (long, long)>();
        var ids = Row(table, "Channel ID");
        for (int i = 0; i < ids.Count; i++)
        {
            var id = CmValues.ParseInt(ids[i]);
            if (id > 0)
            {
                result.TryAdd(id, (
                    CmValues.ParseLong(Cell(table, "Total Correctable Codewords", i)),
                    CmValues.ParseLong(Cell(table, "Total Uncorrectable Codewords", i))));
            }
        }
        return result;
    }

    private static void ApplySb6141Status(string indexHtml, CableModemStats stats)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(indexHtml);

        foreach (var row in doc.DocumentNode.SelectNodes("//tr") ?? Enumerable.Empty<HtmlNode>())
        {
            var cells = row.SelectNodes("./td");
            if (cells == null || cells.Count != 2)
                continue;

            var label = CleanCell(cells[0]);
            var value = CleanCell(cells[1]);
            if (label.Equals("Cable Modem Status", StringComparison.OrdinalIgnoreCase) && value.Length > 0)
                stats.DocsisState = new CmDocsisState(Mode: null, State: value, ReinitReason: null);
            else if (label.Equals("System Up Time", StringComparison.OrdinalIgnoreCase))
                stats.UptimeSeconds = ParseSb6141Uptime(value);
        }
    }

    /// <summary>
    /// The SB6141's uptime ("38 days 23h:34m:40s") in seconds; null for any other shape.
    /// </summary>
    internal static long? ParseSb6141Uptime(string text) => CmValues.ParseUptimeSeconds(CleanText(text));

    /// <summary>
    /// The SB6141 lists every burst profile's modulation ("[3] QPSK [1] 16QAM [2] 64QAM"). Keep the
    /// highest order, the one data traffic uses; unrecognized text passes through, empty is null.
    /// </summary>
    internal static string? HighestOrderModulation(string text)
    {
        string? best = null;
        var bestOrder = 0;
        foreach (Match m in UpstreamModulationRx.Matches(text))
        {
            var order = m.Groups[1].Success
                ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)
                : m.Value.Equals("QPSK", StringComparison.OrdinalIgnoreCase) ? 4 : 2;
            if (order > bestOrder)
            {
                bestOrder = order;
                best = m.Value;
            }
        }

        return best ?? (string.IsNullOrWhiteSpace(text) ? null : text);
    }

    /// <summary>
    /// Symbol rate in symbols per second ("5.120 Msym/sec" is 5,120,000).
    /// </summary>
    private static long ParseSymbolRatePerSecond(string text)
    {
        var value = CmValues.ParseDouble(text);
        if (value is not { } rate)
            return 0;

        var scale = text.Contains("Msym", StringComparison.OrdinalIgnoreCase) ? 1_000_000
            : text.Contains("Ksym", StringComparison.OrdinalIgnoreCase) ? 1_000
            : 1;
        return (long)Math.Round(rate * scale);
    }

    private static string CleanCell(HtmlNode node) => CleanText(node.InnerText);

    /// <summary>
    /// Decode entities and collapse whitespace. Every SB6141 value cell ends in &amp;nbsp;, which
    /// the numeric parsers would otherwise reject.
    /// </summary>
    private static string CleanText(string text) =>
        Regex.Replace(HtmlEntity.DeEntitize(text).Replace('\u00A0', ' '), @"\s+", " ").Trim();

    // Column layouts differ by model: the SB8200 upstream leads with a Channel counter, and the
    // SB6183 puts Channel ID fourth. These defaults apply only when a table has no header row.
    private static readonly string[] DefaultDownstreamColumns =
        { "channelid", "lockstatus", "modulation", "frequency", "power", "snr", "corrected", "uncorrectables" };
    private static readonly string[] DefaultUpstreamColumns =
        { "channelid", "lockstatus", "uschanneltype", "frequency", "power" };

    private static void ParseDownstreamTable(HtmlNode table, CableModemStats stats)
    {
        foreach (var row in ReadChannelRows(table, DefaultDownstreamColumns))
        {
            var modulation = Column(row, "modulation");
            var channel = new DsChannel
            {
                ChannelId = CmValues.ParseInt(Column(row, "channelid")),
                LockStatus = Column(row, "lockstatus"),
                // The SB8200 lists its OFDM channel with modulation "Other".
                Modulation = modulation.Equals("Other", StringComparison.OrdinalIgnoreCase) ? "OFDM" : modulation,
                Frequency = CmValues.ParseFrequencyHz(Column(row, "frequency")),
                Power = CmValues.ParseDouble(Column(row, "power")),
                Snr = CmValues.ParseDouble(Column(row, "snr")),
                Correctables = CmValues.ParseLong(Column(row, "corrected")),
                Uncorrectables = CmValues.ParseLong(Column(row, "uncorrectables")),
            };

            if (channel.ChannelId > 0 || !string.IsNullOrWhiteSpace(channel.LockStatus))
                stats.DownstreamChannels.Add(channel);
        }
    }

    private static void ParseUpstreamTable(HtmlNode table, CableModemStats stats)
    {
        foreach (var row in ReadChannelRows(table, DefaultUpstreamColumns))
        {
            var symbolRate = Column(row, "symbolrate");
            var channel = new UsChannel
            {
                ChannelId = CmValues.ParseInt(Column(row, "channelid")),
                LockStatus = Column(row, "lockstatus"),
                ChannelType = Column(row, "uschanneltype"),
                Frequency = CmValues.ParseFrequencyHz(Column(row, "frequency")),
                Power = CmValues.ParseDouble(Column(row, "power")) ?? 0,
                SymbolRate = symbolRate.Length > 0 ? ParseSymbolRatePerSecond(symbolRate) : 0,
            };

            if (channel.ChannelId > 0 || !string.IsNullOrWhiteSpace(channel.LockStatus))
                stats.UpstreamChannels.Add(channel);
        }
    }

    /// <summary>
    /// Read a channel table into one column-to-value map per channel row, keyed by the table's
    /// header row ("Lock Status" marks it) or, without one, by <paramref name="defaultColumns"/>.
    /// The SB8200 omits the header row's opening &lt;tr&gt;, which leaves its header cells
    /// directly under the table, outside any row.
    /// </summary>
    private static List<Dictionary<string, string>> ReadChannelRows(HtmlNode table, string[] defaultColumns)
    {
        var result = new List<Dictionary<string, string>>();
        string[]? columns = HeaderColumns(table.SelectNodes("./td"));
        foreach (var row in table.SelectNodes(".//tr") ?? Enumerable.Empty<HtmlNode>())
        {
            var cells = row.SelectNodes("td");
            if (cells == null)
                continue;

            if (HeaderColumns(cells) is { } header)
            {
                columns = header;
                continue;
            }

            var texts = cells.Select(c => CleanText(c.InnerText)).ToList();

            var layout = columns ?? defaultColumns;
            if (texts.Count < layout.Length || !int.TryParse(texts[0], out _))
                continue;

            var map = new Dictionary<string, string>();
            for (int i = 0; i < layout.Length; i++)
                map.TryAdd(layout[i], texts[i]);
            result.Add(map);
        }
        return result;
    }

    /// <summary>The column keys when <paramref name="cells"/> are a header row ("Lock Status" marks one), else null.</summary>
    private static string[]? HeaderColumns(HtmlNodeCollection? cells)
    {
        var texts = cells?.Select(c => CleanText(c.InnerText)).ToList();
        return texts != null && texts.Any(t => t.Equals("Lock Status", StringComparison.OrdinalIgnoreCase))
            ? texts.Select(ColumnKey).ToArray()
            : null;
    }

    /// <summary>
    /// Header text to a column key: "SNR/MER" and "SNR" both read as "snr", and the PHP firmware's
    /// longer headers ("Center Frequency", "Receive Level") read as the .html firmware's.
    /// </summary>
    private static string ColumnKey(string header)
    {
        var key = header.Replace(" ", "").ToLowerInvariant();
        if (key.StartsWith("snr", StringComparison.Ordinal))
            return "snr";
        return key switch
        {
            "centerfrequency" => "frequency",
            "receivelevel" or "transmitlevel" => "power",
            "modulationprofileid" => "modulation",
            "correctedcodewords" => "corrected",
            "uncorrectablecodewords" => "uncorrectables",
            "channeltype" => "uschanneltype",
            _ => key,
        };
    }

    private static string Column(Dictionary<string, string> row, string key) =>
        row.TryGetValue(key, out var value) ? value : "";

    /// <summary>
    /// Fix malformed HTML from SB8200: remove extra &lt;/tr&gt; tags after "Bonded Channels" text.
    /// </summary>
    private static string FixMalformedHtml(string html)
    {
        // The SB8200 sometimes emits an extra </tr> between the header row and data rows
        // right after "Bonded Channels" text, which breaks table parsing.
        return html.Replace("Bonded Channels</td></tr></tr>", "Bonded Channels</td></tr>")
                   .Replace("Bonded Channels</td>\n</tr>\n</tr>", "Bonded Channels</td>\n</tr>");
    }

    private HttpClient CreateHttpClient(
        IDeviceDialer dialer, bool ignoreSslErrors, CookieContainer? cookies = null, int timeoutSeconds = TimeoutSeconds)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = DeviceHttp.Via(dialer),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            CookieContainer = cookies ?? new CookieContainer(),
        };

        if (ignoreSslErrors)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        }

        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(timeoutSeconds),
        };
    }

    public void Dispose()
    {
        _sb8200Styles.Clear();
        _sb8200StyleMisses.Clear();
        _signInHolds.Clear();
        _acceptedCredentials.Clear();
        _acceptedRefusals.Clear();
        _sb6141Configs.Clear();
    }
}
