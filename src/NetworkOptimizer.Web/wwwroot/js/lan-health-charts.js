// LAN Health - Score History: hourly site score, with the LAN Health cutover marked.
// Times on the viewer's clock and format, as every other time chart (display-time.js, window.noTime).
import ApexCharts from '/_content/Blazor-ApexCharts/js/apexcharts.esm.js';
import { bandColor } from './chart-colors.js?v=3';
import { formatBps } from './chart-format.js?v=3';
import { renderFilterReset, isFiltered, attachSeriesFocus } from './chart-filter.js?v=7';

const charts = new Map();

// Fixed, so the Timeline and the mesh charts under it start at the same x. Holds a bare number and the axis title,
// which carries the unit: a unit on the labels needs a wider column, empty beside every shorter label.
const meshLabelWidth = { minWidth: 40, maxWidth: 40 };
// ApexCharts' own, stated because updateOptions keeps the last width when a redraw leaves it out.
const defaultLabelWidth = { minWidth: 0, maxWidth: 160 };

const axisTitle = text => ({ text, style: { color: '#9ca3af' } });
const axisLabels = () => noTime.timeAxisLabels({ style: { colors: '#9ca3af' } });

/** Draws or redraws the Score History chart in the element with the given id. */
export function renderHistory(elId, points, cutoverMs) {
    const el = document.getElementById(elId);
    if (!el) return;
    const data = (points || []).map(p => ({ x: noTime.toChart(p.t), y: Math.round(p.s * 10) / 10 }));
    const annotations = cutoverMs ? {
        xaxis: [{ x: noTime.toChart(cutoverMs), borderColor: '#9ca3af', strokeDashArray: 4, label: { text: 'LAN Health', style: { background: '#232326', color: '#a0a0a8', fontSize: '11px' } } }]
    } : {};
    const opts = {
        chart: { type: 'line', height: 220, background: 'transparent', toolbar: { show: false }, zoom: { enabled: false },
            animations: { enabled: false }, parentHeightOffset: 0 },
        theme: { mode: 'dark' },
        series: [{ name: 'LAN Health', data }],
        colors: ['#2ba89a'],
        stroke: { width: 2, curve: 'straight' },
        markers: { size: data.length === 1 ? 4 : 0 },
        // Labels and plot move left together, into the room ApexCharts keeps for an axis title: the card's title is enough.
        grid: { borderColor: '#374151', strokeDashArray: 3, padding: { left: -2 } },
        xaxis: { type: 'datetime', labels: axisLabels(), axisBorder: { show: false }, axisTicks: { show: false } },
        yaxis: { min: 0, max: 100, tickAmount: 4, labels: { offsetX: -14, style: { colors: '#9ca3af' }, formatter: v => Math.round(v) } },
        tooltip: { theme: 'dark', x: { formatter: noTime.chartTooltipFormatter(false) } },
        dataLabels: { enabled: false },
        legend: { show: false },
        annotations,
    };
    const existing = charts.get(elId);
    // The link page replaces the element; a chart bound to the old one would update off-screen.
    if (existing && existing.el === el) {
        existing.updateOptions(opts, true, false);
        return;
    }
    if (existing) { existing.destroy(); charts.delete(elId); }
    const chart = new ApexCharts(el, opts);
    charts.set(elId, chart);
    chart.render();
}

/**
 * Draws a link's Timeline as stacked columns per bucket: unexplained events, then explained ones,
 * with each Change Control change marked, so a run of drops thinning out or growing shows at a glance.
 * Errors, when the window has any, are a dot per bucket that had them, on their own logarithmic
 * right-hand axis: a bucket can hold thousands, which on the drop axis would flatten every column
 * and on a linear axis would hide a bucket of four.
 * A click picks the nearest bucket and hands its start to the component (SelectTimelineBucket), which highlights
 * its rows in the table; the selected bucket comes back as selectedMs and draws as a band.
 * besideMesh gives the axis the mesh charts' label width, so one time sits at one x in all of them.
 */
export function renderTimeline(elId, buckets, markers, selectedMs, bucketMs, dotnet, besideMesh) {
    const el = document.getElementById(elId);
    if (!el) return;
    el._timeline = { buckets: buckets || [], dotnet, bucketMs };
    if (!el._timelineClick) {
        el._timelineClick = true;
        el.addEventListener('click', e => onTimelineClick(el, e));
    }
    // Each column sits at the middle of its bucket: at the start it read up to a bucket early beside the change markers.
    const mid = b => noTime.toChart(b.t + (bucketMs || 0) / 2);
    const drops = (buckets || []).map(b => ({ x: mid(b), y: b.drops }));
    const explained = (buckets || []).map(b => ({ x: mid(b), y: b.explained }));
    // A scatter of log10(count) on a linear axis: ApexCharts' own logarithmic axis left every dot on the
    // baseline, and a line series never drew the marker on its last point.
    const errorBuckets = (buckets || []).filter(b => b.errors > 0);
    const errors = errorBuckets.map(b => ({ x: mid(b), y: Math.log10(b.errors), c: b.errors }));
    // The tooltip names the bucket's span, never one instant: a column counts every event in it.
    const span = b => bucketMs >= 86400000 ? noTime.dateLabel(b.t)
        : `${noTime.tooltipLabel(b.t, false)} - ${noTime.timeLabel(b.t + bucketMs, false)}`;
    const hasErrors = errors.length > 0;
    const decades = Math.max(1, Math.ceil(Math.log10(Math.max(10, ...errors.map(p => p.c)))));
    const compact = n => n >= 1e6 ? `${Math.round(n / 1e6)}M` : n >= 1000 ? `${Math.round(n / 1000)}k` : `${Math.round(n)}`;
    // Whole-number ticks: a nice scale over 0-1 labeled 0, 1, 1.
    const maxStack = Math.max(0, ...(buckets || []).map(b => (b.drops || 0) + (b.explained || 0)));
    const countAxis = { min: 0, title: axisTitle('Events'), ...(maxStack <= 4 ? { max: Math.max(1, maxStack), tickAmount: Math.max(1, maxStack) } : { forceNiceScale: true }),
        labels: { style: { colors: '#9ca3af' }, ...(besideMesh ? meshLabelWidth : defaultLabelWidth), formatter: v => Math.round(v) } };
    const opts = {
        chart: { type: 'line', stacked: true, stackOnlyBar: true, height: hasErrors ? 190 : 160, background: 'transparent', toolbar: { show: false },
            zoom: { enabled: false }, animations: { enabled: false }, parentHeightOffset: 0 },
        theme: { mode: 'dark' },
        series: [{ name: 'Drops', type: 'column', data: drops }, { name: 'Explained', type: 'column', data: explained },
            ...(hasErrors ? [{ name: 'Errors', type: 'scatter', data: errors }] : [])],
        colors: ['#ef5858', '#9ca3af', '#a78bfa'],
        stroke: { width: 0 },
        markers: { size: [0, 0, 5], strokeWidth: [0, 0, 1.5], strokeColors: ['#0f0f11', '#0f0f11', '#0f0f11'], hover: { sizeOffset: 2 } },
        plotOptions: { bar: { columnWidth: '80%' } },
        // A click selects through the table and the band; ApexCharts' own click state would dim the bar or dot.
        states: { active: { filter: { type: 'none' } } },
        grid: { borderColor: '#374151', strokeDashArray: 3 },
        xaxis: { type: 'datetime', labels: axisLabels(), axisBorder: { show: false }, axisTicks: { show: false } },
        // One entry per series: Explained rides the Drops scale, Errors has its own.
        yaxis: hasErrors
            ? [{ ...countAxis, seriesName: 'Drops' }, { ...countAxis, seriesName: 'Drops', show: false },
               { seriesName: 'Errors', opposite: true, min: 0, max: decades, tickAmount: decades,
                 labels: { style: { colors: '#a78bfa' }, formatter: v => compact(Math.pow(10, Math.round(v))) } }]
            : countAxis,
        // Not shared: a scatter series cannot join a shared tooltip, so each column or dot gets its own.
        tooltip: { theme: 'dark', shared: !hasErrors, intersect: hasErrors,
            x: { formatter: (v, o) => {
                const b = (o?.seriesIndex === 2 ? errorBuckets : buckets || [])[o?.dataPointIndex];
                return b && bucketMs ? span(b) : noTime.chartTooltipFormatter(false)(v, o);
            } },
            y: { formatter: (v, o) => o && o.seriesIndex === 2 ? `${o.w.config.series[2].data[o.dataPointIndex]?.c ?? 0}` : `${Math.round(v ?? 0)}` } },
        dataLabels: { enabled: false },
        legend: { show: true, labels: { colors: '#a0a0a8' }, position: 'top', horizontalAlign: 'left', clusterGroupedSeries: false },
        // No label background: ApexCharts offsets it by the column padding on a datetime axis, leaving an empty box on the bar.
        annotations: { xaxis: [
            ...(selectedMs != null && bucketMs ? [{ x: noTime.toChart(selectedMs), x2: noTime.toChart(selectedMs + bucketMs),
                fillColor: selectionColor(), opacity: 0.25, borderColor: 'transparent' }] : []),
            ...(markers || []).map(m => ({ x: noTime.toChart(m.t), borderColor: markerColor(m), strokeDashArray: 4,
                label: { text: m.label, borderWidth: 0, style: { background: 'transparent', color: '#a0a0a8', fontSize: '11px' } } }))] },
    };
    const existing = charts.get(elId);
    if (existing && existing.el === el) { existing.updateOptions(opts, true, false); return; }
    if (existing) { existing.destroy(); charts.delete(elId); }
    const chart = new ApexCharts(el, opts);
    charts.set(elId, chart);
    chart.render();
}

// The mesh lines switched off, by line key, per link. Two cards of one link draw the same lines, so they share one
// filter; it lives here so the minute's refresh and a range change keep it.
const meshFilters = new Map();
const meshViews = new Map();
const meshKey = l => `${l.band || 'own'}-${l.child ? 'child' : 'parent'}`;
const meshLink = mesh => `${mesh.parent}|${mesh.child}`;
const meshHidden = mesh => meshFilters.get(meshLink(mesh)) ?? {};
const meshShown = (mesh, l) => meshHidden(mesh)[meshKey(l)] !== false;

function redrawMesh() {
    for (const [id, view] of meshViews) {
        if (view.el.isConnected) renderMesh(id, view.mesh, view.markers);
        else meshViews.delete(id);
    }
}

/** A chip press as on every Monitoring chart: isolate one line, press it again for all, Ctrl or Cmd for just that one. */
function onMeshChip(key, single, mesh) {
    const keys = mesh.lines.map(meshKey);
    let hidden = { ...meshHidden(mesh) };
    const shown = k => hidden[k] !== false;
    if (single) hidden[key] = !shown(key);
    else if (shown(key) && keys.every(k => k === key || !shown(k))) hidden = {};
    else if (keys.every(shown)) keys.forEach(k => { hidden[k] = k === key; });
    else hidden[key] = !shown(key);
    meshFilters.set(meshLink(mesh), hidden);
    redrawMesh();
}

/**
 * Draws a mesh backhaul's link speed and signal over the window, one line per band and sending end: the band's color,
 * solid for what the parent sends and dashed for what the child sends. A signal is therefore the other end's reading.
 * `mesh` is { parent, child, from, to, lines: [{ band, label, child, speed: [{t, v}], signal: [{t, v}] }] }, v null at a gap.
 * The chips are the legend and the filter for both charts.
 */
export function renderMesh(elId, mesh, markers) {
    const el = document.getElementById(elId);
    if (!el || !mesh) return;
    if (!el.firstChild) {
        for (const cls of ['legend', 'speed', 'signal']) {
            const part = document.createElement('div');
            part.className = `lan-health-mesh-${cls}`;
            if (cls !== 'legend') part.id = `${elId}-${cls}`;
            el.appendChild(part);
        }
    }
    meshViews.set(elId, { el, mesh, markers });
    // A link nothing on the page draws any more starts unfiltered the next time.
    const drawn = new Set([...meshViews.values()].filter(v => v.el.isConnected).map(v => meshLink(v.mesh)));
    for (const link of [...meshFilters.keys()]) if (!drawn.has(link)) meshFilters.delete(link);
    // A line that is gone from the range takes its entry along, and the isolated line leaving brings the rest back.
    const live = new Set(mesh.lines.map(meshKey));
    const hidden = meshHidden(mesh);
    const isolated = Object.keys(hidden).some(k => !live.has(k) && hidden[k] !== false);
    for (const k of Object.keys(hidden)) if (!live.has(k)) delete hidden[k];
    const isShown = l => meshShown(mesh, l);
    if (isolated && !mesh.lines.some(isShown)) meshFilters.delete(meshLink(mesh));
    const name = l => `${l.label ? `${l.label} from` : 'From'} ${l.child ? mesh.child : mesh.parent}`;
    const color = l => l.band ? bandColor(l.band) : '#9ca3af';
    const legend = el.firstChild;
    legend.classList.add('wan-filter-badges');
    if (!legend._delegated) {
        legend._delegated = true;
        legend.addEventListener('click', e => {
            const chip = e.target.closest('button[data-line]');
            if (chip) onMeshChip(chip.dataset.line, e.ctrlKey || e.metaKey, meshViews.get(elId).mesh);
        });
        const lines = () => meshViews.get(elId)?.mesh.lines ?? [];
        attachSeriesFocus(el, {
            chips: legend, chipKey: 'line', ids: () => lines().map(meshKey),
            seriesOf: k => { const l = lines().find(x => meshKey(x) === k); return l ? [el._meshName(l)] : []; },
            isShown: k => meshHidden(meshViews.get(elId).mesh)[k] !== false,
        });
    }
    el._meshName = name;
    legend.replaceChildren(...mesh.lines.map(l => {
        const item = document.createElement('button');
        item.type = 'button';
        item.className = `wan-filter-badge ${isShown(l) ? 'active' : 'inactive'}`;
        item.dataset.line = meshKey(l);
        const sample = document.createElement('i');
        sample.style.borderTop = `2px ${l.child ? 'dashed' : 'solid'} ${color(l)}`;
        // textContent: a device name is the site's own text, never markup. A phone hides "from" to fit two chips a row.
        const text = document.createElement('span');
        text.textContent = name(l);
        if (l.label) {
            const from = document.createElement('span');
            from.className = 'lan-health-mesh-from';
            from.textContent = 'from ';
            text.replaceChildren(`${l.label} `, from, l.child ? mesh.child : mesh.parent);
        }
        item.append(sample, text);
        return item;
    }));
    // Last: the chips above replace the row's content, the reset included.
    renderFilterReset(legend, isFiltered(meshHidden(mesh)), () => { meshFilters.delete(meshLink(mesh)); redrawMesh(); });
    const draw = (kind, yaxis, format) => {
        const id = `${elId}-${kind}`;
        const target = document.getElementById(id);
        const lines = mesh.lines.filter(l => isShown(l) && l[kind].some(p => p.v != null));
        target.hidden = lines.length === 0;
        if (lines.length === 0) { dispose(id); return; }
        const opts = {
            chart: { type: 'line', height: 150, background: 'transparent', toolbar: { show: false }, zoom: { enabled: false },
                animations: { enabled: false }, parentHeightOffset: 0 },
            theme: { mode: 'dark' },
            series: lines.map(l => ({ name: name(l), data: l[kind].map(p => ({ x: noTime.toChart(p.t), y: p.v })) })),
            colors: lines.map(color),
            stroke: { width: 2, curve: 'straight', dashArray: lines.map(l => l.child ? 5 : 0) },
            markers: { size: 0, hover: { size: 4 } },
            // Takes back the band ApexCharts keeps over the plot for a title and toolbar this chart does not have.
            grid: { borderColor: '#374151', strokeDashArray: 3, padding: { top: -20 } },
            xaxis: { type: 'datetime', min: noTime.toChart(mesh.from), max: noTime.toChart(mesh.to), labels: axisLabels(),
                axisBorder: { show: false }, axisTicks: { show: false } },
            yaxis,
            tooltip: { theme: 'dark', shared: true, x: { formatter: noTime.chartTooltipFormatter(false) }, y: { formatter: v => v == null ? '-' : format(v) } },
            dataLabels: { enabled: false },
            legend: { show: false },
            annotations: { xaxis: (markers || []).map(m => ({ x: noTime.toChart(m.t), borderColor: markerColor(m), strokeDashArray: 4 })) },
        };
        const existing = charts.get(id);
        if (existing && existing.el === target) { existing.updateOptions(opts, true, false); return; }
        if (existing) { existing.destroy(); charts.delete(id); }
        const chart = new ApexCharts(target, opts);
        charts.set(id, chart);
        chart.render();
    };
    const labels = formatter => ({ style: { colors: '#9ca3af' }, ...meshLabelWidth, formatter });
    const peak = Math.max(0, ...mesh.lines.filter(isShown).flatMap(l => l.speed.map(p => p.v ?? 0)));
    const [scale, unit] = peak >= 1e9 ? [1e9, 'Gbps'] : [1e6, 'Mbps'];
    draw('speed', { title: axisTitle(`Link speed (${unit})`), min: 0, tickAmount: 4, forceNiceScale: true,
        labels: labels(v => `${+(v / scale).toFixed(1)}`) }, formatBps);
    draw('signal', { title: axisTitle('Signal (dBm)'), tickAmount: 4, forceNiceScale: true, labels: labels(v => Math.round(v)) }, v => `${Math.round(v)} dBm`);
}

/** The selected-item color, resolved: an SVG fill attribute takes no var(). */
/** A marker line: green when it holds a repair (one line for a change and a repair in the same bucket), else amber. */
function markerColor(m) {
    return m.repair ? (getComputedStyle(document.documentElement).getPropertyValue('--success-color').trim() || '#24bc70') : '#f59e0b';
}

function selectionColor() {
    return getComputedStyle(document.documentElement).getPropertyValue('--primary-hover').trim() || '#2E79C4';
}

/** A click or tap inside the plot area selects the bucket whose column is nearest; the legend and axes are left alone. */
function onTimelineClick(el, e) {
    const chart = charts.get(el.id);
    const state = el._timeline;
    const grid = el.querySelector('.apexcharts-grid');
    if (!chart || !state?.dotnet || !grid || state.buckets.length === 0) return;
    const r = grid.getBoundingClientRect();
    if (r.width <= 0 || e.clientX < r.left || e.clientX > r.right || e.clientY < r.top || e.clientY > r.bottom) return;
    const g = chart.w.globals;
    const x = g.minX + (e.clientX - r.left) / r.width * (g.maxX - g.minX);
    let best = state.buckets[0];
    const mid = b => noTime.toChart(b.t + (state.bucketMs || 0) / 2);
    for (const b of state.buckets) if (Math.abs(mid(b) - x) < Math.abs(mid(best) - x)) best = b;
    state.dotnet.invokeMethodAsync('SelectTimelineBucket', best.t).catch(() => { /* the circuit is gone */ });
}

/**
 * Scrolls the Timeline table's selected rows into view, all of them when they fit: the least scroll that shows the
 * first through the last, or the first at the top when they are taller than the view.
 */
export function revealSelectedRows(tableSelector) {
    const rows = document.querySelectorAll(`${tableSelector} tr.is-selected`);
    if (rows.length === 0) return;
    let box = rows[0].parentElement;
    while (box && box !== document.body && !(/(auto|scroll)/.test(getComputedStyle(box).overflowY) && box.scrollHeight > box.clientHeight)) box = box.parentElement;
    const scroller = box && box !== document.body ? box : document.scrollingElement;
    const view = scroller === document.scrollingElement ? { top: 0, bottom: window.innerHeight } : scroller.getBoundingClientRect();
    const pad = 16;
    const top = rows[0].getBoundingClientRect().top;
    const bottom = rows[rows.length - 1].getBoundingClientRect().bottom;
    let dy = 0;
    if (bottom - top > view.bottom - view.top - 2 * pad || top < view.top + pad) dy = top - (view.top + pad);
    else if (bottom > view.bottom - pad) dy = bottom - (view.bottom - pad);
    if (dy !== 0) scroller.scrollBy({ top: dy, behavior: 'smooth' });
}

/** Destroys the chart in the element, when the panel leaves the page. */
export function dispose(elId) {
    const chart = charts.get(elId);
    if (chart) { chart.destroy(); charts.delete(elId); }
}
