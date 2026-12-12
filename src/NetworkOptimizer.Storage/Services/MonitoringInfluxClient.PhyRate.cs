using InfluxDB.Client.Api.Domain;
using InfluxDB.Client.Writes;

namespace NetworkOptimizer.Storage.Services;

/// <summary>
/// Rate at signal: each wireless client's median TX PHY rate per 3 dB signal bucket, per hour, AP and band.
/// Written as <c>phy_*</c> fields on the hourly <c>wifi_client</c> rows in the longterm bucket (client_mac is a
/// tag there), so a reader over two weeks reads tagged rollup rows instead of pivoting every raw point.
/// </summary>
public partial class MonitoringInfluxClient
{
    /// <summary>1: median TX rate and sample count per 3 dB signal bucket, the hour's width and channel.</summary>
    public const int PhyRollupVersion = 1;

    /// <summary>Weakest signal that counts: below it the rate follows the signal, not the radio.</summary>
    public const int PhySignalFloorDbm = -67;

    /// <summary>Width of a signal bucket.</summary>
    public const int PhySignalBucketDb = 3;

    /// <summary>Idle time, in seconds, above which a sample's rate is stale and left out.</summary>
    public const int PhyActiveIdleSeconds = 5;

    /// <summary>The bucket a signal falls in, named by its weakest dBm: -67 covers -67 to -65.</summary>
    public static int PhySignalBucket(double signalDbm) =>
        PhySignalFloorDbm + PhySignalBucketDb * (int)Math.Floor((signalDbm - PhySignalFloorDbm) / PhySignalBucketDb);

    private const string PhyFieldPrefix = "phy_s";

    /// <summary>One client's hour on one radio: the width and channel it was measured at, and its rate per bucket.</summary>
    public sealed record WifiClientPhyHour(
        DateTime Hour, string ApMac, string Band, string ClientMac, int WidthMhz, int? Channel,
        IReadOnlyDictionary<int, PhyBucket> Buckets);

    /// <summary>A signal bucket's median TX rate and how many samples it came from.</summary>
    public readonly record struct PhyBucket(long MedianKbps, int Samples);

    /// <summary>
    /// Rolls one hour of 5 and 6 GHz client samples into rate at signal. Full points only (they carry the
    /// width), active clients only, signal at or above <see cref="PhySignalFloorDbm"/>. A client whose width
    /// changed inside the hour keeps the samples at its most common width.
    /// </summary>
    public async Task<int> RollupWifiClientPhyHourAsync(DateTime hourStart, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket)) return 0;
        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(hourStart)}, stop: {ToFluxInstant(hourStart.AddHours(1))})
  |> filter(fn: (r) => r._measurement == ""wifi_client"" and (r.band == ""5ghz"" or r.band == ""6ghz""))
  |> filter(fn: (r) => r._field == ""client_mac"" or r._field == ""signal_dbm"" or r._field == ""tx_rate_kbps"" or r._field == ""channel_width"" or r._field == ""channel"" or r._field == ""idle_seconds"")
  |> pivot(rowKey: [""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.client_mac and exists r.channel_width and exists r.signal_dbm and exists r.tx_rate_kbps)
  |> keep(columns: [""device_mac"", ""band"", ""client_mac"", ""signal_dbm"", ""tx_rate_kbps"", ""channel_width"", ""channel"", ""idle_seconds""])
  |> group()";

        var samples = new Dictionary<(string Ap, string Band, string Client), List<(int Width, int? Channel, double Signal, double Tx)>>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            if (record.GetValueByKey("client_mac") is not string client || client.Length == 0) continue;
            if (record.GetValueByKey("device_mac") is not string ap || ap.Length == 0) continue;
            if (record.GetValueByKey("band") is not string band || band.Length == 0) continue;
            if (AsDoubleOrNull(record.GetValueByKey("signal_dbm")) is not double signal || signal < PhySignalFloorDbm) continue;
            if (AsDoubleOrNull(record.GetValueByKey("tx_rate_kbps")) is not double tx || tx <= 0) continue;
            if (AsDoubleOrNull(record.GetValueByKey("channel_width")) is not double width || width <= 0) continue;
            if (AsDoubleOrNull(record.GetValueByKey("idle_seconds")) is double idle && idle > PhyActiveIdleSeconds) continue;
            var channel = AsDoubleOrNull(record.GetValueByKey("channel")) is double ch && ch > 0 ? (int?)(int)ch : null;
            var key = (NormalizeMac(ap), band, NormalizeMac(client));
            if (!samples.TryGetValue(key, out var list)) samples[key] = list = [];
            list.Add(((int)width, channel, signal, tx));
        }

        var written = 0;
        foreach (var ((ap, band, client), list) in samples)
        {
            var width = list.GroupBy(s => s.Width).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).First().Key;
            var atWidth = list.Where(s => s.Width == width).ToList();
            var channel = atWidth.Where(s => s.Channel.HasValue).GroupBy(s => s.Channel!.Value)
                .OrderByDescending(g => g.Count()).Select(g => (int?)g.Key).FirstOrDefault();

            var point = PointData.Measurement("wifi_client")
                .Tag("device_mac", ap)
                .Tag("band", band)
                .Tag("client_mac", client)
                .Field("phy_width", (long)width)
                .Field("phy_v", (long)PhyRollupVersion)
                .Timestamp(hourStart.ToUniversalTime(), WritePrecision.Ns);
            if (channel is int c) point = point.Field("phy_channel", (long)c);
            foreach (var bucket in atWidth.GroupBy(s => PhySignalBucket(s.Signal)))
            {
                var rates = bucket.Select(s => s.Tx).OrderBy(t => t).ToList();
                var median = rates.Count % 2 == 1 ? rates[rates.Count / 2] : (rates[rates.Count / 2 - 1] + rates[rates.Count / 2]) / 2;
                point = point
                    .Field($"{PhyFieldPrefix}{-bucket.Key}_kbps", (long)Math.Round(median))
                    .Field($"{PhyFieldPrefix}{-bucket.Key}_n", (long)rates.Count);
            }
            Enqueue(point, longterm: true);
            written++;
        }
        return written;
    }

    /// <summary>The newest hour rate at signal has been rolled at the current version, or null.</summary>
    public Task<DateTime?> QueryLastPhyRollupHourAsync(CancellationToken ct = default) => PhyRollupEdgeAsync("max", ct);

    /// <summary>The oldest such hour, or null.</summary>
    public Task<DateTime?> QueryFirstPhyRollupHourAsync(CancellationToken ct = default) => PhyRollupEdgeAsync("min", ct);

    private async Task<DateTime?> PhyRollupEdgeAsync(string edge, CancellationToken ct)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket)) return null;
        var flux = $@"from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: -400d)
  |> filter(fn: (r) => r._measurement == ""wifi_client"" and r._field == ""phy_v"" and r._value >= {PhyRollupVersion})
  |> keep(columns: [""_time""])
  |> group()
  |> {edge}(column: ""_time"")";
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var t = record.GetTimeInDateTime();
            if (t != null) return ToUtc(t.Value);
        }
        return null;
    }

    /// <summary>Every client hour of rate at signal in the range, from the longterm rollup rows.</summary>
    public async Task<IReadOnlyList<WifiClientPhyHour>> QueryWifiClientPhyHoursAsync(DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket)) return Array.Empty<WifiClientPhyHour>();
        var flux = $@"from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""wifi_client"" and r._field =~ /^phy_/)
  |> pivot(rowKey: [""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.phy_v and r.phy_v >= {PhyRollupVersion} and exists r.phy_width)";

        var result = new List<WifiClientPhyHour>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            if (record.GetTimeInDateTime() is not DateTime t) continue;
            if (record.GetValueByKey("client_mac") is not string client || client.Length == 0) continue;
            if (record.GetValueByKey("device_mac") is not string ap || ap.Length == 0) continue;
            if (record.GetValueByKey("band") is not string band || band.Length == 0) continue;
            if (AsDoubleOrNull(record.GetValueByKey("phy_width")) is not double width || width <= 0) continue;
            var buckets = new Dictionary<int, PhyBucket>();
            foreach (var (name, value) in record.Values)
            {
                if (!name.StartsWith(PhyFieldPrefix, StringComparison.Ordinal) || !name.EndsWith("_kbps", StringComparison.Ordinal)) continue;
                if (!int.TryParse(name.AsSpan(PhyFieldPrefix.Length, name.Length - PhyFieldPrefix.Length - "_kbps".Length),
                        System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var weakest)) continue;
                if (AsDoubleOrNull(value) is not double kbps || kbps <= 0) continue;
                var n = AsDoubleOrNull(record.GetValueByKey($"{PhyFieldPrefix}{weakest}_n")) ?? 0;
                if (n <= 0) continue;
                buckets[-weakest] = new PhyBucket((long)kbps, (int)n);
            }
            if (buckets.Count == 0) continue;
            var channel = AsDoubleOrNull(record.GetValueByKey("phy_channel")) is double ch && ch > 0 ? (int?)(int)ch : null;
            result.Add(new WifiClientPhyHour(ToUtc(t), NormalizeMac(ap), band, NormalizeMac(client), (int)width, channel, buckets));
        }
        return result;
    }
}
