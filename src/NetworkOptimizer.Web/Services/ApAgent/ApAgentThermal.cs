namespace NetworkOptimizer.Web.Services.ApAgent;

/// <summary>
/// Reduces an AP Agent thermal pass to what <c>device_health</c> stores: one CPU temperature and
/// one temperature per band. Research: <c>research/ap-telemetry/ap-temperature-findings.md</c>.
/// </summary>
public static class ApAgentThermalReader
{
    /// <summary>The SoC every measured U7-class access point and the UDR7 runs.</summary>
    public const string Ipq5332 = "qcom,ipq5332";

    /// <summary>
    /// TSENS sensor 14 is <c>cpu-top-thermal</c> in the upstream ipq5332.dtsi; 11 and 12 are the RF
    /// front ends, which run hotter and would overstate the CPU.
    /// </summary>
    public const int Ipq5332CpuSensor = 14;

    /// <summary>The SoC of the U6 Pro (and the rest of the ipq50xx firmware line).</summary>
    public const string Ipq5018 = "qcom,ipq5018";

    /// <summary>
    /// TSENS sensor 2 is <c>cpu-thermal</c> in the upstream ipq5018.dtsi; 1, 3, and 4 are the NSS
    /// core, the top glue, and the Ethernet PHY.
    /// </summary>
    public const int Ipq5018CpuSensor = 2;

    /// <summary>The SoC of the E7 line (ipq95xx firmware).</summary>
    public const string Ipq9574 = "qcom,ipq9574";

    /// <summary>TSENS sensors 10 to 13 are <c>cpu0-thermal</c> to <c>cpu3-thermal</c> in the upstream ipq9574.dtsi, one per core.</summary>
    public static readonly IReadOnlyList<int> Ipq9574CpuSensors = [10, 11, 12, 13];

    /// <summary>The SoC of the U7-LR.</summary>
    public const string Mt7987 = "mediatek,mt7987";

    /// <summary>
    /// The MT7987 zone the firmware's device tree drives the fan from; its siblings are the CPU
    /// subsystem alone and the 2.5G Ethernet PHY. A MediaTek zone is named, not numbered.
    /// </summary>
    public const string Mt7987CpuZone = "soc_thermal";

    // The CPU zones of each SoC whose device tree names them; any other SoC averages its zones.
    // Several zones (one per core) report the hottest.
    private static readonly Dictionary<string, (IReadOnlyList<int> Sensors, string? Zone)> CpuZonesBySoc =
        new(StringComparer.OrdinalIgnoreCase)
        {
            [Ipq5332] = ([Ipq5332CpuSensor], null),
            [Ipq5018] = ([Ipq5018CpuSensor], null),
            [Ipq9574] = (Ipq9574CpuSensors, null),
            [Mt7987] = ([], Mt7987CpuZone),
        };

    /// <summary>Field name prefix for the per-band radio temperatures on <c>device_health</c>.</summary>
    public const string RadioTempFieldPrefix = "radio_temp_c_";

    /// <summary>Every per-band radio temperature field, in band order.</summary>
    public static readonly IReadOnlyList<string> RadioTempFields =
        ["radio_temp_c_2g", "radio_temp_c_5g", "radio_temp_c_6g"];

    // A zone outside this range is a broken or unpopulated sensor, not a reading.
    private const double MinPlausibleC = -40;
    private const double MaxPlausibleC = 150;

    /// <summary>
    /// The CPU temperature: the CPU zone on a SoC whose device tree names one (IPQ5332, IPQ5018,
    /// IPQ9574, MT7987), otherwise the mean of every zone, since an unknown SoC's zone names do not
    /// say which block each one measures.
    /// </summary>
    public static double? CpuTempC(ApAgentThermal? thermal)
    {
        var zones = (thermal?.Zones ?? [])
            .Where(z => z.MilliC is { } mc && mc / 1000.0 is >= MinPlausibleC and <= MaxPlausibleC)
            .ToList();
        if (zones.Count == 0) return null;

        if (thermal!.Soc is { } soc && CpuZonesBySoc.TryGetValue(soc, out var cpuZones))
        {
            var cpu = zones
                .Where(z => (z.Sensor is { } s && cpuZones.Sensors.Contains(s))
                    || (cpuZones.Zone != null && string.Equals(z.Name, cpuZones.Zone, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (cpu.Count > 0) return Math.Round(cpu.Max(z => z.MilliC!.Value) / 1000.0, 1);
        }
        return Math.Round(zones.Average(z => z.MilliC!.Value / 1000.0), 1);
    }

    /// <summary>
    /// Radio temperatures keyed by their <c>device_health</c> field. The scan radio and any radio
    /// without a band are skipped; two radios on one band report the hotter.
    /// </summary>
    public static Dictionary<string, double> RadioTemps(ApAgentRadiosPayload payload)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        var bands = BandsByRadio(payload);
        foreach (var r in payload.Thermal?.Radios ?? [])
        {
            if (r.TempC is not { } t || t is < (int)MinPlausibleC or > (int)MaxPlausibleC) continue;
            if (string.IsNullOrEmpty(r.Radio) || !bands.TryGetValue(r.Radio, out var suffix)) continue;
            var field = RadioTempFieldPrefix + suffix;
            if (!result.TryGetValue(field, out var prev) || t > prev) result[field] = t;
        }
        return result;
    }

    /// <summary>Serving radios' band suffix ("2g", "5g", "6g") by interface name.</summary>
    public static Dictionary<string, string> BandsByRadio(ApAgentRadiosPayload payload)
    {
        var bands = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in payload.Radios)
        {
            if (r.ScanRadio || r.CounterOnly || string.IsNullOrEmpty(r.Name)) continue;
            var suffix = BandSuffix(r.Band ?? r.Radio);
            if (suffix != null) bands[r.Name] = suffix;
        }
        return bands;
    }

    /// <summary>The field suffix for a band token, or null when the token names no band.</summary>
    public static string? BandSuffix(string? bandToken) => ApAgentAirtimeAggregator.MapBandCode(bandToken) switch
    {
        "ng" => "2g",
        "na" => "5g",
        "6e" => "6g",
        _ => null,
    };

    /// <summary>The band label for a field suffix, as the rest of the app writes bands.</summary>
    public static string BandLabel(string suffix) => suffix switch
    {
        "2g" => "2.4 GHz",
        "5g" => "5 GHz",
        "6g" => "6 GHz",
        _ => suffix,
    };
}

/// <summary>A radio that just entered TX thermal throttling.</summary>
/// <param name="Radio">Interface name.</param>
/// <param name="BandSuffix">"2g", "5g" or "6g", or null when the band is unknown.</param>
/// <param name="Level">Throttle level at onset.</param>
/// <param name="TempC">Radio temperature at onset.</param>
public sealed record ApRadioThrottleOnset(string Radio, string? BandSuffix, int Level, int? TempC);

/// <summary>
/// Turns each radio's cumulative throttle entry count and current level into episodes, one onset
/// per episode. A radio opens an episode when its level is above 0 or its entry count rose; it
/// closes once it is back at level 0 with no new entries. The first reading only seeds the count,
/// so a restart never reports throttling that happened before it.
/// </summary>
public sealed class ApAgentThrottleTracker
{
    private readonly Dictionary<string, RadioState> _radios = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    private sealed class RadioState
    {
        public long Entries;
        public bool Open;
    }

    /// <summary>Observes one pass for one access point and returns the radios that started throttling.</summary>
    public IReadOnlyList<ApRadioThrottleOnset> Observe(
        IReadOnlyList<ApAgentRadioThermal> radios, IReadOnlyDictionary<string, string> bandsByRadio)
    {
        var onsets = new List<ApRadioThrottleOnset>();
        lock (_lock)
        {
            foreach (var r in radios)
            {
                if (string.IsNullOrEmpty(r.Radio) || r.Entries is not { } entries) continue;
                var level = r.Level ?? 0;

                if (!_radios.TryGetValue(r.Radio, out var state))
                {
                    // Seed only, unless it is throttling right now: that is live, not history.
                    state = new RadioState { Entries = entries, Open = level > 0 };
                    _radios[r.Radio] = state;
                    if (level > 0) onsets.Add(Onset(r, level, bandsByRadio));
                    continue;
                }

                // A driver reload zeroes the counts: re-seed rather than read a drop as no change.
                var rose = entries > state.Entries;
                state.Entries = entries;
                var throttling = level > 0 || rose;

                if (throttling && !state.Open)
                {
                    state.Open = true;
                    onsets.Add(Onset(r, level, bandsByRadio));
                }
                else if (!throttling && state.Open)
                {
                    state.Open = false;
                }
            }
        }
        return onsets;
    }

    private static ApRadioThrottleOnset Onset(ApAgentRadioThermal r, int level, IReadOnlyDictionary<string, string> bands)
        // A rise seen between polls at level 0 entered and left level 1 at least once.
        => new(r.Radio!, bands.TryGetValue(r.Radio!, out var b) ? b : null, Math.Max(level, 1), r.TempC);
}
