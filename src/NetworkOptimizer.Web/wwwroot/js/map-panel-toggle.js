// The LAN maps' collapsible panels (Controls; Filter and Overlays on a phone), shared by the 3D and 2D maps.

/**
 * Opens or closes a panel's body by animating the panel box itself, width and height together. The body keeps
 * its open width while the box narrows over it, so the rows slide under the edge instead of squashing. Sizes are
 * measured both ways first (FLIP): neither "auto" size can be transitioned.
 */
export function togglePanelBody(panel, body) {
    const collapsing = !body.classList.contains('is-collapsed');
    if (panel._toggleEnd) panel._toggleEnd();
    if (window.matchMedia('(prefers-reduced-motion: reduce)').matches) {
        body.classList.toggle('is-collapsed', collapsing);
        return;
    }
    panel.classList.add('is-animating');
    const open = () => body.classList.remove('is-collapsed');
    const shut = () => body.classList.add('is-collapsed');
    const measure = () => { const r = panel.getBoundingClientRect(); return { w: r.width, h: r.height }; };
    // Open size and the body's open width, then the closed size, each read with the state applied.
    open();
    const openSize = measure(), bodyWidth = body.getBoundingClientRect().width;
    shut();
    const shutSize = measure();
    const [from, to] = collapsing ? [openSize, shutSize] : [shutSize, openSize];
    open();
    body.style.width = `${bodyWidth}px`;
    body.style.opacity = collapsing ? '1' : '0';
    panel.style.overflow = 'hidden';
    panel.style.width = `${from.w}px`;
    panel.style.height = `${from.h}px`;
    void panel.offsetWidth;
    // Even ease-in-out, not a front-loaded one: the rows stay in view through the motion, fading late on close.
    const ease = 'cubic-bezier(0.4, 0, 0.2, 1)';
    panel.style.transition = `width 280ms ${ease}, height 280ms ${ease}`;
    body.style.transition = collapsing ? 'opacity 140ms ease-in 140ms' : 'opacity 200ms ease-out 60ms';
    panel.style.width = `${to.w}px`;
    panel.style.height = `${to.h}px`;
    body.style.opacity = collapsing ? '0' : '1';
    const end = () => {
        clearTimeout(timer);
        panel.removeEventListener('transitionend', onEnd);
        panel._toggleEnd = null;
        if (collapsing) shut();
        for (const p of ['overflow', 'width', 'height', 'transition']) panel.style[p] = '';
        for (const p of ['width', 'opacity', 'transition']) body.style[p] = '';
        // Flush before transitions come back: in one frame, the body's own CSS transition replays the change.
        void panel.offsetWidth;
        panel.classList.remove('is-animating');
    };
    const onEnd = (e) => { if (e.target === panel && e.propertyName === 'height') end(); };
    // transitionend never fires when nothing changed size; the timer finishes the toggle anyway.
    const timer = setTimeout(end, 360);
    panel.addEventListener('transitionend', onEnd);
    panel._toggleEnd = end;
}

/**
 * On a phone, the open Filter panel reaches across to the closed Overlays header, so the search box shows its whole
 * placeholder. Call it right before opening the filter, after closing Overlays; app.css reads the width.
 */
export function stretchFilterToControls(filter, controls) {
    const host = filter.parentElement;
    if (!host) return;
    const f = filter.getBoundingClientRect();
    let right;
    if (controls?.isConnected) {
        const c = controls.getBoundingClientRect();
        // Mid-close, the box's inline width is already its closed width (togglePanelBody).
        right = c.right - (parseFloat(controls.style.width) || c.width);
    } else {
        right = host.getBoundingClientRect().right - 50;
    }
    filter.style.setProperty('--lfm-filter-open-w', `${Math.max(0, right - f.left - 8)}px`);
}

/**
 * Closes any open panel when a press lands outside it. `panels` returns the [panel, body] pairs that collapse
 * now; `inside(target)` marks other elements that count as inside (a menu a panel opened). Returns a dispose.
 */
export function closePanelsOnOutsidePress(panels, inside = () => false) {
    const onPress = (e) => {
        if (inside(e.target)) return;
        for (const [panel, body] of panels()) {
            if (panel && body && panel.isConnected && !panel.contains(e.target) && !body.classList.contains('is-collapsed')) {
                togglePanelBody(panel, body);
            }
        }
    };
    document.addEventListener('pointerdown', onPress, true);
    return () => document.removeEventListener('pointerdown', onPress, true);
}

/**
 * Ctrl+F (Cmd+F on a Mac) focuses a map's client filter while the map has focus: fullscreen, the last press landed on
 * `stage()`, or keyboard focus is inside it. Otherwise, or with the filter hidden, the browser's own find runs.
 * Returns a dispose.
 */
export function focusFilterOnFind(stage, search, isFullscreen) {
    let engaged = false;
    const onPress = (e) => { engaged = !!stage()?.contains(e.target); };
    const onKey = (e) => {
        if (e.key?.toLowerCase() !== 'f' || !(e.ctrlKey || e.metaKey) || e.altKey || e.shiftKey) return;
        const box = search();
        // Not rendered (no filter on this page, or its panel collapsed): leave the key to the browser.
        if (!box?.isConnected || !box.getClientRects().length) return;
        if (!isFullscreen() && !engaged && !stage()?.contains(document.activeElement)) return;
        e.preventDefault();
        box.focus();
        box.select();
    };
    document.addEventListener('pointerdown', onPress, true);
    document.addEventListener('keydown', onKey);
    return () => {
        document.removeEventListener('pointerdown', onPress, true);
        document.removeEventListener('keydown', onKey);
    };
}
