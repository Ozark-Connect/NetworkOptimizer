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
