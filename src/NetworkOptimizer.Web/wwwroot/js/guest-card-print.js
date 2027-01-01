// Prints the Guest Wi-Fi card alone, on its own page size. The page around it is hidden by rules that exist only while
// the card's dialog is open: an @page size left in app.css would apply to every other page the app prints.

let open = null;

// The browser's own Print, and one that draws again after an option changed, both print the card as it is now.
function onBeforePrint() {
    if (open) place();
}

export function watch(card) {
    clear();
    const style = document.createElement('style');
    style.textContent = '@page { size: 5in 7in; margin: 0; }'
        + '@media print {'
        + ' html, body { margin: 0 !important; padding: 0 !important; height: auto !important; min-height: 0 !important; overflow: visible !important; background: #fff !important; }'
        + ' body > *:not(.guest-card-print-host) { display: none !important; }'
        + ' body > .guest-card-print-host { display: block !important; } }';
    document.head.appendChild(style);
    const host = document.createElement('div');
    host.className = 'guest-card-print-host';
    document.body.appendChild(host);
    open = { card, host, style, html: null };
    place();
    window.addEventListener('beforeprint', onBeforePrint);
}

// Copied again only when it changed: a new copy's images are not decoded yet.
function place() {
    const html = open.card.outerHTML;
    if (html === open.html) return;
    open.html = html;
    open.host.replaceChildren(open.card.cloneNode(true));
}

// Only when the dialog closes, never on afterprint: a phone fires that while its print sheet still draws the page, and
// the sheet then shows the whole page instead of the card.
export function clear() {
    if (!open) return;
    window.removeEventListener('beforeprint', onBeforePrint);
    open.host.remove();
    open.style.remove();
    open = null;
}

export async function printCard() {
    if (!open) return;
    place();
    const current = open;
    // A print started before an image is decoded leaves it out. One that cannot load prints without it.
    await Promise.all(Array.from(current.host.querySelectorAll('img')).map(image => image.decode().catch(() => { })));
    // Closed while the images loaded.
    if (open === current) window.print();
}
