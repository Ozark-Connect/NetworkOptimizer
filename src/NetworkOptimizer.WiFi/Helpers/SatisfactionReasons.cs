using NetworkOptimizer.Core;

namespace NetworkOptimizer.WiFi.Helpers;

/// <summary>
/// Why UniFi scores a client's satisfaction below 100. UniFi reports the reasons as a bitmask
/// (<c>satisfaction_reason</c>); with the AP's <c>satisfaction_subscores</c>, entry <c>i</c> is the score of
/// bit <c>i</c>'s reason (-1 = not evaluated, 100 = fine) and the satisfaction score is the lowest of them.
/// Mapping and evidence: research/client-satisfaction-reasons/plan.md.
/// </summary>
[VendorSpecific("UniFi", "satisfaction_reason bit order from the Network web app's anomaly map; subscores are the AP's mca-dump")]
public static class SatisfactionReasons
{
    /// <summary>One reason: its name and, where the AP reported subscores, its own score.</summary>
    public readonly record struct Reason(int Bit, string Name, int? Score);

    // Index = bit. Bits past the end carry no name in any UniFi source and are never shown.
    private static readonly string[] Names =
    [
        "Weak Signal", "Low PHY Rate", "High TCP Packet Loss", "High TCP Latency", "High Wi-Fi Retries",
        "Poor Stream Efficiency", "Sleepy Client", "High Wi-Fi Latency", "DHCP Timeout", "ARP Timeout",
        "DNS Timeout", "High DNS Latency",
    ];

    /// <summary>
    /// The named reasons set in <paramref name="bits"/>, lowest score first (bit order when there are no
    /// scores). With <paramref name="subscores"/>, a reason scored -1 or 100 is dropped and a scored reason
    /// whose bit is clear is added: the scores are the AP's own and outrank a bitmask from another read.
    /// </summary>
    public static IReadOnlyList<Reason> From(int? bits, IReadOnlyList<int?>? subscores)
    {
        var reasons = new List<Reason>();
        for (var bit = 0; bit < Names.Length; bit++)
        {
            int? score = subscores != null && bit < subscores.Count ? subscores[bit] : null;
            var set = bits is { } b && (b >> bit & 1) == 1;
            var low = score is >= 0 and < 100;
            if (subscores != null ? low : set) reasons.Add(new Reason(bit, Names[bit], low ? score : null));
        }
        return reasons.OrderBy(r => r.Score ?? int.MaxValue).ThenBy(r => r.Bit).ToList();
    }

    /// <summary>The bitmask the subscores imply: bit <c>i</c> set where subscore <c>i</c> is 0-99.</summary>
    public static int BitsFrom(IReadOnlyList<int?> subscores)
    {
        var bits = 0;
        for (var i = 0; i < subscores.Count && i < 31; i++)
            if (subscores[i] is >= 0 and < 100) bits |= 1 << i;
        return bits;
    }

    /// <summary>
    /// The subscores as stored ("-1,100,60"), or null when none is 0-99: a client with nothing to explain
    /// stores nothing. A missing entry is stored as -1, which already means "not evaluated".
    /// </summary>
    public static string? Format(IReadOnlyList<int?>? subscores) =>
        subscores == null || BitsFrom(subscores) == 0 ? null
            : string.Join(",", subscores.Select(s => (s ?? -1).ToString(System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>The stored form read back; an entry that is not a number reads as null, keeping its index.</summary>
    public static IReadOnlyList<int?>? Parse(string? stored) =>
        string.IsNullOrWhiteSpace(stored) ? null
            : stored.Split(',').Select(s => int.TryParse(s.Trim(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : (int?)null).ToList();

    /// <summary>One reason: "DNS Timeout: 60%" when scored, the bare name otherwise.</summary>
    public static string Text(Reason r) => r.Score is { } s ? $"{r.Name}: {s}%" : r.Name;

    /// <summary>One line per reason, "DNS Timeout: 60%" when scored, the bare name otherwise.</summary>
    public static string Lines(IEnumerable<Reason> reasons) =>
        string.Join("\n", reasons.Select(Text));
}
