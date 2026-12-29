// Device Details: the page glue around the shared modules (device-health-charts.js, port-stats-table.js).
import { syncTopScroll } from './table-top-scroll.js?v=2';

let page = null;
let onSeek = null;
let onVisibility = null;
let onTileClick = null;

/**
 * Binds the page. A tile's strip seeks the charts to its moment (spark-trace.js raises spark-seek); a click on a
 * tile above the strip lands on the card it names (data-tile-target). Hiding the tab pauses Processes.
 */
export function bind(root, dotNetRef) {
    unbind();
    page = { root, ref: dotNetRef };
    onSeek = (e) => {
        if (!root.contains(e.target)) return;
        const at = e.detail?.at;
        if (!Number.isFinite(at) || !window.__healthCharts?.frameMoment) return;
        // Taken here: the default seeks Live View's map, which this page does not have.
        e.preventDefault();
        window.__healthCharts.frameMoment(new Date(at).toISOString());
        window.__portStatsTable?.seekTime(new Date(at).toISOString());
        const target = e.target.closest('[data-tile-target]')?.dataset.tileTarget;
        if (target) window.noHighlightTarget?.(target, 'center');
    };
    onTileClick = (e) => {
        const tile = e.target.closest('[data-tile-target]');
        if (!tile || !root.contains(tile) || e.defaultPrevented) return;
        if (e.target.closest('a, button')) return;
        if (tile.dataset.tileAction === 'uplink') openUplink();
        else landOn(tile.dataset.tileTarget);
    };
    onVisibility = () => {
        page?.ref.invokeMethodAsync('ProcessesVisibility', document.visibilityState === 'visible').catch(() => { });
    };
    document.addEventListener('spark-seek', onSeek);
    root.addEventListener('click', onTileClick);
    document.addEventListener('visibilitychange', onVisibility);
}

/** Scrolls to a card and rings it, the app's landing for a target on the same page. */
export function landOn(id) {
    if (!id) return;
    window.noHighlightTarget?.(id, 'center');
}

/** Plays Port Statistics back to a moment (ISO), or null for live: the page's charts moved. */
export function seekPorts(iso) {
    window.__portStatsTable?.seekTime(iso || null);
}

/** The LAN Health tile: Port Statistics with the uplink row open. */
export function openUplink() {
    window.__portStatsTable?.openUplink?.();
    landOn('port-statistics');
}

/** Keeps the Processes table's upper scrollbar in step with the table after each render. */
export function syncProcessScroll(bar, wrap) {
    syncTopScroll(bar, wrap);
}

export function unbind() {
    if (onSeek) document.removeEventListener('spark-seek', onSeek);
    if (onVisibility) document.removeEventListener('visibilitychange', onVisibility);
    if (onTileClick && page?.root) page.root.removeEventListener('click', onTileClick);
    onSeek = onVisibility = onTileClick = null;
    page = null;
}
