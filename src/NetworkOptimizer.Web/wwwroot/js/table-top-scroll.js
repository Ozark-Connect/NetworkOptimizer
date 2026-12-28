// A scrollbar above a wide table that mirrors the table's own, so it pans without scrolling down to it.
// Markup: <div class="table-scroll-top" style="display: none;"><div></div></div> right above .table-responsive.

// Touch scrolls the table itself, and the mirror's sync interferes with momentum, so it is never shown there.
const IS_TOUCH = typeof window !== 'undefined'
    && window.matchMedia && window.matchMedia('(pointer: coarse)').matches;

function measure(bar) {
    const table = bar._table;
    const overflow = !!table && table.scrollWidth > table.clientWidth + 1;
    bar.style.display = overflow ? '' : 'none';
    table?.classList.toggle('has-top-scroll', overflow);
    if (!overflow) return;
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
                if (bar._table !== table || (bar._lead && bar._lead !== lead)) return;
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
