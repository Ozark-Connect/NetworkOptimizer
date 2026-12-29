// Live Processes' CPU graphs (LoadHistoryGraph with Hover): a line follows the pointer from sample to sample, with that
// sample's time and reading. The line and label live on <body>: Blazor redraws the graph every sample and would drop them.

let line = null;
let label = null;
let over = null;    // the graph under the pointer
let pointerX = 0;

// The graph slides one column per sample, so a resting pointer reads a new sample each time it redraws.
const redrawn = new MutationObserver(() => draw());
// A graph that leaves the page under the pointer (the card collapses, a navigation) takes the marks with it.
const removed = new MutationObserver(() => { if (over && !over.isConnected) hide(); });

function ensureMarks() {
    if (line?.isConnected) return;
    line = document.createElement('div');
    line.className = 'load-history-line';
    label = document.createElement('div');
    label.className = 'spark-trace-label';
    document.body.append(line, label);
}

/** The times of the session's samples (ms), oldest first: "firstSeconds,gap,gap,...". */
export function sampleTimes(raw) {
    let t = 0;
    return (raw || '').split(',').filter(Boolean).map(gap => (t += +gap) * 1000);
}

/**
 * The sample drawn in the column at `fraction` of a graph's width, or null left of the first one. The newest sample is
 * at the right edge in every graph, so the times and a graph's readings are both counted back from there.
 */
export function sampleAt(fraction, capacity, readings, times) {
    const slot = Math.min(capacity - 1, Math.max(0, Math.floor(fraction * capacity)));
    const back = capacity - 1 - slot;
    const i = readings.length - 1 - back;
    const t = times[times.length - 1 - back];
    if (i < 0 || t == null) return null;
    return { t, reading: readings[i], center: (slot + 0.5) / capacity };
}

function draw() {
    if (!over?.isConnected) { hide(); return; }
    const box = over.getBoundingClientRect();
    const raw = over.dataset.loadReadings;
    const s = box.width > 0 && raw
        ? sampleAt((pointerX - box.left) / box.width, +over.dataset.loadCapacity, raw.split(','), sampleTimes(over.closest('[data-load-times]')?.dataset.loadTimes))
        : null;
    if (!s) {
        if (line) line.style.display = label.style.display = 'none';
        return;
    }
    ensureMarks();
    line.style.display = label.style.display = 'block';
    const x = box.left + s.center * box.width;
    line.style.left = `${x}px`;
    line.style.top = `${box.top}px`;
    line.style.height = `${box.height}px`;
    label.textContent = `${window.noTime.timeLabel(s.t)} · ${s.reading === '' ? 'No sample' : `${s.reading}%`}`;
    const w = label.offsetWidth;
    label.style.left = `${Math.min(document.documentElement.clientWidth - w - 4, Math.max(4, x - w / 2))}px`;
    label.style.top = `${box.top - label.offsetHeight - 4}px`;
}

function hide() {
    over = null;
    redrawn.disconnect();
    removed.disconnect();
    if (line) line.style.display = label.style.display = 'none';
}

function onMove(e) {
    const graph = e.target.closest?.('[data-load-readings]');
    if (!graph) { if (over) hide(); return; }
    pointerX = e.clientX;
    if (graph !== over) {
        hide();
        over = graph;
        redrawn.observe(graph, { attributes: true, attributeFilter: ['data-load-readings'] });
        removed.observe(document.body, { childList: true, subtree: true });
    }
    draw();
}

/** Follows the pointer over every such graph inside `root`; returns the function that stops it. */
export function bindLoadHistory(root) {
    // pointerdown as well: a tap reads a sample without moving.
    const moves = ['pointermove', 'pointerdown'];
    // A tap leaves at once on lift; its reading stays until the next touch or a scroll.
    const onLeave = (e) => { if (e.pointerType === 'mouse') hide(); };
    const onOutside = (e) => { if (over && !root.contains(e.target)) hide(); };
    moves.forEach(m => root.addEventListener(m, onMove));
    root.addEventListener('pointerleave', onLeave);
    document.addEventListener('pointerdown', onOutside);
    window.addEventListener('scroll', hide, { passive: true, capture: true });
    return () => {
        moves.forEach(m => root.removeEventListener(m, onMove));
        root.removeEventListener('pointerleave', onLeave);
        document.removeEventListener('pointerdown', onOutside);
        window.removeEventListener('scroll', hide, { capture: true });
        hide();
    };
}
