// One left edge for the plots a chart tab stacks, so a moment sits at the same place on every chart.

import ApexCharts from '/_content/Blazor-ApexCharts/js/apexcharts.esm.js';

// Wider than any axis these charts draw: a plot that does not follow its padding stops here.
const MAX_EVEN_MOVE = 80;

/**
 * On a desktop every axis takes the widest one's real label width. A phone keeps each axis its own width, which
 * ApexCharts measures when the minimum is small: there the plot's width matters more than lining up. A heatmap is left alone: its rows are not a value axis.
 * @param {() => HTMLElement|null} getContainer the tab's chart container, null once it unmounts
 * @returns {() => void} for each chart's mounted and updated events; calls in one frame run once
 */
export function createEvenAxes(getContainer) {
    let frame = 0;
    return () => {
        if (frame) return;
        frame = requestAnimationFrame(() => {
            frame = 0;
            const container = getContainer();
            if (container) evenAxes(container);
        });
    };
}

function evenAxes(container) {
    const charts = [...container.querySelectorAll('.apexcharts-canvas')]
        .map(c => ApexCharts.getChartByID(c.id.replace(/^apexcharts/, '')))
        .filter(c => c?.w?.config?.yaxis?.length && c.w.config.chart.type !== 'heatmap' && c.el.offsetParent
            && !c.el.closest('.health-group-off'));
    const textWidth = c => {
        const g = c.el.querySelector('.apexcharts-yaxis:not(.apexcharts-yaxis-inversed) .apexcharts-yaxis-texts-g');
        return g ? Math.ceil(g.getBBox().width) : 0;
    };
    const even = !matchMedia('(max-width: 768px)').matches;
    let changed = false;
    const widths = charts.map(textWidth);
    const shared = Math.max(20, ...widths);
    charts.forEach((c, i) => {
        const y0 = c.w.config.yaxis[0];
        const minWidth = even ? shared : 20, had = y0.labels?.minWidth;
        // A pixel of slack: a measured width can differ by its rounding from one draw to the next.
        if (had === minWidth || (had > minWidth && had - minWidth < 2)) return;
        const yaxis = c.w.config.yaxis.map((y, k) => k !== 0 ? y
            : { ...y, labels: { ...y.labels, minWidth } });
        c.updateOptions({ yaxis }, false, false, false);
        changed = true;
    });
    if (changed) return;
    // Then any plot still off the shared edge (a hidden second axis keeps its own room) moves by what it measures.
    const plotLeft = c => c.el.querySelector('.apexcharts-grid')?.getBoundingClientRect().left;
    // The edge comes from where each plot sits without its move, and the move is never rounded: added to the last one in
    // whole pixels, two plots half a pixel apart passed each other on every draw and pushed the charts off the page.
    const moved = c => (c.w.config.grid.padding?.left || 0) - c._evenBase;
    const own = charts.map(c => {
        c._evenBase ??= c.w.config.grid.padding?.left || 0;
        const left = plotLeft(c);
        return left == null ? null : left - moved(c);
    });
    const edge = Math.max(...own.filter(x => x != null));
    charts.forEach((c, i) => {
        if (own[i] == null) return;
        const move = even ? Math.min(edge - own[i], MAX_EVEN_MOVE) : 0;
        if (Math.abs(move - moved(c)) < 0.5) return;
        const padding = { ...c.w.config.grid.padding, left: c._evenBase + move };
        c.updateOptions({ grid: { padding } }, false, false, false);
        changed = true;
    });
}
