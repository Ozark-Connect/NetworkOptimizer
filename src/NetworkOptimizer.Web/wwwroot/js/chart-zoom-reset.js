// Reset zoom for a card of charts whose drag zoom becomes a time window, as ISP Health's chart has.
// This keeps the window the zoom replaced and owns the button; the card reads and restores its own window.

// The maps' Fit all icon. A copy: map-core.js has it, and importing that loads the map code.
const FIT_ICON = '<svg viewBox="0 0 24 24" width="14" height="14" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><polyline points="4 14 4 20 10 20"></polyline><polyline points="20 10 20 4 14 4"></polyline><line x1="14" y1="10" x2="20" y2="4"></line><line x1="4" y1="20" x2="10" y2="14"></line></svg>';

/**
 * One Reset zoom button for every chart in the container. While zoomed it sits at the upper right of the chart the
 * pointer is on, in that chart's title row: over the plot it would cover the newest event marks. Left of the series chips
 * where the chart has them; on a phone it is the icon alone.
 * Returns { show(bool), remove() }. A remount replaces the button, never stacks a second one.
 */
function zoomResetButton(container, onReset) {
    if (!container) return { show() { }, remove() { } };
    container._zoomReset?.remove();
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'btn btn-sm btn-secondary chart-zoom-reset';
    btn.innerHTML = `${FIT_ICON}<span>Reset zoom</span>`;
    btn.setAttribute('aria-label', 'Reset zoom');
    btn.addEventListener('click', onReset);
    let zoomed = false;
    // The stats table is a .chart-card too, with no chart to reset.
    const place = card => {
        const head = zoomed && card?.querySelector('.apexcharts-canvas') ? card.querySelector('.chart-header') : null;
        if (!head) btn.remove();
        else if (btn.parentElement !== head) head.appendChild(btn);
    };
    const over = e => place(e.target.closest?.('.chart-card'));
    const leave = () => place(null);
    container.addEventListener('pointerover', over);
    container.addEventListener('mouseleave', leave);
    const handle = {
        // A zoom ends with the pointer still on its chart, so the button shows there at once.
        show(on) { zoomed = on; place(container.querySelector('.chart-card:hover')); },
        remove() {
            btn.remove();
            container.removeEventListener('pointerover', over);
            container.removeEventListener('mouseleave', leave);
            if (container._zoomReset === handle) container._zoomReset = null;
        },
    };
    container._zoomReset = handle;
    return handle;
}

/**
 * Reset zoom for one card: back to the window the first zoom (a drag, or a moment framed from a tile) replaced, a preset
 * and its shift or a custom range.
 * @param {() => { hours: number, offset: number, custom: boolean, from: Date|null, to: Date|null }} read the window now
 * @param {(back: object, container: HTMLElement) => void} restore puts one back and reloads
 */
export function createZoomReset(read, restore) {
    let back = null;
    let button = null;
    let container = null;
    const clear = () => { back = null; button?.show(false); };
    const reset = () => {
        const window = back;
        if (!window || !container?.isConnected) return;
        clear();
        container.querySelectorAll('[data-range]').forEach(b => b.classList.toggle('active', !window.custom && b.dataset.range === String(window.hours)));
        restore(window, container);
    };
    return {
        mount(el) { container = el; button = zoomResetButton(el, reset); },
        /** Keeps the window a zoom replaces. A zoom inside a zoom keeps the first one. */
        keep() { back ??= read(); button?.show(true); },
        clear,
        unmount() { button?.remove(); button = container = back = null; },
    };
}
