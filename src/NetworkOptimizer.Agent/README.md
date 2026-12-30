# Network Optimizer On-Site Agent

Runs at a remote site and reports back to a central Network Optimizer server.
Capabilities: enrollment, a persistent outbound gRPC tunnel with REST
heartbeat fallback, latency/loss probing (with per-WAN source IP binding),
SNMP monitoring relay, TCP proxying into the site over the tunnel (SSH to the
gateway and devices, and the UniFi Console), and LAN speed test serving
(OpenSpeedTest page + iperf3).

The agent connects to a **single URL** - the central server's reverse-proxied
HTTPS address (the same host you open the app at, derived from the server's
`REVERSE_PROXIED_HOST_NAME`, plus `REVERSE_PROXIED_PORT` when the proxy's
front-end port is not 443). Both the enrollment/heartbeat REST calls and the
gRPC tunnel travel through that one host; the reverse proxy fans them out to the
right port (see [Reverse proxy](#reverse-proxy)). The agent only ever speaks
HTTPS, and never accepts inbound connections - it dials out.

That host must be reachable from the site: over a VPN, or at a public address.
For a public address on a UniFi gateway at the server's site, that is a port
forward of 443/TCP to the reverse proxy (**UniFi Network > Settings > Policy
Table > Port Forwarding**). The site itself needs no inbound access.

## Where your data goes

The agent sends data to one place: the Network Optimizer server whose URL you
install it with. It sends nothing to Ozark Connect. There is no telemetry, no
analytics, and no usage reporting.

- **Self-hosted Network Optimizer:** that server is yours, so everything the
  agent collects stays on your infrastructure. Personal use needs no license
  key, so nothing at all goes to Ozark Connect. A licensed install checks its key
  with `licensing.ozarkconnect.net`, sending only the key, a random installation
  ID, the app version, and the site count. A perpetual key checks at activation
  and once more 30 days later, then never again; a term key checks daily in the
  30 days before it expires, so a renewal is picked up (see
  [Licensing and firewalls](../../README.md#multi-site-support)).
- **Hosted Network Optimizer:** the agent's URL is your organization on the
  hosted service at `optimizer.ozarkconnect.net`, reached through Cloudflare.
  Your data is kept there, isolated to your organization, and used only to run,
  secure, troubleshoot, and support the service. It is never sold or shared, and
  only Ozark Connect's own team works with it. Every credential you enter is
  encrypted with a key unique to your organization; close your account and that
  key is destroyed, so those credentials become unreadable. The
  [Privacy Policy](https://ozarkconnect.net/privacy) and the
  [hosted terms](https://ozarkconnect.net/network-optimizer/hosted-terms) set
  this out in full.

Over that connection the agent carries probe and SNMP results, the console and
SSH sessions the server opens through it, and Live Traffic. Live Traffic's
per-flow and DNS detail leaves the gateway only while someone is viewing it, and
is never stored.

## When you need an agent

The on-site agent is the recommended way to bring a site online: one outbound
HTTPS tunnel, no VPN and no port-forwarding at the site, works behind CGNAT,
nothing new to deploy between sites. It proxies that site's **UniFi Console, SNMP, and device
SSH**, hosts the site's own probes and speed tests, and unlocks the full feature
set.

If you already reach a site over a site-to-site VPN (or a public address), you
can onboard it with no agent and still get a solid floor - management, auditing,
and SNMP work directly. The agent adds the site's own monitoring and performance
layer on top. What works each way:

| Capability | Without an agent (site reachable over VPN) |
|---|---|
| Security Audit | Yes - UniFi Console API + gateway SSH |
| Wi-Fi Optimizer | Yes - Console API |
| Config Optimizer / Performance Tweaks | Yes - gateway SSH |
| Threat Intelligence | Yes - Console API + threat feeds |
| WAN Steering | Yes - gateway SSH |
| Adaptive SQM | Yes - gateway SSH |
| SNMP device health (CPU/mem/temp, interfaces, SFP) | Yes - the server polls SNMP directly |
| Latency / packet-loss probing | Needs agent - probes from *inside* the site; a server-side probe measures the wrong path |
| ISP Health + Upstream Path Discovery | Needs agent - path discovery and latency targets run from the site |
| LAN / WAN / Client speed tests | Needs agent - tests must originate inside the site |
| Cable Modem / ONT / Cellular / Starlink status | Only if the management IP is VPN-routable (often `192.168.100.x` and not); otherwise needs the agent |
| Multi-WAN monitoring (per-WAN latency, loss, path analysis) | Needs agent - each WAN needs a Vantage bound to an agent that can probe from it (easiest with an agent on the gateway itself); see [Monitoring additional WANs](#monitoring-additional-wans) |

Bottom line: the agent gets you everything with zero new inter-site
infrastructure, and it's the only path for a site you can't already reach. A
site-to-site VPN gets you the management/audit/SNMP floor without an agent; ISP
Health, path discovery, site-vantage latency/loss, multi-WAN monitoring, and
speed tests are the agent's to add.

## Where to run it

The agent is light. It's a self-contained binary - a Docker image or a
bare-metal systemd service, no database and no .NET runtime to install - and
management, SNMP, and probing barely register. A low-power arm64 or amd64 box, a
Raspberry Pi-class SBC, or a spare VM/LXC on a hypervisor or server you already
run is plenty. Both arm64 and amd64 builds are published.

The only part that scales with hardware is **LAN speed testing**, and even that
is forgiving: to measure multi-gig you need a NIC and link that can carry it,
but nginx serves the transfer legs with `sendfile`, so pretty limited hardware
handles 2.5 GbE fine and most multi-core hardware from the last decade saturates
10 GbE without breaking a sweat. Match the box to the LAN speed you actually
want to test.

### On a UniFi gateway (on-box)

You can also run the agent directly on the UniFi gateway itself instead of a
separate site box - any current UniFi OS gateway (UCG, UXG, UDM, UDR, EFG lines).
There is no model gate: the installer checks free memory, not the model, so
any gateway with the headroom works. The published
`linux-arm64` build runs on UniFi OS (Debian, glibc 2.31, systemd); the
`install-agent-gateway.sh` installer (below, and generated for you in the setup
wizard) puts it under `/data` so it persists, with a systemd unit tuned for a
shared router - workstation GC plus a memory limit (256 MB soft, 512 MB hard) as
a safety backstop. In practice it uses 100-170 MB and 2-3 CPU-seconds a minute,
under 1.2% of a 4-core gateway's CPU (measured on a UXG-Fiber, two UCG-Fibers,
and a UDR7, 2026-11). Polling SNMP every 2 seconds instead of the default 5
raised it to about 7 CPU-seconds a minute (2.8%). On a gateway with less free
memory, the .NET garbage collector scales its memory use down a bit from these
figures. The limit only bounds a
worst-case fault, keeping it well clear of routing and IPS. Even a 2 GB gateway
has ample headroom.

The LAN speed test is optional here (`--lan-speed-test`). Higher-end gateways
like the EFG and UDM-Beast can max out 10 Gbps; the UXG/UCG-Fiber class sees
2.5-5 Gbps with IPS on, and the UDR7 and other IPQ5332 gateways 1-2.5 Gbps. A running test loads the gateway for its duration. For faster LAN
numbers, run a Docker or bare-metal agent on a separate box (and size that box
to the LAN speed, per above).

On a gateway, networks with IPS enabled send slower: UniFi turns off the
offloads on those bridges so IPS can inspect traffic. A network excluded from
IPS tests faster, but only for clients on that network.

It survives UniFi OS firmware upgrades with nothing to re-run: on UniFi OS the
root filesystem is an overlay whose writable upper layer is the persistent
`/data` partition, so the binary, config, and the systemd unit under
`/etc/systemd/system` all live on persistent storage and carry across a firmware
upgrade untouched (the same reason udm-boot survives). The one trade-off to weigh
is isolation: putting the agent on the gateway gives up the "segment the agent
box" hardening described under Security and hardening.

## Install

Start in **Settings > Multi-Site / Agents > (site) > Configuration**, with **Set up agent**
(or **Add Agent** if the site already has one). The app shows an install command
for each deployment shape, with the server URL and enrollment token filled in.
Copy one and run it on the agent box. For an agent on the UniFi gateway, **Run It
for Me** runs the command over SSH for you and shows its output. It appears when
the site's gateway SSH is configured and the gateway answers.

Every shape dials out to the central server over HTTPS only, with no inbound
access to the site. The commands below are the same ones, for reference and for
the flags each accepts. After installing, see [Check that it connected](#check-that-it-connected).

### UniFi gateway

To run the agent on the gateway itself (any current UniFi OS gateway)
rather than a separate box, use the gateway installer. It installs to `/data`
(persistent on UniFi OS) with a memory-fenced systemd unit, monitoring by default;
add `--lan-speed-test` to host the LAN speed test. UniFi gateways SSH in as root,
so no `sudo`:

```bash
curl -fsSL https://raw.githubusercontent.com/Ozark-Connect/NetworkOptimizer/main/scripts/agent/install-agent-gateway.sh | bash -s -- \
  --server "https://optimizer.example.com" \
  --token  "noa_..."
```

The install directory is fixed at `/data/netopt-agent` (there is no `--dir`): only `/data`
survives a UniFi OS firmware upgrade, so the gateway agent is deliberately not relocatable. See
[On a UniFi gateway (on-box)](#on-a-unifi-gateway-on-box) for the footprint, firmware-upgrade
persistence, and the isolation trade-off.

### Docker

```bash
curl -fsSL https://raw.githubusercontent.com/Ozark-Connect/NetworkOptimizer/main/scripts/agent/install-docker.sh | bash -s -- \
  --server "https://optimizer.example.com" \
  --token  "noa_..."
```

Pulls the agent image (`ghcr.io/ozark-connect/agent`) and the compose template
(`docker/agent/docker-compose.yml`), writes `agent.json`, and starts the
container with host networking. Config persists in `./data/agent.json` under the
install directory.

### Bare metal (systemd)

```bash
curl -fsSL https://raw.githubusercontent.com/Ozark-Connect/NetworkOptimizer/main/scripts/agent/install-native.sh | sudo bash -s -- \
  --server "https://optimizer.example.com" \
  --token  "noa_..."
```

Downloads the self-contained binary (no .NET runtime or Docker), writes
`agent.json`, and installs + starts a `netopt-agent` systemd service under
`/opt/netopt-agent`.

### Proxmox LXC

Run on the **Proxmox VE host**. It creates a small Debian container and runs the
bare-metal installer inside it, so the result is the systemd install above with
its own MAC address (what a per-WAN agent behind a Policy-Based Route needs):

```bash
bash -c "$(wget -qLO - https://raw.githubusercontent.com/Ozark-Connect/NetworkOptimizer/main/scripts/proxmox/install-agent.sh)" -- \
  --server "https://optimizer.example.com" \
  --token  "noa_..."
```

It prompts for the rest. Every prompt is also a flag (`--lan-speed-test`, `--ip`, `--vlan`,
`--unattended`, ...); see the script header. To upgrade the agent later, re-run the
bare-metal installer inside the container from the Proxmox host. The enrolled key and
the speed test setting are kept, so only `--server` is needed:

```bash
pct exec <CT_ID> -- bash -c "curl -fsSL https://raw.githubusercontent.com/Ozark-Connect/NetworkOptimizer/main/scripts/agent/install-native.sh | bash -s -- --server 'https://optimizer.example.com'"
```

### Installer flags

All four installers share these flags, except where the table says otherwise
(Docker = `install-docker.sh`, Bare metal = `install-native.sh`, Gateway =
`install-agent-gateway.sh`, Proxmox = `proxmox/install-agent.sh`):

| Flag | Docker | Bare metal | Gateway | Proxmox |
|---|---|---|---|---|
| `--server URL`, `--token TOKEN` | yes | yes | yes | yes |
| `--insecure` | yes | yes | yes | yes |
| `--release vX.Y.Z` | yes | yes | yes | yes |
| `--lan-speed-test` | yes | yes | yes | yes |
| `--speed-test-port N` | env var | yes | yes | yes |
| `--speed-test-http-port N` | env var | yes | yes | no |
| `--no-lan-speed-test` | no | no | yes | no |
| `--dir PATH` | yes | yes | no | no |
| `--configure-apparmor` | no | yes | no | no |
| `--uninstall` | yes | yes | yes | no |

- `--insecure` - accept a self-signed certificate on the server's reverse proxy. It writes
  `"ignoreSslErrors": true` to `agent.json`, and upgrades keep that file, so later upgrade
  commands do not need the flag. Adding it later works only before the agent enrolls: until
  `agent.json` holds an `agentKey`, re-running the install command rewrites the file, flag
  included. Once enrolled, the installer keeps `agent.json` as it is, so set
  `"ignoreSslErrors": true` in it by hand and restart the agent. Use it only for a certificate you
  issued yourself; see [Enroll and run](#enroll-and-run) for what it turns off. A first install
  that needs it stops and says so: see [Verify the connection](#verify-the-connection).
- `--release vX.Y.Z` - install that release instead of the latest. The app adds it
  when the server runs a preview, so the agent matches the server.
- `--lan-speed-test` - host the LAN speed test page (port 24443) and iperf3 (5201). The only
  feature that uses nginx. On the gateway it stays on across re-runs; `--no-lan-speed-test`
  removes it and keeps the agent running.
- `--speed-test-port N` - serve that page on `N` instead of 24443, for a host where 24443 is taken
  or where you would rather use something else (443, if nothing else on the box wants it). Moves
  nginx's listener and records the port in `agent.json`; the agent announces it to the server, so
  in-app speed test links follow with no override needed. Docker equivalent: `AGENT_SPEEDTEST_PORT=N`
  in the container environment.
- `--speed-test-http-port N` - the plain HTTP port the test continues on after the HTTPS page
  takes the location (default 24080; `0` keeps the whole test on HTTPS). Docker equivalent:
  `AGENT_SPEEDTEST_HTTP_PORT=N`.
- `--dir PATH` - override the install directory. The gateway installs to `/data/netopt-agent`
  only (see [UniFi gateway](#unifi-gateway)).
- `--configure-apparmor` - with `--lan-speed-test`, add a persistent AppArmor exception if the
  host's nginx profile blocks the speed test (off by default).
- `--uninstall` - clean teardown; see [Uninstall](#uninstall).

Both nginx and the agent resolve the speed test port the same way, so the listener and the
announcement can never disagree: the environment variable if set, otherwise `"lanSpeedTestPort"`
from `agent.json`, otherwise 24443. Two consequences worth knowing:

- **An existing install keeps the port it is already serving.** The agent records its whole config
  on enrollment, so agents set up before the page port was configurable have `3000` written there
  and go on using it - an upgrade will not move a page that clients and firewall rules already know
  about. Re-running the installer without `--speed-test-port` preserves it too.
- **To adopt the current default, delete the `"lanSpeedTestPort"` line** from `agent.json` and
  restart the agent. That is also the way out if an agent ever ends up on a port that does not work.

### Check that it connected

Once the agent is connected, **Settings > Multi-Site / Agents** shows the site as
**Online**, and **(site) > Configuration** shows the agent as **Online (tunnel)**.
An agent that reaches the server's REST endpoints but not the tunnel leaves the
site **Offline**, and its agent row shows a recent **Last seen** time instead:
enrollment works, the tunnel route does not.

If it does not reach **Online (tunnel)**, read the agent log:

| Install | Log command |
|---|---|
| UniFi gateway (you are root) | `journalctl -u netopt-agent -f` |
| Bare metal | `sudo journalctl -u netopt-agent -f` |
| Docker | `sudo docker logs -f network-optimizer-agent` (no `sudo` in the `docker` group) |
| Proxmox LXC (from the host) | `pct exec <CT_ID> -- journalctl -u netopt-agent -f` |

A healthy first start logs `Enrolled for site '<slug>'`, then
`Tunnel open for site '<slug>'`. After that, `Received probe config` once a
minute means config is arriving over the tunnel. Those minute lines bury the
connection history, so search for it:

```bash
sudo journalctl -u netopt-agent --no-pager | grep -E "Enroll|Tunnel|Heartbeat" | tail -20
# On a UniFi gateway, drop the sudo.
# Docker: sudo docker logs network-optimizer-agent 2>&1 | grep -E "Enroll|Tunnel|Heartbeat" | tail -20
```

`Enrollment failed:`, `Enrollment error:`, `Tunnel error:`, `Heartbeat failed:`, and
`Heartbeat error:` are each followed by the reason. `The SSL connection could not be
established` as the reason means the agent does not trust the server's certificate: see
`curl: (60)` in the table under [Verify the connection](#verify-the-connection). A `Tunnel error:` and `Heartbeat failed:
BadGateway`, then `Tunnel open` about 30 seconds later, is the server
restarting, not a fault. A `Reconnecting in` line follows every tunnel end with the
wait before the next attempt. When the reason is a connection problem, check the
connection.

Check the dates: the last connect lines can be older than the running agent,
which `systemctl status netopt-agent` shows the start of. A gateway with the
**Logging Offload** Performance Tweak keeps its journal in RAM, so older lines
rotate out sooner there.

#### Verify the connection

Run these from the site, with the server URL (`--server` in the install command,
`serverUrl` in an installed agent's `agent.json`):

```bash
curl -sSf https://optimizer.example.com/api/health
```

That has to succeed over HTTPS on the hostname you configured. If it does not,
fix the proxy first; the agent has no fallback to plain HTTP by design. If it fails
with `curl: (60)`, see the table below.

Then check the agent tunnel route. This command passes `-k`, so it skips the
certificate check the first one makes:

```bash
curl -k -sS -D - -o /dev/null --http2 --max-time 10 -X POST -H "content-type: application/grpc" \
  https://optimizer.example.com/networkoptimizer.agent.v1.AgentTunnel/Connect
```

| You see | Meaning |
|---------|---------|
| `grpc-message: First message must be a hello` | Working. The tunnel answered. |
| `grpc-message: Service is unimplemented.` | The proxy sends the tunnel path to the app, not the tunnel port. Add the gRPC route. |
| `HTTP/1.1 426` with `Request protocol 'HTTP/1.1' is not supported` | The proxy sends the tunnel path to the app's main port over HTTP/1.1. Add the gRPC route to the tunnel port. |
| `HTTP/2 404` with no `grpc-message` | The proxy has no route for this hostname or path. |
| `curl: (6) Could not resolve host` | DNS. The site's DNS has no record for the server's hostname. |
| `curl: (28) Resolving timed out` | DNS. The site's DNS server did not answer: check the host's resolver and that it can reach it. |
| `curl: (7) Failed to connect ... port 443` | Something refused the connection: the proxy is not listening, or a firewall rejects it. |
| `curl: (28) Connection timed out` | Something drops the traffic silently: a firewall, or the wrong IP. |
| `curl: (22) The requested URL returned error: 403` (from the `/api/health` check) | The proxy refuses this site's address. Network Optimizer never refuses `/api/health`, so the cause is in front of it: usually an IP allow list on the app's route, such as NetworkOptimizer-Proxy's `lan-only`, or a Cloudflare rule. The agent log shows `Enrollment failed: Forbidden Forbidden`. With NetworkOptimizer-Proxy, the tunnel check still answers `First message must be a hello`: its `agents` router has no allow list. Let the site in, or open the agent's paths to every address: see NetworkOptimizer-Proxy's [Remote sites and `lan-only`](https://github.com/Ozark-Connect/NetworkOptimizer-Proxy#remote-sites-and-lan-only). |
| `curl: (60) SSL certificate problem` (from the `/api/health` check) | The site does not trust the server's certificate: it is self-signed, from a private CA, or for a different hostname. The agent log shows `The SSL connection could not be established`. For a certificate you issued yourself: after `Enrollment error:` the agent never enrolled, so re-run the install command with `--insecure` (the token must still be valid; **New token** issues another). After `Tunnel error:` or `Heartbeat error:` it is enrolled, so set `"ignoreSslErrors": true` in `agent.json` and restart the agent. Otherwise fix the certificate on the proxy. |

A `First message must be a hello` answer proves the route reaches the tunnel. It does not prove
every proxy hop carries HTTP/2 streams end to end: a hop that buffers or downgrades them can still
end the tunnel after `Tunnel open`, which shows as `Tunnel error:` lines repeating every few minutes.

Every installer makes this same tunnel check before it installs anything, and prints the result
under **Checking the server**. It stops a first install in one case only: the certificate is not
trusted, while the check with `-k` reaches a working tunnel. That install exits with status 3 and
names `--insecure`. **Run It for Me** then offers **Accept a self-signed certificate (--insecure)**
beside its button, and the Proxmox installer removes the container it made. Every other result is a
warning, and the install continues.

### Upgrading

**Settings > Multi-Site / Agents > (site) > Configuration** marks each agent **Agent needs
update** (a release requires it) or **Update available** (optional). Either one
has an **Upgrade** button that shows the upgrade command for each deployment
shape, and **Run It for Me** for a gateway agent.

**Run It for Me** shows only when the server has `REVERSE_PROXIED_HOST_NAME` set
and the site's Gateway SSH is configured and working.

The upgrade re-runs the installer you installed with. Each one keeps the enrolled key, the site,
and the speed test setting, downloads the current release, and restarts the agent;
no token is needed. A saved install command that still carries its original token
is safe to re-run too: the installer checks the existing key with the server first
and only re-enrolls if the server no longer accepts it (see Re-enrolling below).

```bash
# Docker
curl -fsSL https://raw.githubusercontent.com/Ozark-Connect/NetworkOptimizer/main/scripts/agent/install-docker.sh | bash -s -- --server "https://optimizer.example.com"
# or, from the install directory: sudo docker compose pull && sudo docker compose up -d
# (the installer elevates itself; raw docker commands need sudo unless you are in the docker group)

# Bare metal (systemd)
curl -fsSL https://raw.githubusercontent.com/Ozark-Connect/NetworkOptimizer/main/scripts/agent/install-native.sh | sudo bash -s -- --server "https://optimizer.example.com"

# UniFi gateway (on-box)
curl -fsSL https://raw.githubusercontent.com/Ozark-Connect/NetworkOptimizer/main/scripts/agent/install-agent-gateway.sh | bash -s -- --server "https://optimizer.example.com"

# Proxmox LXC (from the Proxmox host)
pct exec <CT_ID> -- bash -c "curl -fsSL https://raw.githubusercontent.com/Ozark-Connect/NetworkOptimizer/main/scripts/agent/install-native.sh | bash -s -- --server 'https://optimizer.example.com'"
```

Docker and bare metal: if you installed with `--dir`, pass the same `--dir`. Most
releases do not change the agent at all. A UniFi OS firmware upgrade never requires re-running the gateway
installer (see [On a UniFi gateway (on-box)](#on-a-unifi-gateway-on-box)).

#### Uninstall

The Docker, bare-metal, and gateway installers accept `--uninstall` for a clean, verified teardown. It stops
and reaps the agent process (and its `iperf3 -s` child) even when a prior partial
removal left the systemd unit in a `not-found` state, then removes the
service/container, the install dir, and - on bare metal - any AppArmor override the
installer added (the host's own nginx is left untouched). It refuses to report
success while the agent is still running, so a teardown can never silently leave a
stale agent holding a tunnel and relaying data.

```bash
# Docker
curl -fsSL https://raw.githubusercontent.com/Ozark-Connect/NetworkOptimizer/main/scripts/agent/install-docker.sh | bash -s -- --uninstall

# Bare metal (systemd)
curl -fsSL https://raw.githubusercontent.com/Ozark-Connect/NetworkOptimizer/main/scripts/agent/install-native.sh | sudo bash -s -- --uninstall

# UniFi gateway (on-box)
curl -fsSL https://raw.githubusercontent.com/Ozark-Connect/NetworkOptimizer/main/scripts/agent/install-agent-gateway.sh | bash -s -- --uninstall

# Docker and bare metal: if you installed with --dir, pass the SAME --dir here -
# uninstall targets the process and files under it. Defaults: Docker
# /opt/network-optimizer-agent, bare metal /opt/netopt-agent. The gateway
# installer has no --dir; it is always /data/netopt-agent.
```

The Proxmox installer has no `--uninstall`: the agent is the whole container, so remove the
container from the Proxmox host. That deletes the agent and everything else in it:

```bash
pct stop <CT_ID> && pct destroy <CT_ID>
```

As after any uninstall, then remove the agent from the site with **Settings > Multi-Site / Agents > (site) >
Configuration > Remove**: an uninstall does not tell the server.

### Re-enrolling an existing agent

If the agent's enrollment is invalidated server-side - removed in the UI
(**Settings > Multi-Site / Agents > (site) > Configuration > Remove**) - the agent stops connecting
and logs `Invalid agent key`. The agent only enrolls when its config has no
`agentKey`, so a stale key must go before a new token is used. Re-running the
installer with a fresh token does this for you. The installer first checks the
existing key against the server: if the server still accepts it, the key is kept
and the token is ignored, so re-running a saved install command (which carries
its original, already-used token) is a safe in-place upgrade. Only a key the
server rejects is replaced by the token:

1. Generate a new enrollment token in the web UI: **Settings > Multi-Site / Agents >
   (site) > Configuration > Add Agent** (or **Set up agent** for a site with none).
   The install panel's **New token** button issues another if the first one
   lapses; tokens expire one hour after they are issued.
2. Re-run the install command shown there, on the agent box. Passing `--token`
   over an enrolled config discards the old `agentKey` and `siteSlug`, writes
   the new token, and restarts the agent (Docker recreates the container) so it
   enrolls again. Without `--token`, a re-run keeps the existing enrollment and
   only updates the binary or image.

To do it by hand instead, edit `agent.json`: remove the `agentKey` and
`siteSlug` lines, set `enrollmentToken` to the new token, and restart the
agent. Leaving `agentKey` in place means the token is never read.

The config file location depends on the install type:

| Install type | `agent.json` location |
|---|---|
| Docker | `/opt/network-optimizer-agent/data/agent.json` (or the custom `--dir` you specified during install, under `data/`) |
| Bare metal | `/opt/netopt-agent/agent.json` (or the custom `--dir` you specified during install) |
| Gateway | `/data/netopt-agent/agent.json` |

```bash
# Edit the config: delete the agentKey and siteSlug lines, set enrollmentToken
nano <path-to-agent.json>

# Restart - Docker (no sudo in the docker group)
sudo docker restart network-optimizer-agent

# Restart - bare metal
sudo systemctl restart netopt-agent

# Restart - gateway
systemctl restart netopt-agent
```

On next start the agent exchanges the new token for a fresh key and resumes
normal operation.

### Speed test listener: TLS, plain HTTP, and reverse proxies

The page opens on HTTPS (24443) so the browser can share location, then continues
on plain HTTP (24080) for speed. Open 24080 alongside 24443 in any host firewall.
`--speed-test-http-port 0` (Docker: `AGENT_SPEEDTEST_HTTP_PORT=0`) keeps the whole
test on HTTPS.

The LAN speed test listener serves self-signed HTTPS by default (a secure
context, so browser geolocation works for GPS-tagged results). Two supported
deviations, and **both require setting the site's Client speed test target
override** (**Settings > Multi-Site / Agents > (site) > Configuration**), because
the app builds agent speed-test links from the port the agent announces, defaulting to
`https://<agent LAN IP>:24443`:

- **Plain HTTP opt-out**: set `AGENT_SPEEDTEST_TLS=0` (an environment variable
  on the Docker container, or in the environment when running
  `install-native.sh`) to skip cert generation and serve HTTP on port 24443 -
  e.g. to avoid the self-signed trust prompt or shave TLS overhead on a
  high-throughput LAN. Then set the site's override to the matching
  `http://<agent>:24443` address - the announcement carries the port but not the
  scheme, and the app defaults to https.
- **Your own reverse proxy / TLS in front of the agent**: point the site's URL
  override at the proxy's address (e.g. `https://speedtest.site.example.com`).
  The auto-detected agent LAN IP would otherwise bypass your proxy and hit the
  self-signed listener directly.

If the two sides disagree (agent serving HTTP while the app links `https://`,
or vice versa), the speed test page simply won't load - fix the override
to match how the agent actually serves.

Note for the plain-HTTP opt-out: browsers block an https page from posting to
an `http://` LAN address (mixed content), so an HTTP-mode agent cannot receive
the WAN speed test post-back from an external test server - WAN results on
that site lose their client attribution. The opt-out is intended for LAN
speed tests (same-origin) only; keep TLS on agents whose sites run WAN tests
through `/wan/`.

Re-running either script updates the agent in place and preserves the enrolled
key. To build from source instead (development, or an architecture without a
published binary), see below.

## Build from source

```bash
dotnet publish src/NetworkOptimizer.Agent -c Release -r linux-x64
# also: linux-arm64, win-x64, osx-arm64
```

Produces a **self-contained single-file binary** at
`src/NetworkOptimizer.Agent/bin/Release/net10.0/<rid>/publish/NetworkOptimizer.Agent`
- no .NET runtime needed. The only extra dependency is **nginx**, and only when
the LAN speed test is enabled (it serves the OpenSpeedTest page + transfer legs);
`install-native.sh` handles that for you.

## Enroll and run

1. In the central server's web UI: **Settings > Multi-Site / Agents > (site) >
   Configuration > Set up agent**. Copy the enrollment token - it is shown once.
2. On the agent box, create `agent.json` next to the binary:

```json
{
  "serverUrl": "https://optimizer.example.com",
  "tunnelUrl": "https://optimizer.example.com",
  "enrollmentToken": "noa_..."
}
```

`serverUrl` and `tunnelUrl` are the **same** URL: the central server's HTTPS
address as reachable from the site - over a site-to-site VPN or a public
address. The agent refuses anything but HTTPS. Self-signed certificates work
with `"ignoreSslErrors": true`; plain `http://` never does.

> **Only enable `ignoreSslErrors` for a self-signed server.** It disables TLS
> certificate validation on the tunnel and result post-back entirely, which
> opens the whole channel to a man-in-the-middle. If your central server has a
> valid (CA-signed) certificate - which it should in production - leave this
> `false` (the default).

3. Run the binary (optionally pass a config path, default `agent.json`; or set
   `NO_AGENT_CONFIG`):

```bash
chmod +x NetworkOptimizer.Agent && ./NetworkOptimizer.Agent
```

On first run it exchanges the one-time token for an agent key via
`POST /api/public/agents/enrollments`, writes the key and site slug back into
`agent.json`, and discards the token. It then holds a persistent gRPC tunnel to
the server, heartbeating every 30 seconds, and **Settings > Multi-Site / Agents > (site) >
Configuration** shows it as **Online (tunnel)**. If the tunnel is unreachable (the reverse-proxy gRPC route is
missing, or the server could not bind its listener), it falls back to
`POST /api/public/agents/heartbeats` and keeps retrying the tunnel.

The tunnel listener (default port 8043, `AgentTunnel__Port` on the server) binds
at startup on every install, so enabling multi-site needs no restart. The one
case it does not bind is a server serving its own HTTPS (a custom
`ASPNETCORE_URLS`), where its ports cannot
be re-bound alongside the tunnel; it says so at startup, and those installs stay
on REST heartbeats. Put the server behind the reverse proxy instead.

### Run as a service (systemd)

```ini
# /etc/systemd/system/netopt-agent.service
[Unit]
Description=Network Optimizer Agent
After=network-online.target
Wants=network-online.target

[Service]
WorkingDirectory=/opt/netopt-agent
ExecStart=/opt/netopt-agent/NetworkOptimizer.Agent
Restart=always
RestartSec=5

[Install]
WantedBy=multi-user.target
```

```bash
sudo systemctl enable --now netopt-agent
journalctl -u netopt-agent -f
```

### Run as a service (macOS, launchd)

There is no macOS installer or release asset: build `osx-arm64` from source. Apple Silicon kills an
unsigned binary on launch, so sign it ad hoc after every copy:

```bash
sudo mkdir -p /usr/local/netopt-agent
sudo cp NetworkOptimizer.Agent agent.json /usr/local/netopt-agent/
sudo codesign --force --sign - /usr/local/netopt-agent/NetworkOptimizer.Agent
sudo chmod 600 /usr/local/netopt-agent/agent.json
```

```xml
<!-- /Library/LaunchDaemons/net.ozarkconnect.netopt-agent.plist -->
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>Label</key><string>net.ozarkconnect.netopt-agent</string>
    <key>ProgramArguments</key><array><string>/usr/local/netopt-agent/NetworkOptimizer.Agent</string></array>
    <key>WorkingDirectory</key><string>/usr/local/netopt-agent</string>
    <key>RunAtLoad</key><true/>
    <key>KeepAlive</key><true/>
    <key>StandardOutPath</key><string>/usr/local/netopt-agent/agent.log</string>
    <key>StandardErrorPath</key><string>/usr/local/netopt-agent/agent.log</string>
</dict>
</plist>
```

```bash
sudo launchctl bootstrap system /Library/LaunchDaemons/net.ozarkconnect.netopt-agent.plist
sudo launchctl kickstart -k system/net.ozarkconnect.netopt-agent   # restart
tail -f /usr/local/netopt-agent/agent.log
```

On macOS the agent reads the host's Tailscale (paths and traffic counters) but not routed traffic,
which needs Linux conntrack, as Live Traffic capture does. There is no macOS `uwnspeedtest`, so leave
the WAN speed test to another agent.

## Reverse proxy

The central server never serves TLS itself - it binds plain HTTP on 8042 by
design, and a reverse proxy in front terminates TLS and manages certificates.
That proxy is a prerequisite for agents, not a finishing touch: the agent speaks
HTTPS only and refuses to start against an `http://` server URL.

If you don't already run one,
**[NetworkOptimizer-Proxy](https://github.com/Ozark-Connect/NetworkOptimizer-Proxy)**
is a ready-to-use Traefik setup (Let's Encrypt certificates via Cloudflare
DNS-01) that ships the agent tunnel route **enabled by default** - point it at
your hostname and there is nothing else to configure for agents.

**Installed it before the agent gRPC route was added?** `setup.sh` only copies the example config
on first run, so yours predates it. Add the route in place - no git checkout
needed:

```bash
curl -fsSL https://raw.githubusercontent.com/Ozark-Connect/NetworkOptimizer-Proxy/main/add-agent-tunnel.sh | bash
```

The rest of this section is for folding the tunnel into a proxy you already run.

The tunnel listener speaks HTTP/2 over TLS with an ephemeral self-signed
certificate: the reverse proxy fronting the central server terminates the
agent's public TLS and re-encrypts to the tunnel port, skipping verification on
that self-signed cert. This keeps the proxy-to-app hop encrypted even when the
proxy runs on a separate box. Because the agent uses one URL, the proxy routes
by path on that single host - the gRPC service path goes to the tunnel port,
everything else to the app:

- gRPC tunnel path: `/networkoptimizer.agent.v1.AgentTunnel/` -> `https://127.0.0.1:8043` (self-signed, skip verification)
- everything else (app + `/api/public/agents/*`) -> `http://127.0.0.1:8042`

The tunnel is one long-lived HTTP/2 request that stays open for as long as the
agent is connected. Most proxies ship a whole-request or request-body read
deadline measured in seconds, which severs a perfectly healthy tunnel on a
timer, so raise or disable that deadline on the route serving the tunnel and
keep HTTP/2 end to end.

**Traefik** - in the static config, clear the read deadline on the entrypoint
that serves the tunnel. Traefik v3 defaults `readTimeout` to 60 seconds and
applies it to the entire request, which resets the tunnel every 60 seconds:

```yaml
entryPoints:
  websecure:
    address: ":443"
    transport:
      respondingTimeouts:
        readTimeout: 0
```

Then in the dynamic config (file provider), add a higher-priority path router
alongside the app router on the same host:

```yaml
routers:
  optimizer:
    rule: "Host(`optimizer.example.com`)"
    entryPoints: [websecure]
    service: optimizer
    tls: { certResolver: letsencrypt }
  optimizer-agents:
    rule: "Host(`optimizer.example.com`) && PathPrefix(`/networkoptimizer.agent.v1.AgentTunnel/`)"
    priority: 100
    entryPoints: [websecure]
    service: agents
    tls: { certResolver: letsencrypt }   # no compression middleware on this one
services:
  optimizer:
    loadBalancer: { servers: [{ url: "http://127.0.0.1:8042" }] }
  agents:
    loadBalancer:
      servers: [{ url: "https://127.0.0.1:8043" }]
      serversTransport: agent-tunnel-insecure   # self-signed cert on the tunnel
serversTransports:
  agent-tunnel-insecure:
    insecureSkipVerify: true
```

**Caddy**:

```caddyfile
optimizer.example.com {
    @grpc path /networkoptimizer.agent.v1.AgentTunnel/*
    reverse_proxy @grpc https://localhost:8043 {
        transport http {
            tls_insecure_skip_verify
        }
        header_up Host {http.request.host}
    }
    reverse_proxy 127.0.0.1:8042
}
```

Caddy needs no timeout changes for the tunnel - its server read timeouts are
unset by default.

**nginx** - `grpc_pass` keeps the stream on HTTP/2, and the three 60-second
defaults below all have to be lifted or the tunnel dies on whichever fires
first:

```nginx
location /networkoptimizer.agent.v1.AgentTunnel/ {
    grpc_pass grpcs://127.0.0.1:8043;
    grpc_ssl_verify off;
    grpc_set_header Host $host;
    grpc_read_timeout 1d;
    grpc_send_timeout 1d;
    client_body_timeout 1d;
}
location / {
    proxy_pass http://127.0.0.1:8042;
    proxy_set_header Host $host;
}
```

**Nginx Proxy Manager** - see [docs/NGINX-PROXY-MANAGER.md](../../docs/NGINX-PROXY-MANAGER.md).

**Zoraxy** - see [docs/ZORAXY.md](../../docs/ZORAXY.md).

### Whichever proxy you use

Do not gzip the gRPC path - compression breaks streaming.

A proxy timeout looks like this from the outside: enrollment and the first
configuration exchange both succeed, then the tunnel drops on a fixed interval
and the agent reconnects, while its log repeats a backlog that never drains.

```text
Buffered backlog: 235 result message(s) (~132 KB) will flush once the tunnel connects
```

Probe and SNMP results are buffered on the agent and flushed over the tunnel, so
a stream that keeps resetting leaves the site reporting nothing even though the
agent is up and reconnecting. Pin down the interval - a reset landing on the same
round number every time is a proxy deadline, not a network fault.

A tunnel that never opens is the other common case: `Tunnel error: ... Cancelled`
about 20 seconds after each attempt, with no `Tunnel open` line between. The proxy
accepted the request but could not reach the tunnel port. Check that tcp/8043 on
the app host is reachable from the proxy, and not only 8042.

Over a site-to-site VPN the same config applies; the proxy is simply reached at
its VPN address, with `"ignoreSslErrors": true` if its certificate does not
match that address.
Everything rides that one TLS session: heartbeats, probe and SNMP traffic
(including SNMP credentials pushed to the agent), and proxied UniFi Console
connections - which are additionally HTTPS end-to-end inside the tunnel.

### Behind Cloudflare's proxy

Cloudflare's proxy (the hostname's DNS record set to **Proxied**) can sit in
front of the central server's reverse proxy. It never replaces it: Cloudflare
must connect to the origin over TLS (Full or Full (strict), below), so the
server still needs a reverse proxy that terminates TLS (see
[Reverse proxy](#reverse-proxy)). The tunnel is gRPC, which
Cloudflare proxies only when you turn it on:

- **Turn on gRPC** - in the Cloudflare dashboard, open the domain, go to
  **Network**, and set **gRPC** to **On**. It is available on every plan,
  Free included. With it off, Cloudflare answers the tunnel with
  **403 Forbidden** and the agent never connects.
- **SSL/TLS mode Full or Full (strict)** - not Flexible.
- **The origin** must serve the hostname on port 443 with TLS and HTTP/2
  advertised over ALPN. NetworkOptimizer-Proxy (Traefik) already does.
- **Use a Proxied DNS record, not a Cloudflare Tunnel** - Cloudflare Tunnel
  public hostnames do not support gRPC, so agents cannot connect through one.
- **Keep Cloudflare Access off the tunnel path** - Access does not support gRPC
  through Cloudflare's proxy.

Source: Cloudflare's
[gRPC connections](https://developers.cloudflare.com/network/grpc-connections/)
documentation.

A proxied hostname is open to the whole internet. Protect the server as in
[Network Access](../../docker/DEPLOYMENT.md#network-access). An IP allow list
goes in Cloudflare (a WAF custom rule or an IP Access Rule on the hostname),
not in your reverse proxy: behind Cloudflare, the origin sees Cloudflare's
addresses, not your sites'.

### After the proxy is up: the agent's server URL

The install command in **Settings > Multi-Site / Agents > (site) > Configuration** carries the
URL the agent dials, as `--server`. The app builds it from
**`REVERSE_PROXIED_HOST_NAME`** (plus `REVERSE_PROXIED_PORT` if the proxy's
front end is not on 443), so set that on the central server and restart it.
Until then the command shows `https://your-network-optimizer` as a placeholder.

You can also edit `--server` by hand. It must be the proxy's address: the app's
own LAN address does not work, because the agent dials 443, where the app does
not listen.

The first install writes the URL into `agent.json` as `serverUrl` and
`tunnelUrl`. Later runs of the installer keep `agent.json`, so to change the URL
on an installed agent, edit both fields there and restart the agent.

Check both routes from the site with [Verify the connection](#verify-the-connection)
before installing an agent. Both checks work without one.

## Security and hardening

### Protocol security

The agent authenticates with a bearer key, exchanged once during enrollment.
The enrollment token (`noa_...`) is single-use: the agent posts it on first
run, receives a permanent key and site slug, writes both into `agent.json`,
and discards the token. The server stores only SHA-256 hashes of both the
token and the key, so a database leak does not expose usable credentials.

The same key authenticates both the gRPC tunnel (sent in the hello handshake)
and the REST heartbeat fallback (sent in the POST body). A revoked or disabled
key gets a 401 on either path, and the agent logs the rejection. There is no
rotation mechanism short of removing the old agent in the UI and re-enrolling;
`agent.json` is the only copy of the live key.

TLS is mandatory and enforced twice: at startup (the agent refuses a
`serverUrl` or `tunnelUrl` whose scheme is not `https`) and again before
dialing the tunnel. SNMP credentials and proxied console traffic ride the
tunnel, so cleartext is never acceptable. `ignoreSslErrors` disables
certificate validation for self-signed servers - not the TLS layer itself;
even with it set, the channel is encrypted.

### Network posture

The agent dials out only, so the site never exposes an inbound port - a real
posture win. The flip side is that the central server it dials into can SSH into
this site's gateway, and a gateway is the LAN router, so that reach is
effectively LAN-wide. That makes the **central server the highest-value target**
in the whole setup, and hardening it the priority:

- **IP-allowlist both planes.** Restrict the admin/management surface *and* the
  agent tunnel endpoint to your sites' public IPs. Commercial sites are stable,
  and residential WAN IPs are sticky enough in practice (often unchanged for a
  year) that this stays maintainable - you touch it only when a site's IP
  actually changes. A stolen `agentKey` used from a random address then dies at
  the firewall before the bearer key is ever presented; the key and
  rate-limiting stay as defense-in-depth behind it.
- **Guard the `agentKey`.** It lives in `agent.json` (file permissions matter)
  and is revocable server-side. Treat it like a credential.
- **Keep TLS real.** Leave `ignoreSslErrors` at its default `false`; only enable
  it for a self-signed server, and know it opens the whole channel to a MITM.

A compromised central server is game-over for the gateways it manages, and that
is inherent to centralized gateway management, not a flaw of the tunnel - no
protocol trick changes it, which is exactly why protecting the server is the
whole ballgame.

**Segment the agent box (recommended).** Put the agent on a management VLAN and
firewall it to need-only reach. Outbound (WAN): HTTPS (443) to the central
server for the tunnel, ICMP for latency/loss probing and path discovery, and
HTTP 80/8080 plus 443 if you run WAN speed tests - any other outbound can be
locked down. On the LAN: only the targets the features you turned on actually
touch - UniFi Console, gateway/device SSH, any modem/ONT/cellular/Starlink
status pages, and your probe/speed-test targets. This is the network-side
complement to `proxyAllowedCidrs` below: that pins what the server can reach
*through* the agent; this caps what the agent box can reach *on your network* if
it is ever compromised.

Running the agent *on* the gateway (see [On a UniFi gateway (on-box)](#on-a-unifi-gateway-on-box))
trades this segmentation away by design - the agent then lives on the router
itself rather than a box you can fence off. That is a deliberate
convenience-vs-isolation choice, so weigh it against the hardening above.

Coming soon: the Security Audit will review the agent's own firewall placement,
and Network Optimizer will be able to deploy a recommended least-privilege
firewall configuration automatically, based on the agent's detected VLAN and
infrastructure.

### What the agent enforces on its own

Three controls are agent-owned - nothing the server sends over the tunnel can
change them:

- **Site-local proxy fence (built in, always on).** The tunnel's TCP proxy
  refuses to dial anything that is not a site-local address (RFC1918, IPv6
  unique-local, IPv6 link-local, and 192.0.0.0/29, where a UniFi cellular modem
  on a gateway WAN port answers). Everything the proxy legitimately reaches -
  the UniFi Console, gateway/device SSH, modem/ONT/hotspot status pages - is
  site-local, so normal setups never notice. What it closes is the quiet abuse
  a compromised central server would otherwise get for free: using your site
  as an exit node to relay attacks at third parties. Hostnames are resolved
  once, every resolved address is checked, and the connection goes to the
  checked address, so DNS tricks can't split the check from the dial.
- **Operator pinning (`proxyAllowedCidrs` in `agent.json`, optional).** A list
  of IPs/CIDRs that fully replaces the built-in fence. Pin it to narrow the
  server's reach through the proxy to exactly the addresses you list (e.g.
  just the management VLAN) - or to admit an exotic public-IP target, which is
  the only escape hatch that exists. If you pin, include every subnet holding
  the UniFi Console, the gateway, any devices used for SSH/speed tests or as
  probe vantages, and modem/ONT/hotspot status pages - anything outside the
  pin fails with a logged denial. An invalid entry aborts agent startup rather
  than running half-pinned.
- **Dial audit trail.** Every proxy dial (allowed or denied) is one line in
  the agent's journal, with the target and connection id. The central server
  cannot suppress or rotate it, so the site always has its own record of what
  was reached through the tunnel: `journalctl -u netopt-agent | grep "Proxy dial"`.

Honest scope: with gateway SSH credentials configured, a compromised central
server still owns the LAN through the gateway - these controls close the
internet-relay vector, cap what the proxy path can reach, and leave evidence;
they do not (cannot) contain gateway-credential pivoting. That containment
story remains server-side hardening, above.

One control we deliberately did **not** build, so the reasoning is on record:

- **Pinning the gateway's SSH host key** is impractical here: UniFi regenerates
  host keys on firmware upgrades (and adoption/factory reset), so a strict pin
  would break SSH after routine updates and train operators to click through
  warnings. The residual risk it would guard - a rogue agent presenting a fake
  gateway - is better addressed at the tunnel (guard the key, IP-allowlist, and
  one-tunnel-per-key), with at most a soft "host key changed" alert that never
  blocks.

Also out of scope by design: filtering SSH *commands* at the agent. The proxied
SSH session is encrypted end-to-end between the central server and the
gateway's sshd; the agent pumps opaque bytes and cannot inspect them. Command
safety lives server-side (parameterized command construction), and the
gateway-side option (`authorized_keys` forced commands) is gateway
configuration, not agent code.

## Agent resilience

Probes and SNMP polling run for the life of the process, not per-connection.
When the tunnel drops they keep running on the last configuration the server
pushed, and results accumulate in a local buffer. When the tunnel reconnects,
the backlog flushes and the site's monitoring history picks up where it left
off. While the tunnel is down the agent falls back to REST heartbeats (every
30 seconds), so the server still records when it was last seen.

### Buffered results and acknowledgement

Results are never dropped on write. A write into a black-holed TCP connection
reports success while the bytes sit in the kernel send buffer and get discarded
on teardown - so the agent holds every result until the server explicitly
acknowledges it. On a reconnect, anything unacknowledged replays automatically.

The buffer caps at **12 hours** of data or **64 MB** (whichever comes first),
evicting the oldest entries when either limit is hit - newest data is the most
valuable when the link returns. A typical site's probe and SNMP output fits
comfortably inside both caps; a site with a large target set trims to fewer
hours rather than growing without bound. Drop counts are logged at reconnect
time so you can see whether caps were hit during the outage.

When replaying a large backlog, results are coalesced into bigger batches
(cutting the server's per-batch overhead) while leaving headroom on the
connection for heartbeats and proxied console traffic to get through mid-flush.

### Disk spool

On shutdown (and before a watchdog-forced restart), unacknowledged results are
written to `result-spool.bin` next to the agent binary. On the next start the
spool is restored with original timestamps intact, so the 12-hour age cap
still applies. A truncated or corrupt spool (crash mid-write) keeps whatever
decoded cleanly; nothing beyond the corrupt tail is lost.

systemd delivers SIGTERM to the agent and its child processes (ping probes) at
the same instant, so a probe in flight completes with fewer replies and reads
as real packet loss. To prevent this, the agent drops results from the last
five seconds before spooling - by time, not count, so a long backlog from a
server outage is preserved while only the seconds that straddle the stop are
discarded.

### Dead-connection detection

The tunnel reconnects on a 30-second interval. A tunnel that carried traffic for at
least five minutes reconnects within 1 to 3 seconds instead, however it ended (closed,
reset, or the silence check below), since proxies recycle long-lived streams on a
healthy link. Each attempt has a 15-second
TCP connect timeout (without it, a powered-off server rides OS SYN retries for
~2 minutes) and a 20-second hello timeout for the post-connect handshake.

The server pushes configuration refreshes every 60 seconds on a healthy
tunnel. If nothing arrives for 150 seconds (2.5 missed cycles), the agent
treats the connection as black-holed and tears it down. Without this, a dead
TCP session would hang for the full OS timeout (~15 minutes) before the
reconnect loop could run. Because unacknowledged results stay in the buffer,
the forced teardown is lossless.

### Async I/O watchdog

On certain vendor kernels (seen on UniFi gateways), the kernel's event-polling
layer can wedge: async socket completions stop being delivered while timers and
synchronous I/O keep working. The agent detects this with a loopback canary -
an async connect to its own listener on 127.0.0.1 every 60 seconds. Since a
loopback connect cannot time out for network reasons, three consecutive
in-process timeouts prove the async engine is dead. The watchdog saves the
result spool and exits for systemd to relaunch.

### Out-of-memory restart

The conntrack sampler and the tunnel catch their exceptions and retry, so a GC
heap that stops granting allocations would otherwise repeat
`OutOfMemoryException` until the unit is restarted by hand. Five of them within
two minutes make the agent save the result spool and exit with code 71 for
systemd to relaunch (the async I/O watchdog exits with 70). The first failure
of a burst and the one before the exit each log an `Out of memory in ...` block:
the stack trace, the GC's heap, committed, fragmented, and available sizes per
generation, its configuration (hard limit, region range and size), the page
size, and the process's `VmRSS` / `VmSize`. Include that block in a bug report.

A gateway blocklist apply that runs out of memory restarts the agent on the
first failure. Applies come minutes apart, so a burst never forms, and a failed
apply leaves the public block list sets to drain as their entries time out. The
fresh process re-applies them.

### 64K memory pages (EFG, EF-Core, UDM-Beast, UXG-Enterprise)

These gateways run a 64K-page kernel: the EFG, the EF-Core, the UDM-Beast, and
the UXG-Enterprise (every Marvell OCTEON UniFi gateway; the other gateways and
most Linux hosts use 4K pages). Some arm64 Linux servers run 64K-page kernels
too. On a 64K-page kernel, .NET's default regions GC refuses large allocations
while memory is free. The installers check `getconf PAGESIZE` on arm64, and on a
64K-page host they download the segments GC module (`libclrgc-linux-arm64.so`,
from the same release as the binary) and set `DOTNET_GCName=libclrgc.so` in
the unit. The module must match the agent's .NET runtime, so the installer
compares both files' runtime stamps first; a missing or mismatched module keeps
the default GC. A 4K-page host never gets the setting.

## Local dev / testing

Build for the site box's architecture and copy the single binary over - no build
tools needed on the box:

```bash
# from the repo root
dotnet publish src/NetworkOptimizer.Agent -c Release -r linux-x64   # or linux-arm64

scp src/NetworkOptimizer.Agent/bin/Release/net10.0/linux-x64/publish/NetworkOptimizer.Agent \
    agent.json user@sitebox:/opt/netopt-agent/

ssh user@sitebox 'cd /opt/netopt-agent && chmod +x NetworkOptimizer.Agent && ./NetworkOptimizer.Agent'
```

Run it in the foreground first to watch enrollment and the tunnel connect, then
install the systemd unit above. To re-test enrollment from scratch, remove the
agent in the UI (**Settings > Multi-Site / Agents > (site) > Configuration > Remove**), delete the
`agentKey`/`siteSlug` from `agent.json` (or just delete the file and recreate it
with a fresh token), and run again.

## Probing

Once connected, the server pushes the site's monitoring targets over the tunnel
and the agent probes them (ICMP/TCP latency and loss, same engine and cadence as
the server's own prober), streaming results back for storage.

## LAN speed test serving

Set `"lanSpeedTest": true` and the site's clients get an OpenSpeedTest page on
port 24443, or whatever `"lanSpeedTestPort"` records (see above). **nginx** serves the page and the throughput-critical download/upload
legs (sendfile, so it saturates 10 GbE on modest hardware where a .NET server
would go CPU-bound) - the Docker image bundles it, and `install-native.sh`
installs and configures it for the bare-metal install. The .NET agent keeps only
a loopback results relay (nginx proxies the result posts to it), which forwards
them to the central server tagged with the site slug and the client's real IP, so
they land in the site's own database with no CORS or exposure of the central
server to browsers. If an `iperf3` binary is on the agent's PATH, an iperf3 server
(port 5201) runs alongside for wired/CLI throughput tests. The Docker image bundles
iperf3, and `install-native.sh` installs it when the host has none.

If the host's nginx is confined by AppArmor, it may be denied access to the
install dir and the page won't serve (the agent and monitoring are unaffected).
Re-run `install-native.sh` with `--configure-apparmor` to add a persistent,
scoped exception where the profile supports it; on a host whose profile has no
source file or `local/` hook, an admin must grant the exception, or run the
speed-test agent on a host whose nginx isn't AppArmor-confined.

The address the central server hands to site clients for these tests is the
agent's auto-detected LAN IPv4 (`DetectLocalIpFromInterfaces`). With the default
host networking that is correct; if the agent can't see the real LAN address
(Docker bridge mode, or a multi-NIC host picks the wrong interface), set
`NO_AGENT_LAN_IP=<ip>` in its environment to override it.

## Monitoring additional WANs

Probes leave by the default WAN unless something sends them elsewhere, so a
second or third WAN goes unmeasured until you give it a Vantage. Vantages live on
**Monitoring > Network Performance**, in the **Multi-WAN Monitoring - Vantages** card. A
Vantage pairs a WAN with the box that probes it, and the targets you assign to it
are measured over that WAN.

**The easiest box to pair is an Agent on the UniFi Gateway itself.** It reaches each
WAN by that WAN's own interface, so one Agent covers all of them with no routing
to build. Set one up in **Settings > Multi-Site / Agents**.

Any other Agent has to be forced out the WAN you are measuring. Give the Vantage a
Probe source IP, then add a Policy-Based Route in UniFi Network sending that
address out that WAN. UniFi matches a route's source by Client Device, which is a
MAC, so the address needs an interface of its own (an LXC, a VM, or a Docker
container on macvlan). WAN Steering matches on IP instead, so steering the Agent
there sidesteps that entirely.

Source binding rides the native ping binary (`ping -I` on Linux), so an Agent
probing a WAN this way belongs on Linux or macOS. It can also carry a source of
its own, used for any target that arrives without one:

```json
{
  "serverUrl": "https://optimizer.example.com",
  "tunnelUrl": "https://optimizer.example.com",
  "enrollmentToken": "noa_...",
  "probeSourceIp": "192.0.2.50"
}
```

Secrets at rest: the server stores only SHA-256 hashes of tokens and keys. If
`agent.json` is lost, remove the old agent in the UI and enroll a new one.
