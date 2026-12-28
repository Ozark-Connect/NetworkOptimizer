#!/bin/bash
# 08-postgresql-ssd-offload.sh: Bind-mount the UniFi Network PostgreSQL data
# directory from the NVMe SSD to move its writes off the eMMC
#
# Late boot binding and availability-first missing-SSD fallback can expose
# stale eMMC data. See docs/postgresql-ssd-offload.md for recovery.
#
# UniFi Network 11.0.81+ migrates from MongoDB to PostgreSQL. The database
# lives in the UniFi OS "apps" PostgreSQL cluster (port 5434), defined in
# /etc/default/postgresql/14-apps (18-apps on a firmware that moves to
# PostgreSQL 18, with 18 in each path below), with this layout on the eMMC:
#
#   /data/postgresql/14/apps/.configured   marker read by pg-cluster-setup
#   /data/postgresql/14/apps/conf/         cluster config (symlinked from /etc/postgresql/14/apps)
#   /data/postgresql/14/apps/data/         PGDATA, incl. pg_wal (the write load)
#
# This script bind-mounts only data/. The cluster dir itself must stay on the
# eMMC: /sbin/pg-cluster-setup runs `rm -rf` on it and re-runs initdb if
# .configured or any conf file is missing, so a bind mount over the whole
# cluster dir that came up without those files would wipe the SSD copy.
#
# This is the PostgreSQL counterpart of 06-mongodb-ssd-offload.sh.
# With no SSD authority marker, failures before application writes on SSD
# recover to eMMC. An unavailable SSD leaves an unmounted eMMC copy running;
# when SSD returns, its marked copy is rebound, hiding fallback eMMC writes.
# Failures before the script stops the stack change no services: Network
# keeps running, the marker is kept, and the next run retries. Failures
# after the stop, with SSD authority, leave the stack stopped for recovery.
# An existing, verified bind exits before any database check, so a rerun
# on an offloaded gateway never stops services.
#
# Which copy is current: unlike 06, this script does NOT compare file mtimes.
# postgresql@<generation>-apps starts on the eMMC copy at every boot, before udm-boot
# runs this script, and PostgreSQL rewrites global/pg_control on startup. So
# the eMMC copy always looks newer, and an mtime check would overwrite the
# SSD data with the eMMC snapshot on every reboot. Instead, a marker file
# ($MARKER) records that the SSD copy is authoritative:
#   - Persisted before starting PostgreSQL on the SSD copy.
#   - Removed only on checked first-migration rollback or explicit revert.
#   - Marker present + SSD copy present: bind the SSD copy, no copy.
#   - Marker absent + SSD copy present: the eMMC copy is current. Move the
#     SSD copy aside (never deleted) and re-migrate.
#
# PostgreSQL generations: the Network app (11.1.65+) already prepares a
# PostgreSQL 18 apps cluster ("18-apps") next to 14-apps, and UniFi OS ships
# /etc/default/postgresql/<generation>-apps only for the generation it runs.
# UniFi OS moved its core cluster from 9.6 to 14 with a oneshot that runs at
# boot, before the cluster starts, and deletes the old data afterward. If the
# apps cluster moves the same way, the upgrade runs before this script and
# reads the eMMC copy, not the SSD copy. So:
#   - After every verified bind, this script installs a systemd unit whose
#     stop, at shutdown, copies the SSD copy back over the eMMC copy and
#     writes a stamp ($STATE_DIR/<cluster>.emmc-synced). The stamp is removed
#     before PostgreSQL starts on the SSD, so it exists only while the eMMC
#     copy equals the SSD copy.
#   - When the firmware defines a newer generation than the one the marker
#     names, the stamp decides: present, the upgrade read current data, so the
#     old SSD copy is moved aside and the new cluster is offloaded; absent,
#     with an intact old SSD copy, this script first loads that copy's data
#     into the new cluster. A damaged old copy changes nothing and logs an
#     error for manual recovery.

# ─── Configuration ───
SUPPORTED_GENERATIONS="14 18"        # PostgreSQL generations of the apps cluster, oldest first
NETWORK_DB="unifi-network"           # Network app database; its presence gates the offload
MAX_WAIT=60                          # Seconds to wait for the SSD mount and for PostgreSQL
UPGRADE_WAIT=1800                    # Seconds to wait for the firmware to upgrade the cluster to a new generation
STATE_DIR="/data/unifi-pg-ssd"       # eMMC, outside the Ubiquiti-managed /data/postgresql tree
SYNC_UNIT="unifi-pg-ssd-sync.service"
SYNC_UNIT_FILE="/etc/systemd/system/$SYNC_UNIT"
SYNC_HELPER="$STATE_DIR/shutdown-sync.sh"

LOG_TAG="postgresql-ssd-offload"

log() {
    echo "$(date '+%Y-%m-%d %H:%M:%S') [$LOG_TAG] $1"
    logger -t "$LOG_TAG" "$1"
}

fail() {
    log "ERROR: $1"
    exit 1
}

clear_marker() {
    rm -f -- "$MARKER" && sync -f "$STATE_DIR"
}

if [ "$#" -ne 0 ]; then
    fail "No arguments are supported (including --dry-run). Nothing changed."
fi
if [ "$EUID" -ne 0 ]; then
    fail "Run as root."
fi
if [ "${BASH_SOURCE[0]}" != "$0" ]; then
    fail "Execute this script with Bash; do not source it. Boot hooks must be executable."
fi

# ─── Model check ───
# Same rule as 06-mongodb-ssd-offload.sh: UCG-Fiber and UCG-Max only. See
# that script for the rationale and the accepted shortname forms.
SHORTNAME=$(ubnt-device-info model_short 2>/dev/null)
if [ -z "$SHORTNAME" ] && [ -r /proc/ubnthal/system.info ]; then
    SHORTNAME=$(grep -i '^shortname=' /proc/ubnthal/system.info | cut -d= -f2-)
fi
case "$(echo "$SHORTNAME" | tr '[:upper:]' '[:lower:]')" in
    ucg-fiber|ucgf|ucgfiber|ucg-max|ucgmax)
        : # supported, proceed
        ;;
    *)
        log "Not running: this script supports UCG-Fiber and UCG-Max only. Detected: ${SHORTNAME:-unknown}."
        exit 0
        ;;
esac

command -v flock >/dev/null || fail "Required command not found: flock."
exec 9>/run/postgresql-ssd-offload.lock || fail "Cannot open the run lock."
flock -n 9 || fail "Another database operation holds the lock. No services changed; retry manually after it finishes. This is not a boot interlock."

marker_exists() {
    [ -e "$1" ] || [ -L "$1" ]
}

# ─── Cluster generation ───
# The firmware defines the apps cluster only for the generation it runs.
PG_GEN=""
for g in $SUPPORTED_GENERATIONS; do
    [ -e "/etc/default/postgresql/$g-apps" ] || continue
    [ -z "$PG_GEN" ] || fail "Both /etc/default/postgresql/$PG_GEN-apps and $g-apps exist. Only one apps cluster generation is supported."
    PG_GEN=$g
done
if [ -z "$PG_GEN" ]; then
    for g in $SUPPORTED_GENERATIONS; do
        if marker_exists "$STATE_DIR/$g-apps.ssd-active"; then
            fail "/etc/default/postgresql/$g-apps missing while SSD is authoritative."
        fi
    done
    log "Not running: no /etc/default/postgresql/<generation>-apps. This firmware has no apps PostgreSQL cluster."
    exit 0
fi
PG_CLUSTER="$PG_GEN-apps"
MARKER="$STATE_DIR/$PG_CLUSTER.ssd-active"
SYNC_STAMP="$STATE_DIR/$PG_CLUSTER.emmc-synced"
PG_UNIT="postgresql@$PG_CLUSTER.service"

# A marker for another generation means the firmware changed generations
# since the last offload. Only an upgrade is handled.
OLD_GEN=""
for g in $SUPPORTED_GENERATIONS; do
    [ "$g" != "$PG_GEN" ] || continue
    marker_exists "$STATE_DIR/$g-apps.ssd-active" || continue
    if [ "$g" -gt "$PG_GEN" ]; then
        fail "SSD authority marker for $g-apps, but this firmware runs $PG_CLUSTER. A downgrade across PostgreSQL generations needs manual recovery. No services changed."
    fi
    [ -z "$OLD_GEN" ] || fail "SSD authority markers for more than one older generation. Manual recovery required."
    OLD_GEN=$g
done
if [ -n "$OLD_GEN" ] && marker_exists "$MARKER"; then
    fail "SSD authority markers for both $OLD_GEN-apps and $PG_CLUSTER. Manual recovery required. No services changed."
fi

SSD_AUTHORITATIVE=false
if [ -e "$MARKER" ] || [ -L "$MARKER" ]; then
    SSD_AUTHORITATIVE=true
fi
STOPPING=false
ALLOW_EMMC_RECOVERY=true
if [ "$SSD_AUTHORITATIVE" = true ]; then
    ALLOW_EMMC_RECOVERY=false
fi
RESTART_UNITS="unifi.service"
TMP_DIR=""
MARKER_TMP=""
HEAL_SERVER=""
HEAL_UNITS_STOPPED=""
MOUNT_ATTEMPTED=false

wait_postmaster_exit() {
    local waited=0
    while postmaster_running; do
        [ "$waited" -lt 30 ] || return 1
        sleep 1
        waited=$((waited + 1))
    done
    case "$(systemctl is-active "$PG_UNIT")" in
        inactive|failed) return 0 ;;
        *) return 1 ;;
    esac
}

stop_stack() {
    local u
    for u in $RESTART_UNITS; do
        systemctl stop "$u" || return 1
    done
    systemctl stop "$PG_UNIT" && wait_postmaster_exit
}

bind_matches() {
    local source target
    mountpoint -q "$PG_DATA" || return 1
    source=$(stat -c '%d:%i' "$SSD_PG_DIR") || return 1
    target=$(stat -c '%d:%i' "$PG_DATA") || return 1
    [ "$source" = "$target" ]
}

restart_units() {
    local u
    for u in "$@"; do
        systemctl start "$u" || return 1
        systemctl is-active --quiet "$u" || return 1
    done
}

restart_apps() {
    # shellcheck disable=SC2086
    restart_units $RESTART_UNITS
}

recover() {
    local status=$?
    trap - EXIT
    trap '' INT TERM
    if [ "$status" -ne 0 ]; then
        if [ "$STOPPING" = true ]; then
            log "Recovering after a failed or interrupted offload."
            if ! stop_stack; then
                log "ERROR: Cannot confirm the stack stopped. No unmount or restart attempted; manual recovery required."
                ALLOW_EMMC_RECOVERY=false
            elif [ "$ALLOW_EMMC_RECOVERY" = false ]; then
                log "ERROR: SSD authority retained; stack left stopped. Do not start stale eMMC data. Manual recovery required."
            elif [ "$MOUNT_ATTEMPTED" = true ] && mountpoint -q "$PG_DATA"; then
                if ! bind_matches || ! umount "$PG_DATA"; then
                    log "ERROR: Cannot safely unmount PGDATA. Marker retained; stack left stopped. Manual recovery required."
                    ALLOW_EMMC_RECOVERY=false
                fi
            fi
            if [ "$ALLOW_EMMC_RECOVERY" = true ]; then
                if clear_marker && systemctl start "$PG_UNIT" && wait_pg && check_pg && restart_apps; then
                    log "First-migration rollback complete. PostgreSQL and applications are back on eMMC."
                else
                    log "ERROR: eMMC recovery failed. Stopping the stack; manual recovery required."
                    stop_stack || log "ERROR: Could not confirm the recovery stack stopped."
                fi
            fi
        elif [ "$SSD_AUTHORITATIVE" = true ]; then
            log "Services left unchanged. SSD authority retained; the next run retries the bind."
        fi
    fi
    if [ -n "$HEAL_SERVER" ]; then
        stop_heal_server || log "ERROR: Could not stop the temporary PostgreSQL server on $HEAL_SERVER."
    fi
    if [ -n "$HEAL_UNITS_STOPPED" ]; then
        restart_units $HEAL_UNITS_STOPPED || log "ERROR: Could not restart $HEAL_UNITS_STOPPED."
    fi
    if [ -n "$TMP_DIR" ]; then
        rm -rf -- "$TMP_DIR" || log "ERROR: Could not remove temporary copy $TMP_DIR."
    fi
    if [ -n "$MARKER_TMP" ]; then
        rm -f -- "$MARKER_TMP" || log "ERROR: Could not remove temporary marker $MARKER_TMP."
    fi
    exit "$status"
}
trap recover EXIT
trap 'fail "Interrupted."' INT TERM

for command in sync mktemp mountpoint findmnt pg_isready runuser psql timeout; do
    command -v "$command" >/dev/null || fail "Required command not found: $command."
done

# ─── Cluster layout ───
# Read the cluster definition the firmware ships, instead of hardcoding
# paths, so a firmware change to the layout fails closed below.
PG_ENV="/etc/default/postgresql/$PG_CLUSTER"
if [ ! -r "$PG_ENV" ]; then
    [ "$SSD_AUTHORITATIVE" = false ] || fail "$PG_ENV missing while SSD is authoritative."
    log "Not running: $PG_ENV not found. This firmware has no $PG_CLUSTER PostgreSQL cluster."
    exit 0
fi
# shellcheck disable=SC1090
. "$PG_ENV" || fail "Cannot read $PG_ENV."

if [ "${PG_VERSION:-}" != "$PG_GEN" ] || [ "${CLUSTER_NAME:-}" != apps ] || \
   [ "${DIR:-}" != "/data/postgresql/$PG_GEN/apps" ] || [ "${CLUSTER_PORT:-}" != 5434 ]; then
    fail "Unexpected $PG_ENV layout. Only PostgreSQL $PG_GEN/apps at port 5434 is supported."
fi
PG_CLUSTER_DIR="$DIR"
PG_DATA="$DIR/data"
PG_SOCKET_DIR="/var/run/postgresql"

# ─── Detect the SSD mount ───
# Same detection as 06-mongodb-ssd-offload.sh.
detect_ssd_mount() {
    if mountpoint -q /volume1 2>/dev/null; then
        SSD_MOUNT=/volume1
        return 0
    fi
    local d mp
    for d in /volume/*/; do
        [ -d "$d" ] || continue
        mp="${d%/}"
        if mountpoint -q "$mp" 2>/dev/null; then
            SSD_MOUNT="$mp"
            return 0
        fi
    done
    local t
    t=$(findmnt -no TARGET /dev/md3 2>/dev/null | head -1)
    if [ -n "$t" ]; then
        SSD_MOUNT="$t"
        return 0
    fi
    return 1
}

# Marker and stamp files hold one line: "<UTC time> <SSD PGDATA path>".
read_state_file() {
    STATE_TIME=""
    STATE_SOURCE=""
    [ -f "$1" ] && [ ! -L "$1" ] || return 1
    read -r STATE_TIME STATE_SOURCE < "$1" || return 1
    [ -n "$STATE_TIME" ] && [ -n "$STATE_SOURCE" ]
}

read_marker_source() {
    read_state_file "$MARKER" || return 1
    MARKER_TIME=$STATE_TIME
    MARKER_SOURCE=$STATE_SOURCE
}

clear_sync_stamp() {
    rm -f -- "$SYNC_STAMP" && sync -f "$STATE_DIR"
}

# ─── Shutdown sync ───
# A unit with no start action whose stop runs the helper. At shutdown it stops
# after $PG_UNIT (Before=) and before the SSD and PGDATA mounts
# (RequiresMountsFor=). The helper refuses to copy while the cluster runs, so a
# stop at any other time (a manual stop, the SSD volume going away) only logs.
# /etc does not survive a firmware upgrade, so this runs after every verified
# bind, which every boot reaches.
write_sync_helper() {
    cat <<'HELPER_EOF'
#!/bin/bash
# shutdown-sync.sh: installed by 08-postgresql-ssd-offload.sh. Runs as the stop
# action of unifi-pg-ssd-sync.service at shutdown, after the apps cluster has
# stopped and before the SSD unmounts. Copies the SSD PGDATA over the eMMC
# PGDATA, so a firmware that upgrades the cluster at the next boot, before 08
# runs, upgrades current data. Writes <cluster>.emmc-synced on success.
# See docs/postgresql-ssd-offload.md.
STATE_DIR="/data/unifi-pg-ssd"
LOG_TAG="postgresql-ssd-sync"
export PATH="${PATH:-/usr/bin:/bin}:/usr/sbin:/sbin"

log() {
    echo "$(date '+%Y-%m-%d %H:%M:%S') [$LOG_TAG] $1"
    logger -t "$LOG_TAG" "$1"
}

skip() {
    log "Not synced: $1 The eMMC copy keeps its older data."
    exit 0
}

[ "$#" -eq 3 ] || skip "Expected <cluster> <PGDATA> <SSD PGDATA>."
CLUSTER=$1
PG_DATA=$2
SSD_PG_DIR=$3
MARKER="$STATE_DIR/$CLUSTER.ssd-active"
STAMP="$STATE_DIR/$CLUSTER.emmc-synced"

exec 9>/run/postgresql-ssd-offload.lock || skip "Cannot open the run lock."
# 30 s lock + 250 s copy stays inside TimeoutStopSec=300.
flock -w 30 9 || skip "Another database operation holds the lock."
[ -f "$MARKER" ] && [ ! -L "$MARKER" ] || skip "No SSD authority marker for $CLUSTER."
read -r _ source < "$MARKER" || skip "Cannot read $MARKER."
[ "$source" = "$SSD_PG_DIR" ] || skip "The marker names '$source', not $SSD_PG_DIR."
case "$(systemctl is-active "postgresql@$CLUSTER.service")" in
    inactive|failed) ;;
    *) skip "postgresql@$CLUSTER.service is still running." ;;
esac
[ ! -e "$SSD_PG_DIR/postmaster.pid" ] || skip "postmaster.pid is present: the cluster did not stop cleanly."
[ -f "$SSD_PG_DIR/global/pg_control" ] || skip "The SSD copy has no global/pg_control."
mountpoint -q "$PG_DATA" || skip "PGDATA is not mounted."
[ "$(stat -c '%d:%i' "$PG_DATA")" = "$(stat -c '%d:%i' "$SSD_PG_DIR")" ] || skip "PGDATA is not bound to $SSD_PG_DIR."

# The stamp goes first: from here the eMMC copy no longer equals the SSD copy.
rm -f -- "$STAMP" && sync -f "$STATE_DIR" || skip "Cannot clear $STAMP."
umount "$PG_DATA" || skip "Cannot unmount PGDATA."
! mountpoint -q "$PG_DATA" || skip "PGDATA is still mounted."
[ "$(stat -c %d "$PG_DATA")" != "$(stat -c %d "$SSD_PG_DIR")" ] || skip "PGDATA is on the SSD filesystem."
[ -f "$PG_DATA/PG_VERSION" ] || skip "The eMMC PGDATA has no PG_VERSION."
[ "$(cat "$PG_DATA/PG_VERSION")" = "$(cat "$SSD_PG_DIR/PG_VERSION")" ] || skip "The eMMC and SSD copies are different PostgreSQL versions."

# Copy into a new directory, then swap it in, so the eMMC copy is never half
# updated. A failure leaves the previous eMMC copy in place.
need=$(du -sk "$SSD_PG_DIR" | cut -f1)
avail=$(df -Pk "$(dirname "$PG_DATA")" | awk 'NR == 2 { print $4 }')
[ -n "$need" ] && [ -n "$avail" ] && [ "$avail" -gt $((need + need / 10 + 65536)) ] || \
    skip "Not enough eMMC space for a second copy (${need:-?} KiB needed, ${avail:-?} KiB free)."
for old in "$PG_DATA".sync-*; do
    [ -e "$old" ] && rm -rf -- "$old"
done
start=$SECONDS
NEW_DATA="$PG_DATA.sync-new"
OLD_DATA="$PG_DATA.sync-old"
if ! mkdir "$NEW_DATA" || ! timeout --kill-after=10s 240s cp -a -- "$SSD_PG_DIR"/. "$NEW_DATA"/ || \
   ! chown --reference="$SSD_PG_DIR" "$NEW_DATA" || ! chmod 0700 "$NEW_DATA" || ! sync -f "$NEW_DATA"; then
    rm -rf -- "$NEW_DATA"
    log "ERROR: Copy to the eMMC failed. The eMMC copy keeps its older data; the SSD copy is unchanged. No stamp written."
    exit 0
fi
if ! mv -T "$PG_DATA" "$OLD_DATA"; then
    rm -rf -- "$NEW_DATA"
    log "ERROR: Cannot move the old eMMC copy aside. No stamp written."
    exit 0
fi
if ! mv -T "$NEW_DATA" "$PG_DATA"; then
    mv -T "$OLD_DATA" "$PG_DATA"
    log "ERROR: Cannot swap in the new eMMC copy. The old copy is back in place. No stamp written."
    exit 0
fi
rm -rf -- "$OLD_DATA"
if ! sync -f "$(dirname "$PG_DATA")"; then
    log "ERROR: Cannot persist the eMMC copy. No stamp written."
    exit 0
fi
tmp=$(mktemp "$STAMP.tmp.XXXXXX") || { log "ERROR: Cannot create $STAMP."; exit 0; }
if printf '%s %s\n' "$(date -u '+%Y-%m-%dT%H:%M:%SZ')" "$SSD_PG_DIR" > "$tmp" && sync -f "$tmp" && \
   mv -T "$tmp" "$STAMP" && sync -f "$STATE_DIR"; then
    log "Synced $SSD_PG_DIR to the eMMC copy in $((SECONDS - start)) s."
else
    rm -f -- "$tmp"
    log "ERROR: Cannot write $STAMP."
fi
exit 0
HELPER_EOF
}

write_sync_unit() {
    cat <<UNIT_EOF
# Installed by 08-postgresql-ssd-offload.sh at every boot. Not enabled: 08 starts it.
[Unit]
Description=Copy the SSD apps PostgreSQL data to the eMMC at shutdown (08-postgresql-ssd-offload.sh)
Before=$PG_UNIT
RequiresMountsFor=$SSD_MOUNT $PG_DATA

[Service]
Type=oneshot
RemainAfterExit=yes
ExecStart=/bin/true
ExecStop=$SYNC_HELPER $PG_CLUSTER $PG_DATA $SSD_PG_DIR
TimeoutStopSec=300
UNIT_EOF
}

install_sync_unit() {
    local tmp
    tmp=$(mktemp "$SYNC_HELPER.tmp.XXXXXX") || return 1
    if ! write_sync_helper > "$tmp" || ! chmod 0700 "$tmp" || ! sync -f "$tmp" || ! mv -T "$tmp" "$SYNC_HELPER"; then
        rm -f -- "$tmp"
        return 1
    fi
    # Stage outside /etc/systemd/system so a daemon-reload never sees a temp file.
    tmp=$(mktemp /run/unifi-pg-ssd-sync.XXXXXX) || return 1
    if ! write_sync_unit > "$tmp" || ! chmod 0644 "$tmp" || ! mv -f "$tmp" "$SYNC_UNIT_FILE"; then
        rm -f -- "$tmp"
        return 1
    fi
    systemctl daemon-reload || return 1
    systemctl start "$SYNC_UNIT" || return 1
    systemctl is-active --quiet "$SYNC_UNIT"
}

# ─── PostgreSQL generation change ───
# The firmware runs $PG_CLUSTER, but the marker names the older generation's
# SSD copy. A stamp from the shutdown sync for that copy proves the firmware
# upgraded current data. Without it, the new cluster may hold the eMMC data
# from before the offload, and the old SSD copy decides what happens. That
# copy can only be read once the SSD is mounted, which at boot can be later
# than this script starts, so classify_generation_change runs after the wait
# for the SSD mount.
HANDOVER=false
HEAL=false
if [ -n "$OLD_GEN" ]; then
    OLD_CLUSTER="$OLD_GEN-apps"
    OLD_MARKER="$STATE_DIR/$OLD_CLUSTER.ssd-active"
    OLD_STAMP="$STATE_DIR/$OLD_CLUSTER.emmc-synced"
    read_state_file "$OLD_MARKER" || fail "Invalid SSD authority marker $OLD_MARKER. Manual recovery required. No services changed."
    OLD_SSD_DIR=$STATE_SOURCE
fi

classify_generation_change() {
    # Checked before anything is loaded or moved.
    [ "$OLD_SSD_DIR" = "$SSD_MOUNT/postgresql-$OLD_CLUSTER" ] || fail "The $OLD_CLUSTER marker names '$OLD_SSD_DIR', expected $SSD_MOUNT/postgresql-$OLD_CLUSTER. No services changed."
    if mountpoint -q "/data/postgresql/$OLD_GEN/apps/data"; then
        fail "/data/postgresql/$OLD_GEN/apps/data is still mounted. No services changed."
    fi
    if read_state_file "$OLD_STAMP" && [ "$STATE_SOURCE" = "$OLD_SSD_DIR" ]; then
        HANDOVER=true
        log "UniFi OS moved the apps cluster from PostgreSQL $OLD_GEN to $PG_GEN. The eMMC copy was synced from the SSD at shutdown ($STATE_TIME), so $PG_CLUSTER was built from current data."
    elif [ -d "$OLD_SSD_DIR" ] && [ ! -L "$OLD_SSD_DIR" ] && [ -z "$(ls -A -- "$OLD_SSD_DIR")" ]; then
        # An upgrade that ran while the old cluster was bound (a package
        # install, not a boot) read the SSD copy, then emptied it through the
        # bind when it deleted the old data. $PG_CLUSTER was built from
        # current data. Damage to the SSD would leave files, not an empty dir.
        HANDOVER=true
        log "UniFi OS moved the apps cluster from PostgreSQL $OLD_GEN to $PG_GEN while the SSD copy was bound: the upgrade emptied $OLD_SSD_DIR after reading it, so $PG_CLUSTER was built from current data."
    elif [ -f "$OLD_SSD_DIR/global/pg_control" ] && [ "$(cat "$OLD_SSD_DIR/PG_VERSION" 2>/dev/null)" = "$OLD_GEN" ]; then
        # The eMMC copy was not synced at the last shutdown, so $PG_CLUSTER
        # may hold the data from before the offload. The SSD copy is current.
        # Load it into $PG_CLUSTER before the handover (heal_new_cluster).
        HEAL=true
        HANDOVER=true
        log "UniFi OS moved the apps cluster from PostgreSQL $OLD_GEN to $PG_GEN, but the eMMC copy was not synced from the SSD at the last shutdown. $PG_CLUSTER may hold data from before the SSD offload. Loading the current data from the SSD into $PG_CLUSTER."
    else
        fail "UniFi OS moved the apps cluster from PostgreSQL $OLD_GEN to $PG_GEN, but the eMMC copy was not synced from the SSD at the last shutdown, and the SSD copy at $OLD_SSD_DIR is not a PostgreSQL $OLD_GEN data directory. $PG_CLUSTER may hold data from before the SSD offload. No services changed. See docs/postgresql-ssd-offload.md, PostgreSQL generation change."
    fi
}

# ─── Already offloaded ───
# Verify the bind and the marker, then exit before the database gate.
# Network is running on the mounted copy, so a failure here only logs:
# SSD_AUTHORITATIVE stays as the marker set it and no service is stopped.
if mountpoint -q "$PG_DATA"; then
    ALLOW_EMMC_RECOVERY=false
    detect_ssd_mount || fail "PGDATA is mounted, but no SSD mount was found."
    SSD_PG_DIR="$SSD_MOUNT/postgresql-$PG_CLUSTER"
    read_marker_source || fail "PGDATA is mounted, but the authority marker is missing or invalid."
    [ "$MARKER_SOURCE" = "$SSD_PG_DIR" ] || fail "Marker identifies '$MARKER_SOURCE', expected $SSD_PG_DIR."
    bind_matches || fail "PGDATA is mounted from an unexpected source."
    # PostgreSQL may be writing to the SSD: the eMMC copy is not current.
    clear_sync_stamp || fail "Cannot clear $SYNC_STAMP."
    install_sync_unit || fail "Verified SSD bind mount and authority marker, but cannot install $SYNC_UNIT. The eMMC copy will not be synced at shutdown."
    log "Verified SSD bind mount and authority marker. Shutdown sync installed. Nothing else to do."
    exit 0
fi

# UniFi OS 6.2 upgrades the apps cluster in a oneshot that unifi.service pulls
# in, after unifi-core. udm-boot starts before that, so this script waits for
# the upgrade. An exit here would leave Network on the eMMC with backups paused
# until the next boot, and without a stamp that boot would load the old SSD
# copy over everything written since.
if [ -n "$OLD_GEN" ] && [ ! -e "$PG_CLUSTER_DIR/.configured" ]; then
    UPGRADE_UNIT="postgresql-cluster-$PG_CLUSTER-upgrade.service"
    log "Waiting for UniFi OS to upgrade the apps cluster from PostgreSQL $OLD_GEN to $PG_GEN (up to ${UPGRADE_WAIT}s)."
    deadline=$((SECONDS + UPGRADE_WAIT))
    while [ ! -e "$PG_CLUSTER_DIR/.configured" ]; do
        if systemctl is-failed --quiet "$UPGRADE_UNIT"; then
            fail "$UPGRADE_UNIT failed. UniFi OS keeps PostgreSQL $OLD_GEN on the eMMC copy and tries again at the next boot. The $OLD_CLUSTER marker and SSD copy are kept. No services changed."
        fi
        [ "$SECONDS" -lt "$deadline" ] || fail "$PG_CLUSTER is not ready after ${UPGRADE_WAIT}s. The $OLD_CLUSTER marker and SSD copy are kept. No services changed. Run this script again after the upgrade finishes."
        sleep 2
    done
    log "The upgrade to PostgreSQL $PG_GEN is complete."
fi

if [ ! -e "$PG_CLUSTER_DIR/.configured" ] || [ ! -f "$PG_DATA/PG_VERSION" ] || [ -L "$PG_DATA" ]; then
    [ "$SSD_AUTHORITATIVE" = false ] || fail "Authoritative cluster is not initialized at $PG_CLUSTER_DIR."
    log "Not running: cluster $PG_CLUSTER is not initialized at $PG_CLUSTER_DIR. Nothing to offload."
    exit 0
fi
[ "$(cat "$PG_DATA/PG_VERSION")" = "$PG_VERSION" ] || fail "PGDATA version does not match $PG_VERSION."

# The config must point PostgreSQL at the PGDATA we are about to bind-mount.
CONF_DATA_DIR=$(sed -n "s/^[[:space:]]*data_directory[[:space:]]*=[[:space:]]*'\([^']*\)'.*/\1/p" \
    "$PG_CLUSTER_DIR/conf/postgresql.conf" 2>/dev/null | tail -1)
if [ "$CONF_DATA_DIR" != "$PG_DATA" ]; then
    fail "postgresql.conf data_directory is '${CONF_DATA_DIR:-unset}', expected '$PG_DATA'."
fi

pg_ready() {
    timeout --kill-after=2s 2s pg_isready -t 1 -q -h "$PG_SOCKET_DIR" -p "$CLUSTER_PORT" >/dev/null 2>&1
}

pg_query() {
    timeout --kill-after=2s 15s runuser -u postgres -- psql -X -w -v ON_ERROR_STOP=1 -h "$PG_SOCKET_DIR" -p "$CLUSTER_PORT" -d postgres -Atc "$1"
}

wait_pg() {
    local waited=0
    local deadline=$((SECONDS + MAX_WAIT))
    # The socket can accept connections before the forking unit becomes active.
    until pg_ready && systemctl is-active --quiet "$PG_UNIT"; do
        [ "$waited" -lt "$MAX_WAIT" ] && [ "$SECONDS" -lt "$deadline" ] || return 1
        sleep 2
        waited=$((waited + 2))
    done
}

check_pg() {
    local data
    systemctl is-active --quiet "$PG_UNIT" || return 1
    data=$(pg_query "SHOW data_directory") || return 1
    [ "$data" = "$PG_DATA" ]
}

# A postmaster for this PGDATA is running if postmaster.pid exists and its
# first line is a live PID.
postmaster_running() {
    local pid
    [ -f "$PG_DATA/postmaster.pid" ] || return 1
    pid=$(head -1 "$PG_DATA/postmaster.pid") || return 0
    [[ "$pid" =~ ^[1-9][0-9]*$ ]] || return 0
    kill -0 "$pid" 2>/dev/null
}

# ─── Gate: is the Network app on PostgreSQL, and is the cluster ours alone? ───
# The database list needs a running cluster. During manual recovery it may
# still be starting, so wait for it.
wait_pg || fail "$PG_UNIT not active and accepting connections after ${MAX_WAIT}s. PostgreSQL stays on eMMC for now."
check_pg || fail "Running cluster does not match $PG_DATA."

if ! DATABASES=$(pg_query "SELECT datname FROM pg_database WHERE datname NOT IN ('postgres','template0','template1') ORDER BY 1"); then
    fail "Could not list databases in cluster $PG_CLUSTER."
fi
if ! echo "$DATABASES" | grep -qx "$NETWORK_DB"; then
    [ "$SSD_AUTHORITATIVE" = false ] || fail "Authoritative cluster no longer contains '$NETWORK_DB'."
    log "Not running: no '$NETWORK_DB' database in cluster $PG_CLUSTER. The Network app is not on PostgreSQL yet."
    exit 0
fi
# The apps cluster is named for sharing. Stopping it interrupts every app
# that uses it, and this script only knows how to restart the Network app's
# stack. Refuse if any other database is present.
OTHER_DBS=$(echo "$DATABASES" | grep -vx "$NETWORK_DB" | tr '\n' ' ')
if [ -n "${OTHER_DBS// /}" ]; then
    fail "Cluster $PG_CLUSTER also holds other databases (${OTHER_DBS% }). Shared clusters are not supported."
fi

# ─── Wait for the SSD mount ───
waited=0
while ! detect_ssd_mount; do
    if [ "$waited" -ge "$MAX_WAIT" ]; then
        if [ "$SSD_AUTHORITATIVE" = true ]; then
            log "WARNING: SSD unavailable after ${MAX_WAIT}s. Leaving Network on potentially stale eMMC data; newer SSD settings/history are unavailable. SSD authority retained: when SSD returns, rebinding will hide writes made on eMMC during fallback. This is availability fallback, not lossless recovery."
        elif [ -n "$OLD_GEN" ]; then
            log "WARNING: SSD unavailable after ${MAX_WAIT}s. UniFi OS moved the apps cluster from PostgreSQL $OLD_GEN to $PG_GEN, and the $OLD_CLUSTER SSD copy cannot be read. $PG_CLUSTER stays on eMMC and may hold data from before the SSD offload. The $OLD_CLUSTER marker is kept; the next run retries."
        else
            log "WARNING: No SSD mount found after ${MAX_WAIT}s. Initial migration skipped; PostgreSQL remains on eMMC."
        fi
        exit 0
    fi
    sleep 2
    waited=$((waited + 2))
done

SSD_PG_DIR="$SSD_MOUNT/postgresql-$PG_CLUSTER"
log "SSD mount: $SSD_MOUNT"
if [ -n "$OLD_GEN" ]; then
    classify_generation_change
fi

# ─── Heal the new cluster from the old SSD copy ───
# Reached only when the firmware built $PG_CLUSTER from an eMMC copy that was
# not synced at the last shutdown. The current data is the old generation's
# SSD copy. Dump it with a temporary PostgreSQL $OLD_GEN server on a copy of it
# (the firmware that moves generations has shipped the old binaries for
# pg_upgrade). Without those binaries, use the newest 09 archive, which loses
# the writes after it. Restore the dump into $PG_CLUSTER with Network stopped,
# then hand over as usual. Everything is kept in $HEAL_DIR on the SSD: the
# dump that was loaded and a dump of $PG_CLUSTER from before the load.
HEAL_PORT=5499
stop_heal_server() {
    local dir=$HEAL_SERVER
    [ -n "$dir" ] || return 0
    runuser -u postgres -- timeout --kill-after=10s 120s \
        "/usr/lib/postgresql/$OLD_GEN/bin/pg_ctl" -D "$dir" -m fast -w -t 90 stop >/dev/null || return 1
    HEAL_SERVER=""
}

# Dump the old SSD copy through a temporary server on a copy of it, so the
# copy that 08 keeps is never started or changed.
dump_old_copy() {
    local bin="/usr/lib/postgresql/$OLD_GEN/bin" snap="$HEAL_DIR/pgdata-$OLD_GEN" run="$HEAL_DIR/run"
    [ -x "$bin/postgres" ] && [ -x "$bin/pg_ctl" ] || { log "PostgreSQL $OLD_GEN binaries are not installed."; return 1; }
    mkdir -m 0700 "$snap" "$run" || return 1
    cp -a -- "$OLD_SSD_DIR"/. "$snap"/ || return 1
    rm -f -- "$snap/postmaster.pid" "$snap/postmaster.opts"
    : > "$run/postgresql.conf" && : > "$run/pg_ident.conf" || return 1
    echo 'local all all peer' > "$run/pg_hba.conf" || return 1
    chown -R postgres:postgres "$snap" "$run" || return 1
    HEAL_SERVER=$snap
    # No TCP; the socket lives in $run. The cluster's own conf/ was removed
    # with the old cluster, so empty files stand in for it.
    runuser -u postgres -- timeout --kill-after=10s 300s "$bin/pg_ctl" -D "$snap" -w -t 240 -l "$run/server.log" \
        -o "-c config_file=$run/postgresql.conf -c hba_file=$run/pg_hba.conf -c ident_file=$run/pg_ident.conf -c listen_addresses='' -c unix_socket_directories=$run -c shared_buffers=32MB -c max_connections=10 -p $HEAL_PORT" \
        start >/dev/null || { log "Temporary PostgreSQL $OLD_GEN server did not start; see $run/server.log."; HEAL_SERVER=""; return 1; }
    if ! runuser -u postgres -- timeout --kill-after=10s 1800s "$NEW_BIN/pg_dump" -w -h "$run" -p "$HEAL_PORT" -Fc \
        -f "$HEAL_DIR/unifi-network.dump" "$NETWORK_DB"; then
        log "pg_dump of the old SSD copy failed."
        stop_heal_server
        return 1
    fi
    stop_heal_server || return 1
    rm -rf -- "$snap"
    HEAL_SOURCE="the PostgreSQL $OLD_GEN SSD copy"
}

# Fallback: the newest valid 09 archive (SSD, then the weekly eMMC copy).
dump_from_backup() {
    local archive file digest line checksums stored at best="" best_at=""
    for archive in "$SSD_MOUNT/unifi-pg-backup/unifi-pg.tar" /data/unifi-pg-backup/unifi-pg.tar.gz; do
        [ -f "$archive" ] && [ ! -L "$archive" ] || continue
        checksums=""
        for file in unifi-network.dump apps-globals.sql; do
            line=$(tar -xOf "$archive" "./$file" | sha256sum) || continue 2
            read -r digest _ <<< "$line"
            checksums+="$digest  $file"$'\n'
        done
        stored=$(tar -xOf "$archive" ./SHA256SUMS) || continue
        [ "$stored" = "${checksums%$'\n'}" ] || { log "Backup $archive fails its checksums; skipped."; continue; }
        at=$(tar -xOf "$archive" ./completed-at) || continue
        [[ "$at" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$ ]] || continue
        if [ -z "$best" ] || [[ "$at" > "$best_at" ]]; then
            best=$archive
            best_at=$at
        fi
    done
    [ -n "$best" ] || { log "No valid 09 backup archive found."; return 1; }
    tar -xOf "$best" ./unifi-network.dump > "$HEAL_DIR/unifi-network.dump" || return 1
    chown postgres:postgres "$HEAL_DIR/unifi-network.dump" || return 1
    HEAL_SOURCE="the 09 backup completed at $best_at ($best). Writes after it are lost"
}

write_old_stamp() {
    local tmp
    tmp=$(mktemp "$OLD_STAMP.tmp.XXXXXX") || return 1
    if printf '%s %s\n' "$(date -u '+%Y-%m-%dT%H:%M:%SZ')" "$OLD_SSD_DIR" > "$tmp" && sync -f "$tmp" && \
       mv -T "$tmp" "$OLD_STAMP" && sync -f "$STATE_DIR"; then
        return 0
    fi
    rm -f -- "$tmp"
    return 1
}

heal_new_cluster() {
    local need avail u units=""
    need=$(du -sk "$OLD_SSD_DIR" | cut -f1) || return 1
    avail=$(df -Pk "$SSD_MOUNT" | awk 'NR == 2 { print $4 }') || return 1
    [ "$avail" -gt $((need * 3 + 65536)) ] || { log "Not enough SSD space to heal (${need} KiB copy, ${avail} KiB free)."; return 1; }
    HEAL_DIR="$SSD_MOUNT/unifi-pg-heal-$(date +%Y%m%d%H%M%S)-$$"
    mkdir -m 0700 "$HEAL_DIR" && chown postgres:postgres "$HEAL_DIR" || return 1
    NEW_BIN="/usr/lib/postgresql/$PG_GEN/bin"
    [ -x "$NEW_BIN/pg_dump" ] && [ -x "$NEW_BIN/pg_restore" ] && [ -x "$NEW_BIN/psql" ] || { log "PostgreSQL $PG_GEN client binaries not found."; return 1; }
    if ! dump_old_copy; then
        [ -n "$HEAL_SERVER" ] || rm -rf -- "$HEAL_DIR/pgdata-$OLD_GEN" "$HEAL_DIR/run" "$HEAL_DIR/unifi-network.dump"
        log "Falling back to the newest 09 backup."
        dump_from_backup || return 1
    fi
    log "Loading $HEAL_SOURCE into $PG_CLUSTER."
    runuser -u postgres -- timeout --kill-after=10s 1800s "$NEW_BIN/pg_dump" -w -h "$PG_SOCKET_DIR" -p "$CLUSTER_PORT" -Fc \
        -f "$HEAL_DIR/pre-heal-$PG_CLUSTER.dump" "$NETWORK_DB" || { log "Cannot dump $PG_CLUSTER before the load."; return 1; }
    # The load runs as SQL through psql, not through pg_restore against the
    # server: pg_restore --clean drops only the objects the dump names. A table
    # or schema that $PG_CLUSTER gained since the firmware built it (a Network
    # migration) would stay behind, or make DROP SCHEMA fail. So the load first
    # drops every application schema, in the same transaction. Objects in
    # "public" are replaced only as far as the dump names them; a real
    # unifi-network keeps its tables in its own schemas.
    # The SQL is written out in full first: a truncated stream piped into
    # psql --single-transaction would be committed.
    cat > "$HEAL_DIR/drop-schemas.sql" <<'SQL_EOF' || return 1
DO $heal$
DECLARE s record;
BEGIN
    FOR s IN SELECT nspname FROM pg_catalog.pg_namespace
             WHERE nspname !~ '^pg_' AND nspname NOT IN ('information_schema', 'public')
    LOOP
        EXECUTE pg_catalog.format('DROP SCHEMA %I CASCADE', s.nspname);
    END LOOP;
END
$heal$;
SQL_EOF
    chown postgres:postgres "$HEAL_DIR/drop-schemas.sql" || return 1
    runuser -u postgres -- timeout --kill-after=10s 1800s "$NEW_BIN/pg_restore" --clean --if-exists \
        -f "$HEAL_DIR/load.sql" "$HEAL_DIR/unifi-network.dump" || { log "Cannot convert the dump to SQL."; return 1; }
    # Network and every other active dependent of the cluster stop for the load.
    # The same filter as the offload below: stopping postgresql.service would
    # stop every cluster, this one included (the load needs it running).
    for u in $(systemctl list-dependencies --reverse --plain --no-legend "$PG_UNIT" | sed 's/^[[:space:]]*//' | grep '\.service$' \
        | grep -v '^postgresql' | sort -u); do
        case "$(systemctl is-active "$u")" in
            active|activating|reloading) units="$units $u" ;;
        esac
    done
    case " $units " in *" unifi.service "*) ;; *) units="unifi.service$units" ;; esac
    HEAL_UNITS_STOPPED=$units
    for u in $units; do
        systemctl stop "$u" || return 1
    done
    # One transaction: a failed load leaves $PG_CLUSTER as it was.
    runuser -u postgres -- timeout --kill-after=10s 1800s "$NEW_BIN/psql" -X -w -q -v ON_ERROR_STOP=1 --single-transaction \
        -h "$PG_SOCKET_DIR" -p "$CLUSTER_PORT" -d "$NETWORK_DB" -f "$HEAL_DIR/drop-schemas.sql" -f "$HEAL_DIR/load.sql" >/dev/null \
        || { log "The load into $PG_CLUSTER failed; $PG_CLUSTER is unchanged."; return 1; }
    rm -f -- "$HEAL_DIR/load.sql"
    # $PG_CLUSTER now holds the current data. Record it as the stamp would, so
    # a rerun after a later failure hands over without loading the old copy
    # again over newer writes.
    write_old_stamp || { log "Cannot record the load in $OLD_STAMP."; return 1; }
    # shellcheck disable=SC2086
    restart_units $units || return 1
    HEAL_UNITS_STOPPED=""
    log "Loaded $HEAL_SOURCE into $PG_CLUSTER. Dumps kept in $HEAL_DIR."
}

if [ "$HEAL" = true ]; then
    heal_new_cluster || fail "Could not load the current data into $PG_CLUSTER. Network runs on $PG_CLUSTER, which may hold data from before the SSD offload. The $OLD_CLUSTER SSD copy at $OLD_SSD_DIR and its marker are kept. See docs/postgresql-ssd-offload.md, PostgreSQL generation change."
fi
# ─── Retire the older generation's offload ───
# Its SSD copy is superseded by $PG_CLUSTER, which the firmware built from
# current data. Move it aside, never delete it, then retire its marker and
# stamp. Interrupted halfway, the next run repeats the remaining steps.
if [ "$HANDOVER" = true ]; then
    STAMP_TS="$(date +%Y%m%d%H%M%S)-$$"
    if [ -e "$OLD_SSD_DIR" ] || [ -L "$OLD_SSD_DIR" ]; then
        SUPERSEDED_DIR="$OLD_SSD_DIR.superseded-$STAMP_TS"
        mv -T "$OLD_SSD_DIR" "$SUPERSEDED_DIR" || fail "Cannot move $OLD_SSD_DIR aside. No services changed."
        sync -f "$SSD_MOUNT" || fail "Cannot persist the move of $OLD_SSD_DIR. No services changed."
        log "Moved the PostgreSQL $OLD_GEN SSD copy aside to $SUPERSEDED_DIR. Delete it after Network is verified on PostgreSQL $PG_GEN."
    fi
    RETIRED_DIR="$STATE_DIR/superseded-$OLD_CLUSTER-$STAMP_TS"
    mkdir -p "$RETIRED_DIR" || fail "Cannot create $RETIRED_DIR. No services changed."
    # The marker goes first: without it, a rerun treats this as a plain first
    # migration, and a leftover old stamp is harmless.
    mv -- "$OLD_MARKER" "$RETIRED_DIR"/ || fail "Cannot retire the $OLD_CLUSTER marker. No services changed."
    if [ -e "$OLD_STAMP" ] || [ -L "$OLD_STAMP" ]; then
        mv -- "$OLD_STAMP" "$RETIRED_DIR"/ || fail "Cannot retire the $OLD_CLUSTER stamp. No services changed."
    fi
    sync -f "$STATE_DIR" || fail "Cannot persist the retired $OLD_CLUSTER marker. No services changed."
    log "Retired the $OLD_CLUSTER authority marker to $RETIRED_DIR. Offloading $PG_CLUSTER."
fi

[ ! -L "$SSD_PG_DIR" ] || fail "SSD PGDATA must not be a symlink."
if [ -e "$SSD_PG_DIR" ] && [ ! -d "$SSD_PG_DIR" ]; then
    fail "$SSD_PG_DIR exists but is not a directory."
fi
if [ "$SSD_AUTHORITATIVE" = true ]; then
    read_marker_source || fail "Missing or invalid SSD authority marker."
    [ "$MARKER_SOURCE" = "$SSD_PG_DIR" ] || fail "Marker does not identify $SSD_PG_DIR."
fi
SSD_DEVICE=$(stat -c %d "$SSD_MOUNT") || fail "Cannot identify SSD filesystem."
EMMC_DEVICE=$(stat -c %d "$PG_DATA") || fail "Cannot identify eMMC filesystem."
[ "$SSD_DEVICE" != "$EMMC_DEVICE" ] || fail "SSD and eMMC are on the same filesystem."

# ─── Which copy is current ───
# See the header: decided by the marker, not by mtimes.
if [ -f "$SSD_PG_DIR/global/pg_control" ]; then
    if [ "$SSD_AUTHORITATIVE" = true ]; then
        log "SSD copy is authoritative. Setting up bind mount."
        NEEDS_MIGRATION=false
    else
        log "SSD copy found without a marker. Will preserve it and migrate the current eMMC copy."
        NEEDS_MIGRATION=true
    fi
else
    [ "$SSD_AUTHORITATIVE" = false ] || fail "Authoritative SSD copy has no global/pg_control."
    log "No SSD copy found. Will perform initial migration."
    NEEDS_MIGRATION=true
fi

COPY_SOURCE="$PG_DATA"
if [ "$NEEDS_MIGRATION" = false ]; then
    COPY_SOURCE="$SSD_PG_DIR"
fi
[ "$(cat "$COPY_SOURCE/PG_VERSION")" = "$PG_VERSION" ] || fail "Selected copy is not PostgreSQL $PG_VERSION."
LINKS=$(find "$COPY_SOURCE" -type l -print -quit) || fail "Cannot inspect selected PGDATA."
[ -z "$LINKS" ] || fail "PGDATA symlinks (including external WAL/tablespaces) are unsupported: $LINKS."
if [ "$NEEDS_MIGRATION" = true ]; then
    SIZE=$(du -sk "$PG_DATA") || fail "Cannot measure PGDATA."
    read -r REQUIRED_KB _ <<< "$SIZE"
    SPACE=$(df -Pk "$SSD_MOUNT") || fail "Cannot measure SSD free space."
    AVAILABLE_KB=$(echo "$SPACE" | awk 'NR==2 {print $4}')
    [[ "$REQUIRED_KB" =~ ^[0-9]+$ && "$AVAILABLE_KB" =~ ^[0-9]+$ ]] || fail "Invalid disk-space measurements."
    [ "$AVAILABLE_KB" -ge "$REQUIRED_KB" ] || fail "Insufficient SSD space for a new PGDATA copy."
fi
mkdir -p "$STATE_DIR" || fail "Cannot create $STATE_DIR."

# ─── Stop the stack ───
# Record the running units that depend on the cluster, so the same set
# comes back up afterward. Stopping $PG_UNIT propagates the stop to every
# unit that Requires= it, so the list must be taken first.
#
# unifi.service is always restarted, because it is always stopped below. At
# boot it is often still "activating" (Type=notify), which is-active --quiet
# reports as not running. For the same reason, "activating" counts as
# running for the other dependents.
DEPENDENCY_LIST=$(systemctl list-dependencies --reverse --plain --no-legend "$PG_UNIT") || fail "Cannot list cluster dependents."
DEPENDENTS=$(echo "$DEPENDENCY_LIST" | sed 's/^[[:space:]]*//' | grep '\.service$' \
    | grep -v '^postgresql' | grep -vx 'unifi.service' | sort -u)
RESTART_UNITS="unifi.service"
for u in $DEPENDENTS; do
    case "$(systemctl is-active "$u" 2>/dev/null)" in
        active|activating|reloading) RESTART_UNITS="$RESTART_UNITS $u" ;;
        inactive|failed) ;;
        *) fail "Cannot establish the state of dependent $u." ;;
    esac
done

# Stop the Network app first so it closes its connections, then stop the
# cluster. The postgresql@ unit stops with `pg_ctlcluster -m fast`, which
# is a clean shutdown (shutdown checkpoint, no crash recovery on start).
log "Stopping unifi.service and $PG_UNIT (restart list: ${RESTART_UNITS:-none})..."
STOPPING=true
stop_stack || fail "Cannot confirm the stack stopped. No data movement attempted."

# ─── Migration ───
# Copy to a temp dir and rename on success, so a partial copy can never be
# mistaken for a valid SSD copy. An existing SSD copy is moved aside rather
# than copied over (copying over it would leave old relation and WAL files
# behind) or deleted (it may hold the only copy of recent changes if the
# marker logic guessed wrong).
if [ "$NEEDS_MIGRATION" = true ]; then
    TMP_DIR=$(mktemp -d "$SSD_PG_DIR.tmp.XXXXXX") || fail "Cannot create temporary SSD copy."
    log "Copying $PG_DATA to $SSD_PG_DIR..."
    cp -a "$PG_DATA"/. "$TMP_DIR"/ || fail "Copy to SSD failed."
    sync -f "$TMP_DIR" || fail "Cannot persist SSD copy."
    if [ -d "$SSD_PG_DIR" ]; then
        STALE_DIR="$SSD_PG_DIR.stale-$(date +%Y%m%d%H%M%S)-$$"
        [ ! -e "$STALE_DIR" ] && [ ! -L "$STALE_DIR" ] || fail "Archive destination already exists: $STALE_DIR."
        mv -T "$SSD_PG_DIR" "$STALE_DIR" || fail "Cannot archive previous SSD copy."
        log "Moved previous SSD copy aside to $STALE_DIR."
    fi
    mv -T "$TMP_DIR" "$SSD_PG_DIR" || fail "Cannot promote temporary SSD copy."
    TMP_DIR=""
    log "Migration complete. $(du -sh "$SSD_PG_DIR" | cut -f1) copied."
fi

# PostgreSQL refuses to start unless PGDATA is owned by the server user
# with mode 0700 or 0750. A bind mount shows the source dir's own owner and
# mode, so set them on the SSD dir before binding.
chown postgres:postgres "$SSD_PG_DIR" || fail "Cannot set SSD PGDATA owner."
chmod 0700 "$SSD_PG_DIR" || fail "Cannot set SSD PGDATA mode."
sync -f "$SSD_PG_DIR" || fail "Cannot persist SSD directory."

# ─── Bind mount ───
MOUNT_ATTEMPTED=true
mount --bind "$SSD_PG_DIR" "$PG_DATA" || fail "Bind mount failed."
bind_matches || fail "Bind mount source verification failed."
log "Bind mount active: $PG_DATA -> $SSD_PG_DIR (SSD)"

# Publish authority before PostgreSQL or applications can write on SSD.
if [ "$SSD_AUTHORITATIVE" = false ]; then
    MARKER_TMP=$(mktemp "$STATE_DIR/$PG_CLUSTER.ssd-active.tmp.XXXXXX") || fail "Cannot create temporary authority marker."
    printf '%s %s\n' "$(date -u '+%Y-%m-%dT%H:%M:%SZ')" "$SSD_PG_DIR" > "$MARKER_TMP" || fail "Cannot write authority marker."
    sync -f "$MARKER_TMP" || fail "Cannot persist temporary authority marker."
    mv -T "$MARKER_TMP" "$MARKER" || fail "Cannot publish authority marker."
    MARKER_TMP=""
    sync -f "$STATE_DIR" || fail "Cannot persist authority marker rename."
fi

# ─── Start on the SSD ───
# From the first write on the SSD, the eMMC copy is older again.
clear_sync_stamp || fail "Cannot clear $SYNC_STAMP."
systemctl start "$PG_UNIT" || fail "PostgreSQL start on SSD failed."
if ! wait_pg || ! check_pg; then
    fail "PostgreSQL on SSD failed readiness or identity checks."
fi
ALLOW_EMMC_RECOVERY=false
# PostgreSQL is verified on the SSD. From here, a failed application start
# must not stop it again: recovery would only add downtime.
STOPPING=false
restart_apps || fail "Application restart failed. PostgreSQL stays on the SSD; start ${RESTART_UNITS} manually."
log "PostgreSQL cluster $PG_CLUSTER started on SSD. Restarted: ${RESTART_UNITS:-none}."
install_sync_unit || fail "Cannot install $SYNC_UNIT. PostgreSQL and the applications run on the SSD, but the eMMC copy will not be synced at shutdown."
log "Shutdown sync installed: $SYNC_UNIT."
