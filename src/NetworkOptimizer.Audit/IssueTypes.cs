namespace NetworkOptimizer.Audit;

/// <summary>
/// Constants for all audit issue types. Use these instead of magic strings.
/// Using constants ensures typos become compile errors rather than silent failures.
/// </summary>
public static class IssueTypes
{
    // Firewall Rules
    public const string AllowExceptionPattern = "ALLOW_EXCEPTION_PATTERN";
    public const string AllowSubvertsDeny = "ALLOW_SUBVERTS_DENY";
    public const string DenyShadowsAllow = "DENY_SHADOWS_ALLOW";
    public const string PermissiveRule = "PERMISSIVE_RULE";
    public const string BroadRule = "BROAD_RULE";
    public const string OrphanedRule = "ORPHANED_RULE";
    public const string MissingIsolation = "MISSING_ISOLATION";
    public const string IsolationBypassed = "ISOLATION_BYPASSED";
    public const string FwAnyAny = "FW_ANY_ANY";
    public const string NetworkIsolationException = "NETWORK_ISOLATION_EXCEPTION";
    public const string InternetBlockBypassed = "INTERNET_BLOCK_BYPASSED";
    public const string GatewayManagementExposed = "GATEWAY_MGMT_EXPOSED";
    public const string GatewayWanManagementExposed = "GATEWAY_WAN_MGMT_EXPOSED";
    public const string MgmtMissingUnifiAccess = "MGMT_MISSING_UNIFI_ACCESS";
    public const string MgmtMissingFirmwareDownload = "MGMT_MISSING_FIRMWARE_DOWNLOAD";
    public const string MgmtMissingAfcAccess = "MGMT_MISSING_AFC_ACCESS";
    public const string MgmtMissingNtpAccess = "MGMT_MISSING_NTP_ACCESS";
    public const string MgmtMissing5gAccess = "MGMT_MISSING_5G_ACCESS";
    public const string ExternalZoneNotDetected = "EXTERNAL_ZONE_NOT_DETECTED";
    public const string VpnKillSwitchLeak = "VPN_KILL_SWITCH_LEAK";
    public const string RedundantRule = "REDUNDANT_RULE";
    public const string IncompleteBlock = "INCOMPLETE_BLOCK";
    public const string ModemManagementExposed = "MODEM_MGMT_EXPOSED";
    public const string RuleAddressNotFixed = "RULE_ADDRESS_NOT_FIXED";

    // VLAN Security
    public const string IotVlan = "IOT-VLAN-001";
    public const string WifiIotVlan = "WIFI-IOT-VLAN-001";
    public const string CameraVlan = "CAMERA-VLAN-001";
    public const string WifiCameraVlan = "WIFI-CAMERA-VLAN-001";
    public const string InfraNotOnMgmt = "INFRA_NOT_ON_MGMT";
    public const string NoMgmtNetwork = "NO_MGMT_NETWORK";
    public const string DnsLeakage = "DNS_LEAKAGE";
    public const string DnsSharedServers = "DNS_SHARED_SERVERS";
    public const string RoutingEnabled = "ROUTING_ENABLED";
    public const string MgmtNoFixedIps = "MGMT_NO_FIXED_IPS";
    public const string SecurityNetworkNotIsolated = "SECURITY_NETWORK_NOT_ISOLATED";
    public const string MgmtNetworkNotIsolated = "MGMT_NETWORK_NOT_ISOLATED";
    public const string IotNetworkNotIsolated = "IOT_NETWORK_NOT_ISOLATED";
    public const string MediaNetworkNotIsolated = "MEDIA_NOT_ISOLATED";
    public const string SecurityNetworkHasInternet = "SECURITY_NETWORK_HAS_INTERNET";
    public const string MgmtNetworkHasInternet = "MGMT_NETWORK_HAS_INTERNET";
    public const string WlanClientIsolationOff = "WLAN-CLIENT-ISOLATION-001";

    // Port Security
    public const string MacRestriction = "MAC-RESTRICT-001";
    public const string PortLock = "PORT-LOCK-001";
    public const string UnusedPort = "UNUSED-PORT-001";
    public const string PortIsolation = "PORT-ISOLATION-001";
    public const string AccessPortVlan = "ACCESS-VLAN-001";
    public const string VlanSubnetMismatch = "WIFI-VLAN-SUBNET-001";
    public const string WiredSubnetMismatch = "PORT-SUBNET-001";

    // Switch ACLs
    public const string SwitchAclCapabilityLimit = "SWITCH-ACL-CAPABILITY-001";
    public const string SwitchAclCoverageGap = "SWITCH-ACL-COVERAGE-001";
    public const string SwitchAclShadowed = "SWITCH-ACL-SHADOWED-001";

    // UPnP Security
    public const string UpnpEnabled = "UPNP_ENABLED";
    public const string UpnpNonHomeNetwork = "UPNP_NON_HOME_NETWORK";
    public const string UpnpPrivilegedPort = "UPNP_PRIVILEGED_PORT";
    public const string UpnpPortsExposed = "UPNP_PORTS_EXPOSED";

    // CyberSecure Intrusion Prevention: the ips setting, then the gateway's own Suricata state
    public const string IpsOff = "IPS_OFF";
    public const string IpsNotifyOnly = "IPS_NOTIFY_ONLY";
    public const string IpsNetworkExcluded = "IPS_NETWORK_EXCLUDED";
    public const string IpsNotRunning = "IPS_NOT_RUNNING";
    public const string IpsNetworkNotInspected = "IPS_NETWORK_NOT_INSPECTED";
    public const string IpsNotBlocking = "IPS_NOT_BLOCKING";
    public const string StaticPortForward = "STATIC_PORT_FORWARD";
    public const string StaticPrivilegedPort = "STATIC_PRIVILEGED_PORT";

    // WAN (Network 11.1+)
    public const string WanPassthroughVlan = "WAN_PASSTHROUGH_VLAN";

    // Port Automations (Network 11.1+)
    public const string PortAutomationTrustedNetwork = "PORT_AUTOMATION_TRUSTED_NETWORK";

    // Wi-Fi networks
    public const string GuestWifiNotEncrypted = "GUEST_WIFI_NOT_ENCRYPTED";

    // DNS Security
    public const string DnsNoDoh = "DNS_NO_DOH";
    public const string DnsDohAuto = "DNS_DOH_AUTO";
    public const string DnsNo53Block = "DNS_NO_53_BLOCK";
    public const string Dns53PartialCoverage = "DNS_53_PARTIAL_COVERAGE";
    public const string DnsNoDotBlock = "DNS_NO_DOT_BLOCK";
    public const string DnsNoDohBlock = "DNS_NO_DOH_BLOCK";
    public const string DnsDohListUnread = "DNS_DOH_LIST_UNREAD";
    public const string DnsNoDoqBlock = "DNS_NO_DOQ_BLOCK";
    public const string DnsIsp = "DNS_ISP";
    public const string DnsWanMismatch = "DNS_WAN_MISMATCH";
    public const string DnsWanOrder = "DNS_WAN_ORDER";
    public const string DnsWanNoStatic = "DNS_WAN_NO_STATIC";
    public const string DnsDeviceMisconfigured = "DNS_DEVICE_MISCONFIGURED";
    public const string DnsThirdPartyDetected = "DNS_THIRD_PARTY_DETECTED";
    public const string DnsUnknownConfig = "DNS_UNKNOWN_CONFIG";
    public const string DnsInconsistentConfig = "DNS_INCONSISTENT_CONFIG";

    // DNS DNAT Issues
    public const string DnsDnatPartialCoverage = "DNS_DNAT_PARTIAL_COVERAGE";
    public const string DnsDnatSingleIp = "DNS_DNAT_SINGLE_IP";
    public const string DnsDnatWrongDestination = "DNS_DNAT_WRONG_DESTINATION";
    public const string DnsDnatRestrictedDestination = "DNS_DNAT_RESTRICTED_DESTINATION";

    // DNS Zone-Specific Info Issues
    public const string DnsDmzNetworkInfo = "DNS_DMZ_NETWORK_INFO";
    public const string DnsGuestThirdPartyInfo = "DNS_GUEST_THIRD_PARTY_INFO";
    public const string DnsInfraNetworkInfo = "DNS_INFRA_NETWORK_INFO";

    // DNS Bypass Issues
    public const string DnsExternalBypass = "DNS_EXTERNAL_BYPASS";

    // Threat Intelligence
    public const string ThreatExposedPortForward = "THREAT_EXPOSED_PORT_FORWARD";

    // Console Access
    public const string UnusedApiKeys = "CONSOLE_UNUSED_API_KEYS";
    public const string UnusedLocalAdmins = "CONSOLE_UNUSED_LOCAL_ADMINS";

    // Gateway Firewall: what the gateway enforces against UniFi Network's configuration
    public const string GatewayWanNotExternal = "GW_FW_WAN_NOT_EXTERNAL";
    public const string GatewayNetworkZoneMismatch = "GW_FW_NETWORK_ZONE_MISMATCH";
    public const string GatewayPolicyNotEnforced = "GW_FW_POLICY_NOT_ENFORCED";
    public const string GatewayDisabledPolicyEnforced = "GW_FW_DISABLED_POLICY_ENFORCED";
    public const string GatewayZonePairUnwired = "GW_FW_ZONE_PAIR_UNWIRED";
    public const string GatewayWanZoneReference = "GW_FW_WAN_ZONE_REFERENCE";
    public const string GatewayBlocklistNotHooked = "GW_TI_BLOCKLIST_NOT_HOOKED";
    public const string GatewayBlocklistHookDuplicated = "GW_TI_BLOCKLIST_HOOK_DUPLICATED";
    public const string GatewayBlocklistChainDrift = "GW_TI_BLOCKLIST_CHAIN_DRIFT";
    public const string GatewayBlocklistSetEmpty = "GW_TI_BLOCKLIST_SET_EMPTY";
}
