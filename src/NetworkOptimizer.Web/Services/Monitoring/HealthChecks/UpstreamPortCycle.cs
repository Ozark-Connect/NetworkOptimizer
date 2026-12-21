using System.Text.Json;
using System.Text.Json.Nodes;
using NetworkOptimizer.Core;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Web.Services.Monitoring.HealthChecks;

/// <summary>The switch port a device's wired uplink lands on.</summary>
public sealed record UpstreamPort(string SwitchMac, string SwitchName, int PortIdx)
{
    /// <summary>"Garage Switch port 7", as the editor and alerts show it.</summary>
    public string Display => $"{SwitchName} port {PortIdx}";
}

/// <summary>
/// The pure half of the Bounce the upstream port's link remedy: finding the port, and editing a switch's
/// <c>port_overrides</c> so one port is disabled and later put back exactly as it was. UniFi Network
/// replaces the whole array on a write, so every edit keeps the other ports' entries untouched.
/// </summary>
[VendorSpecific("UniFi", "uplink / last_uplink, port_overrides disable shape, provisioned_at")]
public static class UpstreamPortCycle
{
    /// <summary>The <c>forward</c> value UniFi Network writes for a disabled port.</summary>
    public const string ForwardDisabled = "disabled";

    /// <summary>
    /// The upstream switch port of <paramref name="device"/>, or why there is none. The live uplink
    /// is used while the device is connected; the console's last recorded uplink while it is not.
    /// </summary>
    public static (UpstreamPort? Port, string? Reason) Resolve(DiscoveredDevice device, IReadOnlyList<DiscoveredDevice> devices)
    {
        if (HealthCheckRunner.EffectiveType(device) == DeviceType.Gateway)
            return (null, "A gateway has no upstream switch port.");

        var live = !string.IsNullOrEmpty(device.UplinkMac) && device.UplinkPort is > 0;
        var mac = live ? device.UplinkMac : device.LastUplinkMac;
        var port = live ? device.UplinkPort : device.LastUplinkPort;
        var type = live ? device.UplinkType : device.LastUplinkType;

        if (string.IsNullOrEmpty(mac))
            return (null, "UniFi Network has no uplink recorded for this device.");
        if (string.Equals(type, "wireless", StringComparison.OrdinalIgnoreCase))
            return (null, "This device's uplink is wireless, so there is no switch port to bounce.");
        if (port is not > 0)
            return (null, "UniFi Network has no upstream port recorded for this device.");

        var upstream = devices.FirstOrDefault(d => SameMac(d.Mac, mac));
        if (upstream == null)
            return (null, "UniFi Network does not list this device's upstream device.");
        if (upstream.Type is not (DeviceType.Switch or DeviceType.Gateway))
            return (null, $"The upstream device, {upstream.Name}, is not a switch or gateway.");
        // Disabling the upstream switch's own uplink would cut the console off from it, and the restore with it.
        if (upstream.LocalUplinkPort == port)
            return (null, $"Port {port} is {upstream.Name}'s own uplink, which Network Optimizer never disables.");

        return (new UpstreamPort(upstream.Mac, string.IsNullOrWhiteSpace(upstream.Name) ? upstream.Mac : upstream.Name, port.Value), null);
    }

    /// <summary>The switch's <c>port_overrides</c> array as stored, or an empty one when it has none.</summary>
    public static JsonArray ReadOverrides(UniFiDeviceResponse device)
    {
        if (device.AdditionalData == null
            || !device.AdditionalData.TryGetValue("port_overrides", out var el)
            || el.ValueKind != JsonValueKind.Array)
            return new JsonArray();
        return JsonNode.Parse(el.GetRawText()) as JsonArray ?? new JsonArray();
    }

    /// <summary>The entry for one port, or null when the port runs on its defaults.</summary>
    public static JsonObject? EntryFor(JsonArray overrides, int portIdx) =>
        overrides.OfType<JsonObject>().FirstOrDefault(o => PortIdxOf(o) == portIdx);

    /// <summary>
    /// A copy of <paramref name="overrides"/> with the port disabled, written the way UniFi Network 11's
    /// own Disable toggle writes it: port security on with no allowed MAC, every network removed, and no
    /// port profile. Never <c>forward</c> alone: the console discards it and puts the port on the
    /// default network instead.
    /// </summary>
    public static JsonArray WithDisabled(JsonArray overrides, int portIdx)
    {
        var result = (JsonArray)overrides.DeepClone();
        var entry = EntryFor(result, portIdx);
        if (entry == null)
        {
            entry = new JsonObject { ["port_idx"] = portIdx };
            result.Add(entry);
        }
        entry.Remove("portconf_id");
        entry["setting_preference"] = "manual";
        entry["forward"] = ForwardDisabled;
        entry["port_security_enabled"] = true;
        entry["port_security_mac_address"] = new JsonArray();
        entry["tagged_vlan_mgmt"] = "block_all";
        entry["tagged_networkconf_ids"] = new JsonArray();
        entry["native_networkconf_id"] = "";
        entry["voice_networkconf_id"] = "";
        return result;
    }

    /// <summary>
    /// A copy of <paramref name="current"/> with the port's entry replaced by <paramref name="snapshot"/>,
    /// or removed when the port had none. Other ports keep their current entries, including edits made
    /// while the port was down.
    /// </summary>
    public static JsonArray WithRestored(JsonArray current, int portIdx, JsonObject? snapshot)
    {
        var result = new JsonArray();
        var placed = false;
        foreach (var node in current)
        {
            if (node is JsonObject o && PortIdxOf(o) == portIdx)
            {
                if (!placed && snapshot != null) result.Add(snapshot.DeepClone());
                placed = true;
                continue;
            }
            result.Add(node?.DeepClone());
        }
        if (!placed && snapshot != null) result.Add(snapshot.DeepClone());
        return result;
    }

    /// <summary>
    /// Whether the stored array shows the port restored: every field of the snapshot holds its old
    /// value (the console may add defaults on its own), and a port that had no entry is not disabled.
    /// </summary>
    public static bool IsRestored(JsonArray stored, int portIdx, JsonObject? snapshot)
    {
        var entry = EntryFor(stored, portIdx);
        if (snapshot == null)
            return entry == null || !IsDisabled(entry);
        if (entry == null) return false;
        foreach (var (key, value) in snapshot)
        {
            if (!JsonNode.DeepEquals(value, entry[key])) return false;
        }
        // A field the old entry lacked must not still disable the port.
        return snapshot.ContainsKey("forward") || !IsDisabled(entry);
    }

    /// <summary>
    /// Whether a <c>port_overrides</c> entry disables its port: <c>forward</c> disabled, or port security
    /// on with no allowed MAC, which is how UniFi Network 11 stores its Disable toggle.
    /// </summary>
    public static bool IsDisabled(JsonObject entry)
    {
        if (string.Equals(entry["forward"]?.GetValueKind() == JsonValueKind.String ? entry["forward"]!.GetValue<string>() : null,
                ForwardDisabled, StringComparison.OrdinalIgnoreCase))
            return true;
        return entry["port_security_enabled"]?.GetValueKind() == JsonValueKind.True
            && entry["port_security_mac_address"] is not JsonArray { Count: > 0 };
    }

    /// <summary>
    /// When the console last pushed a config to the device (Unix seconds), or null when it does not say.
    /// A change after a write means the device has applied it; its port table's <c>up</c> can lag far behind.
    /// </summary>
    public static long? ProvisionedAt(UniFiDeviceResponse device)
    {
        if (device.AdditionalData == null || !device.AdditionalData.TryGetValue("provisioned_at", out var el)) return null;
        return el.ValueKind switch
        {
            JsonValueKind.Number when el.TryGetInt64(out var n) => n,
            JsonValueKind.Number when el.TryGetDouble(out var d) => (long)d,
            JsonValueKind.String when long.TryParse(el.GetString(), out var s) => s,
            _ => null,
        };
    }

    /// <summary>Whether the switch reports the port's link up, or null when its port table lacks the port.</summary>
    public static bool? PortUp(UniFiDeviceResponse device, int portIdx) =>
        device.PortTable?.FirstOrDefault(p => p.PortIdx == portIdx)?.Up;

    private static int? PortIdxOf(JsonObject o)
    {
        var node = o["port_idx"];
        if (node == null) return null;
        // Whatever shape the console sends, an unreadable port_idx matches no port rather than throwing.
        return node.GetValueKind() switch
        {
            JsonValueKind.Number when node.AsValue().TryGetValue<int>(out var i) => i,
            JsonValueKind.Number when node.AsValue().TryGetValue<double>(out var d) && d == Math.Floor(d) && d is >= 0 and <= int.MaxValue => (int)d,
            JsonValueKind.String when int.TryParse(node.GetValue<string>(), out var n) => n,
            _ => null,
        };
    }

    /// <summary>Whether two MACs name the same device, whatever their separators and case.</summary>
    public static bool SameMac(string? a, string? b) =>
        !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b)
        && string.Equals(a.Replace(":", "").Replace("-", ""), b.Replace(":", "").Replace("-", ""), StringComparison.OrdinalIgnoreCase);
}
