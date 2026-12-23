namespace NetworkOptimizer.Audit.Models;

/// <summary>
/// Represents a UniFi switch or gateway device with switch ports
/// </summary>
public class SwitchInfo
{
    /// <summary>
    /// Device name
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// MAC address
    /// </summary>
    public string? MacAddress { get; init; }

    /// <summary>
    /// Model code (e.g., "USW-Enterprise-8-PoE")
    /// </summary>
    public string? Model { get; init; }

    /// <summary>
    /// Friendly model name
    /// </summary>
    public string? ModelName { get; init; }

    /// <summary>
    /// Device type (usw, udm, ugw, uxg)
    /// </summary>
    public string? Type { get; init; }

    /// <summary>
    /// IP address
    /// </summary>
    public string? IpAddress { get; init; }

    /// <summary>
    /// Firmware version (e.g., "7.6.2.17186") from the device's version field
    /// </summary>
    public string? FirmwareVersion { get; init; }

    /// <summary>
    /// Configured DNS server 1 (from config_network.dns1)
    /// </summary>
    public string? ConfiguredDns1 { get; init; }

    /// <summary>
    /// Configured DNS server 2 (from config_network.dns2)
    /// </summary>
    public string? ConfiguredDns2 { get; init; }

    /// <summary>
    /// Network configuration type (dhcp, static)
    /// </summary>
    public string? NetworkConfigType { get; init; }

    /// <summary>
    /// Whether this is a gateway device (UDM, UXG, etc.)
    /// </summary>
    public bool IsGateway { get; init; }

    /// <summary>
    /// Whether this is a UDM-family device acting as an Access Point (mesh AP).
    /// When true, the device should be labeled as [AP] instead of [Switch].
    /// </summary>
    public bool IsAccessPoint { get; init; }

    /// <summary>
    /// Whether this is a UniFi power device (UPS, PDU, RPS, smart plug/strip).
    /// Ubiquiti reports these with SWITCH device capabilities, so they expose a single
    /// internal/management port_table row that is not a controllable downstream edge port.
    /// </summary>
    public bool IsPowerDevice { get; init; }

    /// <summary>
    /// Whether this device's ports cannot be configured in UniFi.
    /// A UX in AP mode doesn't expose its switch ports for configuration,
    /// and UniFi power devices (UPS/PDU/RPS) expose only a non-controllable internal port,
    /// so port-level audit issues are not actionable for either.
    /// </summary>
    public bool HasUnmanageablePorts =>
        (IsAccessPoint && ModelName == "UX") || IsPowerDevice;

    /// <summary>
    /// Whether this device's ports are configurable only in the UniFi mobile app.
    /// Port Manager leaves out a UX7 in AP mode, though the device list carries its ports and their settings.
    /// </summary>
    public bool HasMobileOnlyPorts => IsAccessPoint && ModelName == "UX7";

    /// <summary>
    /// Whether UniFi can only enable or disable this device's LAN port, with no VLAN choice on it.
    /// UniFi leaves a UX or UX7 out of its port VLAN settings while it is the gateway, unless the device reports VLAN support.
    /// </summary>
    public bool HasFixedPortVlans => IsGateway && ModelName is "UX" or "UX7" && !Capabilities.ReportsVlanSupport;

    /// <summary>
    /// Switch capabilities
    /// </summary>
    public SwitchCapabilities Capabilities { get; init; } = new();

    /// <summary>
    /// Port table
    /// </summary>
    public List<PortInfo> Ports { get; init; } = new();
}

/// <summary>
/// Switch hardware capabilities
/// </summary>
public class SwitchCapabilities
{
    /// <summary>
    /// Maximum number of custom MAC ACLs supported
    /// </summary>
    public int MaxCustomMacAcls { get; init; }

    /// <summary>
    /// Whether the device reports VLAN features of its own (vlan_caps). Many switches leave it out.
    /// </summary>
    public bool ReportsVlanSupport { get; init; }

    /// <summary>
    /// Whether 802.1X port control is enabled on this switch.
    /// From the device-level dot1x_portctrl_enabled field.
    /// </summary>
    public bool Dot1xPortCtrlEnabled { get; init; }

    /// <summary>
    /// Whether the switch supports port isolation
    /// </summary>
    public bool SupportsIsolation { get; init; }

    /// <summary>
    /// Whether the switch supports PoE
    /// </summary>
    public bool SupportsPoe { get; init; }

    /// <summary>
    /// Maximum PoE power budget in watts
    /// </summary>
    public double MaxPoePower { get; init; }
}
