using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using NetworkOptimizer.Monitoring.Models;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Web.Services.Monitoring;

namespace NetworkOptimizer.Web.Services.CableModemProviders;

/// <summary>
/// Cable modem provider for Motorola modems with the HTML web UI (MB7621): a form sign-in to
/// <c>/goform/login</c>, then the <c>MotoConnection.asp</c>, <c>MotoSwInfo.asp</c>, and
/// <c>MotoSnmpLog.asp</c> pages. The MB8611 and MB8600 use HNAP instead (<see cref="MotorolaHnapProvider"/>).
/// </summary>
/// <remarks>
/// The modem tracks the session by client address, not a cookie, and any new sign-in ends the
/// previous one. Each poll signs in, reads, and signs out, so a browser session opened between
/// polls is not held for the 10 minutes the modem would otherwise keep it.
/// </remarks>
public sealed partial class MotorolaHttpProvider : ICableModemProvider, IDisposable
{
    /// <inheritdoc/>
    public string ProviderKey => "motorola-http";

    /// <inheritdoc/>
    public string DisplayName => "Motorola MB7621 (HTTP)";

    /// <inheritdoc/>
    public CmCredentialRequirement Credentials => CmCredentialRequirement.Required;

    /// <inheritdoc/>
    public bool BlankUsernameMeansAdmin => true;

    private const int TimeoutSeconds = 15;
    private const string LoginPath = "/goform/login";
    private const string ConnectionPath = "/MotoConnection.asp";
    private const string SoftwarePath = "/MotoSwInfo.asp";
    private const string LogPath = "/MotoSnmpLog.asp";
    private const string LogoutPath = "/logout.asp";

    private readonly ILogger<MotorolaHttpProvider> _logger;
    private readonly ISiteTimeZones _siteZones;

    // Whether the sign-in page encodes the password, read once per modem from its script.
    private readonly ConcurrentDictionary<string, bool> _encodesPassword = new();

    // Model and software version from MotoSwInfo.asp, read on the first poll of each modem.
    private readonly ConcurrentDictionary<string, (string Model, string? Firmware)> _software = new();

    public MotorolaHttpProvider(ILogger<MotorolaHttpProvider> logger, ISiteTimeZones siteZones)
    {
        _logger = logger;
        _siteZones = siteZones;
    }

    /// <inheritdoc/>
    public async Task<PollResult<CableModemStats>> PollAsync(CmPollContext context, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(context.Host))
            return PollResult<CableModemStats>.Failed("No address is configured for this device.");

        try
        {
            return await PollModemAsync(context, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error polling Motorola HTTP {Name} at {Host}", context.Name, context.Host);
            return PollResult<CableModemStats>.Failed(HttpFailureSummary.Describe(ex, context.Host));
        }
    }

    /// <inheritdoc/>
    public async Task<(bool Success, string Message)> TestConnectionAsync(CmPollContext context, CancellationToken cancellationToken = default)
    {
        var result = await PollAsync(context, cancellationToken);
        return result.Success && result.Stats is { } stats
            ? (true, $"Connected to {stats.DeviceModel} - {stats.DownstreamChannels.Count} downstream, " +
                     $"{stats.UpstreamChannels.Count} upstream channels detected")
            : (false, result.FailureReason!);
    }

    private async Task<PollResult<CableModemStats>> PollModemAsync(CmPollContext context, CancellationToken cancellationToken)
    {
        var baseUrl = CmHttp.BaseUrl(context);
        using var client = CreateHttpClient(context.Dialer);

        if (!_encodesPassword.TryGetValue(context.CacheKey, out var encode))
        {
            var loginPage = await GetStringAsync(client, baseUrl + "/", cancellationToken);
            if (loginPage == SignInRedirect)
                loginPage = await GetStringAsync(client, baseUrl + "/login.asp", cancellationToken);
            encode = ReadEncodesPassword(loginPage);
            if (loginPage != null && EncryptFlagRx().IsMatch(loginPage))
                _encodesPassword[context.CacheKey] = encode;
        }

        var username = string.IsNullOrWhiteSpace(context.Username) ? "admin" : context.Username!;
        var password = context.Password ?? "";
        using (var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["loginUsername"] = username,
            ["loginPassword"] = encode ? EncodePassword(password) : password,
        }))
        using (await client.PostAsync(baseUrl + LoginPath, form, cancellationToken))
        {
        }

        try
        {
            var path = string.IsNullOrWhiteSpace(context.StatusPagePath) ? ConnectionPath : context.StatusPagePath!;
            var html = await GetStringAsync(client, baseUrl + path, cancellationToken);
            if (html == null)
                return PollResult<CableModemStats>.Failed($"No stats could be read from {context.Host}.");
            if (IsLoginPage(html))
                return PollResult<CableModemStats>.Failed(
                    "The Motorola modem rejected the sign-in. Check the username and password.");

            var stats = ParseConnection(html, context);
            if (stats.DownstreamChannels.Count == 0 && stats.UpstreamChannels.Count == 0)
                return PollResult<CableModemStats>.Failed($"No stats could be read from {context.Host}.");

            if (!_software.TryGetValue(context.CacheKey, out var software)
                && await GetStringAsync(client, baseUrl + SoftwarePath, cancellationToken) is { } swHtml
                && !IsLoginPage(swHtml))
            {
                software = ParseSoftware(swHtml);
                _software[context.CacheKey] = software;
            }

            stats.DeviceModel = software.Model ?? "Motorola";
            stats.FirmwareVersion = software.Firmware;
            stats.Events = await ReadEventLogAsync(client, baseUrl, context, stats.Timestamp, cancellationToken);

            _logger.LogDebug(
                "Motorola HTTP {Name} polled: {Model}, {DsCount} DS channels, {UsCount} US channels, {Events} log entries",
                context.Name, stats.DeviceModel, stats.DownstreamChannels.Count, stats.UpstreamChannels.Count, stats.Events.Count);
            return PollResult<CableModemStats>.Ok(stats);
        }
        finally
        {
            await LogoutAsync(client, baseUrl, context, cancellationToken);
        }
    }

    /// <summary>The event log, best effort: a failed read never fails the poll.</summary>
    private async Task<List<CmEvent>> ReadEventLogAsync(
        HttpClient client, string baseUrl, CmPollContext context, DateTime capturedAt, CancellationToken cancellationToken)
    {
        try
        {
            var html = await GetStringAsync(client, baseUrl + LogPath, cancellationToken);
            return html == null || IsLoginPage(html)
                ? []
                : ParseEventLog(html, capturedAt, _siteZones.Cached(context.SiteSlug));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Motorola HTTP {Name}: event log read failed", context.Name);
            return [];
        }
    }

    private async Task LogoutAsync(HttpClient client, string baseUrl, CmPollContext context, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetAsync(baseUrl + LogoutPath, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Motorola HTTP {Name}: sign-out failed", context.Name);
        }
    }

    /// <summary>The page body; a redirect to the sign-in page reads as that page.</summary>
    private static async Task<string?> GetStringAsync(HttpClient client, string url, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(url, cancellationToken);
        if (response.Headers.Location is { } location
            && location.OriginalString.Contains("login", StringComparison.OrdinalIgnoreCase))
            return SignInRedirect;
        return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(cancellationToken) : null;
    }

    private const string SignInRedirect = "<!-- redirected to the sign-in page -->";

    /// <summary>
    /// The password as the sign-in page's script sends it: JavaScript <c>escape()</c>, then Base64.
    /// </summary>
    internal static string EncodePassword(string password)
    {
        var escaped = new StringBuilder();
        foreach (var c in password)
        {
            if (char.IsAsciiLetterOrDigit(c) || "@*_+-./".Contains(c))
                escaped.Append(c);
            else if (c < 256)
                escaped.Append('%').Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
            else
                escaped.Append("%u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
        }

        return Convert.ToBase64String(Encoding.ASCII.GetBytes(escaped.ToString()));
    }

    /// <summary>True unless the sign-in page's script turns password encoding off.</summary>
    internal static bool ReadEncodesPassword(string? loginPage) =>
        loginPage == null || EncryptFlagRx().Match(loginPage) is not { Success: true } match || match.Groups[1].Value != "0";

    internal static bool IsLoginPage(string html) =>
        html == SignInRedirect
        || html.Contains("name=\"loginUsername\"", StringComparison.OrdinalIgnoreCase)
        || html.Contains("action=/goform/login", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// MotoConnection.asp: the startup sequence and uptime rows, then the downstream table (headed
    /// by an SNR column) and the upstream table (headed by a symbol rate column). Unused upstream
    /// slots read "Not Locked" at 0 MHz and are dropped.
    /// </summary>
    internal static CableModemStats ParseConnection(string html, CmPollContext context)
    {
        var stats = new CableModemStats
        {
            Timestamp = DateTime.UtcNow,
            DeviceHost = context.Host,
            DeviceName = context.Name,
            DeviceModel = "Motorola",
        };

        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        Dictionary<string, int>? downstream = null, upstream = null;
        foreach (var row in doc.DocumentNode.SelectNodes("//tr") ?? Enumerable.Empty<HtmlNode>())
        {
            var cells = row.SelectNodes("./td|./th")?.Select(Clean).ToList();
            if (cells == null || cells.Count < 2)
                continue;

            if (cells.Contains("Lock Status"))
            {
                var columns = cells.Select((text, index) => (text, index)).ToDictionary(c => c.text, c => c.index);
                downstream = cells.Any(c => c.StartsWith("SNR", StringComparison.Ordinal)) ? columns : null;
                upstream = cells.Any(c => c.StartsWith("Symb. Rate", StringComparison.Ordinal)) ? columns : null;
                continue;
            }

            if (!int.TryParse(cells[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                downstream = upstream = null;
                ApplyStatusRow(cells, stats);
                continue;
            }

            if (downstream != null)
            {
                stats.DownstreamChannels.Add(new DsChannel
                {
                    ChannelId = CmValues.ParseInt(Cell(cells, downstream, "Channel ID")),
                    LockStatus = Cell(cells, downstream, "Lock Status"),
                    Modulation = Cell(cells, downstream, "Modulation"),
                    Frequency = CmValues.ParseFrequencyHz(Cell(cells, downstream, "Freq. (MHz)")),
                    Power = CmValues.ParseDouble(Cell(cells, downstream, "Pwr (dBmV)")),
                    Snr = CmValues.ParseDouble(Cell(cells, downstream, "SNR (dB)")),
                    Correctables = CmValues.ParseLong(Cell(cells, downstream, "Corrected")),
                    Uncorrectables = CmValues.ParseLong(Cell(cells, downstream, "Uncorrected")),
                });
            }
            else if (upstream != null)
            {
                var channel = new UsChannel
                {
                    ChannelId = CmValues.ParseInt(Cell(cells, upstream, "Channel ID")),
                    LockStatus = Cell(cells, upstream, "Lock Status"),
                    ChannelType = Cell(cells, upstream, "Channel Type"),
                    Frequency = CmValues.ParseFrequencyHz(Cell(cells, upstream, "Freq. (MHz)")),
                    Power = CmValues.ParseDouble(Cell(cells, upstream, "Pwr (dBmV)")),
                    SymbolRate = CmValues.ParseLong(Cell(cells, upstream, "Symb. Rate (Ksym/sec)")) * 1000,
                };
                if (channel.Frequency > 0 || channel.LockStatus.Equals("Locked", StringComparison.OrdinalIgnoreCase))
                    stats.UpstreamChannels.Add(channel);
            }
        }

        return stats;
    }

    private static void ApplyStatusRow(List<string> cells, CableModemStats stats)
    {
        switch (cells[0])
        {
            case "System Up Time":
                stats.UptimeSeconds = CmValues.ParseUptimeSeconds(cells[1]);
                break;
            case "Boot State" when cells.Count > 2 && cells[2].Length > 0:
                stats.DocsisState = new CmDocsisState(Mode: null, State: cells[2], ReinitReason: null);
                break;
        }
    }

    /// <summary>MotoSwInfo.asp: "Software Version 7621-5.7.1.5" names the model by its first four digits.</summary>
    internal static (string Model, string? Firmware) ParseSoftware(string html)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        foreach (var row in doc.DocumentNode.SelectNodes("//tr") ?? Enumerable.Empty<HtmlNode>())
        {
            var cells = row.SelectNodes("./td")?.Select(Clean).ToList();
            if (cells is not { Count: >= 2 } || cells[0] != "Software Version" || cells[1].Length == 0)
                continue;

            var model = ModelPrefixRx().Match(cells[1]) is { Success: true } m ? $"Motorola MB{m.Groups[1].Value}" : "Motorola";
            return (model, cells[1]);
        }

        return ("Motorola", null);
    }

    /// <summary>
    /// MotoSnmpLog.asp: rows of ctime-style time ("Mon Feb 23 06:35:36 2026", or "Time Not
    /// Established" before the clock syncs), priority ("Critical (3)"), and CableLabs text, on
    /// the modem's wall clock, read in the site's zone.
    /// </summary>
    internal static List<CmEvent> ParseEventLog(string html, DateTime capturedAt, TimeZoneInfo? siteZone)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var events = new List<CmEvent>();
        var stamps = new List<CmEventLog.WallClock?>();
        var inLog = false;
        foreach (var row in doc.DocumentNode.SelectNodes("//tr") ?? Enumerable.Empty<HtmlNode>())
        {
            var cells = row.SelectNodes("./td|./th")?.Select(Clean).ToList();
            if (cells == null || cells.Count != 3)
                continue;
            if (cells[0] == "Time" && cells[1] == "Priority")
            {
                inLog = true;
                continue;
            }
            if (!inLog || cells[2].Length == 0)
                continue;

            var level = PriorityRx().Match(cells[1]) is { Success: true } p
                && CmEventLog.PriorityName(int.Parse(p.Groups[1].Value, CultureInfo.InvariantCulture)) is { Length: > 0 } name
                ? name
                : cells[1];
            var message = CmEventLog.StripTrailer(cells[2]);
            events.Add(new CmEvent
            {
                Level = level,
                Text = message,
                Raw = $"{cells[0]} {cells[2]}",
                Kind = CmEventLog.Classify(message),
            });
            stamps.Add(CmEventLog.ParseCtime(cells[0]));
        }

        var (ordered, times) = CmEventLog.OldestFirst(events, CmEventLog.Resolve(stamps, capturedAt, siteZone));
        CmEventLog.AssignTimes(ordered, times);
        return ordered;
    }

    private static string Cell(List<string> cells, Dictionary<string, int> columns, string header) =>
        columns.TryGetValue(header, out var index) && index < cells.Count ? cells[index] : "";

    private static string Clean(HtmlNode node) =>
        WhitespaceRx().Replace(WebUtility.HtmlDecode(node.InnerText).Replace(' ', ' '), " ").Trim();

    [GeneratedRegex(@"isEncryptPswd\s*=\s*(\d)")]
    private static partial Regex EncryptFlagRx();

    [GeneratedRegex(@"^(\d{4})-")]
    private static partial Regex ModelPrefixRx();

    [GeneratedRegex(@"\((\d)\)")]
    private static partial Regex PriorityRx();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRx();

    private static HttpClient CreateHttpClient(IDeviceDialer dialer)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = DeviceHttp.Via(dialer),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = false,
            UseCookies = true,
            CookieContainer = new CookieContainer(),
        };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(TimeoutSeconds) };
    }

    public void Dispose()
    {
        _encodesPassword.Clear();
        _software.Clear();
    }
}
