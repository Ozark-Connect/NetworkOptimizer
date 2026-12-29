// A Live View tile's sparkline you can read and click (StatTileSparkline, Traceable): a dot follows
// the pointer along the line with that moment's time and value, and a click moves Live View there,
// the same seek the WAN chart's click makes. The series rides on the tile's strip as data attributes
// (data-trace-*), read on every move because Blazor redraws it. The dot and label live on <body>:
// Blazor owns the tile's children and would drop anything added among them.

import { formatBps } from './chart-format.js?v=3';

const bound = new WeakSet();
let dot = null;
let label = null;

function ensureMarks() {
    if (dot?.isConnected) return;
    dot = document.createElement('div');
    dot.className = 'spark-trace-dot';
    label = document.createElement('div');
    label.className = 'spark-trace-label';
    document.body.append(dot, label);
}

let tracingHost = null;
// The marks live on <body>, so they outlive a tile that leaves the page (a link or a navigation
// under the pointer): watched while shown, they go with it.
const gone = new MutationObserver(() => { if (tracingHost && !tracingHost.isConnected) hide(); });

function hide() {
    gone.disconnect();
    if (dot) dot.style.display = 'none';
    if (label) label.style.display = 'none';
    tracingHost?.classList.remove('spark-tracing');
    tracingHost = null;
}

const parsed = new WeakMap();
function series(area) {
    const raw = area.dataset.tracePoints;
    const cached = parsed.get(area);
    if (cached?.raw === raw) return cached.points;
    let points = [];
    try { points = JSON.parse(raw || '[]'); } catch { /* a half-written attribute reads as no line */ }
    parsed.set(area, { raw, points });
    return points;
}

// The value at `t`, read off the line the chart draws: straight between the two samples around it, and null where they
// are further apart than `gap` (ms), because the chart breaks its line there.
export function valueAt(points, t, gap = Infinity) {
    if (!points.length || t < points[0][0]) return null;
    for (let i = 1; i < points.length; i++) {
        const [t1, v1] = points[i];
        if (t <= t1) {
            const [t0, v0] = points[i - 1];
            if (t1 - t0 > gap) return t === t1 ? v1 : t === t0 ? v0 : null;
            return t1 === t0 ? v1 : v0 + (v1 - v0) * (t - t0) / (t1 - t0);
        }
    }
    return points[points.length - 1][1];
}

// data-trace-colors / data-trace-notes: one entry per point, in order; the snapped point's entry, else null.
function perPoint(area, attr, index) {
    const raw = area.dataset[attr];
    if (!raw || index < 0) return null;
    try { return JSON.parse(raw)[index] || null; } catch { return null; }
}

// Where the pointer sits on the line, or null when it is off the chart. A tile that is also a link (data-trace-strip)
// traces only over its strip: above it, the pointer and the click belong to the tile's own link.
function readAt(host, clientX, clientY) {
    const area = host.querySelector('[data-trace-points]');
    const chart = host.querySelector('.signal-spark');
    if (!area || !chart) return null;
    const box = chart.getBoundingClientRect();
    if (box.width <= 0 || clientX < box.left || clientX > box.right) return null;
    if ('traceStrip' in area.dataset && clientY != null && clientY < area.getBoundingClientRect().top) return null;
    const points = series(area);
    if (points.length < 2) return null;
    const windowMs = +area.dataset.traceWindow;
    // The window ends at data-trace-end when set (hour buckets end before now), else at the last point.
    const end = area.dataset.traceEnd ? +area.dataset.traceEnd : points[points.length - 1][0];
    let t = end - windowMs + (clientX - box.left) / box.width * windowMs;
    let x = clientX;
    let v;
    let index = -1;
    if ('traceSnap' in area.dataset) {
        // Buckets: the nearest one, read as it is, never a count between two that never happened.
        if (t < points[0][0] - windowMs / points.length) return null;
        index = points.reduce((best, p, i) => Math.abs(p[0] - t) < Math.abs(points[best][0] - t) ? i : best, 0);
        [t, v] = points[index];
        x = box.left + (t - (end - windowMs)) / windowMs * box.width;
    } else {
        v = valueAt(points, t, area.dataset.traceGap ? +area.dataset.traceGap : undefined);
    }
    if (v == null) return null;
    const lo = +area.dataset.traceLo, hi = +area.dataset.traceHi;
    const frac = hi > lo ? Math.min(1, Math.max(0, (v - lo) / (hi - lo))) : 0;
    return {
        t, v, x, y: box.top + (1 - frac) * box.height,
        kind: area.dataset.traceKind, href: area.dataset.traceHref, seek: !('traceNoSeek' in area.dataset),
        color: perPoint(area, 'traceColors', index) ?? getComputedStyle(chart).color,
        note: perPoint(area, 'traceNotes', index),
    };
}

function show(host, r) {
    ensureMarks();
    // The line's live end dot steps aside: the tracer is that dot, moved to the pointer.
    if (tracingHost !== host) {
        tracingHost?.classList.remove('spark-tracing');
        tracingHost = host;
        host.classList.add('spark-tracing');
        gone.observe(document.body, { childList: true, subtree: true });
    }
    dot.style.display = label.style.display = 'block';
    dot.style.left = `${r.x}px`;
    dot.style.top = `${r.y}px`;
    dot.style.color = r.color;
    const time = window.noTime ? window.noTime.timeLabel(r.t, false) : new Date(r.t).toLocaleTimeString();
    const value = r.kind === 'bps' ? formatBps(r.v) : r.kind === 'count' ? new Intl.NumberFormat().format(Math.round(r.v)) : r.v.toFixed(1);
    label.textContent = r.note ? `${time} · ${value} · ${r.note}` : `${time} · ${value}`;
    // Above the dot, kept on screen.
    const w = label.offsetWidth;
    label.style.left = `${Math.min(window.innerWidth - w - 4, Math.max(4, r.x - w / 2))}px`;
    label.style.top = `${r.y - 30}px`;
}

/** Binds a tile around its strip. Safe to call on every render: a bound tile is left as it is. */
export function bind(area) {
    const host = area?.closest('.signal-spark-host');
    if (!host || bound.has(host)) return;
    bound.add(host);
    host.classList.add('spark-traceable');
    host.addEventListener('pointermove', (e) => {
        const r = readAt(host, e.clientX, e.clientY);
        if (r) show(host, r); else hide();
    });
    host.addEventListener('pointerleave', hide);
    host.addEventListener('click', (e) => {
        hide();
        const r = readAt(host, e.clientX, e.clientY);
        if (!r || (!r.href && !r.seek)) return;
        const at = Math.round(r.t);
        // A click on the strip is the seek, not the tile's link: the tile's own click must not also fire.
        // Both, never stopPropagation alone: on a tile that is a link the browser then follows it as a full page load,
        // which starts the history numbering over and leaves the next page with no Back button.
        if ('traceStrip' in host.querySelector('[data-trace-points]').dataset) { e.stopPropagation(); e.preventDefault(); }
        // A page that holds its own moment (the device page) takes the seek; Live View's map is the default.
        const seek = new CustomEvent('spark-seek', { bubbles: true, cancelable: true, detail: { at } });
        if (!host.dispatchEvent(seek)) return;
        // A page without a Live View map of its own opens Live View at the moment instead.
        if (r.href) {
            const url = r.href + at;
            if (window.__navigate) window.__navigate(url); else location.href = url;
            return;
        }
        window.__lanFlowMap?.getInstance?.()?.seekTo?.(at);
    });
}
