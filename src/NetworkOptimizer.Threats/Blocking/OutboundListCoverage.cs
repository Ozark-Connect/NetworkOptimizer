using System.Net;
using System.Net.Sockets;
using NetworkOptimizer.Threats.Analysis;

namespace NetworkOptimizer.Threats.Blocking;

/// <summary>
/// Since when a site's gateway agent has blocked its devices from every address on the outbound public lists, and
/// what could still have got through: entries added since, and traffic an outbound exception lets out. From these it
/// says which traffic-flows reads find every allowed contact. Each blocking cycle replaces it.
/// </summary>
internal sealed class OutboundListCoverage
{
    /// <summary>Past this many new addresses, one read of every flow costs the console less than looking them all up.</summary>
    internal const int MaxNewAddresses = 1000;
    /// <summary>Addresses in one read: as many as the late-reply lookup asks for.</summary>
    internal const int AddressesPerRead = 100;
    private const int MaxExceptionPorts = 200;
    /// <summary>How long a change is looked up on its own. A range from before that is read in full.</summary>
    private static readonly TimeSpan Remember = TimeSpan.FromHours(1);
    /// <summary>Ports most of a site's traffic uses: an exception on one is looked up by its device instead.</summary>
    private static readonly HashSet<int> BusyPorts = [53, 80, 123, 443, 853];

    private readonly HashSet<string> _entries;
    // Each recently added entry's addresses, and when the agent holds it.
    private readonly Dictionary<string, (DateTime BlockedFrom, string[] Addresses)> _added;
    // Each outbound exception, and until when it let traffic out.
    private readonly Dictionary<BlockingException, DateTime> _exceptions;

    private OutboundListCoverage(DateTime since, DateTime at, PublicListMatcher lists, HashSet<string> entries,
        Dictionary<string, (DateTime, string[])> added, Dictionary<BlockingException, DateTime> exceptions) =>
        (Since, At, Lists, _entries, _added, _exceptions) = (since, at, lists, entries, added, exceptions);

    /// <summary>A range that starts before this is read in full.</summary>
    public DateTime Since { get; }

    /// <summary>The cycle that made this.</summary>
    public DateTime At { get; }

    /// <summary>The lists this is about.</summary>
    public PublicListMatcher Lists { get; }

    /// <param name="last">The previous cycle's, or null when blocking lapsed since: everything starts over.</param>
    /// <param name="blockedFrom">When the agent has applied what this cycle sent.</param>
    public static OutboundListCoverage Next(OutboundListCoverage? last, PublicListMatcher lists, IReadOnlyList<string> entries,
        IEnumerable<BlockingException> exceptions, DateTime now, DateTime blockedFrom)
    {
        var open = exceptions.Where(e => e.Direction == ExceptionDirection.Outbound).Distinct().ToDictionary(e => e, _ => DateTime.MaxValue);
        if (last == null)
            return new(blockedFrom, now, lists, entries.ToHashSet(StringComparer.OrdinalIgnoreCase), [], open);

        var since = last.Since;
        var forget = now - Remember;
        foreach (var (exception, until) in last._exceptions)
        {
            if (open.ContainsKey(exception)) continue;
            var ended = until == DateTime.MaxValue ? blockedFrom : until;
            if (ended >= forget) open[exception] = ended;
            else if (ended > since) since = ended;
        }

        var fresh = entries.Where(e => !last._entries.Contains(e)).ToList();
        var held = fresh.Count == 0 && entries.Count == last._entries.Count ? last._entries : entries.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = new Dictionary<string, (DateTime BlockedFrom, string[] Addresses)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (entry, change) in last._added)
        {
            if (!held.Contains(entry)) continue;
            if (change.BlockedFrom >= forget) added[entry] = change;
            else if (change.BlockedFrom > since) since = change.BlockedFrom;
        }
        var total = added.Values.Sum(a => a.Addresses.Length);
        foreach (var entry in fresh)
        {
            var addresses = Addresses(entry);
            total += addresses?.Length ?? 0;
            if (addresses == null || total > MaxNewAddresses)
                return new(blockedFrom, now, lists, held, [], open);
            added[entry] = (blockedFrom, addresses);
        }
        return new(since, now, lists, held, added, open);
    }

    /// <summary>
    /// The reads that return every allowed flow from a device to a listed address since <paramref name="start"/>, or
    /// null when only a read of every flow does. They may return more: the caller matches each flow against the lists.
    /// </summary>
    public IReadOnlyList<FlowInterestFilter.FlowReadFilter>? Reads(DateTime start)
    {
        if (Since > start) return null;
        var addresses = _added.Values.Where(a => a.BlockedFrom > start).SelectMany(a => a.Addresses).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ports = new SortedSet<int>();
        var devices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (e, until) in _exceptions)
        {
            if (until <= start) continue;
            // The agent applies a port only with a protocol.
            var portRange = e.Protocol != ExceptionProtocol.Any && e.PortFrom is { } from && (e.PortTo ?? from) - from < MaxExceptionPorts
                ? Enumerable.Range(from, (e.PortTo ?? from) - from + 1).ToList() : null;
            var device = e.Device is { } d ? Addresses(d) is { Length: 1 } one ? one[0] : null : null;
            if (e.Address is { } address && Addresses(address) is { } listed) addresses.UnionWith(listed);
            else if (portRange != null && (device == null || !portRange.Any(BusyPorts.Contains))) ports.UnionWith(portRange);
            else if (device != null) devices.Add(device);
            else return null;
        }
        if (ports.Count > MaxExceptionPorts || addresses.Count > MaxNewAddresses) return null;

        // Never filtered by direction: contacts are judged by zone, and the console's own direction can differ.
        var reads = addresses.SelectMany(ConsoleForms).Chunk(AddressesPerRead)
            .Select(chunk => new FlowInterestFilter.FlowReadFilter(DestinationIps: chunk)).ToList();
        if (ports.Count > 0) reads.Add(new(DestinationPorts: ports.Select(p => p.ToString()).ToArray()));
        if (devices.Count > 0) reads.Add(new(SourceIps: devices.SelectMany(ConsoleForms).ToArray()));
        return reads;
    }

    /// <summary>
    /// An entry's addresses, or null when there are too many to list. The console refuses a range in an address
    /// filter (400), so a small one is written out.
    /// </summary>
    internal static string[]? Addresses(string entry)
    {
        var parts = entry.Split('/');
        if (!IPAddress.TryParse(parts[0], out var ip)) return null;
        var bits = ip.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32;
        if (parts.Length == 1) return [ip.ToString()];
        if (!int.TryParse(parts[1], out var prefix) || prefix > bits || bits - prefix > 8) return null;
        if (prefix == bits) return [ip.ToString()];
        var bytes = ip.GetAddressBytes();
        var count = 1 << (bits - prefix);
        var first = bytes[^1] & ~(count - 1);
        return Enumerable.Range(first, count).Select(last =>
        {
            bytes[^1] = (byte)last;
            return new IPAddress(bytes).ToString();
        }).ToArray();
    }

    /// <summary>
    /// The ways the console may write an address in its flow records. It matches a filter as text, and an IPv6 address
    /// can be shortened ("2001:db8::1") or not ("2001:db8:0:0:0:0:0:1"), so both are asked for.
    /// </summary>
    internal static IEnumerable<string> ConsoleForms(string address)
    {
        if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != AddressFamily.InterNetworkV6) return [address];
        var b = ip.GetAddressBytes();
        var full = string.Join(':', Enumerable.Range(0, 8).Select(i => ((b[i * 2] << 8) | b[i * 2 + 1]).ToString("x")));
        return full == ip.ToString() ? [full] : [ip.ToString(), full];
    }
}
