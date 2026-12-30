// The spinner over a card's body while a load the reader asked for runs (a time range, a zoom, a filter that needs more
// data). View only, like chart-reveal.js: it never starts, orders, delays, or awaits a load. The card's body holds a
// .card-busy-overlay (app.css), shown while the card carries data-card-busy; its header stays in reach.

// A load quicker than this shows nothing: a spinner that flashes reads as a glitch.
const SHOW_AFTER_MS = 200;

/** @param {() => (Element | null)[]} cards The cards one load fills, looked up when the spinner shows. */
export function createBusy(cards) {
    let newest = 0;
    let timer = null;
    let shown = [];

    const show = () => {
        shown = cards().filter(Boolean);
        shown.forEach(c => c.setAttribute('data-card-busy', ''));
    };
    const clear = () => {
        clearTimeout(timer);
        timer = null;
        shown.forEach(c => c.removeAttribute('data-card-busy'));
        shown = [];
    };

    return {
        /**
         * Counts a load and returns the same promise. Every load comes through here, a poll included: a poll replaces
         * the asked load it interrupts, so the spinner waits for the newest one.
         * @param {Promise<any>} load
         * @param {boolean|'now'} asked true for a load the reader asked for, 'now' for a first load with nothing to show yet.
         */
        track(load, asked = false) {
            const n = ++newest;
            if (asked === 'now') show();
            else if (asked && !timer && !shown.length) timer = setTimeout(show, SHOW_AFTER_MS);
            load.finally(() => { if (n === newest) clear(); }).catch(() => { });
            return load;
        },
        /** Unmount. */
        clear() {
            newest++;
            clear();
        },
    };
}
