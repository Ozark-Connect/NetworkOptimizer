// Reset zoom for a chart card whose drag zoom becomes a time window, as ISP Health's chart has.
// The card keeps the window the zoom replaced and restores it; this only owns the button in the card header.

/**
 * Puts a hidden Reset zoom button at the front of the card's .chart-header-controls and returns
 * { show(bool), remove() }. A remount replaces the button, never stacks a second one.
 */
export function zoomResetButton(container, onReset) {
    const host = container?.querySelector('.chart-header-controls');
    if (!host) return { show() { }, remove() { } };
    host.querySelector(':scope > .chart-zoom-reset')?.remove();
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'btn btn-sm btn-secondary chart-zoom-reset';
    btn.textContent = 'Reset zoom';
    btn.style.display = 'none';
    btn.addEventListener('click', onReset);
    host.prepend(btn);
    return {
        show(on) { btn.style.display = on ? '' : 'none'; },
        remove() { btn.remove(); },
    };
}
