// A floating copy of a card's header button. On desktop, while the button has data-float, the copy sits
// in the lower right of the card's visible area and clicks the real button. Both on screen at once is
// deliberate; only a copy right beside the real one is hidden. Settings has its own version
// (settings-section-save.js), tied to save rows and unsaved edits.

const DESKTOP = '(min-width: 769px)';
const MIN_VISIBLE = 160;   // px of the card on screen before the copy is worth showing
const MIN_GAP = 160;       // px between the real button and the copy when both are on screen
const MIN_CARD = 240;      // px, the shortest card that gets a copy
const HEIGHT = 36;         // px, a .btn's own height, for the room kept before the copy first shows
const INSET = 16;          // px between the copy and the bottom of the card's visible area

/** Floats button for as long as it is mounted. Call dispose() on the result to remove the copy. */
export function mount(button) {
    const card = button?.closest('.card');
    if (!card) return null;
    const row = button.parentElement;
    const desktop = window.matchMedia(DESKTOP);
    let frame = 0;

    const copy = document.createElement('button');
    copy.type = 'button';
    copy.className = 'btn btn-primary floating-card-button';
    copy.hidden = true;
    copy.addEventListener('click', () => button.click());
    document.body.appendChild(copy);

    const place = () => {
        frame = 0;
        const wanted = desktop.matches && button.hasAttribute('data-float');
        // The page scrolls inside .page-content, so that box, not the window, is the visible area.
        const area = (card.closest('.page-content') ?? document.documentElement).getBoundingClientRect();
        const top = Math.max(area.top, 0);
        const bottom = Math.min(area.bottom, window.innerHeight);

        // Room under the last row, whose own actions the copy would otherwise cover for good. A card ending
        // in Show more has that room already.
        const room = copy.offsetHeight || HEIGHT;
        const height = card.offsetHeight - (parseFloat(card.style.paddingBottom) || 0);
        const tall = height >= MIN_CARD;
        const reserve = wanted && tall && !card.querySelector('.pagination');
        card.style.paddingBottom = reserve ? `${room + 2 * INSET}px` : '';

        const rect = card.getBoundingClientRect();
        const visibleBottom = Math.min(rect.bottom, bottom);
        const realBottom = button.getBoundingClientRect().bottom;
        const show = wanted && tall
            && visibleBottom - Math.max(rect.top, top) >= MIN_VISIBLE
            && (realBottom <= top || visibleBottom - INSET - room - realBottom >= MIN_GAP);
        copy.hidden = !show;
        if (!show) return;
        copy.textContent = button.textContent.trim();
        copy.disabled = button.disabled;
        copy.style.right = `${window.innerWidth - row.getBoundingClientRect().right}px`;
        copy.style.bottom = `${window.innerHeight - visibleBottom + INSET}px`;
    };
    const schedule = () => { if (!frame) frame = requestAnimationFrame(place); };

    window.addEventListener('scroll', schedule, { passive: true, capture: true });
    window.addEventListener('resize', schedule, { passive: true });
    const changes = new MutationObserver(schedule);
    changes.observe(button, { attributes: true, attributeFilter: ['disabled', 'data-float'], childList: true, characterData: true, subtree: true });
    // The parent as well: a card above that grows or shrinks moves this one without a scroll.
    const sizes = new ResizeObserver(schedule);
    sizes.observe(card);
    sizes.observe(card.parentElement);
    schedule();

    return {
        dispose() {
            window.removeEventListener('scroll', schedule, { capture: true });
            window.removeEventListener('resize', schedule);
            changes.disconnect();
            sizes.disconnect();
            if (frame) cancelAnimationFrame(frame);
            card.style.paddingBottom = '';
            copy.remove();
        }
    };
}
