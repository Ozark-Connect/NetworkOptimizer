// Client live throughput chart: a five-minute sliding window of one client's From Device and To
// Device rates, in the WAN live chart's shape. A renderer only - the Client Performance page owns
// the client and already polls it, so history and every live sample arrive by push.
//
// When the gateway conntrack feed covers the site, a dashed pair in the same colors overlays the
// measured WAN share of each rate, filled darker so it reads as the inner component of the
// LAN + WAN total. The WAN series carry their own buffer: their samples land on their own
// timestamps, and folding them into the totals' points would punch null gaps into those lines.
//
// History mode draws a past range instead, from windows the server has already aggregated: the
// mean as the area, the peak as a thin line, the same WAN pair, and speed tests as event marks.
// Nothing streams in that mode; live calls are ignored until the next live mount.

import ApexCharts from '/_content/Blazor-ApexCharts/js/apexcharts.esm.js';
import { valueSortedTooltip } from './chart-tooltip.js?v=22';
import { downloadColor, uploadColor } from './chart-colors.js?v=3';
import { createMarkLayer } from './chart-event-marks.js?v=14';
import { createAxisDateCaption } from './chart-axis-date.js?v=5';
import { formatBps, formatBpsAxis } from './chart-format.js?v=3';
import { createTimeSlide, LEAD_MS } from './chart-slide.js?v=6';
import { createCatchUp, hasHole } from './chart-catch-up.js?v=2';

const HISTORY_MINUTES = 5;
// Live mode renders when a reading lands; chart-slide.js moves the plot between renders. This
// timer is a backstop for a feed that has gone quiet.
const BACKSTOP_MS = 1000;
const BACKSTOP_AFTER_MS = 5000;
let lastDrawAt = 0;
// How long the WAN edge may stand in at the live edge; past it coverage has lapsed and the
// dashed lines end rather than flat-lining a stale measurement.
const WAN_EDGE_MAX_MS = 10000;
// The device's frame: Download is what it receives, Upload what it sends.
const COLOR_DOWN = downloadColor();
const COLOR_UP = uploadColor();

// Opt-in trace of every push and history merge, for the cases only a live capture can explain:
//   localStorage.setItem('no-client-chart-debug', '1')
const CHART_DEBUG = (() => {
    try { return localStorage.getItem('no-client-chart-debug') === '1'; } catch { return false; }
})();
function dbg(what, detail) {
    if (CHART_DEBUG) console.log(`[client-chart ${new Date().toLocaleTimeString()}] ${what}`, detail ?? '');
}

let chart = null;
let scrollTimer = null;
let buffer = [];
let wanBuffer = [];
let elId = null;
let mountGen = 0;
let lastSampleTime = 0;
let lastWanSampleTime = 0;
// The newest reading as it stands, ahead of the folded points: the line's right end follows it,
// so the chart moves with the identity row instead of a fold behind it.
let liveEdge = null;
let wanEdge = null;
let lastMouse = null;
let mouseMoveHandler = null;
let mouseLeaveHandler = null;
let mouseEnterHandler = null;
let mode = 'live';
// 'lan' draws the totals with their WAN share inside; 'wan' the WAN pair alone (Data's switch).
let view = 'lan';
let markLayer = null;
let currentHistory = null;
let historyCaption = null;
const slide = createTimeSlide({
    chart: () => chart,
    el: () => (elId ? document.getElementById(elId) : null),
    isHeld: () => tooltipShowing(),
    canMove: () => !document.hidden,
    onStale: () => updateChart(),
});
// The page pushes nothing while hidden; its history push on return ends the spinner (setHistory).
// Past this a fold is missing: stored passes land every 10 s.
const CATCH_UP_GAP_MS = 25000;
// The page, in live mode: asked for that history push after a stall it cannot see.
let liveDotNet = null;
const catchUp = createCatchUp({
    el: () => (elId ? document.getElementById(elId) : null),
    isLive: () => !!chart && mode === 'live',
    isStale: (from) => hasHole(buffer.map(p => p.time), from, CATCH_UP_GAP_MS),
    onStall: () => requestRefill(10),
});

// After a sleep the circuit may still be reconnecting: retry for a few seconds, then let the
// spinner's own limit show what the chart has.
function requestRefill(triesLeft) {
    const ref = liveDotNet;
    if (!ref || !catchUp.isActive()) return;
    ref.invokeMethodAsync('RefillLiveChartFromJs').catch(() => {
        if (triesLeft > 0 && ref === liveDotNet) setTimeout(() => requestRefill(triesLeft - 1), 1000);
    });
}

// True only while the value tooltip is on screen. ApexCharts marks the mount on any mousemove and
// misses fast exits, so with a mouse the class is cross-checked against the pointer being over the
// plot grid; on touch the class stands alone.
function tooltipShowing() {
    const el = document.getElementById(elId);
    if (!el?.classList.contains('apexcharts-tooltip-active')) return false;
    if (window.matchMedia?.('(pointer: coarse)').matches) return true;
    const r = el.querySelector('.apexcharts-grid')?.getBoundingClientRect();
    return !!lastMouse && !!r && lastMouse.x >= r.left && lastMouse.x <= r.right
        && lastMouse.y >= r.top && lastMouse.y <= r.bottom;
}

function buildOpts() {
    const bpsFormatter = { formatter: v => formatBps(v) };
    return {
        chart: {
            type: 'area',
            height: 175,
            background: 'transparent',
            toolbar: { show: false },
            zoom: { enabled: false },
            parentHeightOffset: 0,
            animations: { enabled: true, easing: 'smooth', dynamicAnimation: { speed: 800 } },
        },
        // The WAN pair renders after the totals so its darker fill sits inside them.
        series: [
            { name: 'Download',     type: 'area', data: [] },
            { name: 'Upload',       type: 'area', data: [] },
            { name: 'WAN Download', type: 'area', data: [] },
            { name: 'WAN Upload',   type: 'area', data: [] },
        ],
        colors: [COLOR_DOWN, COLOR_UP, COLOR_DOWN, COLOR_UP],
        stroke: { curve: 'smooth', width: [2, 2, 2, 2], dashArray: [0, 0, 5, 5] },
        fill: {
            type: 'gradient',
            gradient: {
                shadeIntensity: 0.4,
                opacityFrom: [0.5, 0.5, 0.8, 0.8],
                opacityTo: [0.08, 0.08, 0.3, 0.3],
                stops: [0, 95],
            },
        },
        markers: { size: 0 },
        dataLabels: { enabled: false },
        xaxis: {
            type: 'datetime',
            min: Date.now() - HISTORY_MINUTES * 60000,
            max: Date.now(),
            // Built-in labels re-pick their ticks as the window slides; chart-slide.js draws the time
            // labels on a fixed grid instead. datetimeUTC false marks the x values
            // as real instants for the shared tooltip and marks (noTime.onWallClock); ApexCharts defaults it to true.
            labels: { show: false, datetimeUTC: false },
            axisBorder: { show: false },
            axisTicks: { show: false },
        },
        yaxis: {
            min: 0,
            max: v => Math.max(v * 1.1, 1000),
            labels: {
                style: { colors: '#9ca3af', fontSize: '10px' },
                formatter: v => formatBpsAxis(v),
                offsetX: -10,
            },
            axisBorder: { show: false },
            axisTicks: { show: false },
        },
        grid: {
            borderColor: '#374151',
            strokeDashArray: 3,
            padding: { left: 3, right: 26, top: -8, bottom: 12 },
            xaxis: { lines: { show: false } },
        },
        // On a phone the plot runs to the card's right edge (the container bleeds into the card
        // padding there); the value axis stays, so the left keeps its room.
        responsive: [{
            breakpoint: 1024,
            options: {
                // Right never negative: the plot then runs past the SVG, which clips the newest seconds.
                grid: { padding: { left: -8, right: 0, top: -8, bottom: 12 } },
            },
        }],
        legend: { show: false },
        tooltip: {
            theme: 'dark',
            shared: true,
            x: { formatter: (val) => noTime.time(val, { hour: '2-digit', minute: '2-digit', second: '2-digit' }) },
            custom: (ctx) => valueSortedTooltip(ctx, { format: v => formatBps(v) }),
            y: [bpsFormatter, bpsFormatter, bpsFormatter, bpsFormatter],
        },
        noData: { text: 'Waiting for a reading...', style: { color: '#64748b', fontSize: '13px' } },
    };
}

function toPoint(p) {
    return {
        time: new Date(p.time).getTime(),
        down: p.downloadBps ?? null,
        up: p.uploadBps ?? null,
        wanDown: p.wanDownloadBps ?? null,
        wanUp: p.wanUploadBps ?? null,
    };
}

function hasWan(p) { return p.wanDown != null || p.wanUp != null; }

// A WAN sample gap past this is a coverage break: the dashed line ends instead of bridging it.
const MAX_WAN_GAP_MS = 15000;

// One total series' value at an arbitrary instant, interpolated between its surrounding points.
function seriesAt(pts, t, key) {
    let before = null, after = null;
    for (const p of pts) {
        if (p[key] == null) continue;
        if (p.time <= t) before = p;
        else { after = p; break; }
    }
    if (before && after && after.time > before.time) {
        const f = (t - before.time) / (after.time - before.time);
        return before[key] + (after[key] - before[key]) * f;
    }
    return (before ?? after)?.[key] ?? null;
}

// The WAN pair is drawn area-conserved under the total, not as its own polyline: within each WAN
// window the measured bytes are redistributed along the total curve's shape (wan = total x scale,
// scale = window's WAN bytes / area under the total, capped at 1). The raw windows are coarser
// than the totals, so drawing them directly puts flat blocks through the totals' spikes - crossing
// a line WAN physically cannot cross (it rides the same port/radio). Render-time only: the
// buffers keep the raw measurements, and the area under the dashes stays the measured bytes.
function reshapeWanSeries(wanPts, pts, wanKey, totKey, maxGapMs = MAX_WAN_GAP_MS) {
    const src = wanPts.filter(p => p[wanKey] != null);
    const out = [];
    const pushGap = () => { if (out.length && out[out.length - 1].y != null) out.push({ x: out[out.length - 1].x + 1, y: null }); };
    for (let i = 0; i < src.length; i++) {
        const a = src[i], b = src[i + 1];
        if (!b || b.time - a.time <= 0 || b.time - a.time > maxGapMs) {
            // No window ahead: a lone sample still shows, clamped pointwise, then the line breaks.
            if (!out.length || out[out.length - 1].x < a.time) {
                const tot = seriesAt(pts, a.time, totKey);
                out.push({ x: a.time, y: tot != null ? Math.min(a[wanKey], tot) : a[wanKey] });
            }
            pushGap();
            continue;
        }
        const times = [a.time];
        for (const p of pts) if (p.time > a.time && p.time < b.time) times.push(p.time);
        times.push(b.time);
        const tot = times.map(t => seriesAt(pts, t, totKey) ?? 0);
        let area = 0;
        for (let k = 1; k < times.length; k++)
            area += (tot[k - 1] + tot[k]) / 2 * (times[k] - times[k - 1]);
        const avgTot = area / (b.time - a.time);
        const avgWan = (a[wanKey] + b[wanKey]) / 2;
        const scale = avgTot > 0 ? Math.min(1, avgWan / avgTot) : 0;
        for (let k = 0; k < times.length; k++) {
            // The segment's first point duplicates the previous segment's end; keep that one.
            if (k === 0 && out.length && out[out.length - 1].x >= times[0]) continue;
            // No totals under this window: nothing to conserve against, so draw the measured
            // rate flat (as the lone-sample branch does) rather than scaling real WAN to zero.
            out.push({ x: times[k], y: avgTot > 0 ? tot[k] * scale : avgWan });
        }
    }
    return out;
}

function updateChart() {
    if (!chart || (buffer.length === 0 && wanBuffer.length === 0)) return;
    if (tooltipShowing()) return;
    const now = Date.now();
    lastDrawAt = now;
    // Drawn LEAD_MS past the right edge: the plot slides left until the next render.
    const ahead = now + LEAD_MS;
    const pts = [...buffer];
    const last = pts[pts.length - 1];
    // Carry the newest reading out to the live edge, so the line reaches the right of the plot
    // and its end is what the device is doing now, not the last fold.
    const edge = liveEdge && (!last || liveEdge.time > last.time) ? liveEdge : last;
    if (edge && (!last || now - last.time > 1000)) pts.push({ time: ahead, down: edge.down, up: edge.up });
    const wanPts = [...wanBuffer];
    const wanLast = wanPts[wanPts.length - 1];
    // The WAN edge only stands in while fresh: coverage lapsing ends the dashed lines instead
    // of flat-lining a stale measurement, so its carry stops where it goes stale.
    const wEdge = wanEdge && (!wanLast || wanEdge.time > wanLast.time) ? wanEdge : wanLast;
    if (wEdge && now - wEdge.time <= WAN_EDGE_MAX_MS && (!wanLast || now - wanLast.time > 1000))
        wanPts.push({ time: Math.min(ahead, wEdge.time + WAN_EDGE_MAX_MS), wanDown: wEdge.wanDown, wanUp: wEdge.wanUp });
    const min = now - HISTORY_MINUTES * 60000;
    // One updateOptions carries the series: a separate updateSeries is a second full render.
    // Types stated, as at mount, so the merge cannot change them.
    chart.updateOptions({
        xaxis: { min, max: now },
        series: [
            { name: 'Download',     type: 'area', data: totalsShown() ? pts.map(p => ({ x: p.time, y: p.down })) : [] },
            { name: 'Upload',       type: 'area', data: totalsShown() ? pts.map(p => ({ x: p.time, y: p.up })) : [] },
            { name: 'WAN Download', type: 'area', data: reshapeWanSeries(wanPts, pts, 'wanDown', 'down') },
            { name: 'WAN Upload',   type: 'area', data: reshapeWanSeries(wanPts, pts, 'wanUp', 'up') },
        ],
    }, false, false, false);
    slide.rendered(min, now, 1);
}

function trim() {
    const cutoff = Date.now() - HISTORY_MINUTES * 60000;
    buffer = buffer.filter(p => p.time >= cutoff);
    wanBuffer = wanBuffer.filter(p => p.time >= cutoff);
    for (const p of buffer) if (p.time > lastSampleTime) lastSampleTime = p.time;
    for (const p of wanBuffer) if (p.time > lastWanSampleTime) lastWanSampleTime = p.time;
}

// ---- History mode ----
// Drawn on the viewer's wall clock (noTime.toChart), where live mode keeps real-time x.

// The live chart's options as they are, so the totals, the WAN pair, and their fills draw the same
// in both modes. Only the time axis, the tooltip's time, and the empty text differ.
function buildHistoryOpts(history, caption) {
    const opts = buildOpts();
    const bpsFormatter = { formatter: v => formatBps(v) };
    // The peaks render last so their thin lines sit over the fills. They are areas with no fill,
    // never 'line': a mixed-type chart changes how ApexCharts fills the areas beside them.
    opts.series = [
        ...opts.series,
        { name: 'Peak Download', type: 'area', data: [] },
        { name: 'Peak Upload',   type: 'area', data: [] },
    ];
    opts.colors = [...opts.colors, COLOR_DOWN, COLOR_UP];
    opts.stroke.width = [...opts.stroke.width, 1, 1];
    opts.stroke.dashArray = [...opts.stroke.dashArray, 0, 0];
    opts.fill.gradient.opacityFrom = [...opts.fill.gradient.opacityFrom, 0, 0];
    opts.fill.gradient.opacityTo = [...opts.fill.gradient.opacityTo, 0, 0];
    opts.xaxis = {
        type: 'datetime',
        min: noTime.toChart(new Date(history.from).getTime()),
        max: noTime.toChart(new Date(history.to).getTime()),
        labels: noTime.timeAxisLabels({ style: { colors: '#9ca3af', fontSize: '10px' } }),
        axisBorder: { show: false },
        axisTicks: { show: false },
        tooltip: { enabled: false },
        title: caption.option(),
    };
    opts.grid.padding = { left: 3, right: 12, top: -8, bottom: 0 };
    opts.responsive = [{ breakpoint: 1024, options: { grid: { padding: { left: -8, right: 4, top: -8, bottom: 0 } } } }];
    // A window is labeled by its start; the date matters once the range spans days.
    opts.tooltip.x = { formatter: noTime.chartTooltipFormatter(false) };
    opts.tooltip.y = [bpsFormatter, bpsFormatter, bpsFormatter, bpsFormatter, bpsFormatter, bpsFormatter];
    opts.noData = { text: 'No throughput recorded in this range', style: { color: '#64748b', fontSize: '13px' } };
    return opts;
}

// A missing window is a client that was gone, so the lines break there instead of bridging it.
// Gaps are measured in real time; the points come out in chart x.
function withGaps(points, windowMs, pick) {
    const out = [];
    let prev = null;
    for (const p of points) {
        const t = new Date(p.time).getTime();
        if (prev != null && t - prev > windowMs * 1.5) out.push({ x: noTime.toChart(prev + windowMs), y: null });
        out.push({ x: noTime.toChart(t), y: pick(p) });
        prev = t;
    }
    return out;
}

// reshapeWanSeries works in real time (live mode draws it as is), so history maps its output after.
const onChart = pts => pts.map(p => ({ ...p, x: noTime.toChart(p.x) }));

function historySeries(history) {
    const pts = history.points || [];
    const w = history.windowMs || 60000;
    // The WAN pair goes through the live chart's own reshape, so it sits inside the totals the
    // same way; a missing window breaks it, as the totals break.
    const totals = pts.map(p => ({ time: new Date(p.time).getTime(), down: p.downloadBps, up: p.uploadBps }));
    const wanPts = pts
        .filter(p => p.wanDownloadBps != null || p.wanUploadBps != null)
        .map(p => ({ time: new Date(p.time).getTime(), wanDown: p.wanDownloadBps, wanUp: p.wanUploadBps }));
    return [
        { name: 'Download',      data: totalsShown() ? withGaps(pts, w, p => p.downloadBps) : [] },
        { name: 'Upload',        data: totalsShown() ? withGaps(pts, w, p => p.uploadBps) : [] },
        { name: 'WAN Download',  data: onChart(reshapeWanSeries(wanPts, totals, 'wanDown', 'down', w * 1.5)) },
        { name: 'WAN Upload',    data: onChart(reshapeWanSeries(wanPts, totals, 'wanUp', 'up', w * 1.5)) },
        { name: 'Peak Download', data: history.hasPeaks && totalsShown() ? withGaps(pts, w, p => p.peakDownloadBps) : [] },
        { name: 'Peak Upload',   data: history.hasPeaks && totalsShown() ? withGaps(pts, w, p => p.peakUploadBps) : [] },
    ];
}

// Speed tests in the accent color: they are not health events, so no severity color fits.
function applyMarks(history) {
    const accent = getComputedStyle(document.documentElement).getPropertyValue('--accent-color').trim() || '#E56B11';
    markLayer?.apply((history.marks || []).map(m => ({ ...m, color: accent })), {});
}

async function mountHistory(el, gen, history, dotNet) {
    currentHistory = history;
    historyCaption = createAxisDateCaption({
        charts: () => [chart],
        window: () => ({ from: new Date(currentHistory.from), to: new Date(currentHistory.to) }),
    });
    chart = new ApexCharts(el, buildHistoryOpts(history, historyCaption));
    await chart.render();
    if (gen !== mountGen) return true;
    chart.updateSeries(historySeries(history), false);
    // A click on a speed test opens the result in Test Results.
    markLayer = createMarkLayer({
        charts: () => [[chart, el]],
        onAction: dotNet
            ? (m) => dotNet.invokeMethodAsync('OpenSpeedResultFromChart', m.actionId, new Date(m.time).getTime())
                .catch(e => console.warn('Speed test result could not be opened', e))
            : undefined,
    });
    applyMarks(history);
    return true;
}

// The WAN view draws the totals and their peaks as empty series rather than hiding them: the live
// chart re-renders on every reading, and empty data holds where a hide may not. The WAN
// pair is still shaped against the totals, so it draws the same in both views.
const totalsShown = () => view !== 'wan';

/** WAN | LAN + WAN, from the switch under the chart. Redraws at once in either mode. */
export function setView(next) {
    view = next === 'wan' ? 'wan' : 'lan';
    if (!chart) return;
    if (mode === 'history' && currentHistory) chart.updateSeries(historySeries(currentHistory), false);
    else if (mode === 'live') updateChart();
}

/** The same range re-pulled, drawn in place: the window moves up to now and new windows land.
 *  Skipped while the value tooltip is open; the next refresh brings it. */
export function updateHistory(history) {
    if (!chart || mode !== 'history' || tooltipShowing()) return;
    currentHistory = history;
    chart.updateOptions({
        xaxis: { min: noTime.toChart(new Date(history.from).getTime()), max: noTime.toChart(new Date(history.to).getTime()) },
    }, false, false, false);
    chart.updateSeries(historySeries(history), false);
    // The caption before the marks: its redraw recreates the label nodes the marks bind to.
    historyCaption?.apply();
    markLayer?.reset();
    applyMarks(history);
}

/** Mounts into a container. Live, with the window's history:
 *  `{ points: [{time, downloadBps, uploadBps}], wanPoints: [{time, wanDownloadBps, wanUploadBps}], dotNet }`;
 *  dotNet receives RefillLiveChartFromJs after a stall, and answers with setHistory.
 *  History, with `{ history: {from, to, windowMs, hasPeaks, points, marks}, dotNet }` instead;
 *  dotNet receives OpenSpeedResultFromChart when a speed test mark is clicked.
 *  False when the container is not in the DOM, so the caller can try again on its next render. */
export async function mount(containerId, opts) {
    dispose();
    const gen = ++mountGen;
    elId = containerId;
    const el = document.getElementById(containerId);
    if (!el) return false;
    view = opts?.view === 'wan' ? 'wan' : 'lan';
    // Both modes hold off redrawing under an open tooltip, which needs the pointer tracked.
    mouseMoveHandler = (e) => { lastMouse = { x: e.clientX, y: e.clientY }; };
    mouseLeaveHandler = () => { lastMouse = null; };
    // Render at "now" as the pointer arrives, before a tooltip can open: the hold then has no
    // slide to snap back from, which read as the chart jumping back in time.
    mouseEnterHandler = () => { if (mode === 'live' && slide.isShifted()) updateChart(); };
    el.addEventListener('mousemove', mouseMoveHandler);
    el.addEventListener('mouseleave', mouseLeaveHandler);
    el.addEventListener('mouseenter', mouseEnterHandler);
    if (opts?.history) {
        mode = 'history';
        return await mountHistory(el, gen, opts.history, opts.dotNet);
    }
    mode = 'live';
    liveDotNet = opts?.dotNet ?? null;
    buffer = (opts?.points || []).map(toPoint).sort((a, b) => a.time - b.time);
    wanBuffer = (opts?.wanPoints || []).map(toPoint).filter(hasWan).sort((a, b) => a.time - b.time);
    lastSampleTime = 0;
    lastWanSampleTime = 0;
    liveEdge = null;
    wanEdge = null;
    trim();
    chart = new ApexCharts(el, buildOpts());
    await chart.render();
    if (gen !== mountGen) return true;
    updateChart();
    scrollTimer = setInterval(() => { if (Date.now() - lastDrawAt >= BACKSTOP_AFTER_MS) updateChart(); }, BACKSTOP_MS);
    return true;
}

/** The newest reading, shown at the live edge at once; the folded point for it arrives via push. */
export function setLive(sample) {
    if (!chart || mode !== 'live') return;
    const p = toPoint(sample);
    if (liveEdge && !(p.time > liveEdge.time)) return;
    liveEdge = p;
    if (hasWan(p)) wanEdge = p;
    updateChart();
}

/** One live reading. Strictly newer than the last, so a repeated poll of the same sample is a no-op. */
export function push(sample) {
    if (!chart || mode !== 'live') return;
    const p = toPoint(sample);
    dbg('push', { at: new Date(p.time).toLocaleTimeString(), down: p.down, up: p.up, wanDown: p.wanDown, accepted: p.time > lastSampleTime });
    if (p.time > lastSampleTime) {
        buffer.push(p);
    }
    if (hasWan(p) && p.time > lastWanSampleTime) {
        wanBuffer.push(p);
    }
    trim();
    updateChart();
}

/** Re-pulled history merged under the live tail, so a gap that filled after the buffer scrolled past
 *  it appears; the newest live samples stay ahead of what the store has caught up to. */
export function setHistory(points, wanPoints) {
    if (!chart || mode !== 'live') return;
    const hist = (points || []).map(toPoint).sort((a, b) => a.time - b.time);
    const newest = hist.length ? hist[hist.length - 1].time : 0;
    dbg('history', { points: hist.length, wanPoints: (wanPoints || []).length, newest: newest ? new Date(newest).toLocaleTimeString() : null,
        liveTailKept: buffer.filter(p => p.time > newest).length, last3: hist.slice(-3) });
    buffer = hist.concat(buffer.filter(p => p.time > newest));
    const wanHist = (wanPoints || []).map(toPoint).filter(hasWan).sort((a, b) => a.time - b.time);
    const wanNewest = wanHist.length ? wanHist[wanHist.length - 1].time : 0;
    wanBuffer = wanHist.concat(wanBuffer.filter(p => p.time > wanNewest));
    trim();
    catchUp.done();
    updateChart();
}

export function dispose() {
    if (scrollTimer) { clearInterval(scrollTimer); scrollTimer = null; }
    slide.dispose();
    catchUp.done();
    liveDotNet = null;
    const el = elId ? document.getElementById(elId) : null;
    if (el && mouseMoveHandler) el.removeEventListener('mousemove', mouseMoveHandler);
    if (el && mouseLeaveHandler) el.removeEventListener('mouseleave', mouseLeaveHandler);
    if (el && mouseEnterHandler) el.removeEventListener('mouseenter', mouseEnterHandler);
    mouseMoveHandler = null;
    mouseLeaveHandler = null;
    mouseEnterHandler = null;
    lastMouse = null;
    if (chart) { chart.destroy(); chart = null; }
    buffer = [];
    wanBuffer = [];
    lastSampleTime = 0;
    lastWanSampleTime = 0;
    liveEdge = null;
    wanEdge = null;
    mode = 'live';
    markLayer?.dispose();
    markLayer = null;
    currentHistory = null;
    historyCaption = null;
}
