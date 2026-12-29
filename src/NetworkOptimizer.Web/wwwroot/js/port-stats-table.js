// Port playback table for the Live View tab. Reads per-port interface_counters
// at the current map scrubber position (or live), renders them via the shared
// renderStatsTable(), and exposes selectDevice() so a map double-click can
// isolate a single switch/gateway.
import { createBusy } from './chart-busy.js?v=1';
import { renderStatsTable as renderTable, expandBusy } from './chart-stats.js?v=16';
import { renderFilterReset } from './chart-filter.js?v=7';
import { syncTopScroll } from './table-top-scroll.js?v=3';
import { createTimeline } from './card-timeline.js?v=1';
import { loadPick, savePick, renderTabs as renderFilterTabs } from './card-filter.js?v=1';

const _esc = document.createElement('span');
function escapeHtml(s) { _esc.textContent = s == null ? '' : String(s); return _esc.innerHTML; }

const PALETTE = window.Apex?.colors || ['#7EB26D', '#EAB839', '#6ED0E0', '#EF843C', '#E24D42', '#1F78C1'];
const _colorCache = {};
function hashColor(id) {
    if (_colorCache[id]) return _colorCache[id];
    let h = 0;
    for (let i = 0; i < id.length; i++) h = (h * 31 + id.charCodeAt(i)) >>> 0;
    const used = new Set(Object.values(_colorCache));
    let idx = h % PALETTE.length;
    const start = idx;
    while (used.has(PALETTE[idx])) {
        idx = (idx + 1) % PALETTE.length;
        if (idx === start) break;
    }
    _colorCache[id] = PALETTE[idx];
    return PALETTE[idx];
}

const LIVE_POLL_MS = 5000;

// Standard negotiated rates (Mbps) mapped to the link-speed colour spectrum.
const SPEED_STEPS = [
    [10, '10m', '10M'], [100, '100m', '100M'], [1000, '1g', '1G'], [2500, '2_5g', '2.5G'],
    [5000, '5g', '5G'], [10000, '10g', '10G'], [20000, '20g', '20G'], [25000, '25g', '25G'],
    [40000, '40g', '40G'], [50000, '50g', '50G'], [100000, '100g', '100G'],
];

let container = null;
let badgesEl = null;
let tableEl = null;
let legendEl = null;
let topScrollEl = null;     // mirror horizontal scrollbar above the table

// Touch-primary devices have no hover, so no tooltip to keep across a render.
const IS_TOUCH = typeof window !== 'undefined'
    && window.matchMedia && window.matchMedia('(pointer: coarse)').matches;
let opts = {};

let deviceMeta = [];        // [{ mac, name, color }]
let visibility = {};        // mac -> false hides the device
let nameOverrides = {};     // mac -> name supplied by the map snapshot
let lastDevices = [];       // raw devices from the most recent fetch
let pendingSelect = null;   // mac to isolate once data arrives
let pendingScroll = false;  // bring the card into view once it has data (a hand-off from another page)

// A map double-click on a page without this table (the Dashboard's Live View card) leaves the
// device here and opens Live View. Session storage, not the URL: Live View rewrites its URL.
export const HANDOFF_KEY = 'portStatsSelect';

let currentAt = null;       // ISO timestamp for historic playback, null = live
let sanitized = false;      // degenerate persisted filter dropped once per mount
let pollTimer = null;
let fetchController = null;
let seekDebounce = null;
let paused = false;        // timeline paused on the live edge (distinct from historic scrub)
let tabsEl = null;
let activeTab = 'infra';   // 'infra' = gateways + switches, 'aps' = access points
// The device page's one device: the table shows only its ports, with no tabs, chips, or name column, and leaves the
// Live View table's saved tab and filter alone.
let pinnedMac = null;
// The device page's LAN Health tile opens the uplink row once the rows are in.
// Its own timeline, live until moved: it never follows the page's time range.
let timeline = null;
let openUplinkPending = false;
// The device page's header filters: a search, and the category tab picked (kept per user and device type). The search
// is for this visit: a saved one would open the next device on a table with rows missing.
let filtersEl = null;
let portQuery = '';
let portCategory = null;
let filterUser = '';
let pickLoaded = false;
const onFilterResize = () => { renderPortFilters(); renderTableWhenFree(); };
const narrowScreen = matchMedia('(max-width: 768px)');
const CATEGORY_ORDER = ['WAN', 'VPN', 'LAN', 'Trunk', 'Access', 'Uplink', 'Mesh', '2.4 GHz', '5 GHz', '6 GHz'];

const STORE_TAB = 'portStats.activeTab';
const STORE_VIS = 'portStats.visibility';

function savePrefs() {
    if (pinnedMac) return;
    try {
        localStorage.setItem(STORE_TAB, activeTab);
        localStorage.setItem(STORE_VIS, JSON.stringify(visibility));
    } catch { /* localStorage unavailable */ }
}

function loadPrefs() {
    try {
        const t = localStorage.getItem(STORE_TAB);
        if (t === 'infra' || t === 'aps') activeTab = t;
        const v = JSON.parse(localStorage.getItem(STORE_VIS) || '{}');
        if (v && typeof v === 'object') visibility = v;
    } catch { /* localStorage unavailable */ }
}

function speedClassMbps(mbps) {
    if (mbps == null || mbps <= 0) return '';
    let cls = SPEED_STEPS[0][1];
    for (const [step, c] of SPEED_STEPS) if (mbps >= step * 0.9) cls = c;
    return 'port-speed-' + cls;
}

function fmtLinkSpeed(mbps) {
    if (mbps == null || mbps <= 0) return '';
    if (mbps >= 1000) { const g = mbps / 1000; return `${g % 1 === 0 ? g.toFixed(0) : g.toFixed(1)} Gbps`; }
    return `${mbps.toFixed(0)} Mbps`;
}

function fmtRate(bps) {
    if (bps == null) return '-';
    if (bps >= 1e9) return `${(bps / 1e9).toFixed(2)} Gbps`;
    if (bps >= 1e6) return `${(bps / 1e6).toFixed(1)} Mbps`;
    if (bps >= 1e3) return `${(bps / 1e3).toFixed(0)} Kbps`;
    return `${Math.round(bps)} bps`;
}

const fmtCount = v => v == null ? '-' : Number(v).toLocaleString();

// Cumulative byte counter boiled down to the largest sensible unit. Decimal (1000-based)
// KB/MB/GB to match the decimal Kbps/Mbps/Gbps of fmtRate above.
function fmtBytes(bytes) {
    if (bytes == null) return '-';
    if (bytes <= 0) return '0 B';
    const units = ['B', 'KB', 'MB', 'GB', 'TB', 'PB'];
    const i = Math.min(Math.floor(Math.log(bytes) / Math.log(1000)), units.length - 1);
    const v = bytes / Math.pow(1000, i);
    return `${i === 0 ? v.toFixed(0) : v.toFixed(2)} ${units[i]}`;
}

// UniFi PortTable.SfpFound is authoritative; fall back to a name heuristic only
// when the correlation hasn't populated isSfp (e.g. virtual interfaces).
function portIsSfp(p) {
    if (p.isSfp === true) return true;
    if (p.isSfp === false) return false;
    return `${p.ifName || ''} ${p.portId || ''}`.toLowerCase().includes('sfp');
}

// Connector glyph (RJ45 jack or SFP cage), speed-coloured. When the port has a
// number it is rendered on the connector face like a labelled patch panel;
// numberless virtual interfaces keep the detailed RJ45 pins / SFP cage.
function connectorGlyph(p) {
    const sfp = portIsSfp(p);
    const n = p.portNumber;
    const head = '<svg width="28" height="26" viewBox="0 0 28 26" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linejoin="round">';
    const num = (cy) => `<text x="14" y="${cy}" text-anchor="middle" dominant-baseline="central" font-size="${String(n).length > 1 ? 9 : 11}" font-weight="700" fill="currentColor" stroke="none">${n}</text>`;
    if (sfp) {
        // SFP/SFP+ cage: wider than the RJ45 and tall enough to seat the port number,
        // vertically centred, with the bottom key notch.
        const body = '<rect x="2.5" y="5" width="23" height="16" rx="1.5"/><path d="M11 21 v-2.5 h6 v2.5"/>';
        return head + body + (n != null ? num(12) : '') + '</svg>';
    }
    // RJ45 8P8C jack: wider than tall (between the female receptacle and the plug),
    // with the latch-tab slot on top (how UniFi mounts them).
    const body = '<rect x="3.5" y="6" width="21" height="15" rx="1.5"/><path d="M10.5 6 v-4 h7 V6"/>';
    const detail = n != null
        ? num(13.5)
        : '<path d="M8 14.5 v4.5 M11 14.5 v4.5 M14 14.5 v4.5 M17 14.5 v4.5 M20 14.5 v4.5"/>';  // RJ45 pins, bottom (opposite the top tab), centred on x=14
    return head + body + detail + '</svg>';
}

function portIcon(p) {
    const cls = speedClassMbps(p.linkSpeedMbps);
    const down = p.operStatus != null && p.operStatus !== 1;
    // The glyph colour already conveys link state, so the tooltip carries the
    // detail: "Status - Speed" (e.g. "Up - 1 Gbps", or just "Down").
    const status = p.operStatus == null ? '' : (down ? 'Down' : 'Up');
    const tip = [status, fmtLinkSpeed(p.linkSpeedMbps)].filter(Boolean).join(' - ');
    return `<span class="port-icon ${cls}${down ? ' port-icon-down' : ''}"${tip ? ` data-tooltip="${escapeHtml(tip)}"` : ''}>${connectorGlyph(p)}</span>`;
}

function portCell(p) {
    // Port number rides on the connector glyph; the label is the UniFi friendly name
    // (mapped from the Linux ifName), or the raw name as fallback. The label tooltip
    // shows the raw interface name when we have it.
    const name = p.friendlyName || p.ifName || (p.portId ? `Port ${p.portId}` : '');
    // Tooltip only when the shown label isn't already the raw interface name.
    const tip = (p.ifName && p.ifName !== name) ? ` data-tooltip="${escapeHtml(p.ifName)}"` : '';
    // The port the device hangs below: the one that takes it off the network when it goes.
    const uplink = p.lanHealth?.isUplink || p.isUplink
        ? `<span class="port-uplink-tag">${p.category === 'Mesh' ? 'Mesh Uplink' : 'Uplink'}</span>`
        // The parent's end of a child's mesh uplink.
        : p.isMeshLink ? '<span class="port-uplink-tag">Mesh Link</span>' : '';
    const inner = `${portIcon(p)}<span class="port-label"${tip}>${escapeHtml(name)}</span>${uplink}`;
    if (!p.lanHealthHref) return `<span class="port-cell">${inner}</span>`;
    // A port LAN Health has a link on opens that link's page from anywhere on the icon and name.
    const icon = window.noLinkOutIcon ? window.noLinkOutIcon('port-lan-health-icon') : '';
    return `<a class="port-cell port-lan-health" href="${escapeHtml(p.lanHealthHref)}" data-tooltip="View this port on LAN Health" data-tooltip-hover-only>${inner}${icon}</a>`;
}

// The single wired client on this port, linked to its Client Performance dashboard. By MAC where known: a past
// client's last address may be another device's now.
function clientCell(p) {
    // A fabric port's other end is a UniFi device: its image and name, opening its device page.
    if (p.peer) {
        const img = p.peer.imageUrl ? `<img class="device-icon device-icon-sm port-client-icon" src="${escapeHtml(p.peer.imageUrl)}" alt="" loading="lazy" onerror="this.style.display='none'">` : '';
        const name = escapeHtml(p.peer.name || p.peer.mac);
        const tipText = `View ${window.noDevicePage?.name || 'Device Details'}`;
        return `<a class="port-client-link port-client-device" href="${escapeHtml(p.peer.href)}" data-tooltip="${escapeHtml(tipText)}" data-tooltip-hover-only>${img}<span>${name}</span></a>`;
    }
    // A port several clients share (a hypervisor's VMs, an unmanaged switch) shows how many, and opens the one
    // LAN Health names for the port, as its link page does.
    const label = p.connectedCount > 1 ? `${p.connectedCount} Clients`
        : p.connectedName || p.connectedMac || p.connectedIp;
    if (!label) return '';
    const icon = p.connectedCount > 1 || !p.connectedIconUrl ? ''
        : `<img class="client-icon port-client-icon" src="${escapeHtml(p.connectedIconUrl)}" width="16" height="16" alt="" loading="lazy" decoding="async">`;
    const href = window.noClientPerformanceUrl?.(p.connectedMac, p.connectedIp);
    if (href) {
        return `<a class="port-client-link" href="${escapeHtml(href)}" data-tooltip="Open the Client Performance dashboard" data-tooltip-hover-only>${icon}<span>${escapeHtml(label)}</span></a>`;
    }
    return icon ? `<span class="port-client-link">${icon}<span>${escapeHtml(label)}</span></span>` : escapeHtml(label);
}

// The port's LAN Health score, opening its link page. A number to sort on, carrying its own cell markup.
function scoreValue(p) {
    const l = p.lanHealth;
    if (!l) return null;
    const html = `<a class="port-score ${escapeHtml(l.scoreClass)}" href="${escapeHtml(l.href)}" data-tooltip="View in LAN Health" data-tooltip-hover-only>${l.score}</a>`;
    return { html, valueOf: () => l.score };
}

// A port's row detail: its LAN Health link in brief, and the way to its link page.
function portDetail(p) {
    const l = p.lanHealth;
    if (!l) return null;
    const fact = (label, value) => `<div class="port-detail-fact"><span class="detail-label">${label}</span>${value}</div>`;
    const findings = l.findings?.length
        ? `<div class="lan-health-chips">${l.findings.map(f => `<span class="lan-health-chip">${escapeHtml(f)}</span>`).join('')}</div>` : '';
    return `<div class="port-detail">
        <div class="port-detail-facts">
            ${fact('Score', `<span class="detail-value ${escapeHtml(l.scoreClass)}">${l.score}</span>`)}
            ${fact('Status', `<span class="status-badge ${escapeHtml(l.statusClass)}">${escapeHtml(l.status)}</span>`)}
            ${fact('Link', `<span class="detail-value">${escapeHtml(l.kind)}</span>`)}
            ${fact('Drops', `<span class="detail-value">${l.drops}</span>`)}
            ${p.linkSpeedMbps ? fact('Speed', `<span class="detail-value">${escapeHtml(fmtLinkSpeed(p.linkSpeedMbps))}</span>`) : ''}
        </div>
        ${findings}
        <div class="port-detail-actions"><a class="btn btn-contrast btn-sm" href="${escapeHtml(l.href)}">View in LAN Health</a></div>
    </div>`;
}

// A PoE port's draw now, as UniFi Network shows it; '-' on a port that cannot source PoE.
const fmtWatts = v => v == null ? '-' : `${Number(v).toFixed(1)} W`;

const POE_COLUMN = { header: 'PoE', format: fmtWatts };

const COLUMNS = [
    { header: 'Port', format: v => v.html, sortable: false },
    { header: 'Score', format: v => v == null ? '-' : v.html },
    { header: 'Client', format: v => v.html, sortable: false },
    { header: 'Rate In', format: fmtRate },
    { header: 'Rate Out', format: fmtRate },
    { header: 'Bytes In', format: fmtBytes },
    { header: 'Bytes Out', format: fmtBytes },
    { header: 'Unicast In', format: fmtCount },
    { header: 'Unicast Out', format: fmtCount },
    { header: 'Multicast In', format: fmtCount },
    { header: 'Multicast Out', format: fmtCount },
    { header: 'Broadcast In', format: fmtCount },
    { header: 'Broadcast Out', format: fmtCount },
    { header: 'Errors In', format: fmtCount },
    { header: 'Errors Out', format: fmtCount },
    { header: 'Discards In', format: fmtCount },
    { header: 'Discards Out', format: fmtCount },
];

function isApDevice(d) { return (d.type || '').toLowerCase() === 'ap'; }

// Devices shown under the current tab: APs on the "APs" tab, everything else
// (gateways, switches, unknown) on the "Gateways & Switches" tab.
function tabDevices() {
    if (pinnedMac) return lastDevices;
    return lastDevices.filter(d => activeTab === 'aps' ? isApDevice(d) : !isApDevice(d));
}

function renderTabs() {
    if (!tabsEl || pinnedMac) return;
    const hasAps = lastDevices.some(isApDevice);
    const hasInfra = lastDevices.some(d => !isApDevice(d));
    // Only worth splitting when both classes are present. Hidden, not just emptied:
    // a blank .time-range-selector still paints its pill background as a dark dot.
    if (!(hasAps && hasInfra)) { tabsEl.innerHTML = ''; tabsEl.style.display = 'none'; return; }
    tabsEl.style.display = '';
    const tabs = [['infra', 'Gateways & Switches'], ['aps', 'APs']];
    tabsEl.innerHTML = tabs.map(([k, label]) =>
        `<button class="time-btn ${activeTab === k ? 'active' : ''}" data-tab="${k}">${label}</button>`).join('');
    if (!tabsEl._delegated) {
        tabsEl._delegated = true;
        tabsEl.addEventListener('click', (e) => {
            const btn = e.target.closest('button[data-tab]');
            if (!btn || btn.dataset.tab === activeTab) return;
            activeTab = btn.dataset.tab;
            savePrefs();
            rebuildMeta(tabDevices());
            renderTabs();
            renderBadges();
            renderTableNow();
        });
    }
}

// Down, unnamed tunnel/shaping root interfaces (gre0, ifb1, ip6gre0) are noise -
// hide them. Named or up ones (e.g. gre1 = a WAN, ifbeth0 = SQM) still show.
const NOISE_IF = /^(gre|ifb|ip6gre)\d+$/i;

// The PoE column shows only where a device in the tab can source PoE.
function tabHasPoe() {
    return tabDevices().some(d => (d.ports || []).some(p => p.poeWatts != null));
}

function tableColumns(poe) {
    return poe ? [COLUMNS[0], COLUMNS[1], COLUMNS[2], POE_COLUMN, ...COLUMNS.slice(3)] : COLUMNS;
}

// The ports the table can show, before the device page's filters.
function listedPorts(d) {
    return (d.ports || []).filter(p => p.operStatus === 1 || p.friendlyName || !NOISE_IF.test(p.ifName || ''));
}

// A mesh uplink is both the device's uplink and a mesh link, so it lists under either.
const categoriesOf = p => p.isUplink && p.category && p.category !== 'Uplink' ? ['Uplink', p.category] : p.category ? [p.category] : [];

function presentCategories() {
    const counts = {};
    for (const d of lastDevices) for (const p of listedPorts(d)) for (const c of categoriesOf(p)) counts[c] = (counts[c] || 0) + 1;
    return CATEGORY_ORDER.filter(c => counts[c]).map(c => ({ key: c, label: c, count: counts[c] }));
}

// The tab in force. None while the tabs are hidden (a phone, or a device with one category), so a remembered pick
// never hides rows with no control on screen to say so.
function effectiveCategory() {
    if (!portCategory || narrowScreen.matches) return null;
    const present = presentCategories();
    return present.length > 1 && present.some(c => c.key === portCategory) ? portCategory : null;
}

const hexOf = s => (s || '').toLowerCase().replace(/[^0-9a-f]/g, '');

/** A MAC by any part of it, however it is separated, as the client search (ClientSearch.cs) matches one: a separator
    typed has to fall between the MAC's pairs, so "15:a" is not in 92:71:5a. */
function matchesMac(mac, q) {
    if (!mac || !/^[0-9a-f:.\-]+$/.test(q)) return false;
    const hex = hexOf(q);
    if (hex.length < (/[:.\-]/.test(q) ? 2 : 3)) return false;
    const full = hexOf(mac);
    for (let at = full.indexOf(hex); at >= 0; at = full.indexOf(hex, at + 1)) {
        let digits = 0;
        if ([...q].every(c => /[0-9a-f]/.test(c) ? ++digits : (at + digits) % 2 === 0)) return true;
    }
    return false;
}

// Every word in a name, a number whole: "1" is port 1 and eth1, never port 10. A category's own name finds its ports,
// which is how a phone narrows to one.
function matchesPort(p, query) {
    const q = query.trim().toLowerCase();
    if (!q) return true;
    if ((q.length >= 3 || q.includes(' ')) && categoriesOf(p).some(c => c.toLowerCase().startsWith(q))) return true;
    const macs = [p.connectedMac, p.peer?.mac];
    if (macs.some(m => matchesMac(m, q))) return true;
    if (q.includes('.') && (p.connectedIp || '').startsWith(q)) return true;
    const names = [p.ifName, p.friendlyName, p.portNumber != null ? `Port ${p.portNumber}` : null, p.connectedName, p.peer?.name,
        p.lanHealth?.isUplink || p.isUplink ? 'Uplink' : null, p.connectedIp].filter(Boolean).map(s => String(s).toLowerCase());
    const has = (n, w) => /\d$/.test(w) && /^(port )?\d+$/.test(w) ? new RegExp(`(?<!\\d)${w}(?!\\d)`).test(n) : n.includes(w);
    // "port 4" is that port, never also port 5 for being eth4.
    const phrase = q.replace(/\s+/g, ' ');
    return (/^port \d+$/.test(phrase) ? [phrase] : phrase.split(' ')).every(w => names.some(n => has(n, w)));
}

function filteredPorts(d) {
    const ports = listedPorts(d);
    if (!pinnedMac) return ports;
    const category = effectiveCategory();
    return ports.filter(p => (!category || categoriesOf(p).includes(category)) && matchesPort(p, portQuery));
}

function renderPortFilters() {
    if (!filtersEl) return;
    // One port has nothing to search or narrow to.
    filtersEl.style.display = lastDevices.reduce((n, d) => n + listedPorts(d).length, 0) > 1 ? '' : 'none';
    const search = filtersEl.querySelector('.device-status-search');
    const input = search.querySelector('input');
    const clear = search.querySelector('.lt-search-clear');
    const typed = portQuery.trim() !== '';
    if (input.value !== portQuery) input.value = portQuery;
    search.classList.toggle('is-active', typed);
    clear.style.display = typed ? '' : 'none';
    renderFilterTabs(filtersEl.querySelector('.device-type-tabs'), presentCategories(), effectiveCategory(), (key) => {
        portCategory = key;
        savePick(portPickName(), filterUser, key);
        renderPortFilters();
        renderTableNow();
    });
    if (filtersEl._wired) return;
    filtersEl._wired = true;
    const apply = (text) => { portQuery = text; renderPortFilters(); renderTableNow(); };
    input.addEventListener('input', () => apply(input.value));
    input.addEventListener('keydown', e => {
        if (e.key === 'Escape' && input.value) { e.preventDefault(); apply(''); }
    });
    clear.addEventListener('click', () => { apply(''); input.focus(); });
}

// Per device type: Trunk picked on one switch holds on the next, and says nothing about an access point.
const portPickName = () => `ports.${(lastDevices[0]?.type || 'unknown')}`;

function buildRows(poe) {
    const rows = [];
    for (const d of tabDevices()) {
        const vis = visibility[d.mac] !== false;
        for (const p of filteredPorts(d)) {
            rows.push({
                // Row id is the device mac so the name-column click filter (and pills)
                // toggle the whole device; multiple port rows share the same id.
                id: d.mac,
                // The expand state's key: one per port series.
                key: `${d.mac}|${p.ifName}`,
                port: p,
                label: d.name || d.mac,
                color: hashColor(d.name || d.mac),
                visible: vis,
                // The name links out to the device's own page.
                href: window.noDevicePage?.href(d.mac),
                hrefTip: `View ${window.noDevicePage?.name || 'Device Details'}`,
                values: [
                    { html: portCell(p) },
                    scoreValue(p),
                    { html: clientCell(p) },
                    ...(poe ? [p.poeWatts] : []),
                    p.rateInBps, p.rateOutBps,
                    p.bytesIn, p.bytesOut,
                    p.ucastPktsIn, p.ucastPktsOut,
                    p.mcastPktsIn, p.mcastPktsOut,
                    p.bcastPktsIn, p.bcastPktsOut,
                    p.errorsIn, p.errorsOut,
                    p.discardsIn, p.discardsOut,
                ],
            });
        }
    }
    return rows;
}

function rebuildMeta(devices) {
    deviceMeta = devices.map(d => {
        // The map snapshot's name is the console's current one, so it wins over the stored target name.
        const name = nameOverrides[d.mac] || ((d.name && d.name !== d.mac) ? d.name : null) || d.mac;
        // Colour by device name (same determinant as the Device Stats / Network
        // Performance tabs) so a device keeps one colour across the app.
        return { mac: d.mac, name, color: hashColor(d.name || d.mac) };
    });
}

// Release only the tab in view (Gateways & Switches vs APs) from the filter:
// deviceMeta is per-tab, and entries for the other tab's devices are that tab's
// own filter state, kept intact.
function clearTabFilter() {
    for (const d of deviceMeta) delete visibility[d.mac];
    savePrefs();
}

function renderBadges() {
    if (!badgesEl) return;
    if (deviceMeta.length <= 1) { badgesEl.innerHTML = ''; return; }
    badgesEl.innerHTML = deviceMeta.map(d => {
        const vis = visibility[d.mac] !== false;
        return `<button class="wan-filter-badge ${vis ? 'active' : 'inactive'}" data-mac="${escapeHtml(d.mac)}">
            <span class="wan-badge-dot" style="background-color: ${d.color}"></span>
            <span>${escapeHtml(d.name)}</span>
        </button>`;
    }).join('');
    if (!badgesEl._delegated) {
        badgesEl._delegated = true;
        badgesEl.addEventListener('click', (e) => {
            const btn = e.target.closest('button[data-mac]');
            if (!btn) return;
            const mac = btn.dataset.mac;
            if (e.ctrlKey || e.metaKey) {
                visibility[mac] = visibility[mac] === false ? undefined : false;
            } else {
                const allVis = deviceMeta.every(d => visibility[d.mac] !== false);
                const onlyThis = visibility[mac] !== false
                    && deviceMeta.filter(d => d.mac !== mac).every(d => visibility[d.mac] === false);
                if (onlyThis) for (const d of deviceMeta) delete visibility[d.mac];
                else if (allVis) deviceMeta.forEach(d => visibility[d.mac] = d.mac === mac);
                else visibility[mac] = visibility[mac] === false;
            }
            savePrefs();
            renderBadges();
            renderTableNow(false);
        });
    }

    // Last: the chip rebuild above wipes the row, so the reset is re-added after it.
    // Tab-scoped on both sides (deviceMeta holds only the tab in view): a filter
    // parked on the other tab neither summons the control here nor is cleared by it.
    renderFilterReset(badgesEl, deviceMeta.some(d => visibility[d.mac] === false),
        () => { clearTabFilter(); renderBadges(); renderTableNow(); }, 'Clear filter');
}

function renderTableNow(showAll) {
    if (!tableEl) return;
    // The LAN Health tile's uplink row shows whatever the filters say, for this visit: the saved tab stays saved.
    if (openUplinkPending && lastDevices.some(d => listedPorts(d).some(p => p.lanHealth?.isUplink))
        && !lastDevices.some(d => filteredPorts(d).some(p => p.lanHealth?.isUplink))) {
        portQuery = '';
        portCategory = null;
        renderPortFilters();
    }
    const poe = tabHasPoe();
    const rows = buildRows(poe);
    // When a single device is in view, the Device column is redundant - drop it on
    // mobile (the CSS does the hiding; all other columns stay). The flag goes on the
    // container, not the table element, so the table's class stays exactly
    // "port-stats-table" and keeps matching the [class$="-stats-table"] scrollbar style.
    const visibleDevices = tabDevices().filter(d => visibility[d.mac] !== false).length;
    // Pinned, the table has no Device column at all, so nothing to hide.
    if (container) container.classList.toggle('port-stats-1dev', !pinnedMac && visibleDevices <= 1);
    if (rows.length === 0) {
        const filtered = pinnedMac && lastDevices.some(d => listedPorts(d).length);
        tableEl.innerHTML = filtered ? '<div class="empty-state"><p>No ports match.</p></div>'
            : pinnedMac ? `<div class="empty-state"><p>${currentAt ? 'No port statistics at this time.' : 'No port statistics yet.'}</p></div>` : '';
        syncTopScrollbar();
        return;
    }
    if (openUplinkPending) {
        const up = rows.find(r => r.port?.lanHealth?.isUplink);
        if (up) {
            openUplinkPending = false;
            (tableEl._expanded || (tableEl._expanded = new Set())).add(up.key);
        }
    }
    renderTable(tableEl, container, {
        nameHeader: 'Device', title: '', rows, columns: tableColumns(poe), showAllRows: showAll,
        nameColumn: !pinnedMac,
        detail: r => portDetail(r.port),
        // Clicking a device name in the table filters that device, mirroring the pills.
        filter: {
            meta: () => deviceMeta,
            key: 'mac',
            visibility: () => visibility,
            resetVisibility: clearTabFilter,
            // This one filters device cards, not chart series, so the clear says so.
            resetLabel: 'Clear filter',
            // Hide filtered devices entirely (showAllRows=false), not grey them out,
            // matching the pill behaviour; re-enable via the pills.
            onChanged: () => { savePrefs(); renderBadges(); renderTableNow(false); },
        },
    });
    syncTopScrollbar();
}

// The .table-responsive is re-created on every render, so the bar is tied to the new one each time.
function syncTopScrollbar() {
    syncTopScroll(topScrollEl, tableEl && tableEl.querySelector('.table-responsive'));
}

function renderLegend() {
    if (!legendEl || legendEl._rendered) return;
    legendEl.innerHTML = SPEED_STEPS.map(([, cls, label]) =>
        `<span class="port-speed-key"><span class="port-speed-swatch port-speed-${cls}"></span>${label}</span>`).join('');
    legendEl._rendered = true;
}

function updateCardVisibility() {
    if (!container) return;
    // Pinned, the card is its tab's only one: hidden, it left the tab blank.
    container.style.display = pinnedMac || lastDevices.length > 0 ? '' : 'none';
}

async function fetchData() {
    if (fetchController) fetchController.abort();
    fetchController = new AbortController();
    const params = new URLSearchParams();
    if (currentAt) params.set('at', currentAt);
    if (pinnedMac) params.set('macs', pinnedMac);
    try {
        const resp = await fetch(`/api/monitoring/port-stats?${params.toString()}`, { signal: fetchController.signal });
        if (!resp.ok) return null;
        return await resp.json();
    } catch {
        return null;
    }
}

// A persisted filter that hides EVERY device of a tab is degenerate - typically it
// isolated a device that no longer exists - and below two devices the chip row never
// renders, so there is no way out of it in the UI. Disregard it once, at first data
// arrival: mid-session an all-hidden tab can be a deliberate ctrl-click state, and the
// live poll must not yank it away. Only this site's devices are touched - the storage
// key is origin-wide, and another site's saved filter is not ours to prune.
function dropDegenerateFilter() {
    for (const isAps of [false, true]) {
        const devs = lastDevices.filter(d => isApDevice(d) === isAps);
        if (devs.length && devs.every(d => visibility[d.mac] === false)) {
            for (const d of devs) delete visibility[d.mac];
            savePrefs();
        }
    }
}

// Not on Live View: the map's playback seeks the table many times a minute.
const busy = createBusy(() => [pinnedMac ? container : null]);
function loadAndRender(asked = false) { return busy.track(loadAndRenderCore(), asked); }

async function loadAndRenderCore() {
    const asked = currentAt;
    let data = await fetchData();
    // A moment that failed to load must not leave another moment's ports under its time. One replaced by a newer load is left to it.
    if (!data && pinnedMac && asked && asked === currentAt && !fetchController.signal.aborted) data = { devices: [] };
    if (!data) return;
    lastDevices = data.devices || [];
    if (!sanitized) { sanitized = true; dropDegenerateFilter(); }
    rebuildMeta(tabDevices());
    if (pendingSelect) {
        const match = deviceMeta.find(d => d.mac.toLowerCase() === pendingSelect.toLowerCase());
        if (match) deviceMeta.forEach(d => visibility[d.mac] = d.mac === match.mac);
        pendingSelect = null;
    }
    updateCardVisibility();
    if (pendingScroll && lastDevices.length > 0) {
        pendingScroll = false;
        requestAnimationFrame(() => container?.scrollIntoView({ behavior: 'smooth', block: 'start' }));
    }
    // Read once the device's type is known; a pick made since is already in portCategory.
    if (pinnedMac && !pickLoaded && lastDevices.length) { pickLoaded = true; portCategory = loadPick(portPickName(), filterUser); }
    renderTabs();
    renderPortFilters();
    renderBadges();
    renderTableWhenFree();
}

// A tick waits while the pointer rests on a tooltip in the table: the re-render replaces that element and closes
// its tooltip. It renders when the pointer leaves. Not on touch, where :hover sticks after a tap.
let heldRender = false;
function renderTableWhenFree() {
    // A row opening or closing finishes first: the re-render would rebuild it mid-animation.
    if (expandBusy(tableEl)) { setTimeout(renderTableWhenFree, 340); return; }
    const hovered = !IS_TOUCH && tableEl ? tableEl.querySelector('[data-tooltip]:hover') : null;
    if (!hovered) { heldRender = false; renderTableNow(); return; }
    if (heldRender) return;
    heldRender = true;
    hovered.addEventListener('mouseleave', () => {
        if (!heldRender) return;
        heldRender = false;
        renderTableNow();
    }, { once: true });
}

function startPoll() {
    stopPoll();
    if (currentAt) return;            // historic playback: no polling
    if (paused) return;               // timeline paused on the live edge
    // Poll whenever live on the tab (live reads the in-memory cache, so this is
    // cheap). No viewport gating - a display:none card while the cache is cold must
    // keep polling so it recovers once data arrives, instead of dead-loading.
    pollTimer = setInterval(() => loadAndRender(), LIVE_POLL_MS);
}
function stopPoll() { if (pollTimer) { clearInterval(pollTimer); pollTimer = null; } }

const api = {
    seekTime(isoTimestamp) {
        currentAt = isoTimestamp || null;
        if (currentAt) {
            stopPoll();
            clearTimeout(seekDebounce);
            seekDebounce = setTimeout(() => loadAndRender(true), 200);
        } else {
            // Back at the live edge: refresh + resume polling unless paused.
            loadAndRender(true);
            startPoll();
        }
    },
    // Timeline paused/resumed on the live edge (mirrors the WAN live chart). Historic
    // scrubbing is handled by seekTime; pause only gates live auto-refresh.
    pause() {
        paused = true;
        stopPoll();
    },
    resume() {
        paused = false;
        if (!currentAt) { loadAndRender(); startPoll(); }
    },
    // A jump to one device (map double-click, Dashboard or LAN Health hand-off) is for this visit, as Device
    // Stats' is: the user's saved filter and tab stay saved and return next time. A chip they change saves.
    selectDevice(mac) {
        if (!mac) return;
        // Map double-click only fires for switches/gateways, so land on that tab.
        activeTab = 'infra';
        rebuildMeta(tabDevices());
        renderTabs();
        const match = deviceMeta.find(d => d.mac.toLowerCase() === mac.toLowerCase());
        if (match) {
            deviceMeta.forEach(d => visibility[d.mac] = d.mac === match.mac);
            renderBadges();
            renderTableNow();
        } else {
            pendingSelect = mac;
            loadAndRender();
        }
        if (typeof opts.onDeviceSelected === 'function') opts.onDeviceSelected(mac);
    },
    // The device page: a click on a moment that lands on this card.
    showMoment(ms) { timeline?.seekTo(ms); },
    // The device page: opens the uplink row, now or when the rows arrive.
    openUplink() {
        openUplinkPending = true;
        if (lastDevices.length) renderTableNow();
    },
    updateDeviceMeta(meta) {
        if (!Array.isArray(meta)) return;
        for (const d of meta) if (d && d.mac && d.name) nameOverrides[d.mac] = d.name;
        rebuildMeta(tabDevices());
        renderBadges();
    },
    unmount() {
        stopPoll();
        busy.clear();
        clearTimeout(seekDebounce);
        if (fetchController) fetchController.abort();
        if (window.__portStatsTable === api) window.__portStatsTable = null;
        container = badgesEl = tableEl = tabsEl = topScrollEl = null;
        lastDevices = [];
        deviceMeta = [];
        visibility = {};
        pinnedMac = null;
        timeline?.destroy();
        timeline = null;
        openUplinkPending = false;
        narrowScreen.removeEventListener('change', onFilterResize);
        filtersEl = null;
        portQuery = '';
        portCategory = null;
        pickLoaded = false;
    },
};

/**
 * Mounts the table. mountOpts.pin names the device page's one device: only its ports, no device tabs, chips, or name
 * column, its own header filters (mountOpts.user keys their memory), and no map hand-off (the page has no map).
 */
export function mount(el, mountOpts = {}) {
    container = typeof el === 'string' ? document.getElementById(el) : el;
    if (!container) return;
    opts = mountOpts;
    pinnedMac = mountOpts.pin || null;
    if (pinnedMac) {
        visibility = {};
        badgesEl = null;
        tableEl = container.querySelector('#port-stats-table');
        legendEl = container.querySelector('#port-stats-legend');
        topScrollEl = container.querySelector('#port-stats-scroll-top');
        tabsEl = null;
        filtersEl = container.querySelector('#port-stats-filters');
        filterUser = mountOpts.user || '';
        portQuery = '';
        portCategory = null;
        pickLoaded = false;
        // The tabs come and go at this width, and the pick with them.
        narrowScreen.addEventListener('change', onFilterResize);
        renderLegend();
        currentAt = null;
        paused = false;
        sanitized = true;
        // The device page has no map, so nothing else claims this handle: its LAN Health tile opens the uplink row through it.
        window.__portStatsTable = api;
        timeline?.destroy();
        timeline = createTimeline(container.querySelector('#port-stats-timeline'), {
            badge: container.querySelector('#port-stats-mode'),
            storageKey: 'portStats.timelineRange',
            onPause: () => api.pause(),
            onResume: () => api.resume(),
            onSeek: (at, playing) => {
                currentAt = at ? at.toISOString() : null;
                const load = loadAndRender(!playing);
                startPoll();
                return load;
            },
        });
        loadAndRender('now');
        startPoll();
        return;
    }
    loadPrefs();
    badgesEl = container.querySelector('#port-stats-filter-badges') || container.querySelector('.health-filter-badges');
    tableEl = container.querySelector('#port-stats-table');
    tabsEl = container.querySelector('#port-stats-tabs');
    legendEl = container.querySelector('#port-stats-legend');
    topScrollEl = container.querySelector('#port-stats-scroll-top');
    renderLegend();
    if (Array.isArray(mountOpts.deviceMeta)) {
        for (const d of mountOpts.deviceMeta) if (d && d.mac && d.name) nameOverrides[d.mac] = d.name;
    }
    // Playback state is module-level and outlives unmount; a paused or historic
    // state left by a previous session would silently block startPoll() below.
    currentAt = null;
    paused = false;
    sanitized = false;
    window.__portStatsTable = api;
    // A ?device= link names the device in the URL, so it also works from a notification.
    let handoff = mountOpts.device || null;
    try {
        handoff = handoff || sessionStorage.getItem(HANDOFF_KEY);
        sessionStorage.removeItem(HANDOFF_KEY);
    } catch (e) { console.debug('[port-stats-table] session storage unavailable', e); }
    if (handoff) {
        pendingScroll = true;
        api.selectDevice(handoff);   // loads, isolates the device, and scrolls once data is in
    } else {
        loadAndRender();
    }
    startPoll();

    // Converge to the 3D map's (the playback authority's) current state - the
    // seek/pause push from Blazor can race this mount and be lost (see the
    // matching pull in wan-live-chart.js).
    const mapInst = window.__lanFlowMap?.getInstance?.();
    if (mapInst && mapInst._mode === 'historic') {
        const at = mapInst._pendingScrubAt ?? mapInst._historicAt;
        if (at) api.seekTime(at.toISOString());
    } else if (mapInst && mapInst._paused) {
        api.pause();
    }
}

export const seekTime = (...a) => api.seekTime(...a);
export const selectDevice = (...a) => api.selectDevice(...a);
export const updateDeviceMeta = (...a) => api.updateDeviceMeta(...a);
export const unmount = () => api.unmount();
