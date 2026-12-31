# Adaptive SQM - Architecture

Adaptive SQM keeps a UniFi gateway's WAN shaper just below what the line can deliver right now. It
does not build queues. UniFi Smart Queues creates the HTB tree and the fq_codel leaves, and Adaptive
SQM rewrites their rates and tunes their parameters. The one exception is the opt-in CAKE download
shaper (see [CAKE download shaper](#cake-download-shaper)), which replaces the download HTB tree on
the IFB with a CAKE root of its own.

The runtime is shell. The app generates three scripts per WAN, deploys them over SSH, reads their
logs and a small HTTP status endpoint, and learns a per-WAN congestion curve. After a deploy the
gateway shapes on its own, with no dependency on the app being up.

```
 Network Optimizer (app)                              UniFi gateway
 ─────────────────────────                            ─────────────────────────────────────────
 Adaptive SQM page                                     /data/on_boot.d/20-sqm-<wan>.sh  (udm-boot)
   CreateSqmConfiguration ─┐                              │ writes, schedules, installs
                           ▼                              ▼
 SqmConfiguration ──► ScriptGenerator ──SFTP──►  /data/sqm/<wan>-speedtest.sh   2x daily (cron)
   ConnectionProfile      (boot script)            /data/sqm/<wan>-ping.sh        every minute (cron)
   LearnedCongestionProfile                        /data/sqm/<wan>-result.txt     last calibrated rate
                                                    /data/network-optimizer/bin/speedtest  (Ookla CLI)
                                                          │ tc class change / tc qdisc change
                                                          ▼
                                                    ifb<wan> (download)   <wan> (upload)
                                                    HTB 1:1 root + child classes + fq_codel leaves

 SqmService ◄──HTTP :8088── /data/on_boot.d/20-sqm-monitor.sh  (busybox httpd, JSON)
 SqmDeploymentService ◄──SSH── logs, status checks, manual calibration

 sqm_learning task (hourly) ──SSH──► SqmShaperLiftScript( gateway WAN speed test )
   SqmLearningExecutor ──► SqmLearningSample ──► CongestionProfileLearner ──► SqmCongestionProfile
```

## Where the code lives

| Component | Project | Responsibility |
|-----------|---------|----------------|
| `ConnectionProfile` | Sqm | Per connection type: speed envelope, latency tuning, blending weights, the built-in 7x24 pattern. Builds the 168-slot download and upload schedules. |
| `SqmConfiguration` | Sqm | One WAN's deployable configuration. `ApplyProfileSettings()` fills it from the type; `ApplyLearnedProfile()` re-derives it from a learned curve. |
| `ScriptGenerator` | Sqm | Emits the boot script, which carries the speedtest and ping scripts as heredocs. Owns the tc functions, the awk arithmetic helpers, the probe-lock logic, and the pinned Ookla CLI install. |
| `SqmShaperLiftScript` | Sqm | Wraps a gateway command so it runs with the shaper lifted, then restores the rates from an `EXIT` trap. |
| `CongestionProfileLearner`, `LearnedCongestionProfile` | Sqm | Turns hourly samples into a smoothed 7x24 multiplier curve, and converts a measured peak into a shaper rate. |
| `CongestionProfileInsights` | Sqm | Describes a learned curve in words for the page: the slow band, and how it compares with the type's default. |
| `InputSanitizer` | Sqm | Validates every value that reaches a shell command line: interface, ping host, Ookla server ID, cron expression, connection name. |
| `Sqm.razor` | Web | The Adaptive SQM page. `CreateSqmConfiguration()` is the only place a deployable `SqmConfiguration` is built. |
| `SqmDeploymentService` | Web | Deploy, remove, status check, manual calibration, log reads, and the SQM Monitor script. |
| `SqmService`, `TcMonitorClient` | Web | Polls the SQM Monitor endpoint; reads WAN interfaces and Smart Queues state from the UniFi Console. |
| `SqmLearningService`, `SqmLearningExecutor` | Web | Starts and stops learning, and takes one sample per scheduled run. |
| `WanIdleGate`, `GatewayInterfaceRateProbe` | Web | Decide whether the WAN is quiet enough to sample. |
| `GatewayWanSpeedTestService` | Web | Runs the gateway WAN speed test, wrapped in the shaper lift when a sample asks for it. |
| `GatewayShaperProbeService` | Web | Config Optimizer check that Smart Queues is actually provisioned on the gateway, not only enabled in UniFi Network. An htb root class or a CAKE root qdisc counts, unless the htb limits to more than twice the expected rate. With Adaptive SQM or learning on the WAN, that is the highest upload either may set (nominal, the learned peak in use, a running sample's lift), and download is not compared. |
| `SqmWanConfiguration`, `SqmCongestionProfile`, `SqmLearningSample` | Storage | Saved WAN settings, the learned profile per WAN, and the raw samples. |

`SqmManager`, `BaselineCalculator`, `LatencyMonitor` and `SpeedtestIntegration` are C# counterparts
of the script logic. The deploy path uses only `SqmManager.ValidateConfiguration()`. The generated
scripts are the runtime, and a change to the rate logic goes in `ScriptGenerator`.

## Gateway prerequisites

- **Smart Queues on for the WAN.** UniFi Network creates `ifb<interface>` and the HTB root class
  `1:1` for the download direction, and the HTB tree on the WAN interface for upload. A deploy
  refuses when the IFB device is missing. UniFi Network sometimes accepts the Smart Queues toggle
  without creating the classes; adding any QoS rule makes it provision them. The CAKE download
  shaper needs Smart Queues too: the IFB and the redirect that feeds it stay UniFi's.
- **udm-boot.** Runs `/data/on_boot.d/*` at every boot. The page can install it.
- **SSH.** Direct, or through the On-Site Agent tunnel on an agent site.

## Building a configuration

`Sqm.razor` `CreateSqmConfiguration()` runs for each enabled WAN at deploy time:

1. Copy the page's fields: connection type, name, interface, nominal download and upload, burst
   mode, ping host, Ookla server ID, and the two calibration times as cron entries. `ShapeUpload`
   is always true.
2. `ApplyProfileSettings(effective link speed)` computes the envelope and tuning from the type. The
   effective link speed is the user's override, else the speed the UniFi Console reports.
3. Put back the user's overrides: baseline latency, latency threshold, and congestion severity.
4. Upload strength applies only to Cellular, Starlink and Fixed Wireless. Every other type gets 0.
5. When the WAN uses a learned profile, `ApplyLearnedProfile()` replaces the envelope (see below).

### Connection type parameters

Speeds are fractions of nominal download. `Max` is the calibration ceiling, `Min` the floor,
`AbsMax` the reference the ping loop scales against. Blending is baseline/measured.

| Type | Max | Min | AbsMax | Overhead | Base latency | Threshold | Decrease | Increase | Blend within | Blend below |
|------|-----|-----|--------|----------|--------------|-----------|----------|----------|--------------|-------------|
| GPON | 1.05 | 0.90 | 1.07 | 1.08 | 5 ms | 1.0 ms | 0.98 | 1.03 | 70/30 | 85/15 |
| XGS-PON | 1.05 | 0.92 | 1.07 | 1.08 | 4 ms | 1.0 ms | 0.99 | 1.02 | 75/25 | 90/10 |
| DOCSIS Cable | 0.95 | 0.65 | 0.98 | 1.05 | 18 ms | 2.5 ms | 0.97 | 1.04 | 60/40 | 80/20 |
| Starlink | 1.10 | 0.35 | 1.15 | 1.15 | 25 ms | 4.0 ms | 0.97 | 1.04 | 50/50 | 70/30 |
| DSL | 0.95 | 0.85 | 0.98 | 1.10 | 20 ms | 3.0 ms | 0.97 | 1.03 | 65/35 | 80/20 |
| Fixed Wireless | 1.10 | 0.50 | 1.15 | 1.10 | 15 ms | 4.0 ms | 0.96 | 1.05 | 50/50 | 65/35 |
| Cellular | 1.20 | 0.40 | 1.25 | 1.08 | 35 ms | 5.0 ms | 0.95 | 1.05 | 50/50 | 65/35 |

Every type uses a 0.95 safety cap. Starlink defaults to Ookla server 59762. The probe rate used
during calibration is `max(100, Max x 1.03)`.

### Schedules

The download schedule has 168 slots keyed `day_hour`, day 0 = Monday, gateway local time. Each slot
is the type's pattern multiplier times nominal download, with a 5 Mbps floor. Congestion severity
scales the dip: `1 - (1 - multiplier) x severity`, so hours at 1.0 never move.

The upload schedule exists only when upload is dynamic (`ShapeUpload` and strength > 0). Each slot
is `clamp(1 - (1 - multiplier) x strength, 0.5, 1.0) x nominal upload`. The upload curve is the
learned upload curve, else the learned download curve, else the type's pattern. At strength 0 the
scripts carry no upload schedule and are byte-identical to scripts from before dynamic upload.

### Learned profile

`ApplyLearnedProfile()` derives the whole envelope from the measured peak:

- `ceiling = round(peak download x ShaperFactor)`. ShaperFactor is 1.03 for GPON and XGS-PON, 1.01
  for DOCSIS and DSL, and 1.00 for shared media.
- Nominal, Max and AbsMax all become the ceiling. Min is the type's floor fraction of it.
- Overhead and safety cap become 1.0, because the ceiling is already a shaper rate.
- `MeasuredToShapedFactor` becomes the ShaperFactor, so the speedtest script converts an Ookla
  payload figure to a shaper rate before blending.
- The learned curves replace the type's pattern. With dynamic upload, nominal upload becomes the
  ceiling of the upload peak.

Severity, the ping loop, the floor, and the link clamp work as they do without a learned profile.

## Deploy

The page drives it; `SqmDeploymentService` does the gateway work.

1. `CleanAllSqmScriptsAsync()` clears every cron line containing `sqm`, waits for a running ping,
   calibration or learning probe (`BuildWaitForSqmRunsCommand`, up to 60 s; a run still going
   after that is a warning, since it retunes the trees when it ends), reads each old `*-ping.sh`
   (`INTERFACE`, `DOWNLOAD_QDISC`, `TREE_MODEL`), then removes every `20-sqm-*.sh` and
   `21-sqm-*.sh` and everything in `/data/sqm`. This clears scripts left by a renamed WAN. It
   deletes Adaptive SQM's CAKE root from every IFB that no enabled CAKE WAN is about to use, and
   restores UniFi's queues (see [Restoring UniFi's queues](#restoring-unifis-queues)) only when
   `RestoreReason` gives one: CAKE turned off on a WAN, a WAN that had Adaptive SQM no longer
   deployed, or scripts from before `TREE_MODEL` 2 (once, at upgrade). A routine deploy skips it,
   because a restore drops packets on every WAN for about a second.
2. The page saves the WAN configurations.
3. `DeployAsync()` for each enabled WAN:
   - `SqmManager.ValidateConfiguration()` checks ranges and runs `InputSanitizer` on every shell value.
   - A ping to the ping host on the WAN interface must succeed.
   - `ifb<interface>` must exist.
   - With the CAKE download shaper, `modprobe sch_cake` must succeed.
   - The boot script is uploaded over SFTP (it outgrows an SSH exec packet), made executable, and run
     with a 5 minute timeout. A non-zero exit removes that WAN's scripts and cron lines and fails the
     deploy.
   - The first calibration runs `BootDelaySeconds` after the boot script: 5 s for WAN1, 50 s for
     WAN2 when both are enabled, so the two speed tests do not overlap.
4. `DeploySqmMonitorAsync()` deploys `20-sqm-monitor.sh`.

`RemoveAsync()` deletes the boot scripts, `/data/sqm`, the cron lines, Adaptive SQM's CAKE roots,
and optionally the SQM Monitor, and restores UniFi's queues. It does not touch the managed Ookla CLI.

### Restoring UniFi's queues

The scripts edit UniFi's HTB trees in place (rates, bursts, fq_codel sizing) or replace the
download tree with CAKE, and UniFi only rebuilds a tree when its QoS config changes. Without a
restore, a removed Adaptive SQM leaves its last rates shaping until UniFi's next rebuild.

`ubios-udapi-server` rebuilds every WAN's trees, both directions, whenever its QoS queue list
changes. The restore (`BuildRestoreUniFiQueuesCommand`) adds a temporary queue `netopt_rebuild`
with `ubios-udapi-client POST /qos/fw/queues`, deletes it, and checks that every IFB that carried
a tree has `class htb 1:1 root` again and every WAN that redirected to an IFB still does. That
includes the IFBs the deploy or Remove just took the CAKE root off: they show only the kernel's
default qdisc by then, so they are passed in by name. A miss gets one more rebuild, then is
reported. QoS counts as off (nothing to restore) only when `/qos/global` says `enabled: false`; a
read that fails is a failed restore and a warning. The gateway ends on the console's exact config: no
console write, nothing in Change Control, no service restarts. Existing queues keep their class
numbers (`1:4` onward, mapped from fwmarks `0x8004` onward), because the temporary queue is appended.

The cost: each rebuild deletes and recreates every IFB and every WAN ingress qdisc, so packets
arriving in that window are dropped, about 1 s per rebuild, twice per restore. WAN Flood Protection
loses any held drop with the ingress qdisc and puts it back on its 10 s re-check; the redirect
check above covers the case where its re-check lands inside the rebuild.

What does not work: an unchanged `PUT` of a queue or of `/qos/global` (a no-op or refused), and
the console's `force-provision` (the gateway fast-applies only what changed, so QoS is skipped).
Changing the WAN's Smart Queues rate in UniFi Network does rebuild the tree, but leaves the rate
moved, and two back-to-back writes merge into one apply with no QoS change.
`UniFiApiClient.SetWanSmartQueuesAsync` sets those fields if a caller ever needs to.

## Files on the gateway

| Path | Written by | Purpose |
|------|-----------|---------|
| `/data/on_boot.d/20-sqm-<wan>.sh` | Deploy | Self-contained boot script. Rebuilds everything below at every boot. |
| `/data/sqm/<wan>-speedtest.sh` | Boot script | Calibration. |
| `/data/sqm/<wan>-ping.sh` | Boot script | Latency loop. |
| `/data/sqm/<wan>-result.txt` | Speedtest script | `Measured download speed: <N> Mbps`, the last good calibrated rate. |
| `/data/sqm/probe-<interface>.lock` | Shaper lift | Present while a learning sample holds the shaper lifted. |
| `/data/network-optimizer/bin/speedtest` | Boot script | Managed Ookla CLI, pinned build. |
| `/var/log/sqm-<wan>.log` | All three | Per-WAN log, trimmed to 2000 lines each time the boot script runs. |
| `/data/on_boot.d/20-sqm-monitor.sh`, `/data/sqm-monitor/` | Deploy | SQM Monitor. |
| `/etc/systemd/system/sqm-monitor.service` | Monitor script | Runs the monitor HTTP server. |

`<wan>` is the connection name after `InputSanitizer.SanitizeConnectionName()`.

## Boot script

Runs on every boot and on every deploy.

1. **Dependencies.**
   - Ookla CLI: `speedtest_is_valid()` checks the file at the managed path is a regular executable,
     matches the pinned SHA-256 for the architecture (aarch64, armhf, x86_64), and prints the pinned
     `Speedtest by Ookla <version> (<build>)` line. When it fails, the script downloads the pinned
     tarball from `install.speedtest.net` over HTTPS only, capped at 120 s and 4 MiB, and checks the
     archive hash. On HTTP 403, 404 or 410 (the CDN answers 403 for a release it no longer
     hosts) it downloads Ookla's `.deb` for the same build from Packagecloud, checks that hash, and extracts the binary with `dpkg-deb`. It adds no apt
     repository, runs no maintainer scripts, and leaves the gateway's own `speedtest` package alone.
     The binary hash is checked again, then `mv` activates it atomically. A failed install logs a
     WARNING and the deploy continues; calibration then refuses to run until the binary validates.
   - `jq` from apt, after one `apt-get update` if it is missing.
   - A missing `awk` or `jq` is logged as an ERROR.
2. **Directories.** `mkdir -p /data/sqm`.
3. **Speedtest script** and 4. **ping script**, written from quoted heredocs.
5. **Crontab.** Removes this WAN's lines, then adds one line per calibration time and one
   `*/1 * * * *` ping line. The ping line skips the minutes that match a calibration time. Each line
   exports `PATH` and `HOME=/root`.
6. **Initial calibration.** Stops any earlier `systemd-run` timer for this speedtest script, then
   schedules the speedtest script `initialDelaySeconds` from now.

## Speedtest script (calibration)

Runs at the two configured times, after every boot, and on demand from the page (Operator and up).

1. Ensure `awk` and `jq`. A missing one is installed from apt (`mawk` for awk), retried after
   `apt-get update`. Still missing: ERROR, exit, tc untouched.
2. Validate the managed Ookla binary. Invalid: ERROR, exit, tc untouched.
3. Wait up to 90 s for the probe lock to clear. A lock older than 120 s is stale and removed. Then
   wait up to 20 s for a running `ping.sh` to finish, and hold the probe lock until the script
   exits, so no ping run rewrites tc during the measurement. Cron skips the ping only in the
   scheduled minutes; boot and manual calibrations rely on the lock.
4. Require `ifb<interface>`.
5. Lift download to the probe rate with the configured burst mode, and set upload to nominal, so the
   measurement runs unshaped.
6. Run `speedtest --accept-license --accept-gdpr --format=json --interface=<wan> [--server-id=<id>]`.
7. `download.bandwidth x 8 / 1e6` is the measured Mbps. With a learned profile, multiply by
   `MeasuredToShapedFactor`.
8. Floor at Min.
9. Blend with the schedule. The slot value is interpolated at quarter-hour steps toward the next
   hour's slot (`:00` 0%, `:15` 25%, `:30` 50%, `:45` 75%).
   ```
   if measured >= 0.9 x slot:  blended = slot x within + measured x (1 - within)
   else:                       blended = slot x below  + measured x (1 - below)
   rate = blended x overhead            (no slot: measured x overhead)
   ```
10. Dynamic upload: the upload slot, interpolated the same way, clamped to [min upload, nominal].
11. Clamp to Max, then to `Max x safety cap`, then to `link speed x 0.98` when the link speed is known.
12. An unusable rate (empty, non-numeric, or zero) never reaches tc. The script restores the rate in
    `result.txt` if that one is usable, else leaves the probe rate and logs it, then exits 1.
13. Write `result.txt`, apply download and upload, log `Adjusted to <down> Mbps (down), <up> Mbps (up)`.

## Ping script (latency loop)

Runs every minute except during a calibration minute. It never calls apt.

1. Require `awk`. Stand down (exit 0) while a fresh probe lock exists: a learning sample or a
   calibration holds it.
2. Read `result.txt` and require a number above 0 and below 100000.
3. Require `ifb<interface>`.
4. Starting rate, from the interpolated slot and the last calibration:
   ```
   MAX_DOWNLOAD_SPEED = min(slot x overhead, Max) x within + result x (1 - within)
   ```
   With no slot it is the calibrated result.
5. Dynamic upload: compute the upload slot rate.
6. Schedule cap: `AbsMax x safety cap`. GPON and XGS-PON scale it by `slot / nominal`, so the cap
   follows the curve. Clamp the starting rate to the cap, and both to `link speed x 0.98`.
7. `ping -I <wan> -c 10 -i 0.5 <host>`, average RTT.
8. `n = int((latency - base latency) / threshold)`, then:
   ```
   latency >= base + threshold:   rate = start x decrease ^ ((n + 1)^0.7 - 1),  floored at Min
   latency <  base - 0.4:         start < 0.92 AbsMax -> start x increase^2
                                  start < 0.94 AbsMax -> 0.94 AbsMax
                                  else                -> start
   otherwise (and latency - base <= 0.3):
                                  start < 0.90 AbsMax -> start x increase
                                  start < 0.92 AbsMax -> 0.92 AbsMax
                                  else                -> start
   ```
   The `(n + 1)^0.7 - 1` exponent is gentle on a single transient spike and steep under real
   congestion.
9. Clamp to the schedule cap and to Max, round, and skip a rate of 0 or below.
10. Hysteresis, against oscillation only. Step 8 starts from the schedule every run, so at a
    line's limit it cut and recovered every minute. A one-off cut (a speed test, a burst) still
    recovers on the next normal run (`p` in `<wan>-hold.txt`), and that recovery is recorded in
    `<wan>-recovered.txt`. A cut within `OSCILLATION_WINDOW` (300 s) of the last recovery holds:
    `HOLD_RUNS` (3) runs at no more than what the tree carries, then (`c`) one `increase` step per
    run from the tree's rate until it reaches the computed rate, which records a recovery again.
    Lower rates always apply, and a rise with no cut behind it (a tree UniFi rebuilt at its own
    rate) is not limited.
    The swing has two causes the ping cannot tell apart: congestion upstream (evening load at the
    ISP) and our own heavy download traffic filling a short upstream queue (multi-stream downloads
    once the rate is above what the path passes under that load). Both persist, so recovering at
    once only cuts again a minute later, and holding is right for both; timing, not the cause,
    separates them from a one-off spike.
11. Dynamic upload: a latency cut scales upload by the same fraction, floored at min upload. The
    ping cannot tell which direction is congested.
12. Skip the tc write when neither root rate would change. Otherwise apply both and log
    `Ping adjusted to <down> Mbps (down), <up> Mbps (up) (latency: <ms>ms)`.

## tc functions

`ScriptGenerator.TcFunctionsText` is the only copy. The speedtest script, the ping script and the
shaper lift all embed it.

- **`update_all_tc_classes <dev> <rate> [burst mode]`.** Refuses an unusable rate: `rate 0Mbit` on
  the root class takes the whole direction down. Sets root `1:1` to `rate = ceil = <rate>`. For each
  child of `1:1` whose rate is `64bit` (stock best-effort) or `100Kbit` (already ours), sets
  `rate 100kbit ceil <rate>`, keeps its `prio`, and retunes its fq_codel leaf. A child with a real
  guaranteed rate is a UniFi QoS class and stays untouched.
- **fq_codel leaf.** `target 5ms`, `interval 100ms`, `ecn`. `memory_limit` is 4 MB up to 300 Mbps,
  rises linearly to 8 MB at 750 Mbps, and stays at 8 MB above that. `limit` is left as UniFi set it
  (2000p, 10240p above 1 Gbit on UniFi OS 6); scripts before `TREE_MODEL` 2 forced 2000p.
- **Burst.** Mode 0: 5 bytes per Mbps, clamped to 1500..5000. Mode 1 (rate-proportional, about
  1 ms of line time): 125 bytes per Mbps, clamped to 1500..131072. Mode 1 applies to the download
  (IFB) side only. The page turns it on for a new WAN; a saved WAN keeps its stored value.
- **`tune_tc_performance <dev>`.** Re-applies burst and fq_codel at the current root rate without
  changing it. Used on upload when `ShapeUpload` is off.
- **`read_root_rate_mbps <dev>`.** The current root rate in whole Mbps: the HTB root class `1:1`,
  else a CAKE root's `bandwidth`. Empty when neither is there. The ping script, `tune_tc_performance`
  and the shaper lift all read rates through it.
- **`apply_cake_root <dev> <rate>`.** The CAKE path of `update_all_tc_classes`, see below.

All arithmetic goes through the awk helpers `num_i`, `num_f`, `num_s` and `num_bool`, under
`LC_ALL=C`. Never reintroduce `bc`: it is not in the UniFi OS firmware base, so every firmware
upgrade removes it.

## CAKE download shaper

An experimental power-user option per WAN (`CakeDownload`, off by default, also for a new WAN). The
measurements behind it come from one UCG-Fiber on PPPoE with GRO.

- **Scope.** Download only. `update_all_tc_classes` takes the CAKE path only for `$IFB_DEVICE` and
  only when `DOWNLOAD_QDISC` is `cake`. Upload stays HTB and fq_codel, burst included. The WAN
  device, its ingress qdisc and the redirect filter are never touched, so WAN Flood Protection's
  filters are safe (`ScriptGeneratorTcScopeTests`).
- **Install and retune.** `apply_cake_root` changes the bandwidth of a CAKE root that is there.
  When the IFB has UniFi's HTB tree instead, it runs `tc qdisc replace dev ifb<wan> root handle
  ca4e: cake ...`. Every call restates the full option set: `besteffort ingress dual-dsthost nat
  no-split-gso overhead <N> mpu 84`.
  - No `memlimit`: CAKE sizes its own buffer (4 x rate x interval, capped at 10240 packets x MTU,
    about 15.5 MB at 1 Gbit). CAKE counts skb truesize, so the `calc_fq_mem` value (8 MB at 1 Gbit)
    filled at about 2 MB of GRO backlog under a Steam download.
  - `dual-dsthost nat` gives each LAN device a fair share (conntrack lookup behind NAT). One device
    with one flow next to one with eight, at 400 Mbit: 49 Mbit with HTB, about 195 with CAKE.
  - `no-split-gso` is required on a GRO path: splitting cut two flows from 888 to 620 Mbit with one
    core at 100%. CAKE turns splitting on below 1 Gbit unless told otherwise.
  - `overhead` comes from the interface name: 50 for `ppp*` (PPPoE on a VLAN), 42 for a VLAN
    sub-interface, 38 otherwise (`ScriptGenerator.CakeOverheadBytes`).
- **Rate.** The rate logic is unchanged and its result is CAKE's `bandwidth`. With overhead
  accounting that is a wire rate, so on PPPoE the same number gives about 3% less IP throughput
  than HTB, which under-counts GRO packets (#1324). No CAKE factor is applied until there is data
  from more than one path.
- **UniFi resets.** Boot, a PPPoE redial, a Smart Queues toggle or a QoS edit brings UniFi's HTB
  tree back. The next ping run sees no CAKE root, does not take the rate-unchanged skip, and
  installs CAKE again; calibration does the same. UniFi download QoS classes do not apply under
  CAKE; replacing a tree that has any logs a WARNING.
- **Shaper lift.** The lift sets `DOWNLOAD_QDISC=existing`: it retunes a CAKE root that is there
  and never installs one, so it lifts and restores whatever the last deploy left.
- **Turning it off.** A deploy with the option off, a disabled WAN, and Remove delete only the
  CAKE root with handle `ca4e:`, then restore UniFi's queues (see
  [Restoring UniFi's queues](#restoring-unifis-queues)). If the restore fails, the warning says
  download is unshaped until Smart Queues is applied again in UniFi Network. The delete names
  handle and kind, so it fails rather than removing an HTB tree UniFi rebuilt in the meantime.
- **Readers.** The SQM Monitor, `GatewayShaperProbe` (Config Optimizer) and the ping script read a
  CAKE root's bandwidth as the shaped rate.

## Congestion profile learning

Learning measures the WAN once an hour for a week and builds a curve from what the line delivered,
in place of the connection type's assumed pattern.

**Start.** `SqmLearningService.StartAsync()` (Operator) deletes the previous run's samples and
creates an `sqm_learning` scheduled task: hourly, first run one minute out, 1 to 28 days (default 7),
2 to 20 s per direction (default 4). The task shows on Alerts & Schedule - Schedule. It is the only
record of whether learning is running; the `SqmCongestionProfile` row holds the data.

**Each run** (`SqmLearningExecutor.RunAsync`):

1. Past the end time: recompute, mark complete, disable the task, notify.
2. Read the gateway (`GatewayInterfaceRateProbe`, one SSH call): 3 s of rx/tx counters on the
   data-path interface, the gateway's local day, hour and minute, and whether a `*-speedtest.sh` is
   running. The local day and hour are the slot the sample lands in.
3. Decide idle. `WanIdleGate` reads the SNMP `interface_counters` series for the WAN's counter
   interface (the one Live View and ISP Health show, which is the physical port for a VLAN or PPPoE
   WAN): the peak over the last 60 s, no older than 90 s. Without monitoring data it uses the
   gateway counters from step 2. Idle means at most `max(1 Mbps, 1.5% of nominal)` in each direction.
4. Defer as "waiting" and retry in 10 minutes when: the SQM speedtest is running, a scheduled SQM
   calibration is within 3 minutes, another enabled WAN speed test schedule is within 3 minutes
   either side, the WAN is not idle, or (when SNMP decided) a fresh gateway read says it is busy.
5. Size the lift. Download: the calibration probe rate (`Max x 1.03`). Upload:
   `max(nominal + 1, nominal x 1.10)`. Both rise to any lift remembered from earlier samples. With
   a link speed override saved on the WAN, both stay under `override x 0.98`.
6. Run the gateway WAN speed test with that duration, 10 streams, not stored as a speed test
   result, wrapped by `SqmShaperLiftScript`.
7. Wait 2 s and read the gateway again. Traffic still on the line means the sample was contended:
   record nothing, defer.
8. Store an `SqmLearningSample`. A direction at 95% or more of its lift is probe-limited; its next
   lift rises to 1.5x (download) or 1.25x (upload) of what it measured, up to the ceiling.
9. A failure, including a run with zero throughput in either direction, counts toward
   `ConsecutiveFailures`. The third in a row notifies, then every 24th.
10. Recompute the profile from every successful sample of the run.

**Shaper lift.** `SqmShaperLiftScript` waits up to 20 s for a running `ping.sh`, creates the probe
lock, reads both root rates, and installs an `EXIT` trap that restores them and removes the lock. It
lifts only the devices that have a root rate, runs the test, and drops stderr so progress lines stay
out of the JSON the app parses. The ping script stands down on the lock and the speedtest script
waits for it, so neither writes over the lift.

**Learner** (`CongestionProfileLearner.Learn`, deterministic):

1. Drop samples with an invalid slot or zero throughput.
2. Per hour of day with at least 4 samples, drop a sample below 0.45x or above 1.8x that hour's
   median, in either direction.
3. Average each of the 168 slots, then smooth over the week ring. Weights: own slot 1.0, adjacent
   hour 0.5, same hour on other days 0.25, adjacent hour on other days 0.1. An empty neighbourhood
   falls back to the hour-of-day mean, then the overall median.
4. The peak comes only from samples that were not probe-limited. When every sample was, the peak is
   the smoothed maximum and `PeakIsLowerBound` is set.
5. Multiplier per slot = smoothed / peak, clamped to [0.2, 1.0].
6. Reliable = at least 100 valid samples, 70% of slots covered, and 6 distinct days.

**Use.** The page offers the learned curve once a profile exists; the user selects it per WAN, and
the next deploy applies it through `ApplyLearnedProfile()`. The profile exports as JSON with slot
layout `index = day * 24 + hour, day 0 = Monday`.

**ISP Health.** Load analysis on the primary WAN excludes each scheduled SQM calibration (30 s from
its scheduled time) and each learning sample (from `20 s + 2 x duration` before its stamp to 5 s
after). Learning samples are not stored as speed test results, so nothing else marks them.

## Status and monitoring

- **SQM Monitor.** `20-sqm-monitor.sh` installs `sqm-monitor.service`, which runs `busybox httpd` on
  the gateway's TC monitor port (default 8088). Every request returns JSON per WAN: current root rate,
  last calibrated rate, last speedtest (measured and adjusted), last ping adjustment, whether a
  speedtest is running, and the last ERROR not followed by a successful adjustment.
  `SqmService` polls it through `TcMonitorClient`. The script also removes the netcat-era watchdog
  timer and cron line.
- **Deployment status.** `CheckDeploymentStatusAsync()` runs one SSH command that reports udm-boot,
  boot script and cron counts, the SQM Monitor, the managed Ookla CLI (the same validation as the
  scripts), `jq`, scripts still calling `bc`, and ping scripts without the probe-lock guard. The last
  two make the page ask for a redeploy.
- **Log contract.** The SQM Monitor and `SqmDeploymentService` parse these strings from
  `/var/log/sqm-<wan>.log`: `Starting speedtest adjustment`, `Measured: <N> Mbps`,
  `Adjusted to <N> Mbps`, `Ping adjusted to <N> Mbps ... (latency: <ms>ms)`, and `ERROR:`. Changing
  their wording breaks status parsing.
- **Manual calibration.** `TriggerSqmAdjustmentAsync()` runs the speedtest script with a 90 s timeout.
  Any stdout is an error; with none, the last `ERROR:` line in the log is the reason.

## Authorization

Both services are `[MutatingService(SiteScoped = true)]`; the role is checked on the site in context.

| Role | Adaptive SQM | Learning |
|------|--------------|----------|
| Viewer | Status, logs, WAN status, connection test | Status, samples, export |
| Operator | Deploy, deploy SQM Monitor, clean scripts, run calibration | Start, stop, clear, remove schedule, sample now |
| Admin | Remove Adaptive SQM, install udm-boot | |

## Firmware upgrades

A UniFi OS upgrade resets the root filesystem and keeps `/data`. The boot script runs at the next
boot and rebuilds the scripts, the cron lines and the first calibration. `jq` comes back from apt.
The Ookla CLI lives under `/data` and survives as is. Rates never depend on `bc`.
