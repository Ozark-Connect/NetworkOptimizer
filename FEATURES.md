# What Network Optimizer Can Do

Everything Network Optimizer does, organized the way the app is navigated. Requirements are in
parentheses where a feature needs more than a UniFi Console connection: Gateway SSH, Device SSH,
an On-Site Agent, AP Telemetry, InfluxDB, or HTTPS.

**Jump to:** [Dashboard](#dashboard) · [Multi-Site](#multi-site) · [Monitoring](#monitoring) ·
[Network Tools](#network-tools) · [Client Performance](#client-performance) ·
[Config Optimizer](#config-optimizer) · [Performance Tweaks](#performance-tweaks) ·
[Change Control](#change-control) · [Firmware Rollout](#firmware-rollout) · [Wi-Fi Optimizer](#wi-fi-optimizer) ·
[Security Audit](#security-audit) · [UPnP Inspector](#upnp-inspector) ·
[Threat Intelligence](#threat-intelligence) · [Web Application Firewall](#web-application-firewall) · [Adaptive SQM](#adaptive-sqm) ·
[WAN Steering](#wan-steering) · [WAN Speed Test](#wan-speed-test) ·
[Client WAN Test](#client-wan-test) · [LAN Speed Test](#lan-speed-test) ·
[Client Speed Test](#client-speed-test) · [Alerts & Schedule](#alerts--schedule) ·
[Settings](#settings) ·
[Supported Hardware](#supported-hardware) · [Accounts and Access](#accounts-and-access) ·
[Integrations and API](#integrations-and-api) · [Installation and Platforms](#installation-and-platforms)

## Dashboard

- **Edit Layout** - move, show or hide, resize (full or half width), and stack cards
- **Quick Stats** - UniFi Devices, Security Score, Adaptive SQM Status, Security Findings, Threat Events (24h), Wi-Fi Health
- **Active Alerts** - top three open alerts, with Acknowledge and Resolve in place; click one to open it on Alerts & Schedule
- **Security Posture**, **Adaptive SQM**, **Threat Trends**, and **Recent Security Findings** cards; click a finding to open it in Security Audit
  - **Threat Trends**: the last 24 hours of threat events, the line turning amber then red where an hour runs well above the day's normal or carries High or Critical events; hover to read each hour's count and its High and Critical events
- **WAN Speed Tests**, **LAN / Client Speed Tests**, and **Wi-Fi Optimizer** summary cards
  - Each recent speed test opens its result, expanded, on its page
- **Device Status** - every device's IP, model, firmware, uptime, clients, and ping
  - Filter by name, type (also AP, router, Wi-Fi, and other common words), IP, model, firmware, or MAC; a tab for each device type on the site (desktop)
  - **Needs Attention** beside the title, with its count: devices offline or in error, whose last restart failed, or that rebooted unexpectedly in the last day
  - Restart reason on hover: firmware, commanded, power cycle, power loss, hang, panic, or watchdog (Device SSH)
  - Restart a device now, at a set time, or at its quietest hour in the next 24 hours (Site Admin)
  - Power-cycle a PoE-powered device's switch port instead, or when it hangs (Site Admin)
  - Restarts close together run once each, top of the uplink tree first
  - Restarts wait out firmware upgrades, provisioning, Firmware Rollout, and Change Control
  - A scheduled restart missed while Network Optimizer or the UniFi Console was down moves to its next quiet hour, or the same time the next day, instead of running off-hours
  - Its restart reason names who asked, how, and which devices lost power with it
  - **Device: Restart Failed** alert when a requested restart does not complete
- **Live View** - the 2D or 3D map embedded on the Dashboard
- Access network cards, with paging across several devices:
  - **Cable Modem Stats (DOCSIS)** - channels, power, SNR, correctable and uncorrectable errors
  - **ONT Stats (GPON / XGS-PON)** (or **Fiber Stats** for Active Ethernet) - optical levels, PON status, SFP health
  - **Cellular Stats (5G / LTE)** - RSRP, RSRQ, SNR, band, cell, tower, neighbors; **Reset Radio** when stuck off 5G
  - **Starlink Stats** - obstruction sky map, loss, power, Ethernet speed, uptime, GPS, last outage
  - Cable modem and ONT error counts cover the last 24 hours, or since reboot (InfluxDB)
  - Last-24-hour sparkline behind the signal reading (downstream SNR, Rx optical power, cellular signal quality), on the gauge's own scale; hover to bring it forward (InfluxDB)
  - Last-24-hour RSRP sparkline in the Cellular **5G NR** and **LTE** boxes, shown on hover with the live reading (InfluxDB)
  - Data usage of the WAN a UniFi cellular modem (tunneled over the LAN or on a gateway WAN port) or a cellular gateway's built-in modem carries, beside the cell details: used against cap, days remaining, billing cycle; click it for Alerts & Schedule - Data Usage (shown when the WAN is tracked there)
- Sites overview (multi-site): sites, consoles connected, agents online, and sites that need attention

## Multi-Site

- Manage many UniFi sites from one server, each with its own database and InfluxDB buckets
- **Sites** page - per-site cards with console status, license, agents online, Site Health, and quick switch
  - Each card shows the UniFi Console and the gateway model
  - Over 10 sites: filter by name, Console name, or Gateway model, or to sites that need attention
- Dashboard **Sites** card - every site's Site Health and top issue, worst first; the top issue opens the page to investigate it on the hour it happened (the offline device in Device Stats, the radio in Wi-Fi Optimizer - Metrics, the link in LAN Health, or Network Performance on the primary WAN or the LAN scope); **Less** (one row of tiles, two on a phone) / **More** views; click a row to switch to that site; hide a site with its eye icon (per user; **Unhide** on the Sites page brings it back; the site you are on always shows), and a hidden site returns with **New issue** while it is offline or unhealthy after a clean 24 hours; a Firmware Rollout that is scheduled, running, paused, soaking, or reported in the last 24 hours shows on its site and opens Firmware Rollout (a finished one opens its report); a rollout under way or starting within 24 hours ranks its site above degraded sites, below down ones
- Site switcher in the top bar on every page
- **Add a site** wizard - create the site, connect its console, then set up an [On-Site Agent](#on-site-agent) or skip it; a console this server cannot reach connects through the agent, set up first
- Onboard a site over an existing site-to-site VPN with no agent
  - Gets Security Audit, Wi-Fi Optimizer, Performance Tweaks, Adaptive SQM, WAN Steering, and SNMP device health
- Onboard a site through an [On-Site Agent](#on-site-agent) for the full feature set, including behind CGNAT
- Per site: rename, disable or enable, remove, and assign users and roles
- **No UniFi Console at this site** - a main site that only hosts the other sites skips console checks
- Per site: reach the UniFi Console, devices, modems, and ONTs through the agent tunnel
- Per agent site: client speed test target override
- Three sites free for personal use; a lapsed license keeps a site running through a 10-day grace period
- Personal use keeps its three free sites beside a license key, so a key covers only the sites past the third (assign each site in Licensing **Site Coverage**)
- License checks never downgrade a license on failure; a restricted site pauses until relicensed
- Buy a license from the free-tier notices; a subscription key gets **Manage billing** in Licensing and on its grace banner
- Agent management - rename in place, status, version, **Upgrade** commands, **Run It for Me** gateway install and upgrade (Gateway SSH), enrollment tokens
- Per site: Automatic Blocking mode, blocked-source count, and [cross-site blocking](#automatic-blocking) with **Turn On Recommended for All Sites**
- [Trusted Sources](#trusted-sources) - every site's WAN addresses as UniFi Network Lists, so sites admit each other and no one else

### On-Site Agent

- Single outbound HTTPS tunnel per site: no inbound ports, works behind CGNAT
- Proxies the site's UniFi Console, SNMP, and device SSH, fenced to the site's own network
- Latency and loss probes, per-WAN vantage, Upstream Discovery, and Network Tools probes
- SNMP polling buffered across outages
- Per-client WAN usage at the gateway for Live Traffic, plus per-flow and DNS detail while Live Traffic, or a client's Live Traffic in Client Performance, is open (and up to a minute after)
- UniFi Cable Internet DOCSIS capture (agent on the gateway)
- [Automatic Blocking](#automatic-blocking) enforcement on the gateway in seconds, inbound and outbound, with Exceptions (agent on the gateway)
- Relays CyberSecure's outbound threat alerts the moment the gateway logs them (agent on the gateway)
- LAN speed test server (OpenSpeedTest and iperf3) and site-local WAN speed tests
- LAN speed test hosted on the UniFi gateway itself (agent on the gateway, `--lan-speed-test`)
- Buffers up to 12 hours of results to disk through outages; watchdog restarts a stuck agent
- Falls back to HTTPS heartbeats when the tunnel cannot connect; refuses plain HTTP
- Installers check the tunnel route before installing and name the fix: an untrusted certificate, a proxy missing the gRPC route; **Run It for Me** then offers **Accept a self-signed certificate (--insecure)**
- **Reconnecting often** - flags an agent whose tunnel keeps dropping, linked to the agent README's reverse proxy notes
- `proxyAllowedCidrs` pins which addresses the tunnel may reach; every dial is logged on the agent host
- Several agents per site, for example one on the gateway and one on a LAN host
- Runs on Docker, systemd, Proxmox LXC, or the UniFi gateway itself
- Used by: [ISP Health](#isp-health), [Network Performance](#network-performance), [Live Traffic](#live-view),
  [Client Performance](#client-performance) live flows, [Network Tools](#network-tools), [WAN Speed Test](#wan-speed-test), [LAN Speed Test](#lan-speed-test),
  [Client Speed Test](#client-speed-test), and [UniFi Cable Internet](#supported-hardware) stats

## Monitoring

Time-series monitoring on your own InfluxDB, fed by SNMP polling (InfluxDB).

- Every chart: drag to zoom, synced crosshair across the tab, Ctrl-click a series to isolate it
- Hover a filter chip or a stats table row to fade every other line on the tab's charts
- Statistics tables under charts with mean, min, max, and latest
- Restart and alert markers on chart time axes
- Saved history stays viewable while the UniFi Console is unreachable
- Devices without SNMP get health from the UniFi API
- Restarts a device's SNMP (SNMP Location off, then back on) when it still answers but stops serving most of its interface counters; alerts when a restart works, fails, or is refused for permission
- Wired clients the console drops stay online while their switch port carries traffic (SNMP)

### Live View

- Live stat tiles: **WAN Download**, **WAN Upload**, **ISP Health**, ISP and transit RTT and loss
  - ISP RTT and loss read the access floor across access hops, as ISP Health does
  - Transit RTT discounts a router that answers pings slowly; real slowdowns still show
- Gateway tiles: RTT, loss, CPU, memory, temperature, **Fabric Ingress**, **Fabric Egress**
- Last-hour sparkline behind the ISP, transit, and gateway tiles; hover to bring it forward (InfluxDB)
- Last-hour sparkline on the **WAN Download** and **WAN Upload** tiles: trace the line for the rate at any minute, click to move Live View to that moment
- WAN pill selector - one WAN, several to compare, or all
- Opened from Network Performance at a moment, a chip beside the WAN pills goes back to the chart, or **×** returns to live on your own WAN selection
- Live WAN throughput chart
- **3D LAN Flow Map** - live 3D topology with animated download and upload flows for all LAN traffic
  - Overlays: Wi-Fi clients, wired clients, WAN globes, buildings and floor plans from the Signal Map
  - **Wi-Fi heatmap** in **Overlays**: the Signal Map's modeled signal painted across the 3D buildings and the ground, for 2.4, 5, or 6 GHz in the Signal Map's colors; walls show the signal changing with height, each Wi-Fi client glows in its own band's color at the signal its access point hears, and the legend shows the scale
  - UniFi devices and clients drawn as 3D bodies built from their icons; a placed access point sits as it is mounted (ceiling, wall, or desktop) and faces the way its orientation arrow points on the Signal Map
  - Clients sized and shaped by what they are (phone, laptop, TV, desktop, appliance), relative to each other rather than to scale; a TV, a sound bar, or a big appliance (washer, dryer, range, fridge) sits parallel to the nearest wall
  - A Wi-Fi client you have not placed sits as far from its access point as its signal on its band puts it, by the Signal Map's model of that access point (walls, floors, mounting), staying in its access point's room when its signal matches there, never in a narrow null of the antenna pattern or on top of a network device, and best effort inside a wall-mounted access point's directional lobe and away from where another access point is much stronger or right beside it; as its signal changes it glides nearer or farther in the same direction, never while its tooltip is open, and holds its distance for a while after a sudden drop (a wall in the way, or a client about to roam); a roam glides it to the new access point from where it was; in playback, by its signal at that time
  - Buildings with wings get a gable roof per wing, joined in valleys, a part of a lower floor with no floor above it gets its own roof at its own height, and floors that follow the drawn outline
  - A Wi-Fi client's tooltip names its access point above its SSID (the access point at that time, in playback)
  - Search by name or MAC (Ctrl+F or Cmd+F focuses it while the 2D or 3D map has focus or is fullscreen), filter by band, WASD (in Map mode W/S move forward and back, in Orbit they zoom), Q/E (height), and mouse camera, fullscreen
  - Moves like a map: one finger or a left-drag moves across the site, a pinch zooms toward your fingers (and holds the turn still while it does), the wheel zooms toward the cursor (and walks forward and back when the cursor is on the sky), two fingers or a right-drag turn and tilt around a point just ahead of you
  - Wired links run like real cabling from your floor plans' walls: down the wall, under the floor or over the ceiling, and up to the other device; underground between buildings, through the soffit to an eave device, up to a satellite dish in the attic; desk switches lay their devices' cables out in nested lanes; cables to devices sitting together run as one bundle off the wall and split there; Sonos speakers sharing one switch port (one on the cable, the rest on their own mesh) draw as Wi-Fi links from where the port's cable splits; tidy right angles where no walls are drawn but devices are placed; straight links on a site with no walls and no placed devices
  - Rendered look: sun shadows, ambient occlusion, soft room lighting on the floors, plank, concrete (basements and garages) or OSB (sheds) floors, and a see-through ground showing basements and buried runs
  - Dollhouse walls: walls facing the camera, and the roof seen from above, fade as you orbit, so you see into every room
  - Doors, windows, and glass walls as real 3D frames, leaves, glass, and hardware: entry double doors, carriage doors, sectional garage doors, sliders, french doors, double-hung windows
  - Patios, covered decks, carports, sunrooms, and greenhouses: Open (Posts) sides with 4x4 posts and a header, guardrails, and a roof per building (Gable, Lean-to, or Flat, in Shingles, Architectural Shingles, or Glass; Auto leans an attached building against the larger one and roofs an all-glass building in glass); a run of Open (Posts) or guardrail segments drawn out from a building's outline is an attached carport, porch, deck, or balcony, with Roof (Auto, Lean-to, Gable for a porch's own pitched roof, Metal Cover for a standing-seam deck cover, None), Floor (Auto, Concrete Slab, Deck Boards), and Vertical Offset per run, a raised deck on posts above the ground floor, and Open (Posts) pieces as openings in a deck's railing; a straight guardrail across an alcove fills it as a deck, and a closed guardrail loop clear of the building is a freestanding deck; stairs take a Material (Auto, Painted Wood, Wood, Metal, Concrete), and Auto matches the deck or slab a stair meets; shingle roofs show their edges (fascia under the eaves and rakes, caps on ridges and hips), with gutters along the eaves and downspouts at the corners on a residential exterior (a building's Gutters setting turns them on or off); a floor below ground whose outline walls all hang from the ceiling is a crawl space (no floor: its ground is dirt), sloping through those walls' bottom edges, and where only some of them hang, the part the floor's other walls fence off from the rest is one (the slab stops at those walls, a door in them stands on the crawl floor, and the ground round the building follows those walls' slope, rising to bury the basement along full-height walls far from them and leveling to grade well away from them, in the heatmap too); wall pieces in a straight line whose bottoms step one way (a stairwell wall split into rising chunks) draw one even slope; a door in a basement's outline that stands on its floor is a walk-out, the ground outside brought down to the basement floor at the door and rising back to grade, under any ground floor that reaches past the basement too; a floor's rooms past the floor below (the ground floor past the basement, an upper floor's overhang more than 2 ft deep) stand on framing like a raised deck's (a rim, joists, and posts on concrete footings, or on a lower deck), fading with the cutaway as a deck does, wherever the ground falls away under them, and a concrete patio on the ground floor is filled down to the ground; a building's Elevation raises or lowers it against the site's datum, with the devices inside it, on the 3D map and in the heatmap, and the ground is a terrain meeting each building's grade, with decks' footings and downspouts standing on it
  - Cabinets and countertops: base runs with drawers and a stone, wood, or laminate top, upper and tall cabinets, islands, in Shaker, Flat, Raised Panel, or Glass (uppers), painted any color or stained wood (grain)
  - Closets found from your walls get louvered bifolds; wide doors into rooms are interior double doors; wood doors in ten styles (Six-panel, Shaker, Two-panel, Flat, Louvered, Glass, Barn, Shed, Shed with Glass, Deck Gate: an open picket gate for a railing); shed buildings default to shed doors
  - Partial-height walls, ceiling-hung walls, and guardrails (wood, metal, glass) at their set height; stairs with landings and switchbacks, opening the floor above
  - Wall textures with relief, wall colors per side, Unfinished walls (open studs on OSB), shed walls with exposed framing, and shingled roofs
  - **High detail** in **Overlays** switches between full and lighter rendering; phones fall back to the lighter one when full detail fails; any device drops to it on its own when frames stay under 30 fps, and tries full detail again next view when the lighter one runs at its 60 fps cap; a paused map redraws only when something changes
  - **Mode** switch (**Map** / **Orbit**) in **Controls** (atop **Overlays** on a phone), remembered per user on every site: Orbit restores drag-to-rotate; Map turns the view round a point 2 m ahead of the camera (a room's walls from its middle) and has no zoom
  - **Reposition Device** and **Reset Position** (back to automatic placement; not for APs, whose position is their Signal Map place); **Hide Device** takes a client out of your own view of the map, and **Hide Group** removes a multi-client port's group node so its members draw from the device upstream, with **Hidden Devices** in Overlays to bring either back; run Upstream Discovery from a WAN globe, or move it with **Reposition ISP** (saved per WAN and ISP: a new ISP starts from the automatic spot) and **Reset Position**
  - Double-click a client for Client Performance, a UniFi cellular modem monitored in Cellular Stats for its series there, any other UniFi device for its [Network Device Details](#network-device-details) page, or a WAN globe for its ISP Health
- **LAN Topology Flow Map** (2D) - the same live data as a pan-and-zoom flow diagram
  - Each client shows its UniFi Network icon, including custom icons
  - Per-client Wi-Fi LAN traffic, including LAN-only transfers ([AP Telemetry](#ap-telemetry))
  - A signal meter on the card of a mesh AP or UniFi Device Bridge (its uplink signal) and of a UniFi cellular modem monitored in [Cellular Stats](#cellular-stats) (its Signal Quality), following playback
  - Layout changes slide into place: clients and devices joining, leaving, or roaming, and filter or overlay changes
- Both maps: device tooltips, full-duplex load coloring, mesh and MLO backhaul, UniFi Device Bridge and Building Bridge links
- Both maps: a WAN a UniFi cellular modem carries is drawn from the modem to its WAN globe, dashed on the 2D map when it runs as a tunnel over the LAN; a cellular WAN's globe carries a **5G** or **LTE** badge
- Both maps: a WAN globe shows its ISP's logo (the one UniFi Network shows, by ASN) where one exists, cached on the install like client icons
- Historic playback on both maps - scrub, play, change speed, ranges from 1 hour to 30 days or everything stored (InfluxDB)
- **Live Traffic** (formerly Bandwidth Hogs) - who is using the WAN now, and who used the most from the last hour to 30 days
  - **WAN** or **LAN + WAN** view; follows the playback timeline
  - Measured at the gateway rather than estimated ([On-Site Agent](#on-site-agent) on the gateway); the **WAN** view then lists each interface behind a shared switch port (a hypervisor, a NAS) on its own row
  - Apps, protocols, destinations, and DNS stay in memory; only aggregate usage per device is stored, not per app or protocol ([What Live Traffic Stores](docker/DEPLOYMENT.md#what-live-traffic-stores))
  - Turn off Live Traffic flow and DNS capture per site in Settings - Monitoring - **Live Traffic**; the card still ranks clients by usage (Site Admin)
  - **By** client, app, destination, or route; open a client to see its flows
  - **Detailed View** - every flow through the gateway ranked by current rate, with no row limit (On-Site Agent on the gateway)
    - A filter icon on each column opens its filter editor; the By client, app, destination, and route views sort by any column
    - **Recent ↓** and **Recent ↑**: each flow's data in the last 5 minutes (or since Live Traffic started), sortable busiest first, also per group and on a client's Live Traffic in Client Performance
    - Opens on the last Download, Upload, or Recent sort (busiest first) you picked, remembered per browser and site
    - Click any client, destination, app, route, protocol, or port to filter to it, and again to let it go; hide a value with the button beside it or Alt-click; filters are in the link
      - Several values of one kind match any of them (this client or that one) and share one chip ("Client Laptop or TV"); different kinds all apply
      - Click a chip to edit it: every value of that kind with how many flows carry it, search or type one that is not on screen, Include or Exclude
        - Muted below: values the other filters hide; clients with no traffic now or offline; apps seen in the last 10 minutes and your Custom Apps; routes carrying nothing, LAN included; TCP, UDP, ICMP, and the well-known ports (with their service names) when quiet
      - **+ Filter** picks a kind to filter by (Client, Destination, App, Route, Protocol, Port, Resolver, or Action in History)
      - **N clients bypassing** on the Live DNS tile filters to those clients, with Live DNS on **Bypass**
      - **N firewall blocks** on the Active flows tile: your clients' blocked connections in the last 10 minutes; opens History filtered to Blocked
      - An app filter for a service keeps the flows named for their app: HTTPS still lists the Apple or Netflix flows on 443, and takes in QUIC
      - Save the filters, search, and grouping to presets **1** to **5** (**1** to **3** on a phone) and load one with a click, or clear it with another, remembered per user and site
    - Hover a client for its connection, address, and a link to its Client Performance page (Device Stats for the Gateway and UniFi devices); a remote-user VPN or Tailscale client reads as one ("VPN Client (address)")
    - With [Tailscale](#settings) connected, Tailscale clients and destinations show their tailnet names, including WireGuard flows to a device's endpoint
      - A device's busiest endpoint flow reads **Direct**, the rest **Path probe**; flows to Tailscale's relays are named by region (Tailscale DERP (Dallas)) and read **DERP relay** or **STUN**
      - With Tailscale on an [On-Site Agent](#on-site-agent)'s host that routes for the tailnet, traffic it carries for a device shows as that device
      - Tailscale clients carry the Tailscale icon in **Flows** and **Where It's Going**; the **Tailscale** filter keeps the tunnel and everything Tailscale devices send or receive
    - Sort by any column, either way; rows and diagram nodes hold still under the pointer, slide when they move, and an expanded flow stays in place on screen while the list changes, again once you scroll back and settle on it
    - Apps named by the gateway's DPI (UniFi Network's own records), else by the domain the flow went to, the port, or the address's owner (GeoLite2 ASN), with the same app icons as Client Performance
      - Recognized from their traffic: a phone's Wi-Fi Calling (IPsec to a mobile carrier), iperf3 (TCP and UDP 5201), Tailscale (UDP 41641 on either end), Ookla Speedtest servers (a speed* name on TCP 8080), and between your own devices Google Cast, Midea appliances, LG webOS TV control (to a device whose vendor is LG), HomeKit to an IKEA DIRIGERA hub (TCP 8000, to a device whose vendor is IKEA), AirPlay (TCP 7000, to a device whose vendor is Apple), Samsung TV Control (TCP 1515 and 1516, to a device whose vendor is Samsung), Matter (UDP 5540), and UniFi WebRTC (a UniFi app's live video and data session to a UniFi Console: UDP on a per-session port while the same client holds HTTPS to that console)
      - Apple and Backblaze traffic named from their own address space even with no domain seen; ICMP is ICMP whoever answers it
      - A stream with no name of its own takes the app of its named siblings (same client, protocol, and port), never on shared ports like 443
      - Network Optimizer's own traffic: On-Site Agents and browsers reaching this install (by its host name or address), and its polls of the AP Agent
      - **Custom Apps** - name your own apps by protocol, port, and optionally a domain or address; checked first, in your order (Site Admin)
        - Hover an unnamed port like UDP 21324 in the table or Where It's Going and **Name This App**, prefilled from the flow
        - The form previews how many live flows it matches, and which custom app above it would name them first
        - Also in Settings - Monitoring; applies to History, the Dashboard card, and Client Performance
    - **ISP cache** badge on a destination served from a content cache inside your ISP's network (Google Global Cache, Netflix Open Connect, Meta FNA, Akamai): the owner's hostname (or UniFi Network's DPI name for the flow) on an address your ISP announces, named with the ISP and its ASN (GeoLite2 ASN). A cache node the device resolved out of view takes the app its neighbors in the same /24 were named with
    - Destinations named by DNS, else by reverse DNS (PTR) or the address's owner
      - Badges: one of your sites carries its site name, an Extra Trusted Address (Trusted Sources) reads **Trusted**, and a client or UniFi device on another VLAN carries its UniFi name and Network (hover for its switch port)
      - Hover a destination for its address, its Threat Intelligence drill-down, and Trace (from the vantage that probes the flow's WAN); your own clients and devices link to Client Performance or Device Stats instead
      - Every address and domain on a hover card copies with one click; Live DNS queries and outside resolvers get the same card
    - Parallel streams from one client to one destination shown as one row with a stream count
    - **Round trip** in a flow's detail: timed by the Gateway as each connection opens, to the destination and to the client
      - **RTT** column, sortable, on desktop; hover a value for the client's round trip
      - Hover a destination or client for its median round trip over the connections shown
      - Not on Gateways whose firmware reports no connection events, such as the UDR7
    - **Where It's Going** - client to app to route, by rate or by flow count; by rate each band splits into download and upload in its route's color, and each node shows both rates; hovering a route lists its top destinations (on LAN, the hosts); the gateway's own VPN tunnel is left out so tunneled traffic counts once
      - With **Ended** shown, it draws the ended flows, by flow count or by **Data** (each flow's **Recent** bytes)
    - **Live DNS** - lookups to the gateway, to DNS servers on other VLANs, and to outside resolvers; blocked lookups (NXDOMAIN, or a 0.0.0.0 / :: answer), response time, and DNS bypass (including DoH and DoT, not counting a site resolver's own encrypted upstream)
      - A lookup the gateway redirects (DNAT) to a site resolver shows the attempt and the resolver that answered, and is not counted as a bypass
      - **Hide Local** - leave out lookups answered only with addresses on the site's networks, remembered per user and site
    - Per flow: two-minute rate chart, session start, bytes and packets each way, ports, client and destination Networks, the remote address's ASN, the DNS lookup behind it, and the policy that allowed it - UniFi Network's record once the flow ends (UniFi Network 11), and for a live flow, the site's Firewall Policies evaluated by the Security Audit's engine (client, IP, network, domain, and region policies)
    - **Active** and **Ended** flows; **Pause**
      - **Ended** keeps flows for 10 minutes, and flows that moved 10 MB or more (a download, a speed test) for an hour; a quiet flow that moved 10 MB or more stays in **Active** while its **Recent** bytes last (5 minutes)
      - **Ended** sorts the way **Active** does (a rate column becomes its **Recent** column) until you sort **Ended** yourself
    - Per-flow and DNS detail leaves the gateway only while someone is viewing it (and up to a minute after, so a return is live immediately), and is never stored
    - **History** - the flows UniFi Network still holds (its recent window, under an hour), allowed and blocked: a **Timeline** of flows or data per minute (drag to pick a window), the same filters, sorted by time or data, with each flow's duration and the policy that allowed or blocked it. Reads the console's own records, so it needs no agent (UniFi Network 11)
- **Port Statistics** - PoE draw, rate, bytes, unicast, multicast, broadcast, errors, and discards per port, and the port's client (its last one while asleep or unlisted, live and when you scrub back), linked to Client Performance
- **Add to Dashboard** - pin Live View to the top of the Dashboard
- Advisories: **Flaky Monitoring Targets**, unpolled SNMP devices, Upstream Discovery results ready

### ISP Health

- One score for the internet connection, split into **Access Layer**, **ISP Network**, and **Transit**
- Technology-aware thresholds: GPON, XGS-PON, DOCSIS, PPPoE, Direct Ethernet, Fixed Wireless, Satellite, Cellular, DSL
  - PPPoE detected from the gateway; re-score under a different access technology
- Factors: Speed vs Plan, Idle Latency, Packet Loss, Loaded Latency, Loaded Loss, Physical Link
  - WAN Speed Test loss feeds Packet Loss and Loaded Loss
  - Physical Link reads ONT optics, DOCSIS RF, cellular signal, or the Starlink dish
  - DOCSIS uncorrectable errors are judged for SC-QAM and OFDM channels separately, each on its own thresholds
- **Uptime** and outages, with where the path broke and a per-hop recovery timeline
  - LAN outages kept apart from WAN; **that was me** excludes a self-caused outage
  - On cellular, an outage during a firmware upgrade, restart, power loss, or crash of the scored UniFi modem is not scored
- **Findings** with links into the charts; Smart Queues and Adaptive SQM recommendations
- Per-hop detail: RTT, P90 jitter, loss, address, and reverse DNS
  - Hover an **ISP Network** hop for its address to copy and a Trace link to Network Tools, from the vantage that probes its WAN (as on **Latency Targets**, the Network Performance charts, **Upstream Path Discovery**, and the episode hop table)
  - **Not on path** opens the hop in Network Performance's **Latency Targets**, filtered to its WAN, to review and disable it
- **Access floor**: idle latency from the lowest RTT across all access hops at each moment
- **Networks on Your Path** - per-ASN grading, including IX peering
- **Path & Congestion Events** - congestion events, path shifts, and path changes
  - **Path Localization** - when an Internet or Custom target degrades and the rest of the connection stays clean, traceroutes from the vantage that measures it place where the degradation first appears, or say it is the return path or far side
  - Hop table per episode: loss, normal to during RTT with one bar per trace behind it, return hops, ICMP-limited hops; **Re-run** in Network Tools; each target opens on Network Performance over the episode
  - A slowdown that comes and goes is read trace by trace: hops that slow in the same traces as the destination show where it first appears, and the verdict says when that could be the return path
  - Hops a trace reads as elevated are pinged during the episode, so a router that limits traceroute replies is not blamed; a hostname target is traced at one address for the whole episode
  - The hop table shows each hop's location on desktop, read the same way as Network Tools' traceroute
  - A traced route change shows once, as its path shift with the hop table; it is not congestion and does not score
  - A sustained rise on RTT alone, with no loss and no wider jitter, is a route change too: it shows as a path shift with its hop table even when no step was detected
  - On the Per-Network RTT chart, an episode that is a route change is shaded as a path shift, in the path shift's blue, not as congestion
  - On a cellular WAN, an RTT step at an LTE/5G mode change shows as that change (**LTE → 5G**, **5G → LTE**), not as a route change, in the events list, on the chart, and in the PDF
  - Episodes across 2 or more destination networks lower Transit Health by impact (length, breadth, depth, and time of day), shown as a **Path Congestion** row
  - Banner at the top of ISP Health while a path is being traced and for 24 hours after; dismissible, and a new episode shows again
  - **Acknowledge** on a recurring finding in one destination network that could not be pinned on a forward hop (Site Admin), on the finding or under its hop table: it moves to **Acknowledged** and stays scored, and its episodes leave the top banner, and leave the events list and the chart for an **Acknowledged** filter. It shows again if another target joins it, its last clean router changes, or it starts costing points
  - The ISP Health PDF carries the episodes: their findings and events, and a Path Traces section with each verdict and hop table
- **Per-Network RTT** chart; BGP tool links (HE BGP Toolkit, bgp.tools, RIPEstat)
- Starlink scoring on sky obstruction, dish loss, and outage burden, with hardware-fault caps
- Per-WAN scores on multi-WAN sites (WAN Vantage)
- **Export PDF** report for any window

### LAN Health

- Finds the LAN faults UniFi Network does not report, from sources it does not read: the AP's own kernel log and the Gateway's switch chip. An AP uplink that drops for three seconds a few times a day shows as up in UniFi Network; LAN Health counts every drop, says when the run started, and which end it's on
- **LAN Health Score** for the site, weighted by the clients behind each link; **Score History** hourly
  - A link that stops dropping or erroring recovers within a day: its finding keeps full weight for 12 hours after the last incident, falls to a tenth at 24, and its alert recovers once nothing is left
- Scores every fabric link (wired uplinks and mesh backhauls) and every wired access port
- **24h** / **48h** / **7d** / **30d**, arrows that shift the window, or a **Custom Range** of up to 30 days anywhere in the last 90; the link page keeps the window, and one that ended before now leaves out what is read live (optics, radio rate, link speed now, configuration checks)
- One incident per event, merged across every source that saw it, with **What Each Source Saw**
- Sources: UniFi port tables, SNMP, fabric probes, the AP Agent's kernel link log ([AP Telemetry](#ap-telemetry)), the gateway's switch chip ([On-Site Agent](#on-site-agent))
- **Findings**: Link Flapping, Link Speed Degraded, Link Errors (which end receives them), Broadcast Storm, Network Loop, Discards Under Load, Below Capability, Optics, PoE Power Cycling, Link Speed Keeps Dropping (Config Optimizer's WAN link check, on every wired fabric link)
- Mesh backhauls and Device Bridges: signal against its own normal (which starts over when an AP comes back at a lower signal after 6 or more hours with no readings, as a moved AP does), parent changes, MLO links lost, and a 5 GHz / 6 GHz signal split wider than band and channel width explain
- An AP radio's PHY rate falling below its normal: **Mesh Rate Drop** (the backhaul against its own normal on the same channel and width; after a drop, against its normal before the drop for up to 14 days), **MLO Link Rate Drop** (one MLO link low while the other holds), and **AP Rate Drop** (two or more of the AP's clients, each against what it gets at the same signal on the site's other APs, or the only one there to compare when it still runs at its normal rate on another AP; on a mesh or wired AP); one detector, so each says when it started, which clients are low, any upgrade, width, or channel change before it, when a backhaul drop ended and the rate now while it holds just short of normal, and stays listed as Resolved for 7 days after it clears
  - The same finding shows in Wi-Fi Optimizer, linked both ways; on a wired AP it shows in Wi-Fi Optimizer only
- Mesh backhaul quality UniFi Network does not show: transmit retries and drops in both directions (the child's side through [AP Telemetry](#ap-telemetry)), re-associations, probe loss and latency beyond the parent AP's, signal at both ends and on every MLO link graded for its band, each band's channel and width, and traffic against what the backhaul can carry
- Backhaul channel changes (DFS or auto channel) explain the drops they cause, and repeated ones are reported
- Configuration checks: STP root, versions, Edge ports, BPDU guard, blocked ports; native VLAN, trunk VLAN, Jumbo Frames, Flow Control; LACP; multicast
- Reboots (including one with no known cause), device upgrades and provisioning, Firmware Rollout waves, Change Control changes, and sleeping clients explain a relink instead of scoring it; a third reboot in a day with no known cause scores again, so a reboot loop still shows
- An end client that keeps restarting (same speed back, no errors) reads as restarts at a small cost and opens no alert; a mesh backhaul to a lone device or Device Bridge flaps as Info
- Link page: **Findings** on the link with the points each takes off its score, **Both Ends**, **Timeline**, and **Next Steps** for every link (a port swap test, an EEE test when Energy Efficient Ethernet is on, the last port change, and the [Firmware Rollout](#firmware-rollout) upgrade the trouble or a mesh rate drop started after, with a link to roll it back in **Deploy Known Firmware**); a drop UniFi Network's own count missed names Link Debounce when it is on
  - A link no speed test crossed in the window shows the newest test that did in 30 days, judged against its normal but not scored
  - A link no speed test crossed links the test that would: [LAN Speed Test](#lan-speed-test) to the device behind it, preselected, or a [Client Speed Test](#client-speed-test) from the right side
  - **Timeline** Error bursts show the reading their errors first showed in, the link's peak **Load** each way just before (so errors only at line rate read as such), and the speed test or WAN Speed Test that ran then, linked; context only, never an explanation
  - A mesh link charts each band's link speed and signal over the range, in the **Mesh Backhaul** card and under the **Timeline** chart when it has events: solid for what the parent sends, dashed for what the child sends; the chips filter both charts
  - Picking a column on the **Timeline** chart highlights its rows in the table, and picking a row highlights its column
- Exclusions (Site Admin): **Mute alerts** or **Exclude from score** for a port (a mesh link), its port profile, or either device at its ends
- Alerts: **Link Flapping**, **Link Speed Degraded**, **Link Errors**, **Broadcast Storm**, **Unusual Link Utilization**; **Link Problems After Upgrade** when a clean link starts dropping or erroring after Firmware Rollout upgrades a device on it
- Resolving a **Link Errors** or **Link Flapping** alert, or **Mark Repaired** on its finding (also on **Packet Loss**; LAN Health **Findings** and the link page), marks the link repaired: the **Timeline** shows it, and the finding reads Resolved after a clean day with the traffic it used to err in. Errors or drops after it reopen the alert
- Feeds Site Health's LAN factor and the Firmware Rollout health gate
- **LAN Health** tile on Live View

### Network Performance

- **Latency & Packet Loss** - RTT, loss, and WAN throughput charts with a stats table
  - Categories: Fabric, ISP, Transit, Internet, Custom; LAN or per-WAN scope
  - Ranges from 15 minutes to 30 days, custom ranges, synced hover, jump to Live View; drag to zoom, **Reset zoom** returns to the window before it
  - Hover a host's chip, a Latency Targets address, or an Upstream Path Discovery address for its card: copy, and **Trace**
  - Opened from Live View, ISP Health, or the Dashboard, a chip beside the title names where from, with the way back and **×** for your own filters; your own WAN or LAN scope or time preset ends it
- **Path Map** - every ISP, Transit, Internet, and Custom target's route on one map, merged where routes share hops
  - Each target's live state against its own baseline: normal, elevated, degraded, unreachable
  - Several WANs on one map, each in its own line style, showing where their routes split
  - Views: **All** (every route in full), **Transit** (the networks between you and each target), and **Local** (your ISP and where it hands off, with each place's round trip); each fits and names its part of the map and fades the rest, never hiding a target off its baseline. Remembered per user
  - Re-traced every minute while open; hourly in the background, and at once when a target degrades
  - Metered WANs trace once per view, skipping routes checked in the last 15 minutes
  - Route changes: grouped by network across the targets they moved, listed under the map with each target's round trip before and after; select one to draw its old routes
  - A hop placed better between two traces (a hostname, a set location) is not a route change
  - A router slow only on its own replies, with clean targets beyond it, is not counted as a problem
  - Problems list, worst first; a click solos the target in the charts below
  - Follows the charts' WAN, category, and time window
  - A card on every target, place, leg, and cluster (a sheet on a phone) lists the targets there; each opens in the charts or runs a traceroute in Network Tools
- **Investigate** - step through **Packet Loss Events** and **Loaded Loss Events**; the stepper rides in the chart header, so it stays in view as you scroll the charts
- **Upstream Path Discovery** - ICMP and UDP traceroutes that map OLT/CMTS, ISP edge, transit ASNs, and internet hosts
  - Sets the access technology, saves monitoring targets, and re-runs every 7 days
  - Waits for a quiet WAN (no outage, load, or loss above the access technology's idle level); a manual run on a busy WAN warns first, with **Run Anyway**
  - A target that stops answering is paused only after three automatic runs, and resumes when it answers
  - A transit target that leaves your path while its network stays on it is paused after three automatic runs, and the same router's interface on your path takes its place; it resumes when it is back on the path
  - Automatic runs never pause on one run's verdict: off the path and customer premises are counted over three runs too, on every WAN; they never pause a hand-added target, and only resume what they paused themselves
  - Detects hops that left the path and asks whether the ISP changed
  - When none of your ISP's routers answer, monitors the nearest of the ISP's own speed test hosts instead (Deutsche Telekom, EWE TEL, Orange France, T-Mobile Polska, T-Mobile Czech Republic, Intrepid Fiber, Spectrum, Verizon), by ICMP or TCP; a host the ISP retires is paused and replaced
  - Metered WANs get fewer targets and a slower cadence
  - Proposes ISP gateways (passthrough or router mode) and far-slower transit routers unchecked
  - Leaves out a transit router reached by a different route than your traffic takes, checked by ping and a direct traceroute
  - Marks a transit target **Far** when its round trip sits well above your other transit hops: the Transit RTT tiles, the WAN chart, ISP Health, and WAN outage alerts leave it out, and it keeps its own chart line and route
  - Keeps your choices: unchecked or paused targets stay that way on re-runs
  - The review opens with **Pending Changes**: what Save adds, pauses, and resumes, with each changed row highlighted; a scheduled run's review survives an app restart
  - A re-run and commit corrects earlier mistyped targets, keeping their history
- **Flaky Monitoring Targets** - targets losing more than their peers, with **Disable** and **Disable all**
- **Latency Targets** - add, rename, pause, remove, and restore targets; a UniFi device's target takes the device's UniFi Console name and follows a rename there
  - ICMP or TCP probes, per-WAN path, interval from 2 seconds to 5 minutes
  - A paused target shows who paused it and why: a person by name, or Network Optimizer with its reason
  - Pausing or resuming an Internet host that's also monitored on another WAN asks: **All WANs** or **This WAN only**
- **Multi-WAN Monitoring - Vantages** - give each WAN an [On-Site Agent](#on-site-agent) or a policy-routed source address
  - Edit, verify, and assign targets per vantage
  - A vantage whose agent is removed, or offline for 15 minutes, moves to the gateway's agent on that WAN's interface, and returns when the agent reconnects
  - A vantage on the gateway's agent follows its WAN to a new interface (another port, PPPoE, a VLAN) on its own

### Device Stats

- **Device Health** charts - temperature, CPU, memory, and fan speed for every device on one screen; Temperature and Fan show only with readings
  - Drag across a chart to zoom; **Reset zoom** returns to the window before it
  - Type tabs and a search (name, type, IP, model, or firmware) beside the time controls, as on the Dashboard **Device Status** card; the search alone on mobile
- **WAN Throughput** chart - total download and upload across every WAN, when the gateway is the only device selected
- **Radio Temperatures** chart - each Wi-Fi radio's temperature by band, when only access points or a gateway with built-in Wi-Fi are selected (AP Telemetry); a mark where a radio throttled its transmit to shed heat
- Custom OID and Health Check charts
- UniFi power appliances (UPS) shown as Smart Power
- **Temperature Alert Thresholds** for switches, gateways, and access points
- A device's name, or the link on its filter chip, opens its **Network Device Details** page

### Network Device Details

- Four tabs, in the address: **Health** (Live Processes, Device Health, Device Events), **Wi-Fi** (access points and gateways with Wi-Fi, and meshed bridges), **Ports**, and **Speed** (models with iperf3); at the bottom of the screen on a phone, and there too on a desktop once the page's own are scrolled past. A tile, an event, or a link opens the tab its target is on
- One page per UniFi device (`/monitoring/device/{mac}`), with a device switcher (each device's image, model, and IP; search by name, MAC, or IP; grouped gateways, switches, APs, each in IP order) that opens another device on the same window; switching sites opens the new site's gateway on that window and tab (Device Stats on a site with no UniFi gateway); opened from Device Stats, Port Statistics, the 2D and 3D maps (double-click), Dashboard **Device Status**, LAN Health link ends, Live Traffic, Site Health, health checks, and alerts
- Tiles with the last hour behind each reading, as on Live View, in the charts' order: Temp, CPU, Memory, Ingress and Egress (switches and gateways, a Wi-Fi gateway's own Wi-Fi included) or Download and Upload (APs, from the uplink as the maps read it; a mesh AP's are its backhaul's), RTT and Loss to the device, Clients (a gateway counts the whole site), Uptime (with the last restart's reason), and the uplink's LAN Health score over a day; hover a line to read it, click it to frame the charts on that moment
- **Live Processes** (Site Admin, Gateway SSH or Device SSH) - a card that streams while open: CPU history for the session, overall and per core (hover for a sample's time and reading), memory by part (used, buffers, shared, cache, free) with what is still available, counted as Device Stats counts it, and swap, where the CPU time goes (apps, kernel, network, interrupts) with the core carrying the most network load, each shaped WAN's rate against its Smart Queues (SQM) limit with drops and backlog (gateways; links to Adaptive SQM where it manages the WAN), load, and a sortable, filterable process table (top 10, more on request; a name or command copies from its card, and a name filters the table from it, and the table holds still while you point at one), the core count with its clock speed where the device reports one, every 2 s over SSH; not offered on models with no SSH (Flex, Ultra, and LR switches); closing the card ends the session; stops after two minutes with the tab in the background or the computer asleep, and says **Reconnecting** until samples return, one shared session per device, four per site
- **Device Health** charts for the device, with its reboot, health check, and alert marks, plus **Total Throughput**, **Latency**, and **Clients**; **All Device Stats** opens every device on the same window; tabs narrow the charts and their statistics to **Resources**, **Thermal**, **Network**, or **Custom** (custom OIDs and health checks), remembered per user in each browser
- **Wi-Fi Metrics** from the UniFi Console on the same window, one line per band: **Airtime**, **Interference**, **TX Retries**, and **Clients**, with **Radio Temperatures**; a band's chip on any of them filters them all. Linked both ways with Wi-Fi Optimizer - Metrics
- **Mesh Uplink** and **Mesh Link** rows - one for the device's mesh parent and one per device meshed to it: each band's signal, link speed both ways, and channel now, with the LAN Health score opening the link; under **Wi-Fi Metrics**, each link's speed and signal charts per band and direction, on the page's time range
- **Port Statistics** (gateways, switches, and APs), live with a timeline of its own to scrub and play back like Live View's, by mouse or keys, with each port's LAN Health link: a **Score** column, expandable rows with the link's status, drops, and findings, **View in LAN Health**, and the device at the other end with its page; search by port, interface, name, or client (name, IP, any part of a MAC), and tabs for **Trunk** / **Access** (switches), **WAN** / **VPN** / **LAN** (gateways, plus **Mesh** and the bands on a gateway with Wi-Fi), or **Uplink** / **LAN** (an AP's other ports) / **Mesh** / each Wi-Fi band (APs; a mesh uplink shows under both **Uplink** and **Mesh**, with its LAN Health link), remembered per user in each browser
- **Device Events** - reboots, health checks, and alerts in the window, filterable by kind, with the Device Health time selector in lock step; each opens what it names (the link in LAN Health, the Latency Target in Network Performance, the firmware rollout) or its chart at that time
- **Run LAN Speed Test** beside the device's name (Operator, Gateway SSH or Device SSH) - runs on the server while you use other pages, with its phase and progress under the name and a notice that opens the result
  - **Speed Tests** card with the latest result and the last 40, ten a page, each opening to its path analysis; **View All** opens LAN Speed Test's history filtered to the device, where a device's name opens this page; not offered on models without iperf3
- The Restart button and the CyberSecure upgrade notice from **Device Status**
- UniFi device names open it, with the device's icon, across Wi-Fi Optimizer, Client Performance, Security Audit, Config Optimizer, LAN Speed Test, and Settings

### SFP Stats

- Every SFP module: RX/TX power, temperature, voltage, and bias current
- Mark a module as PON, Active Ethernet, or regular SFP; monitor or unmonitor it (SFP alerts come only from monitored modules)
- **SFP Diagnostics** charts, including PON errors, host link errors, and GEM frames
- **Connection Check** for every monitored ONT, from the fiber up: Light, Transmit, Registered, Management, Service, Line Errors, Host Link, and Traffic, each read from the best data the device reports
- PON views (**All**, **Optical**, **Link**, **Traffic**, **Provider**) for odi-oss sticks, and for a Network Optimizer Custom PON endpoint that serves the fields: **Path Loss** against the ODN class the OLT announces, **Laser Bias Current**, **Link Downtime**, **ONT CPU Load**, **PON Downstream Load** for the whole PON and this ONT, **PON Load by Hour**, **Upstream Grants**, and **Provider Activity**
- The host device's reboots, health check actions, and alerts marked on the charts while one device's modules are shown
- PON details: PLOAM state, ONU ID, FEC, ONT uptime; GPON vs XGS-PON detection
- **SFP Anomalies** investigation and **SFP Alert Thresholds**
- Option to ignore single-poll DDM spikes on SFP ONTs
- **Attach to SFP Module** - a Realtek ONT stick or Network Optimizer Custom ONT joins its module as one card
  - **SFP Temp** and **ONT Temp** both shown; choose which one the PON temperature alert checks
  - **Refresh** on the Dashboard reads the module and polls its attached ONT at once

### Cable Modem Stats

- **Cable Modem Signal History** - downstream power and SNR, upstream power, FEC errors per channel
- **Channel Spectrum** - downstream and upstream channels by frequency, colored by SNR (downstream) and SC-QAM power (upstream), with OFDMA in its own color
- Modem details (DOCSIS state, locked channels, firmware, uptime, last reinit) and event log
- **Cable Modem Alert Thresholds** - the downstream power alert range

### ONT Stats

- **ONT Signal History** - RX/TX power, temperature, PON errors, host link errors, GEM frames
- **Connection Check** as on SFP Stats, for every ONT that reports a PON state
- The same PON views as SFP Stats for a standalone odi-oss ONT
- PON status and type; **ONT Alert Thresholds**
- **PON Status** table: **Registered**, **OLT** (vendor decoded, with model where reported), **OLT Version**, **Firmware**, and ONT uptime

### Cellular Stats

- **Cellular Signal History** - RSRP, RSRQ, SNR, and signal quality per band and per modem
- Carrier, band, bandwidth, cell ID, roaming, module, and firmware
- LTE and NR5G tracked separately in NSA dual-connectivity mode
- A UniFi cellular modem on a gateway WAN port (192.0.0.1): polled through an [On-Site Agent](#on-site-agent) on the gateway, or from the server through a Monitoring Interface

### Starlink Stats

- Obstruction sky map from the dish's own SNR grid
- **Starlink Terminal History** - power draw, ping drop rate, sky obstruction, outage seconds, GPS satellites, alignment offset
- Active dish alerts; several dishes per site
- Polled from the dish's local gRPC API, with no Starlink account

### Data Usage

- Per-WAN data caps with a warning level, opened in [Alerts & Schedule - Data Usage](#alerts--schedule)

### Setup

- SNMP auto-detection from the console, with v2c and v3 guidance
- Adopts a changed SNMP community string from UniFi when devices stop answering
- **Set up InfluxDB** wizard - detects InfluxDB, provisions buckets and a least-privilege token
  - 90 days of detail and 365 days of long-term trends
- **Enable Monitoring** / **Disable Monitoring**; InfluxDB test and token update
- **Custom OID Polling** - poll any OID per device or interface, as integer, float, or string
- **Custom Health Checks** - run a command on a device over SSH and act on the result (Device SSH)
  - Parse a number, a regex group, a line count, or the exit code against a threshold
  - Or watch a device disconnected in UniFi Network for a set number of minutes, held during firmware rollouts, planned restarts, and upgrades UniFi Network runs
  - Alert, restart a service, kill a process, reboot the device, or bounce the link on its upstream switch or gateway port, with cooldown and daily cap
  - **Bounce the upstream port's link** (a link down/up, not a PoE power-cycle): detects the switch or gateway and port the device uplinks to, disables it through UniFi Network until the link drops, then restores the port's settings exactly as they were; on a Disconnected check, bounces once more if the device is still disconnected 2 minutes later; held when something else now uses the port, and, on a check that runs a command, when the bounce would cut the UniFi Console or Network Optimizer off from the switch
  - Templates, including "UniFi Network JVM GC Thrash"
- **Monitoring Interfaces** - reboot-safe gateway route to a modem or ONT behind the WAN (Gateway SSH)
  - Management VLAN, alias IP for duplicate-IP WANs, watchdog, SNAT
  - A UniFi cellular modem on a gateway WAN port (192.0.0.1) links here from Cellular setup, with its WAN and a gateway-local IP on the modem's link filled in

## Network Tools

- **Run a Probe** - ping, traceroute, or forward and reverse DNS lookup
  - From the server, an [On-Site Agent](#on-site-agent), a WAN vantage, or any UniFi device (Device SSH)
  - ICMP, TCP, or UDP (traceroute only); choose the gateway's WAN interface
  - Traceroute hops show their location (flag, city, country): the city a transit router's hostname names, checked against its round trip, else GeoLite2 City
  - Hover a hop's hostname for what it names: its interface type (link bundle, 10G, 100G, 1G, or Ethernet port) and the part that set its location (`sn6` San Antonio)
  - Route Map: the traced path drawn on a map, city to city, with each point marked by what placed it (hostname, nearby hop, learned, or GeoLite2), and a dotted leg where hops in between did not answer
  - Set location: an Admin can set the city of any public hop from a trace table (Network Tools or ISP Health), install-wide, and the hops around it place against it
  - Learned locations: a transit or peering router one trace placed by its hostname or a nearby hop keeps that city on later traces that only have GeoLite2 for it, install-wide (an address two sites place in different cities stays with each site); used only where it fits that trace's round trips, with the tooltip saying why when it does not; never anycast, the destination's own network, or a city borrowed from the nearest hop GeoLite2 places, which stands in for where the trace started
  - DNS lookups use the vantage's own resolver, which shows DNS segregation per network
  - **Other Sites** targets: each of your other sites' latest WAN address, for inter-site traces
- **Inspect a Gateway Interface** - **Addresses and DHCP Lease**, **SFP Module**, and **Neighbors** (Gateway SSH)
- **Gateway Diagnostics** - **Run Diagnostics** parses the kernel log into categories (Gateway SSH)
- **Console Support File** - **Generate & Download**, optionally with all applications

## Client Performance

- Detects your own device, or pick any client from the client selector
- **All Clients** - every client in one table, linked under the client selector, on the LAN maps, and beside the Live Traffic title, and shown under **Select Your Device**
  - Teleport, Tailscale, and VPN server clients (WireGuard, OpenVPN, L2TP) included, each with its icon and type; WireGuard clients that are not connected too
  - Icon, device type (from UniFi's fingerprint, name, and MAC vendor), IP, AP or switch port, SSID, network, signal, link speed, and live **WAN** and **Total** rates, refreshed every 2 seconds
  - Tailscale, Teleport, and VPN clients show their rates (with a Gateway agent), and come **Via** the Gateway or the exit node they use
  - Search by name, type, IP, MAC, vendor, network, SSID, AP, or switch; filter by Wi-Fi or Wired, online or offline; sort by any column, remembered per browser and site
  - **Type**, **Network Device**, **Network**, and **Band** (2.4, 5, or 6 GHz) filters, folded behind a filter icon on a phone: include or exclude any number of values; click a type, AP or switch, network, or band in the table to filter by it; hide a type, AP or switch, or network from the table; a filter icon on the **Type**, **Via**, **Network**, and **Name** columns opens its editor
  - Offline clients stay listed for a time range you set with a slider, 1 hour to all time (30 days by default); a row opens the client (not for Teleport and VPN server clients)
  - Save the search and filters to presets **1** to **5** (**1** to **3** on a phone) and load one with a click, or clear it with another, remembered per user and site
  - A network device under **Via** filters on click, and its hover card opens **Device Details**
  - **Default View** - open Client Performance to **This device** or **All Clients**, per browser for every site, in Settings - Application - **UI / Display Settings** or on the account page
- Opens a client from the maps, LAN Health, Port Statistics, and speed test results, even offline or after its IP moved on
- **Network Path** pings the client every 5 seconds while you watch, from the site's probe vantage, and records it for later diagnosis
  - A **No reply** from a phone or tablet says why: an iPhone or iPad answers only while unlocked
- The client's UniFi Network icon (custom icons included) beside its name; its tooltip shows the Device Identification: device, type, vendor, OS, and confidence
- Live signal gauge, AP TX and RX rates, and live download and upload
- Wired clients: switch port, link speed, live throughput, and port errors and drops (SNMP)
- VPN clients (Tailscale, Teleport, One-Click and remote-user VPN, site-to-site) get a simplified view with speed tests and path traces
  - A Tailscale client shows its tailnet name, OS, and owner (or tags), and whether it connects directly or through a DERP relay ([Tailscale](#settings))
  - The client selector lists the site's Tailscale devices, exit nodes left out; **Open in Live Traffic** shows a device's flows
  - A LAN client that is the tailnet's exit node or subnet router is labeled as one
- Jump to the client on the Live View; its own Speed Map and Signal Map are built in
- Rename a client and set or clear its **Fixed IP** in place; a lock in the field shows whether one is set
- MLO links, AP Lock, channel, and width
- **Roam** - **Change Band** or **Change AP** to move a client during a walk test ([AP Telemetry](#ap-telemetry))
  - On a gateway with built-in Wi-Fi: **Change AP** only, for 5 GHz non-MLO clients
- **Start Logging** - log a remote client's signal at poll rate without GPS
- GPS walk test - signal heatmap from your phone while the page is open (HTTPS)
- **Speed** - live throughput, **Run Speed Test** / **Quick Test**, **WAN Test** when a WAN speed test server is configured, speed and latency history (a point opens its result), result map, and **Test Results** with the client's LAN and WAN tests
  - **Throughput** history from 1h to 30d: average, peak (up to 24h), WAN share, and speed test marks (InfluxDB), also while the client is offline
  - Under **Live Throughput**: the client's flows through the gateway, their rate, and busiest apps ([On-Site Agent](#on-site-agent))
- **Signal** - noise, SNR, TX power, radio peers, read-only **Signal Map**, signal history (gaps while offline) and log with TX retries
- **Connection** - **Network Path** with bottleneck, **Connection History** timeline (a lane per AP, stretches colored by band with their average PHY rates, offline gaps, disconnect and roam counts, visits from before the UniFi Console's events), connection events with their SSID, and trace changes. A wired client's history and events show its link speed and every change of it
- **Data / Apps** - WAN vs LAN + WAN totals, usage chart, and per-application breakdown
  - Rolled up hourly per client and per port, with a 30-day backfill on first run
  - **Live Traffic** - the client's flows right now, ranked by rate, sortable, filterable, with per-flow detail and the destination's hover card, **Trace** included ([On-Site Agent](#on-site-agent))
  - Without a gateway agent: the client's flow history from UniFi Network, Allowed or Blocked
  - **Applications** - **Right now**: the client's live apps and rates, click to filter (On-Site Agent)
  - **Live DNS** - the client's lookups, blocked answers, and DNS bypass (On-Site Agent)

## Config Optimizer

- **AP Lock Detection** - mobile clients locked to one AP
- **Trunk VLAN Consistency** - trunk links where one side is missing VLANs
- **Port Profile Suggestions** - **Create Profile**, **Apply Profile**, **Extend Profile**
  - 802.1X check for trunk and AP profiles
- **Performance Suggestions**
  - Hardware acceleration, jumbo frames, and flow control settings
  - Known firmware issues on your gateway's version, such as an SQM performance regression
  - Upgrades UniFi leaves to you, such as a newer CyberSecure (Suricata) IDS/IPS engine (shown on the Dashboard)
  - Smart Queues not shaping a WAN, including a limit far above the configured rate
  - Fast Roaming (802.11r) blocked between APs on opposite sides of the gateway's built-in switch
- **WAN Link Speed Keeps Dropping** - a WAN port that keeps renegotiating below its usual speed; a short drop that a gateway or SFP reboot explains is not counted
- **Cellular Data Savings** - streaming, cloud sync, and game downloads not rate-limited on a cellular WAN

## Performance Tweaks

Gateway tweaks for UCG-Fiber, UXG-Fiber, UCG-Max, UXG-Max, and UX7 (Gateway SSH).

- **Fan Control Tuning** - lower fan-temperature setpoints; on the UX7 (UniFi OS 5.2.17 to 6.2.7), also keeps the fan on, which stock turns off below 85 C CPU. The only tweak for the UX7, and it works on a UX7 used as an Access Point too (Device SSH)
- **MongoDB on SSD** and **PostgreSQL on SSD** - move the database to NVMe (UCG-Fiber, UCG-Max); PostgreSQL on SSD copies the data back to eMMC at each clean shutdown, so a firmware upgrade starts from current data
- **Logging Offload** - journald to RAM, fewer eMMC writes (UCG and UXG models)
- **SFP+ 2.5 Gig SGMII+ Patch** for port 6, port 7, or both (Fiber models) - 2.5 Gig links for GPON ONT sticks and MoCA adapters; live Update to the v5 module; module version, hold mode, and PPPoE WAN in the health checks
- Deploy, update, redeploy, remove, or mark as manually deployed; health checks per tweak
- Mutes standard alerts while a deploy step restarts UniFi Network
- **Install UDM Boot**; firmware upgrade impact notes; GPON stick compatibility guide

## Change Control

- UniFi Network keeps whole-console backups (.unf) that restore all at once; Change Control adds per-change history, diffs, and object-level roll back
- **Overview** - what needs attention across every site: regressions, changes no admin made, drift, plans in progress; **Needs Attention** leaves out a site hidden on the Dashboard until it raises something new
  - Sites ranked worst first by Site Health
- **Site Health** - one hourly score per site: the share of user-time the network served well
  - Internet (outages, loss, latency, bufferbloat on the primary WAN), device availability, Wi-Fi satisfaction, and LAN errors and loss
  - Separates ISP impairment from local causes (gateway reboot, gateway offline, gateway CPU, LAN loss at the same time)
  - Loss is scored in 5-minute windows, so a short burst costs its share of the hour, and loss while the WAN is busy is judged against the access technology's loaded-loss band
  - Latency costs points only past an allowance over the WAN's normal, sized to its access technology
  - Names the top issue in words, with the points it cost and a trend arrow; when the current hour falls well below the day, names what is costing points now
  - Backfills 90 days from history at first start
- **Changes** - multi-site timeline of every config change, firmware step, and Network app upgrade, with who made it
  - Source: the admin from UniFi's audit log, Network Optimizer's own writes, or "No admin recorded"
  - Zone and switch port updates UniFi makes on its own after a network change are credited to that change
  - Site Health lane, and stat lanes on the same time axis (InfluxDB): primary WAN latency and loss, WAN throughput, gateway CPU, Wi-Fi clients by band, and Wi-Fi PHY rate per band
  - Each change shows the fields that moved, Site Health and the Security Audit before and after, and incidents that followed
  - A new or fixed issue opens the Security Audit that shows it, as do **View Audit** in **Needs Attention** and the score on an applied plan
  - Alert when Site Health falls after a change
  - **Roll Back** one change
- Review Plan, and on desktop Snapshots, Edit, Migrate / Restore, and Changes with one site chosen, show whether the site's gateway is provisioning or ready
- **Snapshots** - the full UniFi Network config, stored encrypted outside the console
  - Taken on every change, daily, before every apply, Firmware Rollout, and Network app upgrade
  - **Compare** any two snapshots or one against live; **Download YAML**; **Pin**; **Roll Back** to a snapshot
  - Floating Compare on desktop while two are selected
  - The issue count opens the Security Audit closest to the snapshot that ran on the same config
  - Baseline and **Drift from Baseline**, with **Return to Baseline** and **Accept as Baseline**
  - **Templates** - save collections from one site, apply them to others, or use one as the Baseline
    - Pare a template down to the fields to set; networks, zones, and groups it references match at each site by name, VLAN ID, or key
    - A WLAN's PPSKs from a template join each site's own, or replace them (**Replace each site's PPSKs**)
  - **UniFi Console Backups** - keeps copies of UniFi's own .unf autobackups for download (Site Admin)
- **Edit** - edit the config as YAML with live checks, then **Review Plan**; upload or download YAML files, for the whole site or a single collection
  - Remove an object with one click; references to it in lists are removed in the same plan
  - Remove a client to forget it in UniFi Network, each one an item to acknowledge; Roll Back and Return to Baseline also forget a client the snapshot lacks, Restore never does
  - Copy a client's custom icon (AI-generated or uploaded) to another client by copying its `ai_icon` block, which UniFi Network has no way to do; remove the block to clear it
  - **+ Add** a WLAN, network, port profile, firewall policy, zone, group, or Local DNS record from UniFi's own defaults
  - Search field names and values across every collection (common names find UniFi's: VLAN finds networks, SSID finds WLANs), with each collection's match count and Previous / Next through the matches
  - Edit a saved template the same way
- **Review Plan** - every write before it runs, with Security Audit impact, lockout checks, and acknowledgements
  - Flags a firewall change that cuts a network off its DNS server or the internet, or devices off the UniFi Console
  - Flags a WAN change that can take the site offline (VLAN, connection type, PPPoE, zone, Passthrough VLANs), and refuses a WAN outside the External zone
  - Leaves objects a Site Manager Fabric manages to Site Manager: locked ones are never edited, and none is deleted only to reappear at the next sync
  - Approvals, scheduled applies, commit-confirmed watch with automatic revert, and a before/after report
  - On agent sites the [On-Site Agent](#on-site-agent) holds the revert if the tunnel drops (On-Site Agent)
- **Migrate**
  - **Restore a Snapshot** onto this site, another site, or a blank UniFi Console
    - Legacy firewall rules restored onto a zone-based console become zone policies, checked by the Security Audit
  - **Replace Device** - move a switch, AP, or gateway's config to new hardware, same model or not
    - Port mapping by role (uplink, LAG, PoE, SFP), radio clamping by band, and a re-cabling sheet PDF
    - Older firmware on the new device links to Firmware Rollout to align it first
  - **Adopt Pending Devices** whose MAC is in a snapshot
  - **Set Up Zones** - group networks into firewall zones by trust or purpose, checked by the Security Audit
    - Carries your firewall policies, DNS blocks, and DNS and console access into the new zones
    - Splits a policy whose networks or clients land in different zones, and deletes blocks the new zones' defaults already cover
    - Warns when a network you move becomes reachable through rules already on its new zone
    - Deletes a zone the move leaves empty and moves its rules with its networks, or keeps it for later
    - Rename a zone on the board, and the plan writes the new name
    - **Translate Legacy Rules** after UniFi moves a site to zones, from its last legacy snapshot
  - **Re-address Networks** - move networks to new subnets by pattern or per network, with every address in them: reservations, DNS records, port forwards, firewall groups and policies, routes, device static IPs, and Network Optimizer's own settings
    - Addresses on a WAN's carrier side or a VPN's far side stay as they are
    - The dry run lists every connected client with no DHCP lease from the gateway (Gateway SSH), reserved or not, and offline clients likely set on the device
    - Warns when Network Optimizer's host, a management network, or the console moves
    - Devices find the Console at its new address: the Plan moves a UniFi OS Server's Inform Host override with it, and a Device still offline after the move gets set-inform over SSH (Device SSH)
    - **Lower Lease Times** a lease ahead so clients move within minutes (the move puts them back), and **Reconnect Clients** after it: wireless clients rejoin, PoE-powered wired clients optionally power-cycle
- **Fabrics** badge on objects a Site Manager Fabric's Orchestration Engine manages, in Changes, Drift, Review Plan, and Edit
- Records Port Automations (Network 11.1) in snapshots and Changes; listed, not written
- Alerts for security regressions, changes no admin made, management-path changes, drift, and UniFi Console admin and update settings
- **Settings** - retention, change detection, commit-confirmed window, approvals, **Default schedule time** for applies

## Firmware Rollout

- Upgrade a whole site in waves, timed to the quietest window in your own traffic history
- One canary per model first; the rest wait for its health to match pre-upgrade
  - The canary is always online when the plan is made (an Isolated or erroring device counts as offline); if it is offline at its turn, an online peer of its model takes over
  - Devices offline when the plan is made run last, still before the gateway, and are skipped if still offline at their turn
- Leaf devices first, gateway last; access points that hear each other never upgrade together
- Release channel per console, device type, or model: **Official (GA)**, **Release Candidate**, **Early Access**
- Exclude devices, models, or device types
- Update the UniFi Network application and UniFi OS as part of the rollout
- Covers UniFi cellular modems; downgrades only when you pick an older build or roll back, and never for UniFi OS or UniFi Network
- Console backup before the rollout; turns off UniFi auto-update schedules that would collide
- Pins a [Change Control](#change-control) snapshot first; pauses for review when the Network app update leaves a security regression or a change no admin made
- After a firmware roll back, **Compare Config Snapshot** against the snapshot taken before the rollout
- **Start now**, **Schedule once**, or **Autopilot** on every new firmware, with a heads-up
- Pace (Conservative, Balanced, Fast), approval at every wave, minimum release age
  - An Autopilot site changes its Pace on the **Autopilot Configuration** card
  - Conservative upgrades mesh APs one at a time; Balanced packs them up to 6 a wave, never two under one parent; Fast upgrades each level of the site together, gives up the coverage rules, and starts the next level 2 minutes after a device is back (canaries and the gateway still get their full check)
- Live map and step table; pause, resume, abort, postpone, deploy now, re-plan
- **Clear to Deploy?** before a scheduled start: who is using the WAN right now, to decide whether to deploy now
- Health gate postpones a scheduled start while critical alerts opened since it was booked are open
  - A **Firmware Rollout Postponed** banner on the page says why and when it retries, with a link to the Active Alerts or LAN Health it waited on; the Dashboard Sites panel chip reads **Rollout postponed**, with the reason on hover
- Postponing or rescheduling updates the open **Firmware Rollout Scheduled** alert with the new start
- A dark console or dropped agent pauses the rollout instead of failing it
- Canaries are online devices; a device offline at its turn is skipped, not failed
- Tries SSH when a device ignores the upgrade command
- Optional mute of offline, restart, and WAN outage alerts for each device as it flashes, including the WAN a cellular modem carries while it upgrades and re-attaches
- Re-scans mesh backhaul once both halves of a mesh pair are upgraded
- Firmware any site's console offers is pooled for every site
  - UniFi Network builds only for consoles of the same platform, with a known download
- Post-upgrade check for loss, CPU, and memory regression; per-device **Roll back**
  - A device that upgrades but fails the check shows **Flagged**, not **Failed**; its model still stops
- **Deploy Firmware by URL** and **Deploy Known Firmware**
- **History** of every rollout, paged, and **Rollout Report** with before-and-after CPU and memory; **Export PDF**

## Wi-Fi Optimizer

### Overview

- **Wi-Fi Health Score** from signal, channel health, satisfaction, airtime, roaming, and capacity
  - Channel health scores each radio against the quietest channel it could use, so a band busy on every channel costs nothing
- **Wi-Fi Health**, **Access Points**, **Wireless Clients**, and **Weak Signal** cards open their Overview card, Client Stats, or its weak-signal clients
- **Client Band Distribution**, **Channel Optimization** summary, and per-AP radio cards
- Mesh uplink details and **Re-pair Uplink**; each mesh uplink and child opens its link page in [LAN Health](#lan-health), as the **Mesh** badges on Channels do
  - Brings back an MLO uplink link that dropped while the other link stayed up
- **Speed Map** or **Signal Map** below the cards, switched in place
- **Health Issues** with recommendations; **Acknowledge** hides an issue but keeps it in the score
  - Each affected AP, radio, or client links straight to it
  - Each affected AP, radio, or client links to where it is shown: its clients on that band, its channel, its metrics, or the client itself
- Health Issue checks:
  - Signal and coverage: weak signal, weak signal population, coverage gaps, sticky clients ([AP Telemetry](#ap-telemetry))
  - Channels: co-channel interference, high power overlap, non-standard 2.4 GHz channel, wide channel with weak clients or unused width
  - Utilization: a busy radio over the last hour (other networks vs its own clients, with one action for the cause: a quieter channel, or **Lock to AP** in UniFi Network), raised noise floor ([AP Telemetry](#ap-telemetry)), high TX retry rates over the last hour with the client behind most of them ([AP Telemetry](#ap-telemetry))
  - Load: high AP load, load imbalance, high 2.4 GHz concentration
  - Clients: legacy client airtime, IoT SSID separation, DHCP issues, high latency despite good signal ([AP Telemetry](#ap-telemetry))
  - Settings: band steering, Roaming Assistant, minimum RSSI, minimum data rates, TX power levels, MLO, 6 GHz disabled
  - Roaming failures between an AP pair, naming the client when one client made them all
  - Mesh backhaul and radio findings from [LAN Health](#lan-health), word for word with **View in LAN Health**: Mesh Rate Drop, MLO Link Rate Drop, AP Rate Drop, Weak Mesh Signal, Mesh Signal Drop, MLO Signal Mismatch, Mesh Retries, Mesh Backhaul Saturated, Backhaul Channel Changes, MLO Member Lost, and Mesh Depth
- Deliberately set channels and TX power are noted instead of flagged

### Metrics, RF Environment, and Environment

- **Metrics** - airtime, interference, and TX retry charts per AP and band
- **RF Environment** - neighboring networks, channel density heatmap, cleanest channels, DFS status
  - **Run quick scan** spectrum scan from Channels, offered only on APs that support it; per-AP neighbor scans every 30 seconds ([AP Telemetry](#ap-telemetry))
  - **Site Access Points** - your own APs' BSSIDs as their sibling APs hear them, kept out of the neighbor counts
  - Hidden neighbors named where the BSSID tells: a Wi-Fi Direct network named after the connected Client it comes from, plus Xbox Wi-Fi Direct and Wi-Fi Aware (NAN) clusters
- **Environment** - performance by time of day and weekly interference heatmap

### Channels (Channel Recommendation)

- Current channel map, radios table, and channel issues per band
- **Recommend Best Channels** - a physical RF model of the site, solved for the plan with the least real interference
  - Propagation from floor plan, walls, and antenna patterns, each AP's real transmit power, and contention at the CCA threshold
  - How loud each AP is at its neighbors, as their scans heard it (remembered for a week), wherever that is louder than the floor-plan model
  - Measured airtime, noise floor (the site's own APs told apart from outside interference), triangulated neighbors, and months of per-channel outcome history beyond the console's retention
  - Notices when the site itself has moved (gear staged in one place and installed in another) and leaves out the neighbors and channel history from before
  - Searches the whole site, then checks each AP: every move clears an improvement bar and never lands on a measurably worse channel
  - Respects mesh and MLO backhaul, DFS preference (include, avoid, prefer), regulatory limits, and **Pin Channel**
  - Width recommendations from actual client usage ([AP Telemetry](#ap-telemetry))
  - A radio that just moved soaks on its channel unless interference is high or a loud neighbor turns up there after the move
- **Apply Recommended Channels** - writes the plan to UniFi Network in waves, server-side, and confirms each radio once it is on its new channel
- Interference measured before and after a move ([AP Telemetry](#ap-telemetry))

### Clients and Coverage

- **Client Stats** - searchable client table, signal and TX retry history (gaps while offline), connection events
  - Each client's UniFi Network icon in the table and its details
  - Each client's SSID, as a sortable column (desktop) and in its details
  - Each client's UniFi satisfaction score, as a sortable column (desktop) and in its details
    - Why a score is below 100: UniFi's reasons (DNS Timeout, High Wi-Fi Retries, and ten more) on hover in the table and beside the score in its details; with AP Telemetry, each reason with its own score
- **Roaming** - roaming topology, AP pair success rates, 802.11r usage, roaming clients
- **Power & Coverage** - signal distribution (click a bar to list its clients in Client Stats), EIRP per AP, coverage quality, overlap
- **Load Balance** - clients per AP and imbalance
- **Connectivity** - success rate per connection stage and per AP
- **Band Steering** - steering opportunities and clients by Wi-Fi generation
- **Airtime** - utilization, airtime by Wi-Fi generation, airtime hogs, TX retries

### Speed Map and Signal Map

- Both open with no UniFi Console connected; the **Signal Map** still draws buildings and floors, places planned APs, and models their signal
- **Speed Map** - speed test results on a map, with AP placement and GPS-accuracy filter
- **Signal Map** - RF propagation heatmap on your own floor plan
  - Buildings and floors; floor plan underlays from PNG, JPEG, HEIC, or PDF
    - Underlay **Position** handles on the visible (cropped) corners and edges: a corner scales proportionally with the opposite corner pinned (Shift stretches freely, Alt scales from the center), an edge stretches one side, Escape cancels a drag
    - Outline fit: an uploaded plan's own walls (found in the image, so margins, title blocks, and legends do not count) land on the floor's drawn outline, rotation and orientation included, scored by how much of the drawn outline lands on the plan's walls, so a patio or deck drawn beside the house does not stop the fit; only the outline counts, so a plan can be lined up before the rest is drawn, and a garage door on it is not scored (plans draw one as a gap); **Fit to Building** refits a placed underlay; a plan with no clear outline, or one whose score is too low, falls back to fitting the whole image on upload and leaves a placed underlay where it is
    - **Position** snaps the plan's outline to the drawn walls while moving or resizing (Ctrl or Cmd held places it freely)
    - **Mirror** flips an underlay left to right for a plan printed or drawn reversed; the outline fit tries the mirrored plan too and picks it only when it fits clearly better
    - Map toolbox with an underlay selected: **Position Underlay**, then Done (or Escape) steps out one level at a time: **Done Positioning**, **Done with Underlay**, **Done Editing**; a click off the underlay deselects it, and Delete asks to delete it
  - Fit frames every placed AP and building, and planned APs while they show; showing Planned APs refits a map you have not moved
  - Heatmap adjusted by real client signal measurements
  - Walls and doors from a material list (drywall to metal), drawn with snapping
    - Map toolbox: Pan, Select, Draw Layout, Undo, and AP and planned AP placement, with a Done button at the bottom that finishes one step at a time (Finish Shape, Done Drawing, Done, Done Editing)
    - Draw Layout starts on the building's outline material (any material, so a metal shed counts) until the floor's outline is closed, then on the last interior material used in that building; new floors take the building's outline material
    - The Select tool (or Shift+drag) draws a box to select several wall segments, and Shift+click adds one; click or right-click a selected segment to change their material, style, or colors, or delete them together
    - Select works during Draw Layout, Draw Stairs, and Draw Cabinets: drawing pauses, and Done Selecting or Esc goes back to it
    - A wall point placed within 15 cm of another wall's open end, or of its own shape's first point, lands on it exactly at any zoom, so walls join and outlines close (Shift places it freely)
    - Leaving the page while a wall is half drawn asks first
    - Deleting a segment from a closed outline keeps it one wall; redrawing the gap joins it back up and closes the outline, with the new piece facing the right way
    - Selecting segments that run in one straight line in one material offers **Merge**, which makes them one segment
    - Selecting two segments on one line with a gap between them offers **Join**, which closes the gap: alike pieces merge into one segment, unlike ones keep their own with a fill between; two segments at a corner whose ends stop short (within 0.5 m) meet at the corner, closing an outline left open
    - A wall's height as a percent from the floor or from the ceiling; partial walls attenuate the heatmap only where a signal passes through them; a floor without a stored height has a standard 8 ft ceiling, floors stack one 9 ft storey apart, and the 3D map draws heights to true scale, as the heatmap models them
    - The heatmap traces each signal at its true height: from the AP's mounting height down to the client on its own floor (the antenna pattern below a ceiling AP), through a door or window only inside its frame and through the wall around it above and below, over a gate in a railing, with the ground outdoors following a crawl space's sloping grade (earth below the grade blocks), and through a floor slab only inside the floor's outline (an AP placed a floor above a one-storey building is mounted high on it, with no slab); Wi-Fi Optimizer's interference model shares it
    - Guardrail (Wood), Guardrail (Metal), and Guardrail (Glass) materials, and Exterior (Shed)
    - Open to below: a guardrail across a floor leaves the side no door leads into open to the floor below (a loft or a balcony over a great room), tinted on the map; the 3D map draws no floor or ceiling there and the heatmap passes through it; a guardrail's Open to Below (Auto, Side A, Side B, Neither) picks the side
    - A color per side of a wall, from paint and stain presets or any color, or Unfinished
    - Draw Stairs: straight, L-shaped, or switchback stairs, up or down (down by default on a top floor over a basement), drawn live under the cursor and shown on the floors they join, with handrails or without (a stair enclosed by walls); the heatmap passes through their opening
    - A door or window's Width, resized about its middle, and **Center** on its wall; a wood door's Style, or Auto (louvered onto a closet, Shed with Glass in a shed over 15 m2, Shed in a smaller one), for one door, a shape, or a selection
    - A change made from a wall's popup keeps the walls selected
    - Draw Cabinets: two clicks along the wall and one for the depth (snaps to upper and base depths), or out from the wall and then along it; a run stops at the wall or same-height cabinet it meets, a run drawn over another takes the other height and lines up with its ends, an island squares to the nearest wall (Shift draws free), and a new run takes the last style, countertop, and color; Width, Depth, Kind, Style, Countertop, Color, and Turn Front per run (Width fills the nearer gap first and keeps an end against a wall or cabinet in place; Depth keeps the back on the wall); the heatmap counts a cabinet only at its height
  - Import buildings from UniFi InnerSpace: LiDAR scans, plans drawn in InnerSpace, and Design Center projects brought into InnerSpace
    - Walls with their materials, doors and windows (including the windows a scan measures, with sill and head heights), floor images, floor heights, and APs with their height, facing, and tilt (adopted APs by MAC, the rest as planned APs)
    - Custom materials named as railings import as guardrails; a custom material's height band becomes the wall's height (Fill Above & Below keeps it full height)
    - Cabinets a scan finds (and its sinks and dishwashers) import as cabinet runs: Base, Upper, or Tall by their height
    - Laid down as a template: drag and rotate on the map, or snap onto an existing building's outline as a new or replaced floor
    - Floors aligned in InnerSpace import as one building; each floor can be added as a new floor, mapped over an existing floor, or left out, and APs can be left out
    - Separate outlines on one floor import as separate buildings, or together with Import as one building
    - Re-import updates the same floors in place, and says first when a floor was edited since
    - Needs the username and password UniFi Console Connection, with Full Admin access to InnerSpace
  - Place real APs with mount and facing; add planned APs from the model catalog
    - **Height** above the floor in the AP's popup, for real and planned APs: Auto follows the mount type until you set one; up to 60 ft for an AP outside every building
    - **Tilt** for a wall or pole mounted AP, up or down; it turns the antenna pattern on the heatmap and in Wi-Fi Optimizer, and leans the AP on the 3D map
  - Open air between buildings loses signal more slowly than rooms do, a signal passes over a building it clears, and one that comes down through a roof loses what the roof takes
    - Right-click an AP, or use its popup, to move it or remove it; Delete removes the AP whose popup is open
  - Simulate TX power, antenna mode, or a disabled AP before changing anything
  - Walk-test signal markers over the heatmap

### Guest Wi-Fi

A page under Wi-Fi Optimizer, listed when the site has an enabled guest Wi-Fi network: a UniFi Hotspot network, or one on a network classified as Guest.

- **Guests Now**, **Signed In**, **Returning**, and **Could Not Connect** counts for 24 hours, 7 days, or 30 days, for all guest networks or one
- **Connection Details** - each guest network's security, Wi-Fi password, landing page password (shown or copied in one click), other sign-in methods, how long access lasts, and a QR code that joins it
  - **Print Card** - a 5 x 7 in card with the QR code and sign-in details, in the UniFi landing page's own colors, logo, background, and welcome text, or plain; the password can be left off
- **Guest Sign-ins** - new and returning guests per day, or per hour over 24 hours
- **Connection Success** - how many guests joined, signed in, and never signed in, and what stopped the others (Wi-Fi password, IP address, DNS, RADIUS)
- **Guests** table - each guest's network, security (Open or Enhanced Open per device where the network offers both, with AP Telemetry on), status, access point, sign-in, end of access, and data, with search, column filters, presets, and sorting; a name opens Client Performance, which links back from the client's SSID
- Banner for a guest network the Security Audit finds unencrypted, with **Fix it for me** and **View Finding**; the finding links back with **View Guests**
- Keeps 180 days of connection attempts and sign-ins; UniFi Network keeps attempts for about two days

### AP Telemetry

Opt-in data straight from the access points, turned on in **Settings - AP Telemetry** (Device SSH; Gateway SSH for a gateway). Supports U6 and U7 access points, MIPS
models such as U6-Lite, U6-Mesh, and UAP-AC-Pro, and gateways with built-in Wi-Fi.

- Deploys a small in-memory agent to each AP; redeploys after reboots and firmware updates
- Per-AP deploy, update, repair, remove, exclude, and capability report
- Client Performance shows signal and rates twice a second (once a second from WiFiman), following clients through roams
- Per-client LAN throughput, retries, TCP stalls, and airtime
- Roam records with timing; BSS-transition steering for the **Roam** button, to and from gateways with built-in Wi-Fi (from one: 5 and 6 GHz clients without MLO)
- Requests are HMAC-signed and replay-protected; the agent listens on the management network only
- Never redeployed to an access point while Firmware Rollout is flashing it
- Creates a site's missing InfluxDB buckets when the shared token can, and otherwise warns with a link to Monitoring
- Radio health, neighbor scans every 30 seconds, and channel move detection
- CPU and per-radio temperatures for [Device Stats](#device-stats); an alert when a radio starts thermal throttling
- Alert when an automatic deploy keeps failing on an access point, and when the agent runs again
- SSH troubleshooting help beside a deploy that failed over SSH
- Used by: [Client Performance](#client-performance), [Live View](#live-view), [Health Issues](#overview),
  [RF Environment](#metrics-rf-environment-and-environment), [Channel Recommendation](#channels-channel-recommendation),
  and [radio alerts](#alerts--schedule)

## Security Audit

- Score out of 100 from Firewall Rules, VLAN Security, Port Security, DNS Security, UPnP Security, Console Access, and Gateway Firewall checks, plus a hardening bonus
- **Firewall Rules** - any-any, overly broad, orphaned, shadowed, and out-of-order rules
  - Missing or bypassed VLAN isolation and internet blocks; missing management access (cloud, firmware, AFC, NTP, 5G/LTE)
  - Networks that can reach the gateway's SSH and web UI; strict once a Management Access network is set
  - Gateway management open to the internet: Direct Remote Connection, or an allow from the External zone
  - WANs with Passthrough VLANs, which UniFi does not filter with the firewall
  - Policy-Based Routes to a VPN client with Kill Switch on and no Block policy keeping their devices off every WAN (zone-based firewall; paused VPN clients included; a WAN added later is flagged until the policy names it)
  - Policies another policy already covers, one of UniFi's built-in policies included, by network, device, address, port, and protocol (zone-based firewall)
  - Remote subnets and modem networks you block for one network but an untrusted network, or a device with its own Allow policy, can still reach (zone-based firewall)
  - Untrusted networks, or a device with its own Allow policy, that can reach the SSH or web UI of a modem, ONT, or Starlink dish you monitor, or of a UniFi cellular modem (zone-based firewall)
    - Telnet, AT command, and alternate web UI ports too, on a monitored device that answers on them
    - Also finds modems and ONTs you do not monitor, when a web UI answers at a common modem address or a WAN's private next hop
    - **Fix it for me** blocks all of their traffic to the device, above any policy that lets them through, and keeps an Allow for each [On-Site Agent](#on-site-agent) or server that monitors it, as a [Change Control](#change-control) plan
  - Policies and port forwards that name a device's address when it has no fixed IP; the device links to [Client Performance](#client-performance), where you can set one
- **VLAN Security** - IoT, printers, cameras, NVRs, and security systems on the wrong VLAN
  - **No Management Network** - recommends one on a site whose switches and APs share a network with other devices
  - Finds the Management network by its name or the Purpose you set, otherwise by where most switches and APs are; unless that network is isolated or its internet is off, its advice then warns against cutting off a network your personal devices use
  - An IoT device or printer on a Management, Management Access, or Server network is Critical, whatever Settings allows, unless the audit only inferred that it is the Management network and it is neither isolated nor cut off from the internet; on a Guest network it is Informational
  - UPSes, PDUs, and server management cards (CyberPower, APC, Eaton, Tripp Lite, Digital Loggers, Dell iDRAC, HP iLO) count as servers, not IoT devices
  - Uses UniFi fingerprints, MAC OUI, port names, and UniFi Protect; checks wired, wireless, and offline clients
  - Cameras and security systems that need the internet (Ring, Nest, LiftMaster, Honeywell alarm panels, and more) go to an IoT VLAN, not a Security VLAN; add vendors in Settings
  - Covers zone-based firewalls, L3 switch-routed VLANs, and IPv4 and IPv6 separately
  - Networks that should be isolated or have no internet; management devices without fixed IPs
  - **Fix with zones** on isolation findings opens Set Up Zones in [Change Control](#change-control)
- **Port Security** - MAC restriction, port lock, unused ports, port isolation, excessive tagged VLANs, subnet mismatches
  - Port Automations that put a device on a trusted network by its vendor or MAC OUI
  - UniFi Express 7 in AP mode, whose ports only the UniFi mobile app can change
  - UniFi Express as the gateway, whose LAN port has no VLAN settings: findings point to a managed switch instead
- **DNS Security** - DoH setup, DNS leak prevention, DoT, DoQ, and DoH bypass, WAN DNS provider (any of your enabled DoH providers) and order, DNAT coverage
  - Third-party DNS detection (Pi-hole, AdGuard Home, Technitium, NextDNS, ControlD), IPv6 DNS bypass
  - Port 53, DoT, DoQ, and DoH blocking checked per network, Guest and Hotspot networks included, over IPv4 and IPv6
  - DoH blocks by provider address count from a static or a dynamic (URL-sourced) Network List, read as the console fetches it; a block missing a required provider is named with what it misses, and a list whose URL cannot be read is named with that URL
  - **Fix it for me** extends your DNAT and DNS block rules to uncovered networks, or adds a block where none exists, as a [Change Control](#change-control) plan (zone-based firewall)
  - Per-network exclusions for each check (port 53 and DNAT, DoH, DoT / DoQ), set as VLAN lists in Settings or as **DNS Security Exclusions** checkboxes on the **Network Reference** table; findings and Fix it for me leave excluded networks out
- **UPnP Security** - UPnP enabled, privileged ports exposed, static forwards
- CyberSecure **Intrusion Prevention** findings (General) - Intrusion Prevention off, Detection Mode set to Notify only, and networks left out of Selected Networks (all but Management and Security networks) (up to the gateway model's Selected Networks limit)
  - With Gateway SSH: Suricata not running, a selected network the gateway does not inspect, or Notify and Block blocking no categories (Suricata 6 and 8)
  - A turned-off finding needs a gateway that reports Suricata support (firmware 5.1.21+); UniFi Express is never flagged
  - **Fix it for me** moves Notify to Notify and Block, adds an excluded network (refused at the model's limit), or turns Intrusion Prevention on with the categories and networks UniFi Network picks itself, as a [Change Control](#change-control) plan; refused when the console does not return those defaults
  - In [Change Control](#change-control), turning Intrusion Prevention off or down to Notify counts as a regression
- **Guest Wi-Fi encryption** (General) - an Open guest Wi-Fi network without Enhanced Open (OWE) or Enhanced Open with Transition is a Critical finding
  - In [Change Control](#change-control), opening a guest Wi-Fi network or turning Enhanced Open off counts as a regression
  - **Fix it for me** sets Security Mode to Enhanced Open with Transition, as a [Change Control](#change-control) plan; refused on a hidden Wi-Fi network, where UniFi Network does not offer it
- **Console Access** - API Keys and Local Admin accounts unused for 7+ days (when the UniFi Console Connection can read them)
- **Gateway Firewall** - checks the gateway enforces your configuration: WANs and networks in their zones, every enabled policy present, disabled ones gone (Gateway SSH)
  - Automatic Blocking on the gateway's [On-Site Agent](#on-site-agent): rules hooked in once, unchanged, and holding the blocklist
  - Management ports the gateway accepts from the WAN that no firewall policy accounts for
- Threat-aware check for actively targeted port forwards
- **Acknowledge** false positives; override a network's **Purpose**, including marking your Management Access network
- **Past audits** - open an earlier audit's results and PDF, searchable by date
  - Security Audit alerts open the audit that raised them
- **Network Reference**, **DNS Security** table, **Hardening Measures in Place**, **Switch & Port Details**, wireless clients by AP
- **Download PDF** report
  - Each audit keeps its findings and PDF for the **Data Retention** set in Settings (90 days by default); the latest audit always keeps them
- Allow-lists in Settings: streaming devices, media players, TVs, printers, grace periods, trusted DNS redirects, **Allow Guest / Hotspot Public DNS**

## UPnP Inspector

- Every UPnP mapping and static port forward, grouped by device
- Active, idle, and expiring status; lease times and traffic
- Notes per mapping
- Filter by rule type and protocol; auto-refresh

## Threat Intelligence

- Collects IPS events (IPS v1 and v2), traffic flows, and [Web Application Firewall](#web-application-firewall) events, with history backfill
- Suricata signature enrichment
- Hover an external address or host name anywhere in Threat Intelligence or a Web Application Firewall event for its card: copy, and **Trace**
- **Overview** - totals, threat timeline (drag across it to set the time range), kill chain distribution, blocked vs detected
  - **Top Sources**, **Top Targeted Ports**, **Attack Patterns** (scan, brute force, exploit campaign, DDoS)
  - **Protection Setup** - checklist from watching to blocking, with **Turn On Recommended**
- **Blocking** - every blocked source with its reason and end time, plus those shared from your other sites by site; **Release**; each links to its IP details
  - **Public Block List Drops** - outbound connections the gateway dropped, by device, address, and port, with **Allow**
- **Exposure** - port forwards cross-referenced with threats; **Geo-Block Recommendation**
- **Geographic** - country breakdown (MaxMind GeoIP)
- **Attack Sequences** - source IPs moving through two or more kill chain stages
  - **Public Block List Contacts** - devices that connected to, or tried to reach, a listed address
- **Search** - by IP, CIDR, country, or ASN
- IP, port, and protocol drill-downs; **Block** and **Release** any public address from its details
  - Names the public block list an address is on, in its header and in **Destinations Accessed**
  - **Add Exception** for a listed address, or for a LAN device that reached listed addresses
- CrowdSec CTI reputation, known behaviors, and MITRE ATT&CK techniques per IP
  - Lookups cached for 30 days and held to a daily quota
- **Data Retention** setting, 90 days by default; the first collection backfills 30 days
- **Noise Filters** - hide traffic and suppress alerts by IP, CIDR, port, or description
  - Categories: Noise (hidden), Infrastructure, and Trusted User (kept, and listed apart in the Security Audit PDF)
- Time ranges from 1 hour to 90 days, or custom

### Automatic Blocking

Set up in **Settings - Security & Alerts**, per site.

- Blocks the sources the WAF and attack pattern detection flag, with longer bans for repeat offenders
- **CyberSecure outbound threats** - when CyberSecure flags a device talking to a malicious host, that host is blocked both ways for every device
  - UniFi Network's CyberSecure blocks that one device, port, and host for 5 minutes; Automatic Blocking blocks the host for every device and every site sharing blocks
  - At every site sharing blocks within seconds ([On-Site Agent](#on-site-agent) on the gateway); without one, through its own Block policies in UniFi Network
  - Command servers held a day to start; never an attack's victim or shared hosting such as Cloudflare
  - Rented cloud servers (AWS, Azure, Google Cloud, Oracle) blocked at any distance; the providers' own shared services (CloudFront, S3, Microsoft 365, Google Cloud Storage) never, told apart by each provider's published ranges
  - An address left open as shared is named in the CyberSecure alert, with the reason
  - A released block's address stays unblocked for 7 days
  - Marked **Outbound** in **Blocking**, with the device and the CyberSecure signature
- **Where Blocks Are Enforced** - the gateway, the [Web Application Firewall](#web-application-firewall), and **Cloudflare Edge Blocking**
  - With an [On-Site Agent](#on-site-agent) on the gateway, blocks apply in seconds with no gateway reprovisioning, and a change sends and writes only the entries that changed
  - Gateway policies follow the site's zones, including zones added later in UniFi Network
- Every site starts in **Detection Only**, which writes nothing; **Turn On Recommended** switches it to **Blocking**
  - Picks the **Home** or **Self-Hosting** profile from the site's port forwards; **Business** and **Lockdown** in the profile picker
- **Cross-site blocking** - a source attacking one site is blocked at every site sharing blocks
  - One attack, defended across your whole fleet: an attacker caught at one site is shut out of all of them
  - **Turn On Recommended for All Sites** from **Settings - Multi-Site / Agents**; each site's own Trusted Sources still decide what it enforces
- **Public Block Lists** - Spamhaus DROP by default; abuse.ch ThreatFox and Q-Feeds (with your own key), CINS Army, IPsum, blocklist.de Strong IPs, DShield Top 20, abuse.ch Feodo Tracker, and Tor exit relays optional
  - Up to 100,000 entries per site, least useful lists cut first
  - Optional outbound block keeps an infected device from reaching its botnet command server (attacker lists stay inbound only)
  - A device reaching a listed address raises an alert, Detection Only included
  - Without an On-Site Agent on the gateway, list changes reach UniFi Network every 2 hours by default (**Update UniFi Network every**, 30 minutes to 24 hours), so the gateway reprovisions less; your own changes and new blocks still apply at once, and a block that runs out leaves with the next new one, or within 2 hours
- **Exceptions** - let traffic through the public lists, Outbound or Inbound, by device, address, protocol, and port
  - Optional expiry and note; sources Automatic Blocking blocks itself stay blocked
  - Add one from **Public Block List Drops**, an address's details, or a device's drill-down
  - Applied by the [On-Site Agent](#on-site-agent) on the gateway and as Allow policies in UniFi Network
- **What Triggers a Block** thresholds and **Maximum blocked sources**

### WAN Flood Protection

Set up in **Settings - Security & Alerts**, per site, and run by the gateway's [On-Site Agent](#on-site-agent).
Requires UniFi OS 6.0 or later on the gateway.

- Limits unsolicited new UDP and TCP SYN connections to the gateway, per source
- Drops reflection floods from DNS, NTP, memcached, and other amplification services
- Drops a detected flood's source at the WAN, lifted after the flood stops
- Limits new connections per port forward so a flood cannot fill the connection table
- **Off**, **Detection Only**, and **Protecting** modes, with tuning under **Advanced**
- **Never limit or drop** addresses and ranges
- **Blocking** card: per-WAN status, **Active Drops** (**Release** each), **Floods in the Last 7 Days**
- Alerts when a flood starts, the connection table fills, or protection is not enforced
- A **Protection Setup** step wherever the gateway's On-Site Agent can run it

### Trusted Sources

- Every site's WAN IPv4 and IPv6 addresses and public IPv6 prefixes, tracked automatically as they change
  - Hover an address in Settings - Security & Alerts for copy and **Trace**
  - A replaced address stays trusted for a week; one a WAN held only briefly (while reconnecting) goes as soon as it does
- Never blocked anywhere, by any site, on any target
- Published to UniFi Network as Network Lists, kept current through WAN address changes
  - A port forward or firewall policy that admits only your own sites, with no static IPs and no DDNS
  - A **+ Cloudflare** variant for hosts proxied through Cloudflare
- Pushed to the WAF as its `trusted` allow list
- Choose which of your other sites each site trusts; add your own addresses and **Blocking Exceptions**
  - Hover a site's name (row or column) for its current WAN addresses, with copy and **Trace**

## Web Application Firewall

netopt-waf, the OWASP CRS firewall in [NetworkOptimizer-Proxy](https://github.com/Ozark-Connect/NetworkOptimizer-Proxy), in front of Network Optimizer and your self-hosted apps.

- Sees inside HTTPS requests: `.env` and credential probing, injection, path traversal, command execution
- Events land in Threat Intelligence and alerts like IPS events, with what each rule matched
- **Overview** - **Mode** card, **Top Rules** and **Top Hosts**, each opening **Events** filtered to it
- **Events** - every request the WAF flagged: source, host, request, rule, and action
- **Exclusions** - **Add Exclusion** from an event, applied with no restart; built-in sets for common apps
- **Blocking** - the sources Automatic Blocking holds at the WAF
- **Setup** - one WAF per site, reached through the site's [On-Site Agent](#on-site-agent) when routed that way
- Switch between **Detection Only** and **Blocking** from Network Optimizer; newer netopt-waf and CRS releases offered
- Docker `waf` compose profile; bundled with the Windows MSI's Traefik

## Adaptive SQM

Requires Gateway SSH and UniFi Smart Queues.

- Adjusts SQM rates from scheduled speed tests and backs off on latency
- Download and upload shaping, on any two WANs you choose, each configured separately; works on GRE and cellular WAN interfaces
- Connection profiles: DOCSIS, Starlink, GPON, XGS-PON, DSL, Fixed Wireless, Fixed LTE/5G
- **Congestion Schedule** - default or learned profile, range, severity, upload strength
- **Congestion Profile Learning** - learns your line's weekly congestion pattern over 7 days
  - Samples wait for an idle WAN and stay clear of scheduled SQM speed tests
- Morning and evening speed tests, boot delay, ping target, larger download burst
  - Calibration runs download-only (20 streams over 4 servers), falling back to the gateway's own ui-speed; a failed run restores the last good rate
  - Optional Ookla server ID: calibration runs Ookla on that server instead (for a known-BBR server on a congested line)
  - Each scheduled speed test turns on or off per WAN; with both off, calibration runs only at deploy and gateway boot
  - Metered WANs (Fixed LTE/5G, or a Data Usage cap under 1 TB) cap each calibration at 100 MB, and their evening speed test is off by default
  - Monthly calibration data shown as a share of the WAN's data cap
- **CAKE download shaper** - per WAN, CAKE in place of HTB for download: fair shares per device
- **Live SQM Status** per WAN; **Run SQM Adjustment** on demand
- Deploy, deploy settings only, deploy monitor only, remove (restores UniFi's own Smart Queues); persists through reboots
- Logs per WAN for debugging

## WAN Steering

Requires Gateway SSH.

- **Load balance bulk traffic without leaving failover mode** - UniFi Network's multi-WAN either fails over all traffic or load balances all of it, so a site with a fast, low-latency primary such as fiber stays in failover and its other WANs sit idle; WAN Steering load balances bulk and selected traffic onto them while latency-sensitive traffic stays on the primary
  - UniFi's Policy-Based Routes match source device or network and destination IP or domain; WAN Steering adds protocol and port matching
- **Traffic Rules** by source CIDR, destination CIDR, source MAC, protocol, and ports
- Each rule sends a **Ratio** of matching connections to its **Target WAN**; VLAN-tagged and GRE WANs
- Rule ordering, enable and disable, hot-reload config deploy
- Health-check failover with backoff; restores rules after reprovisioning
- **Daemon Status** and **WAN Interfaces** views

## WAN Speed Test

- **Gateway (Direct)** - runs on the gateway against Cloudflare or UniFi servers (Gateway SSH)
- From the server or an [On-Site Agent](#on-site-agent) through the LAN
- Any WAN, any combination of WANs, or all at once; **Max Load** for multi-gig lines
- Download, upload, latency, jitter, and loaded latency (bufferbloat)
- Packet loss idle and under load in each direction, on the **Packet Loss** chart tab
- Flags a result as not a valid test when Monitoring saw enough other WAN traffic to explain it (InfluxDB)
- **WAN History** - speed, latency, loaded latency, and jitter charts, filtered by the WANs tested in the time range
- Notes, WAN reassignment, **Analyze Path**, and a jump to Live View at the test time

## Client WAN Test

- Browser WAN speed test from any device against your own external OpenSpeedTest server (HTTPS strongly recommended)
- Shareable URL; results identified by device, with a path trace through the WAN hop
- History by device and server, each device with its UniFi Network icon
- Deploy command for the external server in Settings

## LAN Speed Test

- iperf3 tests from the gateway and to any UniFi device (Gateway SSH, Device SSH)
- Auto-discovers UniFi devices; add custom devices with their own SSH credentials and iperf3 settings
- **UniFi Device Speed Test** - search by name, model, or IP; filter by model family; **Online only**
  - Select devices and test them one after another with **Run Selected**, with **Stop**
- Each device's latest result shows under its row, with failures summarized and raw output collapsed
- Path analysis - every hop, link speeds (LAG-aware), bottleneck, Wi-Fi signal, efficiency, inter-VLAN routing
  - Each hop shows its client's UniFi Network icon or its device's product image
  - A switch, AP, or gateway hop opens Monitoring - **Device Stats** for that device at the time of the test
- Runs from the [On-Site Agent](#on-site-agent) at agent sites
- History with search across any device in the path, [Client Speed Test](#client-speed-test) results included; firmware versions recorded
  - Clients carry their UniFi Network icon, UniFi devices their product image, Tailscale devices the Tailscale icon, Teleport clients the Teleport icon; so does the Dashboard card
- Parallel streams per device type; one test duration

## Client Speed Test

- Bundles OpenSpeedTest and an iperf3 server, and keeps every result for history and analysis
- Browser speed test from any phone, tablet, or laptop, with no SSH
- iperf3 to the server from the command line, from any device; each run is captured and stored
- Results identified by device, with path trace, Wi-Fi channel and MLO links, and personal bests
  - Each device carries its UniFi Network icon, a Tailscale device the Tailscale icon, a Teleport client the Teleport icon
  - A personal best follows the device across IP address changes
- Tailscale results carry the device's tailnet name, and whether it connected directly or through a DERP relay, seen just after the test ([Tailscale](#settings))
- Teleport results carry the name UniFi Network gives the client
- **Speed / Coverage Map** - results with GPS location, colored by speed (HTTPS)
  - Place APs, filter by LAN or external, GPS accuracy filter, AP popups

## Alerts & Schedule

- **Schedule** - Security Audit, WAN speed tests, LAN speed tests, and Adaptive SQM learning on a schedule
  - Security Audit runs every 12 hours by default
  - Scheduled WAN tests follow a renamed WAN; a WAN that no longer exists disables its schedule
- **Data Usage** - per-WAN data cap with warning, monthly reset or pay-as-you-go bucket, usage history
  - Keeps counting through gateway reboots and counter resets
- **Active Alerts** - acknowledge and resolve, singly or in bulk
- **History** - every alert by source and severity
- **Rules** - event pattern, threshold, severity, cooldown, escalation, digest-only, target devices
  - Filter rules by name or event pattern, by category, or to disabled rules only
  - The editor links a rule whose thresholds live on a Monitoring card to that card
  - The gear on any alert, here or on the Dashboard, opens the rule that raised it (Site Admin)
- **Incidents** - related alerts grouped automatically, each listed in its incident with a link to it
  - A Change Control change and the Security Audit it triggers share one incident, delivered once unless a later alert is more severe or new
  - Config changes in the 2 hours before each incident, with **Roll Back** ([Change Control](#change-control))
- Alerts cover:
  - Security Audit score drops and new findings; threat attack chains and patterns; Web Application Firewall events
  - A device reaching, or trying to reach, an address on a public block list
  - WAN port below its usual link speed or at half duplex, and its recovery once the port itself gets faster or returns to full duplex
  - ONT management unresponsive while its SFP still reads light; ONT rebooted; downstream AES encryption enabled or disabled (Network Optimizer Custom PON endpoints); path loss near the ODN class limit, or above its usual level (odi-oss)
  - WAN, LAN, and client speed test regressions
  - UniFi Console and On-Site Agent connection loss; an On-Site Agent tunnel that keeps reconnecting
  - Monitoring target offline, sustained loss, full and partial WAN outages
  - SFP levels; Wi-Fi radio stopped transmitting, resetting, or thermal throttling ([AP Telemetry](#ap-telemetry))
  - AP Agent deployment failing on an access point, and its recovery ([AP Telemetry](#ap-telemetry))
  - Device offline, rebooted, high temperature, gateway CPU and memory; Custom Health Check results
  - Cable modem, ONT, cellular, and Starlink signal and error conditions
    - Cable modem uncorrectable errors per poll: SC-QAM and OFDM channels each have their own threshold
    - Cable modem channel loss counts a channel only once it reads unlocked or stays missing for several polls
  - Data usage warnings and caps; scheduled task failures; Wi-Fi congestion
  - Every Firmware Rollout stage, regression, and rollback
- Fewer false alarms:
  - No offline alert while UniFi reports a device upgrading or provisioning
  - Device offline confirmed by ping first; one still passing traffic raises **Device Not Reporting**
  - One **UniFi Network Not Hearing From Devices** alert when most of a site's devices go quiet together
  - One offline alert per device, however many sources notice
  - On-Site Agent offline alert only after 3 minutes continuously offline
  - No On-Site Agent alerts while the server's own WAN path is down for a planned gateway update or restart, or a switch restart upstream of it
- Delivery: Email (SMTP), Discord, Slack, Microsoft Teams, ntfy, webhooks with HMAC signing
  - Minimum severity per channel; daily or weekly digest
  - Each alert names the site it came from; webhooks retry with backoff

## Settings

- **Connection** (UniFi Console Connection) - local account or API key, site picker, connection test
  - Reconnects on its own after a console outage or restart
- **Gateway SSH** and **Device SSH** credentials; iperf3 status on the gateway
- **Managed SSH Key** - generate or upload one key and install it on the gateway, surviving reboots
  - GL.iNet and MikroTik cellular modems can sign in with it instead of a password, per modem
- **Tailscale** - read the tailnet from the Tailscale API (OAuth credential, read-only) or a Headscale server
  - Tailscale on an [On-Site Agent](#on-site-agent)'s host is found and used automatically: exact paths and traffic counters
- **Monitoring** - SNMP status, InfluxDB, Adaptive SQM monitor, and cable modem, ONT, cellular, and Starlink devices
- **AP Telemetry** - turn on and manage the AP agents; see [Wi-Fi Optimizer - AP Telemetry](#ap-telemetry)
- **Speed Tests** - LAN test defaults and external WAN speed test servers
- **Security & Alerts** - audit allow-lists, alert channels, threat collection, MaxMind GeoIP, CrowdSec CTI
- **Application** - admin password, licensing, pre-release update notices, guided tours, kiosk mode, satellite imagery (Mapbox)
  - The side menu collapses into the menu button on a touch tablet, portrait or landscape, with no setting; **Kiosk mode** does it on any screen
  - **Date & Time** - times show in each site's own time zone with no setup, charts included; a Global Admin can set a default for everyone, and each user can choose their own. Dates and times follow each user's own choice (12- or 24-hour; month first, day first, or ISO 8601 year first), else the default time and date format a Global Admin set, else their browser. Alerts carry the site's time, labeled, in the default format
  - Back up and restore all settings or a full export (`.nopt`); a full export carries Change Control snapshots and UniFi console backups; clear cached data
  - **Scheduled Backup** - a full export daily or weekly to a folder (local disk, NFS or SMB mount, Windows UNC path), an SFTP server (password, the Managed SSH Key, or a private key stored for the backup; host key pinned), or Amazon S3 and S3-compatible stores (MinIO, Backblaze B2, Wasabi, Cloudflare R2); keeps the last N, Test Connection and Back Up Now, failure alerts (Global Admin)
  - **Include the credential key** - on by default for Back Up and Scheduled Backup; off, a backup leaves out the credential key, mounted SSH key files, and sign-in key ring, records the key's ID, and a restore on another install asks for that key (or **Restore Without Key**, which also turns off two-factor authentication on every account); **Download Credential Key** shows the key as copyable text (Global Admin)
    - Re-verification before the key leaves: **Download Credential Key**, **Back Up** with the key, and **Scheduled Backup** saves that turn the key or schedule on or move a key-carrying destination; passkey, authenticator, password, or a fresh identity provider sign-in for SSO-only accounts; 15 minutes per browser tab, failures count toward lockout
- **Identity** and **Audit Log** - see [Accounts and Access](#accounts-and-access)
- **Multi-Site** - see [Multi-Site](#multi-site)
- **Search settings** box across every card
- Floating Save on desktop while a card's own Save is out of view; leaving with unsaved changes asks first

## Supported Hardware

- **UniFi**
  - Consoles: Dream Machines (UDM), Cloud Gateways (UCG), Dream Routers (UDR), Dream Wall (UDW)
  - Consoles: UniFi Express (UX, UX7), Enterprise Fortress Gateways (EFG, EF-Core), CloudKey
  - Consoles: self-hosted UniFi OS Server, or the legacy UniFi Network Server
  - Every UniFi gateway, switch, and access point, with or without SNMP support
  - New models are added as Ubiquiti releases them
- **Cable modems**
  - ARRIS Surfboard - S33, S34, SB8200 (the .html, PHP, and HNAP firmware), SB8200v3 (AC01 firmware), SB6183, SB6141, T25, with the DOCSIS event log on the S33 and the HNAP-firmware SB8200
  - FRITZ!Box Cable - 6690 Cable (FRITZ!OS 8.40)
  - Hitron - CODA-5719 (Mediacom), with OFDM/OFDMA and the DOCSIS event log
  - Hitron - CODA56, read without a password, with OFDM/OFDMA
  - Motorola - MB8611, MB8600 (HNAP), MB7621 (web UI, with the DOCSIS event log)
  - Netgear - CM600, CM700, CM1000, CM1100, CM1200, CM2000, CM2050V, CM2500, CM3000 (with OFDM/OFDMA on the DOCSIS 3.1 models; HTTP or HTTPS)
  - Sagemcom - F3896LG (Virgin Media Hub 5, Ziggo SmartWifi), with the DOCSIS event log
  - Sagemcom - F@ST 3896 (Cogeco), with OFDM/OFDMA
  - Technicolor - CGA437A, CGA4233VOO, CGA4322DE, CGA6444VF
  - Technicolor - CGA437AORB (Orange Belgium), read without a password, with the DOCSIS event log
  - Vodafone Station - ARRIS TG3442DE
  - Xfinity / Cox / Comcast Business - XB7, XB8, XB10, CGM4981, CGA4332 (HTTP or HTTPS)
  - UniFi Cable Internet ([On-Site Agent](#on-site-agent) on the gateway)
- **Fiber ONTs**
  - AT&T - BGW720, BGW620, BGW320, BGW210
  - Quantum Fiber - Q1000K
  - Nokia - XS-010X-Q
  - Deutsche Telekom - Glasfaser-Modem 2
  - Zyxel - PMG3000-D20B
  - Richerlink - RL821GWV-D (signs in and out around each poll)
  - Realtek RTL960x sticks - ODI DFP-34X-2C2, ODI DFP-34X-2IY3, V-SOL V2801F, T&W TWCGPON657, Luleey LL-XS2510
  - odi-oss firmware sticks - ODI DFP-34X-2C2, Luleey LL-XS2510, and other RTL9601/RTL9602 sticks, read from the odi-oss Prometheus exporter with GPON line counters
  - 8311 firmware sticks - WAS-110, X-ONU-SFPP, WT-ONU-STICK
  - Peter-Pon firmware sticks - FS.com GPON-SFP-ONT-MAC-I, Huawei MA5671A, and other Lantiq PEB98035 sticks
  - Any GPON or XGS-PON ONT SFP module with DDM
  - Any other SFP module with DDM
  - Any device through the Network Optimizer Custom JSON contract
- **Cellular**
  - Ubiquiti - U-LTE, U5G-Max, U5G-Backup, UDR-5G-Max built-in modem (Gateway SSH)
  - Netgear Nighthawk / LM series - modems and hotspots (MR5200, M6, LM1200)
  - GL.iNet / Quectel - GL-X3000, GL-XE3000, GL-X2000, GL-E750V2, GL-E5800 (Mudi 7)
  - Inseego - FX4100
  - MikroTik - RouterOS 7 LTE/5G routers over SSH (read-only user is enough)
  - Zyxel - NR7101, NR7102, NR7301, NR7302, NR7303, NR5103E, NR5103 v2, NR5307
  - Zyxel - FWA505, FWA510, FWA710, LTE3202, LTE5398, LTE7490
- **Satellite**
  - Starlink dishes

## Accounts and Access

- Built-in admin account; named users in **Settings - Identity**
- Roles: Admin, Operator, Viewer, globally or per site
  - Settings that apply to every site need the global Admin role
- A password an administrator sets for someone else must be changed at their next sign-in
- Single sign-on: OpenID Connect, SAML, and UniFi Identity, with claim mapping and just-in-time users
- Require MFA or a passkey per role; SSO-only sign-in
- Authenticator app (TOTP), recovery codes, and passkeys per user; sign out everywhere
  - Authenticator secrets and recovery codes stored encrypted under the credential key
- Signing out ends that login on the server, so a copy of its cookie stops working too; a login stays signed in while used, and ends after 30 days unused
- Each user's own time zone, time format, and date format, on the account **Security** page
- Guided tours per user: each user is offered, replays, and turns off tours for themselves, on the account **Security** page
- Account lockout after 5 failed sign-ins; sign-in attempts rate-limited per address
- Disabling a user ends their open sessions
- **Audit Log** - every configuration and device change, filterable, exportable to CSV or JSON
  - Also records sign-ins, lockouts, refusals, and Network Optimizer's own automatic actions
  - Keeps 365 days
- Password reset scripts for Docker, macOS, Linux, and Windows

## Integrations and API

- Bring your own Grafana on the InfluxDB buckets; the schema only ever adds fields
  - Every WAN and LAN speed test result exported to the long-term bucket, history included
- Custom ONT stats contract (Network Optimizer Custom) for any device you can script
- OpenSpeedTest and iperf3 wrapped with persistent storage: every run, from any device, kept and analyzed
- Alerts, schedules, audit log, and config backup APIs
- PDF reports for Security Audit, ISP Health, and Firmware Rollout
- Health check endpoint
- Tailscale and Headscale device lists, read-only

## Installation and Platforms

- Docker on Linux, Synology, QNAP, and Unraid
- Proxmox VE LXC one-liner, with optional HTTPS (any DNS provider), Web Application Firewall, and VLAN tag
- Windows MSI with optional speed test server and Traefik HTTPS; setup asks for server IP, hostname, and reverse proxy hostname
- macOS native and Linux native (including ARM64); Proxmox LXC on ARM Proxmox ports
- IPv4 and IPv6 dual-stack; SQLite safe on NFS, SMB, and FUSE storage
- Home Assistant add-ons
- HTTPS through [NetworkOptimizer-Proxy](https://github.com/Ozark-Connect/NetworkOptimizer-Proxy) (Traefik and Let's Encrypt), including the On-Site Agent tunnel route (`add-agent-tunnel.sh`)
- External WAN speed test server for a VPS
- Installable as an app (PWA) on iPhone, iPad, and Android, with pull-to-refresh and a Back button; it reopens on the page and scroll position you left when the system closed it in the background (12 hours)
- Guided tours of what's new in each release
- **On this page** - an index of the cards on long pages, to jump between them
- Encrypted credential storage, with an optional external key file
- Daily log file on every platform (`./logs` on Docker), seven days kept
- Real client addresses behind a reverse proxy or Cloudflare (`TRUSTED_PROXIES`, `TRUST_CF_CONNECTING_IP`)
- Update notices checked by your browser against GitHub; the server sends nothing
- Pre-release (preview) channel
