// TODO: Extract time-range controls (presets, shift arrows, custom range popover,
// filter badges, poll interval scaling) into a shared module so latency-charts,
// device-health-charts, and future chart sets share one implementation.
import ApexCharts from '/_content/Blazor-ApexCharts/js/apexcharts.esm.js';
import { computeStats, renderStatsTable as renderTable } from './chart-stats.js?v=16';
import { valueSortedTooltip, tooltipHeld, alignedPoints } from './chart-tooltip.js?v=22';
import { renderFilterReset, isFiltered, attachSeriesFocus, FILTER_RESET_SVG } from './chart-filter.js?v=7';
import { createMarkLayer, EVENT_GLYPH } from './chart-event-marks.js?v=17';
import { createAxisDateCaption } from './chart-axis-date.js?v=7';
import { syncIdentity, extentsOf, spanTo } from './chart-sync.js?v=9';
import { awaitContainer } from './chart-mount.js?v=1';
import { loadWindowHours, saveWindowHours, markActiveRange, syncForwardArrow, shiftDelta } from './chart-window.js?v=4';
import { downloadColor, uploadColor, bandColor, eventColor } from './chart-colors.js?v=3';
import { formatBps, formatBpsAxis, yAxisLabels } from './chart-format.js?v=4';
import { createEvenAxes } from './chart-even-axes.js?v=2';
import { createReveal } from './chart-reveal.js?v=1';
import { createBusy } from './chart-busy.js?v=1';
import { pressChip } from './chart-chip-press.js?v=1';
import { createZoomReset } from './chart-zoom-reset.js?v=4';
import { syncTopScroll } from './table-top-scroll.js?v=3';
import { loadPick, savePick, renderTabs as renderFilterTabs, renderDeviceChips } from './card-filter.js?v=2';

// Storage scope for the remembered time window: Device Stats, or the device page, which keeps its own.
const WINDOW_TAB = 'device-health';
const PINNED_WINDOW_TAB = 'device-page';
// The device page's one device (its MAC), or null on Device Stats, where every device charts.
let pinnedDevice = null;
// The device page's chart group tabs. Each chart card names its group (data-health-group); the pick is kept per user.
const HEALTH_GROUPS = [['resources', 'Resources'], ['thermal', 'Thermal'], ['network', 'Network'], ['custom', 'Custom']];
const HEALTH_PICK = 'health';
let healthGroup = null;
// The page's tab this card is on: its Wi-Fi charts alone, or every other group.
let wifiView = false;
let filterUser = '';
function windowTab() { return pinnedDevice ? PINNED_WINDOW_TAB : WINDOW_TAB; }

// A device answers SNMP but can still miss a single field on a poll - a temperature or
// memory OID that times out is written as no value rather than a zero, so the row arrives
// with that one field absent. Measured over 24h these holes are 30-210s (98% of intervals
// are the normal 30s cadence, nothing beyond 310s), so 5 minutes spans every one of them
// with headroom while leaving a genuine outage broken.
const GAP_BRIDGE_MS = 5 * 60 * 1000;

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
// The device page charts one device, so there the color names the reading: a stat tile's chart takes the tile's
// color (StatTileSparkline.Tint), and the rest take colors no tile uses.
const READING_COLORS = { temp: '#f59e0b', cpu: '#3b82f6', mem: '#a78bfa', fan: '#2ba89a', rtt: '#d946ef', loss: '#ef4444', clients: '#10b981' };
const CUSTOM_COLORS = ['#06b6d4', '#f472b6', '#84cc16', '#eab308'];
function customColor(field) {
    const at = [...(lastData?.customFields || []), ...(lastData?.healthChecks || [])].findIndex(def => def.fieldName === field);
    return CUSTOM_COLORS[Math.max(0, at) % CUSTOM_COLORS.length];
}
/** A device's line: its reading's color on the device page, the device's own where several devices share a chart. */
function lineColor(d, field) {
    return pinnedDevice ? READING_COLORS[field] || customColor(field) : hashColor(d.name);
}
const _esc = document.createElement('span');
function escapeHtml(s) { _esc.textContent = s ?? ''; return _esc.innerHTML; }

const POLL_INTERVALS = { 0: 5000, 1: 5000, 6: 10000, 24: 15000, 168: 30000, 720: 30000 };
// Device Stats on 24h, slower on purpose: every device's day of points comes with each poll, and a new one only every 5 minutes.
const ALL_DEVICES_DAY_POLL = 60000;
const pollInterval = () => (!pinnedDevice && currentRangeHours === 24 ? ALL_DEVICES_DAY_POLL : POLL_INTERVALS[currentRangeHours] || 30000);
const RANGE_MS = { 0: 15*60000, 1: 3600000, 6: 6*3600000, 24: 86400000, 168: 7*86400000, 720: 30*86400000 };

let tempChart = null;
let cpuChart = null;
let memChart = null;
let fanChart = null;
// The site's summed WAN download and upload, shown only while the gateway is the one device
// selected. Built when it appears and destroyed when it goes: ApexCharts sizes itself to its
// container, and a hidden card has no width to size to.
let wanChart = null;
let wanChartRendering = null;
// Each AP's radio temperatures, shown only while every device on screen is an access point.
// Built and destroyed on the same terms as the WAN chart.
let radioChart = null;
let radioChartRendering = null;
// Bumped by every mount and unmount, so a render that outlived its mount discards its chart
// instead of adopting it into the next one.
let mountGen = 0;
let customCharts = {};
let customFieldDefs = [];
// Health check charts, keyed by the check's Influx field. Below the custom OID ones; each carries
// a dashed threshold line as its own series so the mark layer's annotation updates never touch it.
let checkCharts = {};
let checkDefs = [];
const THRESHOLD_COLOR = '#9ca3af';
let pollTimer = null;
let currentRangeHours = 1;
let windowOffset = 0;
let isCustomRange = false;
let customFrom = null;
let customTo = null;
let containerId = null;
let fetchController = null;
let deviceMeta = [];
let visibility = {};
// The type tab and search beside the time controls (the Dashboard Device Status filters) pick the
// category; the chips and the stats table list only its devices, and select among them. filterMatch
// is null with no filter in force, else each device's mac mapped to whether it is in the category.
let filterType = null;
let filterQuery = '';
let filterMatch = null;
// Each keystroke would redraw every chart; the search applies once typing pauses.
const FILTER_DEBOUNCE_MS = 250;
let filterTimer = null;

// In the category the filters picked (every device with none in force).
function inFilter(mac) {
    return !filterMatch || filterMatch[mac] === true;
}

// On screen: in the category and not switched off on its chip.
function isShown(mac) {
    return inFilter(mac) && visibility[mac] !== false;
}

// The devices the chips and the stats table list.
function candidateMeta() {
    return deviceMeta.filter(d => inFilter(d.mac));
}

// The visibility map with the category applied, for the consumers that take a map.
function effectiveVisibility() {
    const vis = {};
    for (const d of deviceMeta) if (!isShown(d.mac)) vis[d.mac] = false;
    return vis;
}
let visibilityObserver = null;
let isInViewport = true;
let lastData = null;
let lastEvents = [];
let chartEls = {};
let markResizeTimer = null;

// Every chart this tab stacks shares one group - see chart-sync.js.
const SYNC_GROUP = 'device-health';
let groupExtents = null;
// The group's extents on every chart, so ApexCharts passes the hover between them - see spanTo.
function padFirst(series) {
    return spanTo(series, groupExtents);
}

// The device page's Wi-Fi charts hover together and apart from Health's, which stay drawn behind them out of view.
const WIFI_SYNC_GROUP = 'device-wifi';

// What each chart last drew. On the device page one with nothing new and its width unchanged is left as it is: each redraw
// costs a phone about a tenth of a second, and a tab change asks for all of them. Device Stats draws every time.
let drawn = new WeakMap();
const drawKeys = (series, stroke) => ({ series: JSON.stringify(series), stroke: JSON.stringify(stroke) });

function redraw(chart, el, series, stroke = null) {
    const was = pinnedDevice ? drawn.get(chart) : null;
    const now = pinnedDevice ? drawKeys(series, stroke) : null;
    if (was && was.series === now.series && was.stroke === now.stroke
        && Math.abs(chart.w.globals.svgWidth - (el?.clientWidth ?? -9)) <= 1) return;
    if (now) drawn.set(chart, now);
    // Everything a new window changes goes in one update. Never one each for the date caption, the data, and the marks:
    // every update redraws the whole chart, so a range change drew each chart three times.
    const title = axisDate.pending(chart);
    const annotations = markLayer.pending(chart, el, lastEvents, effectiveVisibility(), groupExtents);
    const options = {
        // Dashes go by series order, so they follow every filter.
        ...(stroke && (!was || was.stroke !== now.stroke) ? { stroke } : {}),
        ...(title ? { xaxis: { title } } : {}),
        ...(annotations ? { annotations } : {}),
    };
    if (Object.keys(options).length) chart.updateOptions({ ...options, series }, false, false, false);
    else chart.updateSeries(series, false);
}

// Builds a chart with its event marks in the first draw. The device page only: Device Stats marks its charts after.
async function buildChart(el, options, series, stroke = null) {
    const opts = { ...options, ...(stroke ? { stroke } : {}), series };
    const marks = pinnedDevice ? markLayer.initial(lastEvents, effectiveVisibility(), opts) : null;
    // Taken before the draw: ApexCharts writes to the series it is given.
    const keys = pinnedDevice ? drawKeys(series, stroke) : null;
    const chart = new ApexCharts(el, marks ? { ...opts, annotations: marks.annotations } : opts);
    await chart.render();
    marks?.drawn(chart);
    if (keys) drawn.set(chart, keys);
    return chart;
}

// The stacked plots share one left edge on a desktop: see chart-even-axes.js.
const scheduleEvenAxes = createEvenAxes(() => document.getElementById(containerId));

function baseOpts(height, yFormatter, extra, group = SYNC_GROUP) {
    return {
        chart: {
            // Pinned, the padding given back below goes from the height too, so the plot keeps its size and only the gaps close.
            type: 'line', height: pinnedDevice ? height - 18 : height,
            // Pinned to one device, a tooltip is at most three rows (its radios), so the room kept under each chart for a
            // tall multi-device tooltip goes; Device Stats keeps it.
            ...(pinnedDevice ? { parentHeightOffset: 0 } : {}),
            ...syncIdentity(group),
            background: 'transparent',
            toolbar: { show: false },
            zoom: { enabled: !matchMedia('(pointer:coarse)').matches, type: 'x', allowMouseWheelZoom: false },
            events: {
                beforeZoom: (ctx, opts) => applyDragZoom(opts?.xaxis),
                mounted: scheduleEvenAxes, updated: scheduleEvenAxes,
            },
            animations: { enabled: false },
        },
        stroke: { curve: 'smooth', width: 2 },
        // Stays 0: the library's hover markers are the flaky ones, and any non-zero size puts
        // a permanent dot on every sample. valueSortedTooltip draws the hover dots instead.
        markers: { size: 0 },
        dataLabels: { enabled: false },
        xaxis: {
            type: 'datetime',
            labels: noTime.timeAxisLabels({ style: { colors: '#9ca3af' } }),
            title: axisDate.option(),
        },
        yaxis: {
            min: 0,
            labels: yAxisLabels(yFormatter),
        },
        // Pinned, the grid gives back Apex's top and bottom padding too: these charts stack, and that padding only spaces them.
        grid: { borderColor: '#374151', strokeDashArray: 3, padding: { left: 0, ...(pinnedDevice ? { top: -12, right: 10, bottom: -6 } : {}) } },
        legend: { show: false },
        tooltip: { theme: 'dark', shared: true, x: { formatter: noTime.chartTooltipFormatter() }, custom: valueSortedTooltip },
        noData: { text: 'No data in this time range', style: { color: '#64748b' } },
        ...extra,
    };
}


function windowParams() {
    let params = '';
    if (isCustomRange && customFrom && customTo) {
        params = `from=${customFrom.toISOString()}&to=${customTo.toISOString()}`;
    } else if (windowOffset !== 0) {
        const now = Date.now();
        const rangeMs = RANGE_MS[currentRangeHours] || 3600000;
        const to = new Date(now + windowOffset);
        const from = new Date(to.getTime() - rangeMs);
        params = `from=${from.toISOString()}&to=${to.toISOString()}`;
    } else {
        params = `rangeHours=${currentRangeHours}`;
    }
    return params;
}

function buildQueryParams() {
    let params = windowParams();
    if (pinnedDevice) params += '&device=' + encodeURIComponent(pinnedDevice);
    // Asked for only when it will be drawn, so the other selections cost no WAN query. Pinned, the first load
    // knows nothing of the device yet, so it asks for both and the endpoint answers only what applies.
    if (gatewaySolo() || (pinnedDevice && !lastData)) params += '&wanThroughput=true';
    if (radiosOnly() || (pinnedDevice && !lastData)) params += '&radioTemps=true';
    return params;
}

// True when every device on screen has Wi-Fi radios (an access point, or a gateway with built-in
// Wi-Fi), which is when Radio Temperatures shows.
function radiosOnly() {
    const shown = deviceMeta.filter(d => isShown(d.mac));
    return shown.length > 0 && shown.every(d => d.hasRadios);
}

const RADIO_BANDS = [['2g', '2.4 GHz'], ['5g', '5 GHz'], ['6g', '6 GHz']];
// With several APs each keeps its device color, and the band reads from the dash instead.
const RADIO_DASH = { '2g': 2, '5g': 0, '6g': 6 };

// ── Wi-Fi charts (the device page) ──────────────────────────────────────────
// The console's own history per radio, read on its own: a slow console never holds back the charts beside it.
// Percentages are fixed at 0-100 on purpose, as Wi-Fi Optimizer - Metrics: a height means the same on every AP and range.
const WIFI_CHARTS = [
    { key: 'airtime', unit: '%', top: 100 },
    { key: 'interference', unit: '%', top: 100 },
    { key: 'retries', unit: '%', top: 100 },
    { key: 'clients', unit: '', floor: 5 },
];
// The console adds a point every 5 minutes at its finest, so asking on every poll would only load it.
const WIFI_REFRESH_MS = 60000;
// How long a redraw waits for the console before it draws without the Wi-Fi charts.
const WIFI_WAIT_MS = 3000;
let hasWifi = false;
let wifiMetrics = null;
let wifiFor = '';
let wifiAt = 0;
let wifiController = null;
let loadSeq = 0;

// ── Mesh link charts (the device page) ──────────────────────────────────────
// Two per link, link speed and signal: the band's color, solid for what the parent sends (↓) and dashed for what the
// child sends (↑), as the link's row above reads them. A signal is the other end's reading of it.
const MESH_CHARTS = [
    { kind: 'speed', title: 'Speed' },
    { kind: 'signal', title: 'Signal' },
];
let meshLinks = null;
let meshFor = '';
let meshAt = 0;
let meshController = null;

async function loadMesh() {
    if (!pinnedDevice) return;
    const params = windowParams();
    if (params === meshFor && Date.now() - meshAt < WIFI_REFRESH_MS) return;
    if (params !== meshFor) meshLinks = null;
    meshFor = params;
    meshAt = Date.now();
    meshController?.abort();
    const controller = meshController = new AbortController();
    try {
        const resp = await fetch(`/api/monitoring/devices/${encodeURIComponent(pinnedDevice)}/mesh-metrics?${params}`, { signal: controller.signal });
        if (!resp.ok || controller.signal.aborted) return;
        const data = await resp.json();
        if (meshController === controller) meshLinks = data.links || null;
    } catch { /* the last lines of this window stay, and the next refresh asks again */ }
}

const meshKey = (id, kind) => `mesh:${kind}:${id}`;
const meshLines = (id, kind) => (meshLinks?.find(l => l.id === id)?.lines || []).filter(l => hasValue(l[kind]));

function meshSeries(id, kind) {
    const lines = meshLines(id, kind);
    if (!lines.length) return null;
    return lines.filter(l => !l.band || isBandShown(l.band)).map(l => ({
        name: `${RADIO_BANDS.find(([b]) => b === l.band)?.[1] || ''} ${l.up ? '↑' : '↓'}`.trim(),
        color: l.band ? bandColor(l.band) : '#9ca3af',
        data: alignedPoints(l[kind], p => p.value, 'time', GAP_BRIDGE_MS),
    }));
}

const meshStroke = series => ({ curve: 'smooth', width: 2, dashArray: series.map(s => (s.name.endsWith('↑') ? 5 : 0)) });

function syncMeshCharts() {
    const host = document.getElementById(containerId)?.querySelector('.health-mesh-charts');
    if (!host) return;
    const wanted = (meshLinks || []).flatMap(link => MESH_CHARTS.map(c => ({ link, ...c, key: meshKey(link.id, c.kind) })));
    for (const { link, kind, title, key } of wanted) {
        optionalCharts[key] ??= { chart: null, rendering: null };
        if (host.querySelector(`[data-mesh-chart="${CSS.escape(key)}"]`)) continue;
        const card = document.createElement('div');
        card.className = 'chart-card';
        card.dataset.meshChart = key;
        card.dataset.meshLink = link.id;
        card.dataset.meshKind = kind;
        card.style.display = 'none';
        card.innerHTML = `<div class="chart-header"><h3 class="chart-title">${link.uplink ? 'Mesh Uplink' : 'Mesh Link'} ${title}<span class="mesh-chart-peer"></span></h3>`
            + `<span class="mesh-chart-key"><span><i></i>↓</span><span><i class="up"></i>↑</span></span><span class="chart-band-chips"></span></div><div class="health-mesh-chart"></div>`;
        host.appendChild(card);
    }
    // Every card, not only this window's: a link with no data in it hides.
    for (const card of host.children) {
        const { meshChart: key, meshLink: id, meshKind: kind } = card.dataset;
        const link = meshLinks?.find(l => l.id === id);
        if (link) {
            card.querySelector('.mesh-chart-peer').textContent = link.uplink ? link.parent : link.child;
            const [down, up] = card.querySelectorAll('.mesh-chart-key > span');
            down.dataset.tooltip = kind === 'speed' ? `${link.parent} to ${link.child}` : `${link.parent}, as ${link.child} hears it`;
            up.dataset.tooltip = kind === 'speed' ? `${link.child} to ${link.parent}` : `${link.child}, as ${link.parent} hears it`;
        }
        const speed = kind === 'speed', sel = `[data-mesh-chart="${CSS.escape(key)}"]`;
        syncOptionalChart(key, sel, `${sel} .health-mesh-chart`, () => meshSeries(id, kind), () => ({
            ...baseOpts(200, null, {
                yaxis: {
                    // A signal has no zero to start from: its own range, to the 5 dB around it.
                    ...(speed ? { min: 0 } : { min: v => Math.floor((v - 2) / 5) * 5, max: v => Math.ceil((v + 2) / 5) * 5 }),
                    labels: yAxisLabels(v => v == null ? '' : speed ? formatBpsAxis(v) : v.toFixed(0) + ' dBm'),
                },
                tooltip: {
                    theme: 'dark', shared: true, x: { formatter: noTime.chartTooltipFormatter() },
                    custom: ctx => valueSortedTooltip(ctx, { format: speed ? formatBps : v => `${v.toFixed(0)} dBm` }),
                },
            }, WIFI_SYNC_GROUP),
            colors: PALETTE,
        }), 'wifi', meshStroke);
    }
}

async function loadWifi() {
    if (!hasWifi) return;
    const params = windowParams();
    if (params === wifiFor && Date.now() - wifiAt < WIFI_REFRESH_MS) return;
    // Another window's lines never stay up under the new one's axis.
    if (params !== wifiFor) wifiMetrics = null;
    wifiFor = params;
    wifiAt = Date.now();
    wifiController?.abort();
    const controller = wifiController = new AbortController();
    try {
        const resp = await fetch(`/api/monitoring/devices/${encodeURIComponent(pinnedDevice)}/wifi-metrics?${params}`, { signal: controller.signal });
        if (!resp.ok || controller.signal.aborted) return;
        const data = await resp.json();
        if (wifiController === controller) wifiMetrics = data.metrics || null;
    } catch { /* the last lines of this window stay, and the next refresh asks again */ }
}

// The bands the chips switched off, for every chart with a line per band: { '2g': false }.
let bandsShown = {};
const isBandShown = band => !pinnedDevice || bandsShown[band] !== false;

const hasWifiMetric = key => Object.keys(wifiMetrics?.[key] || {}).length > 0;

// Null with no data, so the card hides. Empty with every band switched off: the card stays, with its chips.
function wifiSeries(key) {
    if (!hasWifiMetric(key)) return null;
    return RADIO_BANDS.filter(([band]) => wifiMetrics[key][band] && isBandShown(band))
        .map(([band, label]) => ({ name: label, color: bandColor(band), data: pointsOf(wifiMetrics[key][band]) }));
}

function syncWifiChart({ key, unit, floor, top }) {
    const digits = unit ? 1 : 0;
    return syncOptionalChart(`wifi-${key}`, `[data-wifi-metric="${key}"]`, `.health-wifi-${key}-chart`, () => wifiSeries(key), () => ({
        ...baseOpts(200, null, {
            yaxis: {
                min: 0, max: top ?? (v => Math.max(v * 1.1, floor)),
                labels: yAxisLabels(v => v != null ? v.toFixed(0) + unit : ''),
            },
            tooltip: {
                theme: 'dark', shared: true, x: { formatter: noTime.chartTooltipFormatter() },
                custom: ctx => valueSortedTooltip(ctx, { format: v => v.toFixed(digits) + unit }),
            },
            ...(key === 'clients' ? { stroke: { curve: 'stepline', width: 2 } } : {}),
        }, WIFI_SYNC_GROUP),
        colors: PALETTE,
    }), 'wifi');
}

// A chart's own bands as chips in its header: the legend and the filter, one filter for all of them.
function bandsOf(card) {
    if (card.dataset.meshLink) {
        const bands = new Set(meshLines(card.dataset.meshLink, card.dataset.meshKind).map(l => l.band));
        return RADIO_BANDS.filter(([band]) => bands.has(band));
    }
    const key = card.dataset.wifiMetric;
    const lines = key ? wifiMetrics?.[key] : (lastData?.devices || []).find(d => d.hasRadios)?.radios;
    return RADIO_BANDS.filter(([band]) => lines?.[band]?.length);
}

const chartedBands = () => {
    const cards = [...document.getElementById(containerId).querySelectorAll('.chart-band-chips')].map(row => row.closest('.chart-card'));
    return [...new Set(cards.flatMap(card => bandsOf(card).map(([b]) => b)))];
};

function onBandChip(band, single, bands) {
    // Every band any chart has, never only this chart's: a mesh chart has no 2.4 GHz chip, and it would stay on in the rest.
    bandsShown = pressChip(bandsShown, band, single, bands, chartedBands());
    redrawBands();
}

function redrawBands() {
    // The mesh charts first: their cards are built here, and the chips go in them.
    syncMeshCharts();
    renderBandChips(document.getElementById(containerId));
    WIFI_CHARTS.forEach(syncWifiChart);
    syncRadioChart();
    applyAnnotations();
}

function renderBandChips(container) {
    if (!pinnedDevice || !container) return;
    container.querySelectorAll('.chart-band-chips').forEach(row => {
        const card = row.closest('.chart-card');
        const bands = bandsOf(card);
        const reset = isFiltered(bandsShown)
            ? `<button type="button" class="wan-filter-reset" aria-label="Clear series filter" data-tooltip="Clear series filter">${FILTER_RESET_SVG}</button>` : '';
        const html = reset + bands.map(([band, label]) =>
            `<button type="button" class="band-badge band-${band === '2g' ? '2' : band[0]}ghz${isBandShown(band) ? '' : ' inactive'}" data-band="${band}">${label}</button>`).join('');
        if (row._html !== html) { row._html = html; row.innerHTML = html; }
        if (row._wired) return;
        row._wired = true;
        row.addEventListener('click', e => {
            if (e.target.closest('.wan-filter-reset')) { bandsShown = {}; redrawBands(); return; }
            const chip = e.target.closest('button[data-band]');
            if (chip) onBandChip(chip.dataset.band, e.ctrlKey || e.metaKey, bandsOf(card).map(([b]) => b));
        });
        const names = Object.fromEntries(RADIO_BANDS);
        attachSeriesFocus(card, { chips: row, chipKey: 'band', ids: () => bandsOf(card).map(([b]) => b),
            seriesOf: b => [names[b], `${names[b]} ↓`, `${names[b]} ↑`], isShown: isBandShown });
    });
}

function radioSeries() {
    const devices = (lastData?.devices || []).filter(d => d.hasRadios && isShown(d.mac));
    const solo = devices.length === 1;
    const series = [];
    for (const d of devices) {
        for (const [band, label] of RADIO_BANDS) {
            const pts = d.radios?.[band];
            if (!pts?.length || !isBandShown(band)) continue;
            series.push({
                name: solo ? label : `${d.name} ${label}`,
                color: solo ? bandColor(band) : hashColor(d.name),
                data: alignedPoints(pts, p => p.value, 'time', GAP_BRIDGE_MS),
                band,
            });
        }
    }
    return series;
}

// Dashes follow the series order, so they are rebuilt with every series update.
function radioStroke(series) {
    const solo = (lastData?.devices || []).filter(d => d.hasRadios && isShown(d.mac)).length === 1;
    return { curve: 'smooth', width: 2, dashArray: series.map(s => (solo ? 0 : RADIO_DASH[s.band] ?? 0)) };
}

async function syncRadioChart() {
    const container = document.getElementById(containerId);
    const card = container?.querySelector('.health-radio-card');
    const el = container?.querySelector('.health-radio-chart');
    if (!card || !el) {
        // Unmounted while the chart rendered: nothing else will destroy it.
        if (radioChart) { radioChart.destroy(); radioChart = null; delete chartEls.radio; }
        return;
    }
    if (groupOff(pinnedDevice ? 'wifi' : 'thermal')) return;

    const series = radiosOnly() && lastData?.radioTemps ? radioSeries() : [];
    if (series.length === 0) {
        card.style.display = 'none';
        if (radioChart) { radioChart.destroy(); radioChart = null; delete chartEls.radio; }
        return;
    }
    card.style.display = '';
    if (radioChart) {
        redraw(radioChart, el, padFirst(series), radioStroke(series));
        return;
    }
    if (radioChartRendering) return;

    const gen = mountGen;
    radioChartRendering = (async () => {
        const chart = await buildChart(el, {
            ...baseOpts(200, v => v != null ? v.toFixed(0) + ' °C' : '', null, pinnedDevice ? WIFI_SYNC_GROUP : SYNC_GROUP),
            colors: PALETTE,
        }, padFirst(series), radioStroke(series));
        // A remount or unmount while this rendered owns the tab now; this chart sits on a dead element.
        if (gen !== mountGen || !el.isConnected) { chart.destroy(); return; }
        radioChart = chart;
        chartEls.radio = el;
    })();
    try { await radioChartRendering; } finally { radioChartRendering = null; }
    // The selection, the data, or the mount may have moved on while it rendered; this settles it
    // either way. After an unmount there is no container, so it returns at once.
    await syncRadioChart();
    applyAnnotations();
}

// True when the gateway is the only device on screen, which is when its WAN traffic belongs here.
function gatewaySolo() {
    const shown = deviceMeta.filter(d => isShown(d.mac));
    return shown.length === 1 && shown[0].isGateway;
}

function wanSeries() {
    const wan = lastData?.wanThroughput;
    const pts = arr => (arr || []).map(p => ({ x: noTime.toChart(new Date(p.time).getTime()), y: p.value }));
    return padFirst([
        { name: 'Download', color: downloadColor(), data: pts(wan?.download) },
        { name: 'Upload', color: uploadColor(), data: pts(wan?.upload) },
    ]);
}

async function syncWanChart() {
    const container = document.getElementById(containerId);
    const card = container?.querySelector('.health-wan-card');
    const el = container?.querySelector('.health-wan-chart');
    if (!card || !el) {
        // Unmounted while the chart rendered: nothing else will destroy it.
        if (wanChart) { wanChart.destroy(); wanChart = null; }
        return;
    }
    if (groupOff('network')) return;

    if (!(gatewaySolo() && lastData?.wanThroughput)) {
        card.style.display = 'none';
        if (wanChart) { wanChart.destroy(); wanChart = null; delete chartEls.wan; }
        return;
    }
    card.style.display = '';
    if (wanChart) { redraw(wanChart, el, wanSeries()); return; }
    if (wanChartRendering) return;

    wanChartRendering = (async () => {
        const chart = await buildChart(el, {
            ...baseOpts(200, v => v != null ? formatBpsAxis(v) : '', {
                tooltip: {
                    theme: 'dark', shared: true, x: { formatter: noTime.chartTooltipFormatter() },
                    custom: ctx => valueSortedTooltip(ctx, { format: formatBps }),
                },
            }),
            colors: [downloadColor(), uploadColor()],
        }, wanSeries());
        wanChart = chart;
        chartEls.wan = el;
    })();
    try { await wanChartRendering; } finally { wanChartRendering = null; }
    // The selection or the tab may have moved on while it rendered; this settles it either way.
    await syncWanChart();
    applyAnnotations();
}

function pointsOf(arr) {
    return (arr || []).map(p => ({ x: noTime.toChart(new Date(p.time).getTime()), y: p.value }));
}

// A chart card that shows only when its data came back: built when it appears, destroyed when it goes, as the WAN
// card is (a hidden card has no width for ApexCharts to size to). One whose group is off keeps its chart: that card is
// out of view at its full width (.health-group-off), so its tab opens with it drawn.
async function syncOptionalChart(key, cardSel, chartSel, seriesOf, optionsOf, group = 'network', strokeOf = null) {
    const container = document.getElementById(containerId);
    const card = container?.querySelector(cardSel);
    const el = container?.querySelector(chartSel);
    const state = optionalCharts[key];
    if (!card || !el) {
        if (state.chart) { state.chart.destroy(); state.chart = null; delete chartEls[key]; }
        return;
    }
    if (groupOff(group)) return;
    const series = seriesOf();
    if (!series) {
        card.style.display = 'none';
        if (state.chart) { state.chart.destroy(); state.chart = null; delete chartEls[key]; }
        return;
    }
    card.style.display = '';
    if (state.chart) {
        redraw(state.chart, el, padFirst(series), strokeOf?.(series));
        return;
    }
    if (state.rendering) return;
    const gen = mountGen;
    state.rendering = (async () => {
        const chart = await buildChart(el, optionsOf(), padFirst(series), strokeOf?.(series));
        if (gen !== mountGen || !el.isConnected) { chart.destroy(); return; }
        state.chart = chart;
        chartEls[key] = el;
    })();
    try { await state.rendering; } finally { state.rendering = null; }
    await syncOptionalChart(key, cardSel, chartSel, seriesOf, optionsOf, group, strokeOf);
    applyAnnotations();
}

const optionalCharts = Object.fromEntries(['fabric', 'latency', 'clients', ...WIFI_CHARTS.map(c => `wifi-${c.key}`)]
    .map(key => [key, { chart: null, rendering: null }]));

function fabricSeries() {
    const f = lastData?.fabricThroughput;
    if (!f || (!hasValue(f.ingress) && !hasValue(f.egress))) return null;
    return [
        { name: f.names[0], color: downloadColor(), data: pointsOf(f.ingress) },
        { name: f.names[1], color: uploadColor(), data: pointsOf(f.egress) },
    ];
}

// Shown only with a sample in the window: a device whose fabric target never answered has no latency to chart.
const hasValue = arr => (arr || []).some(p => p.value != null);

function latencySeries() {
    const l = lastData?.fabricLatency;
    if (!l || (!hasValue(l.rtt) && !hasValue(l.loss))) return null;
    return [
        { name: 'Latency', color: READING_COLORS.rtt, data: pointsOf(l.rtt) },
        { name: 'Loss', color: READING_COLORS.loss, data: pointsOf(l.loss) },
    ];
}

function syncFabricChart() {
    return syncOptionalChart('fabric', '.health-fabric-card', '.health-fabric-chart', fabricSeries, () => ({
        ...baseOpts(200, v => v != null ? formatBpsAxis(v) : '', {
            tooltip: {
                theme: 'dark', shared: true, x: { formatter: noTime.chartTooltipFormatter() },
                custom: ctx => valueSortedTooltip(ctx, { format: formatBps }),
            },
        }),
        colors: [downloadColor(), uploadColor()],
    }));
}

function syncLatencyChart() {
    return syncOptionalChart('latency', '.health-latency-card', '.health-latency-chart', latencySeries, () => {
        const HIDDEN_AXIS = 11;
        const opts = baseOpts(200, v => v != null ? v.toFixed(1) + ' ms' : '');
        const labels = fmt => ({ ...yAxisLabels(fmt), offsetX: yAxisLabels().offsetX - HIDDEN_AXIS });
        const axis = (fmt, extra) => ({ min: 0, labels: labels(fmt), ...extra });
        return {
            ...opts,
            // ApexCharts keeps 11 px on the left for a hidden second axis; given back, this plot and its numbers start where the others do.
            grid: { ...opts.grid, padding: { ...opts.grid.padding, left: opts.grid.padding.left - HIDDEN_AXIS } },
            yaxis: [
                axis(v => v != null ? +v.toFixed(v < 1 ? 2 : v < 10 ? 1 : 0) + ' ms' : '', { seriesName: 'Latency' }),
                // Loss keeps its own scale with no axis drawn, as Live View's comparison does: a right axis would inset this
                // plot from every chart stacked with it. The tooltip reads the loss value.
                axis(v => v != null ? v.toFixed(1) + '%' : '', { seriesName: 'Loss', opposite: true, show: false, max: v => Math.max(v * 1.1, 5) }),
            ],
            tooltip: {
                ...opts.tooltip,
                custom: ctx => valueSortedTooltip(ctx, { format: [v => v.toFixed(1) + ' ms', v => v.toFixed(1) + '%'] }),
            },
            colors: [READING_COLORS.rtt, READING_COLORS.loss],
        };
    });
}

// The device's own count, whole: a wider window averages it. An AP's split by band is on the Wi-Fi tab.
function clientSeries() {
    const d = lastData?.devices?.[0];
    if (!d?.data?.some(p => p.clients != null)) return null;
    return [{ name: 'Clients', color: READING_COLORS.clients,
        data: alignedPoints(d.data, p => p.clients == null ? null : Math.round(p.clients), 'time', GAP_BRIDGE_MS) }];
}

function syncClientsChart() {
    return syncOptionalChart('clients', '.health-clients-card', '.health-clients-chart', clientSeries, () => ({
        ...baseOpts(200, null, { yaxis: { min: 0, max: v => Math.max(v * 1.1, 5), labels: yAxisLabels(v => v != null ? v.toFixed(0) : '') } }),
        colors: [READING_COLORS.clients],
    }));
}

async function fetchData() {
    if (fetchController) fetchController.abort();
    fetchController = new AbortController();
    try {
        const params = buildQueryParams();
        const resp = await fetch(`/api/monitoring/device-health-chart?${params}`,
            { signal: fetchController.signal });
        if (!resp.ok) return null;
        const data = await resp.json();
        data.wanAsked = params.includes('wanThroughput=true');
        data.radioAsked = params.includes('radioTemps=true');
        return data;
    } catch (e) {
        if (e.name === 'AbortError') return null;
        return null;
    }
}

function renderBadges(container) {
    const el = container.querySelector('.health-filter-badges');
    if (!el) return;
    attachSeriesFocus(container, {
        chips: el, chipKey: 'mac', stats: () => container.querySelector('.health-stats-table'),
        ids: () => candidateMeta().map(m => m.mac),
        seriesOf: id => { const m = deviceMeta.find(x => String(x.mac) === String(id)); return m ? [m.name] : []; },
        isShown: id => isShown(id),
    });
    const listed = candidateMeta();
    if (listed.length <= 1) { el.innerHTML = ''; return; }
    renderDeviceChips(el, listed, mac => visibility[mac] !== false);
    if (!el._delegated) {
        el._delegated = true;
        el.addEventListener('click', (e) => {
            const btn = e.target.closest('button[data-mac]');
            if (!btn) return;
            const mac = btn.dataset.mac;
            // Solo and select-all work within the category the filters picked.
            const listed = candidateMeta();

            if (e.ctrlKey || e.metaKey) {
                visibility[mac] = visibility[mac] === false ? undefined : false;
            } else {
                const allVis = listed.every(d => visibility[d.mac] !== false);
                const onlyThis = visibility[mac] !== false
                    && listed.filter(d => d.mac !== mac).every(d => visibility[d.mac] === false);
                if (onlyThis) { visibility = {}; }
                else if (allVis) { listed.forEach(d => visibility[d.mac] = d.mac === mac); }
                else { visibility[mac] = visibility[mac] === false; }
            }
            updateVisibility();
            renderBadges(container);
            renderStatsTable(container, false);
        });
    }

    // Last: the chip rebuild above wipes the row, so the reset is re-added after it.
    renderFilterReset(el, isFiltered(visibility), () => { visibility = {}; updateVisibility(); renderBadges(container); renderStatsTable(container, false); });
}

// Draws exactly the devices that should be on screen, in one update per chart.
//
// This used to call showSeries/hideSeries per device on every chart, and each of those is a full
// redraw - so one chip click cost a redraw per device it changed, on each of temp, CPU, memory and
// every custom chart. Colors are hashed off the device name, so filtering never re-colors a line.
function drawSeries() {
    const devices = (lastData?.devices || []).filter(d => isShown(d.mac));
    const makeSeries = (field) => devices.map(d => ({
        name: d.name,
        color: lineColor(d, field),
        data: alignedPoints(d.data || [], p => p[field], 'time', GAP_BRIDGE_MS),
    }));
    const [resources, thermal, custom] = ['resources', 'thermal', 'custom'].map(g => !groupOff(g));
    if (tempChart && thermal) redraw(tempChart, chartEls.temp, padFirst(makeSeries('temp')));
    if (cpuChart && resources) redraw(cpuChart, chartEls.cpu, padFirst(makeSeries('cpu')));
    if (memChart && resources) redraw(memChart, chartEls.mem, padFirst(makeSeries('mem')));
    if (fanChart && thermal) redraw(fanChart, chartEls.fan, padFirst(makeSeries('fan')));
    syncWanChart();
    syncRadioChart();
    if (pinnedDevice) { syncFabricChart(); syncLatencyChart(); syncClientsChart(); syncMeshCharts(); WIFI_CHARTS.forEach(syncWifiChart); }
    if (!custom) return;
    for (const [field, chart] of Object.entries(customCharts)) {
        if (!chart) continue;
        redraw(chart, chartEls[`custom:${field}`], padFirst(devices.map(d => ({
            name: d.name,
            color: lineColor(d, field),
            data: customPoints(d, field),
        }))));
    }
    for (const def of checkDefs) {
        const chart = checkCharts[def.fieldName];
        if (!chart) continue;
        const series = checkSeries(def, devices);
        redraw(chart, chartEls[`check:${def.fieldName}`], series, checkStroke(series));
    }
}

// How many charts each group has data for. CPU and Memory always chart, as they do on Device Stats.
function healthGroupCounts() {
    const devices = lastData?.devices || [];
    const has = field => devices.some(d => (d.data || []).some(p => p[field] != null)) ? 1 : 0;
    return {
        resources: 2,
        thermal: has('temp') + has('fan'),
        network: (gatewaySolo() && lastData?.wanThroughput ? 1 : 0) + (fabricSeries() ? 1 : 0) + (latencySeries() ? 1 : 0) + (clientSeries() ? 1 : 0),
        custom: customFieldDefs.length + checkDefs.length,
    };
}

function presentHealthGroups() {
    const counts = healthGroupCounts();
    return HEALTH_GROUPS.filter(([key]) => counts[key] > 0).map(([key, label]) => ({ key, label, count: counts[key] }));
}

// The group in force: a remembered one this device has no charts for shows everything.
function effectiveHealthGroup() {
    if (!pinnedDevice || !healthGroup || !lastData) return null;
    return presentHealthGroups().some(g => g.key === healthGroup) ? healthGroup : null;
}

// Out of view by the group tab: its charts stay as they are, and take what is new when their group is back.
function groupOff(group) {
    if (pinnedDevice && (wifiView || group === 'wifi')) return wifiView !== (group === 'wifi');
    const active = effectiveHealthGroup();
    return active != null && active !== group;
}

function renderHealthGroups(container) {
    if (!pinnedDevice || !container) return;
    container.querySelectorAll('[data-health-group]').forEach(el =>
        el.classList.toggle('health-group-off', groupOff(el.dataset.healthGroup)));
    const empty = container.querySelector('.health-wifi-empty');
    if (empty) {
        const drawn = meshLinks?.length > 0 || WIFI_CHARTS.some(c => hasWifiMetric(c.key)) || (radiosOnly() && lastData?.radioTemps && radioSeries().length > 0);
        empty.style.display = wifiView && lastData && !drawn ? '' : 'none';
    }
    renderFilterTabs(container.querySelector('.health-group-tabs'), presentHealthGroups(), effectiveHealthGroup(), (key) => {
        savePick(HEALTH_PICK, filterUser, key);
        showHealthGroup(container, key);
    });
}

function showHealthGroup(container, key) {
    healthGroup = key;
    renderHealthGroups(container);
    drawView(container);
}

// The windows Health and Wi-Fi last drew, by view.
let viewDrawn = {};

function drawView(container) {
    viewDrawn[wifiView] = windowParams();
    updateVisibility();
    renderStatsTable(container);
    scheduleEvenAxes();
}

/**
 * The device page showed another tab. Ports and Speed do not show this card, so it keeps what it had. A view already drawn
 * for this window shows at once and takes what is new after the paint; `now` for a landing, which needs every card in place.
 */
export function setView(tab, now = false) {
    if (!pinnedDevice || (tab !== 'health' && tab !== 'wifi') || wifiView === (tab === 'wifi')) return;
    wifiView = tab === 'wifi';
    const container = document.getElementById(containerId);
    // Before the first load there is nothing to redraw: that load reads the view.
    if (!container || !lastData) return;
    if (now || viewDrawn[wifiView] !== windowParams()) { showHealthGroup(container, healthGroup); return; }
    renderHealthGroups(container);
    const gen = mountGen, view = wifiView;
    requestAnimationFrame(() => setTimeout(() => { if (gen === mountGen && view === wifiView) drawView(container); }));
}

/** A stat tile lands on a chart (by its card's id): with its group filtered out, every group shows for this visit. */
export function revealChart(cardId) {
    const container = document.getElementById(containerId);
    if (container && document.getElementById(cardId)?.closest('.health-group-off')) showHealthGroup(container, null);
}

function customPoints(d, field) {
    return (d.custom?.[field] || []).map(p => ({ x: noTime.toChart(new Date(p.time).getTime()), y: p.value }));
}

function checkPoints(d, field) {
    return (d.checks?.[field] || []).map(p => ({ x: noTime.toChart(new Date(p.time).getTime()), y: p.value }));
}

// The device lines first, then the threshold spanning the group's window - drawn last so the
// device colours keep their positions in the palette and the tooltip lists it at the bottom.
function checkSeries(def, devices) {
    const series = padFirst(devices.map(d => ({
        name: d.name,
        color: lineColor(d, def.fieldName),
        data: checkPoints(d, def.fieldName),
    })));
    const ext = groupExtents;
    if (ext && Number.isFinite(ext.minX) && Number.isFinite(ext.maxX) && ext.maxX > ext.minX) {
        series.push({
            name: `Threshold (${def.op} ${def.threshold}${def.unit || ''})`,
            color: THRESHOLD_COLOR,
            data: [{ x: ext.minX, y: def.threshold }, { x: ext.maxX, y: def.threshold }],
        });
    }
    return series;
}

// Every series is solid except the threshold, which is the last one when it is present.
function checkDashes(series) {
    return series.map((s, i) => (i === series.length - 1 && s.color === THRESHOLD_COLOR ? 5 : 0));
}

const checkStroke = series => ({ curve: 'smooth', width: 2, dashArray: checkDashes(series) });

function updateVisibility() {
    // The redraw takes the caption and the marks with it; the two after it are for a chart whose data did not change.
    drawSeries();
    axisDate.apply();
    applyAnnotations();
    // Narrowed to the gateway on a response that did not carry its WAN rates: fetch them now
    // rather than leave the card waiting for the next poll.
    if (gatewaySolo() && lastData && !lastData.wanAsked) loadAndUpdate(true);
    // Same for the radio temperatures once the selection narrows to access points.
    else if (radiosOnly() && lastData && !lastData.radioAsked) loadAndUpdate(true);
}

// Every chart on the tab paired with the element it rendered into, which is what the mark
// layer needs to reach the annotation labels it draws. Those in view: the rest catch up when their tab opens.
function chartEntries() {
    return allChartEntries().filter(([, el]) => !el?.closest('.health-group-off'));
}

function allChartEntries() {
    return [
        [tempChart, chartEls.temp],
        [cpuChart, chartEls.cpu],
        [memChart, chartEls.mem],
        [wanChart, chartEls.wan],
        [radioChart, chartEls.radio],
        ...Object.entries(optionalCharts).map(([key, s]) => [s.chart, chartEls[key]]),
        [fanChart, chartEls.fan],
        ...Object.keys(customCharts).map(k => [customCharts[k], chartEls[`custom:${k}`]]),
        ...Object.keys(checkCharts).map(k => [checkCharts[k], chartEls[`check:${k}`]]),
    ].filter(([c]) => c);
}

const markLayer = createMarkLayer({ charts: chartEntries, measure: allChartEntries });
const axisDate = createAxisDateCaption({ charts: chartEntries, window: effectiveWindow });

function applyAnnotations() {
    markLayer.apply(lastEvents, effectiveVisibility());
}


// A narrower plot fits fewer marks before they collide, so the folds have to be recomputed.
// Debounced because ApexCharts is redrawing on the same events, and left to settle after it.
function onMarkResize() {
    clearTimeout(markResizeTimer);
    markResizeTimer = setTimeout(applyAnnotations, 200);
}

const fmtCustom = v => v != null ? (Number.isInteger(v) ? v.toLocaleString() : v.toFixed(2)) : '-';

// The loading overlay counts every load; the load itself is untouched (see chart-reveal.js).
const reveal = createReveal();
// Device Events lists the marks this load brings, so it waits with the charts.
const busy = createBusy(() => [document.getElementById(containerId), pinnedDevice ? document.getElementById('device-events') : null]);
function loadAndUpdate(asked = false) { return reveal.track(busy.track(loadAndUpdateCore(), asked)); }

/** The page's deep-link framing is done: the overlay drops once the newest load settles. */
export function armReveal() { reveal.arm(); }

/** Overlay back up for framing the page runs after the first reveal; armReveal() ends it. */
export function holdReveal() { reveal.hold(); }

function effectiveFilterType() {
    return filterType && (lastData?.types || []).some(t => t.type === filterType) ? filterType : null;
}

function filterTokens() {
    return filterQuery.toLowerCase().split(/\s+/).filter(Boolean);
}

function filterActive() {
    return effectiveFilterType() != null || filterTokens().length > 0;
}

// The Dashboard's match (DeviceStatusFilter.Matches): the type, then every word either inside a
// field or starting one of the type's words, so "AP" finds access points and "usw" switches.
function matchesDeviceFilter(d, type, tokens) {
    if (type && d.type !== type) return false;
    return tokens.every(tok => (d.terms || []).some(s => s.toLowerCase().includes(tok))
        || (d.typeWords || []).some(w => w.toLowerCase().startsWith(tok)));
}

function computeFilterMatch() {
    const type = effectiveFilterType();
    const tokens = filterTokens();
    const byMac = new Map((lastData?.devices || []).map(d => [d.mac, d]));
    const vis = {};
    for (const m of deviceMeta) vis[m.mac] = matchesDeviceFilter(byMac.get(m.mac) || {}, type, tokens);
    return vis;
}

// A new category starts with all of its devices selected.
function applyDeviceFilter(container) {
    filterMatch = filterActive() ? computeFilterMatch() : null;
    visibility = {};
    updateVisibility();
    renderBadges(container);
    renderStatsTable(container, false);
    renderDeviceFilters(container);
}

function renderDeviceFilters(container, resetInput = false) {
    const el = container?.querySelector('.health-device-filters');
    if (!el) return;
    el.style.display = deviceMeta.length > 1 ? '' : 'none';
    const search = el.querySelector('.device-status-search');
    const input = search.querySelector('input');
    const clear = search.querySelector('.lt-search-clear');
    if (resetInput) input.value = filterQuery;
    const typed = filterQuery.trim() !== '';
    search.classList.toggle('is-active', typed);
    clear.style.display = typed ? '' : 'none';

    const tabs = el.querySelector('.device-type-tabs');
    const types = lastData?.types || [];
    const active = effectiveFilterType();
    tabs.style.display = types.length > 1 ? '' : 'none';
    tabs.innerHTML = types.length > 1
        ? types.map(t => `<button type="button" class="time-btn ${active === t.type ? 'active' : ''}" data-type="${escapeHtml(t.type)}">`
            + `${escapeHtml(t.label)}<span class="wan-pill-token">${t.count}</span></button>`).join('')
            + `<button type="button" class="time-btn ${active == null ? 'active' : ''}" data-type="">All</button>`
        : '';

    if (el._wired) return;
    el._wired = true;
    const reset = () => { clearTimeout(filterTimer); filterQuery = ''; input.value = ''; applyDeviceFilter(container); };
    input.addEventListener('input', () => {
        // The clear button follows the text at once; the charts wait for the pause.
        const typed = input.value.trim() !== '';
        search.classList.toggle('is-active', typed);
        clear.style.display = typed ? '' : 'none';
        clearTimeout(filterTimer);
        filterTimer = setTimeout(() => {
            filterTimer = null;
            if (!container.isConnected) return;
            filterQuery = input.value;
            applyDeviceFilter(container);
        }, FILTER_DEBOUNCE_MS);
    });
    // Applies what is typed now, without waiting out the pause.
    const flush = () => { clearTimeout(filterTimer); filterTimer = null; filterQuery = input.value; };
    input.addEventListener('keydown', e => {
        if (e.key === 'Escape' && input.value) { e.preventDefault(); reset(); }
        else if (e.key === 'Enter') { e.preventDefault(); flush(); applyDeviceFilter(container); }
    });
    clear.addEventListener('click', () => { reset(); input.focus(); });
    tabs.addEventListener('click', e => {
        const btn = e.target.closest('button[data-type]');
        if (!btn) return;
        filterType = btn.dataset.type || null;
        flush();
        applyDeviceFilter(container);
    });
}

// The window changed: a chart out of view is dropped and built again when its tab opens, never carried over. ApexCharts keeps
// some of the old window's time scale through an update.
function dropOutOfView() {
    const off = el => el?.closest('.health-group-off');
    if (wanChart && off(chartEls.wan)) { wanChart.destroy(); wanChart = null; delete chartEls.wan; }
    if (radioChart && off(chartEls.radio)) { radioChart.destroy(); radioChart = null; delete chartEls.radio; }
    for (const [key, state] of Object.entries(optionalCharts)) {
        if (!state.chart || !off(chartEls[key])) continue;
        state.chart.destroy();
        state.chart = null;
        delete chartEls[key];
    }
}

async function loadAndUpdateCore() {
    const seq = ++loadSeq;
    const wifi = Promise.all([loadWifi(), loadMesh()]);
    const data = await fetchData();
    if (!data?.devices) return;
    // Both at once when the console answers in time, so the charts below the Wi-Fi ones do not move down after they draw.
    let late = true;
    if (hasWifi || wifiView) await Promise.race([wifi.then(() => { late = false; }), new Promise(done => setTimeout(done, WIFI_WAIT_MS))]);
    // A newer load took over while this one waited, or the page is gone.
    if (seq !== loadSeq || !containerId) return;
    deviceMeta = data.devices.map(d => ({
        name: d.name, mac: d.mac, color: hashColor(d.name), isGateway: !!d.isGateway, hasRadios: !!d.hasRadios,
    }));
    groupExtents = extentsOf((data.devices || []).map(d => d.data || []));
    if (viewDrawn[wifiView] !== windowParams()) { dropOutOfView(); viewDrawn = { [wifiView]: windowParams() }; }
    // Set before the first redraw below, which takes the marks with it.
    lastEvents = data.events || [];
    const newDefs = data.customFields || [];
    const container = document.getElementById(containerId);
    // Before updateVisibility, which draws from it.
    lastData = data;
    // A device that appears while a filter is in force is matched like the rest.
    filterMatch = filterActive() ? computeFilterMatch() : null;
    const hasFan = data.devices.some(d => (d.data || []).some(p => p.fan != null));
    const fanCard = container?.querySelector('.health-fan-card');
    if (fanCard) fanCard.style.display = hasFan ? '' : 'none';
    // Temperature hides like Fan: a device with no sensor (most APs, many switches) would show an empty chart.
    const hasTemp = data.devices.some(d => (d.data || []).some(p => p.temp != null));
    const tempCard = chartEls.temp?.closest('.chart-card');
    if (tempCard) tempCard.style.display = hasTemp ? '' : 'none';
    if (container) await syncCustomCharts(container, data.devices, newDefs);
    if (container) await syncCheckCharts(container, data.devices, data.healthChecks || []);

    // Ahead of the redraw: it draws only the group on screen.
    renderHealthGroups(container);
    updateVisibility();
    if (container) {
        renderBadges(container);
        renderBandChips(container);
        renderStatsTable(container);
        renderDeviceFilters(container);
    }
    reportWindow(data);
    if (pinnedDevice) renderDeviceEvents();
    // Last on purpose: any earlier and it runs inside an await above, between two charts, and its marks redraw the ones
    // still on the old window.
    if (late) wifi.then(() => { if (seq === loadSeq && containerId && lastData) { renderHealthGroups(document.getElementById(containerId)); redrawBands(); } });
}

// The device page frames its events and its All Device Stats link on the window the charts show.
function reportWindow(data) {
    if (!pinnedDevice || !pageRef) return;
    const w = effectiveWindow();
    const live = !isCustomRange && windowOffset === 0;
    const d = (data?.devices || [])[0];
    pageRef.invokeMethodAsync('DeviceChartWindow', w.from.getTime(), w.to.getTime(), currentRangeHours, live, !!d).catch(() => { });
}

// ── Device Events (the device page) ─────────────────────────────────────────
// The marks the charts draw, as a list: one source, so the list and the marks never disagree.
const EVENT_KINDS = [['reboot', 'Reboots'], ['action', 'Health Checks'], ['alert', 'Alerts']];
const EVENT_KIND_LABEL = { reboot: 'Reboot', action: 'Health Check', alert: 'Alert' };
const EVENT_PAGE = 50;
// The kinds the chips switched off, by kind: { alert: false }.
let eventKinds = {};
let eventsShowAll = false;

// The title opens what the event names. One about this device alone carries its card: a plain click stays on the page.
function eventTitle(e) {
    const title = escapeHtml(e.title || '');
    if (!e.link?.href) return title;
    const here = e.link.card ? ` data-event-card="${escapeHtml(e.link.card)}" data-event-time="${escapeHtml(e.time)}"` : '';
    return `<a class="client-link" href="${escapeHtml(e.link.href)}"${here} data-tooltip="${escapeHtml(e.link.tip)}" data-tooltip-hover-only>${title}</a>`;
}

function showEventHere(link) {
    const { eventTime, eventCard } = link.dataset;
    link._tippy?.hide();
    frameMoment(eventTime);
    window.__deviceTabs?.showTabOf(eventCard);
    revealChart(eventCard);
    // A chart with no data is not drawn: the card that holds them all stands in for it.
    const card = document.getElementById(eventCard);
    window.noHighlightTarget?.(card?.offsetParent ? eventCard : containerId, card?.offsetParent && eventCard !== containerId ? 'center' : 'start');
}

/**
 * Runs a redraw of the page's last card without letting a shorter card move the page: the browser would scroll it back
 * down, and the chip or time button just clicked would slide out from under the pointer. The card keeps the height the
 * scroll position needs, given back as the reader scrolls up.
 */
function keepScrollPlace(card, redraw) {
    // The app scrolls a box, not the window.
    const scroller = window.scrollRestoration?.container() ?? document.scrollingElement;
    const needed = () => Math.max(0, card.offsetHeight - Math.floor(scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight));
    const floor = needed();
    card.style.minHeight = `${floor}px`;
    redraw();
    const target = scroller === document.scrollingElement ? document : scroller;
    card._releaseFloor?.();
    const release = () => {
        const now = needed();
        if (now < parseFloat(card.style.minHeight || 0)) card.style.minHeight = `${now}px`;
        if (!card.isConnected || now === 0) card._releaseFloor?.();
    };
    target.addEventListener('scroll', release, { passive: true });
    card._releaseFloor = () => { target.removeEventListener('scroll', release); card._releaseFloor = null; };
}

function renderDeviceEvents() {
    const card = document.getElementById('device-events');
    if (card) keepScrollPlace(card, () => drawDeviceEvents(card));
}

function onEventKindChip(kind, single, kinds) {
    eventKinds = pressChip(eventKinds, kind, single, kinds);
    renderDeviceEvents();
}

function drawDeviceEvents(card) {
    const chipsEl = card.querySelector('.device-events-filters');
    const tableEl = card.querySelector('.device-events-table');
    const topEl = card.querySelector('.table-scroll-top');
    const all = [...lastEvents].sort((a, b) => Date.parse(b.time) - Date.parse(a.time));
    const counts = Object.fromEntries(EVENT_KINDS.map(([k]) => [k, all.filter(e => e.kind === k).length]));
    const kinds = EVENT_KINDS.map(([k]) => k).filter(k => counts[k] > 0);
    // The kinds left on have no events in this window: the rest come back, rather than an empty list.
    if (kinds.length && kinds.every(k => eventKinds[k] === false)) eventKinds = {};
    if (chipsEl) {
        const html = EVENT_KINDS.filter(([k]) => counts[k] > 0).map(([k, label]) =>
            `<button type="button" class="wan-filter-badge" data-kind="${k}"><span class="device-event-glyph">${EVENT_GLYPH[k]}</span><span>${label} (${counts[k]})</span></button>`).join('');
        // Rebuilt only when the kinds or counts change: a refresh that replaced a chip in mid-press lost the click.
        if (chipsEl._chipsHtml !== html || (html && !chipsEl.querySelector('button[data-kind]'))) {
            chipsEl._chipsHtml = html;
            chipsEl.innerHTML = html;
        }
        chipsEl.querySelectorAll('button[data-kind]').forEach(chip => {
            const on = eventKinds[chip.dataset.kind] !== false;
            chip.classList.toggle('active', on);
            chip.classList.toggle('inactive', !on);
        });
        chipsEl._kinds = kinds;
        if (!chipsEl._bound) {
            chipsEl._bound = true;
            chipsEl.addEventListener('click', (e) => {
                const b = e.target.closest('button[data-kind]');
                if (b) onEventKindChip(b.dataset.kind, e.ctrlKey || e.metaKey, chipsEl._kinds);
            });
        }
        // Last: the chip rebuild above wipes the row, so the reset is re-added after it.
        renderFilterReset(chipsEl, isFiltered(eventKinds), () => { eventKinds = {}; renderDeviceEvents(); }, 'Clear filter');
    }
    const shown = all.filter(e => eventKinds[e.kind] !== false);
    if (!tableEl) return;
    if (!all.length) {
        tableEl._rowsHtml = null;
        tableEl.innerHTML = '<div class="empty-state"><p>No events in this window.</p></div>';
        syncTopScroll(topEl, null);
        return;
    }
    const rows = (eventsShowAll ? shown : shown.slice(0, EVENT_PAGE)).map(e => {
        const ms = Date.parse(e.time);
        const when = window.noTime ? window.noTime.string(ms, { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' }) : e.time;
        const kind = EVENT_KIND_LABEL[e.kind] || e.kind;
        const detail = [e.detail, e.reading].filter(Boolean).map(escapeHtml).join(' · ');
        return `<tr><td class="device-event-time">${escapeHtml(when)}</td>
            <td class="device-event-kind"><span class="device-event-glyph" style="color: ${eventColor(e.severity)}">${EVENT_GLYPH[e.kind] || EVENT_GLYPH.alert}</span>${escapeHtml(kind)}</td>
            <td class="device-event-title">${eventTitle(e)}${detail ? `<span class="device-event-sub">${detail}</span>` : ''}</td>
            <td class="device-event-detail hide-mobile">${detail}</td></tr>`;
    }).join('');
    const more = !eventsShowAll && shown.length > EVENT_PAGE
        ? `<div class="device-events-more"><button type="button" class="btn btn-secondary btn-sm" data-action="events-more">Show ${shown.length - EVENT_PAGE} more</button></div>` : '';
    const html = `<div class="table-responsive"><table class="data-table device-events-data">
        <thead><tr><th>Time</th><th>Kind</th><th>Event</th><th class="hide-mobile">Detail</th></tr></thead>
        <tbody>${rows}</tbody></table></div>${more}`;
    // Same rows, same table: a refresh would flicker it and drop an open link card.
    if (tableEl._rowsHtml !== html || !tableEl.querySelector('.device-events-data')) {
        tableEl._rowsHtml = html;
        tableEl.innerHTML = html;
    }
    if (!tableEl._bound) {
        tableEl._bound = true;
        tableEl.addEventListener('click', (e) => {
            const here = e.target.closest('a[data-event-card]');
            if (here && !(e.ctrlKey || e.metaKey || e.shiftKey || e.altKey)) {
                e.preventDefault();
                showEventHere(here);
                return;
            }
            if (!e.target.closest('[data-action="events-more"]')) return;
            eventsShowAll = true;
            renderDeviceEvents();
        });
    }
    syncTopScroll(topEl, tableEl.querySelector('.table-responsive'));
}


async function syncCustomCharts(container, devices, defs) {
    const customContainer = container.querySelector('.health-custom-charts');
    if (!customContainer) return;

    const currentKeys = new Set(Object.keys(customCharts));
    const newKeys = new Set(defs.map(d => d.fieldName));

    for (const key of currentKeys) {
        if (!newKeys.has(key)) {
            customCharts[key].destroy();
            delete customCharts[key];
            delete chartEls[`custom:${key}`];
        }
    }

    for (const def of defs) {
        const series = devices.map(d => ({
            name: d.name,
            color: lineColor(d, def.fieldName),
            data: customPoints(d, def.fieldName),
        }));
        const padded = padFirst(series);

        // One already up is drawn by the updateVisibility that follows, never here too: that drew it twice.
        if (!customCharts[def.fieldName]) {
            let chartDiv = customContainer.querySelector(`[data-custom-field="${def.fieldName}"]`);
            if (!chartDiv) {
                const card = document.createElement('div');
                card.className = 'chart-card';
                card.innerHTML = `<div class="chart-header"><h3 class="chart-title">${escapeHtml(def.description)}</h3></div><div data-custom-field="${escapeHtml(def.fieldName)}"></div>`;
                customContainer.appendChild(card);
                chartDiv = card.querySelector(`[data-custom-field]`);
            }
            const chart = new ApexCharts(chartDiv, {
                ...baseOpts(200, fmtCustom),
                series: padded, colors: PALETTE,
            });
            await chart.render();
            customCharts[def.fieldName] = chart;
            chartEls[`custom:${def.fieldName}`] = chartDiv;
        }
    }

    customFieldDefs = defs;
}

async function syncCheckCharts(container, devices, defs) {
    const checkContainer = container.querySelector('.health-check-charts');
    if (!checkContainer) return;

    const newKeys = new Set(defs.map(d => d.fieldName));
    for (const key of Object.keys(checkCharts)) {
        if (newKeys.has(key)) continue;
        checkCharts[key].destroy();
        delete checkCharts[key];
        delete chartEls[`check:${key}`];
        checkContainer.querySelector(`[data-check-field="${key}"]`)?.closest('.chart-card')?.remove();
    }

    for (const def of defs) {
        const series = checkSeries(def, devices.filter(d => isShown(d.mac)));
        const fmt = v => v != null ? `${fmtCustom(v)}${def.unit || ''}` : '-';

        // Drawn by the updateVisibility that follows, as the custom charts are.
        if (checkCharts[def.fieldName]) continue;

        let chartDiv = checkContainer.querySelector(`[data-check-field="${def.fieldName}"]`);
        if (!chartDiv) {
            const card = document.createElement('div');
            card.className = 'chart-card';
            card.innerHTML = `<div class="chart-header"><h3 class="chart-title">${escapeHtml(def.name)}</h3></div><div data-check-field="${escapeHtml(def.fieldName)}"></div>`;
            checkContainer.appendChild(card);
            chartDiv = card.querySelector('[data-check-field]');
        }
        const chart = new ApexCharts(chartDiv, {
            ...baseOpts(200, fmt),
            stroke: checkStroke(series),
            series, colors: PALETTE,
        });
        await chart.render();
        checkCharts[def.fieldName] = chart;
        chartEls[`check:${def.fieldName}`] = chartDiv;
    }

    checkDefs = defs;
}

const fmtTemp = v => v != null ? v.toFixed(1) : '-';
const fmtPct = v => v != null ? v.toFixed(1) + '%' : '-';
const fmtRpm = v => v != null ? Math.round(v).toLocaleString() : '-';

function renderStatsTable(container, showAll) {
    const el = container.querySelector('.health-stats-table');
    if (!el || !lastData?.devices?.length) { if (el) el.innerHTML = ''; return; }
    el.dataset.tour = 'monitoring-stats-table';

    const listed = lastData.devices.filter(d => inFilter(d.mac));
    // A search that matches nothing leaves no rows; the charts already say there is no data.
    if (!listed.length) { el.innerHTML = ''; return; }

    const fourOf = (name, format) => [
        { header: `${name} Latest`, format, cls: 'stats-lead' },
        { header: `${name} Mean`, format }, { header: `${name} Min`, format }, { header: `${name} Max`, format },
    ];
    const four = vals => { const s = computeStats(vals.filter(v => v != null)); return [s?.latest, s?.mean, s?.min, s?.max]; };
    const field = f => d => four((d.data || []).map(p => p[f]));
    const has = f => lastData.devices.some(d => (d.data || []).some(p => p[f] != null));
    // Each block is its columns and the values under them, so the group tab drops both together.
    const blocks = [
        // Pinned, a device with no sensor drops the column as it drops the chart; Device Stats keeps it for the others.
        ...(has('temp') || !pinnedDevice ? [{ group: 'thermal', cols: fourOf('Temp', fmtTemp), values: field('temp') }] : []),
        { group: 'resources', cols: fourOf('CPU', fmtPct), values: field('cpu') },
        { group: 'resources', cols: fourOf('Mem', fmtPct), values: field('mem') },
        ...(has('fan') ? [{ group: 'thermal', cols: fourOf('Fan', fmtRpm), values: field('fan') }] : []),
        ...customFieldDefs.map(def => ({ group: 'custom', cols: fourOf(def.description, fmtCustom),
            values: d => four((d.custom?.[def.fieldName] || []).map(p => p.value)) })),
        ...checkDefs.map(def => {
            const fmt = v => v != null ? `${fmtCustom(v)}${def.unit || ''}` : '-';
            return { group: 'custom',
                cols: [{ header: `${def.name} Latest`, format: fmt, cls: 'stats-lead' }, { header: `${def.name} Max`, format: fmt }],
                values: d => { const [latest, , , max] = four((d.checks?.[def.fieldName] || []).map(p => p.value)); return [latest, max]; } };
        }),
    ].filter(b => !groupOff(b.group));
    // Network has charts and no statistics columns.
    if (!blocks.length) { el.innerHTML = ''; return; }

    const rows = listed.map(d => ({
        id: d.mac, label: d.name, color: hashColor(d.name),
        visible: deviceMeta.some(dm => dm.mac === d.mac) && isShown(d.mac),
        // The name filters the charts; the icon beside it opens the device's own page.
        href: pinnedDevice ? null : window.noDevicePage?.href(d.mac),
        hrefTip: `View ${window.noDevicePage?.name || 'Device Details'}`,
        values: blocks.flatMap(b => b.values(d)),
    }));

    renderTable(el, container, {
        nameHeader: 'Device', rows, showAllRows: showAll,
        // One device: its name is the page's title, so no column repeats it.
        nameColumn: !pinnedDevice,
        columns: blocks.flatMap(b => b.cols),
        filter: { meta: () => candidateMeta(), key: 'mac', visibility: () => visibility,
            resetVisibility: () => { visibility = {}; },
            onChanged: (c) => { updateVisibility(); renderBadges(c); renderStatsTable(c, true); } },
    });
}

function isVisible() { return isInViewport; }

function startPoll() {
    stopPoll();
    if (windowOffset !== 0 || isCustomRange) return;
    if (!isVisible()) return;
    pollTimer = setInterval(() => { if (!tooltipHeld(document.getElementById(containerId))) loadAndUpdate(); }, pollInterval());
}
function stopPoll() { if (pollTimer) { clearInterval(pollTimer); pollTimer = null; } }

function toLocalDatetimeString(d) {
    return noTime.inputValue(d);
}

// A plain preset keeps no explicit bounds - getEffectiveFrom/To answer null for it - so its window
// is the range, trailing from now.
function effectiveWindow() {
    const to = getEffectiveTo() || new Date();
    return {
        from: getEffectiveFrom() || new Date(to.getTime() - (RANGE_MS[currentRangeHours] || 3600000)),
        to,
    };
}

function getEffectiveFrom() {
    if (isCustomRange && customFrom) return customFrom;
    if (windowOffset !== 0) return new Date(Date.now() + windowOffset - (RANGE_MS[currentRangeHours] || 3600000));
    return null;
}
function getEffectiveTo() {
    if (isCustomRange && customTo) return customTo;
    if (windowOffset !== 0) return new Date(Date.now() + windowOffset);
    return null;
}

function updateCustomLabel(container) {
    syncForwardArrow(container, getEffectiveTo());
    const btn = container.querySelector('.custom-range-btn');
    if (!btn) return;
    let clearBtn = btn.querySelector('.custom-range-clear');
    const label = btn.querySelector('.custom-range-label');
    if (label) label.remove();
    const active = isCustomRange || windowOffset !== 0;
    if (active) {
        btn.classList.add('active');
        const from = getEffectiveFrom(), to = getEffectiveTo();
        if (from && to) {
            const fmt = d => noTime.date(d, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' });
            btn.setAttribute('data-tooltip', `${fmt(from)} - ${fmt(to)}`);
        }
        if (!clearBtn) {
            clearBtn = document.createElement('span');
            clearBtn.className = 'custom-range-clear';
            clearBtn.textContent = '×';
            clearBtn.addEventListener('click', (e) => {
                e.stopPropagation();
                selectPresetRange(container, currentRangeHours);
            });
            btn.appendChild(clearBtn);
        }
    } else {
        btn.classList.remove('active');
        btn.setAttribute('data-tooltip', 'Custom date range');
        if (clearBtn) clearBtn.remove();
    }
}

const zoomReset = createZoomReset(
    () => ({ hours: currentRangeHours, offset: windowOffset, custom: isCustomRange, from: customFrom, to: customTo }),
    (back, container) => {
        currentRangeHours = back.hours;
        windowOffset = back.offset;
        isCustomRange = back.custom;
        customFrom = back.from;
        customTo = back.to;
        updateCustomLabel(container);
        readerChoseWindow();
        loadAndUpdate(true);
        startPoll();
    });

// Grafana-style drag-select on a chart becomes a custom time window,
// synced to the range selector (custom-range button + popover inputs).
function applyDragZoom(xaxis) {
    const container = document.getElementById(containerId);
    if (container && xaxis && Number.isFinite(xaxis.min) && Number.isFinite(xaxis.max) && xaxis.min < xaxis.max) {
        zoomReset.keep();
        // The selection is in chart x (noTime.toChart); the window is real instants.
        customFrom = new Date(noTime.fromChart(xaxis.min));
        customTo = new Date(noTime.fromChart(xaxis.max));
        isCustomRange = true;
        windowOffset = 0;
        container.querySelectorAll('[data-range]').forEach(b => b.classList.remove('active'));
        const fromInput = container.querySelector('[data-input="from"]');
        const toInput = container.querySelector('[data-input="to"]');
        if (fromInput) fromInput.value = toLocalDatetimeString(customFrom);
        if (toInput) toInput.value = toLocalDatetimeString(customTo);
        updateCustomLabel(container);
        loadAndUpdate(true);
        startPoll();
    }
    // Cancel ApexCharts' client-side zoom; the refetch repaints the selected window
    return { xaxis: { min: undefined, max: undefined } };
}

function selectPresetRange(container, hours) {
    zoomReset.clear();
    currentRangeHours = hours;
    windowOffset = 0;
    isCustomRange = false;
    customFrom = null;
    customTo = null;
    container.querySelectorAll('[data-range]').forEach(b => b.classList.remove('active'));
    const btn = container.querySelector(`[data-range="${hours}"]`);
    if (btn) btn.classList.add('active');
    const fromInput = container.querySelector('[data-input="from"]');
    const toInput = container.querySelector('[data-input="to"]');
    if (fromInput && toInput) {
        const now = Date.now();
        const rangeMs = RANGE_MS[hours] || 3600000;
        fromInput.value = toLocalDatetimeString(new Date(now - rangeMs));
        toInput.value = toLocalDatetimeString(new Date(now));
    }
    container.querySelector('[data-popover="custom-range"]')?.classList.remove('open');
    updateCustomLabel(container);
    loadAndUpdate(true);
    startPoll();
}

function shiftWindow(container, direction) {
    const rangeMs = isCustomRange && customFrom && customTo
        ? customTo.getTime() - customFrom.getTime()
        : RANGE_MS[currentRangeHours] || 3600000;
    const shiftMs = rangeMs * 0.5;
    if (isCustomRange && customFrom && customTo) {
        const delta = shiftDelta(customTo, direction, shiftMs);
        customFrom = new Date(customFrom.getTime() + delta);
        customTo = new Date(customTo.getTime() + delta);
    } else {
        windowOffset += direction === 'back' ? -shiftMs : shiftMs;
        if (windowOffset > 0) windowOffset = 0;
    }
    const fromInput = container.querySelector('[data-input="from"]');
    const toInput = container.querySelector('[data-input="to"]');
    const ef = getEffectiveFrom(), et = getEffectiveTo();
    if (fromInput && ef) fromInput.value = toLocalDatetimeString(ef);
    if (toInput && et) toInput.value = toLocalDatetimeString(et);
    updateCustomLabel(container);
    loadAndUpdate(true);
    startPoll();
}

// The page, told when the reader picks a window themselves, so it can drop the link's ?at= from the URL: a link's
// framing must not outlive the reader's own choice (a site switch carries the URL along).
let pageRef = null;
function readerChoseWindow() {
    pageRef?.invokeMethodAsync('DeviceWindowChosen').catch(() => { });
}

/**
 * Mounts the charts. opts.device pins them to one device (the device page): no device chips or filters, its own
 * Total Throughput and Latency charts when it has them, and the chart group tabs (opts.user keys their memory).
 */
export async function mount(elId, dotNetRef, opts) {
    containerId = elId;
    mountGen++;
    pageRef = dotNetRef || null;
    pinnedDevice = opts?.device || null;
    hasWifi = !!(pinnedDevice && opts?.wifi);
    filterUser = opts?.user || '';
    healthGroup = pinnedDevice ? loadPick(HEALTH_PICK, filterUser) : null;
    // frameMoment for the device page's tile strips, which seek the charts this module drew.
    window.__healthCharts = { unmount, frameMoment, revealChart, setView };
    // Read before the await, so the decision is made against the URL this mount was called
    // for. Null leaves this tab's own default standing.
    const restoredHours = loadWindowHours(windowTab());
    if (restoredHours !== null) currentRangeHours = restoredHours;

    // Awaited, not read once: Blazor can call mount before it has rendered this tab.
    const container = await awaitContainer(elId);
    if (!container) return;
    // A second mount while this one waited owns the tab now.
    if (containerId !== elId) return;
    reveal.attach(container);
    // Read here, not from the options: the reader can change tabs while this one mounts.
    wifiView = !!pinnedDevice && container.closest('.device-page')?.dataset.tab === 'wifi';
    zoomReset.mount(container);

    if (restoredHours !== null) markActiveRange(container, restoredHours);

    const tempEl = container.querySelector('.health-temp-chart');
    const cpuEl = container.querySelector('.health-cpu-chart');
    const memEl = container.querySelector('.health-mem-chart');
    const fanEl = container.querySelector('.health-fan-chart');
    if (!tempEl || !cpuEl || !memEl) return;

    if (tempChart) { tempChart.destroy(); tempChart = null; }
    if (cpuChart) { cpuChart.destroy(); cpuChart = null; }
    if (memChart) { memChart.destroy(); memChart = null; }
    if (fanChart) { fanChart.destroy(); fanChart = null; }
    if (wanChart) { wanChart.destroy(); wanChart = null; }
    if (radioChart) { radioChart.destroy(); radioChart = null; }

    chartEls = { temp: tempEl, cpu: cpuEl, mem: memEl };

    tempChart = new ApexCharts(tempEl, { ...baseOpts(200, v => v != null ? v.toFixed(0) + ' °C' : ''), series: [], colors: PALETTE });
    cpuChart = new ApexCharts(cpuEl, {
        ...baseOpts(200, v => v != null ? v.toFixed(0) + '%' : ''),
        yaxis: { min: 0, max: v => Math.max(v * 1.1, 30), labels: yAxisLabels(v => v != null ? v.toFixed(0) + '%' : '') },
        series: [], colors: PALETTE,
    });
    memChart = new ApexCharts(memEl, {
        ...baseOpts(200, v => v != null ? v.toFixed(0) + '%' : ''),
        yaxis: { min: 0, max: v => Math.max(v * 1.1, 50), labels: yAxisLabels(v => v != null ? v.toFixed(0) + '%' : '') },
        series: [], colors: PALETTE,
    });

    if (fanEl) {
        chartEls.fan = fanEl;
        fanChart = new ApexCharts(fanEl, {
            ...baseOpts(200, v => v != null ? Math.round(v).toLocaleString() + ' RPM' : ''),
            yaxis: { min: 0, labels: yAxisLabels(v => v != null ? Math.round(v).toLocaleString() + ' RPM' : '') },
            series: [], colors: PALETTE,
        });
        await fanChart.render();
    }

    await tempChart.render();
    await cpuChart.render();
    await memChart.render();

    // Preset range buttons
    container.querySelectorAll('[data-range]').forEach(btn => {
        btn.addEventListener('click', () => {
            const hours = parseInt(btn.dataset.range);
            // Saved HERE rather than in selectPresetRange: a deep link's framing calls that
            // too, and a window the link chose must not become a remembered preference.
            saveWindowHours(windowTab(), hours);
            selectPresetRange(container, hours);
            readerChoseWindow();
        });
    });

    // Shift arrows
    syncForwardArrow(container, getEffectiveTo());
    container.querySelectorAll('[data-shift]').forEach(btn => {
        btn.addEventListener('click', () => { shiftWindow(container, btn.dataset.shift); readerChoseWindow(); });
    });

    // Custom range popover
    const popover = container.querySelector('[data-popover="custom-range"]');
    const fromInput = container.querySelector('[data-input="from"]');
    const toInput = container.querySelector('[data-input="to"]');

    const checkRange = noTime.watchRange(fromInput, toInput, container.querySelector('[data-action="apply-custom"]'));

    container.querySelector('[data-action="custom-range"]')?.addEventListener('click', () => {
        // Filled on every open, never only when empty: a canceled edit would come back as the range.
        if (!popover?.classList.contains('open')) {
            const now = Date.now();
            const rangeMs = RANGE_MS[currentRangeHours] || 3600000;
            fromInput.value = toLocalDatetimeString(getEffectiveFrom() ?? new Date(now - rangeMs));
            toInput.value = toLocalDatetimeString(getEffectiveTo() ?? new Date(now));
            checkRange();
        }
        popover?.classList.toggle('open');
    });

    container.querySelector('[data-action="cancel-custom"]')?.addEventListener('click', () => {
        popover?.classList.remove('open');
    });

    container.querySelector('[data-action="apply-custom"]')?.addEventListener('click', () => {
        const from = fromInput?.value ? noTime.fromInputValue(fromInput.value) : null;
        const to = toInput?.value ? noTime.fromInputValue(toInput.value) : null;
        if (!from || !to || isNaN(from) || isNaN(to) || from >= to) return;
        zoomReset.clear();
        customFrom = from;
        customTo = to;
        isCustomRange = true;
        windowOffset = 0;
        readerChoseWindow();
        container.querySelectorAll('[data-range]').forEach(b => b.classList.remove('active'));
        popover?.classList.remove('open');
        updateCustomLabel(container);
        loadAndUpdate(true);
        startPoll();
    });

    document.addEventListener('click', (e) => {
        if (!popover?.classList.contains('open')) return;
        const customBtn = container.querySelector('[data-action="custom-range"]');
        if (popover.contains(e.target) || customBtn?.contains(e.target)) return;
        popover.classList.remove('open');
    });

    window.addEventListener('resize', onMarkResize);

    visibilityObserver = new IntersectionObserver(([entry]) => {
        const was = isVisible();
        isInViewport = entry.isIntersecting;
        if (isVisible() && !was) { loadAndUpdate(); startPoll(); }
        else if (!isVisible() && was) { stopPoll(); }
    }, { threshold: 0 });
    visibilityObserver.observe(container);

    await loadAndUpdate(pinnedDevice ? 'now' : false);
    startPoll();
}

// A framed moment is a zoom: Reset zoom returns to the window before it.
function frameCustomWindow(ts, halfWindowMs) {
    zoomReset.keep();
    customFrom = new Date(ts - halfWindowMs);
    customTo = new Date(ts + halfWindowMs);
    isCustomRange = true;
    windowOffset = 0;

    const container = document.getElementById(containerId);
    if (container) {
        container.querySelectorAll('[data-range]').forEach(b => b.classList.remove('active'));
        container.querySelector('.custom-range-btn')?.classList.add('active');
        const fromInput = container.querySelector('[data-input="from"]');
        const toInput = container.querySelector('[data-input="to"]');
        if (fromInput) fromInput.value = toLocalDatetimeString(customFrom);
        if (toInput) toInput.value = toLocalDatetimeString(customTo);
        updateCustomLabel(container);
    }
    loadAndUpdate(true);
    startPoll();
}

/**
 * Frames the window on a moment carried in from a live tile that was PARKED on that instant:
 * 30 minutes either side, so the jump arrives at this tab's own 1h default rather than the 15m
 * the latency charts land on. Temperature, CPU and memory drift over a shift; an hour is what
 * makes a climb read as a climb, where 15 minutes of it reads as a flat line.
 */
export function frameMoment(isoTimestamp, spanMs) {
    // A span rides along from a view that is itself a window (the device page), so its width survives the trip.
    frameCustomWindow(new Date(isoTimestamp).getTime(), spanMs > 0 ? spanMs / 2 : 30 * 60000);
}

/** Frames a preset window trailing from now: the device page's ?range=, carried from Device Stats. */
export function framePreset(hours) {
    const container = document.getElementById(containerId);
    if (!container || !(hours in RANGE_MS)) return;
    selectPresetRange(container, hours);
}

/**
 * Frames a trailing 1-hour window for a jump made while the tile was live. Trailing rather than
 * centered on now: half the window would be in the future, and a chart frozen at the instant of
 * the click looks exactly like a device that stopped reporting.
 */
export function frameTrailing() {
    const container = document.getElementById(containerId);
    if (!container) return;
    // A fresh mount already opens on a trailing hour, and re-selecting it would only buy a second
    // fetch of the same window.
    if (currentRangeHours === 1 && !isCustomRange && windowOffset === 0) return;
    selectPresetRange(container, 1);
}

export function soloDevice(mac) {
    if (!deviceMeta.length) return;
    const match = deviceMeta.find(d => d.mac === mac);
    if (!match) return;
    filterType = null;
    filterQuery = '';
    filterMatch = null;
    deviceMeta.forEach(d => { visibility[d.mac] = d.mac === mac; });
    updateVisibility();
    const container = document.getElementById(containerId);
    if (container) { renderBadges(container); renderStatsTable(container, false); renderDeviceFilters(container, true); }
}

export function unmount() {
    mountGen++;
    zoomReset.unmount();
    reveal.detach();
    busy.clear();
    pageRef = null;
    stopPoll();
    window.removeEventListener('resize', onMarkResize);
    clearTimeout(markResizeTimer);
    markResizeTimer = null;
    if (visibilityObserver) { visibilityObserver.disconnect(); visibilityObserver = null; }
    if (fetchController) { fetchController.abort(); fetchController = null; }
    if (tempChart) { tempChart.destroy(); tempChart = null; }
    if (cpuChart) { cpuChart.destroy(); cpuChart = null; }
    if (memChart) { memChart.destroy(); memChart = null; }
    if (fanChart) { fanChart.destroy(); fanChart = null; }
    if (wanChart) { wanChart.destroy(); wanChart = null; }
    if (radioChart) { radioChart.destroy(); radioChart = null; }
    for (const [key, s] of Object.entries(optionalCharts)) {
        if (s.chart) { s.chart.destroy(); s.chart = null; }
        if (key.startsWith('mesh:')) delete optionalCharts[key];
    }
    // Built here, not by the page, so another device's mount would find them with no chart behind them.
    document.getElementById(containerId)?.querySelector('.health-mesh-charts')?.replaceChildren();
    pinnedDevice = null;
    healthGroup = null;
    loadSeq++;
    wifiController?.abort();
    hasWifi = wifiView = false;
    wifiMetrics = wifiController = null;
    wifiFor = '';
    wifiAt = 0;
    meshController?.abort();
    meshLinks = meshController = null;
    meshFor = '';
    meshAt = 0;
    bandsShown = {};
    eventKinds = {};
    eventsShowAll = false;
    for (const chart of Object.values(customCharts)) chart.destroy();
    customCharts = {};
    customFieldDefs = [];
    for (const chart of Object.values(checkCharts)) chart.destroy();
    checkCharts = {};
    checkDefs = [];
    chartEls = {};
    containerId = null;
    deviceMeta = [];
    visibility = {};
    filterType = null;
    filterQuery = '';
    filterMatch = null;
    clearTimeout(filterTimer);
    filterTimer = null;
    lastData = null;
    lastEvents = [];
    markLayer.reset();
    drawn = new WeakMap();
    viewDrawn = {};
    currentRangeHours = 1;
    windowOffset = 0;
    isCustomRange = false;
    customFrom = null;
    customTo = null;
    isInViewport = true;
}
