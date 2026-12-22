using System.Text.Json;
using System.Text.Json.Nodes;
using NetworkOptimizer.Core;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.Firmware;

namespace NetworkOptimizer.Web.Services.Monitoring.HealthChecks;

/// <summary>The switch port a device's wired uplink lands on.</summary>
public sealed record UpstreamPort(string SwitchMac, string SwitchName, int PortIdx)
{
    /// <summary>"Garage Switch port 7", as the editor and alerts show it.</summary>
    public string Display => $"{SwitchName} port {PortIdx}";

    /// <summary>
    /// True when the port comes from the console's last recorded uplink, because the device has no live
    /// one. Something else may have taken the port since.
    /// </summary>
    public bool FromLastUplink { get; init; }
}

/// <summary>What a switch reported about one port before a disable was sent, to tell a change from what was already so.</summary>
public sealed record PortBaseline(long? ProvisionedAt, bool? Up, bool StpDisabled)
{
    /// <summary>Whether the switch can show the disable at all. A port already down on a console with no <c>provisioned_at</c> cannot.</summary>
    public bool Observable => ProvisionedAt != null || Up == true || (Up != null && !StpDisabled);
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

        var name = string.IsNullOrWhiteSpace(upstream.Name) ? upstream.Mac : upstream.Name;
        // A recorded uplink says where the device was. Another device live on that port means the port moved on.
        if (!live && devices.FirstOrDefault(d => !SameMac(d.Mac, device.Mac) && d.State != (int)UniFiDeviceState.Disconnected
                && SameMac(d.UplinkMac, mac) && d.UplinkPort == port) is { } other)
            return (null, Occupied(port.Value, name, string.IsNullOrWhiteSpace(other.Name) ? other.Mac : other.Name));

        return (new UpstreamPort(upstream.Mac, name, port.Value) { FromLastUplink = !live }, null);
    }

    /// <summary>
    /// Why a port resolved from a recorded uplink is left alone: a wired client UniFi Network lists on it
    /// that is not the device. Null when the port is free or the uplink is live.
    /// </summary>
    public static string? OccupiedByClient(UpstreamPort port, string deviceMac, IEnumerable<UniFiClientResponse> clients)
    {
        if (!port.FromLastUplink) return null;
        var client = clients.FirstOrDefault(c => c.IsWired && c.SwPort == port.PortIdx
            && SameMac(c.SwMac, port.SwitchMac) && !SameMac(c.Mac, deviceMac));
        if (client == null) return null;
        var name = !string.IsNullOrWhiteSpace(client.Name) ? client.Name
            : !string.IsNullOrWhiteSpace(client.Hostname) ? client.Hostname : client.Mac;
        return Occupied(port.PortIdx, port.SwitchName, name);
    }

    private static string Occupied(int portIdx, string switchName, string occupant) =>
        $"Port {portIdx} on {switchName} now carries {occupant}, so it is left alone.";

    /// <summary>
    /// Why bouncing the device's upstream link could never be undone, or null when it can: the UniFi
    /// Console, or the observer Network Optimizer reaches it from, sits behind the device, so the disable
    /// would cut the path the restore needs. An observer nobody could place does not block.
    /// </summary>
    /// <param name="deviceMac">The device whose upstream link is bounced.</param>
    /// <param name="port">Its resolved upstream port.</param>
    /// <param name="devices">The site's devices.</param>
    /// <param name="positions">Where the console and the observers sit.</param>
    /// <param name="defaultSite">The default site is reached from this server; any other site through its On-Site Agents.</param>
    public static string? CutOffReason(
        string deviceMac, UpstreamPort port, IReadOnlyCollection<RolloutDeviceObservation> devices,
        RolloutObserverPositions positions, bool defaultSite)
    {
        var parents = RolloutDarkSet.ParentMap(devices);
        bool Behind(string? attachMac) => !string.IsNullOrEmpty(attachMac)
            && RolloutDarkSet.ChainToRoot(MacNormalizer.Normalize(attachMac), parents).Any(m => SameMac(m, deviceMac));

        var observers = positions.VantageAttachMacs
            .Where(v => string.Equals(v.Key, RolloutObserverLocator.ServerVantage, StringComparison.OrdinalIgnoreCase) == defaultSite);
        return Behind(positions.ConsoleAttachMac) || observers.Any(v => Behind(v.Value))
            ? $"Bouncing this link would cut the UniFi Console or Network Optimizer off from {port.SwitchName}, so the port could not be restored."
            : null;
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
        // Fields the disable added and the old entry lacked must not still disable the port.
        return IsDisabled(snapshot) || !IsDisabled(entry);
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

    /// <summary>The port's state before a disable is sent.</summary>
    public static PortBaseline Baseline(UniFiDeviceResponse device, int portIdx)
    {
        var row = device.PortTable?.FirstOrDefault(p => p.PortIdx == portIdx);
        return new PortBaseline(ProvisionedAt(device), row?.Up, IsStpDisabled(row));
    }

    /// <summary>
    /// Whether the switch has applied a disable sent after <paramref name="before"/> was read: a new
    /// <c>provisioned_at</c>, or the port newly down or newly STP-disabled. A port that was already down
    /// proves nothing by still being down.
    /// </summary>
    public static bool DisableApplied(PortBaseline before, UniFiDeviceResponse now, int portIdx)
    {
        if (before.ProvisionedAt != null && ProvisionedAt(now) is { } at && at != before.ProvisionedAt) return true;
        var row = now.PortTable?.FirstOrDefault(p => p.PortIdx == portIdx);
        if (row == null) return false;
        if (before.Up == true && !row.Up) return true;
        return before.Up != null && !before.StpDisabled && IsStpDisabled(row);
    }

    private static bool IsStpDisabled(SwitchPort? row) =>
        string.Equals(row?.StpState, "disabled", StringComparison.OrdinalIgnoreCase);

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
