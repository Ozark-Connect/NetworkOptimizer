// Event marks for the Monitoring time-series charts: a mark on the time axis for something that
// happened to a charted series, hoverable for what it was.
//
// Shared because the chart sets that want them are the same shape - Device Stats and SFP Stats
// differ only in what a series IS. A series is identified here by an opaque key the server
// supplies (a device MAC for Device Health, device + port for SFP), and every display value the
// tooltip needs comes down with the event, so this module knows nothing about devices or ports.
//
// Event shape from the server:
//   { key, time, kind: 'reboot'|'alert'|'action'|'speedtest', severity: 'info'|'warning'|'critical',
//     title, detail, device, port?, color? }
// color overrides the severity color, for a kind that is not a health event (a speed test).

import { eventColor, chartSurfaceColor } from './chart-colors.js?v=3';

// The glyph says which kind it is and the colour says how bad, so the two read independently -
// a planned firmware restart and a panic are both ↻, in different colours, which is the
// distinction the operator is actually scanning for. An action is something Network Optimizer
// did to the device on a health check's behalf.
// \uFE0E holds a glyph to its text form: without it iOS draws these two as color emoji.
export const EVENT_GLYPH = { reboot: '↻', alert: '⚠\uFE0E', action: '⚙\uFE0E', speedtest: '⇅' };

const SEVERITY_RANK = { info: 0, warning: 1, critical: 2 };

// Two marks closer together than this overlap into an unreadable smear - the label box is about
// 20px wide once padded. Folding at that distance is what keeps a flapping series from laying a
// solid row of glyphs across the 30d view, and it bounds the mark count at plotWidth/24 however
// many events land in the window. Nothing is dropped: a folded event is still listed in its
// cluster's tooltip.
const MARK_COLLISION_PX = 24;

// Set on a label once its tooltip is bound, so a redraw that replaced the nodes can be spotted by
// looking at them rather than by tracking who redrew what. The label carries it whichever element
// hitTarget bound the tooltip to.
const TAGGED = 'data-mark-bound';

let layerCount = 0;

const _esc = document.createElement('span');
function escapeHtml(s) { _esc.textContent = s ?? ''; return _esc.innerHTML; }

const DATE_TIME = { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' };
const TIME_ONLY = { hour: '2-digit', minute: '2-digit' };

function formatTime(time, opts) {
    return noTime.string(time, opts);
}

function row(label, value) {
    return `<div class="device-tooltip-row chart-mark-row">`
        + `<span class="device-tooltip-label">${label}:</span> ${escapeHtml(value)}</div>`;
}

// Colour and glyph both come from the worst event in the fold so they can never disagree: a
// cluster holding one kernel panic reads as a panic, not as the routine restart beside it.
function dominant(marks) {
    return marks.reduce((worst, m) =>
        (SEVERITY_RANK[m.severity] ?? 0) > (SEVERITY_RANK[worst.severity] ?? 0) ? m : worst);
}

function singleTooltip(mark) {
    const rows = [`<div class="chart-mark-title">${escapeHtml(mark.title)}</div>`];
    if (mark.device) rows.push(row('Device', mark.device));
    if (mark.port) rows.push(row('Port', mark.port));
    rows.push(row('When', formatTime(mark.time, DATE_TIME)));
    // Detail is prose, not a value, so it wraps full width under its own label rather than
    // being squeezed into the value column beside it.
    if (mark.detail) {
        rows.push(`<div class="device-tooltip-row chart-mark-row chart-mark-detail">`
            + `<span class="device-tooltip-label">Detail:</span> ${escapeHtml(mark.detail)}</div>`);
    }
    if (mark._action) {
        rows.push(`<div class="chart-mark-action" data-mark-action="${mark._action}">`
            + `${escapeHtml(mark.actionLabel || 'Open')}</div>`);
    }
    return rows.join('');
}

function foldedTooltip(marks) {
    // Time alone is ambiguous once a fold spans days, which it will at the 30d range.
    // Days on the viewer's clock, the one the labels are written on.
    const days = new Set(marks.map(m => { const p = noTime.parts(m.time); return `${p.year}-${p.month}-${p.day}`; }));
    const opts = days.size > 1 ? DATE_TIME : TIME_ONLY;

    const items = marks.map(mark => {
        const extra = mark.firmware || mark.reading;
        const parts = [mark.device, mark.port ? `port ${mark.port}` : null, extra].filter(Boolean);
        const where = parts.join(' · ');
        const action = mark._action ? ` chart-mark-item-action" data-mark-action="${mark._action}` : '';
        return `<div class="chart-mark-item${action}">`
            + `<span class="chart-mark-item-time">${escapeHtml(formatTime(mark.time, opts))}</span>`
            + `<span class="chart-mark-item-body">`
            + `<span class="chart-mark-item-title">${escapeHtml(mark.title)}</span>`
            + (where ? `<span class="chart-mark-item-where">${escapeHtml(where)}</span>` : '')
            + `</span></div>`;
    }).join('');

    return `<div class="chart-mark-title">${marks.length} events</div>`
        + `<div class="chart-mark-list">${items}</div>`;
}

/**
 * Creates the mark layer for one chart set.
 *
 * @param {object} options
 * @param {() => Array<[object, Element]>} options.charts Every chart to mark, paired with the
 *   element it rendered into - ApexCharts draws annotation labels as SVG text, so the tooltip is
 *   attached by walking that SVG afterwards.
 * @param {() => Array<[object, Element]>} [options.measure] More charts to take the plot's width from while none of
 *   `charts` is drawn yet: the ones out of view.
 * @param {(mark: object) => void} [options.onAction] Called when a mark carrying `actionId` is
 *   clicked: its tooltip row (any pointer), or its box (a mouse; a tap there opens the tooltip).
 */
export function createMarkLayer({ charts, measure, onAction }) {
    // What each chart's marks were last drawn from. Per chart: one out of view misses a change, and one just built has none.
    let drawnFrom = new WeakMap();
    let lastClusters = [];
    let healPending = false;
    const watched = new WeakSet();
    // Tooltips are HTML strings Tippy renders on document.body, so their clicks are caught there
    // and mapped back to the mark by a token only this layer hands out.
    const layerId = ++layerCount;
    const actions = new Map();
    // The tooltip goes only if the action moves the page: the first scroll after the click (any
    // container, hence capture) hides the marker's own (Tippy keeps the instance on the reference)
    // and any popper still open. An action that scrolls nothing leaves it standing.
    const runAction = (mark, reference) => {
        const hide = () => {
            document.removeEventListener('scroll', hide, true);
            reference?._tippy?.hide();
            document.querySelectorAll('[data-tippy-root]').forEach(p => p._tippy?.hide());
        };
        document.addEventListener('scroll', hide, true);
        setTimeout(() => document.removeEventListener('scroll', hide, true), 1500);
        onAction(mark);
    };
    const onDocumentClick = (e) => {
        const el = e.target.closest?.('[data-mark-action]');
        const mark = el && actions.get(el.getAttribute('data-mark-action'));
        if (mark) runAction(mark, null);
    };
    if (onAction) document.addEventListener('click', onDocumentClick);

    // Milliseconds per pixel of plot, from the charts' own geometry rather than the requested
    // range: gridWidth excludes the y-axis gutter, and minX/maxX are the extents ApexCharts
    // actually drew. Every chart in a set shares a width and an x-window, so the first that can
    // answer speaks for all of them - which also keeps the folds lined up vertically instead of
    // each chart clustering to its own slightly different answer.
    //
    // Asking every chart rather than a nominated one matters: a series that is null throughout
    // renders empty, so a set whose first chart has no data would otherwise lose folding on the
    // charts that do.
    // A caller about to redraw gives the window it brings; the width is the shared one either way, never the one chart's
    // own, or that redraw and the next apply() could fold differently and redraw each other's marks on every poll.
    function msPerPx(extents = null) {
        for (const [chart] of [...charts(), ...(measure?.() || [])]) {
            const g = chart?.w?.globals;
            if (!g || !(g.gridWidth > 0) || !(g.maxX > g.minX)) continue;
            const { minX, maxX } = extents?.maxX > extents?.minX ? extents : g;
            return (maxX - minX) / g.gridWidth;
        }
        return null;
    }

    // Events arrive time-ordered from the server, so one pass does it. The gap is measured from
    // the cluster's FIRST member so the mark stays anchored where the run started rather than
    // drifting rightward as the cluster absorbs more.
    function cluster(marks, perPx = msPerPx()) {
        // No geometry yet (first paint, or nothing drawn to scale against) means no folding,
        // which is the un-folded behaviour rather than a guess.
        if (perPx == null) return marks.map(m => ({ at: new Date(m.time).getTime(), marks: [m] }));

        const gapMs = MARK_COLLISION_PX * perPx;
        const clusters = [];
        for (const mark of marks) {
            const at = new Date(mark.time).getTime();
            const open = clusters[clusters.length - 1];
            if (open && at - open.at <= gapMs) open.marks.push(mark);
            else clusters.push({ at, marks: [mark] });
        }
        return clusters;
    }

    // ApexCharts stamps each label with rel="<index into the annotation array>", so each cluster
    // is matched to its own label by that rather than by trusting NodeList order.
    //
    // Setting the attribute is all that is needed to get a tooltip: App.razor rescans for
    // [data-tooltip] and initializes Tippy on anything new, which is how the other dynamically
    // drawn badges work.
    function tag(el, clusters) {
        if (!el) return;
        clusters.forEach((c, i) => {
            const label = el.querySelector(`.apexcharts-xaxis-annotation-label[rel='${i}']`);
            if (!label) return;
            const target = hitTarget(label);
            target.setAttribute('data-tooltip',
                c.marks.length === 1 ? singleTooltip(c.marks[0]) : foldedTooltip(c.marks));
            target.setAttribute('data-tooltip-interactive', '');
            target.setAttribute('data-tooltip-html', '');
            const actionable = c.marks.length === 1 && c.marks[0]._action;
            target.style.cursor = actionable ? 'pointer' : 'help';
            target.onclick = actionable
                ? () => { if (!window.matchMedia?.('(pointer: coarse)').matches) runAction(c.marks[0], target); }
                : null;
            label.setAttribute(TAGGED, '');
        });
    }

    // Any redraw of a chart rebuilds its annotation nodes from config, and the fresh ones carry no
    // tooltip - the marks come back looking identical and hover nothing. This layer cannot be the
    // last writer by arrangement: SFP Stats and ONT Stats both refresh their PON charts
    // asynchronously AFTER the marks are drawn, which left every mark on those charts dead until
    // something moved the time range. So it heals rather than being sequenced. Re-tagging is all it
    // takes - the annotations themselves are already correct, and nothing needs redrawing.
    //
    // Counted against the labels actually drawn, not against the clusters: ApexCharts drops an
    // annotation that falls outside the plotted x-range, so a chart holding a clipped mark would
    // never balance and would re-tag on every frame forever.
    function retag() {
        for (const [, el] of charts()) {
            if (!el) continue;
            const labels = el.querySelectorAll('.apexcharts-xaxis-annotation-label').length;
            const bound = el.querySelectorAll(`.apexcharts-xaxis-annotation-label[${TAGGED}]`).length;
            if (labels && bound !== labels) tag(el, lastClusters);
        }
    }

    // One observer per chart element, for the redraws this layer never hears about. Node changes
    // only - tagging sets attributes, so it cannot re-trigger this - and coalesced to a frame, so a
    // redraw storm costs one pass rather than one per mutation batch.
    function watch(el) {
        if (!el || watched.has(el)) return;
        watched.add(el);
        new MutationObserver(() => {
            if (healPending) return;
            healPending = true;
            requestAnimationFrame(() => { healPending = false; retag(); });
        }).observe(el, { childList: true, subtree: true });
    }

    // The whole box is the target, not the glyph inside it. An SVG <text> only hit-tests against
    // the strokes it paints, so binding the tooltip to the label leaves an 11px arrow with holes
    // in it - fine to hover by accident, near impossible to hit on purpose, and worse under a
    // fingertip. ApexCharts draws the label's background as a bare <rect> inserted directly
    // before the text, which is exactly the square the operator is aiming at.
    function hitTarget(label) {
        const box = label.previousElementSibling;
        if (box?.tagName !== 'rect') return label;
        // The text paints over the box, so it has to stay transparent to pointers or it punches
        // a dead hole through the middle of the target it sits on.
        label.style.pointerEvents = 'none';
        return box;
    }

    // Each redraw replaces the label elements, so the Tippy instances bound to the outgoing ones
    // have to go with them - otherwise a 5s poll leaves an orphan per mark per tick.
    function untag(el) {
        if (!el) return;
        el.querySelectorAll('.apexcharts-xaxis-annotation-label').forEach(label => {
            label._tippy?.destroy();
            label.previousElementSibling?._tippy?.destroy();
        });
    }

    // Filtering here rather than server-side keeps the badge toggles instant: hiding a series drops its marks without a
    // refetch, the same way it drops its line.
    const visibleOf = (events, visibility) => (events || []).filter(e => visibility[e.key] !== false);

    // Covers everything a mark and its tooltip are drawn from. A poll usually returns the same, and redrawing then costs a
    // full annotation teardown - and a Tippy rebuild - for no visible change. A resize that moves the folds changes it too.
    const signatureOf = clusters => clusters.length ? JSON.stringify(clusters.map(c => [c.at, c.marks.map(m => ({ ...m, _action: undefined }))])) : '';

    function annotationsOf(clusters) {
        const surface = chartSurfaceColor();
        return clusters.map(c => {
            const lead = dominant(c.marks);
            const color = lead.color || eventColor(lead.severity);
            const glyph = EVENT_GLYPH[lead.kind] || EVENT_GLYPH.alert;
            return {
                x: c.at,
                borderColor: color,
                strokeDashArray: 4,
                label: {
                    text: c.marks.length > 1 ? `${glyph}${c.marks.length}` : glyph,
                    borderColor: color,
                    // ApexCharts' own stylesheet puts pointer-events: none on every
                    // annotation label. The class lets app.css unlock it for the fallback
                    // in hitTarget; it is concatenated onto theirs, not swapped for it,
                    // so app.css can win on specificity without !important.
                    style: {
                        cssClass: 'chart-event-mark',
                        color,
                        background: surface,
                        fontSize: '11px',
                        padding: { left: 4, right: 4, top: 2, bottom: 2 },
                    },
                },
            };
        });
    }

    // Placed on the chart's own x: a wall-clock chart draws the viewer's clock.
    const placedOn = (xaxis, w) => xaxis.map(a => ({ ...a, x: noTime.chartX(a.x, w) }));

    // Never drawn from here and carrying none: nothing to clear, so no redraw for an empty list.
    const was = chart => drawnFrom.get(chart) ?? (chart.w.config.annotations?.xaxis?.length ? null : '');

    return {
        /**
         * For a caller redrawing a chart anyway: the annotations to send along, or null when its marks are right already.
         * Follow the redraw with apply(), which binds the tooltips. Not for a layer with onAction: its marks need apply()'s tokens.
         * @param {{minX: number, maxX: number}} [extents] The x-window that redraw brings; the chart still holds the old one.
         */
        pending(chart, el, events, visibility, extents) {
            const clusters = cluster(visibleOf(events, visibility), msPerPx(extents));
            const signature = signatureOf(clusters);
            if (was(chart) === signature) return null;
            drawnFrom.set(chart, signature);
            untag(el);
            return { xaxis: placedOn(annotationsOf(clusters), chart.w) };
        },

        /**
         * The marks as options for a chart about to be built, so its first draw has them. Call drawn(chart) once it
         * renders; the next apply() binds the tooltips, and redraws only if the marks came out different.
         */
        initial(events, visibility, options) {
            const clusters = cluster(visibleOf(events, visibility));
            const signature = signatureOf(clusters);
            return {
                annotations: { xaxis: placedOn(annotationsOf(clusters), { config: options }) },
                drawn: chart => drawnFrom.set(chart, signature),
            };
        },

        /**
         * Draws the marks for the currently visible series.
         *
         * @param {Array<object>} events Events from the server, time-ordered.
         * @param {object} visibility Series key to false when hidden; anything else is visible.
         */
        apply(events, visibility) {
            actions.clear();
            let n = 0;
            const visible = visibleOf(events, visibility).map(e => {
                if (!onAction || e.actionId == null) return e;
                const token = `${layerId}-${n++}`;
                const mark = { ...e, _action: token };
                actions.set(token, mark);
                return mark;
            });
            const clusters = cluster(visible);
            lastClusters = clusters;
            for (const [, el] of charts()) watch(el);

            const signature = signatureOf(clusters);
            const stale = charts().filter(([chart]) => chart && was(chart) !== signature);
            const xaxis = stale.length ? annotationsOf(clusters) : [];
            for (const [chart, el] of stale) {
                drawnFrom.set(chart, signature);
                untag(el);
                // Wrapped rather than chained directly: the labels only exist once the update
                // has rendered, and updateOptions is not promise-returning in every build.
                // Fourth argument false: grouped charts otherwise take each other's options,
                // and these marks belong to the chart they were measured against.
                Promise.resolve(chart.updateOptions({ annotations: { xaxis: placedOn(xaxis, chart.w) } }, false, false, false))
                    .then(() => tag(el, clusters))
                    .catch(e => console.warn('Chart event marks failed to draw', e));
            }
            // A chart built with its marks has labels no redraw here has bound.
            retag();
        },

        /** Forgets the last drawn state, so the next apply always redraws. */
        reset() { drawnFrom = new WeakMap(); },

        /** Drops the document click listener, for a chart being torn down. */
        dispose() {
            document.removeEventListener('click', onDocumentClick);
            actions.clear();
        },
    };
}
