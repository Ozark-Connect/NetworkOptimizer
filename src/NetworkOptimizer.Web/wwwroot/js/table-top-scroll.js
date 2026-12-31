// A scrollbar above a wide table that mirrors the table's own, so it pans without scrolling down to it.
// Markup: <div class="table-scroll-top" style="display: none;"><div></div></div> right above .table-responsive.

// Touch scrolls the table itself, and the mirror's sync interferes with momentum, so it is never shown there.
const IS_TOUCH = typeof window !== 'undefined'
    && window.matchMedia && window.matchMedia('(pointer: coarse)').matches;

// Overlay scrollbars (Firefox on Windows 11, macOS) take no room, stay thin and fade out, and no CSS thickens them.
// There both bars are drawn here instead, at the size of a classic one.
let overlayBars = null;
function hasOverlayBars() {
    if (overlayBars !== null) return overlayBars;
    const probe = document.createElement('div');
    probe.style.cssText = 'position:absolute;top:-200px;width:100px;height:100px;overflow:scroll';
    document.body.appendChild(probe);
    overlayBars = probe.offsetHeight === probe.clientHeight;
    probe.remove();
    return overlayBars;
}

const MIN_THUMB = 32;

/** Sizes and places a drawn bar's thumb for where its table is scrolled to. */
function placeThumb(track, table) {
    const room = track.clientWidth;
    const travel = table.scrollWidth - table.clientWidth;
    if (!room || travel <= 0) return;
    const width = Math.max(MIN_THUMB, room * table.clientWidth / table.scrollWidth);
    const thumb = track.firstElementChild;
    thumb.style.width = width + 'px';
    thumb.style.transform = `translateX(${(room - width) * table.scrollLeft / travel}px)`;
}

/** Drags the thumb, or pages toward a press on the track. getTable: some tables are re-created while held. */
function wireDrawnBar(track, getTable) {
    if (track._drawn) return;
    track._drawn = true;
    track.addEventListener('click', e => e.stopPropagation());
    track.addEventListener('pointerdown', e => {
        const table = getTable();
        if (e.button !== 0 || !table) return;
        e.preventDefault();
        const thumb = track.firstElementChild;
        if (e.target !== thumb) {
            const back = e.clientX < thumb.getBoundingClientRect().left;
            table.scrollBy({ left: (back ? -0.9 : 0.9) * table.clientWidth, behavior: 'smooth' });
            return;
        }
        const startX = e.clientX, startLeft = table.scrollLeft;
        const move = ev => {
            const now = getTable();
            const free = track.isConnected && track.clientWidth ? track.clientWidth - track.firstElementChild.offsetWidth : 0;
            if (now && free > 0) now.scrollLeft = startLeft + (ev.clientX - startX) * (now.scrollWidth - now.clientWidth) / free;
        };
        const stop = () => {
            window.removeEventListener('pointermove', move);
            window.removeEventListener('pointerup', stop);
            window.removeEventListener('pointercancel', stop);
        };
        window.addEventListener('pointermove', move);
        window.addEventListener('pointerup', stop);
        window.addEventListener('pointercancel', stop);
    });
}

/** The drawn bar under the table: inside its scroller and stuck to the left edge, so it goes when the scroller does. */
function lowerBar(bar, table) {
    let lower = table.querySelector(':scope > .table-scroll-drawn');
    if (!lower) {
        lower = document.createElement('div');
        lower.className = 'table-scroll-drawn';
        lower.setAttribute('aria-hidden', 'true');
        lower.appendChild(document.createElement('div'));
        wireDrawnBar(lower, () => bar._table);
    }
    if (table.lastElementChild !== lower) table.appendChild(lower);
    return lower;
}

function placeBoth(bar, table) {
    placeThumb(bar, table);
    const lower = table.querySelector(':scope > .table-scroll-drawn');
    if (lower) placeThumb(lower, table);
}

function measure(bar) {
    const table = bar._table;
    const overflow = !!table && table.scrollWidth > table.clientWidth + 1;
    bar.style.display = overflow ? '' : 'none';
    table?.classList.toggle('has-top-scroll', overflow);
    const drawn = overflow && hasOverlayBars();
    bar.classList.toggle('table-scroll-drawn', drawn);
    table?.classList.toggle('has-drawn-scroll', drawn);
    if (!drawn) table?.querySelector(':scope > .table-scroll-drawn')?.remove();
    if (!overflow) return;
    if (drawn) {
        wireDrawnBar(bar, () => bar._table);
        lowerBar(bar, table);
        placeBoth(bar, table);
        return;
    }
    bar.firstElementChild.style.width = table.scrollWidth + 'px';
    bar.scrollLeft = table.scrollLeft;
}

/**
 * Ties the bar to a table's scroll container, and measures it again when either changes size. Call it
 * again when the container is a new element, or null when there is none; for the same one it only measures.
 */
export function syncTopScroll(bar, table) {
    if (!bar || !bar.firstElementChild || IS_TOUCH) return;
    if (bar._table !== table) {
        bar._table = table;
        bar._sizes?.disconnect();
        if (table) {
            // The side that moves first leads until the next frame, or each would answer the other's scroll event.
            const follow = (lead, other) => {
                if (bar._table !== table) return;
                if (bar.classList.contains('table-scroll-drawn')) { placeBoth(bar, table); return; }
                if (bar._lead && bar._lead !== lead) return;
                bar._lead = lead;
                other.scrollLeft = lead.scrollLeft;
                requestAnimationFrame(() => { bar._lead = null; });
            };
            table.addEventListener('scroll', () => follow(table, bar));
            bar._follow = () => follow(bar, table);
            bar._sizes = new ResizeObserver(() => measure(bar));
            bar._sizes.observe(table);
            if (table.firstElementChild) bar._sizes.observe(table.firstElementChild);
        }
        if (!bar._wired) {
            bar._wired = true;
            bar.addEventListener('scroll', () => bar._follow?.());
        }
    }
    measure(bar);
}
