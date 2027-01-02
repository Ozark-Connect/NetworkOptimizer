using System.Globalization;
using System.Text.RegularExpressions;
using NetworkOptimizer.Monitoring.Models;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Web.Services.Monitoring;

namespace NetworkOptimizer.Web.Services.OntProviders;

/// <summary>
/// Scrapes AT&amp;T residential gateways (BGW210, BGW320-500/505, BGW620-700) that expose
/// fiber stats via unauthenticated HTTP pages. No login required.
/// Tries port-based scheme first, falls back to the opposite with self-signed cert bypass.
/// </summary>
// TODO: what these gateways report, and what the Dashboard card already shows, is the SFP ONT
// stick rather than the gateway holding it - the stick's vendor and part number are read today,
// just never stored. That is the module/host split CellularModemStats records as
// ModuleVendor/ModuleModel and SoftwareVersion/HostVersion.
public class AttGatewayOntProvider : IOntProvider
{
    private readonly ILogger<AttGatewayOntProvider> _logger;

    private static readonly Regex DdmRegex = new(
        @"<h1>([^<]+?)&nbsp;&nbsp;Currently\s+(-?\d+(?:\.\d+)?)\s*</h1>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // The BGW620's help text for Tx/Rx Power. The BGW320's says "one-tenth of a dBm".
    private static readonly Regex PowerInWattsRegex = new(
        @"Power in\s+W(?:atts)?\s*/\s*10,000,000",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Any <td> on purpose: the BGW620's vendor cells lack the class="col2" the BGW320's have.
    private static readonly Regex KeyValueRegex = new(
        @"<th\s+scope=""row""[^>]*>([^<]+)</th>\s*\n?\s*<td[^>]*>([^<]*)</td>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public AttGatewayOntProvider(ILogger<AttGatewayOntProvider> logger)
    {
        _logger = logger;
    }

    public string ProviderKey => "att-gateway";
    public string DisplayName => "AT&T Gateway (HTTP)";

    public async Task<PollResult<OntStats>> PollAsync(OntPollContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            using var client = CreateHttpClient(context.Dialer);
            var baseUrl = await ResolveBaseUrlAsync(client, context, cancellationToken);
            if (baseUrl == null)
            {
                _logger.LogWarning("Failed to reach AT&T gateway at {Host} via HTTP or HTTPS", context.Host);
                return PollResult<OntStats>.Failed($"No stats could be read from {context.Host}.");
            }

            var stats = new OntStats
            {
                Timestamp = DateTime.UtcNow,
                DeviceHost = context.Host,
                DeviceName = context.Name,
                DeviceModel = "AT&T Gateway"
            };

            var fiberHtml = await FetchPageAsync(client, $"{baseUrl}/cgi-bin/fiberstat.ha", cancellationToken);
            if (fiberHtml == null)
            {
                _logger.LogWarning("Failed to fetch fiberstat.ha from {Host}", context.Host);
                return PollResult<OntStats>.Failed($"No stats could be read from {context.Host}.");
            }

            ParseFiberStat(fiberHtml, stats);

            var broadbandHtml = await FetchPageAsync(client, $"{baseUrl}/cgi-bin/broadbandstatistics.ha", cancellationToken);
            if (broadbandHtml != null)
            {
                ParseBroadbandStatistics(broadbandHtml, stats);
            }

            DerivePonTypeFromWavelength(stats);

            _logger.LogDebug(
                "AT&T gateway {Host} polled: Rx={RxPower} dBm, Tx={TxPower} dBm, {PonType}, BWP={Bwp} Mbps",
                context.Host, stats.RxPowerDbm, stats.TxPowerDbm, stats.PonType, stats.BwpSpeedMbps);

            return PollResult<OntStats>.Ok(stats);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error polling AT&T gateway at {Host}", context.Host);
            return PollResult<OntStats>.Failed(HttpFailureSummary.Describe(ex, context.Host));
        }
    }

    public async Task<(bool Success, string Message)> TestConnectionAsync(
        OntPollContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            using var client = CreateHttpClient(context.Dialer);
            var baseUrl = await ResolveBaseUrlAsync(client, context, cancellationToken);
            if (baseUrl == null)
                return (false, $"Could not reach {context.Host} via HTTP or HTTPS");

            var url = $"{baseUrl}/cgi-bin/fiberstat.ha";
            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return (false, $"HTTP {(int)response.StatusCode} from {context.Host}");

            var html = await response.Content.ReadAsStringAsync(cancellationToken);
            var scheme = baseUrl.StartsWith("https") ? "HTTPS" : "HTTP";
            if (html.Contains("Fiber Status", StringComparison.OrdinalIgnoreCase))
                return (true, $"Connected ({scheme}) to AT&T gateway fiber stats page");

            return (false, "Page returned but does not appear to be the AT&T fiber stats page");
        }
        catch (HttpRequestException ex)
        {
            return (false, HttpFailureSummary.Describe(ex, context.Host));
        }
        catch (TaskCanceledException ex)
        {
            return (false, HttpFailureSummary.Describe(ex, context.Host));
        }
        catch (Exception ex)
        {
            return (false, $"Unexpected error: {ex.Message}");
        }
    }

    internal static void ParseFiberStat(string html, OntStats stats)
    {
        // Parse DDM values from <h1>MetricName&nbsp;&nbsp;Currently VALUE</h1>
        var ddmMatches = DdmRegex.Matches(html);

        // Both signs on purpose: a page of whole numbers stays in tenths of a dBm whatever its help text says.
        var powerInWatts = PowerInWattsRegex.IsMatch(html)
            && ddmMatches.Any(m => m.Groups[2].Value.Contains('.'));

        foreach (Match match in ddmMatches)
        {
            var metricName = match.Groups[1].Value.Trim();
            var reading = match.Groups[2].Value;
            if (powerInWatts)
            {
                ApplyRegisterReading(metricName, reading, stats);
                continue;
            }

            if (!double.TryParse(reading, NumberStyles.Float, CultureInfo.InvariantCulture, out var rawValue))
                continue;

            if (metricName.Contains("Temperature", StringComparison.OrdinalIgnoreCase))
            {
                stats.TemperatureC = rawValue;
            }
            else if (metricName.Contains("Vcc", StringComparison.OrdinalIgnoreCase))
            {
                stats.VoltageV = rawValue;
            }
            else if (metricName.Contains("Tx Bias", StringComparison.OrdinalIgnoreCase))
            {
                stats.BiasMa = rawValue;
            }
            else if (metricName.Contains("Tx Power", StringComparison.OrdinalIgnoreCase))
            {
                stats.TxPowerDbm = rawValue / 10.0;
            }
            else if (metricName.Contains("Rx Power", StringComparison.OrdinalIgnoreCase))
            {
                stats.RxPowerDbm = rawValue / 10.0;
            }
        }

        // Parse key-value table rows
        var kvMatches = KeyValueRegex.Matches(html);
        foreach (Match match in kvMatches)
        {
            var key = match.Groups[1].Value.Trim();
            var value = match.Groups[2].Value.Trim();

            if (string.IsNullOrEmpty(value))
                continue;

            if (key.Contains("Operational Status", StringComparison.OrdinalIgnoreCase))
                stats.OperationalStatus = value;
            else if (key.Equals("Link State", StringComparison.OrdinalIgnoreCase))
                stats.LinkState = value;
            else if (key.Contains("Vendor Name", StringComparison.OrdinalIgnoreCase))
                stats.VendorName = value;
            else if (key.Contains("Vendor PN", StringComparison.OrdinalIgnoreCase))
                stats.VendorPn = value;
            else if (key.Contains("Vendor SN", StringComparison.OrdinalIgnoreCase))
                stats.VendorSn = value;
            else if (key.Contains("Wave Length", StringComparison.OrdinalIgnoreCase))
                stats.WaveLength = value;
        }
    }

    /// <summary>
    /// Applies one BGW620 reading. It prints SFP register values as "whole.remainder" without padding
    /// the remainder, so "0.99" power is 99 thousandths and never 990.
    /// </summary>
    private static void ApplyRegisterReading(string metricName, string reading, OntStats stats)
    {
        if (metricName.Contains("Temperature", StringComparison.OrdinalIgnoreCase))
        {
            // Whole degrees on purpose: the remainder's unit is unknown (both "53.82" and "38.110" occur).
            stats.TemperatureC = UnpaddedValue(reading, 1);
        }
        else if (metricName.Contains("Vcc", StringComparison.OrdinalIgnoreCase))
        {
            stats.VoltageV = UnpaddedValue(reading, 100) / 100.0;
        }
        else if (metricName.Contains("Tx Bias", StringComparison.OrdinalIgnoreCase))
        {
            // Tenths of a mA, never the help text's amperes/500,000: the page's own 756.0 alarm limit
            // would then be more than the 16-bit register can hold.
            stats.BiasMa = UnpaddedValue(reading, 100) / 1000.0;
        }
        else if (metricName.Contains("Tx Power", StringComparison.OrdinalIgnoreCase))
        {
            stats.TxPowerDbm = RegisterPowerToDbm(UnpaddedValue(reading, 1000));
        }
        else if (metricName.Contains("Rx Power", StringComparison.OrdinalIgnoreCase))
        {
            stats.RxPowerDbm = RegisterPowerToDbm(UnpaddedValue(reading, 1000));
        }
    }

    /// <summary>
    /// "whole.remainder" as a count of 1/<paramref name="perWhole"/> units. A
    /// <paramref name="perWhole"/> of 1 ignores the remainder.
    /// </summary>
    private static long? UnpaddedValue(string reading, int perWhole)
    {
        var parts = reading.Split('.');
        if (!long.TryParse(parts[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole))
            return null;
        if (perWhole == 1 || parts.Length == 1)
            return whole * perWhole;

        return long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var remainder)
            ? whole * perWhole + remainder
            : null;
    }

    /// <summary>Power register (0.1 uW) in dBm. Null for zero light, which has no dBm value.</summary>
    private static double? RegisterPowerToDbm(long? register) =>
        register > 0 ? 10 * Math.Log10(register.Value / 10_000.0) : null;

    internal static void ParseBroadbandStatistics(string html, OntStats stats)
    {
        var kvMatches = KeyValueRegex.Matches(html);
        foreach (Match match in kvMatches)
        {
            var key = match.Groups[1].Value.Trim();
            var value = match.Groups[2].Value.Trim();

            if (string.IsNullOrEmpty(value))
                continue;

            if (key.Equals("Broadband Connection", StringComparison.OrdinalIgnoreCase))
            {
                stats.OperationalStatus ??= value;
            }
            else if (key.Contains("PON Link Status", StringComparison.OrdinalIgnoreCase))
            {
                stats.PonLinkStatus = PonLinkStateExtensions.ParsePonLinkState(value);
            }
            else if (key.Contains("Current Speed", StringComparison.OrdinalIgnoreCase)
                     && int.TryParse(value, out var speed))
            {
                stats.BwpSpeedMbps = speed;
            }
        }
    }

    /// <summary>
    /// Derive PON type from the SFP wavelength.
    /// Called after both pages are parsed so wavelength is available.
    /// </summary>
    internal static void DerivePonTypeFromWavelength(OntStats stats)
    {
        if (string.IsNullOrWhiteSpace(stats.WaveLength))
            return;

        var cleaned = stats.WaveLength.Replace("nm", "", StringComparison.OrdinalIgnoreCase).Trim();
        if (!int.TryParse(cleaned, out var nm))
            return;

        // The page shows the gateway's own laser: 1310 nm GPON, 1550 nm AT&T Alt Optics GPON, 1270 nm
        // XGS-PON. AT&T runs no XG-PON, which also uses 1270 nm.
        if (nm is 1310 or 1490 or 1550)
            stats.PonType = "GPON";
        else if (nm is 1577 or 1270)
            stats.PonType = "XGS-PON";
    }

    /// <summary>
    /// Tries port-based scheme first, falls back to opposite on connection/SSL failure.
    /// </summary>
    private async Task<string?> ResolveBaseUrlAsync(
        HttpClient client, OntPollContext context, CancellationToken ct)
    {
        var port = context.Port > 0 ? context.Port : 80;
        var primaryScheme = port == 443 ? "https" : "http";
        var fallbackScheme = primaryScheme == "https" ? "http" : "https";

        var primaryUrl = BuildBaseUrl(context.Host, port, primaryScheme);
        try
        {
            using var response = await client.GetAsync($"{primaryUrl}/", ct);
            return primaryUrl;
        }
        catch (HttpRequestException ex) when (
            ex.InnerException is System.Security.Authentication.AuthenticationException
            || ex.Message.Contains("SSL", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("{Scheme} failed with SSL error for {Host}, trying {Fallback}",
                primaryScheme.ToUpperInvariant(), context.Host, fallbackScheme.ToUpperInvariant());
        }
        catch (HttpRequestException)
        {
            _logger.LogDebug("{Scheme} connection failed for {Host}, trying {Fallback}",
                primaryScheme.ToUpperInvariant(), context.Host, fallbackScheme.ToUpperInvariant());
        }

        var fallbackUrl = BuildBaseUrl(context.Host, port, fallbackScheme);
        try
        {
            using var response = await client.GetAsync($"{fallbackUrl}/", ct);
            _logger.LogInformation("AT&T gateway {Host} reachable via {Scheme}",
                context.Host, fallbackScheme.ToUpperInvariant());
            return fallbackUrl;
        }
        catch
        {
            return null;
        }
    }

    private static HttpClient CreateHttpClient(IDeviceDialer dialer)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = DeviceHttp.Via(dialer),
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
    }

    private static string BuildBaseUrl(string host, int port, string scheme)
    {
        var portSuffix = (scheme == "http" && port == 80) || (scheme == "https" && port == 443)
            ? "" : $":{port}";
        return $"{scheme}://{host}{portSuffix}";
    }

    private async Task<string?> FetchPageAsync(
        HttpClient client, string url, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug("HTTP {StatusCode} fetching {Url}", (int)response.StatusCode, url);
                return null;
            }
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to fetch {Url}", url);
            return null;
        }
    }
}
