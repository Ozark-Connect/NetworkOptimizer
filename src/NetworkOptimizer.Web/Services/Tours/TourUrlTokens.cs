using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Audit.Services;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Web.Services.Tours;

/// <summary>
/// Placeholders a step's url may carry, filled in against the site the tour is about to run on.
///
/// A step that wants to land on a particular kind of thing cannot hard-code one: the client, access
/// point or WAN that exists differs per install. Write <c>{name}</c> where landing there is a
/// preference and <c>{!name}</c> where the step is pointless without it.
/// </summary>
public static class TourUrlTokens
{
    /// <summary>
    /// An online wireless client's address: the one with the most LAN speed test results, else a
    /// phone, else whichever comes first.
    /// </summary>
    public const string WifiClientIp = "wifi-client-ip";

    /// <summary>An online client's address, wired or wireless, picked the same way as <see cref="WifiClientIp"/>.</summary>
    public const string ClientIp = "client-ip";

    /// <summary>
    /// An online wired client's address, for a step that pings it: a server or NAS first, then a desktop, since
    /// they stay on and answer; within each, the most LAN speed test results, then the longest connected.
    /// </summary>
    public const string WiredClientIp = "wired-client-ip";

    /// <summary>
    /// The MAC of the online wireless client with the lowest UniFi satisfaction below 100, one UniFi gives
    /// a reason for first. Nothing when every client scores 100.
    /// </summary>
    public const string LowestSatisfactionClientMac = "lowest-satisfaction-client-mac";

    private static readonly string[] Names = [WifiClientIp, ClientIp, WiredClientIp, LowestSatisfactionClientMac];

    /// <summary>One placeholder as it appears in a url.</summary>
    /// <param name="Placeholder">The literal text to substitute, braces included.</param>
    /// <param name="Name">Which token it is.</param>
    /// <param name="Required">True when an unresolved value should drop the step.</param>
    public readonly record struct Use(string Placeholder, string Name, bool Required);

    /// <summary>Every placeholder this url carries.</summary>
    public static IEnumerable<Use> Used(string url)
    {
        foreach (var name in Names)
        {
            var optional = "{" + name + "}";
            if (url.Contains(optional, StringComparison.Ordinal))
                yield return new Use(optional, name, false);

            var required = "{!" + name + "}";
            if (url.Contains(required, StringComparison.Ordinal))
                yield return new Use(required, name, true);
        }
    }
}

/// <summary>
/// Resolves <see cref="TourUrlTokens"/> against a site. Nothing is looked up unless a step actually
/// carries the token, so the common tour costs no console calls.
/// </summary>
public sealed class TourUrlTokenResolver
{
    private readonly SiteConnectionRegistry _connections;
    private readonly SiteContextService _siteContext;
    private readonly SiteDbContextFactory _siteDbFactory;
    private readonly FingerprintDatabaseService _fingerprints;
    private readonly IeeeOuiDatabase _oui;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<TourUrlTokenResolver> _logger;

    /// <summary>Creates the resolver.</summary>
    public TourUrlTokenResolver(
        SiteConnectionRegistry connections,
        SiteContextService siteContext,
        SiteDbContextFactory siteDbFactory,
        FingerprintDatabaseService fingerprints,
        IeeeOuiDatabase oui,
        ILoggerFactory loggerFactory)
    {
        _connections = connections;
        _siteContext = siteContext;
        _siteDbFactory = siteDbFactory;
        _fingerprints = fingerprints;
        _oui = oui;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<TourUrlTokenResolver>();
    }

    /// <summary>A client in the running for <see cref="TourUrlTokens.WifiClientIp"/> or <see cref="TourUrlTokens.ClientIp"/>.</summary>
    /// <param name="Ip">The address the step would land on.</param>
    /// <param name="LanTests">LAN speed test results recorded against the client's MAC.</param>
    /// <param name="NamedPhone">The name or hostname says "phone".</param>
    /// <param name="DetectedPhone">Device detection (fingerprint, vendor, name) calls it a phone.</param>
    public readonly record struct WifiClientCandidate(string Ip, int LanTests, bool NamedPhone, bool DetectedPhone);

    /// <summary>
    /// The client a Client Performance step should open on. Speed test history first, since the page
    /// has the most to show there; then a phone, the device a walk test is done from; then anything.
    /// </summary>
    public static string? PickWifiClient(IReadOnlyList<WifiClientCandidate> candidates)
    {
        if (candidates.Count == 0)
            return null;
        var tested = candidates.Where(c => c.LanTests > 0).OrderByDescending(c => c.LanTests).ToList();
        if (tested.Count > 0)
            return tested[0].Ip;
        foreach (var c in candidates)
            if (c.NamedPhone)
                return c.Ip;
        foreach (var c in candidates)
            if (c.DetectedPhone)
                return c.Ip;
        return candidates[0].Ip;
    }

    /// <summary>A client in the running for <see cref="TourUrlTokens.WiredClientIp"/>.</summary>
    /// <param name="Ip">The address the step would land on.</param>
    /// <param name="Category">What device detection calls it.</param>
    /// <param name="LanTests">LAN speed test results recorded against the client's MAC.</param>
    /// <param name="UptimeSeconds">How long UniFi Network has had it connected.</param>
    public readonly record struct WiredClientCandidate(string Ip, ClientDeviceCategory Category, int LanTests, long UptimeSeconds);

    /// <summary>
    /// The wired client a ping step should open on: one that stays on and answers ping (a server or NAS, then a
    /// desktop) over a camera or a TV in standby; then speed test history; then the longest connected.
    /// </summary>
    public static string? PickWiredClient(IReadOnlyList<WiredClientCandidate> candidates) =>
        candidates
            .OrderBy(c => c.Category switch
            {
                ClientDeviceCategory.Server or ClientDeviceCategory.NAS => 0,
                ClientDeviceCategory.Desktop => 1,
                _ => 2,
            })
            .ThenByDescending(c => c.LanTests)
            .ThenByDescending(c => c.UptimeSeconds)
            .Select(c => c.Ip)
            .FirstOrDefault();

    /// <summary>
    /// Values for every token the given urls use, resolved once per pass. A token maps to null when
    /// the site has nothing to point it at.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string?>> ResolveAsync(IEnumerable<string> urls, string siteSlug)
    {
        var needed = urls.SelectMany(TourUrlTokens.Used)
            .Select(u => u.Name)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var name in needed)
        {
            values[name] = name switch
            {
                TourUrlTokens.WifiClientIp => await ClientIpAsync(siteSlug, wirelessOnly: true),
                TourUrlTokens.ClientIp => await ClientIpAsync(siteSlug, wirelessOnly: false),
                TourUrlTokens.WiredClientIp => await WiredClientIpAsync(siteSlug),
                TourUrlTokens.LowestSatisfactionClientMac => await LowestSatisfactionClientMacAsync(siteSlug),
                _ => null,
            };
        }
        return values;
    }

    /// <summary>
    /// Substitutes resolved tokens. An unresolved optional token takes its query parameter with it,
    /// leaving a url that still works; an unresolved required one returns null, and the caller drops
    /// the step rather than send a viewer somewhere the step is not about.
    /// </summary>
    public static string? Fill(string url, IReadOnlyDictionary<string, string?> values)
    {
        foreach (var use in TourUrlTokens.Used(url))
        {
            values.TryGetValue(use.Name, out var value);
            if (!string.IsNullOrEmpty(value))
                url = url.Replace(use.Placeholder, Uri.EscapeDataString(value), StringComparison.Ordinal);
            else if (use.Required)
                return null;
            else
                url = DropParameter(url, use.Placeholder);
        }
        return url;
    }

    private static string DropParameter(string url, string placeholder)
    {
        var cleaned = Regex.Replace(url, @"[?&][^?&=]*=" + Regex.Escape(placeholder), string.Empty);

        // The dropped parameter may have been the one carrying the '?'.
        if (!cleaned.Contains('?') && cleaned.Contains('&'))
        {
            var at = cleaned.IndexOf('&');
            cleaned = string.Concat(cleaned.AsSpan(0, at), "?", cleaned.AsSpan(at + 1));
        }
        return cleaned;
    }

    private async Task<string?> ClientIpAsync(string siteSlug, bool wirelessOnly)
    {
        try
        {
            var connection = _connections.GetFor(siteSlug);
            if (!connection.IsConnected || connection.Client == null)
                return null;

            var clients = (await connection.Client.GetClientsAsync() ?? new List<UniFiClientResponse>())
                .Where(c => (!wirelessOnly || !c.IsWired) && !string.IsNullOrEmpty(c.BestIp))
                .ToList();
            if (clients.Count == 0)
                return null;

            var tests = await LanTestCountsAsync(siteSlug);
            var detection = new DeviceTypeDetectionService(
                _loggerFactory.CreateLogger<DeviceTypeDetectionService>(),
                await _fingerprints.GetDatabaseAsync(connection),
                _oui,
                _loggerFactory);

            var candidates = clients.Select(c => new WifiClientCandidate(
                c.BestIp!,
                tests.GetValueOrDefault(c.Mac.ToLowerInvariant()),
                SaysPhone(c.Name) || SaysPhone(c.Hostname),
                detection.DetectDeviceType(c).Category == ClientDeviceCategory.Smartphone)).ToList();
            return PickWifiClient(candidates);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Tour could not resolve a client for site {Site}", siteSlug);
            return null;
        }
    }

    private async Task<string?> WiredClientIpAsync(string siteSlug)
    {
        try
        {
            var connection = _connections.GetFor(siteSlug);
            if (!connection.IsConnected || connection.Client == null)
                return null;

            var clients = (await connection.Client.GetClientsAsync() ?? new List<UniFiClientResponse>())
                .Where(c => c.IsWired && !string.IsNullOrEmpty(c.BestIp))
                .ToList();
            if (clients.Count == 0)
                return null;

            var tests = await LanTestCountsAsync(siteSlug);
            var detection = new DeviceTypeDetectionService(
                _loggerFactory.CreateLogger<DeviceTypeDetectionService>(),
                await _fingerprints.GetDatabaseAsync(connection),
                _oui,
                _loggerFactory);

            return PickWiredClient(clients.Select(c => new WiredClientCandidate(
                c.BestIp!,
                detection.DetectDeviceType(c).Category,
                tests.GetValueOrDefault(c.Mac.ToLowerInvariant()),
                c.Uptime)).ToList());
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Tour could not resolve a wired client for site {Site}", siteSlug);
            return null;
        }
    }

    /// <summary>A client in the running for <see cref="TourUrlTokens.LowestSatisfactionClientMac"/>.</summary>
    /// <param name="Mac">The client's MAC.</param>
    /// <param name="Satisfaction">UniFi's satisfaction score.</param>
    /// <param name="Reason">UniFi's satisfaction_reason bitmask.</param>
    public readonly record struct SatisfactionCandidate(string Mac, int? Satisfaction, int? Reason);

    /// <summary>
    /// The client a satisfaction-reasons step should open: the lowest score below 100, preferring one UniFi
    /// names a reason for, since a score without one has nothing extra to show.
    /// </summary>
    public static string? PickLowestSatisfaction(IReadOnlyList<SatisfactionCandidate> candidates) =>
        candidates
            .Where(c => c.Satisfaction is < 100)
            .OrderByDescending(c => NetworkOptimizer.WiFi.Helpers.SatisfactionReasons.From(c.Reason, null).Count > 0)
            .ThenBy(c => c.Satisfaction)
            .ThenBy(c => c.Mac, StringComparer.Ordinal)
            .Select(c => c.Mac)
            .FirstOrDefault();

    private async Task<string?> LowestSatisfactionClientMacAsync(string siteSlug)
    {
        try
        {
            var connection = _connections.GetFor(siteSlug);
            if (!connection.IsConnected || connection.Client == null)
                return null;

            var clients = await connection.Client.GetClientsAsync() ?? new List<UniFiClientResponse>();
            return PickLowestSatisfaction(clients
                .Where(c => !c.IsWired && !string.IsNullOrEmpty(c.Mac))
                .Select(c => new SatisfactionCandidate(c.Mac.ToLowerInvariant(), c.Satisfaction, c.SatisfactionReason))
                .ToList());
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Tour could not resolve a low-satisfaction client for site {Site}", siteSlug);
            return null;
        }
    }

    private static bool SaysPhone(string? name) =>
        !string.IsNullOrEmpty(name) && name.Contains("phone", StringComparison.OrdinalIgnoreCase);

    /// <summary>LAN speed test results per client MAC (lower-case), the same directions Client Performance shows.</summary>
    private async Task<Dictionary<string, int>> LanTestCountsAsync(string siteSlug)
    {
        var isDefault = siteSlug == _siteContext.Slug && _siteContext.IsDefault;
        await using var db = _siteDbFactory.CreateForSite(siteSlug, isDefault);
        var rows = await db.Iperf3Results
            .Where(r => r.ClientMac != null
                && (r.Direction == SpeedTestDirection.ServerToDevice
                    || r.Direction == SpeedTestDirection.ClientToServer
                    || r.Direction == SpeedTestDirection.BrowserToServer))
            .GroupBy(r => r.ClientMac!)
            .Select(g => new { Mac = g.Key, Count = g.Count() })
            .ToListAsync();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in rows)
            counts[row.Mac.ToLowerInvariant()] = counts.GetValueOrDefault(row.Mac.ToLowerInvariant()) + row.Count;
        return counts;
    }
}
