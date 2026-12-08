using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NetworkOptimizer.Monitoring.Models;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Web.Services.Monitoring;

namespace NetworkOptimizer.Web.Services.CableModemProviders;

/// <summary>
/// Cable modem provider for Technicolor (now Vantiva) CGA-series gateways (CGA437A, CGA437AORB,
/// CGA4233VOO, CGA4322DE, CGA6444VF and relatives) shipped by cable ISPs including VOO, Vodafone,
/// and Orange Belgium (Livebox Cable). Two firmware families exist: one serves DOCSIS data at
/// /api/v1/sta_docsis_status, the other at /api/v1/modem/...; both share the same
/// double-PBKDF2 login but differ in CSRF token delivery and field naming. With no password,
/// the provider reads /api/v1/technician, which some firmware serves without a login (the
/// sign-in page's "Technical reports" view), and which also carries the DOCSIS event log.
/// </summary>
public sealed class TechnicolorCgaProvider : ICableModemProvider, IDisposable
{
    /// <inheritdoc/>
    public string ProviderKey => "technicolor-cga";

    /// <inheritdoc/>
    public string DisplayName => "Technicolor CGA Series (HTTP)";

    /// <inheritdoc/>
    public CmCredentialRequirement Credentials => CmCredentialRequirement.Optional;

    /// <inheritdoc/>
    public bool BlankUsernameMeansAdmin => true;

    private const string DefaultDocsisPath = "/api/v1/sta_docsis_status";
    private const string ModemDocsisPath = "/api/v1/modem/exUSTbl,exDSTbl,USTbl,DSTbl,ErrTbl";
    private const string LoginPath = "/api/v1/session/login";
    private const string MenuPath = "/api/v1/session/menu";
    private const string DeviceInfoPath = "/api/v1/sta_device_info";
    private const string ModelNamePath = "/api/v1/system/ModelName";
    private const string TechnicianPath = "/api/v1/technician";
    private const string DefaultUsername = "admin";

    private const string SaltRequestPassword = "seeksalthash";
    private const int PbkdfIterations = 1000;
    private const int KeyLengthBytes = 16;
    private const int TimeoutSeconds = 15;

    private readonly ILogger<TechnicolorCgaProvider> _logger;
    private readonly ISiteTimeZones _siteZones;
    private readonly ConcurrentDictionary<string, CgaSession> _sessions = new();

    // The account a blank username resolved to, once the default was refused: re-logins go
    // straight to it rather than adding a failed attempt to the gateway's count each time.
    private readonly ConcurrentDictionary<string, string> _resolvedUsernames = new();

    // A hash of the password the LAN-account fallback last failed with. The same password never
    // tries that account again, so a refused default (a lockout, say) costs it one attempt, not one per poll.
    private readonly ConcurrentDictionary<string, string> _fallbackFailedFor = new();

    public TechnicolorCgaProvider(ILogger<TechnicolorCgaProvider> logger, ISiteTimeZones siteZones)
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
            _logger.LogWarning("Technicolor CGA poll requested but Host is empty (config {Id})", context.Id);
            return PollResult<CableModemStats>.Failed("No address is configured for this device.");
        }

        try
        {
            var stats = await TryPollAsync(context, cancellationToken);
            if (stats == null)
                return PollResult<CableModemStats>.Failed(
                    $"No stats could be read from {context.Host}.");

            _logger.LogDebug(
                "Technicolor CGA {Name} polled: {Model}, {DsCount} DS channels, {UsCount} US channels, {Events} log entries",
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
            _logger.LogWarning(ex, "Error polling Technicolor CGA {Name} at {Host}", context.Name, context.Host);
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
            var stats = await TryPollAsync(context, cancellationToken);
            if (stats != null)
            {
                return (true, $"Connected to {stats.DeviceModel} - " +
                    $"{stats.DownstreamChannels.Count} downstream, {stats.UpstreamChannels.Count} upstream channels detected");
            }

            if (string.IsNullOrWhiteSpace(context.Password))
                return (false, "Password is required for the Technicolor web interface");

            return (false, "Could not read DOCSIS data from the Technicolor gateway. Check host, username, and password. " +
                "Some ISPs use a device-specific account name rather than admin.");
        }
        catch (Exception ex)
        {
            return (false, HttpFailureSummary.Describe(ex, context.Host));
        }
    }

    private async Task<CableModemStats?> TryPollAsync(CmPollContext context, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(context.Password))
            return await TryPollWithoutLoginAsync(context, cancellationToken);

        var session = await EnsureSessionAsync(context, cancellationToken);
        if (session == null)
            return null;

        var payload = await TryFetchDocsisAsync(session, context, cancellationToken);
        if (payload == null)
        {
            // A token only stays valid for one signed-in session, so anything else signing in
            // invalidates ours. Re-authenticate once before giving up.
            _sessions.TryRemove(context.CacheKey, out _);
            session = await LoginAsync(context, cancellationToken);
            if (session == null)
                return null;

            payload = await TryFetchDocsisAsync(session, context, cancellationToken);
            if (payload == null)
                return null;
        }

        using (payload)
        {
            return ParseDocsis(payload.RootElement, context, session.DeviceModel);
        }
    }

    /// <summary>
    /// The no-password poll: one GET of the technician report (or the configured path), with no
    /// login, CSRF token, or session. Null when the gateway does not serve it without a login.
    /// </summary>
    private async Task<CableModemStats?> TryPollWithoutLoginAsync(CmPollContext context, CancellationToken cancellationToken)
    {
        var baseUrl = CmHttp.BaseUrl(context);
        var path = string.IsNullOrWhiteSpace(context.StatusPagePath) ? TechnicianPath : context.StatusPagePath!;
        var cookies = new CookieContainer();
        cookies.Add(new Uri(baseUrl), new Cookie("cwd", "No", "/"));
        using var client = CreateClient(context.Dialer, cookies, baseUrl, token: null);

        using var payload = await FetchJsonAsync(client, baseUrl, path, context.Name, cancellationToken);
        if (payload == null)
            return null;

        var stats = ParseDocsis(payload.RootElement, context, "Technicolor CGA");
        // A reply with no channel at all ({"error":"ok","data":{}}) is not the report: fail the poll.
        if (stats.DownstreamChannels.Count == 0 && stats.UpstreamChannels.Count == 0)
            return null;
        stats.Events = ParseEventLog(payload.RootElement, stats.Timestamp, _siteZones.Cached(context.SiteSlug));
        return stats;
    }

    private async Task<CgaSession?> EnsureSessionAsync(CmPollContext context, CancellationToken cancellationToken)
    {
        if (_sessions.TryGetValue(context.CacheKey, out var cached))
            return cached;

        return await LoginAsync(context, cancellationToken);
    }

    private async Task<CgaSession?> LoginAsync(CmPollContext context, CancellationToken cancellationToken)
    {
        var baseUrl = CmHttp.BaseUrl(context);
        // A blank or typed default account that resolved to the LAN account signs in as that account.
        var defaultAccount = string.IsNullOrWhiteSpace(context.Username) || context.Username == DefaultUsername;
        var username = defaultAccount
            ? _resolvedUsernames.GetValueOrDefault(context.CacheKey, DefaultUsername)
            : context.Username!;
        var password = context.Password ?? "";

        var cookies = new CookieContainer();
        // The firmware expects this cookie before the first API call.
        cookies.Add(new Uri(baseUrl), new Cookie("cwd", "No", "/"));

        using var client = CreateClient(context.Dialer, cookies, baseUrl, token: null);

        // Requesting the salts with logout=true also clears any session left behind by a
        // previous poll, which the firmware would otherwise refuse to replace.
        var saltResponse = await PostFormAsync(
            client, baseUrl + LoginPath, username, SaltRequestPassword, cancellationToken);

        // A refused default account: the gateway names its LAN account in the unauthenticated
        // menu (rtConf.User1, "user" on Orange Belgium firmware), which its own sign-in page uses.
        var passwordHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(password)));
        var usedFallback = false;
        if (IsRefused(saltResponse) && defaultAccount
            && !(_fallbackFailedFor.TryGetValue(context.CacheKey, out var failedHash) && failedHash == passwordHash)
            && await ReadLanAccountAsync(client, baseUrl, context.Name, cancellationToken) is { } lanAccount
            && lanAccount != username)
        {
            saltResponse?.Dispose();
            _logger.LogDebug("Technicolor CGA {Name}: {Username} refused, trying the gateway's LAN account {LanAccount}",
                context.Name, username, lanAccount);
            username = lanAccount;
            usedFallback = true;
            saltResponse = await PostFormAsync(
                client, baseUrl + LoginPath, username, SaltRequestPassword, cancellationToken);
            // Only a refusal the gateway states stops later polls retrying the LAN account with this
            // password; a null reply or a transport error leaves no mark.
            if (IsRefused(saltResponse))
                _fallbackFailedFor[context.CacheKey] = passwordHash;
        }

        using var saltLease = saltResponse;
        if (saltResponse == null)
            return null;

        var salt = CmHttp.JsonString(saltResponse.RootElement, "salt");
        var saltWebUi = CmHttp.JsonString(saltResponse.RootElement, "saltwebui");

        if (string.IsNullOrEmpty(salt) || string.IsNullOrEmpty(saltWebUi))
        {
            _logger.LogWarning(
                "Technicolor CGA {Name}: login did not return salt/saltwebui. The device may not use the CGA JSON API.",
                context.Name);
            return null;
        }

        // Both rounds salt with the ASCII text of the value, and the first round's output is
        // fed in as its lowercase hex string rather than as raw bytes.
        var firstHash = Convert.ToHexStringLower(Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes(salt),
            PbkdfIterations, HashAlgorithmName.SHA256, KeyLengthBytes));

        var secondHash = Convert.ToHexStringLower(Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(firstHash), Encoding.UTF8.GetBytes(saltWebUi),
            PbkdfIterations, HashAlgorithmName.SHA256, KeyLengthBytes));

        using var loginResponse = await PostFormAsync(
            client, baseUrl + LoginPath, username, secondHash, cancellationToken);

        if (loginResponse == null)
            return null;

        var error = CmHttp.JsonString(loginResponse.RootElement, "error");
        if (!string.IsNullOrEmpty(error) && !error.Equals("ok", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Technicolor CGA {Name}: login rejected ({Error})", context.Name, error);
            if (usedFallback)
                _fallbackFailedFor[context.CacheKey] = passwordHash;
            return null;
        }

        // CGA437A firmware returns the CSRF token in the JSON body. CGA4233 (VOO) firmware
        // returns it as a Set-Cookie: auth=<value> instead.
        var token = CmHttp.JsonString(loginResponse.RootElement, "token") ?? "";
        if (string.IsNullOrEmpty(token))
        {
            var authCookie = cookies.GetCookies(new Uri(baseUrl))
                .FirstOrDefault(c => c.Name == "auth");
            if (authCookie != null)
                token = authCookie.Value;
        }

        var session = new CgaSession(token, cookies, "Technicolor CGA");
        if (usedFallback)
        {
            _fallbackFailedFor.TryRemove(context.CacheKey, out _);
            _resolvedUsernames[context.CacheKey] = username;
        }

        using var authedClient = CreateClient(context.Dialer, cookies, baseUrl, token);

        // Some firmware only arms the session once the menu has been requested.
        try
        {
            using var menuResponse = await authedClient.GetAsync(baseUrl + MenuPath, cancellationToken);
            _logger.LogDebug("Technicolor CGA {Name}: menu init returned {Status}", context.Name, menuResponse.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogDebug(ex, "Technicolor CGA {Name}: menu init failed", context.Name);
        }

        session = session with { DeviceModel = await ReadDeviceModelAsync(authedClient, baseUrl, session.DeviceModel, cancellationToken) };
        _sessions[context.CacheKey] = session;

        _logger.LogDebug("Technicolor CGA {Name}: authenticated", context.Name);
        return session;
    }

    /// <summary>A login reply that names an error: the account is unknown or the password wrong.</summary>
    private static bool IsRefused(JsonDocument? response) =>
        response != null
        && CmHttp.JsonString(response.RootElement, "error") is { Length: > 0 } error
        && !error.Equals("ok", StringComparison.OrdinalIgnoreCase);

    /// <summary>The LAN account the gateway's sign-in page fills in (rtConf.User1); null when not offered.</summary>
    private async Task<string?> ReadLanAccountAsync(
        HttpClient client, string baseUrl, string name, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetAsync(baseUrl + MenuPath, cancellationToken);
            using var menu = CmHttp.TryParseJson(await response.Content.ReadAsStringAsync(cancellationToken));
            if (menu == null || menu.RootElement.ValueKind != JsonValueKind.Object
                || !menu.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("rtConf", out var rtConf))
                return null;
            return CmHttp.JsonString(rtConf, "User1") is { Length: > 0 } user ? user.Trim() : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Technicolor CGA {Name}: menu read for the LAN account failed", name);
            return null;
        }
    }

    private async Task<JsonDocument?> PostFormAsync(
        HttpClient client,
        string url,
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = username,
            ["password"] = password,
            ["logout"] = "true",
        });

        try
        {
            using var response = await client.PostAsync(url, content, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug("Technicolor CGA login POST returned {Status}", response.StatusCode);
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return CmHttp.TryParseJson(body);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogDebug(ex, "Technicolor CGA login POST failed");
            return null;
        }
    }

    /// <summary>
    /// Fetch the DOCSIS payload, returning null when the session is no longer accepted so the
    /// caller can re-authenticate.
    /// </summary>
    private async Task<JsonDocument?> TryFetchDocsisAsync(
        CgaSession session,
        CmPollContext context,
        CancellationToken cancellationToken)
    {
        var baseUrl = CmHttp.BaseUrl(context);
        var customPath = !string.IsNullOrWhiteSpace(context.StatusPagePath);
        var path = customPath ? context.StatusPagePath! : DefaultDocsisPath;

        using var client = CreateClient(context.Dialer, session.Cookies, baseUrl, session.Token);

        var doc = await FetchJsonAsync(client, baseUrl, path, context.Name, cancellationToken);

        // CGA4233 firmware uses /api/v1/modem/... instead of sta_docsis_status.
        if (doc == null && !customPath)
            doc = await FetchJsonAsync(client, baseUrl, ModemDocsisPath, context.Name, cancellationToken);

        return doc;
    }

    private async Task<JsonDocument?> FetchJsonAsync(
        HttpClient client,
        string baseUrl,
        string path,
        string name,
        CancellationToken cancellationToken)
    {
        var separator = path.Contains('?') ? '&' : '?';
        var url = $"{baseUrl}{path}{separator}_={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)}";

        try
        {
            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug(
                    "Technicolor CGA {Name}: DOCSIS request to {Path} returned {Status}",
                    name, path, response.StatusCode);
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var document = CmHttp.TryParseJson(body);
            if (document == null)
                return null;

            var error = CmHttp.JsonString(document.RootElement, "error");
            if (!string.IsNullOrEmpty(error) && !error.Equals("ok", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogDebug("Technicolor CGA {Name}: DOCSIS request returned error {Error}", name, error);
                document.Dispose();
                return null;
            }

            return document;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogDebug(ex, "Technicolor CGA {Name}: DOCSIS request to {Path} failed", name, path);
            return null;
        }
    }

    private static async Task<string> ReadDeviceModelAsync(
        HttpClient client,
        string baseUrl,
        string fallback,
        CancellationToken cancellationToken)
    {
        var model = await TryReadModelFromPath(client, baseUrl + DeviceInfoPath, cancellationToken)
                    ?? await TryReadModelFromPath(client, baseUrl + ModelNamePath, cancellationToken);

        if (string.IsNullOrWhiteSpace(model))
            return fallback;

        return model.StartsWith("Technicolor", StringComparison.OrdinalIgnoreCase) ? model : $"Technicolor {model}";
    }

    private static async Task<string?> TryReadModelFromPath(
        HttpClient client, string url, CancellationToken cancellationToken)
    {
        try
        {
            var body = await client.GetStringAsync(url, cancellationToken);
            using var document = CmHttp.TryParseJson(body);
            if (document == null)
                return null;

            var root = document.RootElement.TryGetProperty("data", out var data) ? data : document.RootElement;
            return CmHttp.JsonString(root, "modelName") ?? CmHttp.JsonString(root, "model")
                ?? CmHttp.JsonString(root, "ModelName");
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    internal static CableModemStats ParseDocsis(JsonElement root, CmPollContext context, string deviceModel)
    {
        var stats = new CableModemStats
        {
            Timestamp = DateTime.UtcNow,
            DeviceHost = context.Host,
            DeviceName = context.Name,
            DeviceModel = deviceModel,
        };

        // Channel arrays live under "data" on current firmware and at the root on older builds.
        var data = root.TryGetProperty("data", out var wrapped) ? wrapped : root;

        // ErrTbl rows key on DSTbl.__id and exDSTbl.ChannelIndex; kept parallel to the channel list.
        var errorKeys = new List<string>();

        // CGA437A uses downstream/ofdm_downstream/upstream/ofdma_upstream.
        // CGA4233 (VOO) uses DSTbl/exDSTbl/USTbl/exUSTbl.
        foreach (var channel in EnumerateFirstArray(data, "downstream", "DSTbl"))
        {
            errorKeys.Add(GetString(channel, "__id").Trim());
            stats.DownstreamChannels.Add(new DsChannel
            {
                ChannelId = (int)GetNumber(channel, "channelid", "ChannelID"),
                LockStatus = NormalizeLockStatus(GetString(channel, "locked", "LockStatus")),
                Modulation = GetString(channel, "FFT", "Modulation"),
                Frequency = ParseFrequencyHz(GetString(channel, "CentralFrequency", "Frequency")),
                Power = ParseLevel(GetString(channel, "power", "PowerLevel")),
                Snr = ParseSnr(GetString(channel, "SNR", "SNRLevel")),
                Correctables = (long)GetNumber(channel, "CorrectableCodewords", "Correcteds", "corrError"),
                Uncorrectables = (long)GetNumber(channel, "UncorrectableCodewords", "Uncorrectables", "nonCorrError"),
            });
        }

        foreach (var channel in EnumerateFirstArray(data, "ofdm_downstream", "exDSTbl"))
        {
            var modulation = GetString(channel, "FFT_ofdm", "FFT");
            errorKeys.Add(GetString(channel, "ChannelIndex").Trim());
            stats.DownstreamChannels.Add(new DsChannel
            {
                ChannelId = (int)GetNumber(channel, "channelid_ofdm", "channelid", "ChannelID"),
                LockStatus = NormalizeLockStatus(GetString(channel, "locked", "LockStatus")),
                Modulation = string.IsNullOrWhiteSpace(modulation) ? "OFDM" : modulation,
                ChannelType = "OFDM",
                Frequency = ParseFrequencyHz(GetString(channel, "CentralFrequency_ofdm", "CentralFrequency")),
                Power = ParseLevel(GetString(channel, "power_ofdm", "power", "PowerLevel")),
                Snr = ParseSnr(GetString(channel, "SNR_ofdm", "SNR", "SNRLevel")),
                Correctables = (long)GetNumber(channel, "CorrectableCodewords", "Correcteds", "corrError"),
                Uncorrectables = (long)GetNumber(channel, "UncorrectableCodewords", "Uncorrectables", "nonCorrError"),
            });
        }

        ApplyErrorTable(data, stats.DownstreamChannels, errorKeys);

        foreach (var channel in EnumerateFirstArray(data, "upstream", "USTbl"))
        {
            stats.UpstreamChannels.Add(BuildUpstream(channel, defaultType: null));
        }

        foreach (var channel in EnumerateFirstArray(data, "ofdma_upstream", "exUSTbl"))
        {
            stats.UpstreamChannels.Add(BuildUpstream(channel, defaultType: "OFDMA"));
        }

        return stats;
    }

    /// <summary>
    /// The DOCSIS event log (LogTbl rows: ctime-style "time", priority "level" 1-8, CableLabs
    /// "text"), oldest first. The gateway writes stamps on its own clock with no zone, so they
    /// are read in the site's zone (<see cref="CmEventLog.Resolve"/>). Empty when there is no log.
    /// </summary>
    internal static List<CmEvent> ParseEventLog(JsonElement root, DateTime capturedAt, TimeZoneInfo? siteZone)
    {
        var data = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var wrapped) ? wrapped : root;
        var events = new List<CmEvent>();
        var stamps = new List<CmEventLog.WallClock?>();
        foreach (var row in EnumerateFirstArray(data, "LogTbl"))
        {
            var text = GetString(row, "text").Trim();
            if (text.Length == 0)
                continue;

            var time = GetString(row, "time").Trim();
            var level = GetString(row, "level").Trim();
            var message = CmEventLog.StripTrailer(text);
            events.Add(new CmEvent
            {
                Level = int.TryParse(level, NumberStyles.Integer, CultureInfo.InvariantCulture, out var priority)
                    && CmEventLog.PriorityName(priority) is { Length: > 0 } name ? name : level,
                Text = message,
                // __id renumbers as the log rolls, so the identity is the time and the text.
                Raw = $"{time} {text}",
                Kind = CmEventLog.Classify(message),
            });
            stamps.Add(CmEventLog.ParseCtime(time));
        }

        var (ordered, times) = CmEventLog.OldestFirst(events, CmEventLog.Resolve(stamps, capturedAt, siteZone));
        CmEventLog.AssignTimes(ordered, times);
        return ordered;
    }

    private static UsChannel BuildUpstream(JsonElement channel, string? defaultType)
    {
        var type = GetString(channel, "ChannelType");
        if (string.IsNullOrWhiteSpace(type))
            type = defaultType ?? GetString(channel, "FFT", "Modulation");

        // The spectrum shows type and modulation side by side, so a modulation already used as
        // the type is not repeated.
        var modulation = GetString(channel, "Modulation", "FFT").Trim();

        return new UsChannel
        {
            ChannelId = (int)GetNumber(channel, "channelidup", "channelid", "ChannelID"),
            LockStatus = NormalizeLockStatus(GetString(channel, "locked", "LockStatus")),
            ChannelType = type,
            Modulation = modulation.Length == 0 || modulation.Equals(type.Trim(), StringComparison.OrdinalIgnoreCase)
                ? null
                : modulation,
            Frequency = ParseFrequencyHz(GetString(channel, "CentralFrequency", "Frequency")),
            Power = ParseLevel(GetString(channel, "power", "PowerLevel")),
            SymbolRate = (long)GetNumber(channel, "SymbolRate", "symbolrate"),
        };
    }

    /// <summary>
    /// The modem family keeps codeword counters in ErrTbl, not in the channel rows. A row's
    /// <c>__id</c> is the DSTbl <c>__id</c> or the exDSTbl <c>ChannelIndex</c>, so rows join by that
    /// key; without keys they join by position (DSTbl then exDSTbl) when the counts line up. A
    /// channel row that carries its own counters keeps them.
    /// </summary>
    private static void ApplyErrorTable(JsonElement data, List<DsChannel> downstream, List<string> channelKeys)
    {
        var errors = EnumerateFirstArray(data, "ErrTbl").ToList();
        if (errors.Count == 0)
            return;

        var errorKeys = errors.Select(e => GetString(e, "__id").Trim()).ToList();
        if (channelKeys.Count == downstream.Count && channelKeys.All(k => k.Length > 0) && errorKeys.All(k => k.Length > 0))
        {
            var byKey = new Dictionary<string, JsonElement>();
            for (var i = 0; i < errors.Count; i++)
                byKey.TryAdd(errorKeys[i], errors[i]);
            for (var i = 0; i < downstream.Count; i++)
            {
                if (byKey.TryGetValue(channelKeys[i], out var row))
                    ApplyErrorRow(downstream[i], row);
            }
            return;
        }

        if (errors.Count != downstream.Count)
            return;
        for (var i = 0; i < errors.Count; i++)
            ApplyErrorRow(downstream[i], errors[i]);
    }

    private static void ApplyErrorRow(DsChannel channel, JsonElement row)
    {
        if (channel.Correctables != 0 || channel.Uncorrectables != 0)
            return;
        channel.Correctables = (long)GetNumber(row, "Correcteds");
        channel.Uncorrectables = (long)GetNumber(row, "Uncorrectables");
    }

    private static IEnumerable<JsonElement> EnumerateFirstArray(JsonElement parent, params string[] names)
    {
        if (parent.ValueKind != JsonValueKind.Object)
            yield break;

        foreach (var name in names)
        {
            if (parent.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in array.EnumerateArray())
                {
                    if (element.ValueKind == JsonValueKind.Object)
                        yield return element;
                }
                yield break;
            }
        }
    }

    /// <summary>
    /// The API reports lock state with its own vocabulary; the rest of the app counts DOCSIS
    /// "Locked", so anything meaning locked has to arrive as that exact word.
    /// </summary>
    internal static string NormalizeLockStatus(string raw)
    {
        var value = raw.Trim();
        if (value.Length == 0)
            return "";

        return value.ToLowerInvariant() switch
        {
            "locked" or "active" or "yes" or "true" or "1" => "Locked",
            _ => value,
        };
    }

    /// <summary>
    /// Parse a frequency to Hz. Some builds report the same field in MHz, with or without the unit
    /// (<see cref="CmValues.ParseFrequencyHz"/>).
    /// </summary>
    internal static long ParseFrequencyHz(string raw) => CmValues.ParseFrequencyHz(raw);

    /// <summary>
    /// Parse SNR/MER, which some firmware reports as a negative MSE.
    /// </summary>
    internal static double? ParseSnr(string raw)
    {
        var value = ParseLevel(raw);
        return value.HasValue ? Math.Abs(value.Value) : null;
    }

    /// <summary>A leading number from a value that may carry a unit suffix ("1.1 dBmV").</summary>
    private static double? ParseLevel(string raw) => CmValues.LeadingNumber(raw);

    private static string GetString(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value))
                continue;

            var text = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? "",
                JsonValueKind.Number => value.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => "",
            };

            if (text.Length > 0)
                return text;
        }

        return "";
    }

    private static double GetNumber(JsonElement element, params string[] names)
        => ParseLevel(GetString(element, names)) ?? 0;

    private static HttpClient CreateClient(IDeviceDialer dialer, CookieContainer cookies, string baseUrl, string? token)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = DeviceHttp.Via(dialer),
            CookieContainer = cookies,
            UseCookies = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        };

        // The firmware checks User-Agent, X-Requested-With, and Referer on every request,
        // including the session initialization that follows login.
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(TimeoutSeconds),
            DefaultRequestHeaders =
            {
                { "User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36" },
                { "X-Requested-With", "XMLHttpRequest" },
                { "Referer", baseUrl + "/" },
            },
        };

        if (!string.IsNullOrEmpty(token))
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-CSRF-TOKEN", token);

        return client;
    }

    public void Dispose()
    {
        _sessions.Clear();
        _resolvedUsernames.Clear();
        _fallbackFailedFor.Clear();
    }

    private sealed record CgaSession(string Token, CookieContainer Cookies, string DeviceModel);
}
