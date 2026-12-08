using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NetworkOptimizer.Monitoring.Models;

namespace NetworkOptimizer.Web.Services.CableModemProviders;

/// <summary>
/// The HNAP protocol as ARRIS Surfboard (S33/S34, HNAP firmware SB8200) and Motorola (MB8600/MB8611)
/// modems speak it: the two-phase HMAC login, the HNAP_AUTH header, GetMultipleHNAPs batching, and
/// the "|+|" / "^" channel tables. Only the protocol lives here. Each provider keeps its own HTTP
/// transport (cookies, headers, redirects, scheme detection), because each firmware family is
/// strict about it in a different way.
/// </summary>
internal static class Hnap
{
    internal const string Path = "/HNAP1/";

    /// <summary>The key phase 1 of the login and other unauthenticated calls sign with.</summary>
    internal const string UnauthenticatedKey = "withoutloginkey";

    private const string SoapActionPrefix = "http://purenetworks.com/HNAP1/";
    private const string RowDelimiter = "|+|";
    private const char ColumnDelimiter = '^';

    /// <summary>The HMAC the firmware signs with: MD5 on older firmware, SHA-256 on S33v3/S34.</summary>
    internal enum Digest
    {
        Sha256,
        Md5,
    }

    /// <summary>The SOAPAction header value, quotes included: the quoted form is also what HNAP_AUTH signs.</summary>
    internal static string SoapAction(string action) => $"\"{SoapActionPrefix}{action}\"";

    /// <summary>HMAC of <paramref name="message"/> under <paramref name="key"/>, as uppercase hex.</summary>
    internal static string Hmac(Digest digest, string key, string message)
    {
        using HMAC hmac = digest == Digest.Md5
            ? new HMACMD5(Encoding.UTF8.GetBytes(key))
            : new HMACSHA256(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(message)));
    }

    /// <summary>
    /// The session's private key and the phase 2 login password:
    /// PrivateKey = HMAC(PublicKey + password, Challenge), LoginPassword = HMAC(PrivateKey, Challenge).
    /// </summary>
    internal static (string PrivateKey, string LoginPassword) DeriveKeys(
        Digest digest, string publicKey, string password, string challenge)
    {
        var privateKey = Hmac(digest, publicKey + password, challenge);
        return (privateKey, Hmac(digest, privateKey, challenge));
    }

    /// <summary>
    /// The HNAP_AUTH header: HMAC(PrivateKey, timestamp + SOAPAction), a space, the timestamp. The
    /// timestamp is Unix milliseconds modulo 2,000,000,000,000, as the web UI computes it.
    /// </summary>
    internal static string Auth(Digest digest, string action, string privateKey, long? unixMilliseconds = null)
    {
        var timestamp = ((unixMilliseconds ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) % 2_000_000_000_000)
            .ToString(CultureInfo.InvariantCulture);
        return $"{Hmac(digest, privateKey, timestamp + SoapAction(action))} {timestamp}";
    }

    /// <summary>A Login call body. Phase 1 sends Action "request" and an empty password.</summary>
    internal static Dictionary<string, object> LoginPayload(string action, string username, string loginPassword) => new()
    {
        ["Login"] = new Dictionary<string, string>
        {
            ["Action"] = action,
            ["Username"] = username,
            ["LoginPassword"] = loginPassword,
            ["Captcha"] = "",
            ["PrivateLogin"] = "LoginPassword",
        },
    };

    /// <summary>A GetMultipleHNAPs body asking for every action named, in order.</summary>
    internal static Dictionary<string, object> MultiplePayload(IEnumerable<string> actions)
    {
        var inner = new Dictionary<string, string>();
        foreach (var action in actions)
            inner[action] = "";
        return new Dictionary<string, object> { ["GetMultipleHNAPs"] = inner };
    }

    /// <summary>The phase 1 reply: the challenge, keys, and uid cookie, plus its LoginResult.</summary>
    internal sealed record Challenge(string? PublicKey, string? ChallengeText, string? Uid, string? Result);

    /// <summary>Reads a Login reply; null when it has no LoginResponse object.</summary>
    internal static Challenge? ReadLogin(JsonDocument response)
    {
        if (response.RootElement.ValueKind != JsonValueKind.Object
            || !response.RootElement.TryGetProperty("LoginResponse", out var login)
            || login.ValueKind != JsonValueKind.Object)
            return null;
        return new Challenge(
            StringOrNull(login, "PublicKey"),
            StringOrNull(login, "Challenge"),
            StringOrNull(login, "Cookie"),
            StringOrNull(login, "LoginResult"));
    }

    /// <summary>OK, or OK_CHANGED when the firmware is forcing a password change: both grant a session.</summary>
    internal static bool IsLoginAccepted(string? result) =>
        string.Equals(result, "OK", StringComparison.OrdinalIgnoreCase)
        || string.Equals(result, "OK_CHANGED", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when a GetMultipleHNAPs reply succeeded: wrapped in GetMultipleHNAPsResponse with an OK
    /// GetMultipleHNAPsResult. S33 firmware answers a one-action batch with that action's response
    /// alone, unwrapped; <paramref name="allowUnwrapped"/> accepts it when its own Result is OK.
    /// Never allow it for a session check: S33 also answers GetArrisDeviceStatus that way before login.
    /// </summary>
    internal static bool IsMultipleOk(JsonDocument response, IReadOnlyList<string> actions, bool allowUnwrapped = false)
    {
        var root = response.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return false;
        if (root.TryGetProperty("GetMultipleHNAPsResponse", out var multiple))
            return multiple.ValueKind == JsonValueKind.Object
                && string.Equals(StringOrNull(multiple, "GetMultipleHNAPsResult"), "OK", StringComparison.OrdinalIgnoreCase);

        return allowUnwrapped
            && actions.Count == 1
            && root.TryGetProperty(actions[0] + "Response", out var single)
            && single.ValueKind == JsonValueKind.Object
            && string.Equals(StringOrNull(single, actions[0] + "Result"), "OK", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>One action's response object from a GetMultipleHNAPs reply, wrapped or not.</summary>
    internal static JsonElement? ActionResponse(JsonDocument? response, string action)
    {
        if (response == null || response.RootElement.ValueKind != JsonValueKind.Object)
            return null;
        var root = response.RootElement;
        var container = root.TryGetProperty("GetMultipleHNAPsResponse", out var multiple) && multiple.ValueKind == JsonValueKind.Object
            ? multiple
            : root;
        return container.TryGetProperty(action + "Response", out var element) && element.ValueKind == JsonValueKind.Object
            ? element
            : null;
    }

    /// <summary>A string field of an action response; null when absent or not a string.</summary>
    internal static string? Field(JsonDocument? response, string action, string field) =>
        ActionResponse(response, action) is { } element ? StringOrNull(element, field) : null;

    /// <summary>
    /// Downstream table rows: channel, lock status, modulation, channel ID, frequency, power, SNR,
    /// corrected, uncorrected. A row with no channel ID and no lock status is an unused slot.
    /// </summary>
    internal static void ParseDownstreamRows(string? table, CableModemStats stats)
    {
        if (string.IsNullOrWhiteSpace(table))
            return;

        foreach (var row in table.Split(RowDelimiter))
        {
            var cols = row.Split(ColumnDelimiter);
            if (cols.Length < 9) continue;

            var channel = new DsChannel
            {
                ChannelId = CmValues.ParseInt(cols[3]),
                LockStatus = cols[1].Trim(),
                Modulation = cols[2].Trim(),
                Frequency = CmValues.ParseFrequencyHz(cols[4]),
                Power = CmValues.ParseDouble(cols[5]),
                Snr = CmValues.ParseDouble(cols[6]),
                Correctables = CmValues.ParseLong(cols[7]),
                Uncorrectables = CmValues.ParseLong(cols[8]),
            };

            if (channel.ChannelId > 0 || !string.IsNullOrWhiteSpace(channel.LockStatus))
                stats.DownstreamChannels.Add(channel);
        }
    }

    /// <summary>
    /// Upstream table rows: channel, lock status, channel type, channel ID, symbol rate, frequency,
    /// power. An unreadable power ("-inf" on an unused slot) reads 0.
    /// </summary>
    internal static void ParseUpstreamRows(string? table, CableModemStats stats)
    {
        if (string.IsNullOrWhiteSpace(table))
            return;

        foreach (var row in table.Split(RowDelimiter))
        {
            var cols = row.Split(ColumnDelimiter);
            if (cols.Length < 7) continue;

            var channel = new UsChannel
            {
                ChannelId = CmValues.ParseInt(cols[3]),
                LockStatus = cols[1].Trim(),
                ChannelType = cols[2].Trim(),
                SymbolRate = CmValues.ParseLong(cols[4]),
                Frequency = CmValues.ParseFrequencyHz(cols[5]),
                Power = CmValues.ParseDouble(cols[6]) ?? 0,
            };

            if (channel.ChannelId > 0 || !string.IsNullOrWhiteSpace(channel.LockStatus))
                stats.UpstreamChannels.Add(channel);
        }
    }

    /// <summary>How many rows a channel table string holds; 0 for a blank one.</summary>
    internal static int CountRows(string? table) =>
        string.IsNullOrWhiteSpace(table) ? 0 : table.Split(RowDelimiter).Length;

    private static string? StringOrNull(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
