// The Device Status type tabs for a card drawn in JS (Device Details: Port Statistics, Device Health), and the memory
// of the tab picked. Kept in this browser per signed-in user, on purpose: a phone's pick need not follow to a desktop.

const storeKey = (name, user) => `devicePage.${name}:user:${user || 'all'}`;

export function loadPick(name, user) {
    try { return localStorage.getItem(storeKey(name, user)) || null; } catch { return null; }
}

/** Stores the tab picked; null (All) removes it. */
export function savePick(name, user, value) {
    try {
        if (value) localStorage.setItem(storeKey(name, user), value);
        else localStorage.removeItem(storeKey(name, user));
    } catch { /* localStorage unavailable */ }
}

/**
 * Draws the tabs: [{ key, label, count }] ending in All. One category has nothing to narrow to, so it draws none.
 * Redrawn only when it changed, so a poll never takes the tab out from under a click or the keyboard's focus.
 */
export function renderTabs(el, items, active, onPick) {
    if (!el) return;
    el._onPick = onPick;
    const shown = items.length > 1;
    el.style.display = shown ? '' : 'none';
    const signature = shown ? JSON.stringify([items, active]) : '';
    if (el._signature === signature) return;
    el._signature = signature;
    const focused = el.contains(document.activeElement) ? document.activeElement.dataset.pick : null;
    const tab = (key, label, count) => {
        const b = document.createElement('button');
        b.type = 'button';
        b.className = `time-btn${(active || '') === key ? ' active' : ''}`;
        b.dataset.pick = key;
        b.textContent = label;
        if (count != null) {
            const token = document.createElement('span');
            token.className = 'wan-pill-token';
            token.textContent = count;
            b.append(token);
        }
        return b;
    };
    el.replaceChildren(...(shown ? [...items.map(i => tab(i.key, i.label, i.count)), tab('', 'All')] : []));
    if (focused != null) el.querySelector(`[data-pick="${CSS.escape(focused)}"]`)?.focus();
    if (el._wired) return;
    el._wired = true;
    el.addEventListener('click', (e) => {
        const btn = e.target.closest('button[data-pick]');
        if (btn) el._onPick(btn.dataset.pick || null);
    });
}

const escapeText = s => String(s ?? '').replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c]);

/**
 * Draws a row of device filter chips. A chip filters on click (the caller's handler); its card (App.razor's link cards)
 * opens the device's page.
 * @param {{ mac: string, name: string, color: string }[]} devices
 * @param {(mac: string) => boolean} isShown
 */
export function renderDeviceChips(el, devices, isShown) {
    const page = window.noDevicePage;
    const html = devices.map(d => {
        const card = page ? ` data-filter-hint data-client-link="${escapeText(page.href(d.mac))}" data-client-name="${escapeText(`View ${page.name}`)}"` : '';
        return `<button class="wan-filter-badge" data-mac="${escapeText(d.mac)}"${card}>
            <span class="wan-badge-dot" style="background-color: ${d.color}"></span>
            <span>${escapeText(d.name)}</span>
        </button>`;
    }).join('');
    // The same devices keep their chips, and a click only switches classes: rebuilt under the pointer, a chip would
    // drop the card the reader is moving to, or open it again over the row just clicked.
    if (el._chipsHtml !== html || !el.querySelector('button[data-mac]')) {
        el._chipsHtml = html;
        el.innerHTML = html;
    }
    el.querySelectorAll('button[data-mac]').forEach(chip => {
        const shown = isShown(chip.dataset.mac);
        chip.classList.toggle('active', shown);
        chip.classList.toggle('inactive', !shown);
    });
}
