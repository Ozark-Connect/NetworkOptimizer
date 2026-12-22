using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NetworkOptimizer.Core;
using NetworkOptimizer.Monitoring.Models;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Web.Services.Monitoring;

namespace NetworkOptimizer.Web.Services.CableModemProviders;

/// <summary>
/// Cable modem provider for the Sagemcom F@ST 3896 gateway as Cogeco ships it. Its web UI
/// (/2.0/gui/) reads a TR-181 data model through signed JSON requests to /cgi/json-req. The
/// F3896LG is a different firmware with a REST API: see <see cref="SagemcomF3896Provider"/>.
/// </summary>
[VendorSpecific("Sagemcom", "F@ST /cgi/json-req data model API: SHA-512 signed requests, TR-181 style paths")]
public sealed class SagemcomFastProvider : ICableModemProvider
{
    /// <inheritdoc/>
    public string ProviderKey => "sagemcom-fast";

    /// <inheritdoc/>
    public string DisplayName => "Sagemcom F@ST 3896: Cogeco (HTTP)";

    /// <inheritdoc/>
    public CmCredentialRequirement Credentials => CmCredentialRequirement.Required;

    /// <inheritdoc/>
    public bool BlankUsernameMeansAdmin => true;

    /// <summary>
    /// How long scheduled polls wait after a refused sign-in before trying the same credentials
    /// again, so a wrong password does not trip the modem's retry lockout.
    /// </summary>
    internal static readonly TimeSpan RefusedSignInHold = TimeSpan.FromMinutes(10);

    internal const string ApiPath = "/cgi/json-req";
    private const string DownstreamPath = "Device/Docsis/CableModem/Downstreams";
    private const string UpstreamPath = "Device/Docsis/CableModem/Upstreams";
    private const string StatusPath = "Device/Docsis/CableModem/Status";
    private const string ModelPath = "Device/DeviceInfo/ModelName";
    private const string FirmwarePath = "Device/DeviceInfo/InternalFirmwareVersion";
    private const string UptimePath = "Device/DeviceInfo/UpTime";

    private static readonly string[] PolledPaths =
        [DownstreamPath, UpstreamPath, StatusPath, ModelPath, FirmwarePath, UptimePath];

    // The widest SC-QAM channel is 8 MHz and the narrowest OFDM channel is 24 MHz.
    private const double MaxScQamWidthHz = 8_000_000;
    private const int TimeoutSeconds = 15;
    private static readonly TimeSpan SignOutTimeout = TimeSpan.FromSeconds(5);

    private readonly ILogger<SagemcomFastProvider> _logger;
    private readonly TimeProvider _time;

    /// <summary>A stated refusal being held, keyed by <see cref="CmPollContext.CacheKey"/>.</summary>
    private readonly ConcurrentDictionary<string, SignInHold> _signInHolds = new();

    // Credentials each modem has accepted, and refusals of them since: one refusal of credentials
    // that worked is retried on the next poll, as a refusal can be passing (another session).
    private readonly ConcurrentDictionary<string, SignInCredentials> _acceptedCredentials = new();
    private readonly ConcurrentDictionary<string, int> _acceptedRefusals = new();

    private sealed record SignInCredentials(string Username, string PasswordHash);

    private sealed record SignInHold(SignInCredentials Credentials, DateTimeOffset Until, string Message);

    /// <summary>The modem stated that it refused the credentials, or that it locked sign-in.</summary>
    private sealed class SignInRefusedException(string message, bool lockedOut = false) : InvalidOperationException(message)
    {
        public bool LockedOut { get; } = lockedOut;
    }

    public SagemcomFastProvider(ILogger<SagemcomFastProvider> logger)
        : this(logger, TimeProvider.System)
    {
    }

    internal SagemcomFastProvider(ILogger<SagemcomFastProvider> logger, TimeProvider time)
    {
        _logger = logger;
        _time = time;
    }

    /// <inheritdoc/>
    public Task<PollResult<CableModemStats>> PollAsync(
        CmPollContext context,
        CancellationToken cancellationToken = default) =>
        PollAsync(context, honorHold: true, cancellationToken);

    /// <inheritdoc/>
    public async Task<(bool Success, string Message)> TestConnectionAsync(
        CmPollContext context,
        CancellationToken cancellationToken = default)
    {
        var result = await PollAsync(context, honorHold: false, cancellationToken);
        return result.Stats is { } stats
            ? (true, $"Connected to {stats.DeviceModel} - {stats.DownstreamChannels.Count} downstream, " +
                     $"{stats.UpstreamChannels.Count} upstream channels detected")
            : (false, result.FailureReason!);
    }

    private async Task<PollResult<CableModemStats>> PollAsync(
        CmPollContext context, bool honorHold, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(context.Host))
            return PollResult<CableModemStats>.Failed("No address is configured for this device.");
        if (string.IsNullOrEmpty(context.Password))
            return PollResult<CableModemStats>.Failed(CmConfigIssues.MissingPassword);

        var credentials = new SignInCredentials(
            string.IsNullOrWhiteSpace(context.Username) ? "admin" : context.Username.Trim(),
            Sha512Hex(context.Password));

        // A stated refusal is held: the same credentials are not sent again until the hold ends.
        if (honorHold
            && _signInHolds.TryGetValue(context.CacheKey, out var hold)
            && hold.Credentials == credentials
            && _time.GetUtcNow() < hold.Until)
        {
            return PollResult<CableModemStats>.Failed(hold.Message);
        }

        try
        {
            var stats = await FetchStatsAsync(context, credentials, cancellationToken);
            _logger.LogDebug(
                "Sagemcom F@ST {Name} polled: {Model}, {DsCount} DS channels, {UsCount} US channels",
                context.Name, stats.DeviceModel,
                stats.DownstreamChannels.Count, stats.UpstreamChannels.Count);
            return PollResult<CableModemStats>.Ok(stats);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SignInRefusedException ex)
        {
            HoldRefusal(context, credentials, ex);
            return PollResult<CableModemStats>.Failed(ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error polling Sagemcom F@ST {Name} at {Host}", context.Name, context.Host);
            return PollResult<CableModemStats>.Failed(ex switch
            {
                InvalidOperationException => ex.Message,
                JsonException or InvalidDataException => HttpFailureSummary.ForResponse(null, context.Host),
                _ => HttpFailureSummary.Describe(ex, context.Host),
            });
        }
    }

    /// <summary>
    /// Holds a stated refusal for this modem and these credentials. A lockout always holds; a first
    /// refusal of credentials the modem has accepted does not.
    /// </summary>
    private void HoldRefusal(CmPollContext context, SignInCredentials credentials, SignInRefusedException refusal)
    {
        if (!refusal.LockedOut
            && _acceptedCredentials.TryGetValue(context.CacheKey, out var accepted)
            && accepted == credentials
            && _acceptedRefusals.AddOrUpdate(context.CacheKey, 1, (_, n) => n + 1) == 1)
        {
            _logger.LogWarning("Sagemcom F@ST {Name} at {Host}: {Message} These credentials worked before, so the next poll signs in again.",
                context.Name, context.Host, refusal.Message);
            return;
        }

        _signInHolds[context.CacheKey] = new SignInHold(credentials, _time.GetUtcNow() + RefusedSignInHold, refusal.Message);
        _logger.LogWarning("Sagemcom F@ST {Name} at {Host}: {Message} Not signing in again for {Minutes} minutes.",
            context.Name, context.Host, refusal.Message, RefusedSignInHold.TotalMinutes);
    }

    /// <summary>
    /// Signs in, reads every path in one request and signs out. The modem limits how many sessions
    /// may be open, so none is kept between polls.
    /// </summary>
    private async Task<CableModemStats> FetchStatsAsync(
        CmPollContext context, SignInCredentials credentials, CancellationToken cancellationToken)
    {
        using var client = CreateClient(context.Dialer);
        var endpoint = await ResolveEndpointAsync(client, new Uri(CmHttp.BaseUrl(context)), cancellationToken);
        var session = new Session(client, endpoint, credentials.Username, credentials.PasswordHash);

        await session.SignInAsync(cancellationToken);

        _signInHolds.TryRemove(context.CacheKey, out _);
        _acceptedRefusals.TryRemove(context.CacheKey, out _);
        _acceptedCredentials[context.CacheKey] = credentials;

        try
        {
            using var reply = await session.SendAsync(
                PolledPaths.Select((path, id) => new { id, method = "getValue", xpath = path }), cancellationToken);
            return Parse(reply.RootElement, context);
        }
        finally
        {
            await SignOutAsync(session, context.Name);
        }
    }

    /// <summary>
    /// The API's address. The modem redirects plain HTTP to HTTPS, so an empty request finds the
    /// scheme first: nothing derived from the password is sent until it is known.
    /// </summary>
    private static async Task<Uri> ResolveEndpointAsync(HttpClient client, Uri origin, CancellationToken cancellationToken)
    {
        if (origin.Scheme == Uri.UriSchemeHttp)
        {
            using var response = await client.GetAsync(new Uri(origin, ApiPath), cancellationToken);
            origin = CmHttp.HttpsRedirectOrigin(response, origin) ?? origin;
        }

        return new Uri(origin, ApiPath);
    }

    /// <summary>Best effort, and still attempted when the poll was canceled: an open session counts against the limit.</summary>
    private async Task SignOutAsync(Session session, string name)
    {
        try
        {
            using var timeout = new CancellationTokenSource(SignOutTimeout);
            using var _ = await session.SendAsync([new { id = 0, method = "logOut" }], timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            _logger.LogDebug(ex, "Sagemcom F@ST {Name}: sign-out failed", name);
        }
    }

    /// <summary>
    /// One signed-in exchange. Each request is numbered and carries an auth-key: the SHA-512 of the
    /// user, server nonce and password hash, combined with the request number and a client nonce.
    /// </summary>
    private sealed class Session(HttpClient client, Uri endpoint, string username, string passwordHash)
    {
        private object _id = "0";
        private string _nonce = "";
        private int _requestId;

        public async Task SignInAsync(CancellationToken cancellationToken)
        {
            var parameters = new Dictionary<string, object>
            {
                ["user"] = username,
                ["persistent"] = "true",
                // As the web UI sends them. With capability-depth 0 the modem's replies are not valid JSON.
                ["session-options"] = new Dictionary<string, object>
                {
                    ["nss"] = new[] { new { name = "gtw", uri = "http://sagemcom.com/gateway-data" } },
                    ["language"] = "ident",
                    ["context-flags"] = new Dictionary<string, bool> { ["get-content-name"] = true, ["local-time"] = true },
                    ["capability-depth"] = 2,
                    ["capability-flags"] = new Dictionary<string, bool>
                    {
                        ["name"] = true,
                        ["default-value"] = false,
                        ["restriction"] = true,
                        ["description"] = false,
                    },
                    ["time-format"] = "ISO_8601",
                },
            };

            using var reply = await SendAsync([new { id = 0, method = "logIn", parameters }], cancellationToken);

            var session = Callback(reply.RootElement, 0);
            if (Property(session, "id") is { ValueKind: not JsonValueKind.Undefined } id
                && Property(session, "nonce") is { ValueKind: not JsonValueKind.Undefined } nonce)
            {
                _id = id.Clone();
                _nonce = nonce.ToString();
                return;
            }

            throw DescribeSignInError(SignInError(reply.RootElement));
        }

        public async Task<JsonDocument> SendAsync(IEnumerable<object> actions, CancellationToken cancellationToken)
        {
            var requestId = _requestId++;
            var clientNonce = RandomNumberGenerator.GetInt32(int.MaxValue);
            var request = JsonSerializer.Serialize(new
            {
                request = new Dictionary<string, object>
                {
                    ["id"] = requestId,
                    ["session-id"] = _id,
                    ["priority"] = requestId == 0,
                    ["actions"] = actions,
                    ["cnonce"] = clientNonce,
                    ["auth-key"] = AuthKey(username, passwordHash, _nonce, requestId, clientNonce),
                },
            });

            using var content = new FormUrlEncodedContent([new("req", request)]);
            using var response = await client.PostAsync(endpoint, content, cancellationToken);
            response.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        }
    }

    internal static string AuthKey(string username, string passwordHash, string nonce, int requestId, int clientNonce) =>
        Sha512Hex($"{Sha512Hex($"{username}:{nonce}:{passwordHash}")}:{requestId}:{clientNonce}:JSON:{ApiPath}");

    internal static string Sha512Hex(string text) =>
        Convert.ToHexStringLower(SHA512.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>The error name a refused sign-in carries, on the action when it has one, else on the reply.</summary>
    private static string SignInError(JsonElement root)
    {
        var reply = Property(root, "reply");
        var action = CmHttp.JsonString(Property(First(Property(reply, "actions")), "error"), "description");

        return action is null or "XMO_NO_ERR"
            ? CmHttp.JsonString(Property(reply, "error"), "description") ?? ""
            : action;
    }

    private static Exception DescribeSignInError(string error) => error switch
    {
        "" => new InvalidDataException("The sign-in reply named neither a session nor an error."),
        "XMO_MAX_SESSION_COUNT_ERR" or "XMO_EXCLUSIVE_SESSION_ERR" => new InvalidOperationException(
            "The Sagemcom modem has no free session. Sign out of its web page, or wait for the old session to expire."),
        "XMO_LOGIN_RETRY_ERR" => new SignInRefusedException(
            "The Sagemcom modem has locked sign-in after too many attempts. Wait a few minutes, then check the username and password.", lockedOut: true),
        "XMO_AUTHENTICATION_ERR" => new SignInRefusedException(
            "The Sagemcom modem rejected the sign-in. Check the username and password."),
        // Not a statement about the credentials, so it is never held.
        _ => new InvalidOperationException($"The Sagemcom modem did not complete the sign-in ({error})."),
    };

    internal static CableModemStats Parse(JsonElement root, CmPollContext context)
    {
        var downstream = Value(root, DownstreamPath);
        var upstream = Value(root, UpstreamPath);
        if (downstream.ValueKind != JsonValueKind.Array || upstream.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException(
                "The Sagemcom modem signed in but did not return DOCSIS data. Check the account's access level.");
        }

        var state = Value(root, StatusPath).ToString();
        var firmware = Value(root, FirmwarePath).ToString();
        var stats = new CableModemStats
        {
            Timestamp = DateTime.UtcNow,
            DeviceHost = context.Host,
            DeviceName = context.Name,
            DeviceModel = $"Sagemcom {Value(root, ModelPath)}".Trim(),
            DocsisState = state.Length > 0 ? new CmDocsisState(Mode: null, State: state, ReinitReason: null) : null,
            FirmwareVersion = firmware.Length > 0 ? firmware : null,
            UptimeSeconds = Number(Value(root, UptimePath)) is { } uptime ? (long)uptime : null,
        };

        foreach (var channel in downstream.EnumerateArray())
        {
            // An OFDM row lists its profiles' orders run together ("16-QAM4K-QAM2K-QAM"); only the
            // channel width tells it from SC-QAM.
            var isOfdm = Number(channel, "BandWidth") > MaxScQamWidthHz;
            stats.DownstreamChannels.Add(new DsChannel
            {
                ChannelId = (int)(Number(channel, "ChannelID") ?? 0),
                LockStatus = LockStatus(channel),
                Modulation = isOfdm ? "OFDM" : CmValues.FormatModulation(CmHttp.JsonString(channel, "Modulation")),
                Frequency = (long)(Number(channel, "Frequency") ?? 0),
                Power = Power(channel),
                Snr = Number(channel, "SNR"),
                Correctables = (long)(Number(channel, "CorrectableCodewords") ?? 0),
                Uncorrectables = (long)(Number(channel, "UncorrectableCodewords") ?? 0),
            });
        }

        foreach (var channel in upstream.EnumerateArray())
        {
            var channelType = (CmHttp.JsonString(channel, "Modulation") ?? "").ToUpperInvariant();
            stats.UpstreamChannels.Add(new UsChannel
            {
                ChannelId = (int)(Number(channel, "ChannelID") ?? 0),
                LockStatus = LockStatus(channel),
                ChannelType = channelType,
                // An OFDMA row's Frequency lies outside the band it uses, which Frequency31 gives.
                Frequency = channelType == "OFDMA"
                    ? BandCenterHz(CmHttp.JsonString(channel, "Frequency31"))
                    : (long)(Number(channel, "Frequency") ?? 0),
                Power = Power(channel),
                // Reported in ksym/s (5120); stored in sym/s like every other provider.
                SymbolRate = (long)((Number(channel, "SymbolRate") ?? 0) * 1000),
            });
        }

        return stats;
    }

    /// <summary>The center of a "41.500Mhz - 79.475Mhz" band in Hz; 0 when it is not one.</summary>
    internal static long BandCenterHz(string? band)
    {
        var ends = (band ?? "").Split(" - ");
        if (ends.Length != 2)
            return 0;

        var start = CmValues.ParseFrequencyHz(ends[0]);
        var end = CmValues.ParseFrequencyHz(ends[1]);
        return start > 0 && end > 0 ? (start + end) / 2 : 0;
    }

    /// <summary>The value read for a path; undefined when the modem did not return it.</summary>
    private static JsonElement Value(JsonElement root, string path) =>
        Property(Callback(root, Array.IndexOf(PolledPaths, path)), "value");

    /// <summary>The parameters an action returned; undefined when the action is missing or failed.</summary>
    private static JsonElement Callback(JsonElement root, int actionId)
    {
        var actions = Property(Property(root, "reply"), "actions");
        if (actions.ValueKind != JsonValueKind.Array)
            return default;

        var action = actions.EnumerateArray().FirstOrDefault(a => Number(a, "id") == actionId);
        return Property(First(Property(action, "callbacks")), "parameters");
    }

    private static string LockStatus(JsonElement channel) =>
        Property(channel, "LockStatus").ValueKind == JsonValueKind.True ? "Locked" : "Not Locked";

    /// <summary>Power in dBmV. The modem sends single-precision noise (39.299999), so round to its 0.1 steps.</summary>
    private static double? Power(JsonElement channel) =>
        Number(channel, "PowerLevel") is { } power ? Math.Round(power, 1) : null;

    private static double? Number(JsonElement element, string name) => Number(Property(element, name));

    private static double? Number(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static JsonElement First(JsonElement array) =>
        array.ValueKind == JsonValueKind.Array && array.GetArrayLength() > 0 ? array[0] : default;

    private static HttpClient CreateClient(IDeviceDialer dialer)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = DeviceHttp.Via(dialer),
            // A followed redirect would turn the signed POST into a GET.
            AllowAutoRedirect = false,
            // The HTTPS side presents a self-signed certificate.
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        };

        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(TimeoutSeconds) };
    }
}
