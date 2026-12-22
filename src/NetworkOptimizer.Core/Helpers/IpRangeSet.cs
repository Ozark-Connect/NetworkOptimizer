using System.Net;
using System.Net.Sockets;
using System.Numerics;

namespace NetworkOptimizer.Core.Helpers;

/// <summary>
/// A set of IP addresses built from firewall address entries (one address, a range, or a CIDR), for comparing whole
/// lists. Adjacent and overlapping entries merge, so 10.0.0.0/25 plus 10.0.0.128/25 contains 10.0.0.0/24.
/// IPv4 and IPv6 addresses never compare equal.
/// </summary>
public sealed class IpRangeSet
{
    private readonly record struct Span(AddressFamily Family, BigInteger Low, BigInteger High);

    /// <summary>The set holding no address.</summary>
    public static readonly IpRangeSet Empty = new([]);

    private readonly List<Span> _spans;

    private IpRangeSet(IEnumerable<Span> spans)
    {
        _spans = [];
        foreach (var span in spans.OrderBy(s => s.Family).ThenBy(s => s.Low))
        {
            if (_spans.Count > 0 && _spans[^1] is var last && last.Family == span.Family && span.Low <= last.High + 1)
                _spans[^1] = last with { High = BigInteger.Max(last.High, span.High) };
            else
                _spans.Add(span);
        }
    }

    /// <summary>Whether the set holds no address.</summary>
    public bool IsEmpty => _spans.Count == 0;

    /// <summary>
    /// The set the entries describe, or null when one of them cannot be read: a list with an unknown entry must not
    /// pass for a smaller list.
    /// </summary>
    public static IpRangeSet? TryParse(IEnumerable<string> entries)
    {
        var spans = new List<Span>();
        foreach (var entry in entries)
        {
            if (ParseEntry(entry) is not { } span) return null;
            spans.Add(span);
        }
        return new IpRangeSet(spans);
    }

    /// <summary>The addresses of one family.</summary>
    public IpRangeSet Only(AddressFamily family) => new(_spans.Where(s => s.Family == family));

    /// <summary>Whether every address of <paramref name="other"/> is in this set. An empty set is contained in any set.</summary>
    public bool Contains(IpRangeSet other) =>
        other._spans.All(o => LastStartingBy(o.Family, o.Low) is >= 0 and var i && _spans[i].Family == o.Family && _spans[i].High >= o.High);

    /// <summary>Whether the sets share an address.</summary>
    public bool Overlaps(IpRangeSet other) =>
        other._spans.Any(o => LastStartingBy(o.Family, o.High) is >= 0 and var i && _spans[i].Family == o.Family && _spans[i].High >= o.Low);

    /// <summary>The addresses in either set.</summary>
    public IpRangeSet Union(IpRangeSet other) => new(_spans.Concat(other._spans));

    /// <summary>The addresses in both sets.</summary>
    public IpRangeSet Intersect(IpRangeSet other) => new(
        from a in _spans
        from b in other._spans
        where a.Family == b.Family && a.Low <= b.High && a.High >= b.Low
        select new Span(a.Family, BigInteger.Max(a.Low, b.Low), BigInteger.Min(a.High, b.High)));

    /// <summary>The addresses of this set that are not in <paramref name="other"/>.</summary>
    public IpRangeSet Except(IpRangeSet other)
    {
        var left = new List<Span>();
        foreach (var span in _spans)
        {
            var low = span.Low;
            for (var i = Math.Max(0, other.LastStartingBy(span.Family, low)); i < other._spans.Count && low <= span.High; i++)
            {
                var cut = other._spans[i];
                if (cut.Family != span.Family || cut.High < low) continue;
                if (cut.Low > span.High) break;
                if (cut.Low > low) left.Add(new Span(span.Family, low, cut.Low - 1));
                low = cut.High + 1;
            }
            if (low <= span.High) left.Add(span with { Low = low });
        }
        return new IpRangeSet(left);
    }

    /// <summary>Index of the last range starting at or before the address, or -1. Lists can hold tens of thousands of entries.</summary>
    private int LastStartingBy(AddressFamily family, BigInteger address)
    {
        var (low, high) = (0, _spans.Count - 1);
        while (low <= high)
        {
            var middle = (low + high) / 2;
            var span = _spans[middle];
            if (span.Family < family || (span.Family == family && span.Low <= address)) low = middle + 1;
            else high = middle - 1;
        }
        return high;
    }

    private static Span? ParseEntry(string? entry)
    {
        var text = entry?.Trim() ?? "";
        if (text.Contains('/'))
        {
            var (address, prefix) = NetworkUtilities.ParseCidr(text);
            if (address == null) return null;
            var bits = address.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32;
            if (prefix < 0 || prefix > bits) return null;
            var size = BigInteger.One << (bits - prefix);
            var low = Number(address) / size * size;
            return new Span(address.AddressFamily, low, low + size - 1);
        }

        var ends = text.Split('-');
        if (ends.Length > 2 || !IPAddress.TryParse(ends[0].Trim(), out var first)) return null;
        var second = first;
        if (ends.Length == 2 && !IPAddress.TryParse(ends[1].Trim(), out second)) return null;
        if (first.AddressFamily != second.AddressFamily || Number(first) > Number(second)) return null;
        return new Span(first.AddressFamily, Number(first), Number(second));
    }

    private static BigInteger Number(IPAddress address) => new(address.GetAddressBytes(), isUnsigned: true, isBigEndian: true);
}
