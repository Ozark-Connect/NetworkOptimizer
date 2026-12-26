using System.Text.Json;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Threats.Models;

namespace NetworkOptimizer.Threats.Blocking;

/// <summary>
/// One CyberSecure (Suricata) alert on a flow a device on the site started toward the internet, from
/// the gateway agent's live feed or the console's threat log.
/// </summary>
public sealed record IpsOutboundAlert
{
    /// <summary>The device that started the flow.</summary>
    public required string ClientIp { get; init; }
    public string? ClientMac { get; init; }

    /// <summary>The internet end of the flow: the address a block would name.</summary>
    public required string RemoteIp { get; init; }
    public int RemotePort { get; init; }
    public string Protocol { get; init; } = "";

    public long SignatureId { get; init; }
    public string Signature { get; init; } = "";

    /// <summary>The rule's classtype description, e.g. "Malware Command and Control Activity Detected".</summary>
    public string Category { get; init; } = "";

    /// <summary>UniFi's rule group, e.g. MALWARE or BOTCC; empty when the source does not carry it.</summary>
    public string UbntCategory { get; init; } = "";

    /// <summary>1 (high) to 3 (low), as Suricata reports it.</summary>
    public int Severity { get; init; }

    /// <summary>The rule's confidence metadata (High, Medium, Low); empty when absent.</summary>
    public string Confidence { get; init; } = "";

    /// <summary>The rule's attack_target metadata values.</summary>
    public IReadOnlyList<string> AttackTargets { get; init; } = [];

    /// <summary>The HTTP host or TLS server name, when the alert carries one.</summary>
    public string? Hostname { get; init; }

    public DateTime Timestamp { get; init; }

    /// <summary>True for the gateway agent's live feed, false for the console's threat log.</summary>
    public bool FromAgent { get; init; }

    /// <summary>The key both sources share for one alert (the console's threat log carries no flow id).</summary>
    public string DedupKey => $"{ClientIp.ToLowerInvariant()}|{RemoteIp.ToLowerInvariant()}|{SignatureId}";
}

/// <summary>Where the collector hands the console's outbound IPS alerts (Automatic Blocking).</summary>
public interface IIpsOutboundSink
{
    /// <summary>Whether the site's devices are blocked from reaching an address by an IPS block (null = default site).</summary>
    bool IsBlockedOutbound(string? site, string address);

    /// <summary>Acts on an outbound alert from a site (null = default site); null when it was already handled.</summary>
    Task<IpsOutboundOutcome?> OnIpsOutboundAlertAsync(string? site, IpsOutboundAlert alert, CancellationToken ct);

    /// <summary>
    /// Why the site's alert in the last hour left its remote end reachable, as words for the alert's text
    /// (<see cref="IpsOutboundOutcome.LeftOpen"/>); null when it was blocked, exempt, or not decided here.
    /// </summary>
    string? LeftOpenReason(string? site, string clientIp, string remoteIp, long signatureId);
}

/// <summary>
/// How far an address is from a site. Without the ASN database a shared front end cannot be told from ordinary
/// hosting, and distance is what is left to judge by.
/// </summary>
public interface IRemoteDistanceProbe
{
    /// <summary>
    /// The address's round trip from the site past that of a nearby anycast address, in ms, so a slow access link
    /// (satellite, cellular) does not read as distance. Null when either end does not answer within seconds.
    /// </summary>
    Task<double?> ExtraRttMsAsync(string? site, string address, int port, string protocol, CancellationToken ct);
}

/// <summary>What an alert says about its remote end.</summary>
public enum IpsAlertClass
{
    /// <summary>Not a threat (policy, informational, low severity or confidence): recorded only.</summary>
    Noise = 0,

    /// <summary>The device on the site is the attacker; the remote end is its victim and is never blocked.</summary>
    DeviceAttacking = 1,

    /// <summary>The remote end is the threat.</summary>
    RemoteThreat = 2,

    /// <summary>The remote end is a command-and-control server: the longest first ban.</summary>
    CommandAndControl = 3,
}

/// <summary>The evidence stored on an IPS block (<see cref="ThreatBlock.Evidence"/>).</summary>
public sealed record IpsBlockEvidence(long SignatureId, string Signature, string Category, string ClientIp, string? ClientMac,
    string? Hostname, string OriginSite, IpsAlertClass Class, double? ExtraRttMs = null)
{
    public string ToJson() => JsonSerializer.Serialize(this);

    public static IpsBlockEvidence? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<IpsBlockEvidence>(json); }
        catch (JsonException) { return null; }
    }
}

/// <summary>
/// The decision on one alert: a block to record, or why there is none. <paramref name="NeedsDistance"/> means
/// only the remote end's distance from the site is missing. <paramref name="LeftOpen"/> is set when a threat's
/// address stays reachable because of what the address is, not because of a setting or the user's own exemption.
/// </summary>
public sealed record IpsOutboundOutcome(IpsAlertClass Class, ThreatBlock? Block, string? Skipped, bool NeedsDistance = false,
    string? LeftOpen = null);

/// <summary>
/// Decides whether an outbound IPS alert blocks its remote end. Pure: the caller supplies the settings,
/// the history, and the remote end's ASN.
/// </summary>
public static class IpsOutboundDecision
{
    /// <summary>First ban for a command-and-control server, before strikes.</summary>
    public const int CommandAndControlBanMinutes = 1440;

    /// <summary>
    /// An alert older than this is history, not an attack in progress, and blocks nothing. Longer than the longest
    /// Background Collection Interval (30 minutes), or a site without a gateway agent would miss most alerts.
    /// </summary>
    public static readonly TimeSpan MaxAlertAge = TimeSpan.FromMinutes(45);

    /// <summary>
    /// Without the ASN database, an address this much farther than a nearby one is on another continent, not a
    /// region the site's own apps use: AWS regions across the US and Canada measure up to about 70 ms past it, the
    /// nearest overseas about 90.
    /// </summary>
    public const double DistantRttMs = 80;

    /// <summary>
    /// How long an address stays unblocked after a user releases its block. Strikes count a released block, so
    /// without this the device's next alert would bring a released false positive back for four times as long.
    /// </summary>
    public static readonly TimeSpan ReleasedFor = TimeSpan.FromDays(7);

    // Rule groups where the device on the site attacks: the remote end is the victim.
    private static readonly HashSet<string> AttackingGroups = new(StringComparer.OrdinalIgnoreCase)
        { "SCAN", "DOS", "EXPLOIT", "WEB_SERVER", "WEB_SPECIFIC_APPS", "SQL", "WORM", "SHELLCODE", "NETBIOS", "RPC", "SNMP", "TELNET", "FTP", "TFTP", "SMTP", "IMAP", "POP3", "VOIP" };

    // Rule groups that name an address, or content, as malicious.
    private static readonly HashSet<string> ThreatGroups = new(StringComparer.OrdinalIgnoreCase)
        { "MALWARE", "MOBILE_MALWARE", "BOTCC", "COMPROMISED", "CIARMY", "DSHIELD", "DROP", "WEB_CLIENT", "ATTACK_RESPONSE", "ACTIVEX", "PHISHING", "CURRENT_EVENTS", "EXPLOIT_KIT", "MALICIOUS_HOSTS" };

    // Rule groups whose rules list the address itself, whatever the traffic is.
    private static readonly HashSet<string> AddressGroups = new(StringComparer.OrdinalIgnoreCase)
        { "BOTCC", "COMPROMISED", "CIARMY", "DSHIELD", "DROP", "MALICIOUS_HOSTS" };

    // Rule groups and signature prefixes that describe policy or activity, not a threat. A user agent describes the
    // device, not the host it reached.
    private static readonly HashSet<string> NoiseGroups = new(StringComparer.OrdinalIgnoreCase)
        { "POLICY", "INFO", "GAMES", "P2P", "CHAT", "HUNTING", "TOR", "INAPPROPRIATE", "ADWARE_PUP", "USER_AGENTS" };
    private static readonly string[] NoisePrefixes =
        ["ET POLICY", "ET INFO", "ET GAMES", "ET P2P", "ET CHAT", "ET HUNTING", "ET TOR", "ET INAPPROPRIATE", "GPL ICMP_INFO", "ET ADWARE_PUP", "ET USER_AGENTS"];
    private static readonly HashSet<string> NoiseCategories = new(StringComparer.OrdinalIgnoreCase)
        { "Not Suspicious Traffic", "Potential Corporate Privacy Violation", "Misc activity", "Unknown Traffic", "Generic Protocol Command Decode" };

    private const string CommandAndControlCategory = "Malware Command and Control Activity Detected";

    // attack_target values that put the device on the site on the receiving end.
    private static readonly HashSet<string> ClientTargets = new(StringComparer.OrdinalIgnoreCase)
        { "Client_Endpoint", "Mobile_Client", "IoT", "Client_and_Server" };

    /// <summary>
    /// Networks whose addresses many unrelated services share (CDNs, large services' front ends). A block there
    /// cuts every sharing site off from everything else behind the same address, so it never happens.
    /// </summary>
    public static readonly IReadOnlySet<int> SharedHostingAsns = new HashSet<int>
    {
        13335, 209242,                       // Cloudflare
        20940, 16625, 16702, 21342, 32787,   // Akamai
        54113,                               // Fastly
        19551,                               // Imperva
        15169, 19527, 36040,                 // Google front ends and YouTube
        8068, 8069,                          // Microsoft services
        714, 6185,                           // Apple
        32934,                               // Meta
        15133,                               // Edgio
        22822,                               // Limelight
        200325,                              // Bunny
        36459,                               // GitHub
        62041, 62014, 59930,                 // Telegram
        19679,                               // Dropbox
    };

    /// <summary>
    /// Networks that rent out servers and also carry services of their own that many sites share (CloudFront, S3,
    /// Microsoft 365, Google Cloud Storage). Each publishes which addresses a customer can be assigned
    /// (<see cref="CloudProviderRanges"/>): those are blocked like any other host, and the rest never are.
    /// A provider belongs here only once its ranges are read; without them every address in it would go unblocked.
    /// </summary>
    public static readonly IReadOnlySet<int> CloudComputeAsns = new HashSet<int>
    {
        16509, 14618,                        // Amazon
        396982,                              // Google Cloud
        8075,                                // Microsoft Azure
        31898,                               // Oracle
    };

    /// <summary>
    /// The outbound alert in an event collected from the console, or null when the event is not one: a device on the
    /// site started it toward a public address. UniFi Network lists an IPS alert as a traffic flow with a signature,
    /// or in its older threat log; neither carries the rule's group, metadata, or (for a flow) its class type.
    /// </summary>
    public static IpsOutboundAlert? FromConsoleEvent(ThreatEvent evt)
    {
        if (evt.EventSource is not (EventSource.Ips or EventSource.TrafficFlow) || evt.SignatureId <= 0) return null;
        // A device on IPv6 uses a public address of its own, so there the flow's direction tells.
        var local = NetworkUtilities.IsLocalAddress(evt.SourceIp, [])
            || (evt.SourceIp.Contains(':') && string.Equals(evt.Direction, "outgoing", StringComparison.OrdinalIgnoreCase));
        if (!local || !NetworkUtilities.IsPublicIpAddress(evt.DestIp)) return null;
        return new IpsOutboundAlert
        {
            ClientIp = evt.SourceIp,
            ClientMac = evt.SourceMac,
            RemoteIp = evt.DestIp,
            RemotePort = evt.DestPort,
            Protocol = evt.Protocol.ToLowerInvariant(),
            SignatureId = evt.SignatureId,
            Signature = evt.SignatureName,
            Category = evt.Category,
            // ThreatEvent keeps severity on a 1-5 scale (5 = critical); Suricata's is 1 (high) to 4.
            Severity = evt.Severity switch { 5 => 1, 4 => 2, 2 => 3, 1 => 4, _ => 3 },
            Hostname = evt.Domain,
            Timestamp = evt.Timestamp,
            FromAgent = false,
        };
    }

    // The rule group: UniFi's own, or the one an Emerging Threats signature starts with ("ET EXPLOIT ..."), since the
    // console's threat log carries none. Without it a device's exploit attempt would block the victim.
    private static string Group(IpsOutboundAlert alert)
    {
        if (!string.IsNullOrEmpty(alert.UbntCategory)) return alert.UbntCategory;
        var words = alert.Signature.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2 || words[0].ToUpperInvariant() is not ("ET" or "ETPRO" or "GPL")) return "";
        return words[1].ToUpperInvariant() switch
        {
            "CNC" => "BOTCC",
            "CINS" => "CIARMY",
            var group => group,
        };
    }

    /// <summary>What the alert says about its remote end.</summary>
    public static IpsAlertClass Classify(IpsOutboundAlert alert)
    {
        var group = Group(alert);
        if (alert.Severity >= 3) return IpsAlertClass.Noise;
        if (alert.Confidence.Equals("Low", StringComparison.OrdinalIgnoreCase)) return IpsAlertClass.Noise;
        if (NoiseGroups.Contains(group) || NoiseCategories.Contains(alert.Category)
            || NoisePrefixes.Any(p => alert.Signature.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            return IpsAlertClass.Noise;
        // A lookup of a malicious name: the remote end is the DNS resolver that was asked, not the threat.
        if (alert.RemotePort is 53 or 853 && !AddressGroups.Contains(group)) return IpsAlertClass.Noise;

        if (group.Equals("BOTCC", StringComparison.OrdinalIgnoreCase)
            || alert.Category.Equals(CommandAndControlCategory, StringComparison.OrdinalIgnoreCase)
            || alert.Signature.StartsWith("ET CNC", StringComparison.OrdinalIgnoreCase)
            // The console's flows carry no class type, so there the signature's own words say it.
            || (string.IsNullOrEmpty(alert.UbntCategory) && ThreatGroups.Contains(group) && alert.Severity == 1
                && alert.Signature.Split(' ').Any(w => w.ToUpperInvariant() is "CNC" or "C2")))
            return IpsAlertClass.CommandAndControl;

        // attack_target is the rule author's own statement of who is attacked, so it wins over the group.
        if (alert.AttackTargets.Count > 0)
            return alert.AttackTargets.Any(ClientTargets.Contains) ? IpsAlertClass.RemoteThreat : IpsAlertClass.DeviceAttacking;

        if (AttackingGroups.Contains(group)) return IpsAlertClass.DeviceAttacking;
        // The console's threat log carries no confidence, so only severity 1 counts from it.
        if (string.IsNullOrEmpty(alert.UbntCategory) && alert.Severity != 1) return IpsAlertClass.Noise;
        return group.Length == 0 || ThreatGroups.Contains(group) ? IpsAlertClass.RemoteThreat : IpsAlertClass.Noise;
    }

    /// <summary>
    /// The block for an alert, or why there is none. <paramref name="activeOutbound"/> holds addresses the
    /// site already blocks outbound; <paramref name="priorStrikes"/> its blocks per address in the strike window.
    /// <paramref name="asnAvailable"/> is false without the ASN database: any address may then be shared hosting, so
    /// distance decides. <paramref name="extraRttMs"/> is that distance, or null when it is not measured.
    /// <paramref name="rentedCloud"/> is true for an address a cloud provider's customer can be assigned
    /// (<see cref="CloudProviderRanges.IsRented"/>). <paramref name="released"/> holds addresses whose outbound block
    /// a user released within <see cref="ReleasedFor"/>.
    /// </summary>
    public static IpsOutboundOutcome Decide(
        IpsOutboundAlert alert,
        string? originSite,
        BlockingSettings settings,
        DateTime now,
        IReadOnlySet<string> activeOutbound,
        IReadOnlyDictionary<string, int> priorStrikes,
        BlockAllowlist allowlist,
        int? remoteAsn,
        double? extraRttMs = null,
        bool asnAvailable = true,
        bool rentedCloud = false,
        IReadOnlySet<string>? released = null)
    {
        var cls = Classify(alert);
        if (cls is IpsAlertClass.Noise or IpsAlertClass.DeviceAttacking) return new(cls, null, null);
        // The collector's backfill re-reads weeks of the console's log; only a current alert is acted on.
        if (now - alert.Timestamp > MaxAlertAge) return new(cls, null, null);
        if (settings.Mode == BlockingMode.Off || !settings.IpsOutbound) return new(cls, null, "IPS outbound blocking is off");
        if (BlockAllowlist.Normalize(alert.RemoteIp) is not { } ip) return new(cls, null, "Not an address");
        if (!NetworkUtilities.IsPublicIpAddress(ip)) return new(cls, null, "Not a public address");
        if (activeOutbound.Contains(ip)) return new(cls, null, "Already blocked");
        if (allowlist.Exempts(ip) is { } exempt) return new(cls, null, $"Exempt: {exempt}");
        if (released?.Contains(ip) == true) return new(cls, null, "Released by a user in the last 7 days");
        if (remoteAsn is { } asn && SharedHostingAsns.Contains(asn))
            return new(cls, null, $"Shared hosting (AS{asn})", LeftOpen: "many services share its network");
        // No distance check here, on purpose: a rented server near the site is as easy to rent as a distant one,
        // and a provider's own service is shared however far away it answers from.
        if (remoteAsn is { } cloud && CloudComputeAsns.Contains(cloud) && !rentedCloud)
            return new(cls, null, $"Shared cloud service (AS{cloud})", LeftOpen: "it is a shared cloud service");
        // Without the ASN database a shared front end cannot be told from ordinary hosting, unless the providers'
        // ranges already name the address as a rented server.
        if (!asnAvailable && !rentedCloud)
        {
            const string hosting = "Hosting unknown (no ASN database)";
            if (extraRttMs is not { } extra) return new(cls, null, $"{hosting}, distance not measured", NeedsDistance: true);
            if (extra < DistantRttMs)
                return new(cls, null, $"{hosting}, near the site (+{extra:F0} ms)", LeftOpen: "it is near the site and its network is unknown");
        }

        var strikes = priorStrikes.TryGetValue(ip, out var s) ? s : 0;
        var baseMinutes = cls == IpsAlertClass.CommandAndControl
            ? Math.Max(CommandAndControlBanMinutes, settings.BanMinutes)
            : settings.BanMinutes;
        var evidence = new IpsBlockEvidence(alert.SignatureId, alert.Signature, alert.Category, alert.ClientIp, alert.ClientMac,
            alert.Hostname, originSite ?? "", cls, extraRttMs);
        return new(cls, new ThreatBlock
        {
            SourceIp = ip,
            Trigger = BlockTrigger.IpsOutbound,
            Direction = BlockDirection.Outbound,
            Reason = Truncate(cls == IpsAlertClass.CommandAndControl ? $"Command and control: {alert.Signature}" : $"IPS: {alert.Signature}", 256),
            Evidence = evidence.ToJson(),
            Strikes = strikes,
            Enforced = settings.Mode == BlockingMode.Enforce,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(BlockDecisionEngine.BanMinutes(baseMinutes, strikes)),
        }, null);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
