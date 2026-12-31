// Starlink terminal time-series charts: power draw, ping drop rate, obstruction,
// outage seconds, GPS satellites, alignment offset.
// Same control pattern as cellular-charts.js and cm-charts.js.

import ApexCharts from '/_content/Blazor-ApexCharts/js/apexcharts.esm.js';
import { computeStats, renderStatsTable as renderTable } from './chart-stats.js?v=16';
import { valueSortedTooltip, tooltipHeld, alignedPoints } from './chart-tooltip.js?v=22';
import { renderFilterReset, isFiltered, attachSeriesFocus } from './chart-filter.js?v=7';
import { createAxisDateCaption } from './chart-axis-date.js?v=7';
import { syncIdentity } from './chart-sync.js?v=9';
import { awaitContainer } from './chart-mount.js?v=1';
import { loadWindowHours, saveWindowHours, markActiveRange, notifyWindowMoved, syncForwardArrow, shiftDelta } from './chart-window.js?v=4';
import { detailsTableHtml, fmtUptime } from './detail-table.js?v=1';
import { yAxisLabels } from './chart-format.js?v=4';
import { createEvenAxes } from './chart-even-axes.js?v=2';
import { createReveal } from './chart-reveal.js?v=1';

// Storage scope for this tab's remembered time window.
const WINDOW_TAB = 'starlink';

const PALETTE = window.Apex?.colors || ['#2ba89a', '#3b82f6', '#a78bfa', '#ef5858', '#f59e0b', '#10b981'];
const _esc = document.createElement('span');
function escapeHtml(s) { _esc.textContent = s; return _esc.innerHTML; }

const POLL_INTERVALS = { 0: 10000, 1: 10000, 6: 15000, 24: 30000, 168: 60000, 720: 60000 };
const RANGE_MS = { 0: 15*60000, 1: 3600000, 6: 6*3600000, 24: 86400000, 168: 7*86400000, 720: 30*86400000 };

let powerChart = null;
let dropChart = null;
let obstructionChart = null;
let outageChart = null;
let gpsChart = null;
let alignmentChart = null;
let pollTimer = null;
let currentRangeHours = 24;
let windowOffset = 0;
let isCustomRange = false;
let customFrom = null;
let customTo = null;
let containerId = null;
let fetchController = null;
let deviceMeta = [];
let visibility = {};
let visibilityObserver = null;
let isInViewport = true;
let lastData = null;

const axisDate = createAxisDateCaption({ charts: () => [powerChart, dropChart, obstructionChart, outageChart, gpsChart, alignmentChart], window: effectiveWindow });

// Every chart this tab stacks shares one group - see chart-sync.js.
const SYNC_GROUP = 'starlink';

// The stacked plots share one left edge on a desktop: see chart-even-axes.js.
const scheduleEvenAxes = createEvenAxes(() => document.getElementById(containerId));

function baseOpts(height, yFormatter, extra, group = SYNC_GROUP) {
    return {
        chart: {
            type: 'area', height,
            ...syncIdentity(group),
            background: 'transparent',
            toolbar: { show: false },
            zoom: { enabled: !matchMedia('(pointer:coarse)').matches, type: 'x', allowMouseWheelZoom: false },
            events: { beforeZoom: (ctx, opts) => applyDragZoom(opts?.xaxis), mounted: scheduleEvenAxes, updated: scheduleEvenAxes },
            animations: { enabled: false },
        },
        stroke: { curve: 'smooth', width: 2 },
        fill: {
            type: 'gradient',
            gradient: { shadeIntensity: 0.3, opacityFrom: 0.4, opacityTo: 0.05 },
        },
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
            labels: yAxisLabels(yFormatter),
        },
        grid: { borderColor: '#374151', strokeDashArray: 3, padding: { left: 0 } },
        legend: { show: false },
        tooltip: { theme: 'dark', shared: true, x: { formatter: noTime.chartTooltipFormatter() }, custom: valueSortedTooltip },
        noData: { text: 'No data in this time range', style: { color: '#64748b' } },
        ...extra,
    };
}

function buildQueryParams() {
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

async function fetchData() {
    if (fetchController) fetchController.abort();
    fetchController = new AbortController();
    try {
        const resp = await fetch(`/api/monitoring/starlink-chart?${buildQueryParams()}`,
            { signal: fetchController.signal });
        if (!resp.ok) return null;
        return await resp.json();
    } catch (e) {
        if (e.name === 'AbortError') return null;
        return null;
    }
}

function renderBadges(container) {
    const el = container.querySelector('.starlink-filter-badges');
    if (!el) return;
    attachSeriesFocus(container, {
        chips: el, chipKey: 'device', stats: () => container.querySelector('.starlink-stats-table'),
        ids: () => deviceMeta.map(m => m.id),
        seriesOf: id => { const m = deviceMeta.find(x => String(x.id) === String(id)); return m ? [m.label, m.label + ' (avg)', m.label + ' (max)'] : []; },
        isShown: id => visibility[id] !== false,
    });
    if (deviceMeta.length <= 1) { el.innerHTML = ''; return; }
    el.innerHTML = deviceMeta.map(m => {
        const vis = visibility[m.id] !== false;
        return `<button class="wan-filter-badge ${vis ? 'active' : 'inactive'}" data-device="${m.id}">
            <span class="wan-badge-dot" style="background-color: ${m.color}"></span>
            <span>${escapeHtml(m.label)}</span>
        </button>`;
    }).join('');
    if (!el._delegated) {
        el._delegated = true;
        el.addEventListener('click', (e) => {
            const btn = e.target.closest('button[data-device]');
            if (!btn) return;
            const id = btn.dataset.device;
            if (e.ctrlKey || e.metaKey) {
                visibility[id] = visibility[id] === false ? undefined : false;
            } else {
                const allVis = deviceMeta.every(m => visibility[m.id] !== false);
                const onlyThis = visibility[id] !== false
                    && deviceMeta.filter(m => m.id !== id).every(m => visibility[m.id] === false);
                if (onlyThis) { visibility = {}; }
                else if (allVis) { deviceMeta.forEach(m => visibility[m.id] = m.id === id); }
                else { visibility[id] = visibility[id] === false; }
            }
            updateVisibility();
            renderBadges(container);
            renderStatsTable(container, false);
        });
    }

    // Last: the chip rebuild above wipes the row, so the reset is re-added after it.
    renderFilterReset(el, isFiltered(visibility), () => { visibility = {}; updateVisibility(); renderBadges(container); renderStatsTable(container, false); });
}

const pct = v => v != null ? v * 100 : null;

// Draws exactly the terminals that should be on screen, in one update per chart.
//
// This used to call showSeries/hideSeries per terminal per series on all six charts, and each of
// those is a full redraw. Colors come from deviceMeta, which holds each terminal's palette slot
// from the full list, so filtering never re-colors what stays on screen.
function updateVisibility() {
    const devices = (lastData?.devices || []).filter(d => visibility[d.id] !== false);
    const colorOf = d => deviceMeta.find(x => x.id === d.id)?.color || PALETTE[0];
    const powerSeries = [];
    const dropSeries = [];
    const obstructionSeries = [];
    const outageSeries = [];
    const gpsSeries = [];
    const alignmentSeries = [];
    devices.forEach(d => {
        const color = colorOf(d);
        const map = (sel) => alignedPoints(d.data || [], sel);
        powerSeries.push(
            { name: `${d.label} (avg)`, color, data: map(p => p.powerAvg) },
            { name: `${d.label} (max)`, color, data: map(p => p.powerMax) });
        dropSeries.push(
            { name: `${d.label} (avg)`, color, data: map(p => pct(p.dropAvg)) },
            { name: `${d.label} (max)`, color, data: map(p => pct(p.dropMax)) });
        obstructionSeries.push({ name: d.label, color, data: map(p => pct(p.obstructed)) });
        outageSeries.push({ name: d.label, color, data: map(p => p.outageSeconds) });
        gpsSeries.push({ name: d.label, color, data: map(p => p.gpsSats) });
        alignmentSeries.push({ name: d.label, color, data: map(p => p.alignment) });
    });

    // Solid avg / dashed max per terminal on the paired charts. Positional, so rebuilt against the
    // terminals actually drawn.
    const pairedDash = devices.flatMap(() => [0, 5]);
    if (powerChart) {
        powerChart.updateOptions({ stroke: { curve: 'smooth', width: 2, dashArray: pairedDash } }, false, false, false);
        powerChart.updateSeries(powerSeries, false);
    }
    if (dropChart) {
        dropChart.updateOptions({ stroke: { curve: 'smooth', width: 2, dashArray: pairedDash } }, false, false, false);
        dropChart.updateSeries(dropSeries, false);
    }
    if (obstructionChart) obstructionChart.updateSeries(obstructionSeries, false);
    if (outageChart) outageChart.updateSeries(outageSeries, false);
    if (gpsChart) gpsChart.updateSeries(gpsSeries, false);
    if (alignmentChart) alignmentChart.updateSeries(alignmentSeries, false);
}

// The loading overlay counts every load; the load itself is untouched (see chart-reveal.js).
const reveal = createReveal();
function loadAndUpdate() { return reveal.track(loadAndUpdateCore()); }

/** The page's deep-link framing is done: the overlay drops once the newest load settles. */
export function armReveal() { reveal.arm(); }

/** Overlay back up for framing the page runs after the first reveal; armReveal() ends it. */
export function holdReveal() { reveal.hold(); }

async function loadAndUpdateCore() {
    const data = await fetchData();
    if (!data?.devices) return;
    deviceMeta = data.devices.map((d, i) => ({
        id: d.id, label: d.label, color: PALETTE[i % PALETTE.length],
    }));

    // Before updateVisibility, which draws from it.
    lastData = data;
    // Ahead of the redraw below - see apply().
    axisDate.apply();
    updateVisibility();
    const container = document.getElementById(containerId);
    if (container) {
        renderBadges(container);
        renderDetails(container);
        renderStatsTable(container);
    }
}

const fmtW = v => v != null ? v.toFixed(1) + ' W' : '-';
const fmtPct = v => v != null ? v.toFixed(2) + '%' : '-';
const fmtSec = v => v != null ? v.toFixed(0) + ' s' : '-';
const fmtSats = v => v != null ? v.toFixed(1) : '-';
const fmtDeg = v => v != null ? v.toFixed(2) + '°' : '-';

function renderStatsTable(container, showAll) {
    const el = container.querySelector('.starlink-stats-table');
    if (!el || !lastData?.devices?.length) { if (el) el.innerHTML = ''; return; }

    const rows = lastData.devices.map(d => {
        const pts = d.data || [];
        const power = computeStats(pts.map(p => p.powerAvg).filter(v => v != null));
        const powerMax = computeStats(pts.map(p => p.powerMax).filter(v => v != null));
        const drop = computeStats(pts.map(p => pct(p.dropAvg)).filter(v => v != null));
        const dropMax = computeStats(pts.map(p => pct(p.dropMax)).filter(v => v != null));
        const obstr = computeStats(pts.map(p => pct(p.obstructed)).filter(v => v != null));
        const gps = computeStats(pts.map(p => p.gpsSats).filter(v => v != null));
        const align = computeStats(pts.map(p => p.alignment).filter(v => v != null));
        const outageSum = pts.reduce((s, p) => s + (p.outageSeconds ?? 0), 0);
        const meta = deviceMeta.find(mm => mm.id === d.id);
        return { id: d.id, label: d.label, color: meta?.color || '#9ca3af',
            visible: meta && visibility[meta.id] !== false,
            values: [power?.latest, power?.mean, powerMax?.max,
                drop?.latest, drop?.mean, dropMax?.max,
                obstr?.latest, obstr?.mean, obstr?.max, outageSum,
                gps?.latest, gps?.mean, align?.latest, align?.mean, align?.max] };
    });

    renderTable(el, container, {
        nameHeader: 'Terminal', rows, showAllRows: showAll,
        columns: [
            { header: 'Power Latest', format: fmtW , cls: 'stats-lead' }, { header: 'Power Mean', format: fmtW }, { header: 'Power Max', format: fmtW },
            { header: 'Drop Latest', format: fmtPct , cls: 'stats-lead' }, { header: 'Drop Mean', format: fmtPct }, { header: 'Drop Max', format: fmtPct },
            { header: 'Obstr Latest', format: fmtPct , cls: 'stats-lead' }, { header: 'Obstr Mean', format: fmtPct }, { header: 'Obstr Max', format: fmtPct },
            { header: 'Outage Total', format: fmtSec , cls: 'stats-lead' },
            { header: 'GPS Latest', format: fmtSats , cls: 'stats-lead' }, { header: 'GPS Mean', format: fmtSats },
            { header: 'Align Latest', format: fmtDeg , cls: 'stats-lead' }, { header: 'Align Mean', format: fmtDeg }, { header: 'Align Max', format: fmtDeg },
        ],
        filter: { meta: () => deviceMeta, key: 'id', visibility: () => visibility,
            resetVisibility: () => { visibility = {}; },
            onChanged: (c) => { updateVisibility(); renderBadges(c); renderStatsTable(c, true); } },
    });
}

function isVisible() { return isInViewport; }

function startPoll() {
    stopPoll();
    if (windowOffset !== 0 || isCustomRange) return;
    if (!isVisible()) return;
    pollTimer = setInterval(() => { if (!tooltipHeld(document.getElementById(containerId))) loadAndUpdate(); }, POLL_INTERVALS[currentRangeHours] || 60000);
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

// Grafana-style drag-select on a chart becomes a custom time window,
// synced to the range selector (custom-range button + popover inputs).
function applyDragZoom(xaxis) {
    notifyWindowMoved();
    const container = document.getElementById(containerId);
    if (container && xaxis && Number.isFinite(xaxis.min) && Number.isFinite(xaxis.max) && xaxis.min < xaxis.max) {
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
        loadAndUpdate();
        startPoll();
    }
    // Cancel ApexCharts' client-side zoom; the refetch repaints the selected window
    return { xaxis: { min: undefined, max: undefined } };
}

function selectPresetRange(container, hours) {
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
        const rangeMs = RANGE_MS[hours] || 86400000;
        fromInput.value = toLocalDatetimeString(new Date(now - rangeMs));
        toInput.value = toLocalDatetimeString(new Date(now));
    }
    container.querySelector('[data-popover="custom-range"]')?.classList.remove('open');
    updateCustomLabel(container);
    loadAndUpdate();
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
    loadAndUpdate();
    startPoll();
}

/**
 * Frames an hour around a moment an alert link carried in. A custom range rather than a preset,
 * so a linked window never becomes a remembered one, and an hour rather than the 15 minutes the
 * latency charts use, because these counters move over a shift.
 */
export function frameMoment(isoTimestamp) {
    const ts = new Date(isoTimestamp).getTime();
    if (!Number.isFinite(ts)) return;
    customFrom = new Date(ts - 30 * 60000);
    customTo = new Date(ts + 30 * 60000);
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
    loadAndUpdate();
}

export async function mount(elId) {
    // Reset all state in case unmount didn't complete (Blazor Dispose race)
    stopPoll();
    currentRangeHours = 24;
    windowOffset = 0;
    isCustomRange = false;
    customFrom = null;
    customTo = null;
    deviceMeta = [];
    visibility = {};
    containerId = elId;
    // Read before the await, so the decision is made against the URL this mount was called
    // for. Null leaves this tab's own default standing.
    const restoredHours = loadWindowHours(WINDOW_TAB);
    if (restoredHours !== null) currentRangeHours = restoredHours;

    // Awaited, not read once: Blazor can call mount before it has rendered this tab.
    const container = await awaitContainer(elId);
    if (!container) return;
    // A second mount while this one waited owns the tab now.
    if (containerId !== elId) return;
    reveal.attach(container);

    if (restoredHours !== null) markActiveRange(container, restoredHours);

    const powerEl = container.querySelector('.starlink-power-chart');
    const dropEl = container.querySelector('.starlink-drop-chart');
    const obstructionEl = container.querySelector('.starlink-obstruction-chart');
    const outageEl = container.querySelector('.starlink-outage-chart');
    const gpsEl = container.querySelector('.starlink-gps-chart');
    const alignmentEl = container.querySelector('.starlink-alignment-chart');
    if (!powerEl || !dropEl || !obstructionEl || !outageEl || !gpsEl || !alignmentEl) return;

    if (powerChart) { powerChart.destroy(); powerChart = null; }
    if (dropChart) { dropChart.destroy(); dropChart = null; }
    if (obstructionChart) { obstructionChart.destroy(); obstructionChart = null; }
    if (outageChart) { outageChart.destroy(); outageChart = null; }
    if (gpsChart) { gpsChart.destroy(); gpsChart = null; }
    if (alignmentChart) { alignmentChart.destroy(); alignmentChart = null; }

    powerChart = new ApexCharts(powerEl, {
        ...baseOpts(200, v => v != null ? v.toFixed(0) + ' W' : ''),
        series: [], colors: PALETTE,
    });
    dropChart = new ApexCharts(dropEl, {
        ...baseOpts(160, v => v != null ? v.toFixed(1) + '%' : ''),
        series: [], colors: PALETTE,
    });
    obstructionChart = new ApexCharts(obstructionEl, {
        ...baseOpts(160, v => v != null ? v.toFixed(2) + '%' : ''),
        series: [], colors: PALETTE,
    });
    outageChart = new ApexCharts(outageEl, {
        ...baseOpts(160, v => v != null ? v.toFixed(0) + ' s' : ''),
        series: [], colors: PALETTE,
    });
    gpsChart = new ApexCharts(gpsEl, {
        ...baseOpts(160, v => v != null ? v.toFixed(0) : ''),
        series: [], colors: PALETTE,
    });
    alignmentChart = new ApexCharts(alignmentEl, {
        ...baseOpts(160, v => v != null ? v.toFixed(1) + '°' : ''),
        series: [], colors: PALETTE,
    });

    await powerChart.render();
    await dropChart.render();
    await obstructionChart.render();
    await outageChart.render();
    await gpsChart.render();
    await alignmentChart.render();

    container.querySelectorAll('[data-range]').forEach(btn => {
        btn.addEventListener('click', () => {
            const hours = parseInt(btn.dataset.range);
            // Saved HERE rather than in selectPresetRange: a deep link's framing calls that
            // too, and a window the link chose must not become a remembered preference.
            saveWindowHours(WINDOW_TAB, hours);
            notifyWindowMoved();
            selectPresetRange(container, hours);
        });
    });

    syncForwardArrow(container, getEffectiveTo());
    container.querySelectorAll('[data-shift]').forEach(btn => {
        btn.addEventListener('click', () => { notifyWindowMoved(); shiftWindow(container, btn.dataset.shift); });
    });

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
        notifyWindowMoved();
        customFrom = from;
        customTo = to;
        isCustomRange = true;
        windowOffset = 0;
        container.querySelectorAll('[data-range]').forEach(b => b.classList.remove('active'));
        popover?.classList.remove('open');
        updateCustomLabel(container);
        loadAndUpdate();
        startPoll();
    });

    document.addEventListener('click', (e) => {
        if (!popover?.classList.contains('open')) return;
        const customBtn = container.querySelector('[data-action="custom-range"]');
        if (popover.contains(e.target) || customBtn?.contains(e.target)) return;
        popover.classList.remove('open');
    });

    visibilityObserver = new IntersectionObserver(([entry]) => {
        const was = isVisible();
        isInViewport = entry.isIntersecting;
        if (isVisible() && !was) { loadAndUpdate(); startPoll(); }
        else if (!isVisible() && was) { stopPoll(); }
    }, { threshold: 0 });
    visibilityObserver.observe(container);

    await loadAndUpdate();
    startPoll();
}

export function soloDevice(deviceId) {
    if (!deviceMeta.length) return;
    deviceMeta.forEach(m => { visibility[m.id] = m.id === deviceId; });
    updateVisibility();
    const container = document.getElementById(containerId);
    if (container) { renderBadges(container); renderStatsTable(container, false); }
}

export function unmount() {
    reveal.detach();
    stopPoll();
    if (visibilityObserver) { visibilityObserver.disconnect(); visibilityObserver = null; }
    if (fetchController) { fetchController.abort(); fetchController = null; }
    if (powerChart) { powerChart.destroy(); powerChart = null; }
    if (dropChart) { dropChart.destroy(); dropChart = null; }
    if (obstructionChart) { obstructionChart.destroy(); obstructionChart = null; }
    if (outageChart) { outageChart.destroy(); outageChart = null; }
    if (gpsChart) { gpsChart.destroy(); gpsChart = null; }
    if (alignmentChart) { alignmentChart.destroy(); alignmentChart = null; }
    containerId = null;
    deviceMeta = [];
    visibility = {};
    lastData = null;
    currentRangeHours = 24;
    windowOffset = 0;
    isCustomRange = false;
    customFrom = null;
    customTo = null;
    isInViewport = true;
}

// Current state under the charts. A column no dish fills is dropped.
function renderDetails(container) {
    const el = container.querySelector('.starlink-details');
    if (!el) return;

    el.innerHTML = detailsTableHtml(lastData?.devices || [], [
        { header: 'Terminal', cell: d => escapeHtml(d.label), always: true },
        { header: 'Uptime', cell: d => fmtUptime(d.current?.uptimeSeconds) },
        { header: 'Ethernet', cell: d => d.current?.ethSpeedMbps != null ? `${d.current.ethSpeedMbps} Mbps` : null },
        { header: 'GPS Satellites', cell: d => d.current?.gpsSats ?? null },
        { header: 'Obstruction', cell: d => d.current?.obstructed != null ? `${(d.current.obstructed * 100).toFixed(2)}%` : null },
        { header: 'Active Alerts', cell: d => d.current?.alertCount ?? null },
    ]);
}
