using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.WiFi.Models;
using NetworkOptimizer.WiFi.Providers;

namespace NetworkOptimizer.Web.Services.ApAgent;

/// <summary>
/// Turns wifi_client rows into the readings the Wi-Fi rule engine consumes.
///
/// Separate from the source that queries them so the judgment calls - which row is newest, which
/// source wrote it, whether it is still fresh - are testable without an InfluxDB.
/// </summary>
public static class MeasuredClientReducer
{
    /// <summary>Maps the measurement's band tag onto the band the rule engine works in.</summary>
    public static RadioBand BandFromTag(string? tag) => (tag ?? "").Trim().ToLowerInvariant() switch
    {
        "2.4ghz" => RadioBand.Band2_4GHz,
        "5ghz" => RadioBand.Band5GHz,
        "6ghz" => RadioBand.Band6GHz,
        _ => RadioBand.Unknown
    };

    /// <summary>
    /// Whether a row was written by the AP Agent path. The console's stat/sta reports none of these
    /// fields, which the write side states explicitly, so their presence is what tells the two
    /// sources apart on a measurement neither tags with its origin.
    /// </summary>
    public static bool IsAgentMeasured(MonitoringInfluxClient.WifiClientSamplePoint row)
        => row.TxRetries.HasValue || row.TxAttempts.HasValue || row.Ccq.HasValue
            || row.Nss.HasValue || row.LatencyAvgMs.HasValue;

    /// <summary>
    /// The newest AP-measured reading per client, grouped by access point, for the access points in
    /// <paramref name="coveredAps"/> only. A reading older than <paramref name="maxAge"/> is
    /// dropped: an agent that stopped writing hands its access point back to the console rather
    /// than holding it on a stale number.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<MeasuredWirelessClient>> Reduce(
        IReadOnlyList<MonitoringInfluxClient.WifiClientSamplePoint> rows,
        IReadOnlySet<string> coveredAps,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>>? observedBands,
        DateTime now,
        TimeSpan maxAge)
    {
        var newest = new Dictionary<string, MonitoringInfluxClient.WifiClientSamplePoint>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            var clientMac = Normalize(row.ClientMac);
            var apMac = Normalize(row.ApMac);
            if (clientMac.Length == 0 || apMac.Length == 0) continue;
            if (!coveredAps.Contains(apMac)) continue;
            if (!IsAgentMeasured(row)) continue;
            if (now - row.Time > maxAge) continue;
            if (BandFromTag(row.Band) == RadioBand.Unknown) continue;

            if (!newest.TryGetValue(clientMac, out var held) || row.Time > held.Time)
                newest[clientMac] = row;
        }

        var byAp = new Dictionary<string, List<MeasuredWirelessClient>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (clientMac, row) in newest)
        {
            var apMac = Normalize(row.ApMac);
            var client = new MeasuredWirelessClient
            {
                Mac = clientMac,
                ApMac = apMac,
                MeasuredAt = new DateTimeOffset(DateTime.SpecifyKind(row.Time, DateTimeKind.Utc)),
                Band = BandFromTag(row.Band),
                Channel = Positive(row.Channel),
                ChannelWidth = Positive(row.ChannelWidth),
                Signal = row.SignalDbm is { } signal ? (int)Math.Round(signal) : null,
                Noise = row.NoiseDbm is { } noise ? (int)Math.Round(noise) : null,
                Rssi = row.Rssi,
                TxRate = Positive(row.TxRateKbps),
                RxRate = Positive(row.RxRateKbps),
                Satisfaction = row.Satisfaction,
                SatisfactionReason = row.SatisfactionReason,
                SatisfactionSubscores = NetworkOptimizer.WiFi.Helpers.SatisfactionReasons.Parse(row.SatisfactionSubscores),
                ObservedBands = BandsFor(clientMac, observedBands),
            };

            if (!byAp.TryGetValue(apMac, out var list))
            {
                list = new List<MeasuredWirelessClient>();
                byAp[apMac] = list;
            }
            list.Add(client);
        }

        return byAp.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<MeasuredWirelessClient>)kv.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// One history sample per bucket, from the radio that served the client for most of it. Signal and
    /// rates average over that radio's rows. Channel, width and satisfaction take its newest row:
    /// averaging channels 1 and 11 would name one that was never in use.
    /// </summary>
    /// <param name="rows">Raw rows for ONE client, in any order.</param>
    /// <param name="bucket">Bucket duration.</param>
    /// <param name="stride">
    /// The time from one slice to the next when the rows cover only slices of the range. Each band
    /// then gets its own sample, the serving radio's first: a slice can miss the band the console
    /// reports for the whole bucket.
    /// </param>
    public static IReadOnlyList<MeasuredClientSample> ReduceHistory(
        IReadOnlyList<MonitoringInfluxClient.WifiClientSamplePoint> rows,
        TimeSpan bucket,
        TimeSpan? stride = null)
    {
        if (bucket <= TimeSpan.Zero) return Array.Empty<MeasuredClientSample>();

        var retries = RetryPercentages(rows, bucket, stride);
        return rows
            .GroupBy(row => BucketOf(row.Time, bucket))
            .OrderBy(b => b.Key)
            .SelectMany(b => (stride.HasValue ? ServingRadioPerBand(b) : [ServingRadio(b)])
                .Select(serving => Summarize(b.Key, serving, stride.HasValue, retries)))
            .ToList();
    }

    private static IEnumerable<List<MonitoringInfluxClient.WifiClientSamplePoint>> ServingRadioPerBand(
        IEnumerable<MonitoringInfluxClient.WifiClientSamplePoint> bucket)
    {
        var rows = bucket.ToList();
        var serving = ServingRadio(rows);
        var band = BandFromTag(serving[0].Band);
        return rows.GroupBy(r => BandFromTag(r.Band))
            .Where(b => b.Key != band)
            .Select(b => ServingRadio(b))
            .Prepend(serving);
    }

    private static MeasuredClientSample Summarize(
        long bucketStart, List<MonitoringInfluxClient.WifiClientSamplePoint> rows, bool partial,
        IReadOnlyDictionary<(long Bucket, RadioBand Band), double> retries)
    {
        var newest = rows[^1];
        return new MeasuredClientSample
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(bucketStart),
            ApMac = Normalize(newest.ApMac) is { Length: > 0 } ap ? ap : null,
            Band = BandFromTag(newest.Band),
            // Most rows carry only signal and rates, so the newest one that has the value answers.
            Channel = rows.Select(r => Positive(r.Channel)).LastOrDefault(c => c.HasValue),
            ChannelWidth = rows.Select(r => Positive(r.ChannelWidth)).LastOrDefault(w => w.HasValue),
            Signal = rows.Average(r => r.SignalDbm) is { } signal ? (int)Math.Round(signal) : null,
            TxRateKbps = rows.Average(r => Positive(r.TxRateKbps)) is { } tx ? (long)Math.Round(tx) : null,
            RxRateKbps = rows.Average(r => Positive(r.RxRateKbps)) is { } rx ? (long)Math.Round(rx) : null,
            Satisfaction = rows.Select(r => r.Satisfaction).LastOrDefault(s => s.HasValue),
            TxRetryPct = retries.TryGetValue((bucketStart, BandFromTag(newest.Band)), out var pct) ? pct : null,
            IsPartial = partial,
        };
    }

    /// <summary>
    /// TX retry percentage per band and bucket, from the rise of each radio's running counters between
    /// one sample and the next, counted in the bucket the step starts in. Slices are compared with the
    /// next slice, which gives the whole stride between them: inside one, a minute is too few frames.
    ///
    /// A counter that went down restarted with a new association, so that step is left out, as is one
    /// too long to place in its bucket.
    /// </summary>
    private static Dictionary<(long Bucket, RadioBand Band), double> RetryPercentages(
        IReadOnlyList<MonitoringInfluxClient.WifiClientSamplePoint> rows, TimeSpan bucket, TimeSpan? stride)
    {
        var longest = stride is { } s ? s * 1.5 : bucket;
        var shortest = stride is { } t ? t / 2 : TimeSpan.Zero;
        var totals = new Dictionary<(long, RadioBand), (long Retries, long Attempts)>();
        foreach (var radio in rows.Where(r => r.TxRetries.HasValue && r.TxAttempts.HasValue)
            .GroupBy(r => (Ap: Normalize(r.ApMac), Band: BandFromTag(r.Band))))
        {
            MonitoringInfluxClient.WifiClientSamplePoint? last = null;
            foreach (var row in radio.OrderBy(r => r.Time))
            {
                if (last != null && row.Time - last.Time is var step && step >= shortest && step <= longest)
                {
                    var retries = row.TxRetries!.Value - last.TxRetries!.Value;
                    var attempts = row.TxAttempts!.Value - last.TxAttempts!.Value;
                    if (retries >= 0 && attempts >= retries)
                    {
                        var key = (BucketOf(last.Time, bucket), radio.Key.Band);
                        var held = totals.GetValueOrDefault(key);
                        totals[key] = (held.Retries + retries, held.Attempts + attempts);
                    }
                }
                last = row;
            }
        }
        return totals.Where(t => t.Value.Attempts > 0)
            .ToDictionary(t => t.Key, t => 100.0 * t.Value.Retries / t.Value.Attempts);
    }

    private static long BucketOf(DateTime at, TimeSpan bucket)
    {
        var ms = (long)bucket.TotalMilliseconds;
        return new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)).ToUnixTimeMilliseconds() / ms * ms;
    }

    /// <summary>
    /// The rows of the radio that served the client, oldest first. An access point can go on writing a
    /// client that left it, so one that has stopped hearing it loses to one that still does. Then the
    /// radio with the most rows wins, and <see cref="Outranks"/> breaks a tie.
    /// </summary>
    private static List<MonitoringInfluxClient.WifiClientSamplePoint> ServingRadio(
        IEnumerable<MonitoringInfluxClient.WifiClientSamplePoint> bucket)
    {
        List<MonitoringInfluxClient.WifiClientSamplePoint>? best = null;
        foreach (var radio in bucket.GroupBy(r => (Normalize(r.ApMac), BandFromTag(r.Band))))
        {
            var rows = radio.OrderBy(r => r.Time).ToList();
            if (best == null || Serves(rows, best)) best = rows;
        }
        return best!;
    }

    private static bool Serves(
        List<MonitoringInfluxClient.WifiClientSamplePoint> rows,
        List<MonitoringInfluxClient.WifiClientSamplePoint> held)
    {
        var hears = StillHears(rows);
        if (hears != StillHears(held)) return hears;
        return rows.Count != held.Count ? rows.Count > held.Count : Outranks(rows[^1], held[^1]);
    }

    /// <summary>Judged on the newest row that carries idle time: rows without throughput have none.</summary>
    private static bool StillHears(List<MonitoringInfluxClient.WifiClientSamplePoint> rows) =>
        ClientPresence.IsPresent(rows.Select(r => r.IdleSeconds).LastOrDefault(i => i.HasValue), agentMeasured: true);

    private static IReadOnlyCollection<RadioBand> BandsFor(
        string clientMac,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>>? observedBands)
    {
        if (observedBands == null || !observedBands.TryGetValue(clientMac, out var tags))
            return Array.Empty<RadioBand>();

        var bands = new HashSet<RadioBand>();
        foreach (var tag in tags)
        {
            var band = BandFromTag(tag);
            if (band != RadioBand.Unknown) bands.Add(band);
        }
        return bands;
    }

    /// <summary>
    /// Which of two access points claiming a client equally in the same bucket is serving it. Recency says
    /// who wrote last, not who has the client: one still holding a departed station keeps writing.
    /// Idle decides, signal breaks a tie, and a point without idle falls back to recency.
    /// </summary>
    private static bool Outranks(
        MonitoringInfluxClient.WifiClientSamplePoint row,
        MonitoringInfluxClient.WifiClientSamplePoint held)
    {
        if (row.IdleSeconds is { } rowIdle && held.IdleSeconds is { } heldIdle && rowIdle != heldIdle)
            return rowIdle < heldIdle;

        if (row.SignalDbm is { } rowSignal && held.SignalDbm is { } heldSignal
            && Math.Abs(rowSignal - heldSignal) >= ContestedSignalMarginDb)
            return rowSignal > heldSignal;

        return row.Time > held.Time;
    }

    /// <summary>Signal gap before it outranks recency. Wide enough that sample noise never reorders.</summary>
    private const double ContestedSignalMarginDb = 12;

    private static int? Positive(int? value) => value is > 0 ? value : null;

    private static long? Positive(long? value) => value is > 0 ? value : null;

    private static string Normalize(string? mac) => (mac ?? "").Trim().ToLowerInvariant();
}
