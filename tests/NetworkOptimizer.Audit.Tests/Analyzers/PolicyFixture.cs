using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Core.Enums;

namespace NetworkOptimizer.Audit.Tests.Analyzers;

/// <summary>Zone-based policies in the shape UniFi Network stores, read through the real parser.</summary>
internal static class PolicyFixture
{
    public const string Internal = "z-int";
    public const string External = "z-ext";
    public const string HardwareMac = "00:11:22:33:44:55";
    public const string PrivateMac = "aa:bb:cc:dd:ee:ff";

    public static readonly Dictionary<string, string> ZoneNames = new() { [Internal] = "Internal", [External] = "External" };

    public const string Any = """{"matching_target":"ANY"}""";
    public static string Ips(params string[] ips) => $$"""{"matching_target":"IP","ips":{{JsonSerializer.Serialize(ips)}}}""";
    public static string NotIps(params string[] ips) => $$"""{"matching_target":"IP","match_opposite_ips":true,"ips":{{JsonSerializer.Serialize(ips)}}}""";
    public static string Nets(params string[] ids) => $$"""{"matching_target":"NETWORK","network_ids":{{JsonSerializer.Serialize(ids)}}}""";
    public static string NotNets(params string[] ids) => $$"""{"matching_target":"NETWORK","match_opposite_networks":true,"network_ids":{{JsonSerializer.Serialize(ids)}}}""";
    public static string Macs(params string[] macs) => $$"""{"matching_target":"CLIENT","client_macs":{{JsonSerializer.Serialize(macs)}}}""";

    /// <summary>Merges more fields into one side: Ips("192.0.2.1").With(ports).</summary>
    public static string With(this string side, string more)
    {
        var node = JsonNode.Parse(side)!.AsObject();
        foreach (var (key, value) in JsonNode.Parse(more)!.AsObject()) node[key] = value?.DeepClone();
        return node.ToJsonString();
    }

    public static string Ports(string ports, bool opposite = false) =>
        $$"""{"port_matching_type":"SPECIFIC","port":"{{ports}}","match_opposite_ports":{{(opposite ? "true" : "false")}}}""";

    /// <summary>One policy; <paramref name="more"/> overrides any top-level field.</summary>
    public static string Policy(string name, string action = "ALLOW", int index = 10000, string source = Any, string destination = Any,
        string from = Internal, string to = Internal, string more = "{}") => $$"""
        {"_id":"p-{{name}}","name":"{{name}}","action":"{{action}}","enabled":true,"index":{{index}},"predefined":false,
         "protocol":"all","ip_version":"BOTH","connection_state_type":"ALL","schedule":{"mode":"ALWAYS"},
         "source":{{source.With($$"""{"zone_id":"{{from}}"}""")}},"destination":{{destination.With($$"""{"zone_id":"{{to}}"}""")}}}
        """.With(more);

    public static List<FirewallRule> Parse(params string[] policies)
    {
        using var doc = JsonDocument.Parse($"[{string.Join(",", policies)}]");
        return new FirewallRuleParser(NullLogger<FirewallRuleParser>.Instance).ExtractFirewallPolicies(doc.RootElement.Clone());
    }

    public static NetworkInfo Network(string id, string name, string subnet, NetworkPurpose purpose = NetworkPurpose.Home,
        bool internet = true, bool ipv6 = false, string zone = Internal) => new()
        {
            Id = id,
            Name = name,
            VlanId = 10,
            Subnet = subnet,
            Purpose = purpose,
            FirewallZoneId = zone,
            InternetAccessEnabled = internet,
            HasIpv6 = ipv6,
        };

    public static Dictionary<string, KnownClient> Clients(params KnownClient[] clients) => clients.ToDictionary(c => c.Mac);
}
