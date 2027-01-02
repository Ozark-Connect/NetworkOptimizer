using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.Web.Services.Ssh;

namespace NetworkOptimizer.Web.Services;

public class PerfTweaksDeploymentService : IPerfTweaksDeploymentService
{
    private readonly ILogger<PerfTweaksDeploymentService> _logger;
    private readonly IGatewaySshService _gatewaySsh;
    private readonly NetworkOptimizer.Storage.Services.SiteDbContextFactory _siteDbFactory;
    private readonly SiteContextService _siteContext;
    private readonly ISqmDeploymentService _sqmDeployment;
    /// <summary>The viewer's clock and format, for times in the health rows; null in tests, which read UTC.</summary>
    private readonly IDisplayTimeZone? _displayTime;

    /// <summary>A health row's time on the viewer's clock and in their format; null without a viewer.</summary>
    private Func<DateTime, string>? FormatTime =>
        _displayTime is { } dt ? at => TimeFormatHelper.FormatLocalDateTime(at, dt.Zone, dt.Format) : null;

    internal const string OnBootDir = "/data/on_boot.d";
    private const string PerfTweaksDir = "/data/perf-tweaks";
    private const string SfpModuleDir = "/data/sfp-sgmiiplus";
    // Highest UniFi OS version the perf tweaks + SGMII+ module are verified against, one
    // ceiling per gateway line because the UXG and UCG lines receive UniFi OS 6 releases on
    // different schedules (6.0.5 shipped for the UXG-Fiber only; 6.0.7 for the UCG-Fiber).
    // 6.2.7 verified on the UCG-Fiber and UCG-Max images (static); 6.2.6, with the PostgreSQL 14 to 18
    // upgrade, was live-verified on a production UCG-Fiber (unifi-perf-tweaks docs/compat-6.2.7.md,
    // compat-6.2.6.md).
    private static readonly Version MaxSupportedFirmware = new(6, 2, 7);
    // 6.1.13 verified on the UXG-Fiber and UXG-Max images (static); 6.1.11 was live-verified on a
    // production UXG-Fiber (unifi-perf-tweaks docs/compat-6.1.13.md, compat-6.1.11.md).
    private static readonly Version MaxSupportedFirmwareUxg = new(6, 1, 13);
    // The UX7 has its own range, with a floor. Bench tested on UniFi OS 5.2.17, 5.2.18, and 6.2.7: each UX7 image's
    // own fan code, run against simulated sensors (unifi-perf-tweaks docs/fan-control-tuning.md). Never fold it
    // into the UCG ceiling: a UCG check says nothing about the UX7's fan code.
    private static readonly Version MinSupportedFirmwareUx7 = new(5, 2, 17);
    private static readonly Version MaxSupportedFirmwareUx7 = new(6, 2, 7);

    // A UX7 fan takes about 2 minutes to respond after its daemon restarts, which the boot script does. The extra
    // minute is deliberate: a stopped fan inside this time is a warning, never a failure.
    private const int Ux7FanStartSeconds = 180;
    internal const string FanStartingText = "Starting, up to 2 minutes";

    /// <summary>The verified firmware ceiling for a gateway: the UXG line gets UniFi OS releases on its own schedule.</summary>
    internal static Version MaxSupportedFirmwareFor(PerfTweaksGateway? gateway) => gateway switch
    {
        PerfTweaksGateway.UxgFiber or PerfTweaksGateway.UxgMax => MaxSupportedFirmwareUxg,
        PerfTweaksGateway.Ux7 => MaxSupportedFirmwareUx7,
        _ => MaxSupportedFirmware
    };

    /// <summary>The oldest verified firmware for a gateway, or null when its line has no floor.</summary>
    internal static Version? MinSupportedFirmwareFor(PerfTweaksGateway? gateway) =>
        gateway == PerfTweaksGateway.Ux7 ? MinSupportedFirmwareUx7 : null;

    /// <summary>
    /// The supported gateway a firmware image code names (the first field of /usr/lib/version, as in UCGF-6.1.11.bin),
    /// or null. Deliberately an exact list: these tweaks patch that firmware, so a code nobody verified reads as
    /// unsupported, never as a near match. Never the model label: ubnt-device-info model_short has no one format
    /// (UCGF, UXG-FIBER, "UXG Max"), and a board revision may carry its own label on the same firmware.
    /// </summary>
    internal static PerfTweaksGateway? GatewayForFirmwareImage(string? imageCode) => imageCode?.ToUpperInvariant() switch
    {
        "UCGF" => PerfTweaksGateway.UcgFiber,
        "UCGMAX" => PerfTweaksGateway.UcgMax,
        "UXGA6AA" => PerfTweaksGateway.UxgFiber,
        "UXGB" => PerfTweaksGateway.UxgMax,
        // The UX7 firmware file is named UDMA69B, but /usr/lib/version inside it starts with UXMAX.
        "UXMAX" => PerfTweaksGateway.Ux7,
        _ => null,
    };

    /// <summary>The image code in a /usr/lib/version line ("UXGB.ipq5322.v6.0.17..." reads UXGB), or null.</summary>
    internal static string? FirmwareImageCode(string? versionLine)
    {
        var code = versionLine?.Trim().Split('.', 2)[0].Trim();
        return string.IsNullOrEmpty(code) ? null : code;
    }

    internal static readonly Dictionary<string, string> BootScriptFiles = new()
    {
        ["fan-control"] = "15-fan-control-tuning.sh",
        ["mongodb-ssd"] = "06-mongodb-ssd-offload.sh",
        ["mongodb-backup"] = "07-mongodb-ssd-backup.sh",
        ["postgresql-ssd"] = "08-postgresql-ssd-offload.sh",
        ["postgresql-backup"] = "09-postgresql-ssd-backup.sh",
        ["journald-volatile"] = "10-journald-volatile.sh",
        ["sfp-sgmiiplus-port6"] = "19-sfp-sgmiiplus-eth5.sh",
        ["sfp-sgmiiplus"] = "20-sfp-sgmiiplus.sh"
    };

    // Deliberate: this fan script update changes only the UX7, so other gateways keep the deployed one with no prompt.
    // Both hashes are matched, never the old one alone: the next script version has to prompt every gateway again.
    private const string FanScriptBeforeUx7 = "4c0476b4f9e3e854e96dfd395765af83";
    private const string FanScriptWithUx7 = "eca4f6762523fc05a2108cc153890696";

    private static bool IsFanUpdateOnlyForUx7(string deployedHash, string expectedHash, PerfTweaksGateway? gateway) =>
        gateway != PerfTweaksGateway.Ux7 && deployedHash == FanScriptBeforeUx7 && expectedHash == FanScriptWithUx7;

    /// <summary>One SFP+ cage the SGMII+ patch can switch. <paramref name="Prefix"/> keys its status sections.</summary>
    internal sealed record SfpPort(string TweakId, string Iface, string ModuleName, string Uniphy, string LogName, string Prefix)
    {
        public string ScriptName => BootScriptFiles[TweakId];
        public string LockFile => $"/run/{ModuleName}.loader.lock";
    }

    internal static readonly SfpPort[] SfpPorts =
    {
        new("sfp-sgmiiplus-port6", "eth5", "force_uniphy2_sgmiiplus", "uniphy2", "sfp-sgmiiplus-eth5", "SFP_PORT6_"),
        new("sfp-sgmiiplus", "eth6", "force_uniphy1_sgmiiplus", "uniphy1", "sfp-sgmiiplus", "SFP_")
    };

    private static SfpPort OtherSfpPort(SfpPort port) => SfpPorts.First(p => p != port);

    /// <summary>
    /// SGMIIPLUS_VERSION of the embedded modules (unifi-perf-tweaks modules/sfp-sgmiiplus/sfp_sgmiiplus.h).
    /// The vendor kernel strips modinfo, so a loaded v5+ module reports its build only through
    /// /sys/module/&lt;module&gt;/parameters/version; older modules have no such parameter.
    /// </summary>
    internal const int EmbeddedSfpModuleVersion = 5;

    /// <summary>The leading build number of a module's version parameter ("5", "5-udr7.2"); null when absent.</summary>
    internal static int? ParseSfpModuleVersion(string raw)
    {
        var digits = new string(raw.Trim().TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(digits, out var v) ? v : null;
    }

    internal static readonly Lazy<Dictionary<string, string>> ExpectedModuleHashes = new(() =>
        SfpPorts.Select(p => (p.ModuleName, bytes: ReadEmbeddedResourceBytes($"{p.ModuleName}.ko")))
            .Where(x => x.bytes != null)
            .ToDictionary(x => x.ModuleName, x => Convert.ToHexStringLower(MD5.HashData(x.bytes!))));

    /// <summary>
    /// Hangs up the port's PPPoE pppd before Remove unloads the module, so the WAN fails over now and
    /// not after pppd's LCP echo timeout. The loader's checks: module loaded, no no-pppd-hup flag, one
    /// PPPoE peer on the port, persist, a "pppd call pppN" pid, a PPPoE session on the port with IPv4.
    /// Waits up to 10 s for the hung-up session's ID to leave /proc/net/pppoe. Never wait for "no
    /// session": persist redials at once, so a new session is listed within about 0.2 s.
    /// </summary>
    internal static string SfpPppdHangupCommand(SfpPort port) =>
        $"if lsmod | grep -q {port.ModuleName} && [ ! -e {SfpModuleDir}/no-pppd-hup ] && [ ! -e {SfpModuleDir}/no-pppd-hup-{port.Iface} ]; then " +
        "set -- $(for f in /etc/ppp/peers/ppp[0-9] /etc/ppp/peers/ppp[0-9][0-9]; do " +
        $"[ -f \"$f\" ] && awk '$1 == \"plugin\" && $2 ~ /pppoe/ && ($3 == \"{port.Iface}\" || index($3, \"{port.Iface}.\") == 1) {{ print FILENAME; exit }}' \"$f\" 2>/dev/null; done); " +
        "if [ $# -eq 1 ] && grep -qx persist \"$1\" && ! grep -qx nopersist \"$1\"; then " +
        "pn=${1##*/}; pid=$(head -n 1 /run/$pn.pid 2>/dev/null); " +
        "case \"$pid\" in ''|*[!0-9]*) pid='' ;; esac; " +
        "if [ -n \"$pid\" ] && [ \"$(cat /proc/$pid/comm 2>/dev/null)\" = pppd ] && " +
        "case \" $(tr '\\0' ' ' < /proc/$pid/cmdline 2>/dev/null) \" in *\" call $pn \"*) true ;; *) false ;; esac && " +
        $"{PppoeSessionOnPortTest(port)} && ip -4 -o addr show dev $pn 2>/dev/null | grep -q ' inet '; then " +
        $"ids=$(awk -v d={port.Iface} '{PppoeOnPortCondition} {{ print $1 }}' /proc/net/pppoe 2>/dev/null); " +
        "kill -HUP $pid 2>/dev/null; w=0; " +
        $"while [ $w -lt 50 ] && awk -v d={port.Iface} -v ids=\" $(echo $ids) \" '{PppoeOnPortCondition} && index(ids, \" \" $1 \" \") {{ f = 1 }} END {{ exit !f }}' /proc/net/pppoe 2>/dev/null; do sleep 0.2; w=$((w+1)); done; " +
        "fi; fi; fi; ";

    // awk condition: a /proc/net/pppoe row on the port (d) or a VLAN on it
    private const string PppoeOnPortCondition = "NR > 1 && ($3 == d || index($3, d \".\") == 1)";

    /// <summary>True while /proc/net/pppoe has a session on the port or a VLAN on it.</summary>
    private static string PppoeSessionOnPortTest(SfpPort port) =>
        $"awk -v d={port.Iface} '{PppoeOnPortCondition} {{ n++ }} END {{ exit !n }}' /proc/net/pppoe 2>/dev/null";

    /// <summary>
    /// Stops every running loader of a port: the background boot run, a retry, or a hold watcher.
    /// Matches argv[1] exactly against the script path, so the SSH shell running this (argv[1] "-c")
    /// never matches itself, which a pkill -f on the script name would. Its direct children go too:
    /// a sleep inherits the loader's lock fd and holds the lock for up to an hour (recovery budget).
    /// </summary>
    internal static string StopSfpLoaderCommand(SfpPort port) =>
        "k=''; for p in /proc/[0-9]*; do " +
        $"[ \"$(tr '\\0' '\\n' < $p/cmdline 2>/dev/null | sed -n 2p)\" = \"{OnBootDir}/{port.ScriptName}\" ] && k=\"$k ${{p#/proc/}}\"; " +
        "done; " +
        // Children first: once a loader dies its children reparent to init and no longer match.
        "if [ -n \"$k\" ]; then c=''; for p in /proc/[0-9]*; do " +
        "pp=$(sed 's/.*) //' $p/stat 2>/dev/null | cut -d' ' -f2); " +
        "case \" $k \" in *\" $pp \"*) c=\"$c ${p#/proc/}\" ;; esac; " +
        "done; kill $k $c 2>/dev/null; fi; ";

    // Additional boot scripts a tweak deploys beyond its primary, for out-of-date
    // detection. mongodb-ssd deploys 07 as a backup companion (see DeployTweakAsync),
    // so a 07-only change must also flag the tweak as outdated.
    private static readonly Dictionary<string, string[]> CompanionScripts = new()
    {
        ["mongodb-ssd"] = new[] { "07-mongodb-ssd-backup.sh" },
        ["postgresql-ssd"] = new[] { "09-postgresql-ssd-backup.sh" }
    };

    // Not a boot hook: retires 06/07 and puts the newest MongoDB copy back on the eMMC.
    // Runs from PerfTweaksDir as the first step of the postgresql-ssd deploy and as the
    // mongodb-ssd Remove. Its last output line is a machine-readable RESULT= line.
    private const string DecommissionScript = "mongodb-ssd-decommission.sh";
    private const string PgRevertScript = "postgresql-ssd-revert.sh";

    // PostgreSQL generation of the apps cluster. UniFi OS defines the cluster only for the generation
    // it runs: 14 up to 6.1.x, 18 from 6.2.6. The same test as 08 makes, for use in a gateway command.
    private const string PgGenerationProbe = "G=14; [ -e /etc/default/postgresql/18-apps ] && G=18; ";
    private static string PgSsdDirName(string generation) => $"postgresql-{generation}-apps";

    /// <summary>
    /// PerfTweakSetting row recording that this app decommissioned the MongoDB SSD tweak, so a
    /// later downgrade to a MongoDB build can warn that the MongoDB data is from the migration point.
    /// </summary>
    internal const string MongoDecommissionedSettingId = "mongodb-ssd-decommissioned";

    // Copies PGDATA back from the SSD (docs/postgresql-ssd-offload.md#reverting on the script repo),
    // then retires 08 and 09. The SSD copy, the marker dir and the backups stay. Any failure after
    // the stop leaves the services stopped for investigation, as the doc requires.
    //
    // 08 installs unifi-pg-ssd-sync.service, whose stop action (shutdown-sync.sh) copies the SSD
    // PGDATA to the eMMC at shutdown and writes the <cluster>.emmc-synced stamp. The revert removes
    // all three. The stamp goes with the marker. The unit goes last, with the lock released: its
    // stop action waits up to 30 s for the same lock before it finds no marker and copies nothing.
    //
    // Never stop postgresql.service here: on a console it stops every cluster and the services
    // that depend on them, and starting it again does not bring those services back.
    internal const string PgRevertScriptContent = """
        #!/bin/bash
        set -euo pipefail
        # The generation the firmware runs: 14 up to UniFi OS 6.1.x, 18 from 6.2.6.
        GEN=14
        OTHER=18
        if [ -e /etc/default/postgresql/18-apps ]; then
            GEN=18
            OTHER=14
        fi
        PG_DATA=/data/postgresql/$GEN/apps/data
        STATE_DIR=/data/unifi-pg-ssd
        MARKER="$STATE_DIR/$GEN-apps.ssd-active"
        ARCHIVE="/data/on_boot.d.disabled/postgresql-$(date +%Y%m%d%H%M%S)-$$"
        retire_hooks() {
            if [ -f /data/on_boot.d/08-postgresql-ssd-offload.sh ]; then
                mkdir -p "$ARCHIVE"
                mv /data/on_boot.d/08-postgresql-ssd-offload.sh "$ARCHIVE/"
            fi
            rm -f /data/on_boot.d/09-postgresql-ssd-backup.sh /etc/cron.d/postgresql-ssd-backup
        }
        remove_shutdown_sync() {
            rm -f "$STATE_DIR/$GEN-apps.emmc-synced"
            systemctl stop unifi-pg-ssd-sync.service 2>/dev/null || true
            rm -f /etc/systemd/system/unifi-pg-ssd-sync.service "$STATE_DIR/shutdown-sync.sh"
            systemctl daemon-reload || true
        }
        # 08 has not finished the move between generations: the SSD copy of the other one may be the
        # only current data, so nothing is retired.
        if [ -f "$STATE_DIR/$OTHER-apps.ssd-active" ]; then
            echo "The SSD copy still belongs to $OTHER-apps, but UniFi OS runs $GEN-apps. Run 08-postgresql-ssd-offload.sh first. Nothing was changed." >&2
            exit 1
        fi
        # 08 never migrated (no marker, no bind): PostgreSQL already runs on the eMMC.
        if [ ! -f "$MARKER" ] && ! mountpoint -q "$PG_DATA"; then
            remove_shutdown_sync
            retire_hooks
            echo 'Not offloaded; boot hooks retired.'
            echo 'removed'
            exit 0
        fi
        SSD_PG_DIR=$(awk '{print $2}' "$MARKER")
        test -n "$SSD_PG_DIR"
        test -f "$SSD_PG_DIR/global/pg_control"
        test "$(cat "$SSD_PG_DIR/PG_VERSION")" = "$GEN"
        exec 9>/run/postgresql-ssd-offload.lock
        flock -n 9
        systemctl stop unifi.service
        systemctl stop "postgresql@$GEN-apps.service"
        test ! -e "$PG_DATA/postmaster.pid"
        case "$(systemctl is-active "postgresql@$GEN-apps.service")" in
            inactive|failed) ;;
            *) echo "Cluster not stopped; aborting" >&2; exit 1 ;;
        esac
        if mountpoint -q "$PG_DATA"; then
            test "$(stat -c '%d:%i' "$PG_DATA")" = "$(stat -c '%d:%i' "$SSD_PG_DIR")"
            umount "$PG_DATA"
        fi
        mkdir -p "$ARCHIVE"
        if [ -f /data/on_boot.d/08-postgresql-ssd-offload.sh ]; then
            mv /data/on_boot.d/08-postgresql-ssd-offload.sh "$ARCHIVE/"
        fi
        NEW_DATA=$(mktemp -d "$PG_DATA.revert.XXXXXX")
        cp -a "$SSD_PG_DIR"/. "$NEW_DATA"/
        chown postgres:postgres "$NEW_DATA"
        chmod 0700 "$NEW_DATA"
        sync -f "$NEW_DATA"
        OLD_DATA="$PG_DATA.pre-revert-$(date +%Y%m%d%H%M%S)-$$"
        test ! -e "$OLD_DATA"
        mv -T "$PG_DATA" "$OLD_DATA"
        mv -T "$NEW_DATA" "$PG_DATA"
        sync -f "$PG_DATA"
        rm -f "$MARKER" "$STATE_DIR/$GEN-apps.emmc-synced"
        sync -f "$STATE_DIR"
        systemctl start "postgresql@$GEN-apps.service"
        runuser -u postgres -- psql -X -w -v ON_ERROR_STOP=1 -h /var/run/postgresql -p 5434 \
            -d unifi-network -Atc 'SELECT 1;'
        systemctl start unifi.service
        systemctl is-active --quiet "postgresql@$GEN-apps.service"
        systemctl is-active --quiet unifi.service
        exec 9>&-
        remove_shutdown_sync
        retire_hooks
        printf 'Reverted; previous eMMC data retained at %s.\n' "$OLD_DATA"
        echo 'removed'
        """;

    private static readonly Lazy<Dictionary<string, string>> ExpectedHashes = new(() =>
    {
        var hashes = new Dictionary<string, string>();
        foreach (var (tweakId, fileName) in BootScriptFiles)
        {
            var content = ReadEmbeddedResource(fileName);
            if (content != null)
            {
                var normalized = content.Replace("\r\n", "\n");
                var hash = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(normalized)));
                hashes[fileName] = hash;
            }
        }
        return hashes;
    });

    public PerfTweaksDeploymentService(
        ILogger<PerfTweaksDeploymentService> logger,
        IGatewaySshService gatewaySsh,
        NetworkOptimizer.Storage.Services.SiteDbContextFactory siteDbFactory,
        SiteContextService siteContext,
        ISqmDeploymentService sqmDeployment,
        Licensing.LicenseStateService licenseState,
        Firmware.RolloutSuppressionRegistry suppression,
        IDisplayTimeZone? displayTime = null)
    {
        _displayTime = displayTime;
        _suppression = suppression;
        _logger = logger;
        _gatewaySsh = gatewaySsh;
        _siteDbFactory = siteDbFactory;
        _siteContext = siteContext;
        _sqmDeployment = sqmDeployment;
        _licenseState = licenseState;
    }

    private readonly Licensing.LicenseStateService _licenseState;
    private readonly Firmware.RolloutSuppressionRegistry _suppression;

    /// <summary>
    /// Mutes the site's standard alerts while a step stops UniFi Network, the way Firmware Rollout
    /// mutes a Network app update. Refreshed every minute until disposed, then left to lapse on its
    /// own: devices re-inform a minute or two after Network is back.
    /// </summary>
    private IDisposable NetworkRestartWindow()
    {
        var slug = _siteContext.Slug;
        _suppression.RefreshConsoleCycle(slug, DateTime.UtcNow);
        return new System.Threading.Timer(_ => _suppression.RefreshConsoleCycle(slug, DateTime.UtcNow),
            null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// Context for the current site's database. Performance Tweaks deployment state
    /// (PerfTweakSettings) is per-site - it tracks what's installed on that site's
    /// gateway - so the main-DB factory would show the main site's installed state
    /// (e.g. the SGMII+ patch) on every site.
    /// </summary>
    private NetworkOptimizerDbContext CreateSiteDb() =>
        _siteDbFactory.CreateForSite(_siteContext.Slug, _siteContext.IsDefault);

    private Task<(bool success, string output)> RunCommandAsync(string command, TimeSpan? timeout = null)
        => _gatewaySsh.RunCommandAsync(command, timeout);

    /// <summary>Reads the firmware image, model, version, and boot script hashes. The Access Point check runs it too.</summary>
    internal const string IdentityProbe =
        // Gateway model and firmware. Identify the gateway from its own firmware, never from UniFi Network's
        // device record: these tweaks patch kernel modules and registers, so a wrong model must read as
        // unsupported. The firmware image code decides support; the model label is only shown.
        "echo '---FIRMWARE_IMAGE---'; head -1 /usr/lib/version 2>/dev/null; echo; " +
        "echo '---GATEWAY_MODEL---'; ubnt-device-info model_short 2>/dev/null || (grep -i '^shortname=' /proc/ubnthal/system.info 2>/dev/null | cut -d= -f2-) || echo 'unknown'; echo; " +
        "echo '---FIRMWARE_VERSION---'; ubnt-device-info firmware 2>/dev/null || (grep -i '^version=' /etc/os-release 2>/dev/null | cut -d= -f2- | tr -d '\"') || echo 'unknown'; echo; " +
        // Boot script hashes (for version checking)
        $"echo '---SCRIPT_HASHES---'; for s in 15-fan-control-tuning.sh 06-mongodb-ssd-offload.sh 07-mongodb-ssd-backup.sh 08-postgresql-ssd-offload.sh 09-postgresql-ssd-backup.sh 10-journald-volatile.sh 19-sfp-sgmiiplus-eth5.sh 20-sfp-sgmiiplus.sh; do [ -f {OnBootDir}/$s ] && echo \"$s:$(md5sum {OnBootDir}/$s | cut -d' ' -f1)\"; done; ";

    /// <summary>Reads the fan script and fan controller state. The Access Point check runs it too.</summary>
    internal const string FanProbe =
        // Fan control
        $"echo '---FAN_BOOT_SCRIPT---'; test -f {OnBootDir}/15-fan-control-tuning.sh && echo 'exists' || echo 'missing'; " +
        "echo '---FAN_PWM---'; cat /sys/class/hwmon/hwmon0/pwm1 2>/dev/null || echo 'N/A'; " +
        "echo '---FAN_RPM---'; cat /sys/class/hwmon/hwmon0/fan1_input 2>/dev/null || echo 'N/A'; " +
        "echo '---FAN_TEMPS---'; for f in /sys/class/hwmon/hwmon0/temp*_input; do [ -f \"$f\" ] && echo \"$(basename $f .input):$(($(cat $f)/1000))\"; done; " +
        "echo '---CPU_DIE_TEMP---'; cat /sys/class/thermal/thermal_zone*/temp 2>/dev/null | sort -n | tail -1 | awk '{printf \"%d\", $1/1000}'; echo; " +
        "echo '---FAN_LOG---'; tail -3 /var/log/fan-control-tuning.log 2>/dev/null || echo 'no log'; " +
        // UniFi OS 6.0 moved the fan PID loop out of uhwd into a dedicated daemon,
        // ufcd, which exists in no 5.1.x image. Report whichever one owns the loop.
        "echo '---FAN_DAEMON---'; systemctl cat ufcd.service >/dev/null 2>&1 && echo 'ufcd' || echo 'uhwd'; " +
        "echo '---FAN_DAEMON_STATUS---'; systemctl is-active \"$(systemctl cat ufcd.service >/dev/null 2>&1 && echo ufcd || echo uhwd)\" 2>/dev/null || echo 'inactive'; " +
        // Seconds since that daemon started, both from the monotonic clock
        "echo '---FAN_DAEMON_AGE---'; m=$(systemctl show -p ActiveEnterTimestampMonotonic \"$(systemctl cat ufcd.service >/dev/null 2>&1 && echo ufcd || echo uhwd)\" 2>/dev/null | cut -d= -f2); awk -v m=\"${m:-0}\" '{ if (m > 0) printf \"%d\", $1 - m / 1000000 }' /proc/uptime; echo; ";

    public async Task<PerfTweaksStatus> CheckAllStatusAsync()
    {
        var status = new PerfTweaksStatus();

        try
        {
            var combinedCommand =
                // UDM boot
                // TODO: use IUdmBootService.IsInstalledAsync() instead of this inline check
                // (shared gateway boot infrastructure - NetworkOptimizer.Web.Services.Ssh.UdmBootService).
                "echo '---UDM_BOOT_CHECK---'; test -f /etc/systemd/system/udm-boot.service && echo 'installed' || echo 'missing'; " +
                "echo '---UDM_BOOT_ENABLED---'; systemctl is-enabled udm-boot 2>/dev/null || echo 'disabled'; " +
                IdentityProbe +
                FanProbe +
                // SSD availability (for MongoDB SSD tweak gating)
                "echo '---SSD_VOLUME---'; (mountpoint -q /volume1 2>/dev/null && echo '/volume1') || (for d in /volume/*/; do [ -d \"$d\" ] && mountpoint -q \"${d%/}\" 2>/dev/null && echo \"${d%/}\" && break; done) || echo 'none'; " +
                // MongoDB SSD
                $"echo '---MONGO_BOOT_SCRIPT---'; test -f {OnBootDir}/06-mongodb-ssd-offload.sh && echo 'exists' || echo 'missing'; " +
                "echo '---MONGO_MOUNTPOINT---'; mountpoint -q /data/unifi/data/db 2>/dev/null && echo 'mounted' || echo 'not-mounted'; " +
                "echo '---MONGO_FINDMNT---'; findmnt -no SOURCE /data/unifi/data/db 2>/dev/null || echo 'N/A'; " +
                "echo '---MONGO_SERVICE---'; systemctl is-active unifi-mongodb 2>/dev/null || echo 'inactive'; " +
                "echo '---MONGO_SSD_SIZE---'; du -sh /volume1/unifi-db /volume/*/unifi-db 2>/dev/null | head -1 | cut -f1 || echo 'N/A'; " +
                // MongoDB backup
                $"echo '---MONGO_BACKUP_SCRIPT---'; test -f {OnBootDir}/07-mongodb-ssd-backup.sh && echo 'exists' || echo 'missing'; " +
                "echo '---MONGO_BACKUP_CRON---'; test -f /etc/cron.d/mongodb-ssd-backup && echo 'exists' || echo 'missing'; " +
                "echo '---MONGO_HELPER_DIR---'; test -d /data/unifi-db-ssd && echo 'exists' || echo 'missing'; " +
                "echo '---MONGO_SSD_COPY---'; ls -d /volume1/unifi-db /volume1/unifi-db-backup /volume/*/unifi-db /volume/*/unifi-db-backup 2>/dev/null | grep -q . && echo 'exists' || echo 'missing'; " +
                "echo '---MONGO_EMMC_BACKUP---'; test -d /data/unifi/data/db-backup && echo 'exists' || echo 'missing'; " +
                // Database backend. Network 11.0.81 moved the app from MongoDB to PostgreSQL; the mode
                // is only on the running process's command line. Every psql is bounded by timeout 5.
                // Network 11 ships as unifi-native and can leave a versionless unifi package behind.
                "echo '---NETWORK_VERSION---'; v=$(dpkg-query -W -f='${Version}' unifi-native 2>/dev/null); [ -n \"$v\" ] || v=$(dpkg-query -W -f='${Version}' unifi 2>/dev/null); echo \"${v:-N/A}\"; " +
                "echo '---UNIFI_ACTIVE---'; systemctl is-active unifi 2>/dev/null || echo 'inactive'; " +
                "echo '---DB_MODE---'; p=$(pgrep -o -x unifi); [ -n \"$p\" ] && tr '\\0' '\\n' < /proc/$p/cmdline | sed -n 's/^-Dunifi\\.active\\.db\\.mode=//p' | head -1; echo; " +
                "echo '---MONGOD_RUNNING---'; pgrep -x mongod >/dev/null && echo 'yes' || echo 'no'; " +
                PgGenerationProbe + "echo '---PG_GENERATION---'; echo $G; " +
                "echo '---PG_APPS_UNIT---'; systemctl is-active postgresql@$G-apps 2>/dev/null || echo 'inactive'; " +
                "echo '---PG_NETWORK_TABLES---'; timeout 5 runuser -u postgres -- psql -X -w -h /var/run/postgresql -p 5434 -d unifi-network -Atc \"SELECT count(*) FROM information_schema.tables WHERE table_schema NOT IN ('pg_catalog','information_schema')\" 2>/dev/null || echo 'N/A'; " +
                "echo '---PG_OTHER_DBS---'; timeout 5 runuser -u postgres -- psql -X -w -h /var/run/postgresql -p 5434 -d postgres -Atc \"SELECT count(*) FROM pg_database WHERE datname NOT IN ('postgres','template0','template1','unifi-network')\" 2>/dev/null || echo 'N/A'; " +
                // PostgreSQL SSD
                $"echo '---PG_BOOT_SCRIPT---'; test -f {OnBootDir}/08-postgresql-ssd-offload.sh && echo 'exists' || echo 'missing'; " +
                "echo '---PG_FINDMNT---'; findmnt -no SOURCE /data/postgresql/$G/apps/data 2>/dev/null || echo 'N/A'; " +
                // On 18, a 14 marker means 08 has not moved the offload yet.
                "echo '---PG_MARKER---'; cat /data/unifi-pg-ssd/$G-apps.ssd-active 2>/dev/null || cat /data/unifi-pg-ssd/14-apps.ssd-active 2>/dev/null || echo 'missing'; " +
                "echo '---PG_SYNC_UNIT---'; systemctl is-active unifi-pg-ssd-sync.service 2>/dev/null || echo 'inactive'; " +
                "echo '---PG_SSD_SIZE---'; du -sh /volume1/postgresql-$G-apps /volume/*/postgresql-$G-apps 2>/dev/null | head -1 | cut -f1 || echo 'N/A'; " +
                $"echo '---PG_BACKUP_SCRIPT---'; test -f {OnBootDir}/09-postgresql-ssd-backup.sh && echo 'exists' || echo 'missing'; " +
                "echo '---PG_BACKUP_CRON---'; test -f /etc/cron.d/postgresql-ssd-backup && echo 'exists' || echo 'missing'; " +
                "echo '---PG_BACKUP_AT---'; for a in /volume1/unifi-pg-backup/unifi-pg.tar /volume/*/unifi-pg-backup/unifi-pg.tar; do [ -f \"$a\" ] && timeout 5 tar -xOf \"$a\" ./completed-at 2>/dev/null && break; done || echo 'N/A'; " +
                // Journald volatile
                $"echo '---JOURNALD_BOOT_SCRIPT---'; test -f {OnBootDir}/10-journald-volatile.sh && echo 'exists' || echo 'missing'; " +
                "echo '---JOURNALD_STORAGE---'; grep '^Storage=' /etc/systemd/journald.conf 2>/dev/null | cut -d= -f2 || echo 'N/A'; " +
                "echo '---JOURNALD_FWD---'; grep '^ForwardToSyslog=' /etc/systemd/journald.conf 2>/dev/null | cut -d= -f2 || echo 'N/A'; " +
                "echo '---SYSLOG_EMMC_ROUTES---'; DESTS=$(grep -rh '^destination .* file(\"/var/log' /etc/syslog-ng/conf.d/*.conf 2>/dev/null | grep -v '/var/log/ulog' | sed -n 's/^destination \\([^ ]*\\) .*/\\1/p'); F=0; for d in $DESTS; do F=$((F+$(grep -rc \"^log.*destination($d)\" /etc/syslog-ng/conf.d/*.conf 2>/dev/null | cut -d: -f2 | awk '{s+=$1}END{print s+0}'))); done; echo $F; " +
                "echo '---THREAT_LOG_ROUTE---'; grep -c '^log.*d_idsips_threat' /etc/syslog-ng/conf.d/threat_log.conf 2>/dev/null || echo '0'; " +
                // SFP SGMII+ Port 6 (eth5 / uniphy2)
                $"echo '---SFP_PORT6_BOOT_SCRIPT---'; test -f {OnBootDir}/19-sfp-sgmiiplus-eth5.sh && echo 'exists' || echo 'missing'; " +
                $"echo '---SFP_PORT6_MODULE_FILE---'; test -f {SfpModuleDir}/force_uniphy2_sgmiiplus.ko && echo 'exists' || echo 'missing'; " +
                "echo '---SFP_PORT6_MODULE_LOADED---'; lsmod | grep -q force_uniphy2_sgmiiplus && echo 'loaded' || echo 'not-loaded'; " +
                "echo '---SFP_PORT6_CLOCK_RATE---'; cat /sys/kernel/debug/clk/uniphy2_gcc_tx_clk/clk_rate 2>/dev/null || echo 'N/A'; " +
                // Raw MMIO reads can hard-reset hardware without this SerDes, so each runs only under
                // the same condition the parser reads its value under (boot script or module present).
                $"echo '---SFP_PORT6_SERDES_REG---'; if [ -f {OnBootDir}/19-sfp-sgmiiplus-eth5.sh ] || lsmod | grep -q force_uniphy2_sgmiiplus; then busybox devmem 0x07A20218 32 2>/dev/null || echo 'N/A'; else echo 'N/A'; fi; " +
                "echo '---SFP_PORT6_ETH5_SPEED---'; ethtool eth5 2>/dev/null | grep Speed | awk '{print $2}' || echo 'N/A'; " +
                // ethtool reports a speed (10000 on eth5) with no link, so the speed row needs this too
                "echo '---SFP_PORT6_ETH5_LINK---'; ethtool eth5 2>/dev/null | awk '/Link detected:/{print $3}'; " +
                "echo '---SFP_PORT6_LOG---'; tail -5 /var/log/sfp-sgmiiplus-eth5.log 2>/dev/null || echo 'no log'; " +
                // SFP SGMII+ Port 7 (eth6 / uniphy1)
                $"echo '---SFP_BOOT_SCRIPT---'; test -f {OnBootDir}/20-sfp-sgmiiplus.sh && echo 'exists' || echo 'missing'; " +
                $"echo '---SFP_MODULE_FILE---'; test -f {SfpModuleDir}/force_uniphy1_sgmiiplus.ko && echo 'exists' || echo 'missing'; " +
                "echo '---SFP_QCA_SSDK---'; lsmod | grep -q qca_ssdk && echo 'loaded' || echo 'not-loaded'; " +
                "echo '---SFP_MODULE_LOADED---'; lsmod | grep -q force_uniphy1_sgmiiplus && echo 'loaded' || echo 'not-loaded'; " +
                "echo '---SFP_CLOCK_RATE---'; cat /sys/kernel/debug/clk/uniphy1_gcc_tx_clk/clk_rate 2>/dev/null || echo 'N/A'; " +
                $"echo '---SFP_SERDES_REG---'; if [ -f {OnBootDir}/20-sfp-sgmiiplus.sh ] || lsmod | grep -q force_uniphy1_sgmiiplus; then busybox devmem 0x07A10218 32 2>/dev/null || echo 'N/A'; else echo 'N/A'; fi; " +
                "echo '---SFP_ETH6_SPEED---'; ethtool eth6 2>/dev/null | grep Speed | awk '{print $2}' || echo 'N/A'; " +
                "echo '---SFP_ETH6_LINK---'; ethtool eth6 2>/dev/null | awk '/Link detected:/{print $3}'; " +
                // SGMII+ v5: module build and mode (plain sysfs reads), the on-disk .ko, flags set by hand
                SfpModuleStatusCommand() +
                "echo '---SFP_LOG---'; tail -5 /var/log/sfp-sgmiiplus.log 2>/dev/null || echo 'no log'";

            var result = await RunCommandAsync(combinedCommand, TimeSpan.FromSeconds(25));
            if (!result.success)
            {
                status.Error = result.output;
                return status;
            }

            ParseStatusOutput(result.output, status, DateTime.UtcNow, FormatTime);
            await ApplyStoredSettingsAsync(status);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error checking performance tweaks status");
            status.Error = ex.Message;
        }

        return status;
    }

    /// <summary>
    /// Status reads for the SGMII+ v5 modules. Each port: on-disk .ko md5, the loaded module's
    /// version / hold / pcs_link parameters (absent on older modules), and its hand-set flags. Then
    /// the global flags and the PPPoE peers, with the loader's own peer match (rp-pppoe plugin line).
    /// Every piece ends in a command that exits 0.
    /// </summary>
    private static string SfpModuleStatusCommand()
    {
        var sb = new StringBuilder();
        foreach (var p in SfpPorts)
        {
            var param = $"/sys/module/{p.ModuleName}/parameters";
            sb.Append($"echo '---{p.Prefix}MODULE_MD5---'; md5sum {SfpModuleDir}/{p.ModuleName}.ko 2>/dev/null | cut -d' ' -f1; ");
            sb.Append($"echo '---{p.Prefix}PARAM_VERSION---'; cat {param}/version 2>/dev/null; echo; ");
            sb.Append($"echo '---{p.Prefix}PARAM_HOLD---'; cat {param}/hold 2>/dev/null; echo; ");
            sb.Append($"echo '---{p.Prefix}PARAM_PCS_LINK---'; cat {param}/pcs_link 2>/dev/null; echo; ");
            sb.Append($"echo '---{p.Prefix}FLAGS---'; for f in hold-{p.Iface} no-pppd-hup-{p.Iface}; do [ -e {SfpModuleDir}/$f ] && echo $f; done; true; ");
        }
        sb.Append($"echo '---SFP_GLOBAL_FLAGS---'; for f in hold no-pppd-hup; do [ -e {SfpModuleDir}/$f ] && echo $f; done; true; ");
        sb.Append(PppoePeersCommand);
        return sb.ToString();
    }

    /// <summary>
    /// "pppN dev" for each pppd peer whose rp-pppoe plugin line names a device: the loader's own
    /// match (peer files ppp0..ppp99, udapi writes "plugin rp-pppoe.so eth6.7"). Ends in "true; ".
    /// </summary>
    private const string PppoePeersCommand =
        "echo '---SFP_PPPOE_PEERS---'; for f in /etc/ppp/peers/ppp[0-9] /etc/ppp/peers/ppp[0-9][0-9]; do " +
        "[ -f \"$f\" ] && awk '$1 == \"plugin\" && $2 ~ /pppoe/ { print FILENAME, $3; exit }' \"$f\" 2>/dev/null; done; true; ";

    /// <summary>"pppN dev" lines from SFP_PPPOE_PEERS whose device is the port or a VLAN on it.</summary>
    internal static List<(string Peer, string Device)> PppoePeersOnPort(string peersSection, string iface) =>
        peersSection.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(f => f.Length == 2 && (f[1] == iface || f[1].StartsWith(iface + ".", StringComparison.Ordinal)))
            .Select(f => (Peer: f[0][(f[0].LastIndexOf('/') + 1)..], Device: f[1]))
            .ToList();

    /// <summary>
    /// SGMII+ v5 health rows and module out-of-date detection for one port. The tweak counts as
    /// outdated when the on-disk .ko differs from the embedded one, or the loaded module predates
    /// <see cref="EmbeddedSfpModuleVersion"/> (an older module has no version parameter).
    /// </summary>
    /// <summary>
    /// Clock, SerDes and speed rows of an SGMII+ card. The uniphy clock idles at 312.5 MHz at stock
    /// SGMII 1G too, so the clock alone proves nothing: it is green only with the SGMII+ SerDes value.
    /// ethtool reports a speed with no link (10000 on eth5), so "Link detected: no" wins over it.
    /// </summary>
    internal static void AddSfpLinkRows(TweakDeploymentStatus tweak, string iface, string clockRate,
        string serdesReg, bool isSgmiiPlus, bool isSgmii, string ethSpeed, string linkDetected)
    {
        if (clockRate != "N/A")
        {
            var clockLabel = clockRate == "312500000" ? "312.5 MHz" : clockRate == "125000000" ? "125 MHz (1 Gbps)" : $"{clockRate} Hz";
            var clockStatus = clockRate != "312500000" ? HealthCheckStatus.Error
                : isSgmiiPlus ? HealthCheckStatus.Ok : HealthCheckStatus.Warning;
            tweak.HealthChecks.Add(new("Clock Rate", clockLabel, clockStatus));
        }

        if (serdesReg != "n/a")
        {
            var regDisplay = FormatHexRegister(serdesReg);
            var regLabel = isSgmiiPlus ? $"{regDisplay} (SGMII+)" : isSgmii ? $"{regDisplay} (SGMII)" : regDisplay;
            tweak.HealthChecks.Add(new("SerDes Register", regLabel, isSgmiiPlus ? HealthCheckStatus.Ok : HealthCheckStatus.Error));
        }

        if (linkDetected == "no" || ethSpeed == "Unknown!")
            tweak.HealthChecks.Add(new($"{iface} Speed", "No link", HealthCheckStatus.Ok));
        else if (ethSpeed != "N/A" && ethSpeed.Length > 0)
            tweak.HealthChecks.Add(new($"{iface} Speed", FormatLinkSpeed(ethSpeed), ethSpeed.Contains("2500") ? HealthCheckStatus.Ok : HealthCheckStatus.Warning));
    }

    // SGMII+ card row order: the module and its build, then the port's live state, then what was
    // set by hand. Rows not listed keep their place after these.
    private static readonly string[] SfpRowOrder =
    [
        "SFP Kernel Module", "Module File", "Module Version", "Last Run", "qca-ssdk",
        "Clock Rate", "SerDes Register", "SerDes Link", "Speed",
        "Hold Mode", "Hold Flag", "PPPoE WAN", "pppd Hangup"
    ];

    internal static void OrderSfpRows(TweakDeploymentStatus tweak)
    {
        int Rank(HealthCheckResult h)
        {
            var i = Array.IndexOf(SfpRowOrder, h.Label.EndsWith(" Speed", StringComparison.Ordinal) ? "Speed" : h.Label);
            return i < 0 ? SfpRowOrder.Length : i;
        }
        tweak.HealthChecks = tweak.HealthChecks.OrderBy(Rank).ToList(); // stable: unlisted rows keep their order
    }

    private static void ApplySfpModuleStatus(Dictionary<string, string> sections, SfpPort port,
        TweakDeploymentStatus tweak, bool moduleLoaded, bool moduleExists, PerfTweaksStatus status)
    {
        var rawVersion = GetSection(sections, $"{port.Prefix}PARAM_VERSION").Trim();
        var loadedVersion = ParseSfpModuleVersion(rawVersion);
        var legacyLoaded = moduleLoaded && (loadedVersion ?? 0) < EmbeddedSfpModuleVersion;
        if (moduleLoaded && loadedVersion == null)
            status.SfpLegacyModuleLoaded.Add(port.TweakId);

        var peers = PppoePeersOnPort(GetSection(sections, "SFP_PPPOE_PEERS"), port.Iface);
        if (peers.Count > 0)
            status.SfpPppoeTweakIds.Add(port.TweakId);

        if (!tweak.BootScriptDeployed && !moduleLoaded)
            return;

        var diskMd5 = GetSection(sections, $"{port.Prefix}MODULE_MD5").Trim();
        var fileOutdated = moduleExists && diskMd5.Length > 0
            && ExpectedModuleHashes.Value.TryGetValue(port.ModuleName, out var expected) && diskMd5 != expected;
        // Only our own deploy gets the Update button; a hand-loaded module is left to its owner.
        if (tweak.BootScriptDeployed && (fileOutdated || legacyLoaded))
            tweak.ScriptOutdated = true;

        if (moduleLoaded)
        {
            var outdated = fileOutdated || legacyLoaded;
            var shown = loadedVersion != null ? rawVersion : "Older";
            tweak.HealthChecks.Add(new("Module Version",
                outdated ? $"{shown}, update available" : shown,
                outdated ? HealthCheckStatus.Warning : HealthCheckStatus.Ok));
        }

        // Our loader's last result; the deploy notice goes away, this row stays. Latest line wins.
        if (tweak.BootScriptDeployed)
        {
            var logTail = GetSection(sections, $"{port.Prefix}LOG").Split('\n');
            Array.Reverse(logTail);
            switch (ClassifySfpLoaderLog(string.Join('\n', logTail)).Outcome)
            {
                case SfpLoaderOutcome.Failed:
                    tweak.HealthChecks.Add(new("Last Run", "Error - check log", HealthCheckStatus.Error));
                    break;
                case SfpLoaderOutcome.Verified or SfpLoaderOutcome.AlreadyLoaded:
                    tweak.HealthChecks.Add(new("Last Run", "OK", HealthCheckStatus.Ok));
                    break;
            }
        }

        var portFlags = GetSection(sections, $"{port.Prefix}FLAGS").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var globalFlags = GetSection(sections, "SFP_GLOBAL_FLAGS").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var holdActive = moduleLoaded && GetSection(sections, $"{port.Prefix}PARAM_HOLD").Trim() is "Y" or "1";
        var holdFlag = portFlags.Contains($"hold-{port.Iface}") || globalFlags.Contains("hold");
        if (holdActive)
        {
            tweak.HealthChecks.Add(new("Hold Mode", "On", HealthCheckStatus.Ok));
            var pcs = GetSection(sections, $"{port.Prefix}PARAM_PCS_LINK").Trim();
            tweak.HealthChecks.Add(pcs switch
            {
                "1" => new("SerDes Link", "Up", HealthCheckStatus.Ok),
                "0" => new("SerDes Link", "Down", HealthCheckStatus.Error),
                _ => new("SerDes Link", "Unreadable", HealthCheckStatus.Warning)
            });
        }
        else if (holdFlag)
        {
            tweak.HealthChecks.Add(new("Hold Mode", "Flag set, applies at next boot", HealthCheckStatus.Warning));
        }
        if (globalFlags.Contains("hold"))
            tweak.HealthChecks.Add(new("Hold Flag", $"{SfpModuleDir}/hold set by hand (both ports)", HealthCheckStatus.Warning));

        if (peers.Count > 0)
            tweak.HealthChecks.Add(new("PPPoE WAN", string.Join(", ", peers.Select(p => $"{p.Peer} on {p.Device}")), HealthCheckStatus.Ok));
        if (portFlags.Contains($"no-pppd-hup-{port.Iface}") || globalFlags.Contains("no-pppd-hup"))
            tweak.HealthChecks.Add(new("pppd Hangup", "Off (no-pppd-hup flag set by hand)", HealthCheckStatus.Warning));
    }

    /// <summary>
    /// Fills <paramref name="status"/> from the combined probe output. Static so tests can feed
    /// captured gateway output without SSH or a database.
    /// </summary>
    internal static void ParseStatusOutput(string output, PerfTweaksStatus status, DateTime nowUtc, Func<DateTime, string>? formatTime = null)
    {
        var sections = ParseDelimitedOutput(output);

        // UDM Boot
        status.UdmBootInstalled = GetSection(sections, "UDM_BOOT_CHECK").Contains("installed");
        status.UdmBootEnabled = GetSection(sections, "UDM_BOOT_ENABLED").Trim() == "enabled";

        // Gateway: support from the firmware image, the name from the product DB for canonical SKU names
        var imageCode = FirmwareImageCode(GetSection(sections, "FIRMWARE_IMAGE"));
        status.Gateway = GatewayForFirmwareImage(imageCode);
        status.IsSupportedGateway = status.Gateway != null;
        var rawModel = GetSection(sections, "GATEWAY_MODEL").Trim();
        status.GatewayModel = UniFiProductDatabase.GetProductNameFromShortname(status.Gateway != null ? imageCode : rawModel);

        // Firmware version
        var fwRaw = GetSection(sections, "FIRMWARE_VERSION").Trim();
        status.FirmwareVersion = fwRaw;
        var maxFirmware = MaxSupportedFirmwareFor(status.Gateway);
        status.MaxSupportedFirmware = maxFirmware.ToString();
        var minFirmware = MinSupportedFirmwareFor(status.Gateway);
        if (Version.TryParse(fwRaw, out var fwVersion))
        {
            var belowMinimum = minFirmware != null && fwVersion < minFirmware;
            status.RequiredFirmware = belowMinimum ? minFirmware!.ToString() : null;
            status.FirmwareSupported = !belowMinimum && fwVersion <= maxFirmware;
        }
        else
        {
            status.FirmwareSupported = false;
        }

        // SSD availability
        var ssdVolume = GetSection(sections, "SSD_VOLUME").Trim();
        status.SsdAvailable = ssdVolume != "none" && !string.IsNullOrEmpty(ssdVolume);
        status.SsdMountPath = status.SsdAvailable ? ssdVolume : null;

        // Fan control
        var fanStatus = new TweakDeploymentStatus { Id = "fan-control" };
        fanStatus.BootScriptDeployed = GetSection(sections, "FAN_BOOT_SCRIPT").Contains("exists");
        var fanLogExists = !GetSection(sections, "FAN_LOG").Contains("no log");
        fanStatus.RuntimeDetected = fanLogExists;
        if (fanStatus.BootScriptDeployed || fanLogExists)
        {
            var pwm = GetSection(sections, "FAN_PWM").Trim();
            var rpm = GetSection(sections, "FAN_RPM").Trim();
            var fanDaemon = GetSection(sections, "FAN_DAEMON").Trim();
            if (string.IsNullOrEmpty(fanDaemon)) fanDaemon = "uhwd";
            var fanDaemonActive = GetSection(sections, "FAN_DAEMON_STATUS").Trim() == "active";
            // The stock UX7 keeps its fan off while the fan daemon runs, so the daemon alone proves nothing there.
            var fanStopped = status.Gateway == PerfTweaksGateway.Ux7 && !IsFanTurning(rpm, pwm);
            var fanStarting = fanStopped && int.TryParse(GetSection(sections, "FAN_DAEMON_AGE").Trim(), out var daemonAge)
                && daemonAge < Ux7FanStartSeconds;
            fanStatus.IsActive = fanStatus.BootScriptDeployed && (!fanStopped || fanStarting);
            var fanSpeedStatus = !fanDaemonActive ? HealthCheckStatus.Error
                : fanStarting ? HealthCheckStatus.Warning
                : fanStopped ? HealthCheckStatus.Error : HealthCheckStatus.Ok;
            fanStatus.HealthChecks.Add(new("Fan Speed",
                fanStarting && fanDaemonActive ? FanStartingText : rpm != "N/A" ? $"{rpm} RPM (PWM {pwm})" : "N/A", fanSpeedStatus));

            var cpuDieTemp = GetSection(sections, "CPU_DIE_TEMP").Trim();
            if (int.TryParse(cpuDieTemp, out var cpuDie))
                fanStatus.HealthChecks.Add(new("CPU Die Temp", $"{cpuDie} C", HealthCheckStatus.Ok));

            var tempsRaw = GetSection(sections, "FAN_TEMPS").Trim();
            if (!string.IsNullOrEmpty(tempsRaw))
            {
                var tempParts = tempsRaw.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                var tempValues = new List<string>();
                foreach (var part in tempParts)
                {
                    var kv = part.Trim().Split(':');
                    if (kv.Length == 2 && int.TryParse(kv[1], out var tempC))
                        tempValues.Add($"{tempC} C");
                }
                if (tempValues.Any())
                    fanStatus.HealthChecks.Add(new("Board Temps", string.Join(" / ", tempValues), HealthCheckStatus.Ok));
            }

            fanStatus.HealthChecks.Add(new($"{fanDaemon} Service", fanDaemonActive ? "Running" : "Not running", fanDaemonActive ? HealthCheckStatus.Ok : HealthCheckStatus.Error));

            var fanLog = GetSection(sections, "FAN_LOG").Trim();
            if (fanLog.Contains("ERROR"))
                fanStatus.HealthChecks.Add(new("Last Run", "Error - check log", HealthCheckStatus.Error));
            else if (fanLog.Contains("Done"))
                fanStatus.HealthChecks.Add(new("Last Run", "OK", HealthCheckStatus.Ok));
        }
        status.Tweaks["fan-control"] = fanStatus;

        // MongoDB SSD
        var mongoStatus = new TweakDeploymentStatus { Id = "mongodb-ssd" };
        mongoStatus.BootScriptDeployed = GetSection(sections, "MONGO_BOOT_SCRIPT").Contains("exists");
        var mongoMounted = GetSection(sections, "MONGO_MOUNTPOINT").Trim() == "mounted";
        mongoStatus.RuntimeDetected = mongoMounted;
        if (mongoStatus.BootScriptDeployed || mongoMounted)
        {
            mongoStatus.IsActive = mongoStatus.BootScriptDeployed && mongoMounted;
            var source = GetSection(sections, "MONGO_FINDMNT").Trim();
            var mongoActive = GetSection(sections, "MONGO_SERVICE").Trim() == "active";
            var ssdSize = GetSection(sections, "MONGO_SSD_SIZE").Trim();
            mongoStatus.HealthChecks.Add(new("Bind Mount", mongoMounted ? "Active" : "Not mounted", mongoMounted ? HealthCheckStatus.Ok : HealthCheckStatus.Error));
            if (mongoMounted && source != "N/A")
                mongoStatus.HealthChecks.Add(new("Source", source, HealthCheckStatus.Ok));
            mongoStatus.HealthChecks.Add(new("MongoDB", mongoActive ? "Running" : "Not running", mongoActive ? HealthCheckStatus.Ok : HealthCheckStatus.Error));
            if (ssdSize != "N/A")
                mongoStatus.HealthChecks.Add(new("SSD Usage", ssdSize, HealthCheckStatus.Ok));

            var backupDeployed = GetSection(sections, "MONGO_BACKUP_SCRIPT").Contains("exists");
            var backupCron = GetSection(sections, "MONGO_BACKUP_CRON").Contains("exists");
            mongoStatus.HealthChecks.Add(new("Backup", backupDeployed && backupCron ? "Active (daily SSD + weekly eMMC)" : "Not configured", backupDeployed ? HealthCheckStatus.Ok : HealthCheckStatus.Warning));
        }
        status.Tweaks["mongodb-ssd"] = mongoStatus;

        // Database backend
        var networkVersion = GetSection(sections, "NETWORK_VERSION").Trim();
        status.NetworkVersion = networkVersion is "" or "N/A" ? null : networkVersion;
        status.DatabaseBackend = ClassifyBackend(
            networkVersion,
            GetSection(sections, "UNIFI_ACTIVE").Trim(),
            GetSection(sections, "DB_MODE").Trim(),
            GetSection(sections, "PG_APPS_UNIT").Trim(),
            GetSection(sections, "PG_NETWORK_TABLES").Trim());
        status.MongodRunning = GetSection(sections, "MONGOD_RUNNING").Trim() == "yes";
        status.PgOtherDatabases = int.TryParse(GetSection(sections, "PG_OTHER_DBS").Trim(), out var otherDbs) ? otherDbs : null;

        // MongoDB artifacts left by 06/07, which the postgresql-ssd deploy decommissions first
        status.MongoArtifactsPresent = mongoStatus.BootScriptDeployed
            || GetSection(sections, "MONGO_BACKUP_SCRIPT").Contains("exists")
            || GetSection(sections, "MONGO_BACKUP_CRON").Contains("exists")
            || mongoMounted
            || GetSection(sections, "MONGO_HELPER_DIR").Contains("exists")
            || GetSection(sections, "MONGO_SSD_COPY").Contains("exists")
            || GetSection(sections, "MONGO_EMMC_BACKUP").Contains("exists");

        // PostgreSQL SSD
        var pgStatus = new TweakDeploymentStatus { Id = "postgresql-ssd" };
        pgStatus.BootScriptDeployed = GetSection(sections, "PG_BOOT_SCRIPT").Contains("exists");
        var pgSource = GetSection(sections, "PG_FINDMNT").Trim();
        var pgSsdDir = PgSsdDirName(GetSection(sections, "PG_GENERATION").Trim() == "18" ? "18" : "14");
        var pgBound = pgSource.EndsWith($"[/{pgSsdDir}]", StringComparison.Ordinal);
        var markerRaw = GetSection(sections, "PG_MARKER").Trim();
        var markerPresent = markerRaw.Length > 0 && markerRaw != "missing";
        var markerFields = markerRaw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var markerTarget = markerFields.Length >= 2 ? markerFields[1] : null;
        var expectedTarget = status.SsdMountPath != null ? $"{status.SsdMountPath}/{pgSsdDir}" : null;
        var markerOk = markerPresent && markerTarget != null && markerTarget == expectedTarget;
        pgStatus.RuntimeDetected = pgBound || markerPresent;
        if (pgStatus.BootScriptDeployed || pgStatus.RuntimeDetected)
        {
            pgStatus.IsActive = pgStatus.BootScriptDeployed && pgBound && markerOk;
            var pgUnitActive = GetSection(sections, "PG_APPS_UNIT").Trim() == "active";
            var pgSsdSize = GetSection(sections, "PG_SSD_SIZE").Trim();
            pgStatus.HealthChecks.Add(new("Bind Mount", pgBound ? "Active" : "Not mounted", pgBound ? HealthCheckStatus.Ok : HealthCheckStatus.Error));
            if (pgBound)
                pgStatus.HealthChecks.Add(new("Source", pgSource, HealthCheckStatus.Ok));
            pgStatus.HealthChecks.Add(new("Authority Marker", markerOk ? "Present" : markerPresent ? $"Names {markerTarget ?? "nothing"}" : "Missing", markerOk ? HealthCheckStatus.Ok : HealthCheckStatus.Error));
            pgStatus.HealthChecks.Add(new("PostgreSQL", pgUnitActive ? "Running" : "Not running", pgUnitActive ? HealthCheckStatus.Ok : HealthCheckStatus.Error));
            if (pgSsdSize is not ("" or "N/A"))
                pgStatus.HealthChecks.Add(new("SSD Usage", pgSsdSize, HealthCheckStatus.Ok));
            // The Network app can start mongod on demand in PostgreSQL mode, so this is a detail only.
            if (status.MongodRunning)
                pgStatus.HealthChecks.Add(new("On-demand mongod", "Running", HealthCheckStatus.Ok));

            // 08 installs this unit; its stop action copies the SSD data to the eMMC at shutdown. Without
            // it the eMMC copy goes stale, so a firmware upgrade starts from old data. A warning, not an
            // error: an 08 from before the shutdown sync runs without it until the next Update.
            var pgSyncActive = GetSection(sections, "PG_SYNC_UNIT").Trim() == "active";
            pgStatus.HealthChecks.Add(new("Shutdown Sync", pgSyncActive ? "Active" : "Not active", pgSyncActive ? HealthCheckStatus.Ok : HealthCheckStatus.Warning));

            var pgBackupDeployed = GetSection(sections, "PG_BACKUP_SCRIPT").Contains("exists");
            var pgBackupCron = GetSection(sections, "PG_BACKUP_CRON").Contains("exists");
            pgStatus.HealthChecks.Add(BackupHealth(pgBackupDeployed && pgBackupCron, GetSection(sections, "PG_BACKUP_AT").Trim(), nowUtc, formatTime));

            // 08 never repairs these states on its own, so they need a person.
            if (pgBound && !markerPresent)
                pgStatus.IssueDescription = "PostgreSQL is bind-mounted from the SSD, but the authority marker is missing. Manual recovery is needed.";
            else if (markerPresent && !pgBound)
                pgStatus.IssueDescription = "The authority marker is present, but PostgreSQL is not bind-mounted from the SSD. UniFi Network may be running on older eMMC data.";
            else if (markerPresent && !markerOk)
                pgStatus.IssueDescription = $"The authority marker names {markerTarget ?? "no path"}, but the SSD copy is expected at {expectedTarget ?? "an SSD volume"}.";
        }
        status.Tweaks["postgresql-ssd"] = pgStatus;

        // Journald volatile
        var journaldStatus = new TweakDeploymentStatus { Id = "journald-volatile" };
        journaldStatus.BootScriptDeployed = GetSection(sections, "JOURNALD_BOOT_SCRIPT").Contains("exists");
        var storageVal = GetSection(sections, "JOURNALD_STORAGE").Trim();
        var fwdVal = GetSection(sections, "JOURNALD_FWD").Trim();
        var journaldConfigured = storageVal == "volatile" && fwdVal == "no";
        journaldStatus.RuntimeDetected = journaldConfigured;
        if (journaldStatus.BootScriptDeployed || journaldConfigured)
        {
            var syslogEmmcRoutes = GetSection(sections, "SYSLOG_EMMC_ROUTES").Trim();
            int.TryParse(syslogEmmcRoutes, out var emmcRouteCount);
            var threatRouteVal = GetSection(sections, "THREAT_LOG_ROUTE").Trim();
            int.TryParse(threatRouteVal, out var threatRouteCount);

            journaldStatus.IsActive = journaldStatus.BootScriptDeployed && journaldConfigured && emmcRouteCount == 0;
            journaldStatus.HealthChecks.Add(new("journald Storage", storageVal == "volatile" ? "Volatile (RAM)" : $"{storageVal} (eMMC)", storageVal == "volatile" ? HealthCheckStatus.Ok : HealthCheckStatus.Error));
            journaldStatus.HealthChecks.Add(new("Syslog Forward", fwdVal == "no" ? "Disabled" : "Enabled", fwdVal == "no" ? HealthCheckStatus.Ok : HealthCheckStatus.Warning));
            journaldStatus.HealthChecks.Add(new("eMMC Log Routes", emmcRouteCount == 0 ? "All disabled" : $"{emmcRouteCount} still active", emmcRouteCount == 0 ? HealthCheckStatus.Ok : HealthCheckStatus.Error));
            journaldStatus.HealthChecks.Add(new("IDS/IPS Threat Pipeline", threatRouteCount > 0 ? "Active" : "Not found", threatRouteCount > 0 ? HealthCheckStatus.Ok : HealthCheckStatus.Warning));
        }
        status.Tweaks["journald-volatile"] = journaldStatus;

        // qca-ssdk is shared between both SFP ports
        var sfpQcaSsdkLoaded = GetSection(sections, "SFP_QCA_SSDK").Trim() == "loaded";
        status.SfpQcaSsdkMissing = !sfpQcaSsdkLoaded;

        // SFP SGMII+ Port 6 (eth5 / uniphy2)
        var sfpPort6Status = new TweakDeploymentStatus { Id = "sfp-sgmiiplus-port6" };
        sfpPort6Status.BootScriptDeployed = GetSection(sections, "SFP_PORT6_BOOT_SCRIPT").Contains("exists");
        var sfpPort6ModuleExists = GetSection(sections, "SFP_PORT6_MODULE_FILE").Contains("exists");
        var sfpPort6ModuleLoaded = GetSection(sections, "SFP_PORT6_MODULE_LOADED").Trim() == "loaded";
        var port6ClockRate = GetSection(sections, "SFP_PORT6_CLOCK_RATE").Trim();
        var port6SerdesReg = GetSection(sections, "SFP_PORT6_SERDES_REG").Trim().ToLowerInvariant();
        var port6EthSpeed = GetSection(sections, "SFP_PORT6_ETH5_SPEED").Trim();
        status.SfpPort6ModuleAlreadyLoaded = sfpPort6ModuleLoaded;
        sfpPort6Status.RuntimeDetected = sfpPort6ModuleLoaded;

        if (sfpPort6Status.BootScriptDeployed || sfpPort6ModuleLoaded)
        {
            var isSgmiiPlus = port6SerdesReg.EndsWith("50");
            var isSgmii = port6SerdesReg.EndsWith("30");
            var is25g = port6ClockRate == "312500000" && isSgmiiPlus;
            sfpPort6Status.IsActive = sfpPort6Status.BootScriptDeployed && sfpPort6ModuleExists && is25g;

            sfpPort6Status.HealthChecks.Add(new("SFP Kernel Module", sfpPort6ModuleLoaded ? "Loaded" : "Not loaded", sfpPort6ModuleLoaded ? HealthCheckStatus.Ok : HealthCheckStatus.Error));
            sfpPort6Status.HealthChecks.Add(new("qca-ssdk", sfpQcaSsdkLoaded ? "Loaded" : "Missing (required)", sfpQcaSsdkLoaded ? HealthCheckStatus.Ok : HealthCheckStatus.Error));
            sfpPort6Status.HealthChecks.Add(new("Module File", sfpPort6ModuleExists ? $"{SfpModuleDir}/" : "Missing", sfpPort6ModuleExists ? HealthCheckStatus.Ok : HealthCheckStatus.Error));

            AddSfpLinkRows(sfpPort6Status, "eth5", port6ClockRate, port6SerdesReg, isSgmiiPlus, isSgmii,
                port6EthSpeed, GetSection(sections, "SFP_PORT6_ETH5_LINK").Trim());

            if (sfpPort6ModuleLoaded && !is25g && port6ClockRate != "N/A")
            {
                sfpPort6Status.IssueDescription = "Module loaded but clock/register mismatch - link may not be running at 2.5 Gbps.";
            }
        }
        ApplySfpModuleStatus(sections, SfpPorts[0], sfpPort6Status, sfpPort6ModuleLoaded, sfpPort6ModuleExists, status);
        OrderSfpRows(sfpPort6Status);
        status.Tweaks["sfp-sgmiiplus-port6"] = sfpPort6Status;

        // SFP SGMII+ Port 7 (eth6 / uniphy1)
        var sfpStatus = new TweakDeploymentStatus { Id = "sfp-sgmiiplus" };
        sfpStatus.BootScriptDeployed = GetSection(sections, "SFP_BOOT_SCRIPT").Contains("exists");
        var sfpModuleExists = GetSection(sections, "SFP_MODULE_FILE").Contains("exists");
        var sfpModuleLoaded = GetSection(sections, "SFP_MODULE_LOADED").Trim() == "loaded";
        var clockRate = GetSection(sections, "SFP_CLOCK_RATE").Trim();
        var serdesReg = GetSection(sections, "SFP_SERDES_REG").Trim().ToLowerInvariant();
        var ethSpeed = GetSection(sections, "SFP_ETH6_SPEED").Trim();
        status.SfpModuleAlreadyLoaded = sfpModuleLoaded;
        sfpStatus.RuntimeDetected = sfpModuleLoaded;

        if (sfpStatus.BootScriptDeployed || sfpModuleLoaded)
        {
            var isSgmiiPlus = serdesReg.EndsWith("50");
            var isSgmii = serdesReg.EndsWith("30");
            var is25g = clockRate == "312500000" && isSgmiiPlus;
            sfpStatus.IsActive = sfpStatus.BootScriptDeployed && sfpModuleExists && is25g;

            sfpStatus.HealthChecks.Add(new("SFP Kernel Module", sfpModuleLoaded ? "Loaded" : "Not loaded", sfpModuleLoaded ? HealthCheckStatus.Ok : HealthCheckStatus.Error));
            sfpStatus.HealthChecks.Add(new("qca-ssdk", sfpQcaSsdkLoaded ? "Loaded" : "Missing (required)", sfpQcaSsdkLoaded ? HealthCheckStatus.Ok : HealthCheckStatus.Error));
            sfpStatus.HealthChecks.Add(new("Module File", sfpModuleExists ? $"{SfpModuleDir}/" : "Missing", sfpModuleExists ? HealthCheckStatus.Ok : HealthCheckStatus.Error));

            AddSfpLinkRows(sfpStatus, "eth6", clockRate, serdesReg, isSgmiiPlus, isSgmii,
                ethSpeed, GetSection(sections, "SFP_ETH6_LINK").Trim());

            if (sfpModuleLoaded && !is25g && clockRate != "N/A")
            {
                sfpStatus.IssueDescription = "Module loaded but clock/register mismatch - link may not be running at 2.5 Gbps.";
            }
        }
        ApplySfpModuleStatus(sections, SfpPorts[1], sfpStatus, sfpModuleLoaded, sfpModuleExists, status);
        OrderSfpRows(sfpStatus);
        status.Tweaks["sfp-sgmiiplus"] = sfpStatus;

        // Check boot script versions against our embedded copies
        var remoteHashes = new Dictionary<string, string>();
        var hashesRaw = GetSection(sections, "SCRIPT_HASHES").Trim();
        foreach (var line in hashesRaw.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split(':');
            if (parts.Length == 2)
                remoteHashes[parts[0]] = parts[1];
        }

        foreach (var (tweakId, tweak) in status.Tweaks)
        {
            if (!tweak.BootScriptDeployed) continue;
            // A stale 06/07 on a PostgreSQL gateway is retired by postgresql-ssd, not updated.
            if (tweakId == "mongodb-ssd" && status.DatabaseBackend == DatabaseBackend.PostgreSql) continue;

            var scriptNames = new List<string>();
            if (BootScriptFiles.GetValueOrDefault(tweakId) is { } primary)
                scriptNames.Add(primary);
            if (CompanionScripts.GetValueOrDefault(tweakId) is { } companions)
                scriptNames.AddRange(companions);

            foreach (var scriptName in scriptNames)
            {
                if (remoteHashes.TryGetValue(scriptName, out var remoteHash) &&
                    ExpectedHashes.Value.TryGetValue(scriptName, out var expectedHash) &&
                    remoteHash != expectedHash && !IsFanUpdateOnlyForUx7(remoteHash, expectedHash, status.Gateway))
                {
                    tweak.ScriptOutdated = true;
                    tweak.HealthChecks.Add(new("Boot Script", "Update available", HealthCheckStatus.Warning));
                    break;
                }
            }
        }
    }

    /// <summary>
    /// True when the fan reports a speed, or has no readable speed but is commanded on. A commanded fan that
    /// reads 0 RPM is stalled, and one with neither value readable is not shown as turning.
    /// </summary>
    internal static bool IsFanTurning(string rpm, string pwm) =>
        int.TryParse(rpm, out var speed) ? speed > 0 : int.TryParse(pwm, out var duty) && duty > 0;

    /// <summary>
    /// Removes Fan Control Tuning from a UX7 and restores its own stock fan settings, live. Prints
    /// removed_needs_reboot when any step fails: a reboot restores all of them.
    /// </summary>
    internal static string Ux7FanRemoveCommand()
    {
        // Reads the values back, so a write that did not land asks for the reboot.
        const string resetScript = """
            import threading, time
            from ustd.statusdb.sdb_client import SDBClient
            c = SDBClient()
            t = threading.Thread(target=c.run, daemon=True)
            t.start()
            time.sleep(1)
            fan = c.get("config.fan")
            pid = fan["PID"]
            stock = {"cpu": 97, "sensor-1": 95, "sensor-2": 95, "wifi-1": 97, "wifi-2": 97}
            for k, v in stock.items():
                if k in pid:
                    pid[k][0] = v
            fan["standby"] = 11
            fan["calc_type"] = "table"
            c.update("config.fan", fan)
            time.sleep(1)
            after = c.get("config.fan")
            assert after["calc_type"] == "table" and after["PID"]["cpu"][0] == 97
            """;
        // The boot script masks UniFi's fan mode switch. Stop it first, since it saves its state on exit, and delete
        // that state before the start: one saved while the CPU was hot selects PID mode, where a boot starts in table mode.
        return $"rm -f {OnBootDir}/{BootScriptFiles["fan-control"]} /var/log/fan-control-tuning.log; " +
            "systemctl stop ustd-fan-switch.service 2>/dev/null; " +
            $"echo '{GatewayFile.ToBase64(resetScript)}' | base64 -d | python3 2>/dev/null; reset=$?; " +
            "systemctl restart \"$(systemctl cat ufcd.service >/dev/null 2>&1 && echo ufcd || echo uhwd)\" 2>/dev/null; restart=$?; " +
            "systemctl unmask --runtime ustd-fan-switch.service >/dev/null 2>&1; rm -f /tmp/ustd-switch-state; " +
            "systemctl start ustd-fan-switch.service 2>/dev/null; start=$?; " +
            "[ $reset -eq 0 ] && [ $restart -eq 0 ] && [ $start -eq 0 ] && echo 'removed' || echo 'removed_needs_reboot'";
    }

    /// <summary>Applies the site's stored PerfTweakSettings (manual deploys, decommission record).</summary>
    private async Task ApplyStoredSettingsAsync(PerfTweaksStatus status)
    {
        // Load manually-deployed state from DB and adjust health checks
        await using var db = CreateSiteDb();
        var manualTweaks = await db.PerfTweakSettings.ToListAsync();
        status.MongoDecommissioned = manualTweaks.Any(m => m.TweakId == MongoDecommissionedSettingId);
        foreach (var manual in manualTweaks.Where(m => m.IsManuallyDeployed))
        {
            if (!status.Tweaks.TryGetValue(manual.TweakId, out var tweak))
            {
                tweak = new TweakDeploymentStatus { Id = manual.TweakId };
                status.Tweaks[manual.TweakId] = tweak;
            }

            tweak.IsManuallyDeployed = true;
            if (!tweak.BootScriptDeployed && !tweak.IsActive)
                tweak.IsActive = true;

            // For manual deploys, downgrade file-existence checks from Error to Ok -
            // the user may have their own scripts with different names/paths
            for (int i = 0; i < tweak.HealthChecks.Count; i++)
            {
                var hc = tweak.HealthChecks[i];
                if (hc.Status == HealthCheckStatus.Error &&
                    (hc.Label == "Module File" || hc.Label == "Boot Script"))
                {
                    tweak.HealthChecks[i] = hc with
                    {
                        Value = hc.Value + " (OK for manual deploy)",
                        Status = HealthCheckStatus.Ok
                    };
                }
            }
        }
    }

    public async Task<(bool success, string message, List<string> steps)> DeployTweakAsync(
        string tweakId, IProgress<string>? progress = null)
    {
        var steps = new List<string>();
        void Report(string step) { steps.Add(step); progress?.Report(step); }

        if (!_licenseState.IsSiteOperational(_siteContext.Slug))
        {
            _logger.LogWarning("Performance tweak deploy refused: site {Site} is license-restricted", _siteContext.Slug);
            return (false, Licensing.LicenseGuard.RestrictedMessage, steps);
        }

        try
        {
            if (SfpPorts.FirstOrDefault(p => p.TweakId == tweakId) is { } sfpPort)
            {
                _logger.LogInformation("SGMII+ deploy started on {Iface}", sfpPort.Iface);
                var sfpResult = await DeploySfpTweakAsync(sfpPort, progress);
                LogSfpResult("deploy", sfpPort, sfpResult.success, sfpResult.message);
                return sfpResult;
            }

            if (tweakId == "postgresql-ssd")
                return await DeployPostgresSsdAsync(progress);

            var scriptName = BootScriptFiles.GetValueOrDefault(tweakId);
            if (scriptName == null)
                return (false, $"Unknown tweak: {tweakId}", steps);

            var scriptContent = ReadEmbeddedResource(scriptName);
            if (scriptContent == null)
                return (false, $"Embedded resource not found: {scriptName}", steps);

            Report($"Deploying {scriptName}...");
            var b64 = GatewayFile.ToBase64(scriptContent);
            var deployCmd = $"echo '{b64}' | base64 -d > {OnBootDir}/{scriptName} && chmod +x {OnBootDir}/{scriptName} && echo 'deployed'";
            var result = await RunCommandAsync(deployCmd);
            if (!result.success || !result.output.Contains("deployed"))
                return (false, $"Failed to deploy script: {result.output}", steps);

            // If deploying mongodb-ssd, also deploy the backup script
            if (tweakId == "mongodb-ssd")
            {
                var backupName = BootScriptFiles["mongodb-backup"];
                var backupContent = ReadEmbeddedResource(backupName);
                if (backupContent != null)
                {
                    Report($"Deploying {backupName} (backup companion)...");
                    var b64Backup = GatewayFile.ToBase64(backupContent);
                    var backupCmd = $"echo '{b64Backup}' | base64 -d > {OnBootDir}/{backupName} && chmod +x {OnBootDir}/{backupName} && echo 'deployed'";
                    await RunCommandAsync(backupCmd);
                }
            }

            using var networkRestart = tweakId == "mongodb-ssd" ? NetworkRestartWindow() : null;
            Report($"Running {scriptName}...");
            var runResult = await RunCommandAsync($"{OnBootDir}/{scriptName} 2>&1", TimeSpan.FromMinutes(5));
            if (!runResult.success)
            {
                Report($"Warning: Script returned non-zero exit. Output: {runResult.output}");
            }
            else
            {
                Report("Script completed successfully.");
            }

            // Run backup companion too if mongodb-ssd
            if (tweakId == "mongodb-ssd")
            {
                var backupName = BootScriptFiles["mongodb-backup"];
                Report($"Running {backupName}...");
                await RunCommandAsync($"{OnBootDir}/{backupName} 2>&1", TimeSpan.FromMinutes(2));
                Report("Backup setup complete.");
            }

            Report("Verifying deployment...");
            var verifyResult = await RunCommandAsync($"test -f {OnBootDir}/{scriptName} && echo 'verified'");
            if (verifyResult.output.Contains("verified"))
                Report("Done.");
            else
                Report("Warning: verification failed.");

            await PersistDeployedStateAsync(tweakId);
            if (tweakId == "mongodb-ssd")
                await RemoveSettingAsync(MongoDecommissionedSettingId);
            return (true, "Deployed successfully", steps);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to deploy tweak {TweakId}", tweakId);
            return (false, ex.Message, steps);
        }
    }

    /// <summary>
    /// Decommissions the MongoDB SSD tweak when anything of it is left, then runs 08 and 09. 08 exits 0
    /// on its skip paths (no SSD, no unifi-network database), so success needs the bind verified after.
    /// </summary>
    private async Task<(bool success, string message, List<string> steps)> DeployPostgresSsdAsync(IProgress<string>? progress)
    {
        var steps = new List<string>();
        void Report(string step) { steps.Add(step); progress?.Report(step); }
        var warnings = new List<string>();

        Report("Checking the database backend...");
        var status = await CheckAllStatusAsync();
        if (status.Error != null)
            return (false, $"Could not read the gateway status: {status.Error}", steps);
        if (status.DatabaseBackend != DatabaseBackend.PostgreSql)
            return (false, "UniFi Network is not confirmed to run on PostgreSQL. Nothing was changed.", steps);
        if (!status.SsdAvailable)
            return (false, "No SSD volume detected. Nothing was changed.", steps);
        if (status.PgOtherDatabases != 0)
            return (false, status.PgOtherDatabases == null
                ? "Could not list the databases in the PostgreSQL cluster. Nothing was changed."
                : "Shared PostgreSQL cluster: not supported. Nothing was changed.", steps);

        using var networkRestart = NetworkRestartWindow();
        if (status.MongoArtifactsPresent)
        {
            Report("Retiring the MongoDB SSD tweak. UniFi Network stops for about 1 to 2 minutes...");
            var decom = await RunDecommissionAsync("--decommission");
            Report($"MongoDB decommission: {decom.Line}");
            if (!decom.Ok)
                return (false, $"MongoDB decommission failed{(decom.Step is { } failedStep ? $" at step {failedStep}" : "")}: {decom.Reason} PostgreSQL was not changed.", steps);
            warnings.AddRange(DecommissionWarnings(decom));
            if (!decom.Noop)
            {
                // The gateway no longer has the MongoDB tweak, whatever happens to 08 next.
                await RemoveSettingAsync("mongodb-ssd");
                await PersistDeployedStateAsync(MongoDecommissionedSettingId);
            }
        }

        foreach (var name in new[] { BootScriptFiles["postgresql-ssd"], BootScriptFiles["postgresql-backup"] })
        {
            Report($"Deploying {name}...");
            if (!await WriteGatewayScriptAsync(OnBootDir, name, ReadEmbeddedResource(name)))
                return (false, $"Failed to deploy {name}.", steps);
        }

        var offloadName = BootScriptFiles["postgresql-ssd"];
        Report($"Running {offloadName}. UniFi Network stops briefly while PostgreSQL moves to the SSD...");
        // Executed, never sourced: 08 refuses to run sourced.
        var run08 = await RunCommandAsync($"{OnBootDir}/{offloadName} 2>&1", TimeSpan.FromMinutes(10));
        if (!run08.success)
            return (false, $"{offloadName} failed. The boot hooks stay in place, so the next boot retries.\n{Tail(run08.output)}", steps);

        var backupName = BootScriptFiles["postgresql-backup"];
        Report($"Running {backupName} (initial backup)...");
        var run09 = await RunCommandAsync($"{OnBootDir}/{backupName} 2>&1", TimeSpan.FromMinutes(10));
        if (!run09.success)
        {
            Report($"Warning: {backupName} exited nonzero. Its cron retries each night.");
            warnings.Add($"The initial backup did not complete. {backupName} retries each night.");
        }

        Report("Verifying deployment...");
        var verify = await CheckAllStatusAsync();
        if (verify.Error != null || verify.Tweaks.GetValueOrDefault("postgresql-ssd")?.IsActive != true)
            return (false, $"{offloadName} finished, but PostgreSQL is not bind-mounted from the SSD.\n{Tail(run08.output)}", steps);

        await PersistDeployedStateAsync("postgresql-ssd");
        Report("Done.");
        return (true, warnings.Count > 0 ? "Deployed with warnings: " + string.Join(" ", warnings) : "Deployed successfully", steps);
    }

    /// <summary>Writes the embedded decommission script to PerfTweaksDir and executes it in the given mode.</summary>
    private async Task<DecommissionResult> RunDecommissionAsync(string mode)
    {
        if (!await WriteGatewayScriptAsync(PerfTweaksDir, DecommissionScript, ReadEmbeddedResource(DecommissionScript)))
            return new(false, null, null, 0, false, null, false, null, "Could not write the decommission script to the gateway.", "");
        // Waits up to 10 min for unifi.service to start, plus the copy time.
        var run = await RunCommandAsync($"{PerfTweaksDir}/{DecommissionScript} {mode} 2>&1", TimeSpan.FromMinutes(15));
        return ParseDecommissionResult(run.output, run.success);
    }

    /// <summary>Writes a script with mode 0700. Executable matters: udm-boot sources a non-executable .sh.</summary>
    private async Task<bool> WriteGatewayScriptAsync(string dir, string fileName, string? content)
    {
        if (content == null) return false;
        var b64 = GatewayFile.ToBase64(content);
        var result = await RunCommandAsync($"mkdir -p {dir} && echo '{b64}' | base64 -d > {dir}/{fileName} && chmod 0700 {dir}/{fileName} && echo 'deployed'");
        return result.success && result.output.Contains("deployed");
    }

    private async Task RemoveSettingAsync(string tweakId)
    {
        await using var db = CreateSiteDb();
        var setting = await db.PerfTweakSettings.FirstOrDefaultAsync(s => s.TweakId == tweakId);
        if (setting != null)
        {
            db.PerfTweakSettings.Remove(setting);
            await db.SaveChangesAsync();
        }
    }

    /// <summary>Time between loader log polls after an SFP deploy. Tests set zero.</summary>
    internal TimeSpan SfpPollInterval { get; init; } = TimeSpan.FromSeconds(10);

    // The loader backgrounds itself at once. 90 s carrier wait + up to 10 s pppd hangup + 45 s
    // clock hold = 145 s, so poll its log for up to 180 s. On a PPPoE port the WAN redials after the
    // switch, which takes over a minute, and an agent tunnel riding it is gone as long: 240 s.
    private const int SfpVerifySeconds = 180;
    private const int SfpVerifySecondsPppoe = 240;
    private const int SfpPollStepSeconds = 10;

    internal enum SfpLoaderOutcome { Running, Verified, Failed, AlreadyLoaded }

    /// <summary>
    /// Reads the loader's new log lines ("date time - message"). Default mode ends in "Done", hold
    /// mode in "Done; watching"; any ERROR ends the run; "Nothing to do" means a module or another
    /// run was already there.
    /// </summary>
    internal static (SfpLoaderOutcome Outcome, string? Line) ClassifySfpLoaderLog(string newLines)
    {
        foreach (var raw in newLines.Split('\n'))
        {
            var line = raw.Trim();
            var sep = line.IndexOf(" - ", StringComparison.Ordinal);
            var msg = sep >= 0 ? line[(sep + 3)..] : line;
            if (msg.StartsWith("ERROR", StringComparison.Ordinal))
                return (SfpLoaderOutcome.Failed, msg);
            if (msg == "Done" || msg.StartsWith("Done; watching", StringComparison.Ordinal))
                return (SfpLoaderOutcome.Verified, msg);
            if (msg.EndsWith("Nothing to do.", StringComparison.Ordinal))
                return (SfpLoaderOutcome.AlreadyLoaded, msg);
        }
        return (SfpLoaderOutcome.Running, null);
    }

    private void LogSfpResult(string action, SfpPort port, bool success, string message)
    {
        if (success)
            _logger.LogInformation("SGMII+ {Action} finished on {Iface}: {Result}", action, port.Iface, message);
        else
            _logger.LogWarning("SGMII+ {Action} failed on {Iface}: {Result}", action, port.Iface, message);
    }

    /// <summary>
    /// Fresh deploy, Update, and Redeploy of one SFP port, all live. With our boot script in
    /// place and the module loaded this is an Update: write the new .ko and script, stop the running
    /// loader, rmmod, run the loader, and poll its log. Without our boot script a loaded module
    /// belongs to someone else and is left alone.
    /// </summary>
    private async Task<(bool success, string message, List<string> steps)> DeploySfpTweakAsync(
        SfpPort port, IProgress<string>? progress = null)
    {
        var steps = new List<string>();
        void Report(string step) { steps.Add(step); progress?.Report(step); }
        var other = OtherSfpPort(port);
        var scriptName = port.ScriptName;
        var logFile = $"/var/log/{port.LogName}.log";

        try
        {
            Report("Checking prerequisites...");
            var checkResult = await RunCommandAsync(
                $"echo '---MODULE---'; lsmod | grep -q {port.ModuleName} && echo 'loaded' || echo 'not-loaded'; " +
                $"echo '---SCRIPT---'; test -f {OnBootDir}/{scriptName} && echo 'exists' || echo 'missing'; " +
                "echo '---SSDK---'; lsmod | grep -q qca_ssdk && echo 'loaded' || echo 'not-loaded'; " +
                $"echo '---OTHER---'; lsmod | grep -q {other.ModuleName} && echo 'loaded' || echo 'not-loaded'; " +
                $"echo '---OTHER_VERSION---'; cat /sys/module/{other.ModuleName}/parameters/version 2>/dev/null; echo; " +
                PppoePeersCommand + "true");
            var checkSections = ParseDelimitedOutput(checkResult.output);

            var loaded = GetSection(checkSections, "MODULE").Trim() == "loaded";
            var ourScript = GetSection(checkSections, "SCRIPT").Trim() == "exists";
            if (loaded && !ourScript)
                return (false, "SFP module is already loaded. Use 'Mark as Manually Deployed' for monitoring.", steps);

            if (GetSection(checkSections, "SSDK").Trim() != "loaded")
                return (false, "qca-ssdk kernel module is not loaded. This is a required dependency for the SFP SGMII+ patch.", steps);

            // An older module's unload restores the port bitmap it saw at load, which drops this
            // port out of the exclusion and back to 1G. Both ports may run v5 together.
            if (GetSection(checkSections, "OTHER").Trim() == "loaded"
                && ParseSfpModuleVersion(GetSection(checkSections, "OTHER_VERSION")) == null)
                return (false, $"The SGMII+ patch on {other.Iface} runs an older kernel module. Update it on {other.Iface} first, then deploy this port.", steps);

            var pppoe = PppoePeersOnPort(GetSection(checkSections, "SFP_PPPOE_PEERS"), port.Iface).Count > 0;

            Report("Deploying kernel module to /data/sfp-sgmiiplus/...");
            var koBytes = ReadEmbeddedResourceBytes($"{port.ModuleName}.ko");
            if (koBytes == null)
                return (false, "Kernel module not found in embedded resources", steps);

            // Written beside the old one and renamed, so a failed write never leaves half a .ko for the next boot.
            var koPath = $"{SfpModuleDir}/{port.ModuleName}.ko";
            var b64Ko = Convert.ToBase64String(koBytes);
            var koCmd = $"mkdir -p {SfpModuleDir} && echo '{b64Ko}' | base64 -d > {koPath}.new && mv -f {koPath}.new {koPath} && echo 'deployed'";
            var koResult = await RunCommandAsync(koCmd);
            if (!koResult.success || !koResult.output.Contains("deployed"))
                return (false, $"Failed to deploy kernel module: {koResult.output}", steps);

            var scriptContent = ReadEmbeddedResource(scriptName);
            if (scriptContent == null)
                return (false, $"Boot script not found: {scriptName}", steps);

            Report($"Deploying {scriptName}...");
            var b64Script = GatewayFile.ToBase64(scriptContent);
            var scriptCmd = $"echo '{b64Script}' | base64 -d > {OnBootDir}/{scriptName} && chmod +x {OnBootDir}/{scriptName} && echo 'deployed'";
            var scriptResult = await RunCommandAsync(scriptCmd);
            if (!scriptResult.success || !scriptResult.output.Contains("deployed"))
                return (false, $"Failed to deploy boot script: {scriptResult.output}", steps);

            // A loader still running (boot carrier wait, retries, a hold watcher) would race the new
            // one. In hold mode it also holds the lock the new run needs; it is released on exit.
            var stopCmd = StopSfpLoaderCommand(port);
            if (loaded)
            {
                Report($"Unloading the running {port.ModuleName} module...");
                var unload = await RunCommandAsync(
                    stopCmd + $"rmmod {port.ModuleName} 2>&1 && echo 'unloaded'", TimeSpan.FromSeconds(30));
                if (!unload.success || !unload.output.Contains("unloaded"))
                    return (false, $"rmmod {port.ModuleName} failed: {Tail(unload.output, 3)} The new module and boot script are in place and load at the next boot.", steps);
            }
            else
            {
                await RunCommandAsync(stopCmd + "true");
            }

            var baseline = await RunCommandAsync($"[ -f {logFile} ] && wc -l < {logFile} || echo 0");
            int.TryParse(baseline.output.Trim(), out var logLines);

            Report("Loading kernel module...");
            // Wait for the lock a stopped hold watcher held, then start; the loader backgrounds itself.
            await RunCommandAsync(
                $"i=0; while [ $i -lt 10 ] && ! flock -n {port.LockFile} true 2>/dev/null; do sleep 1; i=$((i+1)); done; " +
                $"{OnBootDir}/{scriptName} 2>&1", TimeSpan.FromSeconds(30));
            await PersistDeployedStateAsync(port.TweakId);

            Report(pppoe
                ? "Verifying (up to 4 minutes; the PPPoE WAN redials)..."
                : "Verifying (up to 3 minutes)...");
            var outcome = SfpLoaderOutcome.Running;
            string? outcomeLine = null;
            var modLoaded = false;
            var clkOk = false;
            var lostConnection = false;
            var reachedAfterLoss = false;
            var polls = (pppoe ? SfpVerifySecondsPppoe : SfpVerifySeconds) / SfpPollStepSeconds;
            for (var i = 0; i < polls && outcome == SfpLoaderOutcome.Running; i++)
            {
                await Task.Delay(SfpPollInterval);
                (bool success, string output) poll;
                try
                {
                    poll = await RunCommandAsync(
                        $"echo '---LOG---'; tail -n +{logLines + 1} {logFile} 2>/dev/null; " +
                        $"echo '---MOD---'; lsmod | grep -q {port.ModuleName} && echo 'loaded' || echo 'not-loaded'; " +
                        $"echo '---CLK---'; cat /sys/kernel/debug/clk/{port.Uniphy}_gcc_tx_clk/clk_rate 2>/dev/null || echo 'N/A'",
                        TimeSpan.FromSeconds(15));
                }
                catch (Exception ex)
                {
                    // An offline On-Site Agent can throw instead of failing the command.
                    _logger.LogDebug(ex, "SFP verify poll failed for {TweakId}", port.TweakId);
                    poll = (false, ex.Message);
                }
                if (!poll.success)
                {
                    // The switch bounces the SFP link; a WAN or agent tunnel on it drops with it.
                    if (!lostConnection)
                        Report("Lost the connection to the gateway while the port switches. Reconnecting...");
                    lostConnection = true;
                    continue;
                }
                if (lostConnection)
                    reachedAfterLoss = true;
                var sections = ParseDelimitedOutput(poll.output);
                (outcome, outcomeLine) = ClassifySfpLoaderLog(GetSection(sections, "LOG"));
                modLoaded = GetSection(sections, "MOD").Trim() == "loaded";
                clkOk = GetSection(sections, "CLK").Trim() == "312500000";
            }

            switch (outcome)
            {
                case SfpLoaderOutcome.Verified or SfpLoaderOutcome.AlreadyLoaded when modLoaded && clkOk:
                    Report($"Verified: Module loaded, {port.Uniphy} at 312.5 MHz (2.5 Gbps).");
                    Report("Done.");
                    return (true, "SFP SGMII+ patch deployed", steps);
                case SfpLoaderOutcome.Verified or SfpLoaderOutcome.AlreadyLoaded when modLoaded:
                    Report("Module loaded but clock rate not at expected value. Check logs.");
                    return (true, "SFP SGMII+ patch deployed", steps);
                case SfpLoaderOutcome.Failed:
                    Report($"Warning: Module may not have loaded correctly. Check {logFile}");
                    return (true, $"SFP SGMII+ patch deployed, but the loader reported: {outcomeLine}", steps);
                default:
                    if (lostConnection && !reachedAfterLoss)
                        return (true, "SFP SGMII+ patch deployed. The gateway is not reachable yet; Check Status once it is back.", steps);
                    return (true, $"SFP SGMII+ patch deployed. The loader is still running; Check Status in a few minutes, or see {logFile}.", steps);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to deploy SFP tweak {TweakId}", port.TweakId);
            return (false, ex.Message, steps);
        }
    }

    public async Task<(bool success, string message)> RemoveTweakAsync(string tweakId, PerfTweaksStatus? status = null)
    {
        try
        {
            var scriptName = BootScriptFiles.GetValueOrDefault(tweakId);
            if (scriptName == null)
                return (false, $"Unknown tweak: {tweakId}");

            if (tweakId == "mongodb-ssd")
            {
                // The decommission script in Remove mode: it aborts while mongod runs or the umount
                // fails, stages the newest copy before the swap, and keeps the SSD copy and backups.
                using var networkRestart = NetworkRestartWindow();
                var decom = await RunDecommissionAsync("--remove");
                if (!decom.Ok)
                    return (false, $"Remove failed{(decom.Step is { } failedStep ? $" at step {failedStep}" : "")}: {decom.Reason}");
                await RemoveSettingAsync(tweakId);
                var warnings = DecommissionWarnings(decom);
                return (true, warnings.Count > 0 ? "Removed with warnings: " + string.Join(" ", warnings) : "Removed");
            }

            if (tweakId == "postgresql-ssd")
            {
                if (!await WriteGatewayScriptAsync(PerfTweaksDir, PgRevertScript, PgRevertScriptContent.Replace("\r\n", "\n")))
                    return (false, "Could not write the revert script to the gateway.");
                using var networkRestart = NetworkRestartWindow();
                var revert = await RunCommandAsync($"{PerfTweaksDir}/{PgRevertScript} 2>&1", TimeSpan.FromMinutes(10));
                if (!revert.success || !revert.output.Contains("removed"))
                    return (false, $"Remove failed. If it stopped UniFi Network first, the Network app stays stopped for investigation.\n{Tail(revert.output)}");
                await RemoveSettingAsync(tweakId);
                return (true, "Removed");
            }

            string removeCmd;
            var sfpPort = SfpPorts.FirstOrDefault(p => p.TweakId == tweakId);

            if (tweakId == "fan-control")
            {
                // Remove boot script and log file. On UCG-Fiber/UXG-Fiber, restore stock
                // PID setpoints via SDB (restarting the fan daemon does NOT clear them).
                // On UCG-Max we don't have confirmed stock values, so just remove and
                // inform the user to reboot.
                //
                // The restart must target whichever daemon owns the PID loop: uhwd on
                // 5.1.x and earlier, ufcd on 6.0.x. Restarting the wrong one leaves the
                // gateway running the tuned setpoints until its next reboot, so a
                // "successful" removal would silently fail to revert anything.
                var canResetSdb = status?.Gateway is PerfTweaksGateway.UcgFiber or PerfTweaksGateway.UxgFiber;

                if (status?.Gateway == PerfTweaksGateway.Ux7)
                {
                    removeCmd = Ux7FanRemoveCommand();
                }
                else if (canResetSdb)
                {
                    var resetScript = """
                        import threading, time
                        from ustd.statusdb.sdb_client import SDBClient
                        c = SDBClient()
                        t = threading.Thread(target=c.run, daemon=True)
                        t.start()
                        time.sleep(1)
                        fan = c.get("config.fan")
                        pid = fan.get("PID", {})
                        stock = {"cpu": 100, "hdd": 68, "rtl8372": 109, "rtl8261": 103}
                        for k, v in stock.items():
                            if k in pid:
                                pid[k][0] = v
                        fan["standby"] = 20
                        c.update("config.fan", fan)
                        time.sleep(1)
                        """;
                    var resetB64 = GatewayFile.ToBase64(resetScript);
                    removeCmd = $"rm -f {OnBootDir}/{scriptName}; " +
                        $"echo '{resetB64}' | base64 -d | python3 2>/dev/null; " +
                        "systemctl restart \"$(systemctl cat ufcd.service >/dev/null 2>&1 && echo ufcd || echo uhwd)\" 2>/dev/null; " +
                        "rm -f /var/log/fan-control-tuning.log; echo 'removed'";
                }
                else
                {
                    removeCmd = $"rm -f {OnBootDir}/{scriptName}; " +
                        "rm -f /var/log/fan-control-tuning.log; echo 'removed_needs_reboot'";
                }
            }
            else if (tweakId == "journald-volatile")
            {
                // Restore journald.conf and syslog-ng routes, restart both services.
                // The overlay changes persist across reboots - just deleting the boot script
                // does NOT revert them.
                removeCmd =
                    $"rm -f {OnBootDir}/{scriptName}; " +
                    "sed -i 's/^Storage=volatile/Storage=persistent/' /etc/systemd/journald.conf 2>/dev/null; " +
                    "sed -i 's/^ForwardToSyslog=no/ForwardToSyslog=yes/' /etc/systemd/journald.conf 2>/dev/null; " +
                    "systemctl restart systemd-journald 2>/dev/null; " +
                    "sed -i 's/^#log /log /' /etc/syslog-ng/conf.d/*.conf 2>/dev/null; " +
                    "systemctl restart syslog-ng 2>/dev/null; " +
                    "echo 'removed'";
            }
            else if (sfpPort != null)
            {
                _logger.LogInformation("SGMII+ remove started on {Iface}", sfpPort.Iface);
                removeCmd = SfpRemoveCommand(sfpPort);
            }
            else
            {
                removeCmd = $"rm -f {OnBootDir}/{scriptName} && echo 'removed'";
            }

            var result = await RunCommandAsync(removeCmd, TimeSpan.FromMinutes(5));

            // Clear manual flag
            await using var db = CreateSiteDb();
            var setting = await db.PerfTweakSettings.FirstOrDefaultAsync(s => s.TweakId == tweakId);
            if (setting != null)
            {
                db.PerfTweakSettings.Remove(setting);
                await db.SaveChangesAsync();
            }

            var removed = result.output.Contains("removed");
            if (sfpPort != null)
                LogSfpResult("remove", sfpPort, removed, removed ? "Removed" : result.output);
            if (result.output.Contains("removed_needs_reboot"))
                return (removed, "Removed. Reboot your gateway to restore stock fan settings.");
            return (removed, removed ? "Removed" : result.output);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove tweak {TweakId}", tweakId);
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Removes one SFP port's patch, live. Boot script first, so a loader re-exec fails; then the
    /// running loader, so it cannot load or unload meanwhile; then the pppd hangup, which reads the
    /// no-pppd-hup flags before they go; then the port's hand-set flags (NO never writes them), and
    /// the global ones only once no SFP boot script is left. Then rmmod and the .ko. The loader log
    /// stays as .removed.log, with any rmmod error; the next Remove overwrites it.
    /// </summary>
    internal static string SfpRemoveCommand(SfpPort port)
    {
        var other = OtherSfpPort(port);
        var log = $"/var/log/{port.LogName}";
        return $"rm -f {OnBootDir}/{port.ScriptName} && " +
            $"{{ {StopSfpLoaderCommand(port)}{SfpPppdHangupCommand(port)}true; }} && " +
            $"rm -f {SfpModuleDir}/hold-{port.Iface} {SfpModuleDir}/no-pppd-hup-{port.Iface}; " +
            $"[ -f {OnBootDir}/{other.ScriptName} ] || rm -f {SfpModuleDir}/hold {SfpModuleDir}/no-pppd-hup; " +
            $"if lsmod | grep -q {port.ModuleName}; then rmmod {port.ModuleName} 2>> {log}.log; fi; " +
            $"rm -f {SfpModuleDir}/{port.ModuleName}.ko; " +
            $"[ ! -f {log}.log ] || mv -f {log}.log {log}.removed.log; " +
            "echo 'removed'";
    }

    public async Task SetManuallyDeployedAsync(string tweakId, bool isManual)
    {
        await using var db = CreateSiteDb();
        var setting = await db.PerfTweakSettings.FirstOrDefaultAsync(s => s.TweakId == tweakId);

        if (isManual)
        {
            if (setting == null)
            {
                setting = new PerfTweakSetting { TweakId = tweakId, IsManuallyDeployed = true };
                db.PerfTweakSettings.Add(setting);
            }
            else
            {
                setting.IsManuallyDeployed = true;
            }
        }
        else
        {
            if (setting != null)
            {
                db.PerfTweakSettings.Remove(setting);
            }
        }

        await db.SaveChangesAsync();
    }

    private async Task PersistDeployedStateAsync(string tweakId)
    {
        await using var db = CreateSiteDb();
        var existing = await db.PerfTweakSettings.FirstOrDefaultAsync(s => s.TweakId == tweakId);
        if (existing == null)
        {
            db.PerfTweakSettings.Add(new PerfTweakSetting { TweakId = tweakId, IsManuallyDeployed = false });
            await db.SaveChangesAsync();
        }
    }

    // TODO: depend on IUdmBootService directly instead of routing udm-boot install through
    // SqmDeploymentService. udm-boot is shared gateway boot infrastructure (see
    // NetworkOptimizer.Web.Services.Ssh.UdmBootService); this delegation chain
    // (PerfTweaks -> SQM -> UdmBootService) is incidental coupling.
    public async Task<(bool success, string message)> InstallUdmBootAsync()
    {
        return await _sqmDeployment.InstallUdmBootAsync();
    }

    internal static string? ReadEmbeddedResource(string fileName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(fileName, StringComparison.OrdinalIgnoreCase));

        if (resourceName == null) return null;

        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream == null) return null;

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n");
    }

    private static byte[]? ReadEmbeddedResourceBytes(string fileName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(fileName, StringComparison.OrdinalIgnoreCase));

        if (resourceName == null) return null;

        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream == null) return null;

        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    internal static Dictionary<string, string> ParseDelimitedOutput(string output)
    {
        var sections = new Dictionary<string, string>();
        var lines = output.Split('\n');
        string? currentKey = null;
        var currentValue = new List<string>();

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("---") && trimmed.EndsWith("---") && trimmed.Length > 6)
            {
                if (currentKey != null)
                    sections[currentKey] = string.Join("\n", currentValue);
                currentKey = trimmed.Trim('-');
                currentValue.Clear();
            }
            else if (currentKey != null)
            {
                currentValue.Add(line);
            }
        }

        if (currentKey != null)
            sections[currentKey] = string.Join("\n", currentValue);

        return sections;
    }

    internal static string GetSection(Dictionary<string, string> sections, string key)
        => sections.TryGetValue(key, out var value) ? value : "";

    private static string FormatHexRegister(string raw)
    {
        if (string.IsNullOrEmpty(raw) || !raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return raw;
        var hex = raw[2..].TrimStart('0');
        if (hex.Length == 0) hex = "0";
        return "0x" + hex;
    }

    /// <summary>
    /// PostgreSQL needs positive proof: the running app in PostgreSQL mode with the 14/apps cluster
    /// up and populated. MongoDB is a pre-11 Network or any other mode value. The rest is unknown.
    /// </summary>
    internal static DatabaseBackend ClassifyBackend(
        string networkVersion, string unifiActive, string dbMode, string pgAppsUnit, string pgNetworkTables)
    {
        if (dbMode == "postgresql" && unifiActive == "active" && pgAppsUnit == "active"
            && int.TryParse(pgNetworkTables, out var tables) && tables > 0)
            return DatabaseBackend.PostgreSql;

        var dot = networkVersion.IndexOf('.');
        if (dot > 0 && int.TryParse(networkVersion[..dot], out var major) && major < 11)
            return DatabaseBackend.MongoDb;
        if (dbMode.Length > 0 && dbMode != "postgresql")
            return DatabaseBackend.MongoDb;

        return DatabaseBackend.Indeterminate;
    }

    private static readonly TimeSpan BackupMaxAge = TimeSpan.FromHours(48);

    private static HealthCheckResult BackupHealth(bool configured, string completedAt, DateTime nowUtc, Func<DateTime, string>? formatTime)
    {
        if (!configured)
            return new("Backup", "Not configured", HealthCheckStatus.Warning);
        if (!DateTime.TryParse(completedAt, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at))
            return new("Backup", "Active, no completed backup yet", HealthCheckStatus.Warning);

        var when = formatTime?.Invoke(at) ?? $"{at:yyyy-MM-dd HH:mm} UTC";

        var value = $"Active, last backup {when}";
        return new("Backup", value, nowUtc - at > BackupMaxAge ? HealthCheckStatus.Warning : HealthCheckStatus.Ok);
    }

    private static readonly System.Text.RegularExpressions.Regex ResultField =
        new("""(\w+)=(?:"([^"]*)"|(\S+))""", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Parses the decommission script's last non-empty output line. A missing RESULT= line (timeout,
    /// lost session) or a nonzero exit is an error.
    /// </summary>
    internal static DecommissionResult ParseDecommissionResult(string output, bool exitedZero)
    {
        var last = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";
        if (!last.StartsWith("RESULT=", StringComparison.Ordinal))
            return new(false, null, null, 0, false, null, false, null, "The script ended without a RESULT line.", last);

        var f = new Dictionary<string, string>();
        foreach (System.Text.RegularExpressions.Match m in ResultField.Matches(last))
            f[m.Groups[1].Value] = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;

        var ok = f.GetValueOrDefault("RESULT") == "ok" && exitedZero;
        return new(
            ok,
            f.GetValueOrDefault("mode"),
            f.GetValueOrDefault("copied"),
            long.TryParse(f.GetValueOrDefault("bytes"), out var bytes) ? bytes : 0,
            f.GetValueOrDefault("unclean") == "1",
            f.GetValueOrDefault("cleanup"),
            f.GetValueOrDefault("noop") == "1",
            int.TryParse(f.GetValueOrDefault("step"), out var step) ? step : null,
            f.GetValueOrDefault("reason") ?? (ok ? null : "The script exited nonzero."),
            last);
    }

    /// <summary>User-facing warnings for a successful decommission result.</summary>
    internal static List<string> DecommissionWarnings(DecommissionResult r)
    {
        var warnings = new List<string>();
        if (r.Unclean)
            warnings.Add("The newest MongoDB copy was not shut down cleanly. It was kept, and MongoDB recovers it from its journal on the next start.");
        if (r.Cleanup == "incomplete")
            warnings.Add("Some old MongoDB copies could not be deleted. Check the gateway's syslog (tag mongodb-ssd-decommission).");
        return warnings;
    }

    private static string Tail(string output, int lines = 15) =>
        string.Join("\n", output.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).TakeLast(lines));

    private static string FormatLinkSpeed(string ethtoolSpeed)
    {
        var numeric = ethtoolSpeed.Replace("Mb/s", "").Trim();
        if (int.TryParse(numeric, out var mbps))
        {
            return mbps % 1000 == 0
                ? $"{mbps / 1000} Gbps"
                : $"{mbps / 1000.0:0.#} Gbps";
        }
        return ethtoolSpeed;
    }
}

/// <summary>The gateways Performance Tweaks supports, each identified by its firmware image.</summary>
public enum PerfTweaksGateway { UcgFiber, UcgMax, UxgFiber, UxgMax, Ux7 }

public class PerfTweaksStatus
{
    public bool UdmBootInstalled { get; set; }
    public bool UdmBootEnabled { get; set; }
    public string? GatewayModel { get; set; }
    /// <summary>The supported gateway its firmware image names, or null when it is not one.</summary>
    public PerfTweaksGateway? Gateway { get; set; }
    public bool IsSupportedGateway { get; set; }
    public string? FirmwareVersion { get; set; }
    public bool FirmwareSupported { get; set; }

    /// <summary>Verified firmware ceiling for this gateway's model, for the unsupported-firmware notice.</summary>
    public string? MaxSupportedFirmware { get; set; }

    /// <summary>The oldest verified firmware, set only when the gateway runs something older.</summary>
    public string? RequiredFirmware { get; set; }
    public bool SsdAvailable { get; set; }
    public string? SsdMountPath { get; set; }
    public bool SfpModuleAlreadyLoaded { get; set; }
    public bool SfpPort6ModuleAlreadyLoaded { get; set; }
    public bool SfpQcaSsdkMissing { get; set; }

    /// <summary>SFP tweak ids whose port carries a pppd PPPoE peer (the port or a VLAN on it).</summary>
    public HashSet<string> SfpPppoeTweakIds { get; } = new();

    /// <summary>
    /// SFP tweak ids whose loaded module predates v5 (no version parameter). Its unload restores a
    /// stale port bitmap and would drop the other port out of 2.5G, so the other port waits for it.
    /// </summary>
    public HashSet<string> SfpLegacyModuleLoaded { get; } = new();

    /// <summary>Which database the UniFi Network app runs on; picks the MongoDB or PostgreSQL SSD card.</summary>
    public DatabaseBackend DatabaseBackend { get; set; } = DatabaseBackend.Indeterminate;

    /// <summary>Installed UniFi Network package version, or null when it could not be read.</summary>
    public string? NetworkVersion { get; set; }

    /// <summary>A mongod process is up. Network 11 can start one on demand, so this is a detail only.</summary>
    public bool MongodRunning { get; set; }

    /// <summary>Databases in the 14/apps cluster besides unifi-network; null when psql gave no answer.</summary>
    public int? PgOtherDatabases { get; set; }

    /// <summary>Anything 06/07 left behind: hooks, cron, helper, bind mount, or SSD copies.</summary>
    public bool MongoArtifactsPresent { get; set; }

    /// <summary>This app decommissioned the MongoDB SSD tweak on this site's gateway.</summary>
    public bool MongoDecommissioned { get; set; }

    public string? Error { get; set; }
    public Dictionary<string, TweakDeploymentStatus> Tweaks { get; set; } = new();

    /// <summary>
    /// The gateway runs on PostgreSQL with the MongoDB SSD tweak still deployed and the PostgreSQL
    /// SSD tweak not deployed, so the new tweak replaces the old one.
    /// </summary>
    public bool PostgresReplacementAvailable =>
        DatabaseBackend == DatabaseBackend.PostgreSql
        && Tweaks.GetValueOrDefault("mongodb-ssd") is { } mongo && (mongo.BootScriptDeployed || mongo.RuntimeDetected)
        && Tweaks.GetValueOrDefault("postgresql-ssd")?.BootScriptDeployed != true;
}

/// <summary>The database the UniFi Network app runs on.</summary>
public enum DatabaseBackend
{
    /// <summary>Network is upgrading, stopped on Network 11, or PostgreSQL did not answer.</summary>
    Indeterminate,
    MongoDb,
    PostgreSql
}

/// <summary>The last line of mongodb-ssd-decommission.sh, parsed.</summary>
public sealed record DecommissionResult(
    bool Ok, string? Mode, string? Copied, long Bytes, bool Unclean, string? Cleanup, bool Noop,
    int? Step, string? Reason, string Line);

public class TweakDeploymentStatus
{
    public string Id { get; set; } = "";
    public bool BootScriptDeployed { get; set; }
    public bool RuntimeDetected { get; set; }
    public bool IsActive { get; set; }
    public bool IsManuallyDeployed { get; set; }
    public bool ScriptOutdated { get; set; }
    public string? IssueDescription { get; set; }
    public List<HealthCheckResult> HealthChecks { get; set; } = new();
}

public record HealthCheckResult(string Label, string Value, HealthCheckStatus Status);

public enum HealthCheckStatus { Ok, Warning, Error }
