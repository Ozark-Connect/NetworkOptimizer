using System.Net;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.WiFi.Models;
using NetworkOptimizer.WiFi.Services;

namespace NetworkOptimizer.WiFi;

/// <summary>
/// Shared helper methods for WiFi analysis components.
/// </summary>
public static class WiFiAnalysisHelpers
{
    /// <summary>
    /// Each radio's utilization average and peak over a set of per-AP report rows, keyed by
    /// lowercase AP MAC and band. Rows without an AP MAC are skipped: they cannot be attributed.
    /// </summary>
    public static Dictionary<(string Mac, RadioBand Band), (double Avg, double Peak)> UtilizationByRadio(
        IEnumerable<SiteWiFiMetrics> rows)
    {
        var result = new Dictionary<(string, RadioBand), (double, double)>();
        foreach (var byAp in rows.Where(r => !string.IsNullOrEmpty(r.ApMac)).GroupBy(r => r.ApMac!.ToLowerInvariant()))
        {
            foreach (var band in new[] { RadioBand.Band2_4GHz, RadioBand.Band5GHz, RadioBand.Band6GHz })
            {
                var values = byAp
                    .Select(r => r.ByBand.TryGetValue(band, out var b) ? b.ChannelUtilization : null)
                    .OfType<double>()
                    .ToList();
                if (values.Count > 0)
                    result[(byAp.Key, band)] = (values.Average(), values.Max());
            }
        }
        return result;
    }

    /// <summary>
    /// Each radio's TX retry percentage over a set of per-AP report rows, and its highest single row.
    /// Retries over attempts, never the mean of the rows' percentages: a nearly idle five minutes with a
    /// few failed frames would count as much as a busy one.
    /// </summary>
    public static Dictionary<(string Mac, RadioBand Band), (double Pct, double Peak)> TxRetriesByRadio(
        IEnumerable<SiteWiFiMetrics> rows)
    {
        var result = new Dictionary<(string, RadioBand), (double, double)>();
        var counts = rows.Where(r => !string.IsNullOrEmpty(r.ApMac))
            .SelectMany(r => r.ByBand.Select(b => (Radio: (r.ApMac!.ToLowerInvariant(), b.Key), Row: b.Value)))
            .Where(x => x.Row is { TxRetries: >= 0, WifiTxAttempts: > 0 });
        foreach (var radio in counts.GroupBy(x => x.Radio))
        {
            static double Pct(double retries, double attempts) => Math.Min(100, 100 * retries / attempts);
            result[radio.Key] = (
                Pct(radio.Sum(x => (double)x.Row.TxRetries!.Value), radio.Sum(x => (double)x.Row.WifiTxAttempts!.Value)),
                radio.Max(x => Pct(x.Row.TxRetries!.Value, x.Row.WifiTxAttempts!.Value)));
        }
        return result;
    }

    /// <summary>Each radio's utilization and TX retries over the same rows.</summary>
    public static Dictionary<(string Mac, RadioBand Band), RadioHour> HourByRadio(IReadOnlyCollection<SiteWiFiMetrics> rows)
    {
        var utilization = UtilizationByRadio(rows);
        var retries = TxRetriesByRadio(rows);
        return utilization.Keys.Union(retries.Keys).ToDictionary(k => k, k =>
        {
            (double Avg, double Peak)? u = utilization.TryGetValue(k, out var uv) ? uv : null;
            (double Pct, double Peak)? r = retries.TryGetValue(k, out var rv) ? rv : null;
            return new RadioHour(u?.Avg, u?.Peak, r?.Pct, r?.Peak);
        });
    }

    /// <summary>
    /// Whether UniFi's "Auto" TX power mode does real auto-power-leveling.
    /// Currently false because Auto is effectively just "High" in UniFi Network.
    /// Set to true once UniFi implements actual automatic power adjustment.
    /// </summary>
    public static bool SupportsAutoPowerLeveling => false;

    // Friendly model names of desktop APs. Dream Routers are left out: they are always the gateway.
    private static readonly HashSet<string> DesktopApModels = new(StringComparer.OrdinalIgnoreCase)
    {
        "UX", "UX7"
    };

    /// <summary>
    /// Whether the AP is a UniFi Express or Express 7 running as an AP, so it can be moved. A wall or
    /// ceiling mount cannot, and neither can a gateway: the WAN cable decides where it sits.
    /// </summary>
    public static bool IsMovableAp(AccessPointSnapshot ap) => !ap.IsGateway && DesktopApModels.Contains(ap.Model);

    /// <summary>
    /// Whether any of the AP's radios on <paramref name="bands"/> can still transmit louder: not
    /// set to High (or Auto, which is High while <see cref="SupportsAutoPowerLeveling"/> is false)
    /// and below its maximum. True when no radio on those bands reports, so the advice is kept.
    /// </summary>
    public static bool CanRaiseTxPower(AccessPointSnapshot ap, IEnumerable<RadioBand> bands)
    {
        var bandSet = bands.ToHashSet();
        var radios = ap.Radios.Where(r => bandSet.Contains(r.Band)).ToList();
        return radios.Count == 0 || radios.Any(r => !IsAtFullPower(r));
    }

    private static bool IsAtFullPower(RadioSnapshot radio)
    {
        var mode = radio.TxPowerMode;
        if (string.Equals(mode, "high", StringComparison.OrdinalIgnoreCase)) return true;
        if (!SupportsAutoPowerLeveling && string.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase)) return true;
        return radio.TxPower.HasValue && radio.MaxTxPower.HasValue && radio.TxPower >= radio.MaxTxPower;
    }

    /// <summary>Names joined for a sentence: "A", "A and B", "A, B, and C".</summary>
    public static string JoinNames(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "",
        1 => names[0],
        2 => $"{names[0]} and {names[1]}",
        _ => string.Join(", ", names.Take(names.Count - 1)) + $", and {names[^1]}"
    };

    /// <summary>
    /// Sort access points by IP address (ascending, proper numeric sorting).
    /// APs without valid IPs are placed at the end. A gateway with built-in Wi-Fi sorts by its LAN
    /// address: this is the order every AP list in Wi-Fi Optimizer shows.
    /// </summary>
    public static List<AccessPointSnapshot> SortByIp(IEnumerable<AccessPointSnapshot> aps)
    {
        return aps
            .OrderBy(ap => NetworkUtilities.IpSortKey(string.IsNullOrEmpty(ap.DisplayIp) ? ap.Ip : ap.DisplayIp), StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Sort wireless clients by IP address (ascending, proper numeric sorting).
    /// Clients without valid IPs are placed at the end.
    /// </summary>
    public static List<WirelessClientSnapshot> SortByIp(IEnumerable<WirelessClientSnapshot> clients)
    {
        return clients
            .OrderBy(c =>
            {
                if (!string.IsNullOrEmpty(c.Ip) && IPAddress.TryParse(c.Ip, out var ip))
                {
                    var bytes = ip.GetAddressBytes();
                    if (bytes.Length == 4)
                        return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
                }
                return uint.MaxValue;
            })
            .ToList();
    }

    /// <summary>
    /// Filters out APs that are mesh parent/child pairs on the same channel.
    /// Mesh pairs must be on the same channel to communicate, so it's expected.
    /// Returns APs that would cause actual co-channel interference.
    /// </summary>
    public static List<AccessPointSnapshot> FilterOutMeshPairs(
        List<AccessPointSnapshot> apsOnChannel,
        RadioBand band,
        int channel) =>
        FilterOutMeshPairs(apsOnChannel, band, _ => channel);

    /// <summary>
    /// <see cref="FilterOutMeshPairs(List{AccessPointSnapshot}, RadioBand, int)"/> for a group
    /// whose radios overlap in spectrum without sharing a primary: <paramref name="channelOf"/>
    /// gives each AP's own primary on the band.
    /// </summary>
    public static List<AccessPointSnapshot> FilterOutMeshPairs(
        List<AccessPointSnapshot> apsOnChannel,
        RadioBand band,
        Func<AccessPointSnapshot, int> channelOf)
    {
        if (apsOnChannel.Count < 2)
            return apsOnChannel;

        // Build a set of mesh relationships for this band/channel
        var meshPairs = new HashSet<(string childMac, string parentMac)>();
        foreach (var ap in apsOnChannel)
        {
            if (ap.IsMeshChild &&
                !string.IsNullOrEmpty(ap.MeshParentMac) &&
                ap.MeshUplinkUsesChannel(band, channelOf(ap)))
            {
                meshPairs.Add((ap.Mac.ToLowerInvariant(), ap.MeshParentMac.ToLowerInvariant()));
            }
        }

        if (!meshPairs.Any())
            return apsOnChannel;

        // Remove APs that are part of a mesh pair (both parent and child)
        // But only if ALL APs on this channel are part of mesh pairs
        var meshMacs = new HashSet<string>();
        foreach (var (child, parent) in meshPairs)
        {
            meshMacs.Add(child);
            meshMacs.Add(parent);
        }

        // Keep APs that are NOT in any mesh pair, plus any "leftover" mesh APs if they're also
        // on the channel with non-mesh APs
        var nonMeshAps = apsOnChannel
            .Where(ap => !meshMacs.Contains(ap.Mac.ToLowerInvariant()))
            .ToList();

        // If some APs remain that aren't in mesh pairs, return them
        // This handles the case where there's a mesh pair PLUS another AP on the channel
        if (nonMeshAps.Any())
        {
            return nonMeshAps;
        }

        // If ALL APs are part of mesh pairs, then there's no actual interference issue
        // (the mesh pairs need to be on the same channel)
        return new List<AccessPointSnapshot>();
    }

    /// <summary>
    /// Get the interference threshold for a given band. Per-band facility for future
    /// tuning (e.g., 2.4 GHz may warrant a different threshold given only 3 channels).
    /// </summary>
    public static double GetInterferenceThresholdDbm(RadioBand band) => band switch
    {
        RadioBand.Band2_4GHz => -70.0,
        _ => -70.0
    };

    /// <summary>
    /// Filter APs on the same channel by propagation modeling. Removes APs whose signal
    /// doesn't reach any other AP on the channel (i.e., they're too far apart to interfere).
    /// APs not placed on the map are kept (assume interference).
    /// </summary>
    public static List<AccessPointSnapshot> FilterByPropagation(
        List<AccessPointSnapshot> aps,
        RadioBand band, int channel,
        ApPropagationContext propCtx,
        PropagationService propagationSvc) =>
        FilterByPropagation(aps, band, _ => channel, propCtx, propagationSvc);

    /// <summary>
    /// <see cref="FilterByPropagation(List{AccessPointSnapshot}, RadioBand, int, ApPropagationContext, PropagationService)"/>
    /// for a group whose radios overlap in spectrum without sharing a primary:
    /// <paramref name="channelOf"/> gives each AP's own primary on the band.
    /// </summary>
    public static List<AccessPointSnapshot> FilterByPropagation(
        List<AccessPointSnapshot> aps,
        RadioBand band, Func<AccessPointSnapshot, int> channelOf,
        ApPropagationContext propCtx,
        PropagationService propagationSvc)
    {
        var bandStr = band.ToPropagationBand();

        // Build PropagationAp with current TX power for each placed AP
        var placed = new List<(AccessPointSnapshot Snapshot, PropagationAp Prop)>();
        var unplaced = new List<AccessPointSnapshot>();

        foreach (var ap in aps)
        {
            var macLower = ap.Mac.ToLowerInvariant();
            if (propCtx.ApsByMac.TryGetValue(macLower, out var propAp))
            {
                // Override TX power from live radio data for this specific band/channel
                var channel = channelOf(ap);
                var radio = ap.Radios.FirstOrDefault(r => r.Band == band && r.Channel == channel);
                var txPower = radio?.TxPower ?? propAp.TxPowerDbm;
                var antennaGain = radio?.AntennaGain ?? propAp.AntennaGainDbi;

                var clone = propAp.WithRadio(txPower, antennaGain, radio?.AntennaMode ?? propAp.AntennaMode);
                placed.Add((ap, clone));
            }
            else
            {
                unplaced.Add(ap); // Not placed on map - keep in results (assume interference)
            }
        }

        if (placed.Count < 2)
        {
            // 0 or 1 placed APs - can't do pairwise check, return all
            return aps;
        }

        // Check all placed pairs
        var interferingMacs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < placed.Count; i++)
        {
            for (int j = i + 1; j < placed.Count; j++)
            {
                if (propagationSvc.DoApsInterfere(placed[i].Prop, placed[j].Prop, bandStr,
                    propCtx.WallsByFloor, propCtx.Buildings, GetInterferenceThresholdDbm(band)))
                {
                    interferingMacs.Add(placed[i].Snapshot.Mac);
                    interferingMacs.Add(placed[j].Snapshot.Mac);
                }
            }
        }

        // Return: unplaced APs (assume interference) + placed APs that actually interfere
        var result = new List<AccessPointSnapshot>(unplaced);
        result.AddRange(placed.Where(p => interferingMacs.Contains(p.Snapshot.Mac)).Select(p => p.Snapshot));
        return result;
    }
}
