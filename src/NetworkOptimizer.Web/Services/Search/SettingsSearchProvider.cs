using Microsoft.AspNetCore.Authorization;
using NetworkOptimizer.Web.Services.Authorization;

namespace NetworkOptimizer.Web.Services.Search;

/// <summary>
/// Indexes the cards on the Settings page. Every entry's <see cref="AppSearchEntry.Anchor"/> is an
/// element id that already exists for the /settings#anchor deep links, so a hit reuses the same
/// scroll-and-highlight jump those links get rather than inventing a second way to arrive.
///
/// Keywords are the words a user would type for something that is INSIDE a card rather than in its
/// title - field labels, provider names, the vocabulary the card's own help text uses. They are the
/// difference between a search box that finds "Cable Modem Monitoring" and one that finds it when
/// you type "docsis". Keep them true to what the card actually holds; a keyword that leads
/// somewhere the setting is not is worse than no keyword at all.
/// </summary>
public sealed class SettingsSearchProvider : IAppSearchProvider
{
    private const string SettingsArea = "Settings";

    private readonly SiteContextService _siteContext;
    private readonly ISiteManagementService _siteManagement;
    private readonly IAuthorizationService _authorization;

    public SettingsSearchProvider(
        SiteContextService siteContext,
        ISiteManagementService siteManagement,
        IAuthorizationService authorization)
    {
        _siteContext = siteContext;
        _siteManagement = siteManagement;
        _authorization = authorization;
    }

    /// <inheritdoc />
    public string Area => SettingsArea;

    /// <inheritdoc />
    public async Task<IReadOnlyList<AppSearchEntry>> GetEntriesAsync(
        AppSearchContext context, CancellationToken cancellationToken = default)
    {
        var isAdmin = context.User is not null
            && (await _authorization.AuthorizeAsync(context.User, Policies.RequireAdmin)).Succeeded;
        var isDefaultSite = _siteContext.IsDefault;

        // Checked here because the read below is the only I/O in this provider and neither it nor
        // the policy check above takes a token of its own.
        cancellationToken.ThrowIfCancellationRequested();
        var multiSiteEnabled = await _siteManagement.IsMultiSiteEnabledAsync();

        var entries = Index.Where(i => CanReach(i.Reach, isAdmin, isDefaultSite, multiSiteEnabled))
            .Select(i => i.Entry)
            .ToList();

        entries.AddRange(await MainSiteEntriesAsync(context, isAdmin, isDefaultSite));
        return entries;
    }

    /// <summary>
    /// Settings that only exist on the main site, offered while standing on another one. Someone
    /// searching for SSO or the Audit Log from a managed site is not wrong about where it lives,
    /// only about where they are - so answer, and say which site the answer is on.
    ///
    /// Gated on access to the MAIN site, not to this one. Being Site Admin here says nothing about
    /// there, and following one of these switches the session's whole site context.
    /// </summary>
    private async Task<IReadOnlyList<AppSearchEntry>> MainSiteEntriesAsync(
        AppSearchContext context, bool isAdmin, bool isDefaultSite)
    {
        if (isDefaultSite || context.User is null)
            return [];

        // Instance-wide cards need global Admin, which does not depend on the site in context.
        // The main-site-only ones have no admin gate, so they need Site Admin on the main site -
        // which a managed site's own admin does not get for free.
        var mainSlug = SiteManagementService.DefaultSiteSlug;
        var canAdminMain = isAdmin
            || (await _authorization.AuthorizeAsync(context.User, mainSlug, Policies.SiteAdmin)).Succeeded;

        var reachable = Index.Where(i =>
            (i.Reach == Reach.InstanceWide && isAdmin) ||
            (i.Reach == Reach.DefaultSite && canAdminMain));

        return reachable
            .Select(i => i.Entry.OnSite(mainSlug, "Main Site"))
            .ToList();
    }

    /// <summary>
    /// What a caller has to be for the card to be on their page. These mirror the conditions the
    /// Settings markup uses to draw each tab and card - a result that lands on a card the caller's
    /// Settings page never rendered is worse than no result.
    /// </summary>
    private enum Reach
    {
        /// <summary>Every site, every role that can open Settings at all.</summary>
        Anyone,

        /// <summary>Main site only: the card configures something shared by the whole install.</summary>
        DefaultSite,

        /// <summary>Main site and a global Admin - the Application and Audit Log tabs, and the
        /// instance-wide half of Identity.</summary>
        InstanceWide,

        /// <summary>The Multi-Site / Agents tab, offered to an Admin always and to anyone once it is on.</summary>
        MultiSite,

        /// <summary>Inside the Multi-Site / Agents tab, and only rendered once multi-site is on.</summary>
        MultiSiteEnabledAdmin,
    }

    private static bool CanReach(Reach reach, bool isAdmin, bool isDefaultSite, bool multiSiteEnabled) => reach switch
    {
        Reach.Anyone => true,
        Reach.DefaultSite => isDefaultSite,
        Reach.InstanceWide => isAdmin && isDefaultSite,
        Reach.MultiSite => isAdmin || multiSiteEnabled,
        Reach.MultiSiteEnabledAdmin => isAdmin && multiSiteEnabled,
        _ => false,
    };

    private readonly record struct Indexed(AppSearchEntry Entry, Reach Reach);

    /// <summary>Every entry, before any visibility filtering. Exposed so tests can hold the index to
    /// the markup: an anchor that no longer exists is a result that goes nowhere.</summary>
    internal static IEnumerable<AppSearchEntry> AllEntries => Index.Select(i => i.Entry);

    /// <param name="anchor">
    /// The card's element id, or null when the tab itself is the destination and there is nothing
    /// to single out inside it - the Audit Log tab holds one panel and nothing else.
    /// </param>
    /// <param name="query">
    /// Extra query state the target needs beyond its tab, for a card that already knows how to
    /// present itself when asked. The Roles Reference expands and rings itself off roles=1, which
    /// is a better arrival than scrolling to it collapsed.
    /// </param>
    private static Indexed Entry(
        string tab, string section, string? anchor, string title,
        string[] aliases, string[] keywords, Reach reach = Reach.Anyone, string? query = null) =>
        new(new AppSearchEntry
        {
            Title = title,
            Area = SettingsArea,
            Section = section,
            Route = query is null ? $"/settings?tab={tab}" : $"/settings?tab={tab}&{query}",
            Anchor = anchor,
            Key = tab,
            Aliases = aliases,
            Keywords = keywords,
        }, reach);

    private static readonly Indexed[] Index =
    [
        Entry("connection", "Connection", "console-connection",
            "UniFi Console (Controller) Connection",
            ["UniFi Console Connection", "UniFi Controller", "console login"],
            ["console url", "authentication method", "local account", "network api key", "username",
             "password", "list sites", "remember credentials", "ignore ssl certificate errors",
             "self-signed certificate", "test connection", "disconnect", "udm", "ucg", "udr", "cloud key",
             "unifi os", "network server", "integrations", "super admin", "local access only",
             "router"]),

        Entry("connection", "Connection", "gateway-ssh",
            "Gateway SSH (Optional)",
            ["Gateway SSH", "router"],
            ["unifi gateway", "unifi os device", "gateway host", "ip address", "ssh port",
             "username", "password", "private key path",
             "enable gateway ssh access", "test ssh connection", "iperf3 status", "start iperf3 server",
             "root", "control plane", "console ssh", "adaptive sqm", "gateway wan speed test", "uxg"]),

        Entry("connection", "Connection", "device-ssh",
            "Device SSH (Optional)",
            ["Device SSH", "UniFi device SSH"],
            ["access points", "switches", "shared credentials", "device ssh authentication",
             "port", "username", "password", "private key path", "lan speed test", "iperf3",
             "custom speed test devices", "device updates and settings"]),

        Entry("connection", "Connection", "ssh-key",
            "Managed SSH Key (Optional)",
            ["Managed SSH Key", "SSH key"],
            ["generate ssh key", "ed25519", "upload an existing key", "private key", "passphrase",
             "public key", "authorized_keys", "install on gateway", "remove from gateway",
             "speed test devices", "key instead of a password"]),

        Entry("connection", "Connection", "tailscale",
            "Tailscale (Optional)",
            ["Tailscale", "Headscale", "tailnet"],
            ["tailscale api", "control server", "oauth client", "oauth credential", "trust credentials", "client id",
             "client secret", "devices:core:read", "headscale url", "api key", "derp", "relay", "direct connection",
             "exit node", "subnet router", "routed traffic", "magicdns", "device names", "vpn client names"]),

        Entry("monitoring", "Monitoring", "monitoring",
            "Monitoring",
            ["SNMP", "InfluxDB"],
            ["snmp status", "snmp credentials", "per-port counters", "device health", "3d lan map",
             "influxdb url", "api token", "organization", "primary bucket", "long-term bucket",
             "time-series storage", "setup helper", "buckets", "poll failures"]),

        Entry("monitoring", "Monitoring", "sqm-monitor",
            "Adaptive SQM Monitor (Optional)",
            ["Adaptive SQM Monitor", "SQM monitor"],
            ["sqm rates", "gateway", "port", "8088", "dashboard", "adaptive sqm page"]),

        Entry("monitoring", "Monitoring", "cellular-modem",
            "Cellular Modem (5G/LTE)",
            ["Cellular Modem", "Cellular Stats"],
            ["5g", "lte", "signal strength", "cell info", "u5g-max", "u5g backup", "udr-5g-max",
             "ubiquiti modem", "netgear nighthawk hotspot", "gl-inet", "quectel", "qmicli",
             "inseego", "fx4100", "zyxel", "nr7302", "nr7101", "nr5103",
             "mikrotik", "routeros", "chateau", "lte interface",
             "qmi device path", "usb bus path", "ssh credentials", "scan for modems",
             "auto-discovered modems", "polling interval", "show the cellular stats tab"]),

        Entry("monitoring", "Monitoring", "cable-modem",
            "Cable Modem Monitoring",
            ["Cable Modem", "CM Stats"],
            ["docsis", "snr", "error rates", "signal quality", "provider", "host", "status page path",
             "polling interval", "show the cm stats tab", "arris surfboard", "hnap", "motorola",
             "netgear nighthawk cm", "technicolor cga", "vodafone station", "xfinity gateway", "cox",
             "comcast business", "cga4332", "xb7", "xb8", "xb10", "cgm4331", "cgm4981", "rogers", "unifi cable internet", "uci",
             "sagemcom", "f3896", "cogeco"]),

        Entry("monitoring", "Monitoring", "ont-monitoring",
            "ONT Device Monitoring",
            ["ONT Monitoring", "ONT Stats"],
            ["fiber optic terminal", "signal levels", "optical", "temperature", "link state",
             "attach to sfp module", "private key path", "polling interval", "pon", "gpon",
             "show the ont stats tab", "at&t gateway", "at&t bgw720", "realtek ont stick", "8311 community firmware",
             "quantum fiber q1000k", "telekom glasfaser-modem", "nokia xs-010x-q", "zyxel gpon-sfp",
             "network optimizer custom", "generic http ont"]),

        Entry("monitoring", "Monitoring", "starlink",
            "Starlink Monitoring",
            ["Starlink", "Starlink Stats"],
            ["dish", "grpc", "power draw", "obstruction", "outages", "alignment", "terminal",
             "polling interval", "show the starlink stats tab"]),

        Entry("monitoring", "Monitoring", "live-traffic",
            "Live Traffic",
            ["Live Traffic Settings", "Live DNS", "Flow Capture"],
            ["live traffic", "turn off live traffic", "disable live traffic", "opt out", "privacy",
             "flows", "dns lookups", "conntrack", "per-flow", "what is stored", "gateway cpu"]),

        Entry("monitoring", "Monitoring", "client-performance",
            "Client Performance",
            ["Default View", "All Clients"],
            ["default view", "all clients", "this device", "client list", "default page", "start page"]),

        Entry("monitoring", "Monitoring", "custom-apps",
            "Custom Apps",
            ["Custom App Definitions", "Custom DPI", "DPI Definitions", "Custom Ports", "Port Naming", "Name This App"],
            ["custom app", "app definitions", "custom definitions", "custom app defs", "dpi defs", "user-defined dpi", "dpi rules", "dpi signatures",
             "application identification", "app identification", "traffic identification", "unknown app",
             "unrecognized traffic", "unidentified traffic", "unnamed port", "name a port", "port names", "port labels",
             "custom port", "custom service", "service names", "label traffic", "rename app", "app names",
             "tcp", "udp", "port range", "source port", "destination port", "either end",
             "live traffic", "live traffic apps", "flows", "where it goes", "domain suffix", "cidr"]),

        Entry("aptelemetry", "AP Telemetry", "ap-telemetry",
            "AP Telemetry",
            ["AP Agent", "access point agent", "WiFi", "Wi-Fi"],
            ["wi-fi telemetry", "deploy", "redeploy", "repair", "capability report", "per-client signal",
             "per-client retries", "tcp stalls", "roam events", "roam timing", "radio airtime",
             "radio health", "wedged radio", "channel recommendations",
             "hostapd", "wlanconfig", "armv7l", "aarch64", "UX7", "UDR7", "update agent", "upgrade agent",
             "access points", "device ssh"]),

        Entry("speedtests", "Speed Tests", "speed-test-settings",
            "LAN Speed Test Settings",
            ["LAN Speed Test", "LAN test", "iperf3 settings"],
            ["iperf3", "lan speed test", "lan test", "lan speed", "local speed test",
             "parallel streams by device type", "gateway", "unifi devices", "other devices",
             "test duration", "tcp streams", "throughput"]),

        Entry("speedtests", "Speed Tests", "external-speedtest-settings",
            "External Speed Test Servers",
            ["WAN speed test servers", "OpenSpeedTest servers"],
            ["openspeedtest", "vps", "remote server", "client wan test", "server name",
             "server id", "hostname", "port", "scheme", "https", "deploy commands", "set default",
             "results reported back"]),

        Entry("security", "Security & Alerts", "security-audit",
            "Security Audit",
            ["audit settings"],
            ["device placement", "allow device", "allow devices", "exclude device", "exclude devices",
             "vlan", "main network", "home network", "corporate vlan", "apple tv", "homepod",
             "roku", "fire tv", "chromecast", "smart tv", "media players", "printers",
             "cloud camera vendors", "security system vendors", "cloud cameras", "alarm panel",
             "unused port grace period", "named port grace period", "dnat dns coverage", "port 53 blocking",
             "excluded vlans", "trusted dns redirect targets", "third-party dns management",
             "pdf", "top threat sources rows", "rows per filter category", "report rows",
             "pi-hole", "adguard home", "technitium"]),

        Entry("security", "Security & Alerts", "alert-channels",
            "Alert Channels",
            ["Notification Channels", "Site-Specific Alert Channels"],
            ["email", "smtp host", "smtp port", "from address", "to addresses", "webhook url",
             "slack", "discord", "microsoft teams", "ntfy", "topic", "access token",
             "hmac signature", "minimum severity", "digest frequency", "day of week", "alert engine",
             "global channels", "inherited channels"]),

        Entry("security", "Security & Alerts", "threat-intelligence",
            "Threat Intelligence",
            ["IPS", "IDS"],
            ["threat event collection", "ips", "ids", "attack patterns", "unifi api",
             "background collection interval", "data retention"]),

        // Instance-wide security cards. The tab is on every site, but these two are only rendered on the
        // main site because the databases and credentials behind them are shared by the whole install.
        Entry("security", "Security & Alerts", "maxmind",
            "MaxMind GeoIP",
            ["GeoIP", "GeoLite2"],
            ["maxmind account id", "maxmind license key", "geolite2 database", "country", "city",
             "asn", "geographic analysis", "download now", "auto-download"], Reach.DefaultSite),

        Entry("security", "Security & Alerts", "crowdsec",
            "CrowdSec CTI",
            ["CrowdSec"],
            ["cti api key", "daily quota", "reputation database", "enrichment", "community threat intelligence",
             "source ip lookup", "usage today"], Reach.DefaultSite),

        Entry("security", "Security & Alerts", "waf",
            "Web Application Firewall",
            ["WAF", "Coraza", "OWASP CRS"],
            ["netopt-waf", "networkoptimizer-proxy", "waf url", "api token", "web attacks", "sql injection",
             "test connection", "on-site agent", "per site"]),

        Entry("security", "Security & Alerts", "wan-flood-protection",
            "WAN Flood Protection",
            ["DDoS", "flood protection", "UDP flood", "SYN flood", "rate limit", "dos protection"],
            ["detection only", "protecting", "per source", "new connections", "burst",
             "connection table", "conntrack", "drop", "smart queues", "never limit or drop", "on-site agent"]),

        // Per site: every site has its own gateway and may have its own Cloudflare account.
        Entry("security", "Security & Alerts", "automatic-blocking",
            "Automatic Blocking",
            ["Blocklist", "ban list", "block list", "IP blocking"],
            ["dry run", "enforce", "turn on recommended", "waf events", "scan sweep", "brute force",
             "exploit campaign", "first block", "block limit", "maximum blocked sources",
             "share blocks with other sites", "gateway", "zone-based firewall", "network list", "address group",
             "block policy", "set up", "web application firewall", "cloudflare", "cloudflare edge blocking", "account id",
             "api token", "netopt_blocklist", "custom rule", "release", "public block lists",
             "spamhaus drop", "feodo tracker", "abuse.ch", "dshield", "blocklist.de",
             "threatfox", "auth key", "q-feeds", "api key", "cins army", "ipsum", "tor exit relays", "save token",
             "detection only", "outbound", "command servers", "c2", "cybersecure", "malicious host", "intrusion prevention", "use profile", "home", "self-hosting",
             "business", "lockdown", "on-site agent"]),

        Entry("security", "Security & Alerts", "trusted-sources",
            "Trusted Sources",
            ["Allowlist", "whitelist", "trusted IPs", "never block"],
            ["extra trusted addresses", "blocking exceptions", "site addresses", "wan ip", "ipv6 prefix", "port forward", "source limit",
             "network list", "address group", "net. opt. trusted sources", "trusted sources + cloudflare", "last seen", "stale address", "remove",
             "web application firewall", "waf allow list", "waf-trusted", "only your sites"]),

        Entry("application", "Application", "time-zone",
            "Date & Time",
            ["Time Zone", "timezone", "tz", "Date and Time"],
            ["your time zone", "default time zone", "site time zone", "time format", "date format", "12-hour",
             "24-hour", "am pm", "day first", "month first", "local time", "clock", "utc", "daylight saving",
             "dst", "timestamps", "dates and times"], Reach.InstanceWide),

        Entry("application", "Application", "admin-password",
            "Admin Password",
            ["app password", "application password", "passwords", "change password"],
            ["new password", "confirm password", "clear database password", "app_password",
             "environment variable", "auto-generated", "protect access", "login password",
             "sign-in password"], Reach.InstanceWide),

        Entry("application", "Application", "licensing",
            "Licensing",
            ["license"],
            ["license key", "enter key", "site key", "activate", "licensed site slots", "free slots", "free tier",
             "allowance", "term expires", "pricing", "pay", "paid", "subscription", "billing", "manage billing",
             "invoice", "renew", "grace", "perpetual", "site coverage", "personal use", "non-commercial",
             "commercial", "business", "buy", "purchase", "seat", "trial", "msp"], Reach.InstanceWide),

        Entry("application", "Application", "application-settings",
            "Application Settings",
            [],
            ["pre-release update notifications", "beta", "preview build", "update banner",
             "stable updates"], Reach.InstanceWide),

        Entry("application", "Application", "guided-tours",
            "Guided Tours",
            ["What's new", "tour"],
            ["walkthrough", "replay", "start tour", "don't offer tours automatically",
             "release walkthrough"], Reach.InstanceWide),

        Entry("application", "Application", "ui-display",
            "UI / Display Settings",
            ["display settings"],
            ["kiosk mode", "side menu", "hamburger", "full width", "mini display", "per device",
             "collapse menu"], Reach.InstanceWide),

        Entry("application", "Application", "map",
            "Satellite Imagery",
            ["Mapbox", "map"],
            ["mapbox public token", "esri world imagery", "satellite layer", "speed test map",
             "signal map", "wi-fi map", "wifi map", "commercial use", "non-commercial"], Reach.InstanceWide),

        Entry("application", "Application", "data-management",
            "Data Management",
            ["backup", "restore", "export", "import", "Scheduled Backup"],
            ["back up", "recovery", "disaster recovery", "full export", "settings only", "encrypted backup", ".nopt", "restore settings",
             "automatic backup", "backup schedule", "daily backup", "weekly backup", "offsite backup", "remote backup",
             "back up now", "backup destination", "backup retention", "keep last", "folder path", "network share", "nfs", "smb",
             "unc path", "sftp", "sftp host key", "s3", "s3-compatible", "amazon s3", "bucket", "minio", "backblaze b2", "wasabi",
             "cloudflare r2", "access key id", "secret access key",
             "credential key", "include the credential key", "download credential key", "restore without key", "key id",
             "apply import", "clear cache", "audit history", "acknowledged issues", "dismissed issues", "speed test results",
             "reset all settings", "reset to defaults"], Reach.InstanceWide),

        Entry("identity", "Identity", "identity-access",
            "Access",
            ["site access", "permissions"],
            ["rbac", "authorization", "authz", "access control", "role-based access control",
             "who can do what", "site role", "grant",
             "membership", "who can reach which site", "site admin", "site operator", "site viewer",
             "everyone reaches every site", "restrict sites to members"]),

        // roles=1 rather than the anchor: it is the route the Site role tooltips already use, and it
        // opens the panel on the way in. The card is collapsed by default, so arriving by anchor
        // would ring a closed header.
        Entry("identity", "Identity", "identity-roles",
            "Roles Reference",
            ["roles"],
            ["role", "rbac", "authorization", "role-based access control", "admin", "operator",
             "viewer", "site admin", "site operator", "site viewer", "what each role can do",
             "global role"], query: "roles=1"),

        // Users and Sign-In only render in the instance-wide Identity view, which is the main site's
        // global Admin. A site-scoped Identity tab shows Access and the roles reference and nothing else.
        Entry("identity", "Identity", "identity-users",
            "Users",
            ["accounts", "account", "user", "user management"],
            ["add a user", "create user", "username", "display name", "role", "reset password",
             "change password", "passwords", "disable account", "delete user", "link identity",
             "subject at the provider"], Reach.InstanceWide),

        Entry("identity", "Identity", "identity-sign-in",
            "Sign-In",
            ["SSO", "single sign-on", "sign in", "signin", "login", "log in",
             "auth", "authentication", "MFA", "two-factor"],
            ["identity provider", "federation", "federated", "oidc", "openid connect",
             "saml", "unifi identity", "multi-factor authentication", "2fa", "authenticator app",
             "passkey", "authority", "client id", "client secret", "scopes", "claim mapping",
             "login button label", "create on first sign-in", "local sign-in", "provisioning", "new users",
             "service provider entity id", "entity id", "subject claim", "username claim", "email claim",
             "assertion consumer service", "acs", "idp metadata url", "groups claim"], Reach.InstanceWide),

        // No anchor: the tab holds the log and nothing else, so selecting the tab has already
        // arrived. Scrolling to a panel that fills the tab, and ringing it, is noise.
        Entry("auditlog", "Audit Log", null,
            "Audit Log",
            ["activity log", "who did what"],
            ["audit events", "actor", "action", "target", "category", "outcome", "success",
             "denied", "failure", "export csv", "export json", "filter", "site id"], Reach.InstanceWide),

        // Every On-Site Agent is set up here, a single site's included, so the agent's names are
        // aliases: other cards list "on-site agent" as a keyword and would otherwise tie and win.
        Entry("multisite", "Multi-Site / Agents", "multi-site",
            "Multi-Site Management",
            ["Sites", "site management", "agents", "On-Site Agent", "On-Gateway Agent", "Gateway Agent"],
            ["enable multi-site management", "enable multi-site / agent management", "enable agent management", "add agent", "new token", "enrollment token",
             "set up agent", "update agent", "upgrade agent", "switch to site", "rename site", "site users",
             "site configuration", "unifi console through the agent tunnel", "ssh via agent",
             "lan speed test server", "client speed test target override", "agent collects for this site",
             "multi-wan vantage", "disable multi-site management", "disable multi-site / agent management", "on-site agent", "disable site", "remove site",
             "delete site", "onsite agent", "on gateway agent", "agent on the gateway", "install agent", "agent install",
             "install command", "enroll agent", "agent token", "run it for me", "linux agent", "docker agent", "mac agent",
             "macos agent", "agent status", "agent offline", "agent online", "agent version", "multi-wan", "multi wan",
             "dual wan", "second wan", "wan vantage", "remote site"], Reach.MultiSite),

        Entry("multisite", "Multi-Site / Agents", "trusted-sources-matrix",
            "Trusted Sources",
            ["trusted sites", "site allowlist"],
            ["which sites trust", "site wan addresses", "port forward", "network list", "address group"], Reach.MultiSite),

        Entry("multisite", "Multi-Site / Agents", "site-agent-setup",
            "Add a site",
            ["new site", "site setup wizard", "add site"],
            ["create site", "connect unifi console", "set up an agent", "create agent token",
             "no agent needed", "skip for now", "site id"], Reach.MultiSiteEnabledAdmin),
    ];
}
