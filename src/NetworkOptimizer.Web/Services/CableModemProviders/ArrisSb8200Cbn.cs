using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using NetworkOptimizer.Monitoring.Models;
using NetworkOptimizer.Monitoring.Providers;

namespace NetworkOptimizer.Web.Services.CableModemProviders;

/// <summary>
/// The SB8200v3 AC01 firmware, a Compal (CBN) platform: POSTs to <c>/xml/getter.xml</c> and
/// <c>/xml/setter.xml</c> select a function by <c>fun</c> number, and each carries the current
/// <c>sessionToken</c> cookie as its <c>token</c> field. The server rotates that cookie on every reply.
/// </summary>
internal static class ArrisSb8200Cbn
{
    private const string LoginPagePath = "/common_page/login.html";
    private const string GetterPath = "/xml/getter.xml";
    private const string SetterPath = "/xml/setter.xml";

    private const int FunGlobal = 1;
    private const int FunUpstreamOfdma = 6;
    private const int FunDownstreamOfdm = 9;
    private const int FunDownstream = 10;
    private const int FunUpstream = 11;
    private const int FunLogin = 15;
    private const int FunLogout = 16;
    private const int FunCodewords = 19;

    /// <summary>
    /// Sign in, read every channel table, and log out, as the firmware's own pages do. The outcome
    /// follows <c>Login.js</c>: a sign-in reply without "successful" is a refusal, and one with
    /// "MaxAttemptReached" is a lockout.
    /// </summary>
    internal static async Task<(CableModemStats? Stats, ArrisSurfboardHttpProvider.Sb8200Outcome Outcome)> PollAsync(
        HttpClient client, CookieContainer cookies, string baseUrl, CmPollContext context,
        ILogger logger, CancellationToken cancellationToken)
    {
        // The login page sets the first sessionToken.
        using (var page = await client.GetAsync(baseUrl + LoginPagePath, cancellationToken))
        {
            if (!page.IsSuccessStatusCode)
                return (null, ArrisSurfboardHttpProvider.MissFor(page.StatusCode));
        }

        // The login script encrypts with the model name from the global settings, readable signed out.
        var hwModel = (await GetAsync(client, cookies, baseUrl, FunGlobal, cancellationToken))
            ?.Root?.Element("HwModel")?.Value.Trim();
        var token = SessionToken(cookies, baseUrl);
        if (string.IsNullOrEmpty(hwModel) || token == null)
            return (null, ArrisSurfboardHttpProvider.Sb8200Outcome.NotThisFirmware);

        var reply = await PostAsync(client, cookies, baseUrl, SetterPath, cancellationToken,
            ("fun", FunLogin.ToString(CultureInfo.InvariantCulture)),
            ("Username", Encrypt(context.Username ?? "admin", token, hwModel)),
            ("Password", Encrypt(context.Password ?? "", token, hwModel)));
        if (reply == null)
        {
            logger.LogDebug("ARRIS SB8200 sign-in (Cbn) for {Host}: the setter returned an error status", context.Host);
            return (null, ArrisSurfboardHttpProvider.Sb8200Outcome.Failed);
        }
        if (!reply.Contains("successful", StringComparison.Ordinal))
        {
            var lockedOut = reply.Contains("MaxAttemptReached", StringComparison.Ordinal);
            logger.LogDebug("ARRIS SB8200 sign-in (Cbn) failed for {Host}: {Reply}",
                context.Host, lockedOut ? "too many attempts, the modem has locked sign-in for a while" : "rejected");
            return (null, lockedOut
                ? ArrisSurfboardHttpProvider.Sb8200Outcome.LockedOut
                : ArrisSurfboardHttpProvider.Sb8200Outcome.Refused);
        }

        // The login script stores the SID from "successful;SID=<n>" as a cookie.
        var sid = reply.Split("SID=", 2).ElementAtOrDefault(1)?.Trim();
        cookies.Add(new Uri(baseUrl), new Cookie("SID", long.TryParse(sid, out _) ? sid : "0"));

        try
        {
            var global = await GetAsync(client, cookies, baseUrl, FunGlobal, cancellationToken);
            var codewords = await GetAsync(client, cookies, baseUrl, FunCodewords, cancellationToken);
            var ofdm = await GetAsync(client, cookies, baseUrl, FunDownstreamOfdm, cancellationToken);
            var downstream = await GetAsync(client, cookies, baseUrl, FunDownstream, cancellationToken);
            var upstream = await GetAsync(client, cookies, baseUrl, FunUpstream, cancellationToken);
            var ofdma = await GetAsync(client, cookies, baseUrl, FunUpstreamOfdma, cancellationToken);
            return (Parse(global, downstream, codewords, ofdm, upstream, ofdma, context), ArrisSurfboardHttpProvider.Sb8200Outcome.Ok);
        }
        finally
        {
            try
            {
                await PostAsync(client, cookies, baseUrl, SetterPath, cancellationToken,
                    ("fun", FunLogout.ToString(CultureInfo.InvariantCulture)));
            }
            catch (Exception ex) when (ex is HttpRequestException
                || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // Logout is best-effort
            }
        }
    }

    /// <summary>
    /// <c>CBN_Encrypt</c> from the firmware: AES-256-CBC with PKCS7, key SHA-256 and IV MD5 of the
    /// session token, then base64 of <c>HS:{model}:{hex ciphertext}</c>.
    /// </summary>
    internal static string Encrypt(string text, string sessionToken, string hwModel)
    {
        var tokenBytes = Encoding.UTF8.GetBytes(sessionToken);
        using var aes = Aes.Create();
        aes.Key = SHA256.HashData(tokenBytes);
        var cipher = aes.EncryptCbc(Encoding.UTF8.GetBytes(text), MD5.HashData(tokenBytes), PaddingMode.PKCS7);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes($"HS:{hwModel}:{Convert.ToHexStringLower(cipher)}"));
    }

    /// <summary>
    /// Build the stats from the getter replies, with the rules of the firmware's status page:
    /// channel ID 0 and inactive OFDM or disabled OFDMA channels are not listed, and "1" or "YES"
    /// is locked. Any reply may be null.
    /// </summary>
    internal static CableModemStats Parse(
        XDocument? global, XDocument? downstream, XDocument? codewords, XDocument? ofdm,
        XDocument? upstream, XDocument? ofdma, CmPollContext context)
    {
        var settings = global?.Root;
        var hwModel = Text(settings, "HwModel");
        var stats = new CableModemStats
        {
            Timestamp = DateTime.UtcNow,
            DeviceHost = context.Host,
            DeviceName = context.Name,
            DeviceModel = "ARRIS " + (hwModel.Length > 0 ? hwModel : "SB8200"),
            FirmwareVersion = NullIfEmpty(Text(settings, "SwVersion")),
            UptimeSeconds = CmValues.ParseUptimeSeconds(Text(settings, "cm_system_uptime")),
        };
        if (Text(settings, "cm_status") is { Length: > 0 } status)
            stats.DocsisState = new CmDocsisState(Mode: NullIfEmpty(Text(settings, "cm_docsis_mode")), State: status, ReinitReason: null);

        var counts = new Dictionary<int, (long Correctables, long Uncorrectables)>();
        foreach (var signal in Rows(codewords, "signal"))
            counts.TryAdd(Int(signal, "dsid"), (Long(signal, "correctable"), Long(signal, "uncorrectable")));

        foreach (var row in Rows(downstream, "downstream"))
        {
            var id = Int(row, "chid");
            if (id == 0)
                continue;
            counts.TryGetValue(id, out var cw);
            stats.DownstreamChannels.Add(new DsChannel
            {
                ChannelId = id,
                LockStatus = Lock(Text(row, "IsLocked")),
                Modulation = CmValues.FormatModulation(Text(row, "mod")),
                Frequency = Long(row, "freq"),
                Power = CmValues.ParseDouble(Text(row, "pow")),
                Snr = CmValues.ParseDouble(Text(row, "snr")),
                Correctables = cw.Correctables,
                Uncorrectables = cw.Uncorrectables,
            });
        }

        // The page lists an OFDM channel at its PLC frequency, power, and MER.
        foreach (var row in Rows(ofdm, "downstream"))
        {
            if (Text(row, "ofdmIsActive") == "0")
                continue;
            stats.DownstreamChannels.Add(new DsChannel
            {
                ChannelId = Int(row, "dsid"),
                LockStatus = Lock(Text(row, "ofdmIsLocked")),
                Modulation = "OFDM",
                Frequency = Long(row, "plcFrequency"),
                Power = CmValues.ParseDouble(Text(row, "PLCPower")),
                Snr = CmValues.ParseDouble(Text(row, "PlcScAvgMer")),
                Correctables = Long(row, "ofdmCorrected"),
                Uncorrectables = Long(row, "ofdmUncorrectable"),
            });
        }

        foreach (var row in Rows(upstream, "upstream"))
        {
            var id = Int(row, "usid");
            if (id == 0)
                continue;
            stats.UpstreamChannels.Add(new UsChannel
            {
                ChannelId = id,
                LockStatus = Lock(Text(row, "usLocked")),
                ChannelType = "SC-QAM",
                Modulation = NullIfEmpty(CmValues.FormatModulation(Text(row, "mod"))),
                Frequency = Long(row, "freq"),
                Power = CmValues.ParseDouble(Text(row, "power")) ?? 0,
                // Megasymbols per second ("5.120").
                SymbolRate = (long)Math.Round((CmValues.ParseDouble(Text(row, "srate")) ?? 0) * 1_000_000),
            });
        }

        foreach (var row in Rows(ofdma, "upstream"))
        {
            var id = Int(row, "usid");
            if (id == 0 || Text(row, "Power") == "OFF" || Text(row, "STATE") == "DISABLED")
                continue;
            stats.UpstreamChannels.Add(new UsChannel
            {
                ChannelId = id,
                LockStatus = Lock(Text(row, "ofdmaLocked")),
                ChannelType = "OFDMA",
                Frequency = (long)(CmValues.ParseDouble(Text(row, "centerFreq")) ?? 0),
                Power = CmValues.ParseDouble(Text(row, "repPower1_6")) ?? 0,
            });
        }

        return stats;
    }

    private static async Task<XDocument?> GetAsync(
        HttpClient client, CookieContainer cookies, string baseUrl, int fun, CancellationToken cancellationToken)
    {
        var body = await PostAsync(client, cookies, baseUrl, GetterPath, cancellationToken,
            ("fun", fun.ToString(CultureInfo.InvariantCulture)));
        if (string.IsNullOrWhiteSpace(body))
            return null;
        try
        {
            return XDocument.Parse(body);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// POST a getter or setter call the way the firmware's jQuery does: <c>token</c> first, then the
    /// fields, with the headers its pages send. Returns the body, or null on a non-success status.
    /// </summary>
    private static async Task<string?> PostAsync(
        HttpClient client, CookieContainer cookies, string baseUrl, string path, CancellationToken cancellationToken,
        params (string Name, string Value)[] fields)
    {
        var form = new List<KeyValuePair<string, string>> { new("token", SessionToken(cookies, baseUrl) ?? "") };
        form.AddRange(fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value)));

        using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + path)
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        request.Headers.Add("Origin", baseUrl);
        request.Headers.Referrer = new Uri(baseUrl + LoginPagePath);

        using var response = await client.SendAsync(request, cancellationToken);
        return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(cancellationToken) : null;
    }

    private static string? SessionToken(CookieContainer cookies, string baseUrl) =>
        cookies.GetCookies(new Uri(baseUrl))["sessionToken"]?.Value;

    private static IEnumerable<XElement> Rows(XDocument? doc, string name) =>
        doc?.Root?.Elements(name) ?? Enumerable.Empty<XElement>();

    private static string Text(XElement? parent, string name) => parent?.Element(name)?.Value.Trim() ?? "";

    private static int Int(XElement row, string name) => CmValues.ParseInt(Text(row, name));

    private static long Long(XElement row, string name) => CmValues.ParseLong(Text(row, name));

    private static string Lock(string value) =>
        value is "1" or "YES" ? "Locked" : "Not Locked";

    private static string? NullIfEmpty(string value) => value.Length > 0 ? value : null;
}
