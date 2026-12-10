// Catch-up spinner for the live charts. Nothing refills a live buffer while the page is hidden (the
// browser throttles or freezes the polls, and a pushed chart gets no pushes), so on return the
// 5-minute window can hold a few points or none. When it does, the plot hides behind a spinner
// until the chart's history reload lands, rather than drawing those points first.

// A reload that never lands (a fetch failing, a circuit still reconnecting) shows what the chart has.
const MAX_WAIT_MS = 15000;
const CLASS = 'live-chart-catching-up';
// A machine that sleeps with the page in front stops its timers without the page ever going
// hidden, so a tick this late while visible counts as a return too.
const TICK_MS = 1000;
const STALL_MS = 20000;

/** True when the sorted sample times since `from` leave a hole longer than `maxGapMs`, up to now. */
export function hasHole(times, from, maxGapMs) {
    let prev = from;
    for (const t of times) {
        if (t <= from) continue;
        if (t - prev > maxGapMs) return true;
        prev = t;
    }
    return Date.now() - prev > maxGapMs;
}

/**
 * Watches page visibility for one chart. `isLive()` gates it to live mode; `isStale(since)` says
 * whether the buffer missed data while away. A return by visibility is reloaded by the chart's own
 * visibility path; a stall seen while visible calls `onStall()` to start that reload. The chart
 * calls done() once its reload has drawn.
 */
export function createCatchUp({ el, isLive, isStale, onStall }) {
    let hiddenAt = document.hidden ? Date.now() : 0;
    let lastTick = Date.now();
    let timer = null;
    let active = false;
    const set = (on) => {
        active = on;
        el()?.classList.toggle(CLASS, on);
        clearTimeout(timer);
        timer = on ? setTimeout(() => set(false), MAX_WAIT_MS) : null;
    };
    // Registered at import, ahead of any handler a chart adds at mount: the spinner is up before
    // that handler starts its reload, and before the first frame back can show the stale plot.
    document.addEventListener('visibilitychange', () => {
        if (document.hidden) { hiddenAt = Date.now(); return; }
        const from = hiddenAt;
        hiddenAt = 0;
        lastTick = Date.now();
        if (from && isLive() && isStale(from)) set(true);
    });
    setInterval(() => {
        const now = Date.now();
        const from = lastTick;
        lastTick = now;
        // Hidden, or shown with its event still queued: the visibility path owns that return.
        if (document.hidden || hiddenAt || now - from < STALL_MS) return;
        if (isLive() && isStale(from)) {
            set(true);
            onStall?.();
        }
    }, TICK_MS);
    return {
        isActive: () => active,
        done: () => { if (active) set(false); },
    };
}
