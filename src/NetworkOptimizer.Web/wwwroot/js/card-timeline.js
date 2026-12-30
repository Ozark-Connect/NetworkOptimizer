// A card's own timeline: Live View's scrubber (its markup, styles, ranges, speeds, and day ticks) for a card on a page
// with no map. It keeps its own moment and never follows the page's time range, so it stores nothing in lan-flow-data.js,
// whose playback state belongs to the map.
import { SCRUBBER_PRESETS, renderScrubberTicks } from './lan-flow-data.js?v=18';

const STEPS = 10000;
const SPEEDS = [0.5, 1, 2, 5, 10, 30, 60, 120, 360, 720, 1440];
const MAX_SPAN_MS = 90 * 86400000;    // the primary bucket's retention
// Released this near the right edge means live, without landing on it exactly. In time as well as in position: on a
// wide range the last steps span many minutes.
const LIVE_WITHIN_MS = 60000;
const DRAG_LOAD_MS = 500;
const TICK_MS = 1000;
const KEY_STEP_MS = 200;
const PAUSE_ICON = '<svg viewBox="0 0 12 12" width="10" height="10" fill="currentColor" aria-hidden="true"><rect x="2" y="1.500" width="2.800" height="9" rx="0.500"/><rect x="7.200" y="1.500" width="2.800" height="9" rx="0.500"/></svg>';
const PLAY_ICON = '<svg viewBox="0 0 12 12" width="10" height="10" fill="currentColor" aria-hidden="true"><path d="M3 1.500v9l7.500-4.500z"/></svg>';

/**
 * @param {HTMLElement} host Where the scrubber goes, emptied on destroy.
 * @param {object} o
 * @param {HTMLElement} o.badge The card's Live / Historic badge: a click on Historic returns to live.
 * @param {(at: Date | null, playing: boolean) => Promise<void>} o.onSeek Loads a moment, or live for null.
 * @param {() => void} o.onPause Live is paused.
 * @param {() => void} o.onResume Live runs again.
 * @param {string} o.storageKey Where the picked range is remembered in this browser.
 */
export function createTimeline(host, { badge, onSeek, onPause, onResume, storageKey }) {
    let saved = null;
    try { saved = localStorage.getItem(storageKey); } catch { /* localStorage unavailable */ }
    let preset = SCRUBBER_PRESETS.find(p => p.key === saved) ?? SCRUBBER_PRESETS.find(p => p.key === '24h');
    let dataStart = null;
    let at = null;              // ms shown, null = live
    let paused = false;
    let speed = 1;
    let playTimer = null;
    let loading = false;        // a playback load in flight
    let dragTimer = null;
    let lastLoad = 0;
    let gone = false;

    host.innerHTML = `
        <div class="lan-flow-map-scrubber is-inline">
            <div class="lan-flow-map-scrubber-row">
                <button class="lan-flow-map-scrubber-playpause" data-role="playpause" type="button"></button>
                <div class="lan-flow-map-speed-control">
                    <button class="lan-flow-map-speed-step" data-dir="-1" type="button" aria-label="Slower">-</button>
                    <span class="lan-flow-map-speed-label" data-role="speed-label"></span>
                    <button class="lan-flow-map-speed-step" data-dir="1" type="button" aria-label="Faster">+</button>
                </div>
                <select class="lan-flow-map-scrubber-window" aria-label="Timeline range"></select>
                <span data-role="left"></span>
                <span class="lan-flow-map-scrubber-track">
                    <input class="lan-flow-map-scrubber-range" type="range" min="0" max="${STEPS}" value="${STEPS}" aria-label="Timeline" />
                    <span class="lan-flow-map-scrubber-ticks"></span>
                </span>
                <span data-role="right"></span>
            </div>
        </div>`;
    const find = s => host.querySelector(s);
    noTime.holdTimeWidth(find('[data-role="right"]'), 'Live (Paused)');
    const range = find('.lan-flow-map-scrubber-range');
    const select = find('.lan-flow-map-scrubber-window');
    select.append(...SCRUBBER_PRESETS.map(p => new Option(p.label, p.key)));

    const available = () => dataStart == null ? MAX_SPAN_MS : Math.max(3600000, Math.min(MAX_SPAN_MS, Date.now() - dataStart));
    const span = () => Math.min(preset.ms ?? available(), available());
    const timeOf = value => Date.now() - span() * (1 - value / STEPS);
    const valueOf = ms => Math.max(0, Math.min(STEPS, Math.round(STEPS * (1 - (Date.now() - ms) / span()))));

    function draw() {
        range.value = at == null ? STEPS : valueOf(at);
        range.setAttribute('aria-valuetext', at == null ? 'Live' : noTime.tooltipLabel(new Date(at)));
        find('[data-role="right"]').textContent = at != null ? noTime.tooltipLabel(new Date(at)) : paused ? 'Live (Paused)' : 'Live';
        find('[data-role="speed-label"]').textContent = `${speed}x`;
        const button = find('[data-role="playpause"]');
        button.innerHTML = paused ? PLAY_ICON : PAUSE_ICON;
        button.setAttribute('aria-label', paused ? 'Play' : 'Pause');
        badge.textContent = at == null ? 'Live' : 'Historic';
        badge.classList.toggle('is-historic', at != null);
        badge.style.cursor = at == null ? '' : 'pointer';
        if (at != null) badge.setAttribute('data-tooltip', 'Click to return to live');
        else { badge.removeAttribute('data-tooltip'); badge._tippy?.destroy(); }
    }

    function drawRange() {
        select.value = preset.key;
        for (const o of select.options) {
            const ms = SCRUBBER_PRESETS.find(p => p.key === o.value).ms;
            o.disabled = ms != null && ms > available();
        }
        const days = span() / 86400000;
        find('[data-role="left"]').textContent = `-${preset.ms != null ? preset.label : days >= 2 ? `${Math.round(days)}d` : `${Math.round(days * 24)}h`}`;
        renderScrubberTicks(find('.lan-flow-map-scrubber-ticks'), Date.now() - span(), Date.now());
    }

    const isLive = (value, ms) => value >= STEPS - 2 && Date.now() - ms < LIVE_WITHIN_MS;

    function stopPlaying() { clearInterval(playTimer); playTimer = null; }

    function goLive() {
        stopPlaying();
        clearTimeout(dragTimer);
        at = null;
        paused = false;
        speed = 1;
        draw();
        onResume();
        onSeek(null, false);
    }

    // The table holds one moment at a time. A load slower than a tick is waited for: replaced on every tick, it would
    // never finish on a slow box.
    function play() {
        stopPlaying();
        const load = () => {
            if (loading) return;
            loading = true;
            Promise.resolve(onSeek(new Date(at), true)).catch(() => { }).finally(() => { loading = false; });
        };
        load();
        playTimer = setInterval(() => {
            at += TICK_MS * speed;
            if (at >= Date.now() - 2000) { goLive(); return; }
            draw();
            load();
        }, TICK_MS);
    }

    function togglePlay() {
        paused = !paused;
        draw();
        if (at != null) { clearTimeout(dragTimer); if (paused) stopPlaying(); else play(); }
        else if (paused) onPause();
        else onResume();
    }

    function park(ms) {
        stopPlaying();
        at = ms;
        paused = true;
        draw();
        clearTimeout(dragTimer);
        const load = () => { lastLoad = Date.now(); onSeek(new Date(ms), false); };
        const wait = DRAG_LOAD_MS - (Date.now() - lastLoad);
        if (wait <= 0) load();
        else dragTimer = setTimeout(load, wait);
    }

    function setRange(key, remember) {
        preset = SCRUBBER_PRESETS.find(p => p.key === key) ?? preset;
        if (remember) try { localStorage.setItem(storageKey, key); } catch { /* localStorage unavailable */ }
        drawRange();
        // A moment older than the new range moves to its left edge, the oldest it reaches.
        const oldest = Date.now() - span();
        if (at == null || at >= oldest) { draw(); return; }
        if (playTimer) { at = oldest; draw(); } else park(oldest);
    }

    range.addEventListener('pointerdown', () => { if (playTimer) { stopPlaying(); paused = true; draw(); } });
    range.addEventListener('input', () => {
        const value = Number(range.value), ms = timeOf(value);
        if (isLive(value, ms)) goLive();
        else park(ms);
    });
    select.addEventListener('change', () => setRange(select.value, true));
    const onBadge = () => { if (at != null) goLive(); };
    badge.addEventListener('click', onBadge);
    find('[data-role="playpause"]').addEventListener('click', togglePlay);
    for (const step of host.querySelectorAll('.lan-flow-map-speed-step')) {
        step.addEventListener('click', () => {
            const i = SPEEDS.indexOf(speed) + Number(step.dataset.dir);
            // Live has nothing ahead of it to play faster into.
            if (i < 0 || i >= SPEEDS.length || (at == null && SPEEDS[i] > 1)) return;
            speed = SPEEDS[i];
            if (at == null && speed < 1) { at = Date.now() - 5000; paused = false; play(); }
            draw();
        });
    }

    // Live View's keys, while the card is on show: Space plays and pauses; Left and Right step, faster the longer they are
    // held, and Shift steps nine times as far.
    let keyDir = 0, keyShift = false, keyTimer = null, keySince = 0;
    function keyStep() {
        const held = performance.now() - keySince;
        const units = (held > 2000 ? 35 : held > 1000 ? 12 : 4) * (keyShift ? 9 : 1);
        if (at == null && keyDir > 0) return;
        const now = Date.now();
        const ms = Math.max(now - span(), Math.min(now, (at ?? now) + keyDir * units * span() / STEPS));
        if (isLive(valueOf(ms), ms)) goLive();
        else park(ms);
    }
    function releaseKeys() { clearInterval(keyTimer); keyTimer = null; keyDir = 0; keyShift = false; }
    function takesKeys(e) {
        // Alt + Left is the browser's Back.
        if (e.ctrlKey || e.altKey || e.metaKey) return false;
        if (!host.checkVisibility({ visibilityProperty: true })) return false;
        const el = document.activeElement;
        if (!el || host.contains(el)) return true;
        return !el.isContentEditable && !el.matches('input, textarea, select') && !el.closest('[role="dialog"]');
    }
    const onKeyDown = (e) => {
        if (e.key === 'Shift') { keyShift = true; return; }
        if (![' ', 'ArrowLeft', 'ArrowRight'].includes(e.key) || !takesKeys(e)) return;
        e.preventDefault();
        if (e.key === ' ') { if (!e.repeat) togglePlay(); return; }
        const dir = e.key === 'ArrowLeft' ? -1 : 1;
        if (keyTimer && dir === keyDir) return;
        clearInterval(keyTimer);
        keyDir = dir;
        keyShift = e.shiftKey;
        keySince = performance.now();
        keyStep();
        keyTimer = setInterval(keyStep, KEY_STEP_MS);
    };
    const onKeyUp = (e) => {
        if (e.key === 'Shift') keyShift = false;
        else if (e.key === (keyDir < 0 ? 'ArrowLeft' : 'ArrowRight')) releaseKeys();
    };
    // A key let go while another window has focus sends no keyup.
    const onHide = () => { if (document.hidden) releaseKeys(); };
    document.addEventListener('keydown', onKeyDown);
    document.addEventListener('keyup', onKeyUp);
    window.addEventListener('blur', releaseKeys);
    document.addEventListener('visibilitychange', onHide);

    // The range trails now, so its midnights drift.
    const tickTimer = setInterval(() => { drawRange(); draw(); }, 60000);

    draw();
    drawRange();
    // Max spans the data there is; a range wider than that gives way to it.
    fetch('/api/monitoring/lan-flow-map/history/range', { credentials: 'same-origin' })
        .then(r => r.ok ? r.json() : null)
        .then(d => {
            if (gone || !d?.earliest) return;
            dataStart = new Date(d.earliest).getTime();
            if (preset.ms != null && preset.ms > available()) setRange('max', false);
            else drawRange();
        })
        .catch(() => { /* keeps the retention */ });

    return {
        /** Parks at a moment, widening the range for this visit when it is older. */
        seekTo(ms) {
            if (!Number.isFinite(ms)) return;
            const age = Date.now() - ms;
            if (age < 2000) { goLive(); return; }
            if (age > span()) {
                preset = SCRUBBER_PRESETS.find(p => (p.ms ?? Infinity) >= age);
                drawRange();
            }
            park(Math.max(ms, Date.now() - span()));
        },
        destroy() {
            gone = true;
            stopPlaying();
            clearTimeout(dragTimer);
            clearInterval(tickTimer);
            releaseKeys();
            document.removeEventListener('keydown', onKeyDown);
            document.removeEventListener('keyup', onKeyUp);
            window.removeEventListener('blur', releaseKeys);
            document.removeEventListener('visibilitychange', onHide);
            badge.removeEventListener('click', onBadge);
            badge._tippy?.destroy();
            host.innerHTML = '';
        },
    };
}
