// Prints the Guest Wi-Fi card alone, on its own page size. The page around it is hidden by rules that exist only while
// the card prints: an @page size left in app.css would apply to every other page the app prints.

let printing = null;

export function clear() {
    if (!printing) return;
    printing.host.remove();
    printing.style.remove();
    printing = null;
}

export async function printCard(card) {
    clear();
    const host = document.createElement('div');
    host.className = 'guest-card-print-host';
    host.appendChild(card.cloneNode(true));
    const style = document.createElement('style');
    style.textContent = '@page { size: 5in 7in; margin: 0; }'
        + '@media print {'
        + ' html, body { margin: 0 !important; padding: 0 !important; height: auto !important; min-height: 0 !important; overflow: visible !important; background: #fff !important; }'
        + ' body > *:not(.guest-card-print-host) { display: none !important; }'
        + ' body > .guest-card-print-host { display: block !important; } }';
    document.head.appendChild(style);
    document.body.appendChild(host);
    printing = { host, style };

    // A print started before an image is decoded leaves it out. One that cannot load prints without it.
    await Promise.all(Array.from(host.querySelectorAll('img')).map(image => image.decode().catch(() => { })));
    // Closed while the images loaded.
    if (!printing || printing.host !== host) return;

    // Only after printing, never right after print(): on iOS that returns while the sheet still draws the page.
    window.addEventListener('afterprint', clear, { once: true });
    window.print();
}
