namespace NetworkOptimizer.Core.Helpers;

/// <summary>
/// Reads the interface a router hostname names ("ae1013-0", "xe-0-0-23-2", "dalsbprj01-ae2") by the
/// vendor-standard Juniper and Cisco prefixes. Router roles ("icr", "owr") are left alone: each operator
/// defines its own and few publish them (research/router-hostnames/decode-research.md).
/// </summary>
public static class RouterInterfaceNames
{
    // Longest first, so "hundredgige" wins over "hu". "et" carries no speed: Juniper uses it for 10-400G, Arista for any.
    private static readonly (string Prefix, string Label)[] Prefixes =
    [
        ("hundredgige", "100G port"), ("fortygige", "40G port"), ("tengige", "10G port"), ("bundle", "Link bundle"),
        ("lag", "Link bundle"), ("pos", "SONET port"), ("irb", "VLAN interface"), ("vlan", "VLAN interface"),
        ("ae", "Link bundle"), ("be", "Link bundle"), ("po", "Link bundle"), ("xe", "10G port"), ("te", "10G port"),
        ("hu", "100G port"), ("ge", "1G port"), ("gi", "1G port"), ("et", "Ethernet port"), ("so", "SONET port"),
        ("lo", "Loopback"), ("ve", "VLAN interface"),
    ];

    /// <summary>
    /// The interface token as written and what it is, or null when the first label names no interface.
    /// A prefix counts only with its number ("ae2", "ae-5-5"), so a word like "be" or "lo" alone never reads as one.
    /// </summary>
    public static (string Token, string Label)? Describe(string? hostname)
    {
        if (string.IsNullOrWhiteSpace(hostname)) return null;
        var labels = hostname.Trim().TrimEnd('.').ToLowerInvariant().Split('.');
        if (labels.Length < 3) return null;
        var parts = labels[0].Split('-');
        for (var i = 0; i < parts.Length; i++)
        {
            foreach (var (prefix, label) in Prefixes)
            {
                if (!parts[i].StartsWith(prefix, StringComparison.Ordinal)) continue;
                var rest = parts[i][prefix.Length..];
                if (!rest.All(char.IsAsciiDigit)) continue;
                // The port numbers can follow as their own parts: "xe-0-0-23-2".
                var end = i + 1;
                while (end < parts.Length && parts[end].Length > 0 && parts[end].All(char.IsAsciiDigit)) end++;
                if (rest.Length == 0 && end == i + 1) continue;
                return (string.Join('-', parts[i..end]), label);
            }
        }
        return null;
    }
}
