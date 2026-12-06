using System.Text.Json.Nodes;
using NetworkOptimizer.Storage.Models;

namespace NetworkOptimizer.Web.Services.ChangeControl;

/// <summary>
/// The few fields that say what a created or removed object is, for its row on Compare and Drift from Baseline.
/// A field at its default gets no row; the YAML view holds every field.
/// </summary>
public static class KeyFields
{
    // A list longer than this shows as a count ("6 clients").
    private const int ListedItems = 3;

    private static readonly Dictionary<string, string> BandNames = new(StringComparer.Ordinal)
    {
        ["2g"] = "2.4 GHz", ["5g"] = "5 GHz", ["6g"] = "6 GHz",
    };

    /// <summary>
    /// Key-field rows for <paramref name="diff"/> (a created object's values in New, a removed one's in Old), and
    /// how many more fields its YAML writes. <paramref name="state"/> is the side the object is on.
    /// </summary>
    public static (List<StoredField> Rows, int More) For(ObjectDiff diff, ConfigIdentityContext names, ConfigState state)
    {
        var created = diff.Action == ConfigChangeAction.Created;
        if (diff.Action is not (ConfigChangeAction.Created or ConfigChangeAction.Deleted)
            || (created ? diff.After : diff.Before) is not { } o
            || ConfigCollections.Get(diff.Collection) is not { } def)
            return ([], 0);

        var b = new Builder(o, names, ClientNames(state));
        switch (diff.Collection)
        {
            case "firewall_policy": b.FirewallPolicy(); break;
            case "networkconf": b.Network(); break;
            case "wlanconf": b.Wlan(); break;
            case "portconf": b.PortProfile(); break;
            case "static_dns": b.Field("record_type"); b.Field("key"); b.Field("value"); break;
            case "portforward": b.PortForward(); break;
            case "nat": b.Nat(); break;
            case "firewallgroup": b.Field("group_type", "Type"); b.List("Members", o["group_members"], "member", "group_members"); break;
            case "trafficroute": b.Field("matching_target", "Match"); b.Field("network_id"); b.Field("next_hop", "Next Hop"); break;
            case "routing":
                b.Field("static-route_network", "Network"); b.Field("static-route_nexthop", "Next Hop"); b.Field("static-route_distance", "Distance");
                break;
            case "user": b.Client(); break;
            default: b.Identity(def); break;
        }

        var rows = b.Rows.Select(r => new StoredField
        {
            Path = r.Path,
            Label = r.Label,
            Old = created ? "" : r.Value,
            New = created ? r.Value : "",
        }).ToList();
        b.Used.Add(def.NameField);
        var more = YamlConverter.WrittenFields(def, o).Count(k => !b.Used.Contains(k));
        return (rows, more);
    }

    /// <summary>Puts the key-field rows on a created or removed object's view.</summary>
    public static void Apply(ChangeObjectView view, ObjectDiff diff, ConfigIdentityContext names, ConfigState state)
    {
        var (rows, more) = For(diff, names, state);
        view.Fields.AddRange(rows);
        view.MoreFields = more;
    }

    // Client names by MAC: a policy's client_macs hold MACs, not object IDs.
    private static Dictionary<string, string> ClientNames(ConfigState state)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!state.Collections.TryGetValue("user", out var clients)) return map;
        var def = ConfigCollections.Get("user");
        foreach (var c in clients)
            if (c["mac"]?.ToString() is { Length: > 0 } mac)
                map.TryAdd(mac, ConfigState.DisplayName(def, c));
        return map;
    }

    private sealed class Builder(JsonObject o, ConfigIdentityContext names, Dictionary<string, string> clients)
    {
        public List<(string Path, string Label, string Value)> Rows { get; } = [];
        public HashSet<string> Used { get; } = new(StringComparer.Ordinal);

        public void Add(string path, string label, string? value)
        {
            Used.Add(path.Split('.')[0]);
            if (!IsEmpty(value)) Rows.Add((path, label, value!));
        }

        /// <summary>A field by its usual label and value, references shown by name.</summary>
        public void Field(string key, string? label = null) =>
            Add(key, label ?? ChangeDescriber.LabelFor(key, o), Text(o[key], key));

        public void List(string label, JsonNode? node, string noun, string path)
        {
            var items = Items(node).Select(i => names.NameOf(i)).ToList();
            Add(path, label, Listed(items, noun));
        }

        public void FirewallPolicy()
        {
            Field("action");
            if (Bool(o["enabled"]) == false) Add("enabled", ChangeDescriber.EnabledLabel, "Off");
            Add("source", "Source", Side(o["source"] as JsonObject));
            Add("destination", "Destination", Side(o["destination"] as JsonObject));
            if (o["protocol"]?.ToString() is { } protocol && !protocol.Equals("all", StringComparison.OrdinalIgnoreCase))
                Field("protocol");
            Port("source");
            Port("destination");
            if (o["schedule"]?["mode"]?.ToString() is { } mode && !mode.Equals("ALWAYS", StringComparison.OrdinalIgnoreCase))
                Add("schedule", "Schedule", ChangeDescriber.DisplayValue(mode));
        }

        public void Network()
        {
            if (o["purpose"]?.ToString() is { Length: > 0 } purpose)
                Add("purpose", "Purpose", ChangeDescriber.Title(purpose.Replace('-', ' ')));
            if (Bool(o["vlan_enabled"]) != false) Field("vlan");
            Field("ip_subnet");
            if (Bool(o["dhcpd_enabled"]) == true && o["dhcpd_start"] is { } start && o["dhcpd_stop"] is { } stop)
                Add("dhcpd_start", "DHCP Range", $"{start} - {stop}");
            Used.UnionWith(["vlan_enabled", "dhcpd_enabled", "dhcpd_stop"]);
            Field("firewall_zone_id");
        }

        public void Wlan()
        {
            Field("networkconf_id");
            Add("security", ChangeDescriber.SecurityProtocol, ChangeDescriber.WlanSecurity(o));
            Add("wlan_bands", "Bands", string.Join(", ", Items(o["wlan_bands"]).Select(b => BandNames.GetValueOrDefault(b, b))));
            if (Bool(o["hide_ssid"]) == true) Add("hide_ssid", "Hidden", "On");
        }

        public void PortProfile()
        {
            Field("native_networkconf_id");
            Field("tagged_vlan_mgmt");
            if (o["poe_mode"]?.ToString() is { } poe && !poe.Equals("auto", StringComparison.OrdinalIgnoreCase)) Field("poe_mode");
        }

        public void PortForward()
        {
            Field("pfwd_interface", "Interface");
            Field("dst_port", "Port");
            Field("proto", "Protocol");
            var to = o["fwd"]?.ToString();
            var port = o["fwd_port"]?.ToString();
            Add("fwd", "Forward To", string.IsNullOrEmpty(port) ? to : $"{to}:{port}");
            Used.Add("fwd_port");
        }

        public void Nat()
        {
            Field("type");
            Field("in_interface", "In Interface");
            Field("out_interface", "Out Interface");
            var ip = o["ip_address"]?.ToString();
            var port = o["port"]?.ToString();
            Add("ip_address", "Translate To", string.IsNullOrEmpty(port) ? ip : $"{ip}:{port}");
            Used.Add("port");
        }

        public void Client()
        {
            Field("mac", "MAC");
            if (Bool(o["use_fixedip"]) == true) Field("fixed_ip");
            Used.Add("use_fixedip");
            Field("network_id");
        }

        /// <summary>The collection's Identity group: every collection's first field group.</summary>
        public void Identity(ConfigCollectionDef def)
        {
            var group = def.FieldGroups.Count > 0 ? def.FieldGroups[0].Fields : [];
            foreach (var key in group.Where(k => k != def.NameField && !ConfigCollections.IsSecretField(def, k)))
            {
                if (Rows.Count >= 5) break;
                if (o[key] is JsonValue v && v.TryGetValue<bool>(out var flag) && !flag) continue;
                Field(key);
            }
        }

        // "Internal: Gaming Devices": the zone, then what the side matches in it.
        private string Side(JsonObject? side)
        {
            if (side == null) return "";
            var zone = names.NameOf(side["zone_id"]?.ToString());
            var except = side.Where(p => p.Key.StartsWith("match_opposite_", StringComparison.Ordinal) && p.Key != "match_opposite_ports")
                .Any(p => Bool(p.Value) == true);
            var target = side["matching_target"]?.ToString()?.ToUpperInvariant() switch
            {
                "ANY" or null => "Any",
                "CLIENT" => Listed(Items(side["client_macs"]).Select(m => clients.GetValueOrDefault(m, m)).ToList(), "client"),
                "NETWORK" => Listed(Items(side["network_ids"]).Select(i => names.NameOf(i)).ToList(), "network"),
                "IP" when side["ip_group_id"]?.ToString() is { Length: > 0 } group => names.NameOf(group),
                "IP" => Listed(Items(side["ips"]), "address", "addresses"),
                "REGION" => Listed(Items(side["regions"]), "region"),
                "WEB" => Listed(Items(side["web_domains"]), "domain"),
                "APP" => Listed(Items(side["app_ids"]), "app"),
                "APP_CATEGORY" => Listed(Items(side["app_category_ids"]), "app category", "app categories"),
                var other => ChangeDescriber.DisplayValue(other) ?? other,
            };
            if (except) target = $"all except {target}";
            return string.IsNullOrEmpty(zone) ? target : $"{zone}: {target}";
        }

        private void Port(string sideKey)
        {
            if (o[sideKey] is not JsonObject side) return;
            var value = side["port_matching_type"]?.ToString()?.ToUpperInvariant() switch
            {
                "SPECIFIC" => side["port"]?.ToString(),
                "OBJECT" => names.NameOf(side["port_group_id"]?.ToString()),
                _ => null,
            };
            if (value == null) return;
            Rows.Add(($"{sideKey}.port", ChangeDescriber.LabelFor($"{sideKey}.port"), value));
        }

        private string? Text(JsonNode? node, string key) =>
            node == null ? null : ChangeDescriber.DisplayValue(ChangeDescriber.Value(node, names), key);

        private static string Listed(List<string> items, string noun, string? plural = null) =>
            items.Count == 0 ? "" : items.Count <= ListedItems ? string.Join(", ", items)
                : $"{items.Count} {(plural ?? noun + "s")}";

        private static List<string> Items(JsonNode? node) =>
            node is JsonArray a ? a.Select(e => e?.ToString() ?? "").Where(s => s.Length > 0).ToList() : [];

        private static bool? Bool(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

        private static bool IsEmpty(string? value) =>
            string.IsNullOrEmpty(value) || value.Equals("none", StringComparison.OrdinalIgnoreCase);
    }
}
