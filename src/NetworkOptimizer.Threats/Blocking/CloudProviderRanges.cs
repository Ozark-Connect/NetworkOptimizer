using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using NetworkOptimizer.Threats.Interfaces;

namespace NetworkOptimizer.Threats.Blocking;

/// <summary>A run of addresses, first to last. IPv4 is held as IPv4-mapped IPv6, so one table serves both.</summary>
internal readonly record struct AddressSpan(UInt128 First, UInt128 Last)
{
    /// <summary>The address as a number, or null when it is not an IP address.</summary>
    public static UInt128? Value(IPAddress? ip)
    {
        if (ip == null) return null;
        Span<byte> bytes = stackalloc byte[16];
        var v6 = ip.AddressFamily == AddressFamily.InterNetwork ? ip.MapToIPv6() : ip;
        return v6.TryWriteBytes(bytes, out var written) && written == 16 ? BinaryPrimitives.ReadUInt128BigEndian(bytes) : null;
    }

    /// <summary>The span a CIDR covers, or null when it is not one or is implausibly wide for a provider's list.</summary>
    public static AddressSpan? FromCidr(string? cidr)
    {
        if (string.IsNullOrWhiteSpace(cidr) || !IPNetwork.TryParse(cidr.Trim(), out var network)) return null;
        var v4 = network.BaseAddress.AddressFamily == AddressFamily.InterNetwork;
        // A /0 in a broken download would make every address a rented server.
        if (network.PrefixLength < (v4 ? 8 : 16) || Value(network.BaseAddress) is not { } first) return null;
        var hostBits = (v4 ? 32 : 128) - network.PrefixLength;
        return new AddressSpan(first, first | ((UInt128.One << hostBits) - 1));
    }

    /// <summary>Reads the "first-last" form <see cref="ToString"/> writes.</summary>
    public static AddressSpan? Parse(string? text)
    {
        var parts = text?.Split('-');
        if (parts is not { Length: 2 } || !IPAddress.TryParse(parts[0], out var a) || !IPAddress.TryParse(parts[1], out var b)) return null;
        return Value(a) is { } first && Value(b) is { } last && first <= last ? new AddressSpan(first, last) : null;
    }

    public override string ToString() => $"{Address(First)}-{Address(Last)}";

    private static IPAddress Address(UInt128 value)
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(bytes, value);
        var ip = new IPAddress(bytes);
        return ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
    }

    /// <summary>The spans sorted, with overlapping and touching ones joined.</summary>
    public static List<AddressSpan> Merge(IEnumerable<AddressSpan> spans)
    {
        var merged = new List<AddressSpan>();
        foreach (var span in spans.OrderBy(s => s.First))
        {
            if (merged.Count > 0 && merged[^1] is var last && (last.Last == UInt128.MaxValue || span.First <= last.Last + 1))
                merged[^1] = last with { Last = UInt128.Max(last.Last, span.Last) };
            else
                merged.Add(span);
        }
        return merged;
    }

    /// <summary>What is left of <paramref name="from"/> outside <paramref name="remove"/>. Both are merged lists.</summary>
    public static List<AddressSpan> Subtract(List<AddressSpan> from, List<AddressSpan> remove)
    {
        var result = new List<AddressSpan>();
        var j = 0;
        foreach (var span in from)
        {
            while (j < remove.Count && remove[j].Last < span.First) j++;
            var start = span.First;
            var open = true;
            for (var k = j; k < remove.Count && remove[k].First <= span.Last; k++)
            {
                if (remove[k].First > start) result.Add(new AddressSpan(start, remove[k].First - 1));
                if (remove[k].Last >= span.Last)
                {
                    open = false;
                    break;
                }
                start = remove[k].Last + 1;
            }
            if (open) result.Add(new AddressSpan(start, span.Last));
        }
        return result;
    }
}

/// <summary>Merged address spans, searched in O(log n).</summary>
internal sealed class CloudRangeTable
{
    private readonly UInt128[] _first;
    private readonly UInt128[] _last;

    public CloudRangeTable(IEnumerable<AddressSpan> spans)
    {
        var merged = AddressSpan.Merge(spans);
        _first = merged.Select(s => s.First).ToArray();
        _last = merged.Select(s => s.Last).ToArray();
    }

    public int Count => _first.Length;

    public bool Contains(IPAddress? ip)
    {
        if (AddressSpan.Value(ip) is not { } value) return false;
        var i = Array.BinarySearch(_first, value);
        if (i < 0) i = ~i - 1;
        return i >= 0 && value <= _last[i];
    }
}

/// <summary>
/// Reads each cloud provider's published address file into the spans a customer can be assigned: a rented server,
/// or one customer's load balancer. Everything else in the provider's network is a service the provider runs itself.
/// </summary>
internal static partial class CloudRangeParsers
{
    // Amazon tags a customer-assignable prefix EC2. Global Accelerator addresses are fixed to one customer.
    private static readonly HashSet<string> AwsRented = new(StringComparer.OrdinalIgnoreCase) { "EC2", "GLOBALACCELERATOR" };

    /// <summary>
    /// Amazon's ip-ranges.json. A more specific service tag wins over EC2 on purpose: API Gateway, and a dozen
    /// other services Amazon runs, publish their prefixes inside EC2's.
    /// </summary>
    public static List<AddressSpan> Aws(JsonElement root)
    {
        var rented = new List<AddressSpan>();
        var shared = new List<AddressSpan>();
        foreach (var (list, field) in new[] { ("prefixes", "ip_prefix"), ("ipv6_prefixes", "ipv6_prefix") })
        {
            foreach (var entry in Items(root, list))
            {
                var service = Text(entry, "service");
                if (service.Equals("AMAZON", StringComparison.OrdinalIgnoreCase)) continue;
                if (AddressSpan.FromCidr(Text(entry, field)) is { } span)
                    (AwsRented.Contains(service) ? rented : shared).Add(span);
            }
        }
        return AddressSpan.Subtract(AddressSpan.Merge(rented), AddressSpan.Merge(shared));
    }

    /// <summary>Google's cloud.json: the addresses Google Cloud customers can be assigned, and nothing else.</summary>
    public static List<AddressSpan> Google(JsonElement root) =>
        AddressSpan.Merge(Items(root, "prefixes")
            .SelectMany(p => new[] { AddressSpan.FromCidr(Text(p, "ipv4Prefix")), AddressSpan.FromCidr(Text(p, "ipv6Prefix")) })
            .OfType<AddressSpan>());

    /// <summary>Oracle's public_ip_ranges.json: OCI is customer compute; OSN is Oracle's own services.</summary>
    public static List<AddressSpan> Oracle(JsonElement root) =>
        AddressSpan.Merge(Items(root, "regions").SelectMany(r => Items(r, "cidrs"))
            .Where(c => Items(c, "tags").Any(t => t.ValueKind == JsonValueKind.String && t.GetString() == "OCI"))
            .Select(c => AddressSpan.FromCidr(Text(c, "cidr"))).OfType<AddressSpan>());

    /// <summary>
    /// Azure's Service Tags file with the Microsoft 365 endpoint list. AzureCloud is every datacenter address; any
    /// other tag, and the Microsoft 365 list, name services Microsoft runs itself inside it.
    /// </summary>
    public static List<AddressSpan> Azure(JsonElement serviceTags, JsonElement microsoft365)
    {
        var rented = new List<AddressSpan>();
        var shared = new List<AddressSpan>();
        foreach (var tag in Items(serviceTags, "values"))
        {
            var name = Text(tag, "name");
            var cloud = name.Equals("AzureCloud", StringComparison.OrdinalIgnoreCase) || name.StartsWith("AzureCloud.", StringComparison.OrdinalIgnoreCase);
            if (!tag.TryGetProperty("properties", out var properties)) continue;
            foreach (var prefix in Items(properties, "addressPrefixes"))
                if (prefix.ValueKind == JsonValueKind.String && AddressSpan.FromCidr(prefix.GetString()) is { } span)
                    (cloud ? rented : shared).Add(span);
        }
        if (microsoft365.ValueKind == JsonValueKind.Array)
            foreach (var endpoint in microsoft365.EnumerateArray())
                foreach (var ip in Items(endpoint, "ips"))
                    if (ip.ValueKind == JsonValueKind.String && AddressSpan.FromCidr(ip.GetString()) is { } span)
                        shared.Add(span);
        return AddressSpan.Subtract(AddressSpan.Merge(rented), AddressSpan.Merge(shared));
    }

    /// <summary>The week's Service Tags file, from Microsoft's download page: its URL carries the date.</summary>
    public static string? AzureFileUrl(string html) =>
        AzureFile().Match(html) is { Success: true } m ? m.Value : null;

    [GeneratedRegex(@"https://download\.microsoft\.com/download/[0-9A-Za-z/\-]+/ServiceTags_Public_\d{8}\.json")]
    private static partial Regex AzureFile();

    private static IEnumerable<JsonElement> Items(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray()
            : [];

    private static string Text(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
}

/// <summary>
/// Tells a rented cloud server from a service the cloud provider runs itself, for Amazon, Azure, Google Cloud, and
/// Oracle, from the ranges each publishes. A copy built into the app answers until the first download, and the last
/// good download is kept in the database, so a restart or an outage never empties the table.
/// </summary>
public sealed class CloudProviderRanges
{
    private const string AwsUrl = "https://ip-ranges.amazonaws.com/ip-ranges.json";
    private const string GoogleUrl = "https://www.gstatic.com/ipranges/cloud.json";
    private const string OracleUrl = "https://docs.oracle.com/en-us/iaas/tools/public_ip_ranges.json";
    private const string AzurePageUrl = "https://www.microsoft.com/en-us/download/details.aspx?id=56519";
    private const string Microsoft365Url = "https://endpoints.office.com/endpoints/worldwide?clientrequestid=";
    private const string KeyPrefix = "blocking.cloud_ranges.";
    private const string SnapshotResource = "NetworkOptimizer.Threats.Blocking.CloudRanges.snapshot.gz";
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(6);
    private static readonly TimeSpan FetchLimit = TimeSpan.FromMinutes(2);

    /// <summary>The providers, with how often each file is read. Azure's changes weekly and is the largest.</summary>
    internal static readonly IReadOnlyDictionary<string, TimeSpan> Providers = new Dictionary<string, TimeSpan>
    {
        ["aws"] = TimeSpan.FromDays(1),
        ["google"] = TimeSpan.FromDays(1),
        ["oracle"] = TimeSpan.FromDays(1),
        ["azure"] = TimeSpan.FromDays(7),
    };

    private sealed class State
    {
        public List<AddressSpan> Spans = [];
        public DateTime? FetchedAt;
        public DateTime NextAttempt = DateTime.MinValue;
        public bool Loaded;
    }

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<CloudProviderRanges> _logger;
    private readonly Dictionary<string, State> _states = Providers.Keys.ToDictionary(id => id, _ => new State());
    private volatile CloudRangeTable _table;
    private int _busy;

    public CloudProviderRanges(IHttpClientFactory httpClientFactory, ILogger<CloudProviderRanges> logger)
        : this(httpClientFactory, logger, null)
    {
    }

    /// <summary><paramref name="builtIn"/> stands in for the built-in copy, for tests.</summary>
    internal CloudProviderRanges(IHttpClientFactory httpClientFactory, ILogger<CloudProviderRanges> logger,
        IReadOnlyDictionary<string, List<AddressSpan>>? builtIn)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        foreach (var (id, spans) in builtIn ?? ReadSnapshot())
            if (_states.TryGetValue(id, out var state)) state.Spans = spans;
        _table = new CloudRangeTable(_states.Values.SelectMany(s => s.Spans));
    }

    /// <summary>Spans in the table, for tests and the log.</summary>
    internal int Count => _table.Count;

    /// <summary>
    /// Whether the address is one a customer of Amazon, Azure, Google Cloud, or Oracle can be assigned. False for
    /// a provider's own services, an address outside those four, and anything that is not an address.
    /// </summary>
    public bool IsRented(string? address) => IPAddress.TryParse(address, out var ip) && _table.Contains(ip);

    /// <summary>Whether <see cref="RefreshAsync"/> would read anything now.</summary>
    public bool IsDue(DateTime now) => _busy == 0 && _states.Values.Any(s => !s.Loaded || now >= s.NextAttempt);

    /// <summary>
    /// Reads the files that are due. A failed, empty, or implausibly small download keeps the copy before it.
    /// Never run inside a blocking decision: the largest file is several megabytes.
    /// </summary>
    public async Task RefreshAsync(IThreatSettingsAccessor settings, DateTime now, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
        var changed = false;
        try
        {
            foreach (var (id, refresh) in Providers)
            {
                var state = _states[id];
                if (!state.Loaded)
                {
                    changed |= await LoadAsync(id, state, refresh, settings, ct);
                    state.Loaded = true;
                }
                if (now < state.NextAttempt) continue;
                try
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    limit.CancelAfter(FetchLimit);
                    var spans = await FetchAsync(id, _httpClientFactory.CreateClient("PublicBlockLists"), limit.Token);
                    // The providers' networks grow; a file at under half its last size is a broken download.
                    if (spans.Count == 0 || spans.Count < state.Spans.Count / 2)
                        throw new InvalidDataException($"got {spans.Count} ranges, had {state.Spans.Count}");
                    state.Spans = spans;
                    state.FetchedAt = now;
                    state.NextAttempt = now + refresh;
                    changed = true;
                    await settings.SaveSettingAsync(KeyPrefix + id, now.ToString("o") + "\n" + string.Join('\n', spans), ct);
                    _logger.LogInformation("Cloud provider ranges {Provider}: {Count} rented ranges", id, spans.Count);
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or JsonException or OperationCanceledException or IOException
                                           && !ct.IsCancellationRequested)
                {
                    state.NextAttempt = now + RetryAfterFailure;
                    _logger.LogWarning("Cloud provider ranges {Provider} not refreshed, keeping {Count} ranges: {Error}", id, state.Spans.Count, ex.Message);
                }
            }
        }
        finally
        {
            // Here, so a download whose save to the database failed is still used.
            if (changed) _table = new CloudRangeTable(_states.Values.SelectMany(s => s.Spans));
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    // The last good download, when the database holds one: it is newer than the built-in copy.
    private static async Task<bool> LoadAsync(string id, State state, TimeSpan refresh, IThreatSettingsAccessor settings, CancellationToken ct)
    {
        var lines = (await settings.GetSettingAsync(KeyPrefix + id, ct))?.Split('\n');
        if (lines is not { Length: > 1 }
            || !DateTime.TryParse(lines[0], null, System.Globalization.DateTimeStyles.RoundtripKind, out var fetchedAt)) return false;
        var spans = lines.Skip(1).Select(AddressSpan.Parse).OfType<AddressSpan>().ToList();
        if (spans.Count == 0) return false;
        state.Spans = spans;
        state.FetchedAt = fetchedAt;
        state.NextAttempt = fetchedAt + refresh;
        return true;
    }

    /// <summary>Downloads one provider's file and reads its rented spans.</summary>
    internal static async Task<List<AddressSpan>> FetchAsync(string id, HttpClient http, CancellationToken ct)
    {
        switch (id)
        {
            case "aws":
                using (var doc = await GetJsonAsync(http, AwsUrl, ct)) return CloudRangeParsers.Aws(doc.RootElement);
            case "google":
                using (var doc = await GetJsonAsync(http, GoogleUrl, ct)) return CloudRangeParsers.Google(doc.RootElement);
            case "oracle":
                using (var doc = await GetJsonAsync(http, OracleUrl, ct)) return CloudRangeParsers.Oracle(doc.RootElement);
            case "azure":
                var url = CloudRangeParsers.AzureFileUrl(await http.GetStringAsync(AzurePageUrl, ct))
                          ?? throw new InvalidDataException("Microsoft's download page names no Service Tags file");
                using (var tags = await GetJsonAsync(http, url, ct))
                // The endpoint service wants a GUID per caller; a new one each time identifies nothing.
                using (var m365 = await GetJsonAsync(http, Microsoft365Url + Guid.NewGuid(), ct))
                    return CloudRangeParsers.Azure(tags.RootElement, m365.RootElement);
            default:
                throw new ArgumentException($"Unknown provider {id}", nameof(id));
        }
    }

    private static async Task<JsonDocument> GetJsonAsync(HttpClient http, string url, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    /// <summary>The built-in copy: one "provider first-last" line per span, gzipped.</summary>
    internal static byte[] WriteSnapshot(IReadOnlyDictionary<string, List<AddressSpan>> spans)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.SmallestSize))
        using (var writer = new StreamWriter(gzip, new UTF8Encoding(false)))
            foreach (var (id, list) in spans.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                foreach (var span in list)
                    writer.Write($"{id} {span}\n");
        return buffer.ToArray();
    }

    internal static Dictionary<string, List<AddressSpan>> ReadSnapshot()
    {
        var result = new Dictionary<string, List<AddressSpan>>();
        using var resource = typeof(CloudProviderRanges).Assembly.GetManifestResourceStream(SnapshotResource);
        if (resource == null) return result;
        using var reader = new StreamReader(new GZipStream(resource, CompressionMode.Decompress));
        while (reader.ReadLine() is { } line)
        {
            var space = line.IndexOf(' ');
            if (space <= 0 || AddressSpan.Parse(line[(space + 1)..]) is not { } span) continue;
            if (!result.TryGetValue(line[..space], out var list)) result[line[..space]] = list = [];
            list.Add(span);
        }
        return result;
    }
}
