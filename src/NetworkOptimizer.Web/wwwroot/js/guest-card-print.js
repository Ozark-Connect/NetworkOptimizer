// Prints the Guest Wi-Fi card alone, on its own page size. The page around it is hidden by rules that exist only while
// the card's dialog is open: an @page size left in app.css would apply to every other page the app prints.

const WIDTH = 480, HEIGHT = 672;    // 5 x 7 in, in CSS pixels
const IMAGE_SCALE = 3;

// The iPhone or iPad Home Screen app. Never window.print() there, from the page or from a frame of its own: once the
// print sheet closes, iOS leaves the app on a blank screen with no way back. The card goes to the share sheet as an image instead, and Print is one of its actions.
const sharesCard = navigator.standalone === true;

let open = null;

// The browser's own Print, and one that draws again after an option changed, both print the card as it is now.
function onBeforePrint() {
    if (open) place();
}

export function watch(card, button) {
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
    const current = { card, button, host, style, html: null, image: null, file: null };
    open = current;
    current.changes = new MutationObserver(() => update(current));
    // A logo has no height until it loads, and load events do not bubble.
    current.onLoad = () => update(current);
    card.addEventListener('load', current.onLoad, true);
    update(current);
    if (sharesCard) button.addEventListener('click', onShareClick);
    window.addEventListener('beforeprint', onBeforePrint);
}

function update(current) {
    if (open !== current) return;
    current.changes.disconnect();
    fit(current.card);
    current.changes.observe(current.card, { subtree: true, childList: true, characterData: true, attributes: true });
    place();
}

// Scales the content down until the box holds all of it.
function fit(card) {
    const box = card.querySelector('.guest-card-box');
    for (let share = 1; share >= 0.5; share -= 0.03) {
        box.style.setProperty('--fit', share.toFixed(2));
        // Never scrollHeight: it does not count text that runs into the bottom padding.
        const end = box.getBoundingClientRect().bottom - parseFloat(getComputedStyle(box).paddingBottom);
        if (box.lastElementChild.getBoundingClientRect().bottom <= end + 0.5) return;
    }
}

// Copied again only when it changed: a new copy's images are not decoded yet.
function place() {
    const html = open.card.outerHTML;
    if (html === open.html) return;
    open.html = html;
    open.host.replaceChildren(open.card.cloneNode(true));
    if (sharesCard) prepare(open);
}

// Drawn ahead of the press: iOS opens the share sheet only right after a tap, and drawing can outlast that.
function prepare(current) {
    current.file = null;
    const image = current.image = drawCard(current.card);
    image.then(file => { if (current.image === image) current.file = file; }, () => { });
}

// Handled here while the image is ready. Otherwise the press goes on to the dialog, which calls printCard.
function onShareClick(e) {
    if (!open?.file) return;
    e.stopPropagation();
    share(open.file).catch(() => { });
}

async function share(file) {
    try {
        await navigator.share({ files: [file] });
    } catch (e) {
        if (e.name !== 'AbortError') throw e;    // AbortError: the sheet was closed
    }
}

async function asDataUrl(url) {
    const response = await fetch(url);
    if (!response.ok) throw new Error(`HTTP ${response.status}`);
    const blob = await response.blob();
    return await new Promise((resolve, reject) => {
        const reader = new FileReader();
        reader.onload = () => resolve(reader.result);
        reader.onerror = () => reject(reader.error);
        reader.readAsDataURL(blob);
    });
}

// The CSS rules that reach the card. Never its computed styles: those fix each width to a rounded value, and boxes that
// share a row then wrap.
function cardCss(copy) {
    const all = [copy, ...copy.querySelectorAll('*')];
    const collect = rules => Array.from(rules, rule => {
        if (rule.media) return matchMedia(rule.media.mediaText).matches ? collect(rule.cssRules) : '';
        if (!rule.selectorText) return '';
        return all.some(element => element.matches(rule.selectorText)) ? rule.cssText : '';
    }).join('\n');
    return Array.from(document.styleSheets, sheet => {
        try { return collect(sheet.cssRules); }
        catch { return ''; }    // Another site's sheet cannot be read
    }).join('\n');
}

// The card as a PNG: its own markup, with its CSS and images written into it, drawn through an SVG.
async function drawCard(card) {
    const copy = card.cloneNode(true);
    copy.style.width = `${WIDTH}px`;
    copy.style.height = `${HEIGHT}px`;
    const stage = document.createElement('div');
    stage.style.cssText = 'position:fixed;top:0;left:-10000px;';
    stage.appendChild(copy);
    document.body.appendChild(stage);
    try {
        await Promise.all(Array.from(copy.querySelectorAll('img')).map(async image => {
            try {
                image.src = await asDataUrl(image.src);
                await image.decode();
            } catch { image.style.visibility = 'hidden'; }
            image.removeAttribute('onerror');
        }));
        fit(copy);
        const style = getComputedStyle(copy);
        const background = /^url\("(.+)"\)$/.exec(style.backgroundImage)?.[1];
        // As a ratio: a length would give the small text the same line height as the rest.
        copy.style.lineHeight = parseFloat(style.lineHeight) / parseFloat(style.fontSize) || 'normal';
        copy.style.letterSpacing = style.letterSpacing;
        if (background) {
            try { copy.style.backgroundImage = `url("${await asDataUrl(background)}")`; }
            catch { copy.style.backgroundImage = 'none'; }
        }
        const css = document.createElement('style');
        css.textContent = cardCss(copy);
        copy.prepend(css);
        const markup = new XMLSerializer().serializeToString(copy);
        const svg = `<svg xmlns="http://www.w3.org/2000/svg" width="${WIDTH * IMAGE_SCALE}" height="${HEIGHT * IMAGE_SCALE}" viewBox="0 0 ${WIDTH} ${HEIGHT}">`
            + `<foreignObject width="${WIDTH}" height="${HEIGHT}">${markup}</foreignObject></svg>`;
        const picture = new Image();
        picture.src = `data:image/svg+xml;charset=utf-8,${encodeURIComponent(svg)}`;
        await picture.decode();
        const canvas = document.createElement('canvas');
        canvas.width = WIDTH * IMAGE_SCALE;
        canvas.height = HEIGHT * IMAGE_SCALE;
        const context = canvas.getContext('2d');
        // Drawn more than once on purpose: Safari leaves the images inside an SVG out of the first draws.
        for (let i = 0; i < 4; i++) {
            context.drawImage(picture, 0, 0, canvas.width, canvas.height);
            await new Promise(resolve => setTimeout(resolve, 100));
        }
        const blob = await new Promise(resolve => canvas.toBlob(resolve, 'image/png'));
        if (!blob) throw new Error('The card could not be drawn');
        return new File([blob], 'Guest Wi-Fi.png', { type: 'image/png' });
    } finally {
        stage.remove();
    }
}

// Only when the dialog closes, never on afterprint: a phone fires that while its print sheet still draws the page, and
// the sheet then shows the whole page instead of the card.
export function clear() {
    if (!open) return;
    window.removeEventListener('beforeprint', onBeforePrint);
    open.button?.removeEventListener('click', onShareClick);
    open.card.removeEventListener('load', open.onLoad, true);
    open.changes.disconnect();
    open.host.remove();
    open.style.remove();
    open = null;
}

export async function printCard() {
    if (!open) return;
    place();
    const current = open;
    if (sharesCard) {
        let file;
        try { file = await current.image; }
        catch { prepare(current); file = await current.image; }
        if (open === current) await share(file);
        return;
    }
    // A print started before an image is decoded leaves it out. One that cannot load prints without it.
    await Promise.all(Array.from(current.host.querySelectorAll('img')).map(image => image.decode().catch(() => { })));
    // Closed while the images loaded.
    if (open === current) window.print();
}
