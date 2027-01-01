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
    /// <summary>
    /// 1: median TX rate and sample count per 3 dB signal bucket, the hour's width and channel. Deliberately not raised
    /// when a floor below moves: that rebuilds weeks of hours on every site, and a bucket an older hour lacks is never compared.
    /// </summary>
    public const int PhyRollupVersion = 1;

    /// <summary>
    /// Weakest signal that counts on a band: where SignalClassification's "good" ends. Below it the rate follows the
    /// signal and the interference around the client more than the radio.
    /// </summary>
    public static int PhySignalFloorDbm(string band) => band == "6ghz" ? -78 : -70;

    /// <summary>Where the buckets are counted from. Never moves with the floors: stored hours name their buckets by it.</summary>
    private const int PhyBucketAnchorDbm = -67;

    /// <summary>Width of a signal bucket.</summary>
    public const int PhySignalBucketDb = 3;

    /// <summary>Idle time, in seconds, above which a sample's rate is stale and left out.</summary>
    public const int PhyActiveIdleSeconds = 5;

    /// <summary>The bucket a signal falls in, named by its weakest dBm: -67 covers -67 to -65. A floor can cut into the lowest one.</summary>
    public static int PhySignalBucket(double signalDbm) =>
        PhyBucketAnchorDbm + PhySignalBucketDb * (int)Math.Floor((signalDbm - PhyBucketAnchorDbm) / PhySignalBucketDb);

    /// <summary>Whether a client sample says something about the radio: a real rate, at a signal the band counts, and not stale.</summary>
    public static bool PhySampleCounts(string band, double signalDbm, double txKbps, double? idleSeconds) =>
        txKbps > 0 && signalDbm >= PhySignalFloorDbm(band) && !(idleSeconds > PhyActiveIdleSeconds);

    private const string PhyFieldPrefix = "phy_s";

    /// <summary>One client's hour on one radio: the width and channel it was measured at, and its rate per bucket.</summary>
    public sealed record WifiClientPhyHour(
        DateTime Hour, string ApMac, string Band, string ClientMac, int WidthMhz, int? Channel,
        IReadOnlyDictionary<int, PhyBucket> Buckets);

    /// <summary>A signal bucket's median TX rate and how many samples it came from.</summary>
    public readonly record struct PhyBucket(long MedianKbps, int Samples);

    /// <summary>
    /// Rolls one hour of 5 and 6 GHz client samples into rate at signal. Full points only (they carry the
    /// width), active clients only, signal at or above the band's <see cref="PhySignalFloorDbm"/>. A client whose width
    /// changed inside the hour keeps the samples at its most common width.
    /// </summary>
    public async Task<int> RollupWifiClientPhyHourAsync(RollupUnit unit, CancellationToken ct = default)
    {
        ThrowIfCannotRoll();
        var hourStart = unit.Start;
        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(hourStart)}, stop: {ToFluxInstant(hourStart.AddHours(1))})
  |> filter(fn: (r) => r._measurement == ""wifi_client"" and (r.band == ""5ghz"" or r.band == ""6ghz""))
  |> filter(fn: (r) => r._field == ""client_mac"" or r._field == ""signal_dbm"" or r._field == ""tx_rate_kbps"" or r._field == ""channel_width"" or r._field == ""channel"" or r._field == ""idle_seconds"")
  |> pivot(rowKey: [""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.client_mac and exists r.channel_width and exists r.signal_dbm and exists r.tx_rate_kbps)
  |> keep(columns: [""device_mac"", ""band"", ""client_mac"", ""signal_dbm"", ""tx_rate_kbps"", ""channel_width"", ""channel"", ""idle_seconds""])
  |> group()";

        var samples = new Dictionary<(string Ap, string Band, string Client), List<(int Width, int? Channel, double Signal, double Tx)>>();
        await foreach (var record in QueryFluxAsync(flux, ct, refusalThrows: true))
        {
            if (record.GetValueByKey("client_mac") is not string client || client.Length == 0) continue;
            if (record.GetValueByKey("device_mac") is not string ap || ap.Length == 0) continue;
            if (record.GetValueByKey("band") is not string band || band.Length == 0) continue;
            if (AsDoubleOrNull(record.GetValueByKey("signal_dbm")) is not double signal) continue;
            if (AsDoubleOrNull(record.GetValueByKey("tx_rate_kbps")) is not double tx) continue;
            if (AsDoubleOrNull(record.GetValueByKey("channel_width")) is not double width || width <= 0) continue;
            if (!PhySampleCounts(band, signal, tx, AsDoubleOrNull(record.GetValueByKey("idle_seconds")))) continue;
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
        await foreach (var record in QueryFluxAsync(flux, ct, refusalThrows: true))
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

    /// <summary>
    /// One mesh child's hour on one uplink link: MLO member 0-2, or -1 for the uplink's own fields (a single-radio
    /// uplink; summed over members on an MLO one). Band and channel are the hour's last; <see cref="Moved"/> marks a
    /// member whose band or channel changed in the hour. TX and RX are the hour's mean PHY rates.
    /// </summary>
    public sealed record MeshUplinkRateHour(
        DateTime Hour, string DeviceMac, int Member, string? Radio, int? Channel, bool Moved, double? TxKbps, double? RxKbps);

    private static readonly System.Text.RegularExpressions.Regex MeshUplinkField =
        new(@"^uplink_(?:mlo(\d)_)?(tx_rate_kbps|rx_rate_kbps|radio|channel)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Each mesh child's hourly mean uplink TX and RX PHY rate per link, from the raw bucket. The mean, not the peak:
    /// a link sending at half rate all hour still peaks at full rate whenever one frame goes out at it.
    /// </summary>
    public async Task<IReadOnlyList<MeshUplinkRateHour>> QueryMeshUplinkRateHoursAsync(
        IReadOnlyCollection<string> deviceMacs, DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured || deviceMacs.Count == 0) return Array.Empty<MeshUplinkRateHour>();
        var macFilter = string.Join(" or ", deviceMacs.Select(m => $"r.device_mac == {FluxLiteral.Quote(NormalizeMac(m))}"));
        async Task<Dictionary<(DateTime Hour, string Mac, int Member, string What), object>> Agg(string fn, string fields)
        {
            var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""device_health"" and ({macFilter}))
  |> filter(fn: (r) => r._field =~ {fields})
  |> aggregateWindow(every: 1h, fn: {fn}, createEmpty: false, timeSrc: ""_start"")";
            var values = new Dictionary<(DateTime, string, int, string), object>();
            await foreach (var record in QueryFluxAsync(flux, ct))
            {
                if (record.GetTimeInDateTime() is not DateTime t || record.GetValue() is not { } v) continue;
                if (record.GetValueByKey("device_mac") is not string mac || mac.Length == 0) continue;
                var m = MeshUplinkField.Match(record.GetField() ?? "");
                if (!m.Success) continue;
                var member = m.Groups[1].Success ? m.Groups[1].Value[0] - '0' : -1;
                values[(ToUtc(t), NormalizeMac(mac), member, m.Groups[2].Value)] = v;
            }
            return values;
        }
        var means = Agg("mean", @"/^uplink_(mlo[0-2]_)?(tx|rx)_rate_kbps$/");
        var firsts = Agg("first", @"/^uplink_mlo[0-2]_(radio|channel)$/");
        var lasts = Agg("last", @"/^uplink_mlo[0-2]_(radio|channel)$/");
        await Task.WhenAll(means, firsts, lasts);

        static string? Text(object? o) => o switch { null => null, string s => s, _ => Convert.ToString(o, System.Globalization.CultureInfo.InvariantCulture) };
        return means.Result.Keys.Select(k => (k.Hour, k.Mac, k.Member)).Distinct()
            .Select(k =>
            {
                object? Get(Dictionary<(DateTime, string, int, string), object> d, string what) => d.GetValueOrDefault((k.Hour, k.Mac, k.Member, what));
                var radio = Text(Get(lasts.Result, "radio"));
                var channel = AsDoubleOrNull(Get(lasts.Result, "channel")) is double c && c > 0 ? (int?)(int)c : null;
                var moved = k.Member >= 0 && (Text(Get(firsts.Result, "radio")) != radio
                    || AsDoubleOrNull(Get(firsts.Result, "channel")) != AsDoubleOrNull(Get(lasts.Result, "channel")));
                return new MeshUplinkRateHour(k.Hour, k.Mac, k.Member, radio, channel, moved,
                    AsDoubleOrNull(Get(means.Result, "tx_rate_kbps")), AsDoubleOrNull(Get(means.Result, "rx_rate_kbps")));
            })
            .OrderBy(h => h.Hour).ToList();
    }

    /// <summary>
    /// One mesh child's uplink readings over one window, each a mean: MLO member 0-2, or -1 for the uplink's own fields.
    /// <see cref="Moved"/> marks a member whose band changed in the window. ParentSignals (on every row of the window) is
    /// the parent's own signal for the child by radio (ng, na, 6e).
    /// </summary>
    public sealed record MeshUplinkWindow(DateTime Start, int Member, string? Radio, bool Moved, double? TxKbps, double? RxKbps,
        double? SignalDbm, IReadOnlyDictionary<string, double> ParentSignals);

    private static readonly System.Text.RegularExpressions.Regex MeshUplinkChartField =
        new(@"^uplink_(?:mlo(\d)_)?(tx_rate_kbps|rx_rate_kbps|signal_dbm|radio)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex MeshParentSignalField =
        new(@"^uplink_parent_(ng|na|6e)_signal_dbm$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>One mesh child's mean uplink rates and signal at both ends per window, oldest first, from the raw bucket.</summary>
    public async Task<IReadOnlyList<MeshUplinkWindow>> QueryMeshUplinkWindowsAsync(
        string deviceMac, DateTime from, DateTime to, TimeSpan every, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(deviceMac)) return Array.Empty<MeshUplinkWindow>();
        var minutes = Math.Max(1, (int)every.TotalMinutes);
        async Task<List<(DateTime Start, string Field, object Value)>> Agg(string fn, string fields)
        {
            var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""device_health"" and r.device_mac == {FluxLiteral.Quote(NormalizeMac(deviceMac))})
  |> filter(fn: (r) => r._field =~ {fields})
  |> aggregateWindow(every: {minutes}m, fn: {fn}, createEmpty: false, timeSrc: ""_start"")";
            var values = new List<(DateTime, string, object)>();
            await foreach (var record in QueryFluxAsync(flux, ct))
                if (record.GetTimeInDateTime() is DateTime t && record.GetField() is { } field && record.GetValue() is { } v)
                    values.Add((ToUtc(t), field, v));
            return values;
        }
        var means = Agg("mean", @"/^uplink_((mlo[0-2]_)?(tx_rate_kbps|rx_rate_kbps|signal_dbm)|parent_(ng|na|6e)_signal_dbm)$/");
        var firsts = Agg("first", @"/^uplink_mlo[0-2]_radio$/");
        var lasts = Agg("last", @"/^uplink_mlo[0-2]_radio$/");
        await Task.WhenAll(means, firsts, lasts);

        static Dictionary<(DateTime Start, int Member, string What), object> ByMember(List<(DateTime Start, string Field, object Value)> rows)
        {
            var result = new Dictionary<(DateTime, int, string), object>();
            foreach (var (start, field, value) in rows)
                if (MeshUplinkChartField.Match(field) is { Success: true } m)
                    result[(start, m.Groups[1].Success ? m.Groups[1].Value[0] - '0' : -1, m.Groups[2].Value)] = value;
            return result;
        }
        var parents = new Dictionary<DateTime, Dictionary<string, double>>();
        foreach (var (start, field, value) in means.Result)
        {
            if (MeshParentSignalField.Match(field) is not { Success: true } m || AsDoubleOrNull(value) is not double dbm) continue;
            if (!parents.TryGetValue(start, out var signals)) parents[start] = signals = [];
            signals[m.Groups[1].Value] = dbm;
        }
        var mean = ByMember(means.Result);
        var first = ByMember(firsts.Result);
        var last = ByMember(lasts.Result);
        return mean.Keys.Select(k => (k.Start, k.Member)).Distinct()
            .Select(k =>
            {
                double? Mean(string what) => AsDoubleOrNull(mean.GetValueOrDefault((k.Start, k.Member, what)));
                var radio = last.GetValueOrDefault((k.Start, k.Member, "radio")) as string;
                return new MeshUplinkWindow(k.Start, k.Member, radio, first.GetValueOrDefault((k.Start, k.Member, "radio")) as string != radio,
                    Mean("tx_rate_kbps"), Mean("rx_rate_kbps"), Mean("signal_dbm"),
                    parents.GetValueOrDefault(k.Start) ?? (IReadOnlyDictionary<string, double>)new Dictionary<string, double>());
            })
            .OrderBy(w => w.Start).ThenBy(w => w.Member).ToList();
    }
}
