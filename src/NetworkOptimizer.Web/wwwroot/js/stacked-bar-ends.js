// Rounds the free end of each column of a stacked ApexCharts bar chart, and nothing else. Set BorderRadius = 0 on the chart.
// Never its own BorderRadius there: with stacked bars it ignores BorderRadiusApplication and rounds the base as well, and in
// Safari it rounds nothing.

const RADIUS = 5;    // --bar-end-radius in app.css

function round(host) {
    const top = new Map();
    for (const path of host.querySelectorAll('.apexcharts-bar-area')) {
        if (!(Number(path.getAttribute('val')) > 0)) continue;    // A zero is drawn too, 1 px high
        // The corners, by their outermost points: the commands between them differ by browser.
        const numbers = path.getAttribute('d')?.match(/-?[\d.]+(?:e-?\d+)?/gi)?.map(Number) ?? [];
        const xs = numbers.filter((_, i) => i % 2 === 0), ys = numbers.filter((_, i) => i % 2 === 1);
        if (ys.length < 4) continue;
        const left = Math.min(...xs), right = Math.max(...xs), upper = Math.min(...ys), bottom = Math.max(...ys);
        const column = path.getAttribute('j');
        if (!(top.get(column)?.upper <= upper)) top.set(column, { path, left, bottom, upper, right });
    }
    for (const { path, left, bottom, upper, right } of top.values()) {
        const r = Math.min(RADIUS, bottom - upper, (right - left) / 2);
        path.setAttribute('d', `M ${left} ${bottom} L ${left} ${upper + r} Q ${left} ${upper} ${left + r} ${upper} L ${right - r} ${upper} `
            + `Q ${right} ${upper} ${right} ${upper + r} L ${right} ${bottom} z`);
    }
}

/** Keeps the columns of the chart inside host rounded, each time it is drawn again. Returns what stops it. */
export function roundBarEnds(host) {
    // New elements only: the rounding itself changes an attribute, which would call this again.
    const drawn = new MutationObserver(() => round(host));
    drawn.observe(host, { childList: true, subtree: true });
    round(host);
    return { stop: () => drawn.disconnect() };
}
