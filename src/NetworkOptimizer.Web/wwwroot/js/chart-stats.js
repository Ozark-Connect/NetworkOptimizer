import { isFiltered, FILTER_RESET_SVG } from './chart-filter.js?v=7';

const _esc = document.createElement('span');
function escapeHtml(s) { _esc.textContent = s; return _esc.innerHTML; }

// LinkOutIcon.razor's drawing, for a row that links out (r.href) beside its filter badge.
const LINK_OUT_SVG = '<svg xmlns="http://www.w3.org/2000/svg" width="12" height="12" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M15 3h6v6"/><path d="M10 14 21 3"/><path d="M18 13v6a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h6"/></svg>';

export function percentile(sorted, p) {
    if (sorted.length === 0) return null;
    const idx = (p / 100) * (sorted.length - 1);
    const lo = Math.floor(idx);
    const hi = Math.ceil(idx);
    if (lo === hi) return sorted[lo];
    return sorted[lo] + (sorted[hi] - sorted[lo]) * (idx - lo);
}

export function computeStats(values) {
    if (!values || values.length === 0) return null;
    const sorted = [...values].sort((a, b) => a - b);
    const total = values.reduce((s, v) => s + v, 0);
    return {
        mean: total / values.length,
        min: sorted[0],
        max: sorted[sorted.length - 1],
        p95: percentile(sorted, 95),
        p99: percentile(sorted, 99),
        // Callers pass values in series order with the gaps filtered out, so the last one is
        // the newest reading - not the same as max, and the only "right now" figure on the tab.
        latest: values[values.length - 1],
        // Only meaningful where the series is a per-interval delta: a window's error count.
        total,
    };
}

/**
 * Renders a stats table. Options beyond the basics:
 * - nameColumn: false drops the name column (a table about one device, whose every row would repeat it).
 * - detail(row): html for a row's expandable detail, or null for a row with none. Rows then need a unique `key`.
 */
export function renderStatsTable(el, container, opts) {
    if (!el) return;
    const { nameHeader = 'Name', rows, columns, filter, title = 'Statistics', detail } = opts;
    const nameColumn = opts.nameColumn !== false;

    if (!rows || rows.length === 0) { el.innerHTML = ''; return; }

    if (opts.showAllRows !== undefined) el._showAllRows = opts.showAllRows;
    const display = (el._showAllRows ?? false) ? rows : rows.filter(r => r.visible !== false);
    if (display.length === 0) { el.innerHTML = ''; return; }

    const sortCol = el._sortCol ?? -1;
    const sortDir = el._sortDir ?? 'asc';
    const sorted = [...display];
    if (sortCol >= 0 && sortCol < columns.length) {
        sorted.sort((a, b) => {
            const av = a.values[sortCol], bv = b.values[sortCol];
            if (av == null && bv == null) return 0;
            if (av == null) return 1;
            if (bv == null) return -1;
            return sortDir === 'asc' ? av - bv : bv - av;
        });
    }

    const prev = el.querySelector('.table-responsive');
    const scrollLeft = prev ? prev.scrollLeft : 0;

    const headers = columns.map((col, i) => {
        // Columns can opt out of sorting (e.g. cells holding HTML, not a sortable value).
        if (col.sortable === false) {
            return `<th${col.cls ? ` class="${col.cls}"` : ''}>${col.header}</th>`;
        }
        // The app-wide sortable header look: the data-table style draws the arrow.
        const active = i === sortCol;
        const classes = ['sortable', active ? `sort-${sortDir}` : '', col.cls || ''].filter(Boolean).join(' ');
        return `<th data-sort-col="${i}" class="${classes}">${col.header}</th>`;
    }).join('');

    // The clear sits in the name column's header, at its right edge. Only while something is
    // actually filtered out: always-on would be a permanently dead button on the common case, the
    // same rule the chip rows follow. Drawn inline rather than through renderFilterReset, whose
    // placement is measured against chips this header does not have.
    const showReset = !!filter && isFiltered(filter.visibility());
    // Wording follows the caller: eight of these tables filter chart series, the port stats table
    // filters device cards, and calling those series would name something that is not on screen.
    const resetLabel = filter?.resetLabel ?? 'Clear series filter';
    const nameHead = showReset
        ? `<span class="stats-name-head">${nameHeader}<button type="button" class="wan-filter-reset"
            aria-label="${escapeHtml(resetLabel)}" data-tooltip="${escapeHtml(resetLabel)}">${FILTER_RESET_SVG}</button></span>`
        : nameHeader;

    // Which rows are open survives a re-render (a live tick), and an open row renders open with no animation: the
    // transition runs only when the class changes on an element already on screen.
    const expanded = el._expanded || (el._expanded = new Set());
    const colCount = columns.length + (nameColumn ? 1 : 0);
    const bodies = sorted.map(r => (detail && r.visible !== false ? detail(r) : null));
    // When any row expands, the rest keep an empty chevron slot, so the first column's glyphs line up down the table.
    const anyExpandable = bodies.some(b => b != null);
    const rowsHtml = sorted.map((r, ri) => {
        const filtered = r.visible === false;
        const body = bodies[ri];
        const open = body != null && expanded.has(String(r.key));
        const classes = [filtered ? 'stats-row-filtered' : '', body != null ? 'stats-row-expandable' : '', open ? 'row-expanded' : ''].filter(Boolean).join(' ');
        const cls = classes ? ` class="${classes}"` : '';
        // The chevron leads the first value cell, never a trailing one: these tables scroll sideways, so a trailing chevron sits
        // off screen on a phone. Not the name cell either: a one-device table hides that column on a phone.
        const chevron = body != null ? `<span class="expand-chevron lt-chev row-chevron" aria-hidden="true">${open ? '&#9650;' : '&#9660;'}</span>`
            : anyExpandable ? '<span class="expand-chevron lt-chev row-chevron row-chevron-spacer" aria-hidden="true">&#9660;</span>' : '';
        const cells = r.values.map((v, i) => {
            const colCls = columns[i].cls ? ` class="${columns[i].cls}"` : '';
            const content = filtered ? '-' : columns[i].format(v);
            // One flex row, so the chevron centers on the cell's content (a port glyph, a name) rather than its baseline.
            return i === 0 && chevron
                ? `<td${colCls}><span class="row-lead">${chevron}${content}</span></td>`
                : `<td${colCls}>${content}</td>`;
        }).join('');
        const badge = `<span class="stat-filter-badge"${r.destIp ? ` data-dest-ip="${escapeHtml(r.destIp)}" data-dest-name="${escapeHtml(r.destName || r.label)}"${r.destFrom ? ` data-dest-from="${escapeHtml(r.destFrom)}"` : ''}` : ''}><span class="wan-badge-dot" style="background-color:${r.color}"></span>${escapeHtml(r.label)}</span>`;
        // With a link out, badge and icon share one flex row so the icon centers on the badge, not the text baseline.
        const name = r.href
            ? `<span class="stats-name-linked">${badge}<a class="stats-row-link" href="${escapeHtml(r.href)}"${r.hrefTip ? ` data-tooltip="${escapeHtml(r.hrefTip)}"` : ''} aria-label="${escapeHtml(r.hrefTip || r.label)}">${LINK_OUT_SVG}</a></span>`
            : badge;
        const keyAttr = body != null ? ` data-row-key="${escapeHtml(String(r.key))}"` : '';
        const nameCell = nameColumn ? `<td data-stat-id="${r.id}">${name}</td>` : '';
        // Always rendered when the row has a detail, so the standard expand-wrapper can animate it open and shut.
        const detailRow = body != null
            ? `<tr class="row-detail"><td colspan="${colCount}"><div class="expand-wrapper${open ? ' expanded' : ''}"><div class="expand-content"><div class="row-detail-panel">${body}</div></div></div></td></tr>`
            : '';
        return `<tr${cls}${keyAttr}>
            ${nameCell}
            ${cells}
        </tr>${detailRow}`;
    }).join('');

    el.innerHTML = `<div class="chart-card">
        ${title ? `<div class="chart-header"><h3 class="chart-title">${title}</h3></div>` : ''}
        <div class="table-responsive">
        <table class="data-table" style="font-size:0.8125rem">
            <thead><tr>
                ${nameColumn ? `<th>${nameHead}</th>` : ''}
                ${headers}
            </tr></thead>
            <tbody>${rowsHtml}</tbody>
        </table>
        </div>
    </div>`;

    const next = el.querySelector('.table-responsive');
    if (next && scrollLeft) next.scrollLeft = scrollLeft;

    el._lastRenderOpts = opts;

    if (!el._sortDelegated) {
        el._sortDelegated = true;
        el.addEventListener('click', (e) => {
            const th = e.target.closest('th[data-sort-col]');
            if (!th) return;
            const col = parseInt(th.dataset.sortCol);
            if (el._sortCol === col) {
                if (el._sortDir === 'asc') { el._sortDir = 'desc'; }
                else { el._sortCol = -1; el._sortDir = 'asc'; }
            } else {
                el._sortCol = col;
                el._sortDir = 'asc';
            }
            if (el._lastRenderOpts) renderStatsTable(el, container, el._lastRenderOpts);
        });
    }

    // A click on an expandable row toggles its detail in place, with no re-render: a re-render would rebuild the
    // detail row and cut the animation off. Links, buttons, and the name cell's filter badge keep their own clicks.
    if (detail && !el._expandDelegated) {
        el._expandDelegated = true;
        el.addEventListener('click', (e) => {
            const tr = e.target.closest('tr[data-row-key]');
            if (!tr || !el.contains(tr)) return;
            const onChevron = !!e.target.closest('.row-chevron');
            if (!onChevron && e.target.closest('a, button, input, .stat-filter-badge')) return;
            const detailRow = tr.nextElementSibling;
            const wrapper = detailRow?.classList.contains('row-detail') ? detailRow.querySelector('.expand-wrapper') : null;
            if (!wrapper) return;
            const set = el._expanded || (el._expanded = new Set());
            const key = tr.dataset.rowKey;
            const open = !set.has(key);
            if (open) set.add(key); else set.delete(key);
            tr.classList.toggle('row-expanded', open);
            wrapper.classList.toggle('expanded', open);
            const chev = tr.querySelector('.row-chevron');
            if (chev) chev.innerHTML = open ? '&#9650;' : '&#9660;';
            // A caller's live tick holds its re-render until the animation ends (expandBusy).
            el._transitionUntil = performance.now() + 320;
            e.stopPropagation();
        });
    }

    if (filter && !el._filterDelegated) {
        el._filterDelegated = true;
        el.addEventListener('click', (e) => {
            // Ahead of the sort guard: the clear lives in a header cell, so a click on it is a
            // click in a th, and it must not be read as a request to sort by that column.
            if (e.target.closest('.wan-filter-reset')) {
                e.stopPropagation();
                filter.resetVisibility();
                filter.onChanged(container);
                return;
            }
            if (e.target.closest('th[data-sort-col]')) return;
            // A row's link out navigates, and its chevron expands it; neither is a click on the filter.
            if (e.target.closest('.stats-row-link, .row-chevron')) return;
            const td = e.target.closest('[data-stat-id]');
            if (!td) return;
            const id = td.dataset.statId;
            const meta = filter.meta();
            const key = filter.key;
            const vis = filter.visibility();

            // A row may speak for more than itself - the same host measured over several WANs is
            // one thing the user is watching, split across rows only because the WANs are being
            // compared. groupOf says which ids move together; without it a row speaks for itself.
            // Compared as strings throughout: the id comes off a data attribute, so it is always a
            // string, while meta keys are whatever the caller holds (a numeric target id, here).
            const ids = (filter.groupOf ? filter.groupOf(id) : [id]).map(String);
            const inGroup = new Set(ids);
            const groupVisible = ids.some(i => vis[i] !== false);

            if (e.ctrlKey || e.metaKey) {
                ids.forEach(i => { vis[i] = groupVisible ? false : undefined; });
            } else {
                const allVis = meta.every(m => vis[m[key]] !== false);
                const onlyThis = groupVisible
                    && meta.filter(m => !inGroup.has(String(m[key]))).every(m => vis[m[key]] === false);
                if (onlyThis) { filter.resetVisibility(); }
                else if (allVis) { meta.forEach(m => { vis[m[key]] = inGroup.has(String(m[key])); }); }
                // Flip it: assigning the state back to itself leaves a hidden row hidden, so the
                // click after a solo did nothing at all.
                else { ids.forEach(i => { vis[i] = !groupVisible; }); }
            }
            filter.onChanged(container);
        });
    }
}

/** True while a row's expand or collapse animation runs: a live re-render now would cut it off. */
export function expandBusy(el) {
    return !!el && el._transitionUntil != null && performance.now() < el._transitionUntil;
}
