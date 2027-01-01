#!/usr/bin/env bash
#
# Network Optimizer on-site agent - bare-metal (systemd) installer.
#
# Downloads the self-contained agent binary (no .NET runtime or Docker needed),
# writes the agent config, installs a systemd service, and starts it. Generate
# the enrollment token in the central server's web UI under Settings >
# Multi-Site / Agents > (site) > Agents > Set up agent.
#
#   curl -fsSL https://raw.githubusercontent.com/Ozark-Connect/NetworkOptimizer/main/scripts/agent/install-native.sh | sudo bash -s -- \
#     --server "https://optimizer.example.com" \
#     --token  "noa_..."
#
# Options:
#   --server URL     Central server HTTPS address (required; same URL as the app)
#   --token  TOKEN   One-time enrollment token (required on first install)
#   --lan-speed-test Host the LAN speed test page (port 24443) and iperf3 (5201)
#   --speed-test-port N  Serve the LAN speed test page on N instead of 24443. The agent tells the
#                    server which port it uses, so in-app links follow automatically.
#   --speed-test-http-port N  Plain HTTP listener the HTTPS page hands the test to after taking
#                    the GPS fix (default 24080; 0 keeps the whole test on HTTPS). Kept on re-runs.
#   --insecure       Accept a self-signed cert on the server's reverse proxy
#   --release TAG    Install this release (e.g. v2.9.1-preview1) instead of the latest stable one
#   --force-native   Skip the UniFi gateway refusal (this installer targets a
#                    separate box; on a UniFi OS gateway use install-agent-gateway.sh)
#   --dir PATH       Install directory (default: the existing install's, else /opt/netopt-agent)
#   --uninstall      Stop and remove the agent, its services, install dir, and any
#                    AppArmor override this installer added, then exit
#   --configure-apparmor  With --lan-speed-test: add a persistent AppArmor exception
#                    if the host's nginx profile blocks the speed test (off by default)
#
# Exit status 3: a first install stopped because this host does not trust the server's
# certificate while the tunnel works with it unchecked (re-run with --insecure if it is yours).

set -euo pipefail

SERVER=""
TOKEN=""
LAN_SPEED_TEST=false
SPEED_TEST_PORT=24443
PORT_REQUESTED=false
HTTP_PORT=""
INSECURE=false
UNINSTALL=false
FORCE_NATIVE=false
CONFIGURE_APPARMOR=false
INSTALL_DIR="/opt/netopt-agent"
DIR_REQUESTED=false
SERVICE_NAME="netopt-agent"
SPEEDTEST_SERVICE="netopt-speedtest-nginx"
RELEASE_BASE="https://github.com/Ozark-Connect/NetworkOptimizer/releases/latest/download"
RELEASE_TAG=""

while [ $# -gt 0 ]; do
    case "$1" in
        --server) SERVER="$2"; shift 2 ;;
        --token) TOKEN="$2"; shift 2 ;;
        --lan-speed-test) LAN_SPEED_TEST=true; shift ;;
        --speed-test-port) SPEED_TEST_PORT="$2"; PORT_REQUESTED=true; shift 2 ;;
        --speed-test-http-port) HTTP_PORT="$2"; shift 2 ;;
        --insecure) INSECURE=true; shift ;;
        --uninstall) UNINSTALL=true; shift ;;
        --force-native) FORCE_NATIVE=true; shift ;;
        --configure-apparmor) CONFIGURE_APPARMOR=true; shift ;;
        --dir) INSTALL_DIR="$2"; DIR_REQUESTED=true; shift 2 ;;
        --release) RELEASE_TAG="$2"; shift 2 ;;
        *) echo "Unknown option: $1" >&2; exit 1 ;;
    esac
done

# --release pins the binaries to one release (the one the server runs) instead of GitHub's
# "latest", which skips prereleases: a preview server would otherwise install a stable agent.
if [ -n "$RELEASE_TAG" ]; then
    case "$RELEASE_TAG" in
        v*) ;;
        *) RELEASE_TAG="v${RELEASE_TAG}" ;;
    esac
    case "$RELEASE_TAG" in
        *[!A-Za-z0-9.-]*) echo "Invalid --release tag: $RELEASE_TAG" >&2; exit 1 ;;
    esac
    RELEASE_BASE="https://github.com/Ozark-Connect/NetworkOptimizer/releases/download/${RELEASE_TAG}"
fi

# An existing install stays where it is. The server's upgrade command passes no --dir, so without
# this an install in a custom directory got a second copy in the default one (or failed where that
# is read-only) while the running agent stayed on the old binary.
if [ "$DIR_REQUESTED" != true ] && [ -f "/etc/systemd/system/${SERVICE_NAME}.service" ]; then
    EXISTING_DIR=$(sed -n 's#^ExecStart=\(/.*\)/NetworkOptimizer\.Agent[[:space:]]*$#\1#p' "/etc/systemd/system/${SERVICE_NAME}.service" | head -1)
    if [ -n "$EXISTING_DIR" ] && [ "$EXISTING_DIR" != "$INSTALL_DIR" ] && [ -d "$EXISTING_DIR" ]; then
        INSTALL_DIR="$EXISTING_DIR"
        echo "Using the existing install directory ${INSTALL_DIR} (pass --dir to override)."
    fi
fi

# An install that already serves the LAN speed test keeps serving it, whether or not the flag was
# repeated on this run. Without this, re-running to update the binary quietly stopped refreshing the
# nginx config while agent.json (deliberately preserved) kept the speed test switched on - so the two
# could end up disagreeing about the loopback relay port, and results would silently stop posting.
if [ "$LAN_SPEED_TEST" != true ] && grep -q '"lanSpeedTest"[[:space:]]*:[[:space:]]*true' "${INSTALL_DIR}/agent.json" 2>/dev/null; then
    LAN_SPEED_TEST=true
fi

# Likewise the port: an install already serving on one keeps it unless this run names a different
# one. Upgrading should not move a page that clients and firewall rules already know about, and an
# agent enrolled before the port was configurable has the old 3000 recorded. Deleting that line from
# agent.json is how an existing install adopts the current default.
if [ "$SPEED_TEST_PORT" = "24443" ] && [ -f "${INSTALL_DIR}/agent.json" ]; then
    EXISTING_PORT=$(sed -n 's/.*"lanSpeedTestPort"[[:space:]]*:[[:space:]]*\([0-9][0-9]*\).*/\1/p' "${INSTALL_DIR}/agent.json" | head -1)
    [ -n "$EXISTING_PORT" ] && SPEED_TEST_PORT="$EXISTING_PORT"
fi
case "$SPEED_TEST_PORT" in
    ''|*[!0-9]*) echo "Invalid --speed-test-port: $SPEED_TEST_PORT" >&2; exit 1 ;;
esac

# The plain HTTP handoff port lives only in the served config.js, so a re-run reads it back there.
# An automatic off (port was taken) carries a trailing comment and is not read back: rechecked.
HTTP_PORT_NOTE=""
# Guarded by -f: under pipefail a sed on a missing file would fail the assignment and exit.
if [ -z "$HTTP_PORT" ] && [ -f "${INSTALL_DIR}/speedtest-web/assets/js/config.js" ]; then
    HTTP_PORT=$(sed -n 's/^var plainHttpPort = \([0-9][0-9]*\);$/\1/p' "${INSTALL_DIR}/speedtest-web/assets/js/config.js" | head -1)
fi
[ -n "$HTTP_PORT" ] || HTTP_PORT=24080
case "$HTTP_PORT" in
    *[!0-9]*|'') echo "Invalid --speed-test-http-port: $HTTP_PORT" >&2; exit 1 ;;
esac

# Git ref the speed test page and nginx config are fetched from. Testing a branch's installer
# against its own assets: AGENT_ASSETS_REF=<branch or commit>. Default main.
ASSETS_REF="${AGENT_ASSETS_REF:-main}"
case "$ASSETS_REF" in
    *[!A-Za-z0-9._/-]*|'') echo "Invalid AGENT_ASSETS_REF: $ASSETS_REF" >&2; exit 1 ;;
esac

# --- Output helpers -----------------------------------------------------------
# Colorized, structured output; colors collapse to empty when stdout isn't a
# terminal (piped/redirected/logged), so captured output stays clean.
if [ -t 1 ]; then
    _b=$'\e[1m'; _dim=$'\e[2m'; _grn=$'\e[32m'; _ylw=$'\e[33m'; _red=$'\e[31m'; _cyn=$'\e[36m'; _rst=$'\e[0m'
else
    _b=; _dim=; _grn=; _ylw=; _red=; _cyn=; _rst=
fi
_rule="$(printf '\xe2\x94\x80%.0s' {1..52})"   # ── divider between sections
step() { printf '\n%s%s%s\n%s==>%s %s%s%s\n' "$_dim" "$_rule" "$_rst" "${_cyn}${_b}" "$_rst" "$_b" "$*" "$_rst"; }
ok()   { printf '  %s\xe2\x9c\x93%s %s\n' "$_grn" "$_rst" "$*"; }
note() { printf '  %s%s%s\n' "$_dim" "$*" "$_rst"; }
warn() { printf '  %s\xe2\x9a\xa0%s  %s\n' "$_ylw" "$_rst" "$*"; }
err()  { printf '%sError:%s %s\n' "${_red}${_b}" "$_rst" "$*" >&2; exit 1; }

# --- Server pre-flight --------------------------------------------------------
# Probes the tunnel route the agent uses (the agent README's "Verify the connection" call). It stops
# an install in one case only: the certificate is untrusted while -k reaches a working tunnel, so the
# agent could never connect. Anything else warns or skips, so a curl that cannot run the probe never
# blocks an install. Each curl runs on the left of && / ||, where set -e does not apply.
PREFLIGHT_DOC="https://github.com/Ozark-Connect/NetworkOptimizer/blob/main/src/NetworkOptimizer.Agent/README.md#verify-the-connection"
# The stop's exit status. Run It for Me and the Proxmox installer read it to offer --insecure.
PREFLIGHT_UNTRUSTED_EXIT=3
# $1: the base URL. The rest are extra curl arguments.
tunnel_probe() {
    local base="$1"; shift
    curl "$@" -sS -D - -o /dev/null --http2 --max-time 10 -X POST -H 'content-type: application/grpc' \
        "${base%/}/networkoptimizer.agent.v1.AgentTunnel/Connect" 2>&1
}
tunnel_verdict() {
    # Here-strings, not pipes: under pipefail an early-exiting grep -q can fail the pipe on a match.
    # No -i: GNU grep 3.0 aborts on -iF. HTTP/2 headers are lowercase, HTTP/1.1 ones capitalized.
    if grep -qE '[Gg]rpc-[Mm]essage: First message must be a hello' <<<"$1"; then echo hello
    elif grep -qE '[Gg]rpc-[Mm]essage: Service is unimplemented' <<<"$1"; then echo unimplemented
    # The app's own answer when a proxy forwards the tunnel path to it over HTTP/1.1.
    elif grep -qE "Request protocol 'HTTP/1\.1' is not supported" <<<"$1"; then echo unimplemented
    elif grep -qE '^HTTP/[0-9.]+ 404' <<<"$1" && ! grep -qE '^[Gg]rpc-[Mm]essage:' <<<"$1"; then echo notfound
    else echo other
    fi
}
# What a failed probe says about the route, or nothing when it says nothing. $1 output, $2 curl exit, $3 base URL.
route_problem() {
    local code
    case "$2" in
        6|7|28) echo "Could not reach ${3%/} (curl exit $2). The install continues and the agent keeps retrying."; return 0 ;;
        35) echo "The TLS handshake with ${3%/} failed (curl exit 35). Check that the URL points at the proxy's HTTPS port."; return 0 ;;
        52|56) echo "The connection to ${3%/} closed without an answer (curl exit $2)."; return 0 ;;
        60|51) return 0 ;;
    esac
    case "$(tunnel_verdict "$1")" in
        unimplemented) echo "The proxy sends the tunnel path to the app, not the tunnel port: add the gRPC route." ;;
        notfound) echo "The proxy has no route for the tunnel path at ${3%/} (HTTP 404)." ;;
        *)
            code=$(sed -n 's#^HTTP/[0-9.]* \([0-9][0-9]*\).*#\1#p' <<<"$1") || code=""
            code=${code##*$'\n'}
            if [ -n "$code" ]; then echo "The tunnel route did not answer at ${3%/} (HTTP ${code})."; fi
            ;;
    esac
    return 0
}
# $1: the agent.json path. $2: "stop" when this installer may stop on an untrusted certificate.
preflight_server() {
    local config="$1" may_stop="$2" enrolled=false tls="" base="$SERVER" out rc verdict version saved msg
    step "Checking the server"
    version=$(curl --version 2>/dev/null) || version=""
    if ! grep -q 'HTTP2' <<<"$version"; then
        note "Skipped: this host's curl has no HTTP/2 support, so it cannot test the tunnel route."
        return 0
    fi
    if ${SUDO:-} grep -q '"agentKey"' "$config" 2>/dev/null; then
        enrolled=true
        # An enrolled agent keeps its agent.json, so probe the URL it actually dials.
        saved=$(${SUDO:-} sed -n 's/^[[:space:]]*"tunnelUrl":[[:space:]]*"\([^"]*\)".*/\1/p' "$config" 2>/dev/null) || saved=""
        saved=${saved%%$'\n'*}
        case "$saved" in https://*) base="$saved" ;; esac
    fi
    if [ "$INSECURE" = true ] || ${SUDO:-} grep -q '"ignoreSslErrors":[[:space:]]*true' "$config" 2>/dev/null; then
        tls="-k"
    fi
    out=$(tunnel_probe "$base" $tls) && rc=0 || rc=$?
    verdict=$(tunnel_verdict "$out")
    if [ "$verdict" = hello ]; then
        ok "The tunnel route answers at ${base%/}"
        return 0
    fi
    case "$rc" in
        60|51)
            if [ -z "$tls" ]; then
                out=$(tunnel_probe "$base" -k) && rc=0 || rc=$?
                if [ "$(tunnel_verdict "$out")" = hello ]; then
                    if [ "$enrolled" = true ]; then
                        warn "This host does not trust the server's certificate. If you issued it yourself, set \"ignoreSslErrors\": true in ${config} and restart the agent. Otherwise fix the certificate on the reverse proxy."
                        return 0
                    fi
                    # The stop needs this host's trust store to work, or a broken store would read as a bad certificate.
                    if [ "$may_stop" = stop ] && curl -sS -o /dev/null --max-time 10 https://github.com >/dev/null 2>&1; then
                        printf '%sError:%s %s\n' "${_red}${_b}" "$_rst" "This host does not trust the server's certificate, so the agent cannot connect to ${base%/}. If you issued the certificate yourself, re-run this command with --insecure. Otherwise fix the certificate on the reverse proxy. See ${PREFLIGHT_DOC}" >&2
                        exit "$PREFLIGHT_UNTRUSTED_EXIT"
                    fi
                    warn "This host does not trust the server's certificate. If you issued it yourself, re-run this command with --insecure. Otherwise fix the certificate on the reverse proxy."
                    return 0
                fi
            fi
            # The route problem behind the certificate one, from the -k probe when it ran.
            warn "This host does not trust the server's certificate."
            ;;
    esac
    msg=$(route_problem "$out" "$rc" "$base")
    if [ -n "$msg" ]; then
        warn "$msg See ${PREFLIGHT_DOC}"
    else
        note "Inconclusive (curl exit ${rc}); continuing."
    fi
    return 0
}

# --- LAN speed test nginx: AppArmor remediation -------------------------------
# Some distros ship an ENFORCING AppArmor profile on the nginx binary that only
# permits nginx's stock paths (/var/log/nginx, /run/nginx.pid, ...). Our dedicated
# speed test master keeps its pid, logs, and webroot under the install dir, which
# such a profile denies even to root - the failure is a MAC denial, not file
# permissions. Everything below runs ONLY after `nginx -t` has already failed and
# only acts on a real AppArmor denial of our install dir, so any host where the
# speed test already works never enters this path.

# Markers bracketing our block inside an AppArmor local override, so it can be added
# without clobbering a user's existing file and removed cleanly on --uninstall.
AA_MARK_BEGIN="# NETOPT-AGENT-OVERRIDE BEGIN"
AA_MARK_END="# NETOPT-AGENT-OVERRIDE END"

# True when the kernel log shows AppArmor denying access to a path under the
# install dir (recorded when the failing `nginx -t` ran). This is the trigger:
# without an actual denial we leave AppArmor entirely alone.
_aa_denied_install_dir() {
    [ -d /sys/kernel/security/apparmor ] || return 1
    { journalctl -k -n 400 --no-pager 2>/dev/null || dmesg 2>/dev/null || true; } \
        | grep -q "apparmor=\"DENIED\".*name=\"${INSTALL_DIR}" 2>/dev/null
}

# The AppArmor profile NAME confining nginx (e.g. "/usr/bin/nginx"), read from the
# denial record. Empty if none was logged.
_aa_nginx_profile_name() {
    { journalctl -k -n 400 --no-pager 2>/dev/null || dmesg 2>/dev/null || true; } \
        | grep "apparmor=\"DENIED\".*name=\"${INSTALL_DIR}" \
        | grep -o 'profile="[^"]*"' | head -1 | sed 's/^profile="//; s/"$//' || true
}

# AppArmor's conventional on-disk filename for a profile name: drop the leading
# '/', turn the remaining '/' into '.' - e.g. /usr/bin/nginx -> usr.bin.nginx.
_aa_profile_filename() { local n="${1#/}"; printf '%s' "${n//\//.}"; }

# Path of the vendor AppArmor profile file confining nginx: the conventionally-named
# file first, else a content match, across the standard profile dirs. Empty when the
# profile isn't file-backed there (e.g. a snap profile) - then a local/ override
# can't apply and we fall back to the hint. Cached after the first lookup.
AA_NGINX_PROFILE_FILE=""
AA_NGINX_PROFILE_FILE_SET=""
_aa_nginx_profile_file() {
    [ -n "$AA_NGINX_PROFILE_FILE_SET" ] && { printf '%s' "$AA_NGINX_PROFILE_FILE"; return 0; }
    AA_NGINX_PROFILE_FILE_SET=1
    local pname fname dir cand file=""
    pname="$(_aa_nginx_profile_name)"; [ -n "$pname" ] || pname="$NGINX_BIN"
    fname="$(_aa_profile_filename "$pname")"
    for dir in /etc/apparmor.d /usr/share/apparmor.d /var/lib/snapd/apparmor/profiles; do
        [ -d "$dir" ] || continue
        if [ -f "$dir/$fname" ]; then
            cand="$dir/$fname"
        else
            # Exclude local/ (include-only) and cache/ (compiled binaries, not loadable
            # profile sources - matching one leads to a bogus apparmor_parser reload).
            cand="$(grep -rslF "$pname" "$dir" 2>/dev/null | grep -vE '/(local|cache)/' | head -1 || true)"
        fi
        [ -n "$cand" ] && { file="$cand"; break; }
    done
    AA_NGINX_PROFILE_FILE="$file"
    printf '%s' "$file"
}

# Additive, local-only AppArmor override letting the confined nginx use the install
# dir. OPT-IN: only runs under --configure-apparmor, so the installer never modifies
# host security policy unless explicitly asked. The override is scoped and persistent
# (a file under /etc/apparmor.d/local); never edits the vendor profile; reloads only
# that one profile. A parse error makes apparmor_parser abort and keep the running
# profile, so a bad override can't unconfine the host's own nginx. Caller re-tests
# `nginx -t` to judge the result.
maybe_fix_apparmor_nginx() {
    [ "$CONFIGURE_APPARMOR" = true ] || return 0
    command -v apparmor_parser >/dev/null 2>&1 || return 0
    _aa_denied_install_dir || return 0

    local file base
    file="$(_aa_nginx_profile_file)"
    case "$file" in
        # Vendor profiles under these dirs use the standard local/ include base
        # (/etc/apparmor.d/local), so an override there applies. The override file
        # always lives under /etc/apparmor.d/local regardless of where the profile
        # itself ships; we reload the profile source wherever it was found.
        /etc/apparmor.d/*|/usr/share/apparmor.d/*) ;;
        # Snap or otherwise non-standard profile won't consume /etc/apparmor.d/local:
        # a local override wouldn't apply. Leave it to the hint below.
        *) return 0 ;;
    esac
    base="$(basename "$file")"
    local localfile="/etc/apparmor.d/local/${base}"

    echo "AppArmor is blocking ${INSTALL_DIR}; adding a local override (${localfile}) and reloading."
    mkdir -p /etc/apparmor.d/local
    # Additive and idempotent: strip any prior block of ours (e.g. an earlier install
    # to a different dir), then append the current one. Never clobbers a user's own
    # rules in this file.
    [ -f "$localfile" ] && sed -i "/${AA_MARK_BEGIN}/,/${AA_MARK_END}/d" "$localfile"
    {
        echo "$AA_MARK_BEGIN"
        echo "# Added by the Network Optimizer agent installer - removed by --uninstall."
        echo "# Lets the LAN speed test nginx master use its pid, logs, and webroot here."
        echo "${INSTALL_DIR}/ r,"
        echo "${INSTALL_DIR}/** rw,"
        echo "$AA_MARK_END"
    } >> "$localfile"

    # -T skips the compiled cache, so a read-only cache dir (common on appliance
    # distros) doesn't fail the reload; the profile still loads from source.
    apparmor_parser -rT "$file" >/dev/null 2>&1 \
        || echo "  apparmor_parser reload failed; the override may not have taken (the profile may not include local/${base})."
    return 0
}

# Actionable manual remediation, printed only when the speed test nginx still fails
# because of an AppArmor denial (so it never nags on unrelated failures). By the time
# this prints, the automatic local-override fix has already been tried or wasn't
# possible, so complain mode - which works regardless of how the profile is shipped -
# is the reliable recommendation. Names the real profile.
print_speedtest_apparmor_hint() {
    _aa_denied_install_dir || return 0
    local pname
    pname="$(_aa_nginx_profile_name)"; [ -n "$pname" ] || pname="$NGINX_BIN"
    echo "  AppArmor profile '${pname}' denies nginx access to ${INSTALL_DIR}."
    echo "  The agent and monitoring are unaffected - this gates only the optional speed test page."
    if [ "$CONFIGURE_APPARMOR" != true ]; then
        echo "  To have the installer add a persistent, scoped AppArmor exception, re-run the"
        echo "  install command with  --configure-apparmor  added."
    else
        echo "  A scoped exception couldn't be applied here: this host's nginx profile has no"
        echo "  source file or local/ include hook to attach one to. Enabling the speed test"
        echo "  needs a persistent change to that profile by your admin, or serving it from a"
        echo "  host whose nginx isn't AppArmor-confined."
    fi
}

# Remove any AppArmor local override this installer added (marker-guarded, so a
# user's own rules in the same file are preserved), then best-effort reload so the
# removal takes effect. Called from teardown.
remove_apparmor_override() {
    local f changed=0
    for f in /etc/apparmor.d/local/*; do
        [ -f "$f" ] || continue
        grep -q "$AA_MARK_BEGIN" "$f" 2>/dev/null || continue
        sed -i "/${AA_MARK_BEGIN}/,/${AA_MARK_END}/d" "$f"
        [ -s "$f" ] || rm -f "$f"   # nothing left but our block -> drop the file
        changed=1
        note "Removed AppArmor override from ${f}"
    done
    [ "$changed" = 1 ] && systemctl reload apparmor >/dev/null 2>&1 || true
    AA_OVERRIDE_REMOVED="$changed"
    return 0
}

# True if something listens on TCP port $1, IPv4 or IPv6. Reads /proc, so no ss or netstat needed.
port_listening() {
    awk -v h=":$(printf '%04X' "$1")" '$4 == "0A" && toupper($2) ~ (h "$") { f = 1 } END { exit !f }' \
        /proc/net/tcp /proc/net/tcp6 2>/dev/null
}

# nginx workers drop privileges after start, so an install dir whose ancestors are
# not world-traversable (e.g. under /root, mode 700) makes them 403 - they can't
# reach the webroot. True in that case, so the wrapper should run workers as root.
_webroot_needs_root_worker() {
    local p mode
    p="$(readlink -f "$1" 2>/dev/null || echo "$1")"
    while [ -n "$p" ] && [ "$p" != "/" ]; do
        mode="$(stat -c '%A' "$p" 2>/dev/null || echo '')"
        case "$mode" in
            "") ;;             # stat failed at this level; ignore
            *x|*t) ;;          # other-execute set (x, or t with the sticky bit as on
                               # /tmp) -> traversable, keep walking up
            *) return 0 ;;     # last char '-' or 'T' -> blocks an unprivileged worker
        esac
        p="$(dirname "$p")"
    done
    return 1
}

# Stop and remove everything this installer created, in an order that never leaves a
# running "ghost" unit (services are stopped before their unit files are deleted).
# Leaves the host's own nginx untouched; removes only the AppArmor override this
# installer itself added (if any), reporting accordingly.
# PIDs of any agent still running from this install dir. Matches the binary path in
# the process argv (which /proc keeps even after the binary file is deleted), so it
# still finds a process an earlier broken uninstall reparented to init. Portable:
# uses pgrep where present, else ps -ef - some NAS/embedded hosts ship neither
# pgrep nor pkill (procps), but ps -ef is universal.
agent_pids() {
    if command -v pgrep >/dev/null 2>&1; then
        pgrep -f "${INSTALL_DIR}/NetworkOptimizer.Agent" 2>/dev/null || true
    else
        ps -ef 2>/dev/null | grep "${INSTALL_DIR}/NetworkOptimizer.Agent" | grep -v grep | awk '{print $2}' || true
    fi
}

agent_running() { [ -n "$(agent_pids)" ]; }

# Stop and reap the agent (and the iperf3 -s it spawns) regardless of the unit's
# state. 'systemctl disable --now' is NOT enough on its own: a prior partial
# uninstall can leave the unit 'Loaded: not-found' but still 'active (running)', and
# disable then aborts on the missing unit file and skips the '--now' stop, leaving
# the cgroup running. A bare stop/kill still reaps the loaded runtime unit (its
# cgroup is intact); a direct signal covers a process already orphaned to init.
stop_and_reap_agent() {
    systemctl stop "${SERVICE_NAME}.service" "${SPEEDTEST_SERVICE}.service" 2>/dev/null || true
    systemctl kill --signal=SIGKILL "${SERVICE_NAME}.service" "${SPEEDTEST_SERVICE}.service" 2>/dev/null || true
    systemctl disable "${SERVICE_NAME}.service" "${SPEEDTEST_SERVICE}.service" 2>/dev/null || true
    agent_running || return 0
    warn "Agent still running after systemctl stop; reaping the process directly"
    if command -v pkill >/dev/null 2>&1; then
        pkill -TERM -f "${INSTALL_DIR}/NetworkOptimizer.Agent" 2>/dev/null || true
        for _ in 1 2 3 4 5; do agent_running || break; sleep 1; done
        pkill -KILL -f "${INSTALL_DIR}/NetworkOptimizer.Agent" 2>/dev/null || true
        # The iperf3 -s child can outlive a killed agent (reparented to init).
        pkill -KILL -f 'iperf3 -s -p 5201' 2>/dev/null || true
    else
        local pids; pids="$(agent_pids)"
        [ -n "$pids" ] && kill -TERM $pids 2>/dev/null || true
        for _ in 1 2 3 4 5; do agent_running || break; sleep 1; done
        pids="$(agent_pids)"; [ -n "$pids" ] && kill -KILL $pids 2>/dev/null || true
    fi
}

# Automatic Blocking's rules from an agent on a gateway: its chain, the jumps to it, and its sets.
# They outlive the agent otherwise; nothing else uses these names.
remove_gateway_blocklist() {
    local t c s
    for t in iptables ip6tables; do
        command -v "$t" >/dev/null 2>&1 || continue
        for c in FORWARD INPUT; do
            while "$t" -D "$c" -j NETOPT_BLOCK 2>/dev/null; do :; done
        done
        # The log-only chain for the gateway's own connections; its sets cannot be destroyed while it stands.
        while "$t" -D OUTPUT -m state --state NEW -j NETOPT_OWN 2>/dev/null; do :; done
        "$t" -F NETOPT_OWN >/dev/null 2>&1 || true
        "$t" -X NETOPT_OWN >/dev/null 2>&1 || true
        # Skip a chain that is absent (any non-gateway host): some iptables builds print the
        # "cannot find chain" error on stdout, which 2>/dev/null does not catch.
        "$t" -w -S NETOPT_BLOCK >/dev/null 2>&1 || continue
        "$t" -F NETOPT_BLOCK >/dev/null 2>&1 || true
        "$t" -X NETOPT_BLOCK >/dev/null 2>&1 || true
    done
    # Its dead-man timer would otherwise stay armed for up to an hour on a host already cleaned up.
    systemctl stop netopt-blocklist-cleanup.timer netopt-blocklist-cleanup.service 2>/dev/null || true
    command -v ipset >/dev/null 2>&1 || return 0
    for s in netopt_block_v4 netopt_block_v6 netopt_guard_v4 netopt_guard_v6 netopt_out_v4 netopt_out_v6 netopt_feed_v4 netopt_feed_v6; do
        ipset destroy "${s}_tmp" 2>/dev/null || true
        ipset destroy "$s" 2>/dev/null || true
    done
}

# WAN Flood Protection's rules from an agent on a gateway: the mangle chains and their jumps, the guard
# sets, our tc filters (priorities 100-163 and 200-263), and an ingress qdisc the agent added and left
# empty. UniFi's own filters and qdiscs are never touched. Reads wan-flood.json, so run before the dir goes.
remove_wan_flood() {
    local t c ch s d p o owned
    for t in iptables ip6tables; do
        command -v "$t" >/dev/null 2>&1 || continue
        for c in PREROUTING FORWARD; do
            # || true: with no flood rules grep exits 1, and under pipefail set -e would end the uninstall.
            "$t" -w -t mangle -S "$c" 2>/dev/null | grep -E -e '-j NETOPT_FLOOD(_FWD)?$' | sed 's/^-A/-D/' \
                | while read -r r; do "$t" -w -t mangle $r 2>/dev/null; done || true
        done
        for ch in NETOPT_FLOOD NETOPT_FLOOD_FWD NETOPT_PROBE; do
            "$t" -w -t mangle -S "$ch" >/dev/null 2>&1 || continue
            "$t" -w -t mangle -F "$ch" >/dev/null 2>&1 || true
            "$t" -w -t mangle -X "$ch" >/dev/null 2>&1 || true
        done
    done
    if command -v ipset >/dev/null 2>&1; then
        for s in netopt_flood_guard_v4 netopt_flood_guard_v6 netopt_probe; do
            ipset destroy "${s}_tmp" 2>/dev/null || true
            ipset destroy "$s" 2>/dev/null || true
        done
    fi
    if command -v tc >/dev/null 2>&1; then
        # Guarded by -f: under pipefail a sed on a missing file would fail the assignment and exit.
        owned=""
        if [ -f "${INSTALL_DIR}/wan-flood.json" ]; then
            owned=$(sed -n 's/.*"ownedQdiscs":\[\([^]]*\)\].*/\1/p' "${INSTALL_DIR}/wan-flood.json" | tr -d '"' | tr ',' ' ')
        fi
        for d in $(ls /sys/class/net 2>/dev/null); do
            tc qdisc show dev "$d" ingress 2>/dev/null | grep -q 'ingress ffff:' || continue
            for p in $(tc filter show dev "$d" parent ffff: 2>/dev/null | grep -o 'pref [0-9]*' | awk '{print $2}' | sort -u); do
                if { [ "$p" -ge 100 ] && [ "$p" -le 163 ]; } || { [ "$p" -ge 200 ] && [ "$p" -le 263 ]; }; then
                    tc filter del dev "$d" parent ffff: pref "$p" 2>/dev/null || true
                fi
            done
            for o in $owned; do
                if [ "$o" = "$d" ] && [ -z "$(tc filter show dev "$d" parent ffff: 2>/dev/null)" ]; then
                    tc qdisc del dev "$d" ingress 2>/dev/null || true
                fi
            done
        done
    fi
    ip link del netopt_probe 2>/dev/null || true
    systemctl stop netopt-flood-cleanup.timer netopt-flood-cleanup.service 2>/dev/null || true
}

uninstall_agent() {
    step "Removing the Network Optimizer agent"
    note "${SERVICE_NAME} + ${INSTALL_DIR}"
    # Whether this install ever set up the speed test (and thus borrowed nginx) - so
    # the summary only mentions nginx/AppArmor when they were actually involved.
    local had_speedtest=0
    [ -f "/etc/systemd/system/${SPEEDTEST_SERVICE}.service" ] && had_speedtest=1
    stop_and_reap_agent
    remove_gateway_blocklist
    remove_wan_flood
    rm -f "/etc/systemd/system/${SERVICE_NAME}.service" \
          "/etc/systemd/system/${SPEEDTEST_SERVICE}.service" \
          "/etc/systemd/system/multi-user.target.wants/${SERVICE_NAME}.service"
    systemctl daemon-reload 2>/dev/null || true
    systemctl reset-failed "${SERVICE_NAME}.service" "${SPEEDTEST_SERVICE}.service" 2>/dev/null || true
    remove_apparmor_override
    rm -rf "$INSTALL_DIR"
    # Never report success while the agent is still alive - a survivor keeps serving
    # iperf3 and relaying speed-test results to the central server.
    if agent_running; then
        err "Agent process is STILL running after teardown (PID(s): $(agent_pids | tr '\n' ' ')). Kill it manually (e.g. kill -9 <pid>) and re-run --uninstall."
    fi
    if [ "${AA_OVERRIDE_REMOVED:-0}" = 1 ]; then
        ok "Agent removed, including the AppArmor override it had added. The host's own nginx is untouched."
    elif [ "$had_speedtest" = 1 ]; then
        ok "Agent removed. The host's own nginx is untouched."
    else
        ok "Agent removed."
    fi
    printf '\n'
}

[ "$(id -u)" -eq 0 ] || err "Run as root (needed to manage the systemd service): sudo bash install-native.sh ..."
command -v systemctl >/dev/null 2>&1 || err "systemd is required (systemctl not found)"

# Teardown short-circuits the install: needs neither --server nor a token.
if [ "$UNINSTALL" = true ]; then
    uninstall_agent
    exit 0
fi

# This is the separate-box installer: it targets /opt, installs an unfenced
# service unit, and can host the LAN speed test - all wrong on a UniFi gateway,
# where the identical unit name would clobber the memory-fenced on-gateway
# install and re-enroll it as a new agent. ubnt-device-info ships on every
# UniFi OS gateway and nowhere else, so its presence is the refusal signal.
# (--uninstall above is deliberately NOT guarded: cleaning up a mistaken
# install on a gateway must always be possible.)
if [ "$FORCE_NATIVE" != true ] && command -v ubnt-device-info >/dev/null 2>&1; then
    err "This host is a UniFi OS gateway ($(ubnt-device-info model 2>/dev/null || echo model unknown)) - use the on-gateway installer instead:
  curl -fsSL https://raw.githubusercontent.com/Ozark-Connect/NetworkOptimizer/main/scripts/agent/install-agent-gateway.sh | bash -s -- --server ... --token ...
Re-run with --force-native to override (not recommended: the gateway installer adds the memory fence and gateway-safe speed test setup)."
fi

[ -n "$SERVER" ] || err "--server is required (the central server's HTTPS address)"
case "$SERVER" in
    https://*) ;;
    *) err "--server must be an https:// URL (the agent refuses cleartext)" ;;
esac
command -v curl >/dev/null 2>&1 || err "curl is required"

# Map machine architecture to the published self-contained runtime identifier.
case "$(uname -m)" in
    x86_64|amd64) RID="linux-x64" ;;
    aarch64|arm64) RID="linux-arm64" ;;
    *) err "Unsupported architecture: $(uname -m). Build from source (see the agent README)." ;;
esac

printf '\n%sNetwork Optimizer on-site agent%s\n' "$_b" "$_rst"
note "Installing to ${INSTALL_DIR}  (${RID})"
preflight_server "${INSTALL_DIR}/agent.json" stop
mkdir -p "$INSTALL_DIR"

# Binaries are downloaded to a temp name and renamed into place: writing over a
# binary while it is running fails with ETXTBSY, but rename swaps the directory
# entry and any running process keeps its old inode until the restart below.

step "Downloading binaries"
# Agent binary
curl -fsSL "${RELEASE_BASE}/NetworkOptimizer.Agent-${RID}" -o "${INSTALL_DIR}/NetworkOptimizer.Agent.new"
chmod +x "${INSTALL_DIR}/NetworkOptimizer.Agent.new"
mv -f "${INSTALL_DIR}/NetworkOptimizer.Agent.new" "${INSTALL_DIR}/NetworkOptimizer.Agent"
ok "agent (${RID})"

# On a 64K-page kernel (some arm64 servers, EFG and UDM-Beast class gateways) .NET's default regions GC
# refuses large allocations with memory free; the segments GC (libclrgc.so) does not. A module from another
# runtime than the binary's stops the agent from starting, and "latest" can move between the two
# downloads, so both runtime stamps must match. Any miss keeps the default GC.
GC_ENV=""
if [ "$RID" = "linux-arm64" ] && [ "$(getconf PAGESIZE 2>/dev/null)" = "65536" ]; then
    GC_NEW="${INSTALL_DIR}/libclrgc.so.new"
    if curl -fsL "${RELEASE_BASE}/libclrgc-${RID}.so" -o "$GC_NEW" 2>/dev/null; then
        BIN_RT=$(grep -ao '@(#)Version [0-9.]*' "${INSTALL_DIR}/NetworkOptimizer.Agent" 2>/dev/null | head -n1 || true)
        GC_RT=$(grep -ao '@(#)Version [0-9.]*' "$GC_NEW" 2>/dev/null | head -n1 || true)
        if [ -n "$BIN_RT" ] && [ "$BIN_RT" = "$GC_RT" ]; then
            mv -f "$GC_NEW" "${INSTALL_DIR}/libclrgc.so"
            GC_ENV="Environment=DOTNET_GCName=libclrgc.so"
            ok "segments GC (this host uses 64K memory pages)"
        else
            rm -f "$GC_NEW"
            warn "this host uses 64K memory pages, but the GC module does not match this agent build: keeping the default GC"
        fi
    else
        rm -f "$GC_NEW"
        warn "this host uses 64K memory pages, but this release has no GC module for them: keeping the default GC"
    fi
fi

# uwnspeedtest binary for site-local WAN speed tests; the agent resolves it next
# to itself (AppContext.BaseDirectory/uwnspeedtest).
curl -fsSL "${RELEASE_BASE}/uwnspeedtest-${RID}" -o "${INSTALL_DIR}/uwnspeedtest.new"
chmod +x "${INSTALL_DIR}/uwnspeedtest.new"
mv -f "${INSTALL_DIR}/uwnspeedtest.new" "${INSTALL_DIR}/uwnspeedtest"
ok "WAN speed test helper"

# iperf3 runs the client leg of LAN speed tests the server starts, on every agent, and the
# iperf3 server with --lan-speed-test. Best effort: without it the agent still installs, and
# those tests fail with a message that names the missing binary.
install_iperf3() {
    command -v iperf3 >/dev/null 2>&1 && return 0
    # stdin is closed for the package manager: under `curl | bash` it is this script.
    if command -v apt-get >/dev/null 2>&1; then
        # Debian's package can run its own iperf3 daemon, which would hold port 5201.
        echo "iperf3 iperf3/start_daemon boolean false" | debconf-set-selections >/dev/null 2>&1 || true
        { apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq iperf3; } </dev/null >/dev/null 2>&1 || true
    elif command -v dnf >/dev/null 2>&1; then dnf install -y -q iperf3 </dev/null >/dev/null 2>&1 || true
    elif command -v yum >/dev/null 2>&1; then yum install -y -q iperf3 </dev/null >/dev/null 2>&1 || true
    elif command -v apk >/dev/null 2>&1; then apk add --no-cache iperf3 </dev/null >/dev/null 2>&1 || true
    fi
    command -v iperf3 >/dev/null 2>&1
}
if install_iperf3; then
    ok "iperf3"
else
    warn "could not install iperf3 automatically - install it to run LAN speed tests from this agent."
fi

CONFIG="${INSTALL_DIR}/agent.json"

# Whether this host is a UniFi OS gateway, for agent.json's onGateway key. The refusal
# above means this normally answers false; under --force-native on a real gateway,
# ubnt-device-info is present and the truth wins over the override.
ON_GATEWAY=false
command -v ubnt-device-info >/dev/null 2>&1 && ON_GATEWAY=true

step "Configuring the agent"
# Preserve an already-enrolled config so re-running the installer (e.g. to update the
# binary) never wipes the persisted agent key. A token on top of an enrolled config
# re-enrolls ONLY when the server no longer accepts the existing key (agent removed or
# disabled): a saved install command carries its original, already-used token, and
# re-running it is how people upgrade, so discarding a working key on that would loop
# the agent on a dead token. The probe is the heartbeat every agent version already sends.
if grep -q '"agentKey"' "$CONFIG" 2>/dev/null; then
    if [ -n "$TOKEN" ]; then
        CURRENT_KEY=$(sed -n 's/^[[:space:]]*"agentKey":[[:space:]]*"\([^"]*\)".*/\1/p' "$CONFIG" | head -n 1)
        SERVER_URL=$(sed -n 's/^[[:space:]]*"serverUrl":[[:space:]]*"\([^"]*\)".*/\1/p' "$CONFIG" | head -n 1)
        [ -n "$SERVER_URL" ] || SERVER_URL="$SERVER"
        CURL_TLS=""
        if [ "$INSECURE" = true ] || grep -q '"ignoreSslErrors":[[:space:]]*true' "$CONFIG"; then CURL_TLS="-k"; fi
        KEY_STATUS=$(curl -s -o /dev/null -w '%{http_code}' --max-time 15 $CURL_TLS \
            -H 'Content-Type: application/json' -d "{\"agentKey\":\"${CURRENT_KEY}\"}" \
            "${SERVER_URL%/}/api/public/agents/heartbeats" 2>/dev/null || true)   # unreachable: 000, not a set -e exit
        case "$KEY_STATUS" in
            204)
                note "Existing enrollment is still valid - keeping the agent key (the token is not needed)"
                ;;
            401)
                note "The server no longer accepts this agent's key - re-enrolling with the token"
                cp -p "$CONFIG" "${CONFIG}.bak"
                note "Previous config saved to ${CONFIG}.bak"
                sed -i -e '/^[[:space:]]*"agentKey":/d' -e '/^[[:space:]]*"siteSlug":/d' "$CONFIG"
                if grep -q '"enrollmentToken"' "$CONFIG"; then
                    sed -i "s|\"enrollmentToken\": *[^,]*|\"enrollmentToken\": \"${TOKEN}\"|" "$CONFIG"
                else
                    sed -i "0,/{/s/{/{\n  \"enrollmentToken\": \"${TOKEN}\",/" "$CONFIG"
                fi
                # A deleted last property leaves a trailing comma behind.
                sed -i -z 's/,\([[:space:]]*\)}/\1}/' "$CONFIG"
                ok "Updated ${CONFIG}"
                ;;
            *)
                warn "Could not verify the existing key with ${SERVER_URL} (HTTP ${KEY_STATUS}) - keeping agent.json unchanged. Re-run once the server is reachable, or remove the agent in the app to force a fresh enrollment."
                ;;
        esac
    else
        note "Existing enrollment found - keeping agent.json"
    fi
    # Upgrades keep the enrolled config, so the on-gateway key is ADDED when missing (#1108).
    if ! grep -q '"onGateway"' "$CONFIG"; then
        sed -i "0,/{/s/{/{\n  \"onGateway\": ${ON_GATEWAY},/" "$CONFIG"
    fi
    # ...except the speed test port, when this run asked for a different one. nginx's listener is
    # rewritten below either way, and the agent announces the port from here - so leaving this
    # alone would have the agent advertising a port it no longer serves, which is precisely the
    # mismatch the announcement exists to prevent.
    if [ "$PORT_REQUESTED" = true ]; then
        if grep -q '"lanSpeedTestPort"' "$CONFIG"; then
            sed -i "s/\"lanSpeedTestPort\": *[0-9]*/\"lanSpeedTestPort\": ${SPEED_TEST_PORT}/" "$CONFIG"
        else
            sed -i "s/\"lanSpeedTest\": true/\"lanSpeedTest\": true,\n  \"lanSpeedTestPort\": ${SPEED_TEST_PORT}/" "$CONFIG"
        fi
        note "Speed test port set to ${SPEED_TEST_PORT} in agent.json"
    fi
else
    [ -n "$TOKEN" ] || err "--token is required for a first-time install"
    {
        echo "{"
        echo "  \"serverUrl\": \"${SERVER%/}\","
        echo "  \"tunnelUrl\": \"${SERVER%/}\","
        echo "  \"enrollmentToken\": \"${TOKEN}\","
        echo "  \"onGateway\": ${ON_GATEWAY},"
        printf '  "ignoreSslErrors": %s' "$INSECURE"
        if [ "$LAN_SPEED_TEST" = true ]; then
            printf ',\n  "lanSpeedTest": true'
            # The agent announces this to the server, so in-app speed test links follow it.
            [ "$SPEED_TEST_PORT" != "24443" ] && printf ',
  "lanSpeedTestPort": %s' "$SPEED_TEST_PORT"
        fi
        printf '\n}\n'
    } > "$CONFIG"
    ok "Wrote ${CONFIG}"
fi

# nginx serves the OpenSpeedTest page + the throughput-critical transfer legs
# (sendfile, 10 GbE); the agent's loopback relay (127.0.0.1:24042) forwards result
# posts to the central server. Only needed with --lan-speed-test.
#
# We run our OWN dedicated nginx master - its own config, webroot, pidfile, and
# systemd unit (netopt-speedtest-nginx) - and NEVER touch any system nginx the host
# may already run (a reverse proxy, a NAS appliance's web UI, etc.). Dropping a
# conf.d file and running `systemctl restart nginx` would hijack or bounce that
# unrelated instance, which is unacceptable. We only borrow the nginx *binary*.
if [ "$LAN_SPEED_TEST" = true ]; then
    step "Setting up the LAN speed test (nginx)"
    if ! command -v nginx >/dev/null 2>&1; then
        if command -v apt-get >/dev/null 2>&1; then apt-get update -qq && apt-get install -y -qq nginx
        elif command -v dnf >/dev/null 2>&1; then dnf install -y -q nginx
        elif command -v yum >/dev/null 2>&1; then yum install -y -q nginx
        elif command -v apk >/dev/null 2>&1; then apk add --no-cache nginx
        else warn "could not install nginx automatically - install it and re-run to enable the LAN speed test."; fi
    fi

    NGINX_BIN="$(command -v nginx 2>/dev/null || echo /usr/sbin/nginx)"
    if [ -x "$NGINX_BIN" ]; then
        # Webroot lives beside the deployables, not in /usr/share/nginx/html (which
        # may belong to the system nginx or sit on a read-only root on appliances).
        # A port something else holds would stop nginx from starting at all. A taken page port skips
        # the speed test (its start is the last step, after the agent is up); a taken handoff port
        # turns the handoff off. A port our current config already listens on is ours: no check.
        SPEEDTEST_OK=true
        if ! grep -qE "^[[:space:]]*listen[[:space:]]+(\[::\]:)?${SPEED_TEST_PORT}[[:space:];]" "${INSTALL_DIR}/nginx-speedtest-server.conf" 2>/dev/null \
            && port_listening "$SPEED_TEST_PORT"; then
            SPEEDTEST_OK=false
            warn "port ${SPEED_TEST_PORT} is in use on this host - skipping the LAN speed test (pick another with --speed-test-port)."
        fi
        if [ "$HTTP_PORT" != "0" ] \
            && ! grep -qE "^[[:space:]]*listen[[:space:]]+(\[::\]:)?${HTTP_PORT}[[:space:];]" "${INSTALL_DIR}/nginx-speedtest-server.conf" 2>/dev/null; then
            if port_listening "$HTTP_PORT"; then
                warn "port ${HTTP_PORT} is in use on this host - plain HTTP handoff off, the test stays on HTTPS (pick another with --speed-test-http-port)."
                HTTP_PORT=0
                HTTP_PORT_NOTE=" // off: port in use, rechecked on the next install run"
            fi
        fi
        WEBROOT="${INSTALL_DIR}/speedtest-web"
        RAW="https://raw.githubusercontent.com/Ozark-Connect/NetworkOptimizer/${ASSETS_REF}"
        mkdir -p "$WEBROOT/assets/js"
        note "Fetching the OpenSpeedTest page"
        TARBALL="$(mktemp)"; TMPX="$(mktemp -d)"
        curl -fsSL "https://github.com/Ozark-Connect/NetworkOptimizer/archive/${ASSETS_REF}.tar.gz" -o "$TARBALL"
        # GitHub names the archive's top dir after the ref, with / turned into -.
        tar -xzf "$TARBALL" -C "$TMPX" --strip-components=3 "NetworkOptimizer-$(echo "$ASSETS_REF" | tr '/' '-')/src/OpenSpeedTest"
        cp -r "$TMPX/." "$WEBROOT/"
        rm -rf "$TARBALL" "$TMPX"

        # Results relay same-origin through the agent (overrides the placeholder config.js).
        cat > "$WEBROOT/assets/js/config.js" <<'CFGJS'
var saveData = true;
var saveDataURL = window.location.protocol + "//" + window.location.host + "/api/public/speedtest/results";
var apiPath = "/api/public/speedtest/results";
var externalServerId = "";
var clientResultsUrl = window.location.protocol + "//" + window.location.host + "/client-speedtest";
var OpenSpeedTestdb = "";
CFGJS
        echo "var plainHttpPort = ${HTTP_PORT};${HTTP_PORT_NOTE}" >> "$WEBROOT/assets/js/config.js"
        # World-readable so nginx's unprivileged workers can serve it wherever the
        # install dir lives (e.g. under /root on some appliances).
        chmod -R a+rX "$WEBROOT"

        # Our server block + standalone wrapper - the exact same two files the Docker
        # image uses, so the nginx config has a single source. Webroot repointed to the
        # install dir; the wrapper's placeholder paths filled in for this install so it
        # runs as an independent master rather than a system-nginx drop-in.
        curl -fsSL "$RAW/docker/agent/nginx.conf" -o "${INSTALL_DIR}/nginx-speedtest-server.conf"
        sed -i "s#root /usr/share/nginx/html;#root ${WEBROOT};#" "${INSTALL_DIR}/nginx-speedtest-server.conf"

        # Serve on a different port when asked. Only the public listener moves; the loopback
        # relay stays where the agent binary expects it. The agent announces the port it was
        # given, so the server's links follow without being told separately.
        if [ "$SPEED_TEST_PORT" != "24443" ]; then
            sed -i "/listen/ s/24443/${SPEED_TEST_PORT}/" "${INSTALL_DIR}/nginx-speedtest-server.conf"
            note "LAN speed test page on port ${SPEED_TEST_PORT}"
        fi
        # The plain HTTP twin listener the HTTPS page hands the test to (0 removes it).
        if [ "$HTTP_PORT" = "0" ]; then
            sed -i '/listen.*24080/d' "${INSTALL_DIR}/nginx-speedtest-server.conf"
            note "Plain HTTP handoff off - the whole test runs on HTTPS"
        elif [ "$HTTP_PORT" != "24080" ]; then
            sed -i "/listen/ s/24080/${HTTP_PORT}/" "${INSTALL_DIR}/nginx-speedtest-server.conf"
            note "Plain HTTP handoff on port ${HTTP_PORT}"
        fi

        if [ "${AGENT_SPEEDTEST_TLS:-1}" = "0" ]; then
            # Self-signed TLS opt-out (AGENT_SPEEDTEST_TLS=0 at install time): serve the
            # speed test listener as plain http - for sites already behind their own
            # reverse proxy / TLS, or shaving TLS overhead on high-throughput LANs. Strips
            # ssl from the listener, drops the ssl_* directives, skips cert generation.
            # The app side must then reach this agent via an http:// per-site speed-test
            # URL override (the app defaults to https).
            sed -i \
                -e 's/^\([[:space:]]*listen[[:space:]][^;]*\) ssl\([^;]*;\)/\1\2/' \
                -e '/^[[:space:]]*ssl_/d' \
                "${INSTALL_DIR}/nginx-speedtest-server.conf"
            note "AGENT_SPEEDTEST_TLS=0 - serving plain http on port ${SPEED_TEST_PORT}"
        else
            # Persisted self-signed cert for the LAN speed test's TLS listener (secure context
            # for the browser Geolocation API / GPS-tagged results, no per-site reverse proxy).
            # SANs cover the host's LAN IPs + hostname; persisted so a client's browser trust
            # exception survives restarts. Wire the cert paths into the server block.
            CERTDIR="${INSTALL_DIR}/speedtest-tls"
            mkdir -p "$CERTDIR"
            if [ ! -f "$CERTDIR/cert.pem" ] && command -v openssl >/dev/null 2>&1; then
                IPS=$(hostname -I 2>/dev/null || echo)
                SAN="DNS:$(hostname),DNS:localhost"
                for ip in $IPS; do SAN="$SAN,IP:$ip"; done
                CN=$(echo "$IPS" | awk '{print $1}')
                openssl req -x509 -newkey rsa:2048 -nodes -days 3650 \
                    -keyout "$CERTDIR/key.pem" -out "$CERTDIR/cert.pem" \
                    -subj "/CN=${CN:-agent}" -addext "subjectAltName=$SAN" >/dev/null 2>&1 \
                    && chmod 600 "$CERTDIR/key.pem" \
                    || warn "self-signed cert generation failed - the LAN speed test won't serve over TLS."
            fi
            sed -i \
                -e "s#__CERTFILE__#${CERTDIR}/cert.pem#" \
                -e "s#__KEYFILE__#${CERTDIR}/key.pem#" \
                "${INSTALL_DIR}/nginx-speedtest-server.conf"
        fi

        curl -fsSL "$RAW/docker/agent/nginx-standalone.conf" -o "${INSTALL_DIR}/nginx-speedtest.conf"
        sed -i \
            -e "s#__PIDFILE__#${INSTALL_DIR}/nginx.pid#" \
            -e "s#__ERRORLOG__#${INSTALL_DIR}/nginx-error.log#" \
            -e "s#__SERVERCONF__#${INSTALL_DIR}/nginx-speedtest-server.conf#" \
            "${INSTALL_DIR}/nginx-speedtest.conf"

        # Temp paths under the install dir, set before any `nginx -t` below: the borrowed
        # binary's compiled-in ones belong to the host's own nginx (/var/lib/nginx/* on
        # Debian), and a master (even `nginx -t`) re-owns them to its worker user, locking the
        # host nginx's workers out of buffering uploads and proxied responses.
        TEMPDIR="${INSTALL_DIR}/nginx-temp"
        mkdir -p "$TEMPDIR"
        sed -i "s#^http {#http {\n    client_body_temp_path ${TEMPDIR}/client_body;\n    proxy_temp_path ${TEMPDIR}/proxy;\n    fastcgi_temp_path ${TEMPDIR}/fastcgi;\n    uwsgi_temp_path ${TEMPDIR}/uwsgi;\n    scgi_temp_path ${TEMPDIR}/scgi;#" \
            "${INSTALL_DIR}/nginx-speedtest.conf"
        # Every compiled temp path, plus the five every build has, must now point at ours. A
        # build with one we do not override skips the speed test rather than take it.
        TEMP_DIRECTIVES="client_body_temp_path proxy_temp_path fastcgi_temp_path uwsgi_temp_path scgi_temp_path"
        for opt in $("$NGINX_BIN" -V 2>&1 | tr ' ' '\n' | sed -n 's/^--http-\(.*\)-temp-path=.*/\1/p'); do
            TEMP_DIRECTIVES="$TEMP_DIRECTIVES $(echo "$opt" | tr '-' '_')_temp_path"
        done
        for d in $(echo "$TEMP_DIRECTIVES" | tr ' ' '\n' | sort -u); do
            if ! grep -qE "^[[:space:]]*${d}[[:space:]]+${TEMPDIR}/" "${INSTALL_DIR}/nginx-speedtest.conf"; then
                SPEEDTEST_OK=false
                warn "this host's nginx has a temp path (${d}) the speed test does not override, so starting it would take that directory from the host's own nginx. Skipping the LAN speed test."
            fi
        done

        # If the install dir isn't world-traversable (e.g. under /root, mode 700),
        # unprivileged nginx workers can't reach the webroot and every request 403s.
        # Run the workers as root in that case so the page serves wherever it lives;
        # a world-traversable dir (the /opt default) keeps the safer unprivileged user.
        if _webroot_needs_root_worker "$WEBROOT"; then
            sed -i "1i user root;" "${INSTALL_DIR}/nginx-speedtest.conf"
            note "${INSTALL_DIR} isn't world-traversable, so the speed test nginx runs its workers as root"
        fi

        # Dedicated systemd unit for OUR nginx master - separate from the system one.
        cat > /etc/systemd/system/netopt-speedtest-nginx.service <<UNIT
[Unit]
Description=Network Optimizer LAN speed test (nginx)
# The speed test only matters when the agent is up (results relay through the
# agent on 24042), so bind nginx's lifecycle to the agent: it starts after the
# agent and stops whenever the agent stops or crashes. Mirrors the Docker
# single-container model where the agent is PID 1 and nginx dies with it.
After=network-online.target netopt-agent.service
Wants=network-online.target
BindsTo=netopt-agent.service

[Service]
Type=forking
PIDFile=${INSTALL_DIR}/nginx.pid
ExecStartPre=${NGINX_BIN} -t -c ${INSTALL_DIR}/nginx-speedtest.conf
ExecStart=${NGINX_BIN} -c ${INSTALL_DIR}/nginx-speedtest.conf
ExecReload=${NGINX_BIN} -s reload -c ${INSTALL_DIR}/nginx-speedtest.conf
ExecStop=${NGINX_BIN} -s quit -c ${INSTALL_DIR}/nginx-speedtest.conf
Restart=always
RestartSec=5

# Enabling under the AGENT's .wants (not multi-user's): BindsTo above stops
# nginx with the agent but never starts it again, so hook the start side to the
# agent too - every agent start (boot, deploys, manual restarts, the async-I/O
# watchdog's self-restart) relights nginx. Lives here in the nginx unit so the
# dependency only exists on installs that actually include the speed test.
[Install]
WantedBy=netopt-agent.service
UNIT

        # If the first test fails only because an enforcing AppArmor profile denies
        # our install dir, add a local override and let the re-test below decide. This
        # is skipped entirely when the test already passes, so working hosts are
        # untouched.
        if [ "$SPEEDTEST_OK" != true ]; then
            # Never even `nginx -t` it, and keep an earlier install's enabled unit from
            # starting at the end of this run.
            systemctl disable --now --quiet netopt-speedtest-nginx.service 2>/dev/null || true
        elif ! "$NGINX_BIN" -t -c "${INSTALL_DIR}/nginx-speedtest.conf" >/dev/null 2>&1; then
            maybe_fix_apparmor_nginx
        fi

        if [ "$SPEEDTEST_OK" != true ]; then
            :
        elif "$NGINX_BIN" -t -c "${INSTALL_DIR}/nginx-speedtest.conf" >/dev/null 2>&1; then
            systemctl daemon-reload
            # Enable now, but START it below, after the agent unit is installed and
            # running - nginx BindsTo the agent, so starting it before the agent exists
            # would immediately stop it again.
            # reenable (not enable): converges upgrade re-runs onto the current
            # WantedBy - enable alone would leave a stale multi-user.target.wants
            # symlink from installs made before nginx was wanted by the agent.
            systemctl reenable --quiet netopt-speedtest-nginx.service
            START_SPEEDTEST_NGINX=1
            ok "LAN speed test ready on port ${SPEED_TEST_PORT} (starts with the agent)"
        else
            warn "nginx config test failed - the LAN speed test page won't serve."
            print_speedtest_apparmor_hint
            note "Diagnose: sudo $NGINX_BIN -t -c ${INSTALL_DIR}/nginx-speedtest.conf"
        fi
    fi
fi

# systemd unit
step "Installing the agent service"
cat > "/etc/systemd/system/${SERVICE_NAME}.service" <<UNIT
[Unit]
Description=Network Optimizer Agent (${SERVICE_NAME})
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
WorkingDirectory=${INSTALL_DIR}
ExecStart=${INSTALL_DIR}/NetworkOptimizer.Agent
${GC_ENV}
Restart=always
RestartSec=5

[Install]
WantedBy=multi-user.target
UNIT
# The manual 64K-page test drop-in (2026-11): the unit above now carries the setting, matched to this binary.
rm -f "/etc/systemd/system/${SERVICE_NAME}.service.d/gc.conf"
rmdir "/etc/systemd/system/${SERVICE_NAME}.service.d" 2>/dev/null || true

systemctl daemon-reload
systemctl enable --quiet "${SERVICE_NAME}.service"
# restart (not `enable --now`) so an upgrade re-run moves an already-running
# agent onto the new binary; it starts a stopped/fresh service just the same
systemctl restart "${SERVICE_NAME}.service"
ok "${SERVICE_NAME}.service installed and started"

# nginx is bound to the agent (BindsTo), so it was stopped by the agent restart
# (or was never started - starting it before the agent exists would immediately
# stop it again). Start it whenever its unit is enabled: fresh install with the
# speed test, or an upgrade re-run on a box that already had it.
if [ "${START_SPEEDTEST_NGINX:-0}" = 1 ] || systemctl is-enabled --quiet netopt-speedtest-nginx.service 2>/dev/null; then
    systemctl start netopt-speedtest-nginx.service
fi

step "Done"
ok "Agent installed and running"
note "It enrolls, then holds a tunnel to ${SERVER%/} - watch it come Online in the web UI."
# Run through sudo by a regular user, who needs sudo again to read the system journal.
LOG_SUDO=""
if [ -n "${SUDO_USER:-}" ] && [ "${SUDO_USER}" != root ]; then LOG_SUDO="sudo "; fi
note "Logs:   ${LOG_SUDO}journalctl -u ${SERVICE_NAME} -f"
DIR_ARG=""
[ "$INSTALL_DIR" != "/opt/netopt-agent" ] && DIR_ARG=" --dir \"${INSTALL_DIR}\""
note "Remove: curl -fsSL https://raw.githubusercontent.com/Ozark-Connect/NetworkOptimizer/main/scripts/agent/install-native.sh | sudo bash -s -- --uninstall${DIR_ARG}"
printf '\n'
