using NetworkOptimizer.Alerts.Models;
using NetworkOptimizer.Core.Enums;

namespace NetworkOptimizer.Alerts;

/// <summary>
/// Default alert rules seeded when the AlertRules table is empty on startup.
/// Rule names use "Nav Title: Description" format to match the app's menu structure.
/// Rules that need infrastructure configured (speed tests, etc.) are disabled by default
/// as helpful starting points for users to enable after setup.
/// </summary>
public static class DefaultAlertRules
{
    /// <summary>The WAN speed test degradation rule's shipped name, which its first-use enable matches.</summary>
    public const string WanSpeedDegradationRuleName = "WAN Speed Test: Degradation";

    public static List<AlertRule> GetDefaults() =>
    [
        // --- Security Audit rules (enabled - only needs UniFi connection) ---
        new AlertRule
        {
            Name = "Security Audit: Score Drop",
            IsEnabled = true,
            EventTypePattern = "audit.score_dropped",
            Source = "audit",
            MinSeverity = AlertSeverity.Warning,
            ThresholdPercent = 15,
            CooldownSeconds = 3600 // 1 hour
        },
        new AlertRule
        {
            Name = "Security Audit: Completed",
            IsEnabled = false,
            EventTypePattern = "audit.completed",
            Source = "audit",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 3600 // 1 hour
        },
        new AlertRule
        {
            Name = "Security Audit: Critical Finding",
            IsEnabled = true,
            EventTypePattern = "audit.critical_findings",
            Source = "audit",
            MinSeverity = AlertSeverity.Critical,
            CooldownSeconds = 0
        },
        // Scheduled runs only, and only when the count at that severity rose since the previous audit,
        // so a steady site stays quiet and no cooldown is needed.
        new AlertRule
        {
            Name = "Security Audit: New Recommendations",
            IsEnabled = true,
            EventTypePattern = "audit.new_recommendations",
            Source = "audit",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Security Audit: New Info Findings",
            IsEnabled = true,
            EventTypePattern = "audit.new_info_findings",
            Source = "audit",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },

        // --- Device monitoring (enabled - these only fire for changes nobody asked for: the
        // evaluators stay silent while UniFi reports a device upgrading or provisioning) ---
        new AlertRule
        {
            Name = "Device Offline",
            IsEnabled = true,
            EventTypePattern = "device.offline",
            Source = "device",
            MinSeverity = AlertSeverity.Error,
            CooldownSeconds = 1800 // 30 minutes - the evaluator fires once per outage
        },
        new AlertRule
        {
            Name = "Device Recovered",
            IsEnabled = true,
            EventTypePattern = "device.recovered",
            Source = "device",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 60 // 1 minute - recoveries are paired with offline events
        },
        // Answering on the network but not reporting to UniFi Network. The evaluator holds it 5
        // minutes first, so a Network restart or inform address change never reaches this rule.
        new AlertRule
        {
            Name = "Device Not Reporting",
            IsEnabled = true,
            EventTypePattern = "device.unmanaged",
            Source = "device",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes - the evaluator fires once per episode
        },
        new AlertRule
        {
            Name = "Device Reporting Again",
            IsEnabled = true,
            EventTypePattern = "device.managed",
            Source = "device",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 60 // 1 minute - paired with device.unmanaged
        },
        // Reboot reasons are published Info for a restart someone meant (commanded, firmware
        // upgrade) and Warning for one nobody did (power loss, hang, panic, watchdog). Seeded at
        // Warning so only the latter notify; drop it to Info to be told about every restart.
        new AlertRule
        {
            Name = "Device Restarted",
            IsEnabled = true,
            EventTypePattern = "device.rebooted",
            Source = "device",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 300 // 5 minutes
        },

        // --- Wi-Fi Optimizer (enabled, digest only - works automatically) ---
        new AlertRule
        {
            Name = "Wi-Fi Optimizer: Channel Congestion",
            IsEnabled = true,
            EventTypePattern = "wifi.congestion",
            Source = "wifi",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 3600, // 1 hour
            DigestOnly = true // High frequency, low urgency
        },

        // --- Threat Intelligence (enabled - works with IPS data) ---
        new AlertRule
        {
            Name = "Threat Intelligence: Critical Event",
            IsEnabled = true,
            EventTypePattern = "threats.ips_event",
            Source = "threats",
            MinSeverity = AlertSeverity.Critical,
            CooldownSeconds = 60 // 1 minute
        },

        // --- Threat Intelligence: Attack Chain (enabled - multi-stage attacks are high signal) ---
        new AlertRule
        {
            Name = "Threat Intelligence: Attack Chain",
            IsEnabled = true,
            EventTypePattern = "threats.attack_chain",
            Source = "threats",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 3600 // 1 hour
        },
        // --- Threat Intelligence: a device on the site reaching a public block list (a likely infected device) ---
        new AlertRule
        {
            Name = "Threat Intelligence: Public Block List Contact",
            IsEnabled = true,
            EventTypePattern = "threats.public_list_contact",
            Source = "threats",
            MinSeverity = AlertSeverity.Critical,
            CooldownSeconds = 3600 // 1 hour per device
        },
        new AlertRule
        {
            Name = "Threat Intelligence: Public Block List Attempt",
            IsEnabled = true,
            EventTypePattern = "threats.public_list_attempt",
            Source = "threats",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 3600 // 1 hour per device
        },
        // --- Threat Intelligence: WAN Flood Protection (one alert per flood episode, raised by the gateway agent's report) ---
        new AlertRule
        {
            Name = "Threat Intelligence: WAN Flood",
            IsEnabled = true,
            EventTypePattern = "threats.wan_flood",
            Source = "threats",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            Name = "Threat Intelligence: WAN Flood Conntrack Pressure",
            IsEnabled = true,
            EventTypePattern = "threats.wan_flood_conntrack",
            Source = "threats",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            Name = "Threat Intelligence: WAN Flood Protection Table Full",
            IsEnabled = true,
            EventTypePattern = "threats.wan_flood_table_full",
            Source = "threats",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 3600 // 1 hour
        },
        new AlertRule
        {
            Name = "Threat Intelligence: WAN Flood Protection Not Enforced",
            IsEnabled = true,
            EventTypePattern = "threats.wan_flood_unenforced",
            Source = "threats",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 21600 // 6 hours
        },
        new AlertRule
        {
            Name = "Threat Intelligence: Early-Stage Attack Chain",
            IsEnabled = false,
            EventTypePattern = "threats.attack_chain_attempt",
            Source = "threats",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 3600 // 1 hour
        },
        new AlertRule
        {
            Name = "Threat Intelligence: Attack Pattern",
            IsEnabled = false,
            EventTypePattern = "threats.attack_pattern",
            Source = "threats",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 3600 // 1 hour
        },

        // --- WAN Speed Test (disabled until the site's first successful WAN speed test, from the
        // server, a site agent, or the gateway; see WanSpeedAlertPublisher) ---
        new AlertRule
        {
            Name = WanSpeedDegradationRuleName,
            IsEnabled = false,
            EventTypePattern = "wan.speed_degradation",
            Source = "wan",
            MinSeverity = AlertSeverity.Warning,
            ThresholdPercent = 40,
            CooldownSeconds = 1800 // 30 minutes
        },

        // --- WAN link speed (enabled - needs only the console connection) ---
        // No cooldown on either rule: a re-publish supersedes its own open alert before rules run,
        // and shares its cooldown key, so a cooldown would drop the replacement (see Starlink below).
        new AlertRule
        {
            Name = "WAN: Link Speed Degraded",
            IsEnabled = true,
            EventTypePattern = "wan.link_speed_degraded",
            Source = "wan",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0 // 5 minute sustain to open, then once per episode
        },
        new AlertRule
        {
            Name = "WAN: Link Speed Recovered",
            IsEnabled = true,
            EventTypePattern = "wan.link_speed_recovered",
            Source = "wan",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0 // 5 minute sustain to close, paired with the degraded alert
        },

        // --- LAN Health (enabled - needs only the console connection) ---
        // No cooldown: each opens once per episode behind a 5 minute sustain and closes on its recovery.
        new AlertRule
        {
            Name = "LAN Health: Link Flapping",
            IsEnabled = true,
            EventTypePattern = "monitoring.link_flapping",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "LAN Health: Link Stable",
            IsEnabled = true,
            EventTypePattern = "monitoring.link_stable",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "LAN Health: Link Speed Degraded",
            IsEnabled = true,
            EventTypePattern = "monitoring.link_speed_degraded",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "LAN Health: Link Speed Recovered",
            IsEnabled = true,
            EventTypePattern = "monitoring.link_speed_recovered",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "LAN Health: Link Errors",
            IsEnabled = true,
            EventTypePattern = "monitoring.link_errors",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "LAN Health: Link Errors Cleared",
            IsEnabled = true,
            EventTypePattern = "monitoring.link_errors_cleared",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "LAN Health: Broadcast Storm",
            IsEnabled = true,
            EventTypePattern = "monitoring.broadcast_storm",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "LAN Health: Broadcast Storm Cleared",
            IsEnabled = true,
            EventTypePattern = "monitoring.broadcast_storm_cleared",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "LAN Health: Unusual Link Utilization",
            IsEnabled = true,
            EventTypePattern = "monitoring.link_utilization_unusual",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "LAN Health: Link Utilization Normal",
            IsEnabled = true,
            EventTypePattern = "monitoring.link_utilization_normal",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },

        // --- LAN Speed Test (disabled - needs device SSH configured) ---
        new AlertRule
        {
            Name = "LAN Speed Test: Regression",
            IsEnabled = false,
            EventTypePattern = "speedtest.regression",
            Source = "speedtest",
            MinSeverity = AlertSeverity.Warning,
            ThresholdPercent = 25,
            CooldownSeconds = 3600 // 1 hour
        },

        // --- Client Speed Test (disabled - opt-in) ---
        // Client and browser tests run from whatever device and network the user is on, so a drop is
        // often the client's Wi-Fi or the moment, not the network: a high threshold keeps it to real falls.
        new AlertRule
        {
            Name = "Client Speed Test: Regression",
            IsEnabled = false,
            EventTypePattern = "speedtest.client_regression",
            Source = "speedtest",
            MinSeverity = AlertSeverity.Warning,
            ThresholdPercent = 50,
            CooldownSeconds = 3600 // 1 hour
        },

        // --- Schedule (enabled - monitors scheduled task failures) ---
        new AlertRule
        {
            Name = "Scheduled Task Failed",
            IsEnabled = true,
            EventTypePattern = "schedule.task_failed",
            Source = "schedule",
            MinSeverity = AlertSeverity.Error,
            CooldownSeconds = 3600 // 1 hour
        },

        // --- WAN Data Usage (disabled - needs data usage tracking configured) ---
        new AlertRule
        {
            Name = "WAN Data Usage: Warning",
            IsEnabled = false,
            EventTypePattern = "wan.data_usage_warning",
            Source = "wan",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 86400 // 24 hours
        },
        new AlertRule
        {
            Name = "WAN Data Usage: Cap Exceeded",
            IsEnabled = false,
            EventTypePattern = "wan.data_usage_exceeded",
            Source = "wan",
            MinSeverity = AlertSeverity.Error,
            CooldownSeconds = 86400 // 24 hours
        },

        // --- UniFi Console (enabled by default - a dead console connection silently blanks most features) ---
        new AlertRule
        {
            Name = "UniFi Console: Connection Failed",
            IsEnabled = true,
            EventTypePattern = "console.connection_failed",
            Source = "console",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes - the connection service fires once per outage
        },
        new AlertRule
        {
            Name = "UniFi Console: Connection Restored",
            IsEnabled = true,
            EventTypePattern = "console.connection_restored",
            Source = "console",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 60 // 1 minute - restores are paired with failure events
        },
        // Most of a site's devices not reporting at once: one alert for the console side.
        new AlertRule
        {
            Name = "UniFi Network Not Hearing From Devices",
            IsEnabled = true,
            EventTypePattern = "console.devices_unmanaged",
            Source = "console",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes - the evaluator fires once per episode
        },
        new AlertRule
        {
            Name = "UniFi Network Hearing From Devices Again",
            IsEnabled = true,
            EventTypePattern = "console.devices_managed",
            Source = "console",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 60 // 1 minute - paired with console.devices_unmanaged
        },

        // --- On-Site Agent (enabled by default - an offline agent takes its whole site dark) ---
        new AlertRule
        {
            Name = "On-Site Agent: Offline",
            IsEnabled = true,
            EventTypePattern = "agent.offline",
            Source = "agent",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes - the monitor fires once per outage
        },
        new AlertRule
        {
            Name = "On-Site Agent: Reconnected",
            IsEnabled = true,
            EventTypePattern = "agent.reconnected",
            Source = "agent",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 60 // 1 minute - reconnects are paired with offline events
        },
        new AlertRule
        {
            Name = "On-Site Agent: Connection Unstable",
            IsEnabled = true,
            EventTypePattern = "agent.unstable",
            Source = "agent",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes - the monitor fires at most once a day per agent
        },

        // --- Monitoring (enabled by default - users opted into monitoring by configuring it) ---
        new AlertRule
        {
            Name = "Monitoring: Target Offline",
            IsEnabled = true,
            EventTypePattern = "monitoring.target_offline",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 600 // 10 minutes - flapping suppression is in the evaluator
        },
        new AlertRule
        {
            Name = "Monitoring: Target Recovered",
            IsEnabled = true,
            EventTypePattern = "monitoring.target_recovered",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 60 // 1 minute - recoveries are paired with offline events
        },
        new AlertRule
        {
            Name = "Monitoring: Sustained Packet Loss",
            IsEnabled = true,
            EventTypePattern = "monitoring.target_sustained_loss",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            Name = "Monitoring: WAN Outage",
            IsEnabled = true,
            EventTypePattern = "monitoring.wan_outage",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 600 // 10 minutes - the WAN outage evaluator opens one alert per outage
        },
        new AlertRule
        {
            // Info on purpose: a partial outage on a non-primary WAN publishes at Info, and this
            // rule has to match it.
            Name = "Monitoring: WAN Partial Outage",
            IsEnabled = true,
            EventTypePattern = "monitoring.wan_outage_partial",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 600 // 10 minutes - the WAN outage evaluator opens one alert per outage
        },
        new AlertRule
        {
            Name = "Monitoring: WAN Recovered",
            IsEnabled = true,
            EventTypePattern = "monitoring.wan_recovered",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 60 // 1 minute - recoveries are paired with outage events
        },

        // --- SFP / PON threshold alerts (enabled - auto-managed for detected modules) ---
        new AlertRule
        {
            Name = "SFP: RX Power Low",
            IsEnabled = true,
            EventTypePattern = "monitoring.sfp_rx_power",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            Name = "SFP: TX Power High",
            IsEnabled = true,
            EventTypePattern = "monitoring.sfp_tx_power",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            Name = "SFP: Temperature High",
            IsEnabled = true,
            EventTypePattern = "monitoring.sfp_temperature",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },

        // --- AP Agent radio health (enabled - only fires where an AP Agent is deployed) ---
        new AlertRule
        {
            Name = "Wi-Fi: Radio Stopped Transmitting",
            IsEnabled = true,
            EventTypePattern = "monitoring.radio_wedged",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Error,
            CooldownSeconds = 1800 // 30 minutes - the evaluator fires once per episode
        },
        new AlertRule
        {
            Name = "Wi-Fi: 6 GHz TX Reset Counter Elevated",
            IsEnabled = true,
            EventTypePattern = "monitoring.radio_resets",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 21600 // 6 hours - this is a slow warning, not an incident
        },
        new AlertRule
        {
            Name = "Wi-Fi: Radio Thermal Throttling",
            IsEnabled = true,
            EventTypePattern = "monitoring.radio_thermal_throttle",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 3600 // 1 hour - the tracker fires once per episode; this covers a radio flapping at its threshold
        },

        new AlertRule
        {
            Name = "AP Agent: Deployment Failing",
            IsEnabled = true,
            EventTypePattern = "monitoring.ap_agent_deploy_failed",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0 // Fires once per access point until it recovers; a cooldown would hide a second failure
        },
        new AlertRule
        {
            Name = "AP Agent: Running Again",
            IsEnabled = true,
            EventTypePattern = "monitoring.ap_agent_recovered",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 60 // 1 minute - recoveries are paired with failures
        },

        // --- Device health checks (enabled - only fires where a check is configured) ---
        new AlertRule
        {
            Name = "Device: Health Check Failing",
            IsEnabled = true,
            EventTypePattern = "monitoring.health_check_failed",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 1800 // 30 minutes - the runner re-notifies on the same cadence
        },
        new AlertRule
        {
            Name = "Device: Health Check Action Taken",
            IsEnabled = true,
            EventTypePattern = "monitoring.health_check_action",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 60 // every action is worth telling
        },
        new AlertRule
        {
            Name = "Device: Health Check Recovered",
            IsEnabled = true,
            EventTypePattern = "monitoring.health_check_recovered",
            Source = "monitoring",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 300
        },
        new AlertRule
        {
            Name = "Device: Restart Failed",
            IsEnabled = true,
            EventTypePattern = "device.restart_failed",
            Source = "device",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0 // one alert per failed request
        },
        new AlertRule
        {
            Name = "Device: SNMP Counters Missing",
            IsEnabled = true,
            EventTypePattern = "device.snmp.*",
            // Warning and up only: a restart that worked is the Info event the next rule carries.
            Source = "device",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 3600 // a device gets at most one SNMP restart an hour
        },
        new AlertRule
        {
            Name = "Device: SNMP Restarted",
            IsEnabled = true,
            EventTypePattern = "device.snmp.restarted",
            Source = "device",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0 // one alert per restart, and a device gets at most one an hour
        },

        // --- Gateway health (enabled - always available when monitoring is active) ---
        new AlertRule
        {
            Name = "Gateway: High CPU",
            IsEnabled = true,
            EventTypePattern = "device.gateway_high_cpu",
            Source = "device",
            MinSeverity = AlertSeverity.Warning,
            ThresholdPercent = 70,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            Name = "Gateway: High Memory",
            IsEnabled = true,
            EventTypePattern = "device.gateway_high_memory",
            Source = "device",
            MinSeverity = AlertSeverity.Warning,
            ThresholdPercent = 95,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            // Threshold (Celsius) is configured per device type in Monitoring -> Device Stats.
            Name = "Device: Temperature High",
            IsEnabled = true,
            EventTypePattern = "device.high_temperature",
            Source = "device",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },

        // --- Cable modem (disabled until user configures a cable modem) ---
        new AlertRule
        {
            Name = "Cable Modem: Low SNR",
            IsEnabled = false,
            EventTypePattern = "cable_modem.ds_snr_low",
            Source = "cable_modem",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            Name = "Cable Modem: Uncorrectable Errors",
            IsEnabled = false,
            EventTypePattern = "cable_modem.uncorrectable_errors",
            Source = "cable_modem",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            Name = "Cable Modem: DS Power Out of Range",
            IsEnabled = false,
            EventTypePattern = "cable_modem.ds_power_out_of_range",
            Source = "cable_modem",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            Name = "Cable Modem: US Power High",
            IsEnabled = false,
            EventTypePattern = "cable_modem.us_power_high",
            Source = "cable_modem",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            Name = "Cable Modem: Channel Loss",
            IsEnabled = false,
            EventTypePattern = "cable_modem.channel_loss",
            Source = "cable_modem",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 3600 // 1 hour
        },
        // From the modem's own DOCSIS event log / reinit state (modems that report them).
        new AlertRule
        {
            Name = "Cable Modem: T3 Timeout",
            IsEnabled = false,
            EventTypePattern = "cable_modem.t3_timeout",
            Source = "cable_modem",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes: T3s arrive in bursts
        },
        new AlertRule
        {
            Name = "Cable Modem: T4 Timeout",
            IsEnabled = false,
            EventTypePattern = "cable_modem.t4_timeout",
            Source = "cable_modem",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            Name = "Cable Modem: Ranging Failure",
            IsEnabled = false,
            EventTypePattern = "cable_modem.ranging_failure",
            Source = "cable_modem",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            Name = "Cable Modem: Reinitialized",
            IsEnabled = false,
            EventTypePattern = "cable_modem.reinit",
            Source = "cable_modem",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },

        // --- External ONT (disabled until user configures an ONT) ---
        new AlertRule
        {
            Name = "ONT: RX Power Low",
            IsEnabled = false,
            EventTypePattern = "ont.rx_power_low",
            Source = "ont",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            Name = "ONT: PON Link Down",
            IsEnabled = false,
            EventTypePattern = "ont.pon_link_down",
            Source = "ont",
            MinSeverity = AlertSeverity.Error,
            CooldownSeconds = 600 // 10 minutes
        },
        new AlertRule
        {
            Name = "ONT: FEC Error Spike",
            IsEnabled = false,
            EventTypePattern = "ont.fec_errors",
            Source = "ont",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            // Uncorrected bit errors; always-on signal, and the primary error alert on a
            // link running with payload FEC disabled. Only ONTs whose provider reports BIP trip it.
            Name = "ONT: BIP Error Spike",
            IsEnabled = false,
            EventTypePattern = "ont.bip_errors",
            Source = "ont",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            // Uncorrectable framing-header errors; the live codeword-error signal when payload
            // FEC is disabled. Only augmented SFP-ONT polling reports HEC, so it stays inert otherwise.
            Name = "ONT: HEC Error Spike",
            IsEnabled = false,
            EventTypePattern = "ont.hec_errors",
            Source = "ont",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            // Only ONTs whose provider reports a temperature can trip this; the rest never fire it.
            Name = "ONT: Temperature High",
            IsEnabled = false,
            EventTypePattern = "ont.high_temperature",
            Source = "ont",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            // An ONT attached to an SFP module whose DDM still reads light while its own page
            // stops answering: the module's management side hung. Enabled once an ONT is attached.
            Name = "ONT: Management Unresponsive",
            IsEnabled = false,
            EventTypePattern = "ont.management_unresponsive",
            Source = "ont",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            // The ONT's uptime went backwards. Opt-in: only providers that report uptime trip it.
            Name = "ONT: Rebooted",
            IsEnabled = false,
            EventTypePattern = "ont.rebooted",
            Source = "ont",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            // Path loss against the budget of the ODN class the OLT names. Opt-in: only ONTs
            // whose OLT announces its launch power and class trip it.
            Name = "ONT: Path Loss Near Class Limit",
            IsEnabled = false,
            EventTypePattern = "ont.path_loss_high",
            Source = "ont",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 3600 // 1 hour
        },
        new AlertRule
        {
            // Path loss well above the level this ONT usually runs at. Opt-in, same reason.
            Name = "ONT: Path Loss Increase",
            IsEnabled = false,
            EventTypePattern = "ont.path_loss_rise",
            Source = "ont",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 3600 // 1 hour
        },
        new AlertRule
        {
            // The OLT turned downstream AES on. Only providers that report AES state trip it.
            Name = "ONT: AES Encryption Enabled",
            IsEnabled = false,
            EventTypePattern = "ont.encryption_enabled",
            Source = "ont",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            // Downstream AES turned off: PON traffic to this ONT is unencrypted.
            Name = "ONT: AES Encryption Disabled",
            IsEnabled = false,
            EventTypePattern = "ont.encryption_disabled",
            Source = "ont",
            MinSeverity = AlertSeverity.Error,
            CooldownSeconds = 0
        },

        // --- Cellular modem (disabled until user configures a cellular modem) ---
        new AlertRule
        {
            Name = "Cellular: Poor Signal",
            IsEnabled = false,
            EventTypePattern = "cellular.signal_poor",
            Source = "cellular",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 1800 // 30 minutes
        },
        new AlertRule
        {
            Name = "Cellular: Network Downgrade",
            IsEnabled = false,
            EventTypePattern = "cellular.network_downgrade",
            Source = "cellular",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 3600 // 1 hour
        },
        new AlertRule
        {
            Name = "Cellular: Roaming",
            IsEnabled = false,
            EventTypePattern = "cellular.roaming",
            Source = "cellular",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 3600 // 1 hour
        },

        // --- Starlink dish (disabled until user configures a dish) ---
        // Severity here does NOT follow the per-WAN outage table, which rates a backup's troubles
        // lower. Starlink is usually the backup, and a backup that nothing else monitors is
        // discovered broken at the moment it is needed - so its problems keep real severity.
        //
        // EVERY rule in this block carries NO cooldown, which is deliberate and load-bearing.
        // Two reasons:
        //
        //  1. It would silently drop the alert that replaces a superseded one. These types keep
        //     one open alert per (dish, condition) by having a re-publish supersede its own
        //     predecessor, and AlertProcessingService resolves the old row BEFORE rules are
        //     consulted. Cooldown keys are per (site, rule, device), so a replacement shares the
        //     key of the alert it just closed: an obstruction escalating Warning -> Critical
        //     inside the cooldown would resolve the Warning and then have the Critical suppressed,
        //     leaving a critically obstructed dish with no open alert at all. The WAN outage family
        //     is immune only because a total supersedes a PARTIAL - a different rule, a different
        //     key.
        //  2. It is redundant anyway. StarlinkAlertEvaluator publishes on state changes only, and
        //     is where the real throttling lives: sustain windows and hysteresis on the gated
        //     conditions, "new evidence only" on the dish's own codes, and edge-triggering on
        //     restriction. Nothing here can produce a stream to damp.
        new AlertRule
        {
            // The dish's own verdict on itself: its alert codes, a self-test that started failing,
            // and being taken out of service. Warning, or Critical when it publishes as disabled.
            Name = "Starlink: Dish Fault",
            IsEnabled = false,
            EventTypePattern = "starlink.dish_alert",
            Source = "starlink",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0 // republishes only when a new code appears or it goes out of service
        },
        new AlertRule
        {
            Name = "Starlink: Obstructed",
            IsEnabled = false,
            EventTypePattern = "starlink.obstructed",
            Source = "starlink",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0 // 15 minute sustain to open, and at most one escalation per episode
        },
        new AlertRule
        {
            Name = "Starlink: Alignment Drift",
            IsEnabled = false,
            EventTypePattern = "starlink.alignment_drift",
            Source = "starlink",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0 // opens once per episode; it cannot raise again without recovering first
        },
        new AlertRule
        {
            Name = "Starlink: Ethernet Speed Degraded",
            IsEnabled = false,
            EventTypePattern = "starlink.eth_speed_degraded",
            Source = "starlink",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0 // 5 minute sustain to open, then once per episode
        },
        new AlertRule
        {
            Name = "Starlink: Repeated Outages",
            IsEnabled = false,
            EventTypePattern = "starlink.outage_burst",
            Source = "starlink",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0 // opens once when the rolling day crosses the bar, closes when it drops back
        },
        new AlertRule
        {
            // Info on purpose: crossing into a rate limit is a change worth a quiet note, not a
            // fault, and this rule has to match the Info the evaluator publishes.
            Name = "Starlink: Service Rate Limited",
            IsEnabled = false,
            EventTypePattern = "starlink.service_restricted",
            Source = "starlink",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0 // edge-triggered; a permanently restricted dish never publishes at all
        },
        new AlertRule
        {
            // Unlike every other recovery rule, this one type closes SIX different conditions and
            // they all share the dish's device id - so a cooldown here would swallow the second
            // condition's recovery whenever two clear together.
            Name = "Starlink: Recovered",
            IsEnabled = false,
            EventTypePattern = "starlink.recovered",
            Source = "starlink",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },

        // --- Firmware Rollout ---
        // Every one of these is published on a transition the executor makes at most once per
        // device or per rollout, so none of them needs a cooldown to keep the volume down. The
        // quiet ones (upcoming, started, completed) are enabled because a rollout running
        // unattended overnight is exactly the thing people want told about.
        new AlertRule
        {
            Name = "Firmware Rollout: Upcoming",
            IsEnabled = true,
            EventTypePattern = "rollout.upcoming",
            Source = "rollout",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Firmware Rollout: Starting Soon",
            IsEnabled = true,
            EventTypePattern = "rollout.starting_soon",
            Source = "rollout",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Firmware Rollout: Started",
            IsEnabled = true,
            EventTypePattern = "rollout.started",
            Source = "rollout",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Firmware Rollout: Nothing Left To Do",
            IsEnabled = true,
            EventTypePattern = "rollout.nothing_left",
            Source = "rollout",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Firmware Rollout: Wave Awaiting Approval",
            IsEnabled = true,
            EventTypePattern = "rollout.wave_awaiting_approval",
            Source = "rollout",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Firmware Rollout: Paused for Config Review",
            IsEnabled = true,
            EventTypePattern = "rollout.config_held",
            Source = "rollout",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Firmware Rollout: Device Stuck Offline",
            IsEnabled = true,
            EventTypePattern = "rollout.device_stuck_offline",
            Source = "rollout",
            MinSeverity = AlertSeverity.Critical,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Firmware Rollout: Model Dropped",
            IsEnabled = true,
            EventTypePattern = "rollout.sku_aborted",
            Source = "rollout",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            // The rollout carries on past this one - the device upgrades are unaffected - so it is
            // a Warning about the console, not a failure of the run.
            Name = "Firmware Rollout: Network Application Update Stuck",
            IsEnabled = true,
            EventTypePattern = "rollout.network_app_update_stuck",
            Source = "rollout",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            // The console refused the channel the plan needs and offers another channel's build,
            // so the UniFi OS step declined rather than install a build nobody chose.
            Name = "Firmware Rollout: UniFi OS Update Refused",
            IsEnabled = true,
            EventTypePattern = "rollout.unifi_os_update_refused",
            Source = "rollout",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            // Same refusal for the UniFi Network application: the console stayed on its own channel
            // and offers that channel's build, which the plan did not choose.
            Name = "Firmware Rollout: Network Application Update Refused",
            IsEnabled = true,
            EventTypePattern = "rollout.network_app_update_refused",
            Source = "rollout",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Firmware Rollout: Heavier After Upgrade",
            IsEnabled = true,
            EventTypePattern = "rollout.resource_regression",
            Source = "rollout",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Firmware Rollout: Link Problems After Upgrade",
            IsEnabled = true,
            EventTypePattern = "rollout.link_regression",
            Source = "rollout",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Firmware Rollout: Lighter After Upgrade",
            IsEnabled = false,
            EventTypePattern = "rollout.resource_improvement",
            Source = "rollout",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Firmware Rollout: Complete",
            IsEnabled = true,
            EventTypePattern = "rollout.completed",
            Source = "rollout",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Firmware Rollout: Report Ready",
            IsEnabled = true,
            EventTypePattern = "rollout.report_ready",
            Source = "rollout",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Firmware Rollout: Postponed",
            IsEnabled = true,
            EventTypePattern = "rollout.postponed_health",
            Source = "rollout",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Firmware Rollout: Rolled Back",
            IsEnabled = true,
            EventTypePattern = "rollout.rollback_executed",
            Source = "rollout",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            // A rollout that cannot see the site stops counting time against its devices, so this
            // is the only thing that says a run is stalled rather than quietly waiting.
            Name = "Firmware Rollout: Site Not Visible",
            IsEnabled = true,
            EventTypePattern = "rollout.visibility_lost",
            Source = "rollout",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Firmware Rollout: Site Visible Again",
            IsEnabled = true,
            EventTypePattern = "rollout.visibility_restored",
            Source = "rollout",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },

        // --- Change Control. Severity on the event carries the class or the audit rule's severity. ---
        new AlertRule
        {
            Name = "Change Control: Security Regression",
            IsEnabled = true,
            EventTypePattern = "change.security_regression",
            Source = "change_control",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Change Control: Management Path Change, Devices Offline",
            IsEnabled = true,
            EventTypePattern = "change.management_path",
            Source = "change_control",
            MinSeverity = AlertSeverity.Critical,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Change Control: Unattributed Change, With Impact",
            IsEnabled = true,
            EventTypePattern = "change.unattributed",
            Source = "change_control",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            // Fires only on a site with a Baseline, so it is on by default without noise elsewhere.
            Name = "Change Control: Drift With a Security Regression",
            IsEnabled = true,
            EventTypePattern = "change.drift_regression",
            Source = "change_control",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 86400
        },
        new AlertRule
        {
            Name = "Change Control: Every Change",
            IsEnabled = false,
            EventTypePattern = "change.any",
            Source = "change_control",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Change Control: Daily Digest",
            IsEnabled = false,
            EventTypePattern = "change.digest",
            Source = "change_control",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Change Control: Network App Upgrade Summary",
            IsEnabled = true,
            EventTypePattern = "change.network_app_upgrade",
            Source = "change_control",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Change Control: Plan Awaiting Approval",
            IsEnabled = true,
            EventTypePattern = "change.plan_awaiting_approval",
            Source = "change_control",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Change Control: Plan Approved",
            IsEnabled = true,
            EventTypePattern = "change.plan_approved",
            Source = "change_control",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Change Control: Plan Applied",
            IsEnabled = true,
            EventTypePattern = "change.plan_applied",
            Source = "change_control",
            MinSeverity = AlertSeverity.Info,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Change Control: Plan Reverted",
            IsEnabled = true,
            EventTypePattern = "change.plan_reverted",
            Source = "change_control",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Change Control: Plan Failed",
            IsEnabled = true,
            EventTypePattern = "change.plan_failed",
            Source = "change_control",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Change Control: Console Settings Changed",
            IsEnabled = true,
            EventTypePattern = "change.console_settings",
            Source = "change_control",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0
        },
        new AlertRule
        {
            Name = "Change Control: Site Health Fell After a Change",
            IsEnabled = true,
            EventTypePattern = "change.health_regression",
            Source = "change_control",
            MinSeverity = AlertSeverity.Warning,
            CooldownSeconds = 0
        }
    ];
}
