using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetworkOptimizer.Core;
using NetworkOptimizer.Core.Models;
using NetworkOptimizer.Monitoring.Models;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.Monitoring;

namespace NetworkOptimizer.Web.Services.OntProviders;

/// <summary>
/// Reads the AT&amp;T BGW720 gateway's built-in ONT. Unlike the BGW620, BGW320, and BGW210
/// (<see cref="AttGatewayOntProvider"/>), it serves no fiberstat.ha page: its web UI reads the
/// TR-181 data model as JSON from POST /seBatch, which needs no sign-in for the XPON branch.
/// </summary>
[VendorSpecific("AT&T", "BGW720 prplWare /seBatch: TR-181 Device.XPON objects as path + parameters")]
public sealed class AttBgw720OntProvider : IOntProvider
{
    private const int TimeoutSeconds = 15;
    private const string BatchPath = "/seBatch";
    private const string AniPath = "Device.XPON.ONU.1.ANI.1.";
    private const string RequestBody = $$"""[{"action":"Get","path":"{{AniPath}}"}]""";

    /// <summary>TR-181's Temperature value for "no good reading": below absolute zero.</summary>
    private const double NoTemperatureReading = -274;

    private readonly ILogger<AttBgw720OntProvider> _logger;

    public AttBgw720OntProvider(ILogger<AttBgw720OntProvider> logger)
    {
        _logger = logger;
    }

    public string ProviderKey => "att-bgw720";
    public string DisplayName => "AT&T BGW720 (HTTP)";

    public async Task<PollResult<OntStats>> PollAsync(OntPollContext context, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(context.Host))
        {
            _logger.LogWarning("AT&T BGW720 poll requested but Host is empty (config {Id})", context.Id);
            return PollResult<OntStats>.Failed("No address is configured for this device.");
        }

        try
        {
            var stats = ParseStats(await FetchAsync(context, cancellationToken));
            if (stats == null)
            {
                _logger.LogWarning("AT&T BGW720 {Name} at {Host} answered without XPON stats", context.Name, context.Host);
                return PollResult<OntStats>.Failed(HttpFailureSummary.ForResponse(null, context.Host));
            }

            stats.DeviceHost = context.Host;
            stats.DeviceName = context.Name;

            _logger.LogDebug(
                "AT&T BGW720 {Name} polled: Rx={Rx} dBm, Tx={Tx} dBm, {PonType}, State={State}",
                context.Name, stats.RxPowerDbm, stats.TxPowerDbm, stats.PonType, stats.PonLinkStatus);

            return PollResult<OntStats>.Ok(stats);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error polling AT&T BGW720 {Name} at {Host}", context.Name, context.Host);
            return PollResult<OntStats>.Failed(HttpFailureSummary.Describe(ex, context.Host));
        }
    }

    public async Task<(bool Success, string Message)> TestConnectionAsync(
        OntPollContext context, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(context.Host))
            return (false, "Host is empty");

        try
        {
            var stats = ParseStats(await FetchAsync(context, cancellationToken));
            if (stats == null)
                return (false, HttpFailureSummary.ForResponse(null, context.Host));

            return (true,
                $"Connected ({SchemeFor(context).ToUpperInvariant()}) - RX: {stats.RxPowerDbm?.ToString("F1") ?? "?"} dBm, TX: {stats.TxPowerDbm?.ToString("F1") ?? "?"} dBm");
        }
        catch (Exception ex)
        {
            return (false, HttpFailureSummary.Describe(ex, context.Host));
        }
    }

    private static async Task<string> FetchAsync(OntPollContext context, CancellationToken cancellationToken)
    {
        using var client = new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = DeviceHttp.Via(context.Dialer),
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        })
        {
            Timeout = TimeSpan.FromSeconds(TimeoutSeconds),
        };

        // Never PostAsJsonAsync: it sends a chunked body and a charset the web UI's own request does not have.
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(RequestBody));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var response = await client.PostAsync($"{BuildBaseUrl(context)}{BatchPath}", content, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    /// <summary>
    /// Maps a /seBatch reply to stats. Null when it is not JSON, the read was refused, or it
    /// carries neither optics nor an activation state.
    /// </summary>
    internal static OntStats? ParseStats(string json)
    {
        List<BatchResult?>? results;
        try
        {
            results = JsonSerializer.Deserialize<List<BatchResult?>>(json);
        }
        catch (JsonException)
        {
            return null;
        }

        var objects = results?
            .Where(r => r?.Status is null or 200)
            .SelectMany(r => r?.Response ?? [])
            .ToList() ?? [];

        AniParameters? Section(string relativePath) =>
            objects.FirstOrDefault(o => o.Path == AniPath + relativePath)?.Parameters;

        var ani = Section("");
        var optics = Section("Transceiver.1.");
        var activation = Section("TC.ONUActivation.");
        var phy = Section("TC.PM.PHY.");

        var state = PonLinkStateExtensions.ParsePonLinkState(activation?.OnuState);
        if (optics?.RxPower is null && optics?.TxPower is null && state == PonLinkState.Unknown)
            return null;

        var stats = new OntStats
        {
            Timestamp = DateTime.UtcNow,
            DeviceModel = "BGW720",
            RxPowerDbm = optics?.RxPower / 10.0,
            TxPowerDbm = optics?.TxPower / 10.0,
            TemperatureC = optics?.Temperature is > NoTemperatureReading ? optics.Temperature : null,
            VoltageV = optics?.Voltage / 1000.0,
            BiasMa = optics?.Bias / 1000.0,
            PonType = ToPonType(ani?.PonMode) ?? ToPonType(optics?.PonMode),
            OperationalStatus = ani?.Status,
            LinkState = state.ToDisplayString(),
            PonLinkStatus = state,
            VendorName = optics?.VendorName,
            VendorPn = optics?.VendorPartNumber,
            VendorSn = activation?.SerialNumber,
            FecErrors = phy?.UncorrectableFecCodewords,
            // LastChange counts from the last status change, so it is uptime only while the link is up.
            LinkUptimeSeconds = ani?.Status == "Up" ? ani.LastChange : null,
        };

        var known = state != PonLinkState.Unknown;
        // SfpUptimeS stays unset: LastChange restarts with the link, and that field means a reboot.
        // The activation object's VendorID is the ONU's own vendor, never the OLT's.
        stats.Pon = new PonSupplementalStats
        {
            RxPowerDbm = stats.RxPowerDbm,
            TxPowerDbm = stats.TxPowerDbm,
            TemperatureC = stats.TemperatureC,
            VoltageV = stats.VoltageV,
            BiasMa = stats.BiasMa,
            PloamStateRaw = known ? (int)state : null,
            PonLinkStatus = known ? state.ToInfluxValue() : null,
            OnuId = activation?.OnuId,
            GemPorts = Section("TC.GEM.")?.PortNumberOfEntries,
            FecErrors = stats.FecErrors,
            FecCorrectedWords = phy?.CorrectedFecCodewords,
            HecUncorrected = phy?.HeaderHecErrorCount,
        };

        return stats;
    }

    /// <summary>TR-181 PONMode ("G-PON", "XGS-PON", ...) in the spelling the other providers record.</summary>
    private static string? ToPonType(string? ponMode) => ponMode switch
    {
        null or "" or "Unknown" => null,
        "G-PON" => "GPON",
        _ => ponMode,
    };

    private static string SchemeFor(OntPollContext context) => context.Port == 443 ? "https" : "http";

    private static string BuildBaseUrl(OntPollContext context)
    {
        var portSuffix = context.Port is <= 0 or 80 or 443 ? "" : $":{context.Port}";
        return $"{SchemeFor(context)}://{context.Host}{portSuffix}";
    }

    /// <summary>One action's result in a /seBatch reply.</summary>
    internal sealed class BatchResult
    {
        [JsonPropertyName("status")]
        [JsonConverter(typeof(FlexibleIntConverter))]
        public int? Status { get; set; }

        [JsonPropertyName("response")]
        [JsonConverter(typeof(FlexibleObjectListConverter<DataModelObject>))]
        public List<DataModelObject>? Response { get; set; }
    }

    /// <summary>One TR-181 object: its full path and the parameters directly on it.</summary>
    internal sealed class DataModelObject
    {
        [JsonPropertyName("path")]
        [JsonConverter(typeof(FlexibleScalarStringConverter))]
        public string? Path { get; set; }

        [JsonPropertyName("parameters")]
        [JsonConverter(typeof(FlexibleObjectConverter<AniParameters>))]
        public AniParameters? Parameters { get; set; }
    }

    /// <summary>
    /// The parameters read from any object under the ANI. Each object fills only its own, so
    /// always read them through the object's path.
    /// </summary>
    internal sealed class AniParameters
    {
        // ANI.1.
        [JsonPropertyName("Status")]
        [JsonConverter(typeof(FlexibleScalarStringConverter))]
        public string? Status { get; set; }

        /// <summary>Seconds since the ANI entered its current status.</summary>
        [JsonPropertyName("LastChange")]
        [JsonConverter(typeof(FlexibleNullableLongConverter))]
        public long? LastChange { get; set; }

        /// <summary>On the ANI and on the transceiver: "Unknown", "G-PON", "XG-PON", "NG-PON2" or "XGS-PON".</summary>
        [JsonPropertyName("PONMode")]
        [JsonConverter(typeof(FlexibleScalarStringConverter))]
        public string? PonMode { get; set; }

        // ANI.1.TC.ONUActivation.
        /// <summary>"O1" to "O9", with "O2-3" for the XG(S)-PON serial number state.</summary>
        [JsonPropertyName("ONUState")]
        [JsonConverter(typeof(FlexibleScalarStringConverter))]
        public string? OnuState { get; set; }

        [JsonPropertyName("ONUID")]
        [JsonConverter(typeof(FlexibleNullableLongConverter))]
        public long? OnuId { get; set; }

        [JsonPropertyName("SerialNumber")]
        [JsonConverter(typeof(FlexibleScalarStringConverter))]
        public string? SerialNumber { get; set; }

        // ANI.1.TC.GEM.
        [JsonPropertyName("PortNumberOfEntries")]
        [JsonConverter(typeof(FlexibleNullableLongConverter))]
        public long? PortNumberOfEntries { get; set; }

        // ANI.1.TC.PM.PHY.
        [JsonPropertyName("CorrectedFECCodewords")]
        [JsonConverter(typeof(FlexibleNullableLongConverter))]
        public long? CorrectedFecCodewords { get; set; }

        [JsonPropertyName("UncorrectableFECCodewords")]
        [JsonConverter(typeof(FlexibleNullableLongConverter))]
        public long? UncorrectableFecCodewords { get; set; }

        [JsonPropertyName("HeaderHECErrorCount")]
        [JsonConverter(typeof(FlexibleNullableLongConverter))]
        public long? HeaderHecErrorCount { get; set; }

        // ANI.1.Transceiver.1.
        /// <summary>0.1 dBm.</summary>
        [JsonPropertyName("RxPower")]
        [JsonConverter(typeof(FlexibleDoubleConverter))]
        public double? RxPower { get; set; }

        /// <summary>0.1 dBm.</summary>
        [JsonPropertyName("TxPower")]
        [JsonConverter(typeof(FlexibleDoubleConverter))]
        public double? TxPower { get; set; }

        /// <summary>Degrees Celsius; -274 means no good reading.</summary>
        [JsonPropertyName("Temperature")]
        [JsonConverter(typeof(FlexibleDoubleConverter))]
        public double? Temperature { get; set; }

        /// <summary>mV.</summary>
        [JsonPropertyName("Voltage")]
        [JsonConverter(typeof(FlexibleDoubleConverter))]
        public double? Voltage { get; set; }

        /// <summary>uA.</summary>
        [JsonPropertyName("Bias")]
        [JsonConverter(typeof(FlexibleDoubleConverter))]
        public double? Bias { get; set; }

        [JsonPropertyName("VendorName")]
        [JsonConverter(typeof(FlexibleScalarStringConverter))]
        public string? VendorName { get; set; }

        [JsonPropertyName("VendorPartNumber")]
        [JsonConverter(typeof(FlexibleScalarStringConverter))]
        public string? VendorPartNumber { get; set; }
    }
}
