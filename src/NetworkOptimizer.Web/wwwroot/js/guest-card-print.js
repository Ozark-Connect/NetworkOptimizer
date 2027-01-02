// Prints the Guest Wi-Fi card alone, on its own page size. The page around it is hidden by rules that exist only while
// the card's dialog is open: an @page size left in app.css would apply to every other page the app prints.

const WIDTH = 480, HEIGHT = 672;    // 5 x 7 in, in CSS pixels

// The iPhone or iPad Home Screen app prints the card from a frame that holds nothing else. Once the print sheet closes, iOS
// leaves the app on a blank screen, from the page or the frame alike, so the page reloads itself then (reloadOnceClosed).
const printsFrame = navigator.standalone === true;

let open = null;

// The browser's own Print, and one that draws again after an option changed, both print the card as it is now.
function onBeforePrint() {
    if (open) place();
}

export function watch(card, button, log) {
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
    const current = { card, button, log, host, style, html: null, frame: null };
    open = current;
    current.changes = new MutationObserver(() => update(current));
    // A logo has no height until it loads, and load events do not bubble.
    current.onLoad = () => update(current);
    card.addEventListener('load', current.onLoad, true);
    update(current);
    if (printsFrame) button.addEventListener('click', onPrintClick);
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
    if (printsFrame) prepare(open);
}

// Built ahead of the press: iOS asks before a print that does not directly follow a tap.
function prepare(current) {
    current.frame?.element.remove();
    const frame = current.frame = { element: document.createElement('iframe'), ready: false, loading: null };
    frame.element.setAttribute('aria-hidden', 'true');
    frame.element.tabIndex = -1;
    // Off the screen, never display:none: a frame with no layout prints blank.
    frame.element.style.cssText = `position:fixed;top:0;left:-10000px;width:${WIDTH}px;height:${HEIGHT}px;border:0;`;
    document.body.appendChild(frame.element);
    frame.loading = fill(current.card, frame.element).then(() => { frame.ready = true; });
    frame.loading.catch(() => { });
}

// Handled here while the frame is ready. Otherwise the press goes on to the dialog, which calls printCard.
function onPrintClick(e) {
    if (!open?.frame?.ready) return;
    e.stopPropagation();
    printFrame(open);
}

function printFrame(current) {
    const frame = current.frame.element.contentWindow;
    reloadOnceClosed(current, frame);
    frame.print();
    current.report('print() returned');
}

// Nothing says directly that the print sheet closed. iOS sends focus while the sheet opens, one afterprint once its preview
// is drawn. A beforeprint and afterprint pair later is the preview drawn again, the sheet still open. Never reload on
// either: it could end the print. A tap that reaches the page means the sheet is gone.
function reloadOnceClosed(current, frame) {
    current.signs?.abort();
    const signs = current.signs = new AbortController();
    const start = performance.now();
    const elapsed = () => Math.round(performance.now() - start);
    const report = current.report = name =>
        current.log?.invokeMethodAsync('LogPrintSign', `${name} at ${elapsed()} ms, ${document.visibilityState}, focus ${document.hasFocus()}`).catch(() => { });
    let reloading = false, drawing = false, drawnAt = null;
    const isClosed = type => {
        if (type === 'beforeprint') drawing = true;
        if (type === 'afterprint' && drawing) {
            drawing = false;
            drawnAt = elapsed();
        }
        if (drawnAt !== null) return elapsed() - drawnAt > 1500;
        if (type === 'afterprint') drawnAt = elapsed();
        return type !== 'afterprint' && elapsed() > 8000;    // A sheet that never drew its preview
    };
    const listen = (target, type, counts = true) => target.addEventListener(type, () => {
        report(`${target === frame ? 'frame ' : ''}${type}`);
        if (reloading || !isClosed(type) || !counts || document.visibilityState !== 'visible') return;
        reloading = true;
        report('reloading');
        setTimeout(() => location.reload(), 300);    // The report goes out first
    }, { signal: signs.signal, capture: true });
    for (const target of [window, frame]) {
        listen(target, 'afterprint');
        listen(target, 'beforeprint', false);
    }
    for (const type of ['focus', 'pageshow', 'touchstart']) listen(window, type);
    listen(document, 'visibilitychange');
    for (const type of ['blur', 'resize', 'pagehide']) listen(window, type, false);
    // Shows in the log whether the page still runs behind a blank screen.
    const ticks = setInterval(() => elapsed() > 90000 ? clearInterval(ticks) : report('running'), 5000);
    signs.signal.addEventListener('abort', () => clearInterval(ticks));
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

// Writes the card into the frame: its own markup, with its CSS and images in it.
async function fill(card, frame) {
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
        const loaded = new Promise(resolve => frame.addEventListener('load', resolve, { once: true }));
        frame.srcdoc = '<!DOCTYPE html><style>@page { size: 5in 7in; margin: 0; } html, body { margin: 0; }</style>' + copy.outerHTML;
        await loaded;
        await Promise.all(Array.from(frame.contentDocument.images, image => image.decode().catch(() => { })));
    } finally {
        stage.remove();
    }
}

// Only when the dialog closes, never on afterprint: a phone fires that while its print sheet still draws the page, and
// the sheet then shows the whole page instead of the card.
export function clear() {
    if (!open) return;
    window.removeEventListener('beforeprint', onBeforePrint);
    open.button?.removeEventListener('click', onPrintClick);
    open.signs?.abort();
    open.frame?.element.remove();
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
    if (printsFrame) {
        try { await current.frame.loading; }
        catch { prepare(current); await current.frame.loading; }
        if (open === current) printFrame(current);
        return;
    }
    // A print started before an image is decoded leaves it out. One that cannot load prints without it.
    await Promise.all(Array.from(current.host.querySelectorAll('img')).map(image => image.decode().catch(() => { })));
    // Closed while the images loaded.
    if (open === current) window.print();
}
