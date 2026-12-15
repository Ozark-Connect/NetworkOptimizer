using NetworkOptimizer.AgentProtocol;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Threats.Blocking;

namespace NetworkOptimizer.Web.Services.Ssh;

/// <summary>
/// Reads the gateway's firewall state for the Security Audit in one read-only SSH round trip: the live udapi
/// filter (GET only), both filter tables, and the ipset headers (never members). A partial read is discarded, so
/// a dropped session never reads as rules missing from the gateway.
/// </summary>
public sealed class GatewayFirewallReader
{
    private const string UdapiMarker = "###NO_UDAPI";
    private const string Ipv4Marker = "###NO_IPT4";
    private const string Ipv6Marker = "###NO_IPT6";
    private const string IpsetMarker = "###NO_IPSET";
    private const string IpsMarker = "###NO_IPS";
    private const string EndMarker = "###NO_END";

    // Suricata's state, only where /run/ips/config exists. The process is matched on its executable's name (Suricata 6
    // runs from /usr/bin, 8 from ips_8/), never by pattern on the whole command line, which this shell's own matches.
    // ps=ok marks that ps ran, so a gateway without ps never reads as Suricata not running.
    private const string IpsBody =
        "if [ -d /run/ips/config ]; then echo dir=1; " +
        "if out=$(ps -eo pid=,args= 2>/dev/null); then echo ps=ok; echo \"$out\" | awk '$2 ~ /(^|\\/)suricata$/ {print \"pid=\" $1}'; fi; " +
        "[ -f /run/ips/config/iface.yaml ] && { echo iface_file=1; sed -n 's/^[ -]*interface:[ ]*\\([^ ]*\\).*/iface=\\1/p' /run/ips/config/iface.yaml; }; " +
        "for b in /sys/class/net/br*; do [ -e \"$b\" ] && echo \"bridge=${b##*/}\"; done; " +
        "[ -f /run/ips/config/config.json ] && { printf 'config='; tr -d '\\n\\r' < /run/ips/config/config.json; echo; }; " +
        "fi; ";

    // Every command is a read. udapi takes GET only; PUT, POST, DELETE, and INTERNAL write the gateway.
    internal const string Command =
        $"echo '{UdapiMarker}'; command -v ubios-udapi-client >/dev/null 2>&1 && ubios-udapi-client -r -t 10 GET /firewall/filter 2>/dev/null; echo; " +
        $"echo '{Ipv4Marker}'; iptables-save -t filter 2>/dev/null; " +
        $"echo '{Ipv6Marker}'; ip6tables-save -t filter 2>/dev/null; " +
        $"echo '{IpsetMarker}'; ipset list -t 2>/dev/null; " +
        $"echo '{IpsMarker}'; " + IpsBody +
        $"echo '{EndMarker}'; true";

    /// <summary>The Intrusion Prevention section alone, for the re-read after a Suricata restart window.</summary>
    internal const string IpsCommand = $"echo '{IpsMarker}'; " + IpsBody + $"echo '{EndMarker}'; true";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(45);

    private readonly IGatewaySshService _ssh;
    private readonly ILogger _logger;

    public GatewayFirewallReader(IGatewaySshService ssh, ILogger logger)
    {
        _ssh = ssh;
        _logger = logger;
    }

    /// <summary>The snapshot, or null when the site has no usable gateway SSH or the read did not complete.</summary>
    public async Task<GatewayFirewallSnapshot?> ReadAsync(CancellationToken ct = default)
    {
        var settings = await _ssh.GetSettingsAsync();
        if (!settings.Enabled || string.IsNullOrEmpty(settings.Host) || !settings.HasCredentials)
        {
            _logger.LogInformation("Gateway firewall check skipped: no gateway SSH configured");
            return null;
        }
        if (await _ssh.IsAwaitingAgentTunnelAsync())
        {
            _logger.LogInformation("Gateway firewall check skipped: the gateway's On-Site Agent is offline");
            return null;
        }

        var (success, output) = await _ssh.RunCommandAsync(Command, Timeout, ct);
        if (!success)
        {
            _logger.LogWarning("Gateway firewall check skipped: the gateway read failed ({Error})", output.Trim());
            return null;
        }
        var snapshot = Parse(output);
        if (snapshot == null)
            _logger.LogWarning("Gateway firewall check skipped: the gateway read ended early ({Bytes:N0} bytes)", output.Length);
        return snapshot;
    }

    /// <summary>Splits the command's output into its sections; null when the end marker is missing.</summary>
    internal static GatewayFirewallSnapshot? Parse(string output)
    {
        var sections = new Dictionary<string, System.Text.StringBuilder>(StringComparer.Ordinal);
        System.Text.StringBuilder? current = null;
        var ended = false;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line is UdapiMarker or Ipv4Marker or Ipv6Marker or IpsetMarker or IpsMarker)
            {
                sections[line] = current = new System.Text.StringBuilder();
                continue;
            }
            if (line == EndMarker)
            {
                ended = true;
                break;
            }
            current?.AppendLine(line);
        }
        if (!ended) return null;

        string? Section(string marker) =>
            sections.TryGetValue(marker, out var text) && text.ToString().Trim() is { Length: > 0 } s ? s : null;
        return new GatewayFirewallSnapshot
        {
            UdapiFilterJson = Section(UdapiMarker),
            Iptables = Section(Ipv4Marker),
            Ip6tables = Section(Ipv6Marker),
            IpsetHeaders = Section(IpsetMarker),
            Ips = ParseIps(Section(IpsMarker)),
        };
    }

    /// <summary>
    /// Reads the Intrusion Prevention section again, after Suricata's restart window. Null when the read fails or ends
    /// early, so the caller keeps what it had.
    /// </summary>
    public async Task<GatewayIpsState?> ReadIpsAsync(CancellationToken ct = default)
    {
        var (success, output) = await _ssh.RunCommandAsync(IpsCommand, Timeout, ct);
        return success ? Parse(output)?.Ips : null;
    }

    /// <summary>The IPS section's key=value lines; null when the gateway has no <c>/run/ips/config</c>.</summary>
    internal static GatewayIpsState? ParseIps(string? section)
    {
        if (section == null) return null;
        var lines = section.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (!lines.Contains("dir=1")) return null;

        string[] Values(string key) => lines.Where(l => l.StartsWith(key + "=", StringComparison.Ordinal))
            .Select(l => l[(key.Length + 1)..]).Where(v => v.Length > 0).ToArray();
        return new GatewayIpsState
        {
            ProcessListRead = lines.Contains("ps=ok"),
            SuricataPids = Values("pid").Select(v => int.TryParse(v, out var pid) ? pid : 0).Where(p => p > 0).ToList(),
            InspectedInterfaces = lines.Contains("iface_file=1") ? Values("iface").Distinct(StringComparer.Ordinal).ToList() : null,
            Bridges = Values("bridge").Distinct(StringComparer.Ordinal).ToList(),
            ConfigJson = Values("config").FirstOrDefault(),
        };
    }

    /// <summary>
    /// What Threat Intelligence's gateway agent should hold, from what the server last sent it; null when the site
    /// does not block through a gateway agent.
    /// </summary>
    public static GatewayBlocklistExpectation? Expectation(IGatewayAgentBlocklist? blocklist, string? site)
    {
        if (blocklist?.LastSent(site) is not { } sent) return null;
        var entries = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [GatewayBlocklistRules.BlockV4] = sent.BlockV4,
            [GatewayBlocklistRules.BlockV6] = sent.BlockV6,
            [GatewayBlocklistRules.OutV4] = sent.OutV4,
            [GatewayBlocklistRules.OutV6] = sent.OutV6,
        };
        if (sent.FeedsSplit)
        {
            entries[GatewayBlocklistRules.FeedV4] = sent.FeedV4;
            entries[GatewayBlocklistRules.FeedV6] = sent.FeedV6;
        }
        return new GatewayBlocklistExpectation
        {
            ChainName = GatewayBlocklistRules.ChainName,
            CoreRulesV4 = GatewayBlocklistRules.CoreChain(sent.FeedsSplit, v6: false),
            CoreRulesV6 = GatewayBlocklistRules.CoreChain(sent.FeedsSplit, v6: true),
            SentEntries = entries,
        };
    }
}
