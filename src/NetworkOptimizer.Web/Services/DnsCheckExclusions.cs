namespace NetworkOptimizer.Web.Services;

/// <summary>A DNS check a network can be excluded from, each with its own excluded-VLAN setting.</summary>
public enum DnsCheck
{
    /// <summary>Port 53: DNAT DNS coverage and the port 53 block (Port 53 Blocking / DNAT: Excluded VLANs).</summary>
    Dnat,
    /// <summary>Public DoH provider blocking (DoH Blocking: Excluded VLANs).</summary>
    Doh,
    /// <summary>DoT and DoQ blocking on port 853 (DoT / DoQ Blocking: Excluded VLANs).</summary>
    DotDoq,
}

/// <summary>
/// The VLANs excluded from each DNS check. Settings - Security & Alerts edits them as VLAN lists and the Security Audit's
/// Network Reference table as checkboxes; both write the same three settings, which the audit and Fix it for me read.
/// </summary>
public sealed record DnsCheckExclusions(IReadOnlySet<int> Dnat, IReadOnlySet<int> Doh, IReadOnlySet<int> DotDoq)
{
    /// <summary>No network excluded from any check.</summary>
    public static readonly DnsCheckExclusions None = new(new HashSet<int>(), new HashSet<int>(), new HashSet<int>());

    /// <summary>The check as the DNS Security Exclusions column labels it.</summary>
    public static string LabelOf(DnsCheck check) => check switch
    {
        DnsCheck.Dnat => "Port 53",
        DnsCheck.Doh => "DoH",
        _ => "DoT / DoQ",
    };

    /// <summary>The setting that holds a check's excluded VLANs.</summary>
    public static string KeyOf(DnsCheck check) => check switch
    {
        DnsCheck.Dnat => AuditSettingsValidation.DnatExcludedVlansKey,
        DnsCheck.Doh => AuditSettingsValidation.DohExcludedVlansKey,
        _ => AuditSettingsValidation.DotDoqExcludedVlansKey,
    };

    /// <summary>The VLANs excluded from a check.</summary>
    public IReadOnlySet<int> For(DnsCheck check) => check switch
    {
        DnsCheck.Dnat => Dnat,
        DnsCheck.Doh => Doh,
        _ => DotDoq,
    };

    /// <summary>The VLAN IDs a stored list names; invalid entries are dropped, as the audit drops them.</summary>
    public static HashSet<int> Parse(string? commaSeparated)
    {
        var ids = new HashSet<int>();
        if (string.IsNullOrWhiteSpace(commaSeparated)) return ids;
        foreach (var part in commaSeparated.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (AuditSettingsValidation.TryParseVlanId(part, out var vlanId))
                ids.Add(vlanId);
        return ids;
    }

    /// <summary>A stored list with one VLAN added or removed, sorted, in the form the Settings field shows.</summary>
    public static string With(string? commaSeparated, int vlanId, bool excluded)
    {
        var ids = Parse(commaSeparated);
        if (excluded) ids.Add(vlanId);
        else ids.Remove(vlanId);
        return string.Join(", ", ids.Order());
    }

    /// <summary>Reads the three settings for a site.</summary>
    public static async Task<DnsCheckExclusions> LoadAsync(Func<string, Task<string?>> get) => new(
        Parse(await get(AuditSettingsValidation.DnatExcludedVlansKey)),
        Parse(await get(AuditSettingsValidation.DohExcludedVlansKey)),
        Parse(await get(AuditSettingsValidation.DotDoqExcludedVlansKey)));
}
