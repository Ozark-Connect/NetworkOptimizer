// Device Details: the page glue around the shared modules (device-health-charts.js, port-stats-table.js).
import { syncTopScroll } from './table-top-scroll.js?v=3';
import { bindLoadHistory } from './load-history-hover.js?v=1';

let page = null;
let onSeek = null;
let onVisibility = null;
let onTileClick = null;
let onCardFilter = null;
let onHoldOver = null;
let onHoldLeave = null;
let holdCell = null;
let holdTimer = null;
let tickObserver = null;
let tabsObserver = null;
let tickTimer = null;
let lastTickAt = 0;
let lastResumeAt = 0;
let releaseLoadHistory = null;

/**
 * Binds the page. A tile's strip seeks the charts to its moment (spark-trace.js raises spark-seek); a click on a
 * tile above the strip lands on the card it names (data-tile-target). Hiding the tab pauses Live Processes.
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
        const target = e.target.closest('[data-tile-target]')?.dataset.tileTarget;
        // Only when the click lands on it: Port Statistics keeps its own time otherwise.
        if (target === 'port-statistics') window.__portStatsTable?.showMoment?.(at);
        landOn(target);
    };
    window.__deviceTabs = { showTabOf };
    onTileClick = (e) => {
        const tab = e.target.closest('[data-tab-key]');
        if (tab && root.contains(tab)) { showTab(tab.dataset.tabKey); return; }
        const tile = e.target.closest('[data-tile-target]');
        if (!tile || !root.contains(tile) || e.defaultPrevented) return;
        if (e.target.closest('a, button')) return;
        if (tile.dataset.tileAction === 'uplink') openUplink();
        else landOn(tile.dataset.tileTarget);
    };
    // The card opens outside the page's root, so its filter button is found from the document.
    onCardFilter = (e) => {
        const button = e.target.closest?.('.tip-filter');
        if (!button) return;
        const card = button.closest('[data-tippy-root]')?._tippy;
        if (!card?.reference.closest?.('.device-proc-table')) return;
        page?.ref.invokeMethodAsync('FilterProcesses', button.dataset.filter).catch(() => { });
        card.hide();
    };
    // A process name or command under the pointer holds the table, and so does its copy card, which opens outside the
    // table: the row would otherwise move or go while its text is read or copied. Mouse only: a tap never leaves.
    onHoldOver = (e) => {
        if (e.pointerType !== 'mouse') return;
        const cell = e.target.closest?.('.device-proc-table [data-copy-card]');
        if (cell) { hold(cell); return; }
        if (holdCell && !holdTimer) holdTimer = setInterval(releaseWhenClosed, 150);
    };
    onHoldLeave = () => { if (holdCell && !holdTimer) holdTimer = setInterval(releaseWhenClosed, 150); };
    document.addEventListener('click', onCardFilter);
    document.addEventListener('pointerover', onHoldOver);
    document.documentElement.addEventListener('pointerleave', onHoldLeave);
    onVisibility = () => {
        reportVisibility();
        checkTicks();
    };
    // An address can name a tab this device does not have.
    if (!root.querySelector(`[data-tab-key="${root.dataset.tab}"]`)) showTab('health');
    lastTickAt = Date.now();
    tickObserver = new MutationObserver(() => { lastTickAt = Date.now(); checkTicks(); });
    tickObserver.observe(root, { subtree: true, attributes: true, attributeFilter: ['data-proc-tick'] });
    tickTimer = setInterval(checkTicks, 1000);
    document.addEventListener('spark-seek', onSeek);
    root.addEventListener('click', onTileClick);
    document.addEventListener('visibilitychange', onVisibility);
    root.querySelectorAll('[data-mirror-of]').forEach(mirrorTimeControls);
    releaseLoadHistory = bindLoadHistory(root);
    const tabs = root.querySelector('.device-page-tabs'), bottom = root.querySelector('.device-page-tabs-bottom');
    if (tabs && bottom) {
        // Scrolled past only: tabs still below the fold are on their way into view.
        tabsObserver = new IntersectionObserver(([e]) =>
            bottom.classList.toggle('is-shown', !e.isIntersecting && e.boundingClientRect.top < innerHeight / 2));
        tabsObserver.observe(tabs);
    }
}

function reportVisibility() {
    page?.ref.invokeMethodAsync('ProcessesVisibility', document.visibilityState === 'visible').catch(() => { });
}

// A sample is due every 2 s; a slow device takes longer over one, so three in a row go missing before the badge changes.
const TICK_STALE_MS = 7000;
const RESUME_RETRY_MS = 3000;

// Live Processes says Reconnecting while its samples do not arrive. Judged here, never on the server: after a sleep the
// connection is dead but looks open for up to 30 s, and the page keeps the last Live badge it was sent.
function checkTicks() {
    const card = page?.root.querySelector('.device-proc-card');
    if (!card || document.visibilityState !== 'visible') return;
    const tick = card.querySelector('[data-proc-tick]')?.dataset.procTick;
    const now = Date.now();
    const paused = tick === 'paused';
    const stale = paused || (tick != null && now - lastTickAt > TICK_STALE_MS);
    const was = card.hasAttribute('data-proc-stale');
    if (stale !== was) card.toggleAttribute('data-proc-stale', stale);
    // The report that the tab is back can be lost on the dead connection: sent again while paused, and once samples
    // return, so a pause still counting down on the server is called off.
    if ((paused && now - lastResumeAt > RESUME_RETRY_MS) || (was && !stale)) {
        lastResumeAt = now;
        reportVisibility();
    }
}

function hold(cell) {
    clearInterval(holdTimer);
    holdTimer = null;
    const was = holdCell;
    holdCell = cell;
    if (!was) page?.ref.invokeMethodAsync('ProcessesHold', true).catch(() => { });
}

// The pointer is off the cell: the table runs again once no copy card is open. Any row's card, not the last cell's: on its
// way to a card the pointer crosses other rows, and each of them takes the hold.
function releaseWhenClosed() {
    const open = [...document.querySelectorAll('[data-tippy-root]')].some(r =>
        r._tippy?.state.isVisible && r._tippy.reference.isConnected && r._tippy.reference.closest('.device-proc-table'));
    if (open) return;
    clearInterval(holdTimer);
    holdTimer = null;
    holdCell = null;
    page?.ref.invokeMethodAsync('ProcessesHold', false).catch(() => { });
}

let mirrors = [];

/** Makes one element read as another of the same shape, keeping its nodes; false when the shapes differ. */
function syncCopy(to, from) {
    if (to.tagName !== from.tagName || to.childNodes.length !== from.childNodes.length) return false;
    for (const name of to.getAttributeNames()) if (!from.hasAttribute(name)) to.removeAttribute(name);
    for (const name of from.getAttributeNames()) if (to.getAttribute(name) !== from.getAttribute(name)) to.setAttribute(name, from.getAttribute(name));
    return [...from.childNodes].every((child, i) => {
        const own = to.childNodes[i];
        if (child.nodeType !== own.nodeType) return false;
        if (child.nodeType === Node.ELEMENT_NODE) return syncCopy(own, child);
        if (own.nodeValue !== child.nodeValue) own.nodeValue = child.nodeValue;
        return true;
    });
}

/**
 * Shows a card's time selector on another card, in lock step: the copy is redrawn from the source on every change,
 * and a click on it clicks the source's control, so one window drives both and neither keeps state of its own.
 * The custom-range popover stays with the source, which scrolls into view to show it.
 */
function mirrorTimeControls(mirror) {
    const card = document.getElementById(mirror.dataset.mirrorOf);
    const source = card?.querySelector('.time-window-controls');
    if (!source) return;
    const draw = () => {
        const copy = source.cloneNode(true);
        copy.querySelector('[data-popover]')?.remove();
        // Changed in place: a button replaced between press and release never gets its click.
        if (!mirror.firstElementChild || !syncCopy(mirror.firstElementChild, copy)) mirror.replaceChildren(copy);
    };
    let queued = false;
    const observer = new MutationObserver((records) => {
        if (records.every(r => r.target.closest?.('[data-popover]'))) return;
        if (queued) return;
        queued = true;
        requestAnimationFrame(() => { queued = false; draw(); });
    });
    observer.observe(source, { subtree: true, childList: true, attributes: true, characterData: true });
    const onClick = (e) => {
        const ctl = e.target.closest('.custom-range-clear, [data-range], [data-shift], [data-action]');
        if (!ctl || !mirror.contains(ctl)) return;
        e.preventDefault();
        e.stopPropagation();
        const sel = ctl.classList.contains('custom-range-clear') ? '.custom-range-clear'
            : ctl.dataset.range != null ? `[data-range="${ctl.dataset.range}"]`
            : ctl.dataset.shift != null ? `[data-shift="${ctl.dataset.shift}"]`
            : `[data-action="${ctl.dataset.action}"]`;
        source.querySelector(sel)?.click();
        if (ctl.dataset.action === 'custom-range') card.scrollIntoView({ behavior: 'smooth', block: 'start' });
    };
    mirror.addEventListener('click', onClick);
    draw();
    mirrors.push(() => { observer.disconnect(); mirror.removeEventListener('click', onClick); });
}

/**
 * Shows a tab. The script owns it: the tab changes at once, on a slow or lost connection too, and the server hears of
 * it for the address. A tab this device does not have opens Health. `landing`: the caller scrolls to something on it next.
 */
export function showTab(tab, landing = false) {
    if (!page) return;
    const { root, ref } = page;
    const has = key => root.querySelector(`[data-tab-key="${key}"]`);
    if (!has(tab)) tab = 'health';
    if (root.dataset.tab === tab) return;
    root.dataset.tab = tab;
    root.querySelectorAll('[data-tab-key]').forEach(b => b.classList.toggle('active', b.dataset.tabKey === tab));
    window.__healthCharts?.setView(tab, landing);
    // Scrolled down one tab, the next opens at its top, not part way into it.
    const scroller = window.scrollRestoration?.container() ?? document.scrollingElement;
    const pane = [...root.querySelectorAll('.device-tab-pane')].find(p => p.dataset.tabs.split(' ').includes(tab) && p.offsetHeight > 0);
    const above = pane ? pane.getBoundingClientRect().top - Math.max(0, scroller.getBoundingClientRect().top) - 16 : 0;
    if (above < 0) scroller.scrollTop += above;
    ref.invokeMethodAsync('DeviceTabShown', tab).catch(() => { });
}

/** Shows the tab a card or chart is on. The Wi-Fi charts share their card with Health, so the chart's group decides. */
function showTabOf(id) {
    const el = document.getElementById(id);
    const tabs = el?.closest('.device-tab-pane')?.dataset.tabs.split(' ');
    if (!tabs) return;
    const group = el.closest('[data-health-group]')?.dataset.healthGroup;
    if (group) showTab(group === 'wifi' ? 'wifi' : 'health', true);
    else if (!tabs.includes(page?.root.dataset.tab)) showTab(tabs[0], true);
}

/** Scrolls to a card and rings it, the app's landing for a target on the same page. */
export function landOn(id, block = 'center') {
    if (!id) return;
    showTabOf(id);
    // The chart it names may sit in a group the reader filtered out.
    window.__healthCharts?.revealChart?.(id);
    window.noHighlightTarget?.(id, block);
}

/** The LAN Health tile: Port Statistics with the uplink row open. */
export function openUplink() {
    window.__portStatsTable?.openUplink?.();
    landOn('port-statistics');
}

/** Puts the charts' window in the address, for a reload or a shared link. False once another page is open, which it leaves alone. */
export function writeWindowUrl(url) {
    const next = new URL(url, location.origin);
    const plain = path => decodeURIComponent(path).toLowerCase().replace(/[:-]/g, '');
    if (!page || plain(location.pathname) !== plain(next.pathname)) return false;
    const site = new URLSearchParams(location.search).get('site');
    if (site) next.searchParams.set('site', site);
    next.hash = location.hash;
    // The entry's own state stays: Blazor numbers its history there.
    if (next.href !== location.href) history.replaceState(history.state, '', next);
    return true;
}

/** Keeps the Processes table's upper scrollbar in step with the table after each render. */
export function syncProcessScroll(bar, wrap) {
    syncTopScroll(bar, wrap);
}

export function unbind() {
    mirrors.forEach(release => release());
    mirrors = [];
    releaseLoadHistory?.();
    releaseLoadHistory = null;
    if (onSeek) document.removeEventListener('spark-seek', onSeek);
    if (onVisibility) document.removeEventListener('visibilitychange', onVisibility);
    if (onTileClick && page?.root) page.root.removeEventListener('click', onTileClick);
    if (onCardFilter) document.removeEventListener('click', onCardFilter);
    if (onHoldOver) document.removeEventListener('pointerover', onHoldOver);
    if (onHoldLeave) document.documentElement.removeEventListener('pointerleave', onHoldLeave);
    clearInterval(holdTimer);
    holdTimer = holdCell = null;
    clearInterval(tickTimer);
    tickObserver?.disconnect();
    tabsObserver?.disconnect();
    tabsObserver = null;
    tickTimer = tickObserver = null;
    onSeek = onVisibility = onTileClick = onCardFilter = onHoldOver = onHoldLeave = null;
    page = null;
    delete window.__deviceTabs;
}
