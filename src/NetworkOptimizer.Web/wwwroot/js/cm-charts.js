// Cable modem signal time-series charts: DS Power, DS SNR, US Power, Uncorrectable Errors.
// Same control pattern as cellular-charts.js.

import ApexCharts from '/_content/Blazor-ApexCharts/js/apexcharts.esm.js';
import { computeStats, renderStatsTable as renderTable } from './chart-stats.js?v=16';
import { valueSortedTooltip, tooltipHeld, alignedPoints } from './chart-tooltip.js?v=22';
import { renderFilterReset, isFiltered, attachSeriesFocus } from './chart-filter.js?v=7';
import { createAxisDateCaption } from './chart-axis-date.js?v=7';
import { syncIdentity } from './chart-sync.js?v=9';
import { awaitContainer } from './chart-mount.js?v=1';
import { loadWindowHours, saveWindowHours, markActiveRange, notifyWindowMoved, syncForwardArrow, shiftDelta } from './chart-window.js?v=4';
import { detailsTableHtml, fmtUptime } from './detail-table.js?v=1';
import { createMarkLayer } from './chart-event-marks.js?v=17';
import { renderSpectrum, disposeSpectrum } from './cm-spectrum.js?v=7';
import { yAxisLabels } from './chart-format.js?v=4';
import { createEvenAxes } from './chart-even-axes.js?v=2';
import { createReveal } from './chart-reveal.js?v=1';

// Storage scope for this tab's remembered time window.
const WINDOW_TAB = 'cm';

const PALETTE = window.Apex?.colors || ['#4269d0', '#efb118', '#ff725c', '#6cc5b0', '#3ca951', '#ff8ab7'];
const _esc = document.createElement('span');
function escapeHtml(s) { _esc.textContent = s; return _esc.innerHTML; }

const POLL_INTERVALS = { 0: 10000, 1: 10000, 6: 15000, 24: 30000, 168: 60000, 720: 60000 };
const RANGE_MS = { 0: 15*60000, 1: 3600000, 6: 6*3600000, 24: 86400000, 168: 7*86400000, 720: 30*86400000 };

let dsPowerChart = null;
let dsSnrChart = null;
let usPowerChart = null;
let errorsChart = null;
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
let lastEvents = [];
let markResizeTimer = null;

const axisDate = createAxisDateCaption({ charts: () => [dsPowerChart, dsSnrChart, usPowerChart, errorsChart], window: effectiveWindow });

// Every chart this tab stacks shares one group - see chart-sync.js.
const SYNC_GROUP = 'cm';

// The modem's own logged events (T3/T4 timeouts and the like) as marks on every chart, for modems
// that report an event log.
const markLayer = createMarkLayer({
    charts: () => {
        const container = document.getElementById(containerId);
        return [
            [dsPowerChart, container?.querySelector('.cm-ds-power-chart')],
            [dsSnrChart, container?.querySelector('.cm-ds-snr-chart')],
            [usPowerChart, container?.querySelector('.cm-us-power-chart')],
            [errorsChart, container?.querySelector('.cm-errors-chart')],
        ].filter(([chart]) => chart);
    },
});

function applyAnnotations() {
    markLayer.apply(lastEvents, visibility);
}

// A narrower plot fits fewer marks before they collide, so the folds have to be recomputed.
function onMarkResize() {
    clearTimeout(markResizeTimer);
    markResizeTimer = setTimeout(applyAnnotations, 200);
}

// The stacked plots share one left edge on a desktop: see chart-even-axes.js.
const scheduleEvenAxes = createEvenAxes(() => document.getElementById(containerId));

function baseOpts(height, yFormatter, extra, group = SYNC_GROUP) {
    const base = {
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
        tooltip: { theme: 'dark', shared: true, x: { formatter: noTime.chartTooltipFormatter() }, custom: valueSortedTooltip,
            y: { formatter: yFormatter } },
        noData: { text: 'No data in this time range', style: { color: '#64748b' } },
    };
    if (extra?.yaxis) {
        base.yaxis = { ...base.yaxis, ...extra.yaxis };
        const { yaxis, ...rest } = extra;
        Object.assign(base, rest);
    } else if (extra) {
        Object.assign(base, extra);
    }
    return base;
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
        const resp = await fetch(`/api/monitoring/cm-chart?${buildQueryParams()}`,
            { signal: fetchController.signal });
        if (!resp.ok) return null;
        return await resp.json();
    } catch (e) {
        if (e.name === 'AbortError') return null;
        return null;
    }
}

function renderBadges(container) {
    const el = container.querySelector('.cm-filter-badges');
    if (!el) return;
    attachSeriesFocus(container, {
        chips: el, chipKey: 'device', stats: () => container.querySelector('.cm-stats-table'),
        ids: () => deviceMeta.map(m => m.id),
        seriesOf: id => { const m = deviceMeta.find(x => String(x.id) === String(id)); return m ? [m.label, m.label + ' Uncorrectable', m.label + ' Correctable'] : []; },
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
            renderSpectrumCards(container);
            renderStatsTable(container, false);
            renderEventLog(container);
        });
    }

    // Last: the chip rebuild above wipes the row, so the reset is re-added after it.
    renderFilterReset(el, isFiltered(visibility), () => { visibility = {}; updateVisibility(); renderBadges(container); renderSpectrumCards(container); renderEventLog(container); renderStatsTable(container, false); });
}

// Downstream, upstream and the two error counts each get their own color per modem, so the four
// charts stay readable side by side. Indexed by the modem's place in the full list, so filtering
// never re-colors a line.
const COLOR_SETS = [
    { ds: PALETTE[0], us: PALETTE[4], uncorr: PALETTE[2], corr: PALETTE[1] },
    { ds: PALETTE[6], us: PALETTE[3], uncorr: PALETTE[12], corr: PALETTE[11] },
    { ds: PALETTE[10], us: PALETTE[18], uncorr: PALETTE[19], corr: PALETTE[13] },
];

// Draws exactly the modems that should be on screen, in one update per chart.
//
// This used to call showSeries/hideSeries per modem per series, and each of those is a full
// redraw. No single-modem short-circuit: this is the draw path now, not just the toggle path.
function updateVisibility() {
    const all = lastData?.devices || [];
    const devices = all.filter(d => visibility[d.id] !== false);
    const dsPowerSeries = [];
    const dsSnrSeries = [];
    const usPowerSeries = [];
    const errorsSeries = [];
    devices.forEach(d => {
        const c = COLOR_SETS[all.indexOf(d) % COLOR_SETS.length];
        const pts = d.data || [];
        dsPowerSeries.push({ name: d.label, color: c.ds, data: alignedPoints(pts, p => p.dsPower) });
        dsSnrSeries.push({ name: d.label, color: c.ds, data: alignedPoints(pts, p => p.dsSnr) });
        usPowerSeries.push({ name: d.label, color: c.us, data: alignedPoints(pts, p => p.usPower) });
        errorsSeries.push(
            { name: d.label + ' Uncorrectable', color: c.uncorr, data: alignedPoints(pts, p => p.uncorrDelta) },
            { name: d.label + ' Correctable', color: c.corr, data: alignedPoints(pts, p => p.corrDelta) });
    });
    if (dsPowerChart) dsPowerChart.updateSeries(dsPowerSeries, false);
    if (dsSnrChart) dsSnrChart.updateSeries(dsSnrSeries, false);
    if (usPowerChart) usPowerChart.updateSeries(usPowerSeries, false);
    if (errorsChart) errorsChart.updateSeries(errorsSeries, false);
    applyAnnotations();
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

    // Before updateVisibility, which draws from both.
    lastData = data;
    lastEvents = data.events || [];
    // Ahead of the redraw below - see apply().
    axisDate.apply();
    updateVisibility();
    const container = document.getElementById(containerId);
    if (container) {
        renderBadges(container);
        renderSpectrumCards(container);
        renderDetails(container);
        renderStatsTable(container);
        renderEventLog(container);
    }
}

// The latest poll's channels, one card per visible modem. It follows the device filter like the
// charts, but not the time window: per-channel values are not stored. Guarded: it renders ahead of
// the details, stats, and event log, so a bad channel row must cost only this card.
function renderSpectrumCards(container) {
    try {
        renderSpectrum(container.querySelector('.cm-spectrum'),
            (lastData?.devices || []).filter(d => visibility[d.id] !== false),
            { live: !isCustomRange && windowOffset === 0, showDeviceName: (lastData?.devices?.length ?? 0) > 1 });
    } catch (e) {
        console.error('Channel Spectrum failed to render', e);
    }
}

const fmtDbmv = v => v != null ? v.toFixed(2) : '-';
const fmtDb = v => v != null ? v.toFixed(2) : '-';
const fmtInt = v => v != null ? Math.round(v).toString() : '-';

function renderStatsTable(container, showAll) {
    const el = container.querySelector('.cm-stats-table');
    if (!el || !lastData?.devices?.length) { if (el) el.innerHTML = ''; return; }

    const rows = lastData.devices.map(d => {
        const pts = d.data || [];
        const dsPower = computeStats(pts.map(p => p.dsPower).filter(v => v != null));
        const dsSnr = computeStats(pts.map(p => p.dsSnr).filter(v => v != null));
        const usPower = computeStats(pts.map(p => p.usPower).filter(v => v != null));
        const uncorr = computeStats(pts.map(p => p.uncorrDelta).filter(v => v != null));
        const corr = computeStats(pts.map(p => p.corrDelta).filter(v => v != null));
        const meta = deviceMeta.find(dm => dm.id === d.id);
        return { id: d.id, label: d.label, color: meta?.color || '#9ca3af',
            visible: meta && visibility[meta.id] !== false,
            values: [dsPower?.latest, dsPower?.mean, dsPower?.min, dsPower?.max,
                dsSnr?.latest, dsSnr?.mean, dsSnr?.min, dsSnr?.max,
                usPower?.latest, usPower?.mean, usPower?.min, usPower?.max,
                uncorr?.total, uncorr?.mean, uncorr?.max, corr?.total, corr?.mean, corr?.max] };
    });

    renderTable(el, container, {
        nameHeader: 'Device', rows, showAllRows: showAll,
        columns: [
            { header: 'DS Pwr Latest', format: fmtDbmv , cls: 'stats-lead' }, { header: 'DS Pwr Mean', format: fmtDbmv }, { header: 'DS Pwr Min', format: fmtDbmv }, { header: 'DS Pwr Max', format: fmtDbmv },
            { header: 'DS SNR Latest', format: fmtDb , cls: 'stats-lead' }, { header: 'DS SNR Mean', format: fmtDb }, { header: 'DS SNR Min', format: fmtDb }, { header: 'DS SNR Max', format: fmtDb },
            { header: 'US Pwr Latest', format: fmtDbmv , cls: 'stats-lead' }, { header: 'US Pwr Mean', format: fmtDbmv }, { header: 'US Pwr Min', format: fmtDbmv }, { header: 'US Pwr Max', format: fmtDbmv },
            { header: 'Uncorr Total', format: fmtInt , cls: 'stats-lead' }, { header: 'Uncorr Mean', format: fmtInt }, { header: 'Uncorr Max', format: fmtInt },
            { header: 'Corr Total', format: fmtInt , cls: 'stats-lead' }, { header: 'Corr Mean', format: fmtInt }, { header: 'Corr Max', format: fmtInt },
        ],
        filter: { meta: () => deviceMeta, key: 'id', visibility: () => visibility,
            resetVisibility: () => { visibility = {}; },
            onChanged: (c) => { updateVisibility(); renderBadges(c); renderSpectrumCards(c); renderStatsTable(c, true); renderEventLog(c); } },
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

    const dsPowerEl = container.querySelector('.cm-ds-power-chart');
    const dsSnrEl = container.querySelector('.cm-ds-snr-chart');
    const usPowerEl = container.querySelector('.cm-us-power-chart');
    const errorsEl = container.querySelector('.cm-errors-chart');
    if (!dsPowerEl || !dsSnrEl || !usPowerEl || !errorsEl) return;

    if (dsPowerChart) { dsPowerChart.destroy(); dsPowerChart = null; }
    if (dsSnrChart) { dsSnrChart.destroy(); dsSnrChart = null; }
    if (usPowerChart) { usPowerChart.destroy(); usPowerChart = null; }
    if (errorsChart) { errorsChart.destroy(); errorsChart = null; }

    dsPowerChart = new ApexCharts(dsPowerEl, {
        ...baseOpts(200, v => v != null ? v.toFixed(1) + ' dBmV' : '', {
            yaxis: { min: v => Math.floor(v - 2), max: v => Math.ceil(v + 2) } }),
        series: [], colors: PALETTE,
    });
    dsSnrChart = new ApexCharts(dsSnrEl, {
        ...baseOpts(160, v => v != null ? v.toFixed(1) + ' dB' : '', {
            yaxis: { min: v => Math.floor(v - 2), max: v => Math.ceil(v + 2) } }),
        series: [], colors: PALETTE,
    });
    usPowerChart = new ApexCharts(usPowerEl, {
        ...baseOpts(160, v => v != null ? v.toFixed(1) + ' dBmV' : '', {
            yaxis: { min: v => Math.floor(v - 2), max: v => Math.ceil(v + 2) } }),
        series: [], colors: PALETTE,
    });
    errorsChart = new ApexCharts(errorsEl, {
        ...baseOpts(160, v => v != null ? Math.round(v).toString() : ''),
        series: [], colors: PALETTE,
    });

    await dsPowerChart.render();
    await dsSnrChart.render();
    await usPowerChart.render();
    await errorsChart.render();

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

    window.addEventListener('resize', onMarkResize);

    await loadAndUpdate();
    startPoll();
}

export function soloDevice(deviceId) {
    if (!deviceMeta.length) return;
    deviceMeta.forEach(m => { visibility[m.id] = m.id === deviceId; });
    updateVisibility();
    const container = document.getElementById(containerId);
    if (container) { renderBadges(container); renderSpectrumCards(container); renderStatsTable(container, false); renderEventLog(container); }
}

export function unmount() {
    reveal.detach();
    stopPoll();
    window.removeEventListener('resize', onMarkResize);
    clearTimeout(markResizeTimer);
    markResizeTimer = null;
    if (visibilityObserver) { visibilityObserver.disconnect(); visibilityObserver = null; }
    if (fetchController) { fetchController.abort(); fetchController = null; }
    if (dsPowerChart) { dsPowerChart.destroy(); dsPowerChart = null; }
    if (dsSnrChart) { dsSnrChart.destroy(); dsSnrChart = null; }
    if (usPowerChart) { usPowerChart.destroy(); usPowerChart = null; }
    if (errorsChart) { errorsChart.destroy(); errorsChart = null; }
    disposeSpectrum(document.getElementById(containerId)?.querySelector('.cm-spectrum'));
    containerId = null;
    deviceMeta = [];
    visibility = {};
    lastData = null;
    lastEvents = [];
    markLayer.reset();
    currentRangeHours = 24;
    windowOffset = 0;
    isCustomRange = false;
    customFrom = null;
    customTo = null;
    isInViewport = true;
}

// Current state under the charts. A column no modem fills is dropped.
function renderDetails(container) {
    const el = container.querySelector('.cm-details');
    if (!el) return;

    el.innerHTML = detailsTableHtml(lastData?.devices || [], [
        { header: 'Modem', cell: d => escapeHtml(d.label), always: true },
        {
            header: 'Locked Channels DS / US',
            cell: d => {
                const ds = d.current?.lockedDsChannels, us = d.current?.lockedUsChannels;
                return ds == null && us == null ? null : `${ds ?? '-'} / ${us ?? '-'}`;
            },
        },
        {
            header: 'DOCSIS State',
            cell: d => {
                const parts = [d.current?.docsisMode, d.current?.docsisState].filter(Boolean);
                return parts.length ? escapeHtml(parts.join(' · ')) : null;
            },
        },
        { header: 'Last Reinit', cell: d => d.current?.reinitReason ? escapeHtml(d.current.reinitReason) : null },
        { header: 'Firmware', cell: d => d.current?.firmware ? escapeHtml(d.current.firmware) : null },
        { header: 'Uptime', cell: d => fmtUptime(d.current?.uptimeSeconds) },
    ]);
}

// The modem's own DOCSIS event log, for modems that report one: the latest entries as the modem
// holds them, newest first. Follows the device filter, like the charts.
function renderEventLog(container) {
    const el = container.querySelector('.cm-event-log');
    if (!el) return;
    const devices = (lastData?.devices || []).filter(d => d.log?.length && visibility[d.id] !== false);
    if (!devices.length) { el.innerHTML = ''; return; }

    const fmtTime = t => t ? noTime.string(t, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', second: '2-digit' }) : 'Time not established';
    el.innerHTML = devices.map(d => {
        const rows = d.log.map(e => `<tr>
            <td style="white-space: nowrap;">${escapeHtml(fmtTime(e.time))}</td>
            <td>${escapeHtml(e.level || '-')}</td>
            <td>${escapeHtml(e.text)}</td></tr>`).join('');
        return `<div class="chart-card">
            <div class="chart-header"><h3 class="chart-title">Event Log${devices.length > 1 || (lastData?.devices?.length ?? 0) > 1 ? ' - ' + escapeHtml(d.label) : ''}</h3></div>
            <div class="table-responsive"><table class="data-table">
                <thead><tr><th>Time</th><th>Level</th><th>Event</th></tr></thead>
                <tbody>${rows}</tbody></table></div></div>`;
    }).join('');
}
